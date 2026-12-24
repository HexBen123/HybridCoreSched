using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace HybridCoreSched
{
	/// <summary>
	/// 线程放置：None = 交给 Windows，Big = 只在 P 核（bigNoSmt 打开时前台进程的线程为各 P 核主线程 + E 核，其中基础优先级高于同进程其它线程的关键线程只用各 P 核主线程，
	/// B 池为全部 P 核 + E 核，见 BigSetKind），
	/// Small = 一个小核簇（共享 L2 的一组 E/LPE 核）：硬限定只在该簇；软限定为该簇 + 全部 P 核（不进别的小核簇，簇里忙时 Windows 仍可立即用 P 核），
	/// Fence = 全部核心去掉关键线程的主核（非前台进程跑到过主核上的线程，其余仍交给 Windows）。
	/// 有前台关键线程时，P 核放置与软限定（关键线程自己除外）再去掉关键线程的主核：平时整个核，前台进程自己把 P 核用忙了时只去掉主线程。
	/// </summary>
	internal enum Placement
	{
		None,
		Big,
		Small,
		Fence
	}

	/// <summary>P 核放置（Placement.Big）用的集合。</summary>
	internal enum BigSetKind
	{
		/// <summary>全部 P 核。</summary>
		P,

		/// <summary>各 P 核主线程 + E 核（bigNoSmt，只在超线程开启、有 E 核时有）。</summary>
		NoSmt,

		/// <summary>
		/// 只有各 P 核主线程（不含 E 核）：bigNoSmt 打开时、基础优先级高于同进程其它忙线程的前台关键线程用（与 bigNoSmt 集合同在）。
		/// 主线程都忙时 Windows 不能去 E 核，按优先级抢占它主核上优先级更低的线程。
		/// </summary>
		Primaries,

		/// <summary>B 池：全部 P 核 + E 核（没有 E 核时为 LPE 核），P 核忙时前台进程的非关键线程用。</summary>
		PoolB
	}

	internal enum ActResult
	{
		Ok,

		/// <summary>线程已退出（OpenThread 返回 ERROR_INVALID_PARAMETER）。</summary>
		Gone,

		/// <summary>程序自己设置了线程或进程的 CPU Set，不接管。</summary>
		AppManaged,

		/// <summary>受保护进程的线程：打不开，或打开后读取/设置 CPU Set 被拒绝（ERROR_ACCESS_DENIED）。</summary>
		Denied,

		Failed
	}

	/// <summary>
	/// 用线程 CPU Set（SetThreadSelectedCpuSets）把线程放到 P 核或某个小核簇（硬限定 = 只在簇里，软限定 = 簇 + P 核），或只去掉关键线程的主核，
	/// 清除后回到进程默认（交给 Windows）。CPU Set 是与电源管理兼容的“软”亲和性，不改变线程 QoS 与频率策略；程序自己设置过的线程/进程 CPU Set 不覆盖，
	/// 只有上次运行没有正常停止时，才接管停止前就有的线程上与本服务的集合相同的 CPU Set（上次的残留）。
	/// P 核上的线程另设理想处理器（主核），让 Windows 优先把它放回同一个 P 核（私有 L2 保持热）；交还、离开 P 核或分不到主核时还原原来的理想处理器。
	/// 只记录由本服务设置过的线程，服务停止时全部清除/还原；停止后（ReleaseAll 之后）不再设置。
	/// </summary>
	internal sealed class PlacementActuator
	{
		private readonly uint[] _bigSet;

		/// <summary>全部 P 核的逻辑处理器序号（去掉关键线程主核的 P 核集合由它生成）。</summary>
		private readonly int[] _bigLps;

		/// <summary>去掉关键线程主核后的 P 核集合，按掩码缓存；只在 ETW 线程上（决策层）使用。</summary>
		private readonly Dictionary<ulong, uint[]> _bigWithout = new Dictionary<ulong, uint[]>();

		/// <summary>
		/// bigNoSmt 打开时前台进程的线程放到 P 核用的集合：各 P 核的主线程（SmtIndex 0）+ 全部 E 核（不含 LPE）。P 核主线程都忙时 Windows 用 E 核，
		/// 而不是 P 核的超线程兄弟（Intel 混合架构的调度顺序：P 核 → E 核 → 最后才用超线程兄弟；按 Intel 的设计，E 核比两个超线程都忙时的一个超线程快）。
		/// 只在超线程开启且有 E 核时有，否则为 null；不论配置开没开都建立，上次运行留下的这种放置也能接管。
		/// </summary>
		private readonly uint[] _bigNoSmtSet;

		/// <summary>
		/// 各 P 核的主线程（SmtIndex 0，不含 E 核）：bigNoSmt 打开时基础优先级高于同进程其它忙线程的前台关键线程用，与 bigNoSmt 集合同在（否则为 null）。
		/// 关键线程自己的集合不去掉任何核，只有这一个完整集合。
		/// </summary>
		private readonly uint[] _primarySet;

		/// <summary>bigNoSmt 集合里的逻辑处理器序号（去掉关键线程主核的集合由它生成），以及各逻辑处理器的 CPU Set ID。</summary>
		private readonly int[] _noSmtLps;

		private readonly uint[] _cpuSetIdOf;

		/// <summary>bigNoSmt 集合与其中 E 核的 CPU Set ID（接管上次残留时认去掉了部分 P 核主线程的集合）。</summary>
		private readonly HashSet<uint> _noSmtIds = new HashSet<uint>();

		private readonly HashSet<uint> _noSmtEIds = new HashSet<uint>();

		/// <summary>去掉部分 P 核主线程（前台关键线程的主核）后的 bigNoSmt 集合，按掩码缓存；只在 ETW 线程上（决策层）使用。</summary>
		private readonly Dictionary<ulong, uint[]> _noSmtWithout = new Dictionary<ulong, uint[]>();

		/// <summary>
		/// B 池集合：全部 P 核 + 全部 E 核（没有 E 核时为全部 LPE 核，与交互线程能用的小核一致）。P 核都忙时 Windows 用小核，线程不在 P 核上排队。
		/// 没有小核时为 null；不论配置开没开都建立，上次运行留下的这种放置也能接管。
		/// </summary>
		private readonly uint[] _poolBSet;

		/// <summary>B 池集合里的逻辑处理器序号与 CPU Set ID（去掉关键线程主核的集合由它生成，接管上次残留时认这些变体），以及去掉后的集合（按掩码缓存）。</summary>
		private readonly int[] _poolBLps;

		private readonly HashSet<uint> _poolBIds = new HashSet<uint>();

		private readonly Dictionary<ulong, uint[]> _poolBWithout = new Dictionary<ulong, uint[]>();

		/// <summary>B 池集合里的小核类型（E，没有 E 核时为 LPE）。</summary>
		private readonly CoreKind _poolBSmallKind;

		/// <summary>B 池集合就是全部逻辑处理器（没有 LPE 或只有 LPE 的处理器上）。</summary>
		private readonly bool _poolBIsAll;

		/// <summary>放置用的小核簇集合（序号与决策层的簇一致）。</summary>
		private readonly uint[][] _clusterSets;

		/// <summary>各放置簇的软限定集合（簇 + 全部 P 核）；与全部核心相同（只有一个小核簇且没有别的小核）时为 null，不需要设置。</summary>
		private readonly uint[][] _softSets;

		/// <summary>各放置簇软限定集合的逻辑处理器序号，以及去掉关键线程主核后的软限定集合（按掩码缓存，只在 ETW 线程上使用）。</summary>
		private readonly int[][] _softLps;

		private readonly Dictionary<ulong, uint[]>[] _softWithout;

		/// <summary>
		/// 接管上次残留时认去掉关键线程主核的集合用：全部 P 核与各簇软限定集合的 CPU Set ID、各簇的 ID、P 核主线程的 ID、
		/// 超线程兄弟 → 同一核主线程的 ID，以及最多去掉的核数（关键线程上限，P 核数的一半）。
		/// </summary>
		private readonly HashSet<uint> _bigIds = new HashSet<uint>();

		private readonly HashSet<uint>[] _softIds;

		private readonly HashSet<uint>[] _clusterIds;

		private readonly HashSet<uint> _primaryIds = new HashSet<uint>();

		private readonly Dictionary<uint, uint> _primaryOf = new Dictionary<uint, uint>();

		private readonly int _maxReservedCores;

		/// <summary>全部逻辑处理器的序号与 CPU Set ID（Fence：全部核心去掉关键线程的主核），以及去掉后的集合（按掩码缓存，只在 ETW 线程上使用）。</summary>
		private readonly int[] _allLps;

		private readonly HashSet<uint> _allIds = new HashSet<uint>();

		private readonly Dictionary<ulong, uint[]> _allWithout = new Dictionary<ulong, uint[]>();

		/// <summary>
		/// 接管上次残留的界限（FILETIME，UTC）：上次运行没有正常停止时为本次启动的时刻，只接管在它之前创建的线程上与本服务集合相同的 CPU Set；
		/// 上次正常停止（或本次开机后没运行过）时为 0，不接管，线程已有的 CPU Set 都当作程序自己设的。
		/// </summary>
		private readonly long _adoptBefore;

		/// <summary>服务正在停止（ReleaseAll 已开始）：不再设置放置与理想处理器，ETW 线程没有按时退出时也不会在清除之后又放置。</summary>
		private bool _closed;

		private readonly Dictionary<int, Placement> _placed = new Dictionary<int, Placement>();

		/// <summary>设置过理想处理器的线程 → 设置前的理想处理器（还原用）。</summary>
		private readonly Dictionary<int, NativeMethods.PROCESSOR_NUMBER> _ideal = new Dictionary<int, NativeMethods.PROCESSOR_NUMBER>();

		/// <summary>进程是否设置了默认 CPU Set（程序自己管理放置），按 PID 缓存，进程退出时移除。</summary>
		private readonly Dictionary<int, bool> _processDefaults = new Dictionary<int, bool>();

		private readonly object _sync = new object();

		/// <summary>
		/// clusters 为放置用的小核簇（CpuTopology.SmallClusters），序号与决策层一致；adoptBefore 为接管上次残留的界限（见 _adoptBefore，0 为不接管）。
		/// </summary>
		public PlacementActuator(CpuTopology topology, CacheCluster[] clusters, long adoptBefore)
		{
			_adoptBefore = adoptBefore;
			List<uint> big = new List<uint>();
			List<int> bigLps = new List<int>();
			List<uint> noSmt = new List<uint>();
			List<int> noSmtLps = new List<int>();
			List<uint> primaries = new List<uint>();
			List<int> eLps = new List<int>();
			List<int> lpeLps = new List<int>();
			bool hasE = false;
			_cpuSetIdOf = new uint[topology.Cpus.Length];
			_allLps = new int[topology.Cpus.Length];
			foreach (LogicalCpu c in topology.Cpus)
			{
				_cpuSetIdOf[c.Index] = c.CpuSetId;
				_allLps[c.Index] = c.Index;
				_allIds.Add(c.CpuSetId);
				if (c.Kind != CoreKind.Performance)
				{
					(c.Kind == CoreKind.Efficient ? eLps : lpeLps).Add(c.Index);
				}
				if (c.Kind == CoreKind.Performance)
				{
					big.Add(c.CpuSetId);
					bigLps.Add(c.Index);
					_bigIds.Add(c.CpuSetId);
					if (c.SmtIndex == 0)
					{
						_primaryIds.Add(c.CpuSetId);
						primaries.Add(c.CpuSetId);
					}
					else if (c.CoreId >= 0 && c.CoreId < topology.Cores.Length && topology.Cores[c.CoreId].Length > 0)
					{
						_primaryOf[c.CpuSetId] = topology.Cpus[topology.Cores[c.CoreId][0]].CpuSetId;
					}
				}
				if ((c.Kind == CoreKind.Performance && c.SmtIndex == 0) || c.Kind == CoreKind.Efficient)
				{
					noSmt.Add(c.CpuSetId);
					noSmtLps.Add(c.Index);
					_noSmtIds.Add(c.CpuSetId);
					if (c.Kind == CoreKind.Efficient)
					{
						_noSmtEIds.Add(c.CpuSetId);
						hasE = true;
					}
				}
			}
			_bigSet = big.ToArray();
			_bigLps = bigLps.ToArray();
			_bigNoSmtSet = topology.SmtActive && hasE ? noSmt.ToArray() : null;
			_primarySet = _bigNoSmtSet != null ? primaries.ToArray() : null;
			_noSmtLps = noSmtLps.ToArray();
			// B 池的小核与交互线程能用的小核一致：有 E 核时只用 E 核（没有 L3 的 LPE 与 P/E 上的线程共享数据要经内存）
			List<int> poolSmall = eLps.Count > 0 ? eLps : lpeLps;
			_poolBSmallKind = eLps.Count > 0 ? CoreKind.Efficient : CoreKind.LowPowerEfficient;
			List<int> poolLps = new List<int>(bigLps);
			poolLps.AddRange(poolSmall);
			_poolBLps = poolLps.ToArray();
			if (poolSmall.Count > 0 && bigLps.Count > 0)
			{
				_poolBSet = new uint[_poolBLps.Length];
				for (int k = 0; k < _poolBLps.Length; k++)
				{
					_poolBSet[k] = _cpuSetIdOf[_poolBLps[k]];
					_poolBIds.Add(_poolBSet[k]);
				}
				_poolBIsAll = _poolBSet.Length == topology.Cpus.Length;
			}
			_maxReservedCores = topology.PCores / 2;
			List<uint[]> sets = new List<uint[]>();
			List<uint[]> softSets = new List<uint[]>();
			_softLps = new int[clusters.Length][];
			_softWithout = new Dictionary<ulong, uint[]>[clusters.Length];
			_softIds = new HashSet<uint>[clusters.Length];
			_clusterIds = new HashSet<uint>[clusters.Length];
			for (int k = 0; k < clusters.Length; k++)
			{
				uint[] set = SetOf(topology, clusters[k].Lps);
				uint[] soft = SoftSetOf(topology, clusters[k].Lps);
				sets.Add(set);
				softSets.Add(soft);
				List<int> softLps = new List<int>(clusters[k].Lps);
				softLps.AddRange(_bigLps);
				_softLps[k] = softLps.ToArray();
				_softWithout[k] = new Dictionary<ulong, uint[]>();
				_clusterIds[k] = new HashSet<uint>(set);
				_softIds[k] = soft != null ? new HashSet<uint>(soft) : null;
			}
			_clusterSets = sets.ToArray();
			_softSets = softSets.ToArray();
		}

		private static uint[] SetOf(CpuTopology topology, int[] lps)
		{
			uint[] set = new uint[lps.Length];
			for (int k = 0; k < lps.Length; k++)
			{
				set[k] = topology.Cpus[lps[k]].CpuSetId;
			}
			return set;
		}

		/// <summary>簇 + 全部 P 核；等于全部核心时返回 null。</summary>
		private static uint[] SoftSetOf(CpuTopology topology, int[] lps)
		{
			List<uint> set = new List<uint>();
			foreach (LogicalCpu c in topology.Cpus)
			{
				if (c.Kind == CoreKind.Performance || Array.IndexOf(lps, c.Index) >= 0)
				{
					set.Add(c.CpuSetId);
				}
			}
			return set.Count < topology.Cpus.Length ? set.ToArray() : null;
		}

		/// <summary>该簇的软限定是否有约束（有别的小核簇或 LPE 时才有）。</summary>
		public bool HasSoftSet(int cluster)
		{
			return cluster >= 0 && cluster < _softSets.Length && _softSets[cluster] != null;
		}

		/// <summary>是否有哪个簇的软限定有约束（单簇且没有 LPE 的处理器上都没有）。</summary>
		public bool AnySoftSet
		{
			get { return Array.Exists(_softSets, set => set != null); }
		}

		/// <summary>bigNoSmt 的集合（各 P 核主线程 + E 核）是否可用：超线程开启且有 E 核。</summary>
		public bool HasNoSmtSet
		{
			get { return _bigNoSmtSet != null; }
		}

		/// <summary>B 池的集合（全部 P 核 + E 核，没有 E 核时为 LPE 核）是否可用：有 P 核也有小核。</summary>
		public bool HasPoolBSet
		{
			get { return _poolBSet != null; }
		}

		/// <summary>P 核放置的这种集合里有小核（bigNoSmt、B 池）：P 核都忙时线程会跑到小核上。</summary>
		public static bool WithSmall(BigSetKind kind)
		{
			return kind == BigSetKind.NoSmt || kind == BigSetKind.PoolB;
		}

		/// <summary>B 池集合里的小核类型。</summary>
		public CoreKind PoolBSmallKind
		{
			get { return _poolBSmallKind; }
		}

		/// <summary>B 池集合就是全部逻辑处理器（不去掉关键线程的主核时等于不限定，只留主核的理想处理器）。</summary>
		public bool PoolBIsAll
		{
			get { return _poolBIsAll; }
		}

		public int LastError { get; private set; }

		/// <summary>
		/// 放到 P 核（cluster、soft 忽略；集合按 bigSet，本机没有那种集合时仍用全部 P 核）、指定小核簇（soft = 簇 + P 核的软限定，bigSet 忽略），
		/// 或全部核心去掉 excludedLps（Fence；掩码为 0 时等于不限定，清除）；P 核放置与软限定也去掉 excludedLps（逻辑处理器序号的位掩码，前台关键线程的主核）里的
		/// P 核逻辑处理器，硬限定不受影响。离开 P 核时还原理想处理器。服务正在停止时不设置，返回 Failed。
		/// </summary>
		public ActResult Place(int tid, int pid, Placement target, int cluster, bool soft, BigSetKind bigSet, ulong excludedLps)
		{
			uint[] set = SetFor(target, cluster, soft, bigSet, excludedLps);
			if (set == null || set.Length == 0)
			{
				return Clear(tid);
			}
			if (pid > 0 && ProcessHasDefaultCpuSets(pid))
			{
				return ActResult.AppManaged;
			}
			IntPtr handle = NativeMethods.OpenThread(NativeMethods.THREAD_SET_LIMITED_INFORMATION | NativeMethods.THREAD_QUERY_LIMITED_INFORMATION, false, (uint)tid);
			if (handle == IntPtr.Zero)
			{
				return OpenFailure(Marshal.GetLastWin32Error());
			}
			try
			{
				// 设置与记录在同一把锁里：停止服务时（ReleaseAll）要么这次设置已经记下、跟着一起清除，要么这次就不设置
				lock (_sync)
				{
					if (_closed)
					{
						return ActResult.Failed;
					}
					if (!_placed.ContainsKey(tid))
					{
						ActResult existing = CheckExisting(handle);
						if (existing != ActResult.Ok)
						{
							return existing;
						}
					}
					if (!NativeMethods.SetThreadSelectedCpuSets(handle, set, (uint)set.Length))
					{
						return CallFailure(Marshal.GetLastWin32Error());
					}
					_placed[tid] = target;
				}
			}
			finally
			{
				NativeMethods.CloseHandle(handle);
			}
			if (target != Placement.Big)
			{
				RestoreIdeal(tid);
			}
			return ActResult.Ok;
		}

		/// <summary>放置对应的集合；交给 Windows、没有这个簇或 Fence 不去掉任何核时为 null（清除）。</summary>
		private uint[] SetFor(Placement target, int cluster, bool soft, BigSetKind bigSet, ulong excludedLps)
		{
			switch (target)
			{
			case Placement.Big:
				return BigSetOf(bigSet, excludedLps);
			case Placement.Small:
				return cluster >= 0 && cluster < _clusterSets.Length ? (soft ? SoftSet(cluster, excludedLps) : _clusterSets[cluster]) : null;
			case Placement.Fence:
				return excludedLps != 0 ? Without(_allWithout, _allLps, excludedLps) : null;
			default:
				return null;
			}
		}

		/// <summary>
		/// P 核放置的集合：按种类取（本机没有 bigNoSmt / B 池集合时用全部 P 核），再去掉 excludedLps 里的 P 核逻辑处理器；
		/// 只用各 P 核主线程的是关键线程自己的集合，不去掉核（excludedLps 为 0）。
		/// </summary>
		private uint[] BigSetOf(BigSetKind kind, ulong excludedLps)
		{
			switch (kind)
			{
			case BigSetKind.NoSmt:
				return _bigNoSmtSet != null ? NoSmtSet(excludedLps) : BigSet(excludedLps);
			case BigSetKind.Primaries:
				return _primarySet != null ? _primarySet : BigSet(excludedLps);
			case BigSetKind.PoolB:
				return _poolBSet != null ? PoolBSet(excludedLps) : BigSet(excludedLps);
			default:
				return BigSet(excludedLps);
			}
		}

		/// <summary>
		/// bigNoSmt 集合去掉 excludedLps（逻辑处理器序号的位掩码）里的 P 核主线程，0 为完整集合；同一掩码复用同一数组。
		/// 有超线程又有 E 核的处理器逻辑处理器不超过 32 个，序号 64 以上不会被去掉。
		/// </summary>
		private uint[] NoSmtSet(ulong excludedLps)
		{
			return excludedLps == 0 ? _bigNoSmtSet : Without(_noSmtWithout, _noSmtLps, excludedLps);
		}

		/// <summary>B 池集合去掉 excludedLps 里的 P 核逻辑处理器（关键线程的主核），0 为完整集合；序号 64 以上不会被去掉。</summary>
		private uint[] PoolBSet(ulong excludedLps)
		{
			return excludedLps == 0 ? _poolBSet : Without(_poolBWithout, _poolBLps, excludedLps);
		}

		/// <summary>全部 P 核去掉 excludedLps 里的 P 核逻辑处理器（关键线程的主核：整个核，或只有主线程），0 为全部 P 核。</summary>
		private uint[] BigSet(ulong excludedLps)
		{
			return excludedLps == 0 ? _bigSet : Without(_bigWithout, _bigLps, excludedLps);
		}

		/// <summary>簇的软限定集合（簇 + 全部 P 核）去掉 excludedLps 里的 P 核逻辑处理器；这个簇没有软限定集合时为 null。</summary>
		private uint[] SoftSet(int cluster, ulong excludedLps)
		{
			uint[] full = _softSets[cluster];
			return excludedLps == 0 || full == null ? full : Without(_softWithout[cluster], _softLps[cluster], excludedLps);
		}

		/// <summary>lps 去掉掩码里的逻辑处理器后的 CPU Set ID，按掩码缓存在 cache 里（同一掩码复用同一数组）。</summary>
		private uint[] Without(Dictionary<ulong, uint[]> cache, int[] lps, ulong excludedLps)
		{
			uint[] set;
			if (!cache.TryGetValue(excludedLps, out set))
			{
				List<uint> ids = new List<uint>(lps.Length);
				foreach (int lp in lps)
				{
					if (lp >= 64 || (excludedLps & (1UL << lp)) == 0)
					{
						ids.Add(_cpuSetIdOf[lp]);
					}
				}
				set = ids.ToArray();
				cache.Add(excludedLps, set);
			}
			return set;
		}

		/// <summary>
		/// 清除线程的 CPU Set 选择（交还 Windows）并还原理想处理器。线程已退出同样视为完成；
		/// 清除失败时保留记录，停止服务时（ReleaseAll）再清一次，不让线程一直留在本服务设的 CPU Set 里。
		/// </summary>
		public ActResult Clear(int tid)
		{
			RestoreIdeal(tid);
			ActResult result = ClearCore(tid);
			if (result != ActResult.Failed)
			{
				lock (_sync)
				{
					_placed.Remove(tid);
				}
			}
			return result;
		}

		/// <summary>
		/// 把线程的理想处理器设为 lp（P 核主核的主线程）。只记下第一次设置前的原值，之后改主核不覆盖它。
		/// 受保护进程的线程打不开 THREAD_SET_INFORMATION，返回 Denied，只保留 CPU Set 放置。服务正在停止时不设置，返回 Failed（同 Place）。
		/// </summary>
		public ActResult SetIdeal(int tid, LogicalCpu lp)
		{
			IntPtr handle = NativeMethods.OpenThread(NativeMethods.THREAD_SET_INFORMATION, false, (uint)tid);
			if (handle == IntPtr.Zero)
			{
				return OpenFailure(Marshal.GetLastWin32Error());
			}
			try
			{
				NativeMethods.PROCESSOR_NUMBER ideal = new NativeMethods.PROCESSOR_NUMBER { Group = lp.Group, Number = lp.Number };
				NativeMethods.PROCESSOR_NUMBER previous;
				lock (_sync)
				{
					if (_closed)
					{
						return ActResult.Failed;
					}
					if (!NativeMethods.SetThreadIdealProcessorEx(handle, ref ideal, out previous))
					{
						return CallFailure(Marshal.GetLastWin32Error());
					}
					if (!_ideal.ContainsKey(tid))
					{
						_ideal[tid] = previous;
					}
				}
				return ActResult.Ok;
			}
			finally
			{
				NativeMethods.CloseHandle(handle);
			}
		}

		/// <summary>
		/// 线程的基础优先级（进程优先级类 + 线程相对优先级，按微软 Scheduling Priorities 的对照表），读不到为 -1。不含 Windows 的临时提升：
		/// CSwitch 里的是当前优先级，线程醒来、窗口收到输入时会被临时抬高，每用完一个时间片降一级，醒得勤的普通线程大部分时间都高于 8。
		/// classes 缓存调用者这一次已读过的进程优先级类（同一进程的线程只读一次）。
		/// </summary>
		public static int BasePriority(int pid, int tid, Dictionary<int, uint> classes)
		{
			uint priorityClass = ProcessPriorityClass(pid, classes);
			if (priorityClass == 0)
			{
				return -1;
			}
			IntPtr thread = NativeMethods.OpenThread(NativeMethods.THREAD_QUERY_LIMITED_INFORMATION, false, (uint)tid);
			if (thread == IntPtr.Zero)
			{
				return -1;
			}
			int relative;
			try
			{
				relative = NativeMethods.GetThreadPriority(thread);
			}
			finally
			{
				NativeMethods.CloseHandle(thread);
			}
			return relative == NativeMethods.THREAD_PRIORITY_ERROR_RETURN ? -1 : BaseOf(priorityClass, relative);
		}

		/// <summary>进程的优先级类（读过的取 classes 里的），读不到为 0。</summary>
		public static uint ProcessPriorityClass(int pid, Dictionary<int, uint> classes)
		{
			uint priorityClass;
			if (classes.TryGetValue(pid, out priorityClass))
			{
				return priorityClass;
			}
			priorityClass = 0;
			IntPtr process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
			if (process != IntPtr.Zero)
			{
				try
				{
					priorityClass = NativeMethods.GetPriorityClass(process);
				}
				finally
				{
					NativeMethods.CloseHandle(process);
				}
			}
			classes[pid] = priorityClass;
			return priorityClass;
		}

		/// <summary>优先级类与线程相对优先级（-2..2、IDLE、TIME_CRITICAL，实时类另有 -7..6）对应的基础优先级；不认识的优先级类为 -1。</summary>
		public static int BaseOf(uint priorityClass, int relative)
		{
			int classBase;
			switch (priorityClass)
			{
			case NativeMethods.IDLE_PRIORITY_CLASS:
				classBase = 4;
				break;
			case NativeMethods.BELOW_NORMAL_PRIORITY_CLASS:
				classBase = 6;
				break;
			case NativeMethods.NORMAL_PRIORITY_CLASS:
				classBase = 8;
				break;
			case NativeMethods.ABOVE_NORMAL_PRIORITY_CLASS:
				classBase = 10;
				break;
			case NativeMethods.HIGH_PRIORITY_CLASS:
				classBase = 13;
				break;
			case NativeMethods.REALTIME_PRIORITY_CLASS:
				classBase = 24;
				break;
			default:
				return -1;
			}
			bool realtime = priorityClass == NativeMethods.REALTIME_PRIORITY_CLASS;
			if (relative == NativeMethods.THREAD_PRIORITY_IDLE)
			{
				return realtime ? 16 : 1;
			}
			if (relative == NativeMethods.THREAD_PRIORITY_TIME_CRITICAL)
			{
				return realtime ? 31 : 15;
			}
			int value = classBase + relative;
			return realtime ? Math.Max(16, Math.Min(31, value)) : Math.Max(1, Math.Min(15, value));
		}

		/// <summary>读线程现在的理想处理器（核对主核是否还是本服务设的）；线程已退出、打不开或读取失败时返回 false。</summary>
		public bool GetIdeal(int tid, out NativeMethods.PROCESSOR_NUMBER ideal)
		{
			ideal = default(NativeMethods.PROCESSOR_NUMBER);
			IntPtr handle = NativeMethods.OpenThread(NativeMethods.THREAD_QUERY_LIMITED_INFORMATION, false, (uint)tid);
			if (handle == IntPtr.Zero)
			{
				return false;
			}
			try
			{
				return NativeMethods.GetThreadIdealProcessorEx(handle, out ideal);
			}
			finally
			{
				NativeMethods.CloseHandle(handle);
			}
		}

		/// <summary>
		/// 还原本服务设置过的理想处理器（线程已退出或打不开时只移除记录）：离开 P 核、服务停止时，以及 P 核线程分不到主核时
		/// （Windows 建线程时按进程轮流分的理想处理器，不再和别的线程挤同一个旧主核）。
		/// </summary>
		public void RestoreIdeal(int tid)
		{
			NativeMethods.PROCESSOR_NUMBER previous;
			lock (_sync)
			{
				if (!_ideal.TryGetValue(tid, out previous))
				{
					return;
				}
				_ideal.Remove(tid);
			}
			IntPtr handle = NativeMethods.OpenThread(NativeMethods.THREAD_SET_INFORMATION, false, (uint)tid);
			if (handle == IntPtr.Zero)
			{
				return;
			}
			try
			{
				NativeMethods.PROCESSOR_NUMBER unused;
				NativeMethods.SetThreadIdealProcessorEx(handle, ref previous, out unused);
			}
			finally
			{
				NativeMethods.CloseHandle(handle);
			}
		}

		/// <summary>线程已退出或 ID 被复用，只从记录中移除。</summary>
		public void Forget(int tid)
		{
			lock (_sync)
			{
				_placed.Remove(tid);
				_ideal.Remove(tid);
			}
		}

		public void ForgetProcess(int pid)
		{
			lock (_sync)
			{
				_processDefaults.Remove(pid);
			}
		}

		/// <summary>服务停止：清除所有放置，还原所有理想处理器；之后不再设置（见 _closed）。</summary>
		public int ReleaseAll()
		{
			int[] tids;
			int[] ideals;
			lock (_sync)
			{
				_closed = true;
				tids = new int[_placed.Count];
				_placed.Keys.CopyTo(tids, 0);
				_placed.Clear();
				ideals = new int[_ideal.Count];
				_ideal.Keys.CopyTo(ideals, 0);
			}
			foreach (int tid in ideals)
			{
				RestoreIdeal(tid);
			}
			int released = 0;
			foreach (int tid in tids)
			{
				if (ClearCore(tid) != ActResult.Failed)
				{
					released++;
				}
			}
			return released;
		}

		private ActResult ClearCore(int tid)
		{
			IntPtr handle = NativeMethods.OpenThread(NativeMethods.THREAD_SET_LIMITED_INFORMATION, false, (uint)tid);
			if (handle == IntPtr.Zero)
			{
				return OpenFailure(Marshal.GetLastWin32Error());
			}
			try
			{
				if (!NativeMethods.SetThreadSelectedCpuSets(handle, null, 0))
				{
					return CallFailure(Marshal.GetLastWin32Error());
				}
				return ActResult.Ok;
			}
			finally
			{
				NativeMethods.CloseHandle(handle);
			}
		}

		private ActResult OpenFailure(int error)
		{
			if (error == NativeMethods.ERROR_INVALID_PARAMETER)
			{
				return ActResult.Gone;
			}
			if (error == NativeMethods.ERROR_ACCESS_DENIED)
			{
				return ActResult.Denied;
			}
			LastError = error;
			return ActResult.Failed;
		}

		/// <summary>线程打开了，但读取/设置被拒绝（受保护进程只放行有限访问）：同样按受保护进程处理。</summary>
		private ActResult CallFailure(int error)
		{
			if (error == NativeMethods.ERROR_ACCESS_DENIED)
			{
				return ActResult.Denied;
			}
			LastError = error;
			return ActResult.Failed;
		}

		/// <summary>
		/// 线程已有 CPU Set 选择（没有的直接放置）。只有上次运行没有正常停止时（_adoptBefore 不为 0），本次启动前就有的线程上、与本服务现在会设的某个集合相同的
		/// （P 核、bigNoSmt、各 P 核主线程、B 池、某个小核簇的硬/软限定、全部核心去掉关键线程主核，以及去掉关键线程主核的变体）才当作上次的残留接管；
		/// 其余都是程序自己设置的，不覆盖。不这样限定的话，程序自己设的“只用 P 核”“只用 E 核”“避开某个核”恰好和本服务的集合一样时会被改掉，交还时还会被清空。
		/// </summary>
		private ActResult CheckExisting(IntPtr handle)
		{
			uint required;
			if (NativeMethods.GetThreadSelectedCpuSets(handle, null, 0, out required))
			{
				return required == 0 ? ActResult.Ok : ActResult.AppManaged;
			}
			int error = Marshal.GetLastWin32Error();
			if (error != NativeMethods.ERROR_INSUFFICIENT_BUFFER || required == 0)
			{
				return CallFailure(error);
			}
			if (_adoptBefore == 0 || !CreatedBefore(handle, _adoptBefore))
			{
				return ActResult.AppManaged;
			}
			uint[] ids = new uint[required];
			if (!NativeMethods.GetThreadSelectedCpuSets(handle, ids, (uint)ids.Length, out required))
			{
				return CallFailure(Marshal.GetLastWin32Error());
			}
			return IsOurSet(ids, (int)required) ? ActResult.Ok : ActResult.AppManaged;
		}

		/// <summary>线程创建于 limit（FILETIME，UTC）之前；读不到创建时间时为 false（不接管）。</summary>
		private static bool CreatedBefore(IntPtr handle, long limit)
		{
			long creation;
			long exit;
			long kernel;
			long user;
			return NativeMethods.GetThreadTimes(handle, out creation, out exit, out kernel, out user) && creation < limit;
		}

		/// <summary>集合与本服务现在会设的某个集合相同（含去掉关键线程主核的变体，见 CheckExisting）。</summary>
		private bool IsOurSet(uint[] ids, int count)
		{
			if (SameSet(ids, count, _bigSet) || (_bigNoSmtSet != null && IsNoSmtSet(ids, count)) || (_primarySet != null && SameSet(ids, count, _primarySet)) ||
				IsReservedVariant(ids, count, _bigIds, null) || IsReservedVariant(ids, count, _allIds, null) ||
				(_poolBSet != null && (SameSet(ids, count, _poolBSet) || IsReservedVariant(ids, count, _poolBIds, null))))
			{
				return true;
			}
			for (int k = 0; k < _clusterSets.Length; k++)
			{
				if (SameSet(ids, count, _clusterSets[k]) ||
					(_softSets[k] != null && (SameSet(ids, count, _softSets[k]) || IsReservedVariant(ids, count, _softIds[k], _clusterIds[k]))))
				{
					return true;
				}
			}
			return false;
		}

		/// <summary>
		/// full（全部 P 核、簇 + 全部 P 核、B 池或全部核心）去掉关键线程主核后的集合：required（簇）全在、没有 full 以外的，去掉的只有 P 核主线程或主线程连同它的超线程兄弟，
		/// 去掉了 1 到 _maxReservedCores 个核，P 核至少还剩一个逻辑处理器。
		/// </summary>
		private bool IsReservedVariant(uint[] ids, int count, HashSet<uint> full, HashSet<uint> required)
		{
			int requiredCount = required != null ? required.Count : 0;
			if (count <= requiredCount)
			{
				return false;
			}
			HashSet<uint> present = new HashSet<uint>();
			for (int i = 0; i < count; i++)
			{
				if (!full.Contains(ids[i]))
				{
					return false;
				}
				present.Add(ids[i]);
			}
			if (required != null && !present.IsSupersetOf(required))
			{
				return false;
			}
			int cores = 0;
			foreach (uint id in full)
			{
				if (present.Contains(id))
				{
					continue;
				}
				uint primary;
				if (_primaryIds.Contains(id))
				{
					cores++;
				}
				else if (!_primaryOf.TryGetValue(id, out primary) || present.Contains(primary))
				{
					// 去掉的不是 P 核，或只去掉了超线程兄弟、主线程还在：不是本服务的集合
					return false;
				}
			}
			return cores >= 1 && cores <= _maxReservedCores;
		}

		/// <summary>bigNoSmt 集合，或它去掉部分 P 核主线程后的集合：全部 E 核都在、其余都是 P 核主线程、至少还有一个 P 核主线程。</summary>
		private bool IsNoSmtSet(uint[] ids, int count)
		{
			int e = 0;
			for (int i = 0; i < count; i++)
			{
				if (!_noSmtIds.Contains(ids[i]))
				{
					return false;
				}
				if (_noSmtEIds.Contains(ids[i]))
				{
					e++;
				}
			}
			return e == _noSmtEIds.Count && count > e;
		}

		private static bool SameSet(uint[] ids, int count, uint[] set)
		{
			if (count != set.Length)
			{
				return false;
			}
			HashSet<uint> expected = new HashSet<uint>(set);
			for (int i = 0; i < count; i++)
			{
				if (!expected.Contains(ids[i]))
				{
					return false;
				}
			}
			return true;
		}

		private bool ProcessHasDefaultCpuSets(int pid)
		{
			lock (_sync)
			{
				bool cached;
				if (_processDefaults.TryGetValue(pid, out cached))
				{
					return cached;
				}
			}
			bool result = false;
			IntPtr process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
			if (process != IntPtr.Zero)
			{
				try
				{
					uint required;
					bool ok = NativeMethods.GetProcessDefaultCpuSets(process, null, 0, out required);
					result = ok ? required > 0 : Marshal.GetLastWin32Error() == NativeMethods.ERROR_INSUFFICIENT_BUFFER;
				}
				finally
				{
					NativeMethods.CloseHandle(process);
				}
			}
			lock (_sync)
			{
				_processDefaults[pid] = result;
			}
			return result;
		}
	}
}
