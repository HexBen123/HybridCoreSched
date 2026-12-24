using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace HybridCoreSched
{
	/// <summary>
	/// 频率不变性（对应 Linux arch_scale_freq_capacity）的 PDH 来源：读取
	/// \Processor Information(*)\% Processor Performance（APERF/MPERF 相对标称频率的比值），
	/// 缩放 = 比值 × 标称频率 / 最高频率（最高频率见 CpuTopology.ComputeMaxFrequency），限制在 (0, 1]；最高频率未知的逻辑处理器按 1.0 计。
	/// 超过物理上限的读数（近乎空闲的采样间隔里会出现）丢弃，沿用上一次的值。
	/// SchedTracker 结算每段运行时用所在处理器最近一次采样的缩放（不收集硬件计数器）。
	/// </summary>
	internal sealed class FrequencySampler : IDisposable
	{
		private const string CounterPath = @"\Processor Information(*)\% Processor Performance";

		private const double MinScale = 0.05;

		/// <summary>读数超过物理上限（最高频率 / 标称频率）的该倍数视为无效。</summary>
		private const double PlausibleMargin = 1.1;

		private readonly Dictionary<string, int> _instanceToIndex = new Dictionary<string, int>(StringComparer.Ordinal);

		private readonly ManualResetEvent _stop = new ManualResetEvent(false);

		/// <summary>比值 → 缩放的系数（标称频率 / 最高频率），0 表示最高频率未知。</summary>
		private readonly double[] _toScale;

		private double[] _scale;

		private double[] _ratio;

		private readonly int _intervalMs;

		private string _error;

		private IntPtr _query;

		private IntPtr _counter;

		private IntPtr _buffer;

		private int _bufferSize;

		private Thread _thread;

		private long _samples;

		public FrequencySampler(CpuTopology topology, int intervalMs)
		{
			_intervalMs = intervalMs;
			int n = topology.Cpus.Length;
			_toScale = new double[n];
			double[] scale = new double[n];
			double[] ratio = new double[n];
			for (int i = 0; i < n; i++)
			{
				scale[i] = 1.0;
				LogicalCpu c = topology.Cpus[i];
				_toScale[i] = c.MaxMhz > 0 && c.BaseMhz > 0 ? (double)c.BaseMhz / c.MaxMhz : 0.0;
				_instanceToIndex[c.Group + "," + c.Number] = i;
			}
			_scale = scale;
			_ratio = ratio;
		}

		public bool Available { get; private set; }

		public string StatusText
		{
			get
			{
				string error = Volatile.Read(ref _error);
				if (error != null)
				{
					return error;
				}
				return Available ? "运行中（每 " + _intervalMs + "ms）" : "未启动";
			}
		}

		/// <summary>当前频率 / 最高频率，按逻辑处理器索引。</summary>
		public double[] Scale
		{
			get { return Volatile.Read(ref _scale); }
		}

		/// <summary>% Processor Performance / 100（相对标称频率）。</summary>
		public double[] Ratio
		{
			get { return Volatile.Read(ref _ratio); }
		}

		public long Samples
		{
			get { return Interlocked.Read(ref _samples); }
		}

		public void Start()
		{
			uint status = NativeMethods.PdhOpenQueryW(null, IntPtr.Zero, out _query);
			if (status != 0)
			{
				_error = "PdhOpenQuery 失败 0x" + status.ToString("X8") + "，频率按满频计";
				ServiceLog.Warn(_error);
				return;
			}
			status = NativeMethods.PdhAddEnglishCounterW(_query, CounterPath, IntPtr.Zero, out _counter);
			if (status != 0)
			{
				NativeMethods.PdhCloseQuery(_query);
				_query = IntPtr.Zero;
				_error = "PdhAddEnglishCounter 失败 0x" + status.ToString("X8") + "，频率按满频计";
				ServiceLog.Warn(_error);
				return;
			}
			NativeMethods.PdhCollectQueryData(_query);
			Available = true;
			_thread = new Thread(Loop) { IsBackground = true, Name = "HybridCoreSched-Freq" };
			_thread.Start();
		}

		private void Loop()
		{
			ThreadCycleMeter.Register("PDH 频率采样");
			while (!_stop.WaitOne(_intervalMs))
			{
				try
				{
					Sample();
				}
				catch (Exception ex)
				{
					Volatile.Write(ref _error, "采样异常：" + ex.Message);
					ServiceLog.Error("频率采样异常", ex);
					if (_stop.WaitOne(5000))
					{
						break;
					}
				}
			}
		}

		private void Sample()
		{
			if (NativeMethods.PdhCollectQueryData(_query) != 0)
			{
				return;
			}
			uint format = NativeMethods.PDH_FMT_DOUBLE | NativeMethods.PDH_FMT_NOCAP100;
			// 直接用上次的缓冲区取一次；只有第一次或实例变多（PDH_MORE_DATA，size 返回所需大小）时才重新分配再取，不必每次先查大小
			uint size = (uint)_bufferSize;
			uint count;
			uint status = NativeMethods.PdhGetFormattedCounterArrayW(_counter, format, ref size, out count, _buffer);
			if (status == NativeMethods.PDH_MORE_DATA && size > 0)
			{
				if (_buffer != IntPtr.Zero)
				{
					Marshal.FreeHGlobal(_buffer);
				}
				_bufferSize = (int)size * 2;
				_buffer = Marshal.AllocHGlobal(_bufferSize);
				size = (uint)_bufferSize;
				status = NativeMethods.PdhGetFormattedCounterArrayW(_counter, format, ref size, out count, _buffer);
			}
			if (status != 0)
			{
				return;
			}
			double[] scale = (double[])Volatile.Read(ref _scale).Clone();
			double[] ratio = (double[])Volatile.Read(ref _ratio).Clone();
			for (int i = 0; i < (int)count; i++)
			{
				IntPtr item = _buffer + i * NativeMethods.PdhItemSize;
				string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item, 0));
				int index;
				if (name == null || !_instanceToIndex.TryGetValue(name, out index))
				{
					continue;
				}
				uint cstatus = (uint)Marshal.ReadInt32(item, NativeMethods.PdhItemStatusOffset);
				if (cstatus != NativeMethods.PDH_CSTATUS_VALID_DATA && cstatus != NativeMethods.PDH_CSTATUS_NEW_DATA)
				{
					continue;
				}
				double r = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, NativeMethods.PdhItemValueOffset)) / 100.0;
				double toScale = _toScale[index];
				if (r <= 0.0 || (toScale > 0.0 && r * toScale > PlausibleMargin))
				{
					continue;
				}
				ratio[index] = r;
				if (toScale > 0.0)
				{
					double s = r * toScale;
					scale[index] = s < MinScale ? MinScale : (s > 1.0 ? 1.0 : s);
				}
			}
			Volatile.Write(ref _ratio, ratio);
			Volatile.Write(ref _scale, scale);
			Interlocked.Increment(ref _samples);
		}

		public void Dispose()
		{
			_stop.Set();
			if (_thread != null)
			{
				_thread.Join(2000);
			}
			if (_query != IntPtr.Zero)
			{
				NativeMethods.PdhCloseQuery(_query);
				_query = IntPtr.Zero;
			}
			if (_buffer != IntPtr.Zero)
			{
				Marshal.FreeHGlobal(_buffer);
				_buffer = IntPtr.Zero;
			}
		}
	}
}
