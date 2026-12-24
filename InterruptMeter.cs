using System.Runtime.InteropServices;
using ProcessorTimes = HybridCoreSched.NativeMethods.SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION;

namespace HybridCoreSched
{
	/// <summary>
	/// 各逻辑处理器花在中断与 DPC 上的时间占比（与性能监视器的 % Interrupt Time、% DPC Time 来源相同）：网卡、磁盘、USB 等设备的中断派给哪个核，
	/// 它后续的 DPC 多半也在那个核上执行，看这两项就知道设备中断落在哪类核心。只给状态文件用，状态线程每次输出时读一次，得到上次以来的平均。
	/// 内核在每个时钟节拍（15.6ms）看一眼当时在执行什么来记账，间隔 2 秒时一格约 0.8%。
	/// </summary>
	internal sealed class InterruptMeter
	{
		/// <summary>一个处理器组最多的逻辑处理器数。</summary>
		private const int GroupSize = 64;

		/// <summary>累计时间的单位是 100ns。</summary>
		private const double UnitsPerMs = 10000.0;

		private static readonly int EntrySize = Marshal.SizeOf(typeof(ProcessorTimes));

		private readonly LogicalCpu[] _cpus;

		/// <summary>一个处理器组的查询结果，按组内编号。</summary>
		private readonly ProcessorTimes[] _group = new ProcessorTimes[GroupSize];

		/// <summary>上次读到的累计中断、DPC 时间（按逻辑处理器索引）与时刻（EventClock 毫秒，-1 表示还没有）。</summary>
		private readonly long[] _lastInterrupt;

		private readonly long[] _lastDpc;

		private double _lastMs = -1.0;

		public InterruptMeter(CpuTopology topology)
		{
			_cpus = topology.Cpus;
			_lastInterrupt = new long[_cpus.Length];
			_lastDpc = new long[_cpus.Length];
		}

		/// <summary>
		/// 读一次：interrupt、dpc 是上次读取以来各逻辑处理器花在中断、DPC 上的时间占比（0～1，按逻辑处理器索引）。
		/// 第一次读取（还没有可比的）或读取失败时返回 false，这时两个数组没有意义。
		/// </summary>
		public bool Read(out double[] interrupt, out double[] dpc)
		{
			interrupt = new double[_cpus.Length];
			dpc = new double[_cpus.Length];
			bool comparable = _lastMs >= 0.0;
			double now = EventClock.NowMs;
			double window = (now - _lastMs) * UnitsPerMs;
			_lastMs = -1.0;
			int loaded = -1;
			for (int i = 0; i < _cpus.Length; i++)
			{
				LogicalCpu c = _cpus[i];
				// 逻辑处理器按组排列，每组查询一次
				if (c.Group != loaded)
				{
					if (!Load(c.Group))
					{
						return false;
					}
					loaded = c.Group;
				}
				ProcessorTimes times = _group[c.Number];
				interrupt[i] = (times.InterruptTime - _lastInterrupt[i]) / window;
				dpc[i] = (times.DpcTime - _lastDpc[i]) / window;
				_lastInterrupt[i] = times.InterruptTime;
				_lastDpc[i] = times.DpcTime;
			}
			_lastMs = now;
			return comparable;
		}

		private bool Load(ushort group)
		{
			uint length;
			return NativeMethods.NtQuerySystemInformationEx(NativeMethods.SystemProcessorPerformanceInformation, ref group, sizeof(ushort),
				_group, (uint)(GroupSize * EntrySize), out length) == 0;
		}
	}
}
