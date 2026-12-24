using System;
using System.Collections.Generic;

namespace HybridCoreSched
{
	/// <summary>一次帧间隔突增（卡顿）：突增那一帧 Present 的时刻、帧间隔与当时的近期基线（毫秒），调用 Present 的进程与线程。</summary>
	internal struct FrameHitch
	{
		public double TimeMs;

		public double IntervalMs;

		public double BaselineMs;

		public int Pid;

		public int Tid;
	}

	/// <summary>一秒（两次快照之间）结算的帧：帧数（没有帧时间统计时为 -1）、最长帧间隔（毫秒）与帧间隔突增次数。</summary>
	internal struct FrameSecond
	{
		public int Frames;

		public double MaxMs;

		public int Hitches;
	}

	/// <summary>
	/// Present 事件的累计计数：收到的（全部进程）、前台进程的、其中只检查交换链状态（DXGI_PRESENT_TEST，不算帧）的、
	/// 到得太晚（比已结算的帧还早，跨 CPU 乱序超过 FrameTracker.ReorderMs）丢弃的、帧间隔超过 FrameTracker.PauseMs 算暂停的，以及帧间隔突增次数。
	/// </summary>
	internal struct FrameTotals
	{
		public long Received;

		public long Foreground;

		public long Tests;

		public long Late;

		public long Pauses;

		public long Hitches;
	}

	/// <summary>
	/// 前台进程的帧间隔：相邻两次 Present 调用的间隔（PresentMon 的 MsBetweenPresents，CPU 这边出帧的节奏），只在 ETW 线程上用，debug=on 时才有。
	/// · 只看前台进程（决策层的前台，带宽限期）里 Present 最多的那个交换链：同一进程可能有几个窗口或交换链，交错在一起的间隔没有意义；
	///   每秒按上一秒的次数重选，一开始用第一个出现的
	/// · Present 事件和 CSwitch 一样按每 CPU 缓冲区投递，渲染线程换了 CPU 就可能乱序：先按时间排好，比最新事件早 ReorderMs 以上的才结算，
	///   再晚到的丢弃并计数
	/// · 帧间隔超过 PauseMs 算暂停（加载、切出去、最小化），不计入统计，从下一帧重新开始
	/// · 帧间隔突增（卡顿）：达到近期基线的 HitchFactor 倍、且不少于 HitchMinMs。基线是帧间隔按时间常数 BaselineTauMs 的指数平均，
	///   更新时截到基线的 2 倍，卡顿本身不把基线抬高；换前台或暂停后先攒 WarmFrames 帧再判断
	/// · 最近 WindowMs 的帧间隔留着，状态文件按它算平均帧率、1% low 与 0.1% low
	/// </summary>
	internal sealed class FrameTracker
	{
		/// <summary>结算比最新事件早这么久的 Present（刷新间隔 50ms 的两倍，跨 CPU 乱序在这之内都能排回去）。</summary>
		public const double ReorderMs = 100.0;

		public const double PauseMs = 1000.0;

		public const double HitchFactor = 3.0;

		public const double HitchMinMs = 25.0;

		public const double BaselineTauMs = 500.0;

		private const int WarmFrames = 30;

		public const double WindowMs = 60000.0;

		/// <summary>保留的帧间隔个数上限：60 秒 500 多帧/秒。</summary>
		private const int WindowCapacity = 32768;

		/// <summary>超过这么久没有 Present 的交换链不再记（窗口关了、交换链重建了）。</summary>
		private const double ChainForgetMs = 5000.0;

		private readonly List<Sample> _pending = new List<Sample>(64);

		private readonly Dictionary<ulong, Chain> _chains = new Dictionary<ulong, Chain>();

		private readonly List<ulong> _staleChains = new List<ulong>();

		private readonly float[] _intervals = new float[WindowCapacity];

		private readonly double[] _ends = new double[WindowCapacity];

		private int _head;

		private int _count;

		/// <summary>正在统计的进程（-1 为没有）与它的主交换链。</summary>
		private int _pid = -1;

		private ulong _main;

		private bool _hasMain;

		/// <summary>已结算到的时刻：比它早的 Present 到得太晚，丢弃。</summary>
		private double _settledMs = double.NegativeInfinity;

		private double _baseline;

		private int _warm;

		private FrameSecond _second;

		private FrameTotals _totals;

		private FrameHitch _lastHitch = new FrameHitch { TimeMs = -1.0 };

		/// <summary>发现帧间隔突增时回调（决策层记进放置变化）。</summary>
		public Action<FrameHitch> HitchFound;

		/// <summary>正在统计的进程，-1 为没有。</summary>
		public int Pid
		{
			get { return _pid; }
		}

		public FrameTotals Totals
		{
			get { return _totals; }
		}

		/// <summary>最近一次帧间隔突增（TimeMs 为 -1 表示还没有）。</summary>
		public FrameHitch LastHitch
		{
			get { return _lastHitch; }
		}

		/// <summary>收到一个 Present 事件：只留前台进程 foregroundPid 的、不是 DXGI_PRESENT_TEST 的，按时间插入待结算的队列。</summary>
		public void OnPresent(double timeMs, int pid, int tid, ulong swapChain, bool test, int foregroundPid)
		{
			_totals.Received++;
			if (foregroundPid <= 0 || pid != foregroundPid)
			{
				return;
			}
			_totals.Foreground++;
			if (test)
			{
				_totals.Tests++;
				return;
			}
			if (timeMs <= _settledMs)
			{
				_totals.Late++;
				return;
			}
			// 多半按时间顺序到达，从队尾往前找插入位置
			int at = _pending.Count;
			while (at > 0 && _pending[at - 1].TimeMs > timeMs)
			{
				at--;
			}
			_pending.Insert(at, new Sample { TimeMs = timeMs, Pid = pid, Tid = tid, SwapChain = swapChain });
		}

		/// <summary>每个决策周期调用：前台进程换了就从头统计；结算比 now 早 ReorderMs 以上的 Present。</summary>
		public void Flush(double now, int foregroundPid)
		{
			if (foregroundPid != _pid)
			{
				Restart(foregroundPid);
			}
			double limit = now - ReorderMs;
			int n = 0;
			while (n < _pending.Count && _pending[n].TimeMs <= limit)
			{
				Settle(_pending[n]);
				n++;
			}
			if (n > 0)
			{
				_pending.RemoveRange(0, n);
			}
		}

		/// <summary>换了前台进程：交换链、基线、待结算的与最近的帧间隔都清掉（不同进程的帧混在一起没有意义）。</summary>
		private void Restart(int pid)
		{
			_pid = pid;
			_chains.Clear();
			_hasMain = false;
			_pending.Clear();
			_warm = 0;
			_baseline = 0.0;
			_head = 0;
			_count = 0;
		}

		private void Settle(Sample s)
		{
			_settledMs = s.TimeMs;
			if (s.Pid != _pid)
			{
				return;
			}
			Chain chain;
			if (!_chains.TryGetValue(s.SwapChain, out chain))
			{
				chain = new Chain();
				_chains.Add(s.SwapChain, chain);
			}
			chain.Count++;
			double last = chain.LastMs;
			chain.LastMs = s.TimeMs;
			if (!_hasMain)
			{
				_main = s.SwapChain;
				_hasMain = true;
			}
			if (s.SwapChain != _main || last < 0.0)
			{
				return;
			}
			double interval = s.TimeMs - last;
			if (interval > PauseMs)
			{
				_totals.Pauses++;
				_warm = 0;
				return;
			}
			Record(interval, s);
		}

		/// <summary>记一个帧间隔：最近的帧间隔、这一秒的统计、是否突增，再更新基线。</summary>
		private void Record(double interval, Sample s)
		{
			_intervals[_head] = (float)interval;
			_ends[_head] = s.TimeMs;
			_head = (_head + 1) % WindowCapacity;
			if (_count < WindowCapacity)
			{
				_count++;
			}
			_second.Frames++;
			if (interval > _second.MaxMs)
			{
				_second.MaxMs = interval;
			}
			if (_warm >= WarmFrames && interval >= Math.Max(HitchFactor * _baseline, HitchMinMs))
			{
				_second.Hitches++;
				_totals.Hitches++;
				_lastHitch = new FrameHitch { TimeMs = s.TimeMs, IntervalMs = interval, BaselineMs = _baseline, Pid = s.Pid, Tid = s.Tid };
				HitchFound?.Invoke(_lastHitch);
			}
			if (_warm == 0)
			{
				_baseline = interval;
			}
			else
			{
				_baseline += (Math.Min(interval, 2.0 * _baseline) - _baseline) * Math.Min(1.0, interval / BaselineTauMs);
			}
			_warm++;
		}

		/// <summary>取出这一秒的统计（快照时调用），并按这一秒各交换链的次数重选主交换链、清掉久不出帧的交换链。</summary>
		public FrameSecond TakeSecond(double now)
		{
			FrameSecond second = _second;
			_second = new FrameSecond();
			int best = 0;
			_staleChains.Clear();
			foreach (KeyValuePair<ulong, Chain> kv in _chains)
			{
				if (kv.Value.Count > best)
				{
					best = kv.Value.Count;
					_main = kv.Key;
					_hasMain = true;
				}
				kv.Value.Count = 0;
				if (now - kv.Value.LastMs > ChainForgetMs)
				{
					_staleChains.Add(kv.Key);
				}
			}
			foreach (ulong key in _staleChains)
			{
				_chains.Remove(key);
				if (_hasMain && key == _main)
				{
					_hasMain = false;
				}
			}
			return second;
		}

		/// <summary>最近 WindowMs 内结算的帧间隔（毫秒，按时间先后）。</summary>
		public float[] CopyWindow(double now)
		{
			int oldest = (_head - _count + WindowCapacity) % WindowCapacity;
			int skip = 0;
			while (skip < _count && _ends[(oldest + skip) % WindowCapacity] < now - WindowMs)
			{
				skip++;
			}
			float[] result = new float[_count - skip];
			for (int k = 0; k < result.Length; k++)
			{
				result[k] = _intervals[(oldest + skip + k) % WindowCapacity];
			}
			return result;
		}

		private struct Sample
		{
			public double TimeMs;

			public int Pid;

			public int Tid;

			public ulong SwapChain;
		}

		/// <summary>一个交换链：上一次 Present 的时刻（-1 为还没有）与这一秒的次数。</summary>
		private sealed class Chain
		{
			public double LastMs = -1.0;

			public int Count;
		}
	}
}
