using System;
using System.Collections.Generic;
using System.Threading;

namespace HybridCoreSched
{
	/// <summary>
	/// 动态决策层（小核优先 + 缓存感知），在 ETW 线程上运行：内核事件约每 50ms 成批送达，每批处理到末尾时决策一次（Tick），
	/// 只看本轮运行过的、正在运行的与已放置的线程，按需求从高到低处理（后面的线程看得到前面迁移后的预计利用率）。
	/// · 性能域：每个小核逻辑处理器一个；超线程 P 核按物理核一个，过载按物理核占用判断（两个超线程同时运行只算一次），
	///   放不放得下按两个超线程利用率之和判断（超线程兄弟最后用）。小核按共享 L2 组成簇
	/// · 需求与提升：前台程序（焦点进程及同名进程）的线程 = max(util_avg, util_est)，按本模式的填充上限/能耗模型及时提升；其余线程（后台服务与不在前台的程序）
	///   = util_avg，小核放到 80%，放不进的才提升（平衡模式里用户程序立即、服务持续 1 秒）；放得进的平时留在小核，小核挤满时才分流
	/// · 分流：全部小核同时在忙的时间占比达到 FullRatio 时，每轮从每个小核簇挪一个需求最大的后台线程（含服务）到 P 核，直到小核有空位（Relieves）；
	///   Windows 给不在前台的程序和服务首选小核，挤满了也多半在小核上排队，前台醒来的线程跟着一起等
	/// · 限定方式：小核簇的限定在平衡模式是软限定（簇 + P 核），性能模式不做，只有能效模式硬限定；用户程序与系统服务一样
	/// · 判定（PolicyEngine.Decide.cs）：未过载时平衡/能效模式按小核优先填充、性能模式的前台程序按能耗模型；过载时只做 misfit 迁移与小核过载均衡
	/// · 执行（PolicyEngine.Act.cs）：迟滞、往返抑制与缓存热推迟之后用线程 CPU Set 放置；P 核上的活跃线程各设一个主核（理想处理器）
	/// · 前台进程、bigNoSmt、前台关键线程、B 池与非前台线程避开主核见 PolicyEngine.Foreground.cs；状态文件用的统计与帧时间见 PolicyEngine.Diagnostics.cs
	/// · 频率与 QoS 仍由 Windows 决定；实时优先级占运行时间过半的线程（MMCSS 音视频线程等）不管理
	/// </summary>
	internal sealed partial class PolicyEngine
	{
		/// <summary>
		/// 决策时机：处理到一批事件的末尾附近（KernelTrace 调用 OnCaughtUp）时决策，看到的是这一批里最新的状态；
		/// 两次决策至少隔 MinTickGapMs（事件时间），一直追不上时每过 MaxTickGapMs 也决策一次。
		/// </summary>
		private const double MinTickGapMs = 40.0;

		private const double MaxTickGapMs = 75.0;

		private const double SweepMs = 10000.0;

		private const double SweepIdleMs = 120000.0;

		/// <summary>最近这么久内运行过的 P 核线程算活跃（分主核用）。</summary>
		private const double ActiveWindowMs = 200.0;

		/// <summary>非紧急改变的最小间隔（往返抑制的基数）；交还 P 核放置也至少要放置了这么久。</summary>
		public const double MinHoldMs = 500.0;

		/// <summary>上次评估后隔了这么久才再运行的未放置线程，旧目标作废、迟滞重新计时。</summary>
		private const double TargetForgetMs = 1000.0;

		private const double AlwaysBigMinUtil = 64.0;

		/// <summary>过载迁移与小核全忙分流时，迁走的线程至少要有的需求，太小的线程迁走没有意义。</summary>
		public const double MinRelieveNeed = 64.0;

		/// <summary>
		/// 小核全忙的时间占比（SchedTracker.AdvanceSmallFull：全部小核同时在忙的时间，约 100ms 平滑）达到 FullRatio 时开始分流（见 Relieves）：
		/// 四分之一，即醒来的线程平均四次里有一次找不到空闲的小核。低于 FullReturnRatio 才从 P 核交还（见 ReturnDue），刚腾出空位就放回去马上又会挤满。
		/// 不看利用率：它乘了频率，小核降频跑满时利用率不高，会以为还有余量。
		/// </summary>
		public const double FullRatio = 0.25;

		public const double FullReturnRatio = 0.1;

		/// <summary>小核类平均利用率不超过容量的该比例，过载状态下才交还提升到 P 核的线程。</summary>
		public const double SmallRelaxedRatio = 0.6;

		/// <summary>已在 P 核的线程回到小核时，填充上限乘以该系数（迟滞，避免在上限附近来回迁移）；前台关键线程的退出门槛也按它。</summary>
		public const double ReturnMargin = 0.85;

		/// <summary>未托管线程在 P 核上的运行占比达到该值才认为 Windows 持续把它放在 P 核（收回小核的条件）。</summary>
		private const double PackShare = 0.8;

		/// <summary>未托管线程在 P 核上的运行占比达到该值就认为已经在 P 核上，不必再限定。</summary>
		private const double OnBigShare = 0.8;

		/// <summary>限定在簇里的线程排队等待（runnable_avg 比 util_avg 高出该值）时放开。</summary>
		public const double WaitMargin = 64.0;

		/// <summary>运行时间里实时优先级（≥16）的占比超过该值的线程不参与管理（MMCSS 音视频线程等）。</summary>
		private const double RealtimeShareLimit = 0.5;

		/// <summary>该优先级及以上（TIME_CRITICAL、dwm 等）不收回小核，也不限定到簇。</summary>
		private const int PackMaxPriority = 15;

		/// <summary>放置后至少经过该时间、运行该时长后检查线程是否跑在目标核心上。</summary>
		private const double EffectCheckMs = 1000.0;

		private const double EffectMinRunMs = 200.0;

		/// <summary>每个决策周期最多改变这么多次放置或主核（各是一次 CPU Set 或理想处理器调用）。</summary>
		private const int ActionBudget = 32;

		private const int SystemPid = 4;

		/// <summary>需求达到该值的小核线程才限定到簇（约 E 核容量的 8%）；更轻的线程留给 Windows，免得 CPU Set 调用过多。</summary>
		public const double ClusterMinNeed = 48.0;

		/// <summary>能耗模型判定 P 核更省时，需求达到该值才放到 P 核：更轻的线程放在哪里能量差别很小，限定到 P 核只多 CPU Set 调用。</summary>
		private const double EnergyMinNeed = 48.0;

		/// <summary>
		/// 能耗模型里 P 核与小核的能量增量相差不到较大一方的该比例视为相同（已放在 P 核的保持，没放的不新放）：两边档位相同时只差没衰减完的残留利用率，
		/// 严格比较会把恰好在 P 核上的线程反复限定、交还。早期 Linux 的 find_energy_efficient_cpu 也要求至少省 1/16 才换核。
		/// </summary>
		public const double EnergyTieRatio = 1.0 / 16.0;

		/// <summary>限定到簇（新限定或换簇）的目标持续该时间才执行。</summary>
		public const double LocalityDelayMs = 200.0;

		/// <summary>小核类利用率不超过容量的该比例才做新的簇限定；超过 LocalityReleaseRatio 时放开所有簇限定，交给 Windows 在全部核心间均衡（迟滞）。</summary>
		public const double LocalityLimitRatio = 0.75;

		public const double LocalityReleaseRatio = 0.85;

		/// <summary>因小核压力或排队放开软限定的线程，该时间内不再新限定到簇：放开说明它在簇里拿不到足够的 CPU，不冷却的话马上又会被挤回去。</summary>
		public const double PressureHoldMs = 30000.0;

		/// <summary>非紧急的换 L2 迁移遇到线程正在运行（缓存热）时最多推迟的轮数（Linux sd->cache_nice_tries）。</summary>
		public const int CacheNiceTries = 2;

		/// <summary>往返抑制：改变次数按该时间常数衰减，非紧急改变至少间隔 MinHoldMs ×（1 + 次数），最多 MaxHoldFactor 倍。</summary>
		private const double FlipTauMs = 10000.0;

		public const double MaxHoldFactor = 8.0;

		/// <summary>选簇的局部性权重：当前所在簇；同进程线程所在簇按需求占比，最多 ProcessWeight；近期主要运行的 L2 按驻留占比，最多 HomeWeight。</summary>
		public const double CurrentClusterWeight = 2.0;

		public const double ProcessWeight = 3.0;

		public const double HomeWeight = 1.0;

		/// <summary>重线程：需求达到最大小核容量的该比例。经验规则：持续占用 CPU 多的线程工作集也大，选簇时分散；轻线程集中，空闲的簇可以整簇休眠。</summary>
		public const double HeavyRatio = 0.25;

		/// <summary>线程颠簸：换 L2 的运行段（按运行时间加权，来自 CSwitch）达到该比例。不颠簸的线程限定到簇没有缓存收益，只多一次 CPU Set 调用。</summary>
		public const double ThrashRatio = 0.25;

		private const int LocationBig = -2;

		private readonly CpuTopology _topology;

		private readonly SchedTracker _tracker;

		private readonly PlacementActuator _actuator;

		private readonly SchedulerConfig _config;

		private readonly bool _acting;

		private readonly int _ownPid;

		private readonly Domain[] _domains;

		private readonly int[] _domainOf;

		private readonly int _pDomainCount;

		private readonly ClusterState[] _clusters;

		private readonly int[] _clusterOfDomain;

		/// <summary>是否有带 L3 的小核簇（有时没有 L3 的 LPE 簇只给后台用）。</summary>
		private readonly bool _hasL3Small;

		private readonly bool _hasBackground;

		/// <summary>重线程的需求下限（最大小核容量 × HeavyRatio）。</summary>
		private readonly double _heavyNeed;

		private readonly double[] _cpuUtil;

		/// <summary>各调度模式的参数（按 SchedMode 序号），启动时建好，决策时不再每轮新建。</summary>
		private readonly ModeParams[] _modeParams;

		private readonly List<Entry> _entries = new List<Entry>();

		private readonly List<Entry> _entryPool = new List<Entry>();

		private readonly Dictionary<int, ProcAgg> _procs = new Dictionary<int, ProcAgg>();

		private readonly List<ProcAgg> _procPool = new List<ProcAgg>();

		/// <summary>本服务设置了放置的线程：不运行的也要每轮看一次（空闲回收）。</summary>
		private readonly HashSet<ThreadState> _placedThreads = new HashSet<ThreadState>();

		/// <summary>前台进程的帧间隔（Present 事件），debug=on 时才有，否则为 null。</summary>
		private readonly FrameTracker _frames;

		private int _mode = (int)SchedMode.Balanced;

		/// <summary>决策周期序号，用于本轮收录线程时去重（ThreadState.EntryTick）。</summary>
		private int _tick;

		private double _lastTickMs = -1.0;

		private double _lastSnapshotMs = -1.0;

		private double _lastSweepMs = -1.0;

		// ───────── 本轮的测量（MeasureDomains） ─────────

		/// <summary>任一域超过容量的 Pelt.FitsRatio（cpu_overutilized），以及小核域全部过载。</summary>
		private bool _overutilized;

		private bool _smallSaturated;

		/// <summary>有空余的 P 核域数、过载的小核域数与小核域数，各类核心的利用率与容量之和。</summary>
		private int _pSpare;

		private int _smallBusy;

		private int _smallDomains;

		private double _smallUtil;

		private double _smallCapacity;

		private double _bigUtil;

		private double _bigCapacity;

		/// <summary>小核全忙的时间占比（0～1，见 FullRatio）。</summary>
		private double _smallFull;

		// ───────── 本轮的放置条件（BeginTick） ─────────

		/// <summary>当前模式的参数（一轮之内不变），以及这个模式且配置开着时是否收回小核。</summary>
		private ModeParams _params;

		private bool _packEnabled;

		/// <summary>收回的限定要放开：小核类利用率超过本模式的 PackRelease（不收回小核时为 false）。</summary>
		private bool _packPressure;

		/// <summary>小核类利用率不超过 SmallRelaxedRatio：过载时交还 P 核线程的条件之一。</summary>
		private bool _smallRelaxed;

		/// <summary>后台线程可以提升到 P 核（能效模式只在小核全部过载时可以）。</summary>
		private bool _backgroundPromotable;

		/// <summary>小核全忙，要从小核分流后台线程 / 小核还挤着，暂不从 P 核交还（只在 ModeParams.RelieveSmall 的模式，见 FullRatio）。</summary>
		private bool _relieving;

		private bool _smallCrowded;

		/// <summary>可以做新的簇限定：未过载。</summary>
		private bool _newLocality;

		/// <summary>小核类还有余量做新的簇限定 / 小核类已接近饱和、放开簇限定。</summary>
		private bool _localityRoom;

		private bool _localityPressure;

		/// <summary>小核类的预计利用率：本轮已执行的“从 P 核移到小核”计入，后面的线程按扣掉后的余量判断。</summary>
		private double _smallProjected;

		/// <summary>本轮还能改变放置或主核的次数（ActionBudget）。</summary>
		private int _budget;

		/// <summary>本轮的焦点进程（跟踪器的即时值，不经前台的宽限期；-1 为不知道）与它的进程名、会话：前台程序的线程按交互规则提升（见 InFocus）。</summary>
		private int _focusPid = -1;

		private string _focusName;

		private int _focusSession = -1;

		/// <summary>clusters 为放置用的小核簇（CpuTopology.SmallClusters，按共享 L2 分，与 PlacementActuator 相同）。</summary>
		public PolicyEngine(CpuTopology topology, SchedTracker tracker, PlacementActuator actuator, SchedulerConfig config, CacheCluster[] clusters, bool acting, int ownPid)
		{
			_topology = topology;
			_tracker = tracker;
			_actuator = actuator;
			_config = config;
			_acting = acting;
			_noSmtMode = actuator.HasNoSmtSet ? config.BigNoSmt : NoSmtMode.Off;
			// auto 从打开开始：E 核忙的话持续 NoSmtHoldMs 后关闭（第一次切换不受保持时间限制）
			_noSmt = new HoldToggle(_noSmtMode != NoSmtMode.Off);
			if (config.Debug)
			{
				_frames = new FrameTracker();
				_frames.HitchFound = LogHitch;
			}
			List<int> eLps = new List<int>();
			double eCapacity = 0.0;
			if (_noSmtMode == NoSmtMode.Auto)
			{
				foreach (LogicalCpu c in topology.Cpus)
				{
					if (c.Kind == CoreKind.Efficient)
					{
						eLps.Add(c.Index);
						eCapacity += c.Capacity;
					}
				}
				tracker.TrackOtherUtil(eLps.ToArray());
			}
			_eLps = eLps.ToArray();
			_eCapacity = eCapacity;
			_ownPid = ownPid;
			_heavyNeed = topology.SmallCapacityMax * HeavyRatio;
			_criticalExtraUtil = topology.SmallCapacityMax;
			_modeParams = new[] { ModeParams.For(SchedMode.Performance), ModeParams.For(SchedMode.Balanced), ModeParams.For(SchedMode.Efficiency) };
			int n = topology.Cpus.Length;
			_cpuUtil = new double[n];
			_domainOf = new int[n];
			for (int i = 0; i < n; i++)
			{
				_domainOf[i] = -1;
			}
			List<Domain> domains = new List<Domain>();
			foreach (int[] lps in topology.Cores)
			{
				if (lps.Length == 0)
				{
					continue;
				}
				LogicalCpu first = topology.Cpus[lps[0]];
				if (first.Kind == CoreKind.Performance && lps.Length > 1)
				{
					AddDomain(domains, first, lps);
				}
				else
				{
					foreach (int lp in lps)
					{
						AddDomain(domains, topology.Cpus[lp], new[] { lp });
					}
				}
			}
			for (int i = 0; i < n; i++)
			{
				if (_domainOf[i] < 0)
				{
					// 核心关系里没有出现的逻辑处理器单独成域
					AddDomain(domains, topology.Cpus[i], new[] { i });
				}
			}
			_domains = domains.ToArray();
			foreach (Domain d in _domains)
			{
				if (d.Big)
				{
					_pDomainCount++;
				}
			}
			_criticalCap = _pDomainCount / 2;
			_foregroundHeavyCores = Math.Max(ForegroundHeavyMinCores, _pDomainCount * ForegroundHeavyShare);
			// 前台关键线程与 bigNoSmt 无关：要能放置（设主核），且至少 2 个 P 核
			_criticalEnabled = config.Critical && acting && _criticalCap > 0;
			// 关键线程不用 E 核：只在 bigNoSmt 的集合里有 E 核时才有这回事，且 P 核要够多（见 CriticalNoEMinCores）
			_criticalNoEAllowed = _criticalEnabled && _noSmtMode != NoSmtMode.Off && _pDomainCount >= CriticalNoEMinCores;
			// B 池与 bigNoSmt、关键线程都无关：要能放置，且有 P 核也有小核
			_poolBEnabled = config.PoolB && acting && actuator.HasPoolBSet;
			_homeOwner = new ThreadState[_domains.Length];
			_homeClaimed = new bool[_domains.Length];
			_criticalClaimed = new bool[_domains.Length];
			_clusterOfDomain = new int[_domains.Length];
			for (int i = 0; i < _clusterOfDomain.Length; i++)
			{
				_clusterOfDomain[i] = -1;
			}
			_clusters = new ClusterState[clusters.Length];
			foreach (CacheCluster info in clusters)
			{
				List<int> members = new List<int>();
				List<int> slots = new List<int>();
				double capacity = 0.0;
				foreach (int lp in info.Lps)
				{
					int d = _domainOf[lp];
					if (d >= 0 && !members.Contains(d))
					{
						members.Add(d);
						capacity += _domains[d].Capacity;
						_clusterOfDomain[d] = info.Index;
					}
					int slot = tracker.L2Slot(lp);
					if (!slots.Contains(slot))
					{
						slots.Add(slot);
					}
				}
				_clusters[info.Index] = new ClusterState
				{
					Index = info.Index,
					Info = info,
					Domains = members.ToArray(),
					Capacity = capacity,
					L2Slots = slots.ToArray()
				};
				_hasL3Small |= info.L3Id >= 0;
				_hasBackground |= info.Background;
			}
		}

		private void AddDomain(List<Domain> domains, LogicalCpu cpu, int[] lps)
		{
			int capacity = 0;
			foreach (int lp in lps)
			{
				capacity = Math.Max(capacity, _topology.Cpus[lp].Capacity);
				_domainOf[lp] = domains.Count;
			}
			int core = lps.Length > 1 && cpu.CoreId >= 0 && cpu.CoreId < _tracker.Cores.Length && _tracker.Cores[cpu.CoreId] != null ? cpu.CoreId : -1;
			domains.Add(new Domain { Kind = cpu.Kind, Big = cpu.Kind == CoreKind.Performance, Capacity = capacity, Lps = lps, Core = core });
		}

		public bool Acting
		{
			get { return _acting; }
		}

		public SchedMode Mode
		{
			get { return (SchedMode)Volatile.Read(ref _mode); }
		}

		public void SetMode(SchedMode mode)
		{
			Volatile.Write(ref _mode, (int)mode);
		}

		private ModeParams ParamsOf(SchedMode mode)
		{
			return _modeParams[(int)mode];
		}

		/// <summary>每个 CSwitch 调用：第一次时开始计时；一直追不上最新事件（没有 OnCaughtUp）时，事件时间每过 MaxTickGapMs 决策一次。</summary>
		public void OnEvent(double now)
		{
			if (_lastTickMs < 0.0)
			{
				_lastTickMs = now;
				_firstEventMs = now;
				_lastSnapshotMs = now;
				_lastSweepMs = now;
				_lastSnapshotCSwitch = _tracker.CSwitchCount;
				_tracker.NextRound();
				return;
			}
			if (now - _lastTickMs >= MaxTickGapMs)
			{
				RunTick(now);
			}
		}

		/// <summary>KernelTrace 判断已处理到一批事件的末尾附近：距上次决策至少 MinTickGapMs 就决策，这时看到的是这一批里最新的状态。</summary>
		public void OnCaughtUp(double now)
		{
			if (_lastTickMs >= 0.0 && now - _lastTickMs >= MinTickGapMs)
			{
				RunTick(now);
			}
		}

		/// <summary>Present 事件（debug=on 时才订阅）：只记前台进程的，交给帧时间统计。</summary>
		public void OnPresent(double now, int pid, int tid, ulong swapChain, bool test)
		{
			if (_frames != null)
			{
				_frames.OnPresent(now, pid, tid, swapChain, test, _foregroundPid);
			}
		}

		private void RunTick(double now)
		{
			double started = EventClock.NowMs;
			NoteLag(started - now);
			Tick(now);
			if (_frames != null)
			{
				// 跨 CPU 乱序到达的 Present 排好序，结算到 FrameTracker.ReorderMs 之前
				_frames.Flush(now, _foregroundPid);
			}
			_lastTickMs = now;
			// 快照只给状态文件用：debug=off 不写状态文件，也不必每秒生成
			if (_config.Debug && now - _lastSnapshotMs >= SnapshotMs)
			{
				BuildSnapshot(now);
				_lastSnapshotMs = now;
			}
			if (now - _lastSweepMs >= SweepMs)
			{
				_tracker.Sweep(now, SweepIdleMs);
				_lastSweepMs = now;
			}
			NoteTickCost(EventClock.NowMs - started);
		}

		/// <summary>一个决策周期：测量与本轮的放置条件 → 收录线程（按需求从高到低）→ 前台关键线程 → 逐个线程判定并执行 → 分主核。</summary>
		private void Tick(double now)
		{
			BeginTick(now);
			CollectEntries(now);
			UpdateCritical(now);
			foreach (Entry e in _entries)
			{
				Step(e, now);
			}
			AssignHomeCores(now);
		}

		/// <summary>本轮的测量与放置条件：各域与小核簇的利用率和过载、前台进程与 bigNoSmt 开关，以及按模式算出的放置条件与改变预算。</summary>
		private void BeginTick(double now)
		{
			_params = ParamsOf(Mode);
			_packEnabled = _params.Pack && _config.PackEnabled;
			MeasureDomains(now);
			_focusPid = _tracker.ForegroundPid;
			_focusName = _focusPid > 0 ? _tracker.NameOf(_focusPid) : null;
			_focusSession = _tracker.SessionOf(_focusPid);
			UpdateForeground(now);
			UpdateForegroundCores(now);
			UpdateNoSmt(now);
			CountOverutilized();
			_smallFull = _tracker.AdvanceSmallFull(now);
			_relieving = _params.RelieveSmall && _smallFull >= FullRatio;
			_smallCrowded = _params.RelieveSmall && _smallFull >= FullReturnRatio;
			_smallRelaxed = _smallCapacity <= 0.0 || _smallUtil <= _smallCapacity * SmallRelaxedRatio;
			_packPressure = _packEnabled && _smallCapacity > 0.0 && _smallUtil > _smallCapacity * _params.PackRelease;
			// 能效模式下前台程序以外的线程只在小核全部过载时才提升
			_backgroundPromotable = !double.IsPositiveInfinity(_params.BackgroundPromoteDelayMs) || _smallSaturated;
			// 过载时 EAS 停用，只做迁移与均衡，不做新的簇限定
			_newLocality = !_overutilized;
			_localityRoom = _smallCapacity > 0.0 && _smallUtil <= _smallCapacity * LocalityLimitRatio;
			_localityPressure = _smallCapacity > 0.0 && _smallUtil > _smallCapacity * LocalityReleaseRatio;
			_smallProjected = _smallUtil;
			_budget = ActionBudget;
		}

		/// <summary>处理一个线程：排除的交还；已放置但本轮没运行的看空闲回收与换集合；放置无效的交还且不再管理；其余判定后执行。</summary>
		private void Step(Entry e, double now)
		{
			ThreadState th = e.Thread;
			if (IsExcluded(th))
			{
				if (th.Placement != Placement.None && TakeBudget())
				{
					Release(e, ReleaseKind.Excluded, now);
				}
				ForgetTarget(th);
				return;
			}
			if (th.Placement != Placement.None && !e.Recent)
			{
				MaintainIdle(e, now);
				return;
			}
			if (th.Placement != Placement.None && _budget > 0 && IsIneffective(th, now))
			{
				_budget--;
				Release(e, ReleaseKind.Ineffective, now);
				th.Unmanageable = true;
				return;
			}
			Decision d = Decide(e, now);
			if (IsCurrent(e, d))
			{
				Keep(e, d, now);
			}
			else if (_acting && _budget > 0)
			{
				Act(e, d, now);
			}
		}

		/// <summary>
		/// 已放置、本轮没运行的线程：连续不运行超过这种放置的回收时间就交还；避开主核的放置在不再需要时（关键线程都取消、成了前台进程）、
		/// 能效模式留下的硬限定换到别的模式后交还；集合与现在的规则不符时马上换。都不等它醒来（醒来的头一段还按旧集合跑，例如失去前台后还占着关键线程的主核）。
		/// </summary>
		private void MaintainIdle(Entry e, double now)
		{
			if (now - e.Thread.LastRunMs >= IdleReleaseMs(e))
			{
				if (TakeBudget())
				{
					Release(e, ReleaseKind.Idle, now);
				}
			}
			else if ((e.Thread.Placement == Placement.Fence && !Fenced(e, now)) || (e.Thread.Placement == Placement.Small && e.Soft && !e.Thread.Soft))
			{
				if (TakeBudget())
				{
					Release(e, ReleaseKind.Decision, now);
				}
			}
			else if (SetStale(e) && TakeBudget())
			{
				ChangeSet(e, now);
			}
		}

		/// <summary>放置连续不运行多久回收：P 核放置、软限定、避开主核与后台线程的小核硬限定保持 30 秒，交互线程的小核硬限定 1 秒（见 ModeParams）。</summary>
		private static double IdleReleaseMs(Entry e)
		{
			ThreadState th = e.Thread;
			switch (th.Placement)
			{
			case Placement.Big:
				return ModeParams.BigIdleReleaseMs;
			case Placement.Fence:
				return ModeParams.FenceIdleReleaseMs;
			}
			if (th.Soft)
			{
				return ModeParams.SoftIdleReleaseMs;
			}
			return e.Interactive ? ModeParams.SmallIdleReleaseMs : ModeParams.BackgroundSmallIdleReleaseMs;
		}

		/// <summary>判定的放置就是现在的放置（小核放置还要是同一个簇、同样的软/硬限定）。</summary>
		private static bool IsCurrent(Entry e, Decision d)
		{
			ThreadState th = e.Thread;
			return d.Desired == th.Placement && (d.Desired != Placement.Small || (d.Cluster == th.Cluster && e.Soft == th.Soft));
		}

		/// <summary>判定就是现在的放置：更新原因；集合与现在的规则不符时留在原放置、只换集合（bigNoSmt 开关、前台、P 核忙闲或要避开的关键线程主核变了）。</summary>
		private void Keep(Entry e, Decision d, double now)
		{
			if (d.Desired != Placement.None && d.Reason != PlaceReason.None)
			{
				e.Thread.Reason = d.Reason;
			}
			if (SetStale(e) && _acting && TakeBudget())
			{
				ChangeSet(e, now);
			}
		}

		/// <summary>本轮还有改变的预算就用掉一次。</summary>
		private bool TakeBudget()
		{
			if (_budget <= 0)
			{
				return false;
			}
			_budget--;
			return true;
		}

		/// <summary>正在运行，或最近 ActiveWindowMs 内运行过。</summary>
		private static bool RanRecently(ThreadState th, double now)
		{
			return th.RunningCpu >= 0 || now - th.LastRunMs <= ActiveWindowMs;
		}

		/// <summary>计算各逻辑处理器、性能域与小核簇的利用率、过载状态与各类核心的容量/负载。</summary>
		private void MeasureDomains(double now)
		{
			for (int i = 0; i < _cpuUtil.Length; i++)
			{
				_cpuUtil[i] = _tracker.CpuUtilNow(i, now);
			}
			bool overutilized = false;
			int pSpare = 0;
			int smallBusy = 0;
			int smallDomains = 0;
			double smallUtil = 0.0;
			double smallCapacity = 0.0;
			double bigUtil = 0.0;
			double bigCapacity = 0.0;
			foreach (ClusterState c in _clusters)
			{
				c.Util = 0.0;
				c.Relieved = false;
			}
			for (int i = 0; i < _domains.Length; i++)
			{
				Domain d = _domains[i];
				double u = 0.0;
				foreach (int lp in d.Lps)
				{
					u += _cpuUtil[lp];
				}
				d.Util = u;
				d.Projected = u;
				d.Relieved = false;
				d.Occupancy = u;
				d.Both = 0.0;
				if (d.Core >= 0)
				{
					// 超线程物理核按物理核占用判断过载：两个超线程同时运行的时间只算一次，与没有超线程的核心同一判法
					_tracker.CoreNow(d.Core, now, out d.Occupancy, out d.Both);
				}
				d.Busy = !Pelt.Fits(d.Occupancy, d.Capacity);
				overutilized |= d.Busy;
				if (d.Big)
				{
					bigUtil += u;
					bigCapacity += d.Capacity;
					if (!d.Busy)
					{
						pSpare++;
					}
				}
				else
				{
					smallDomains++;
					smallUtil += u;
					smallCapacity += d.Capacity;
					if (d.Busy)
					{
						smallBusy++;
					}
					int cluster = _clusterOfDomain[i];
					if (cluster >= 0)
					{
						_clusters[cluster].Util += u;
					}
				}
			}
			foreach (ClusterState c in _clusters)
			{
				c.Projected = c.Util;
			}
			_overutilized = overutilized;
			_smallSaturated = smallDomains > 0 && smallBusy == smallDomains;
			_pSpare = pSpare;
			_smallBusy = smallBusy;
			_smallDomains = smallDomains;
			_smallUtil = smallUtil;
			_smallCapacity = smallCapacity;
			_bigUtil = bigUtil;
			_bigCapacity = bigCapacity;
		}

		/// <summary>
		/// 收集本轮要决策的线程：本轮运行过的（SchedTracker.Active）、正在运行的与已放置的，按需求从高到低排序
		/// （大任务先决定，后面的任务看到它们的预计利用率）；同时按进程汇总各簇/各类核心上的需求（选簇的同进程局部性），
		/// 并按需求标出重线程、统计各簇的重线程数。既没运行也没放置的线程不需要决策，不再每轮扫描全部线程。
		/// </summary>
		private void CollectEntries(double now)
		{
			_entries.Clear();
			foreach (ProcAgg agg in _procs.Values)
			{
				_procPool.Add(agg);
			}
			_procs.Clear();
			foreach (ClusterState c in _clusters)
			{
				c.HeavyCount = 0;
				c.Limited = 0;
			}
			_tick++;
			int used = 0;
			foreach (ThreadState th in _tracker.Active)
			{
				AddEntry(th, now, ref used);
			}
			// 一直在运行、本轮没有切换的线程不在活跃名单里
			foreach (CpuState cpu in _tracker.Cpus)
			{
				ThreadState th;
				if (cpu.CurrentTid > 0 && _tracker.Threads.TryGetValue(cpu.CurrentTid, out th))
				{
					AddEntry(th, now, ref used);
				}
			}
			foreach (ThreadState th in _placedThreads)
			{
				if (th.Placement == Placement.Small && th.Cluster >= 0)
				{
					_clusters[th.Cluster].Limited++;
				}
				AddEntry(th, now, ref used);
			}
			_tracker.NextRound();
			_entries.Sort(CompareNeedDescending);
		}

		private void AddEntry(ThreadState th, double now, ref int used)
		{
			if (th.Gone || th.EntryTick == _tick)
			{
				return;
			}
			th.EntryTick = _tick;
			bool recent = th.RunningCpu >= 0 || th.LastRunMs >= _lastTickMs;
			if (th.Placement == Placement.None && (!recent || th.Unmanageable))
			{
				return;
			}
			int cpu = th.RunningCpu >= 0 ? th.RunningCpu : th.LastCpu;
			if (cpu < 0)
			{
				return;
			}
			if (th.Pid > 0)
			{
				if (th.ProcessName == null)
				{
					th.ProcessName = _tracker.NameOf(th.Pid);
				}
				if (!th.ConfigChecked && th.ProcessName != null)
				{
					// 进程名确定后对照一次配置，之后每轮直接用结果（不再每轮做不区分大小写的字符串查找）
					th.ConfigChecked = true;
					th.ConfigExcluded = _config.Exclude.Contains(th.ProcessName);
					th.ConfigAlwaysBig = _config.AlwaysBig.Contains(th.ProcessName);
				}
				if (th.Session < 0)
				{
					th.Session = _tracker.SessionOf(th.Pid);
				}
			}
			if (used == _entryPool.Count)
			{
				_entryPool.Add(new Entry());
			}
			Entry e = _entryPool[used++];
			double util = _tracker.UtilNow(th, now);
			e.Thread = th;
			e.UtilNow = util;
			// 需求与提升规则只有前台程序的线程按交互规则，其余只看持续负载（util_avg）；小核簇的限定只有能效模式是硬限定
			e.Interactive = th.Session != 0;
			e.Foreground = InFocus(th);
			e.Soft = !_params.HardLimit;
			e.Need = e.Foreground ? Math.Max(util, th.UtilEst) : util;
			e.Domain = _domainOf[cpu];
			e.Recent = recent;
			e.Heavy = e.Need >= _heavyNeed;
			e.Location = LocationOf(th, e.Domain);
			_entries.Add(e);
			if (th.Pid > 0)
			{
				ProcAgg agg = ProcFor(th.Pid);
				if (e.Location >= 0)
				{
					agg.ClusterNeed[e.Location] += e.Need;
					agg.SmallNeed += e.Need;
				}
				if (LocationHasL3(e.Location))
				{
					agg.L3Need += e.Need;
				}
			}
			if (e.Heavy && e.Location >= 0)
			{
				_clusters[e.Location].HeavyCount++;
			}
		}

		/// <summary>线程现在所在的位置：限定的簇、P 核，或交给 Windows 时所在处理器的簇/P 核。</summary>
		private int LocationOf(ThreadState th, int domain)
		{
			if (th.Placement == Placement.Small && th.Cluster >= 0)
			{
				return th.Cluster;
			}
			if (th.Placement == Placement.Big)
			{
				return LocationBig;
			}
			int cluster = _clusterOfDomain[domain];
			return cluster >= 0 ? cluster : LocationBig;
		}

		private bool LocationHasL3(int location)
		{
			return location == LocationBig || (location >= 0 && _clusters[location].Info.L3Id >= 0);
		}

		private ProcAgg ProcFor(int pid)
		{
			ProcAgg agg;
			if (_procs.TryGetValue(pid, out agg))
			{
				return agg;
			}
			if (_procPool.Count > 0)
			{
				agg = _procPool[_procPool.Count - 1];
				_procPool.RemoveAt(_procPool.Count - 1);
				Array.Clear(agg.ClusterNeed, 0, agg.ClusterNeed.Length);
				agg.SmallNeed = 0.0;
				agg.L3Need = 0.0;
			}
			else
			{
				agg = new ProcAgg { ClusterNeed = new double[_clusters.Length] };
			}
			_procs.Add(pid, agg);
			return agg;
		}

		private static int CompareNeedDescending(Entry a, Entry b)
		{
			return b.Need.CompareTo(a.Need);
		}

		private sealed class Domain
		{
			public CoreKind Kind;

			public bool Big;

			public int Capacity;

			public int[] Lps;

			/// <summary>超线程物理核的编号（SchedTracker.Cores 的下标），只有一个逻辑处理器的域为 -1。</summary>
			public int Core = -1;

			/// <summary>本轮开始时的利用率（域内逻辑处理器之和）；放置按它判断放不放得下（不靠超线程同时运行）。</summary>
			public double Util;

			/// <summary>本轮开始时的占用：超线程物理核为至少一个超线程在运行的时间（重叠只算一次），其余域等于 Util。</summary>
			public double Occupancy;

			/// <summary>超线程物理核全部超线程同时在运行的时间（诊断用），其余域为 0。</summary>
			public double Both;

			/// <summary>计入本轮已执行迁移后的预计利用率。</summary>
			public double Projected;

			/// <summary>cpu_overutilized：占用超过容量的 Pelt.FitsRatio（超线程物理核按物理核占用，与没有超线程的核心同一判法）。</summary>
			public bool Busy;

			/// <summary>过载时本轮已从这个域迁走了一个线程（DecideOverutilized）。</summary>
			public bool Relieved;
		}

		/// <summary>小核簇的运行状态。</summary>
		private sealed class ClusterState
		{
			public int Index;

			public CacheCluster Info;

			/// <summary>簇内的性能域（小核每个逻辑处理器一个域）。</summary>
			public int[] Domains;

			public double Capacity;

			public double Util;

			public double Projected;

			/// <summary>簇内各 L2 的跟踪器槽位（选簇时与线程近期主要运行的 L2 比较）。</summary>
			public int[] L2Slots;

			/// <summary>本轮位于该簇的重线程数。</summary>
			public int HeavyCount;

			/// <summary>限定在该簇的线程数（软 + 硬，本轮开始时统计，本轮新限定的随即加上）；新的软限定不超过簇的核数。</summary>
			public int Limited;

			/// <summary>本轮已有一个后台线程从该簇挪到了 P 核（不论什么原因）：小核全忙时的分流本轮不再从它挑（见 Relieves）。</summary>
			public bool Relieved;
		}

		/// <summary>进程在各簇与 L3 域上的需求（每轮重建）。</summary>
		private sealed class ProcAgg
		{
			public double[] ClusterNeed;

			public double SmallNeed;

			public double L3Need;
		}

		/// <summary>本轮收录的一个线程。</summary>
		private sealed class Entry
		{
			public ThreadState Thread;

			public double Need;

			public double UtilNow;

			/// <summary>交互线程：用户会话（会话不是 0，未知也算）的线程，窗口随时可能被点到前台；决定选簇的隔离、不在前台时的提升延迟与硬限定的回收时间。</summary>
			public bool Interactive;

			/// <summary>前台程序的线程（见 InFocus）：需求 = max(util_avg, util_est)，按本模式的填充上限/能耗模型与提升延迟；其余按后台规则。</summary>
			public bool Foreground;

			/// <summary>本模式的小核放置是软限定（簇 + P 核），见 ModeParams.HardLimit。</summary>
			public bool Soft;

			public int Domain;

			public bool Recent;

			/// <summary>重线程（需求 ≥ _heavyNeed）。</summary>
			public bool Heavy;

			/// <summary>所在簇序号，或 LocationBig（P 核）。</summary>
			public int Location;
		}

		/// <summary>一个线程本轮的判定：目标放置与原因，目标域（预计利用率用）与目标簇（-1 为没有）。</summary>
		private struct Decision
		{
			/// <summary>交给 Windows，没有原因、目标域与目标簇。</summary>
			public static readonly Decision None = new Decision { Desired = Placement.None, Reason = PlaceReason.None, Domain = -1, Cluster = -1 };

			public Placement Desired;

			public PlaceReason Reason;

			public int Domain;

			public int Cluster;

			/// <summary>按规则本该放到 P 核，但前台进程有关键线程、P 核让给前台（见 YieldsP），改为交给 Windows：交还按“让给前台”计。</summary>
			public bool Yield;

			/// <summary>小核全忙时轮到它分流到 P 核（见 Relieves）：马上执行，不等提升延迟。</summary>
			public bool Relief;

			/// <summary>避开关键线程的主核（全部核心去掉主核，见 Fenced）。</summary>
			public static readonly Decision Fence = new Decision { Desired = Placement.Fence, Reason = PlaceReason.Fence, Domain = -1, Cluster = -1 };
		}
	}
}
