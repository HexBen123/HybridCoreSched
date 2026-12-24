using System;
using System.Collections.Generic;

namespace HybridCoreSched
{
	internal sealed class ThreadState
	{
		public int Tid;

		public int Pid;

		public string ProcessName;

		/// <summary>util_avg：只在运行时累加（量纲：最大核心满频 = 1024），数值对应 LastMs 时刻。</summary>
		public double Util;

		/// <summary>runnable_avg：运行或被抢占后排队时累加，供 util_est 判定是否拿到了想要的 CPU 时间。</summary>
		public double Runnable;

		/// <summary>util_est.ewma：睡眠出队时更新。</summary>
		public double UtilEst;

		/// <summary>PELT 状态最近一次结算到的时刻（事件时间，毫秒）。</summary>
		public double LastMs;

		/// <summary>运行在低容量/低频核心上时“少走”的 PELT 时间，睡眠时补成衰减（clock_pelt 同步）。</summary>
		public double StolenMs;

		/// <summary>最近一次切入所在的 CPU（-1 表示当前未运行），用于运行中线程的实时估算与 misfit 判定。</summary>
		public int RunningCpu = -1;

		public double RunStartMs;

		public int LastCpu = -1;

		/// <summary>最近一段运行所在 CPU 的时间缩放（容量 × 频率 / 1024²）。</summary>
		public double LastScale = 1.0;

		/// <summary>最近一段运行以“等待”状态切出（睡眠），否则为被抢占/让出后在排队。</summary>
		public bool Sleeping = true;

		public int Priority;

		public double LastRunMs = -1.0;

		public double TotalRunMs;

		/// <summary>最近运行时间里在 P 核上的比例（按运行时间加权的指数平均，时间常数 BigShareTauMs）。</summary>
		public double BigShare;

		/// <summary>最近运行时间里以实时优先级（≥16）运行的比例，加权方式同 BigShare。</summary>
		public double RealtimeShare;

		/// <summary>
		/// 基础优先级（进程优先级类 + 线程相对优先级，不含临时提升，见 PlacementActuator.BasePriority），-1 为没读过或读不到；
		/// 决策层判断关键线程用不用 E 核时才读，BasePriorityMs 为读的时刻（隔一段时间重读）。
		/// </summary>
		public int BasePriority = -1;

		public double BasePriorityMs = -1.0;

		/// <summary>非前台进程的线程最近一次在关键线程主核上（SchedTracker.ReservedLps）切入的时刻，-1 为没有：决策层据此让它避开主核（Placement.Fence）。</summary>
		public double ReservedRunMs = -1.0;

		// ───────── 缓存驻留与迁移（只统计按时间顺序结算的运行段） ─────────

		/// <summary>最近运行时间主要所在的 L2（槽位见 SchedTracker.L2Slot），HomeShare 为在它上面的运行时间占比（加权方式同 BigShare）。</summary>
		public int HomeL2 = -1;

		public double HomeShare;

		/// <summary>新的一段运行与上一段在同一个 L2 上的比例（加权方式同 BigShare）；1 − L2Stay 是换 L2（缓存变冷）的比例。</summary>
		public double L2Stay = 1.0;

		/// <summary>
		/// 不在小核簇之间换的比例（加权方式同 BigShare）：在小核上的一段与上一次在小核上运行的段不在同一个 L2 算换，P 核上的段算不换；
		/// 1 − SmallL2Stay 是软限定（簇 + P 核）能管住的那部分换 L2，P 核之间的迁移它管不到。
		/// </summary>
		public double SmallL2Stay = 1.0;

		/// <summary>上一次在小核上运行的 L2 槽位，-1 表示还没在小核上运行过。</summary>
		public int LastSmallL2 = -1;

		// ───────── 跟踪器内部 ─────────

		/// <summary>登记进活跃名单时的轮次（SchedTracker.Active，每轮只登记一次）。</summary>
		public int Round;

		/// <summary>线程已退出、ID 被复用或被清理，状态作废（可能还留在本轮活跃名单里）。</summary>
		public bool Gone;

		// ───────── 放置（PolicyEngine 维护） ─────────

		/// <summary>本服务当前给线程设置的放置（CPU Set）。</summary>
		public Placement Placement;

		/// <summary>Placement = Small 时所在的小核簇（CpuTopology.SmallClusters 序号）。</summary>
		public int Cluster = -1;

		/// <summary>Placement = Small 时是软限定（簇 + P 核），否则只在簇里。</summary>
		public bool Soft;

		/// <summary>
		/// Placement = Big 时用的集合：全部 P 核，只有各 P 核主线程（基础优先级高于同进程其它忙线程的关键线程），或含 E 核的 bigNoSmt（各 P 核主线程 + E 核）/
		/// B 池（全部 P 核 + E 核）。含 E 核的会在 P 核都忙时跑到 E 核上，不算放置无效；bigNoSmt=auto 判断 E 核余量时不算它们在 E 核上的运行
		/// （CpuState.OtherUtil）。不是 P 核放置时为 P。
		/// </summary>
		public BigSetKind BigSet;

		/// <summary>集合里去掉的 P 核逻辑处理器（序号的位掩码）：前台关键线程的主核。P 核放置、软限定与 Fence 才有，关键线程自己与硬限定为 0。</summary>
		public ulong ExcludedLps;

		/// <summary>前台关键线程（见 PolicyEngine.UpdateCritical）：它的主核从本服务放置的其它线程的集合里去掉，醒来时主核多半空着，不必去 E 核。</summary>
		public bool Critical;

		/// <summary>关键线程的进入/退出条件开始连续成立的时刻，-1 为不成立（持续 PolicyEngine.CriticalHoldMs 才改变）。</summary>
		public double CriticalCondMs = -1.0;

		/// <summary>关键线程的 util_avg 持续低于该值时取消：成为关键线程时的门槛 × ReturnMargin。</summary>
		public double CriticalExitUtil;

		/// <summary>
		/// 关键线程不用 E 核（成为关键线程时定下，当关键线程期间不变，见 PolicyEngine.SetCritical）：基础优先级高于同进程其它忙线程、本机至少 3 个 P 核。
		/// bigNoSmt 打开时集合只有各 P 核主线程：醒来时主线程都忙，就按优先级抢占主核上优先级更低的线程，不去 E 核。
		/// </summary>
		public bool CriticalNoE;

		/// <summary>成为关键线程时同进程其它忙线程的最高基础优先级（没有这样的线程时为进程优先级类的普通级别，-1 为读不到）：状态文件与放置变化记录用。</summary>
		public int CriticalPeerPriority = -1;

		/// <summary>Placement = Big 时设定的主核（P 核性能域序号，理想处理器设在它的主线程上）；-1 表示未设定。</summary>
		public int HomeDomain = -1;

		/// <summary>设置理想处理器被拒绝（受保护进程）：只用 CPU Set，不再尝试设主核。</summary>
		public bool NoIdeal;

		public PlaceReason Reason;

		public double PlacedSinceMs;

		/// <summary>最近一次改变放置（含交还）的时刻与往返分数（按 FlipTauMs 衰减的改变次数），用于抑制来回迁移。</summary>
		public double ChangedMs = -1.0;

		public double FlipScore;

		/// <summary>软限定因小核压力或排队放开后，到该时刻之前不再新限定到簇（PolicyEngine.PressureHoldMs）。</summary>
		public double ClusterHoldUntilMs = -1.0;

		/// <summary>因缓存仍热（正在运行）已推迟非紧急迁移的轮数（cache_nice_tries）。</summary>
		public int DeferTicks;

		/// <summary>设置放置时线程的累计运行时间，用于判断放置后是否真的跑到了目标核心上。</summary>
		public double RunAtPlacementMs;

		/// <summary>决策层最近一次算出的目标放置、目标簇与原因，以及它开始成立的时刻（用于迟滞）。</summary>
		public Placement Target;

		public int TargetCluster = -1;

		public PlaceReason TargetReason;

		public double TargetSinceMs = -1.0;

		/// <summary>决策层最近一次评估该线程的时刻：隔了 TargetForgetMs 以上才再被评估（期间没运行）的线程，旧目标作废。</summary>
		public double EvaluatedMs = -1.0;

		/// <summary>决策层本轮已收录（去重）。</summary>
		public int EntryTick;

		/// <summary>提升时线程所在小核的容量；过载状态下交还时要求需求能放回该容量。</summary>
		public int OriginCapacity;

		/// <summary>放置失败、无效或程序自己管理 CPU Set 的线程，不再尝试。</summary>
		public bool Unmanageable;

		/// <summary>进程名已对照过配置（exclude / alwaysBig），结果在下面两项；进程名确定后不会再变。</summary>
		public bool ConfigChecked;

		public bool ConfigExcluded;

		public bool ConfigAlwaysBig;

		/// <summary>所属进程的会话：0 = 系统服务（后台），≥1 = 用户会话，-1 = 未知。</summary>
		public int Session = -1;

		/// <summary>
		/// 实时占比曾过半（MMCSS 音视频线程等）：此后一直不管理，避免随优先级变化反复放置/交还。
		/// 只是偶尔被临时提升到实时优先级的普通线程（例如持有实时线程在等的锁时被 AutoBoost）不算。
		/// </summary>
		public bool RealtimeSeen;

		/// <summary>只给状态文件用的统计（不参与决策）。</summary>
		public ThreadDiagnostics Diag = ThreadDiagnostics.Initial;
	}

	/// <summary>线程只给状态文件用的统计（不参与决策）。</summary>
	internal struct ThreadDiagnostics
	{
		public static readonly ThreadDiagnostics Initial = new ThreadDiagnostics { LastEndMs = -1.0, HomeLp = -1, ECause = -1 };

		/// <summary>累计在小核（E/LPE）上的运行时间（毫秒）。</summary>
		public double SmallRunMs;

		/// <summary>是关键线程时累计在主核（含主核的超线程兄弟）上的运行时间（毫秒）。</summary>
		public double HomeRunMs;

		/// <summary>
		/// 是关键线程时累计被抢占后排队的时间（毫秒）：以非等待状态切出（被抢占、让出）到再次切入。
		/// 从睡眠醒来到切入之间等了多久看不到（不订阅 ReadyThread）。
		/// </summary>
		public double QueuedMs;

		/// <summary>上次快照时的累计运行时间 / 小核运行时间 / 主核运行时间 / 排队时间：关键线程每秒在 E 核、主核上的时间与排队时间按差值算。</summary>
		public double SnapRunMs;

		public double SnapSmallRunMs;

		public double SnapHomeRunMs;

		public double SnapQueuedMs;

		/// <summary>上次快照时的小核累计运行时间，每次快照所有线程都更新：按程序统计这一秒谁占小核最多（SnapSmallRunMs 只给关键线程用，从成为关键线程时算起）。</summary>
		public double ListedSmallRunMs;

		/// <summary>上一段运行结束的时刻：换了处理器的新一段离它不到 SchedTracker.HotGapMs 算热迁移。</summary>
		public double LastEndMs;

		/// <summary>主核（ThreadState.HomeDomain）主线程的逻辑处理器，-1 为没有主核：关键线程去 E 核时看主核的状态、算主核上的运行时间、核对理想处理器用。</summary>
		public int HomeLp;

		/// <summary>关键线程最近一次切入 E 核时主核的状态（CacheStats.Cause*），其余切入为 -1。</summary>
		public int ECause;

		/// <summary>当前目标因 P 核放不下 / 小核余量不足、因往返抑制未执行时已计数（目标变化时重置），不重复计数。</summary>
		public bool BlockCounted;

		public bool HoldCounted;
	}

	internal sealed class CpuState
	{
		/// <summary>当前运行的线程：0 为空闲线程，-1 为未知（还没收到本 CPU 的事件）。</summary>
		public int CurrentTid = -1;

		/// <summary>当前运行线程的跟踪状态（CurrentTid &gt; 0 时）：切出时直接用，省一次字典查找；已作废（Gone）时按线程 ID 重查。</summary>
		public ThreadState Current;

		/// <summary>当前线程在本 CPU 上切入的时刻。</summary>
		public double SegmentStartMs;

		/// <summary>当前线程之前在本 CPU 上运行的线程（当前空闲时就是最后离开的那个）：关键线程去 E 核时看主核是不是刚被别的线程让出来。</summary>
		public int PreviousTid;

		/// <summary>CPU 忙碌时间的 PELT 信号（与线程 util 同量纲）。</summary>
		public double Util;

		public double LastMs = -1.0;

		public double StolenMs;

		/// <summary>不算集合含 E 核的 P 核放置线程（ThreadState.BigSet 为 bigNoSmt 或 B 池）的忙碌信号，缩放与空闲补偿同 Util；只在 SchedTracker.TrackOtherUtil 指定的处理器上记。</summary>
		public double OtherUtil;

		public double OtherStolenMs;
	}

	/// <summary>
	/// 超线程物理核（两个及以上逻辑处理器）的占用，与 CpuState.Util 同量纲、同样的缩放与空闲补偿：
	/// Util = 至少一个超线程在运行线程的时间（重叠只算一次，即 VMware esxtop 的 CORE UTIL；两个超线程利用率之和是它的上界，
	/// 每个超线程自己的利用率是下界），Both = 全部超线程同时在运行的时间（诊断用：同时运行占比 = Both / Util）。
	/// </summary>
	internal sealed class CoreState
	{
		public int[] Lps;

		public double Util;

		public double StolenMs;

		public double Both;

		public double BothStolenMs;

		public double LastMs = -1.0;
	}

	/// <summary>
	/// 缓存相关的全局累计（只在 ETW 线程上写；快照时整体复制），全部来自 CSwitch：
	/// · 迁移（线程颠簸）：线程新的一段运行与上一段不在同一个逻辑处理器上，按共享程度分类；上一段结束不到 HotGapMs 就换了地方的算“热迁移”
	///   （参考 cachyos-linux 的 sysctl_sched_migration_cost = 400us 与 task_hot 判定）
	/// · 用户会话线程在各类核心上的运行时间，以及全部小核同时在忙的时间
	/// </summary>
	internal sealed class CacheStats
	{
		/// <summary>迁移类别：超线程兄弟（同核，L1/L2 都共享）、同 L2（同一小核簇）、跨 L2 同类型、跨类型（P↔E，共享 L3）、跨 LLC（进出 LPE）。</summary>
		public const int MoveSmt = 0;

		public const int MoveSameL2 = 1;

		public const int MoveCrossL2 = 2;

		public const int MoveCrossKind = 3;

		public const int MoveCrossLlc = 4;

		public const int MoveKinds = 5;

		/// <summary>核心类型数（CoreKind：P、E、LPE）。</summary>
		public const int Kinds = 3;

		/// <summary>
		/// 关键线程切入 E 核时主核的状态（状态文件用）：主核的主线程被占着，占着的是本服务放置的线程 / 同进程没放置的线程 / 别的进程的线程；
		/// 主核的主线程空着、超线程兄弟被占着（同样分三类）；两个都空着，其中整个核不到 SchedTracker.IdleRecentMs 前才被别的线程让出来的单列
		/// （多半是它醒来那一刻主核上还有线程），其余是 Windows 在主核空着时仍选了 E 核；还没有主核。
		/// </summary>
		public const int CauseHomePlaced = 0;

		public const int CauseHomeProcess = 1;

		public const int CauseHomeOther = 2;

		public const int CauseSiblingPlaced = 3;

		public const int CauseSiblingProcess = 4;

		public const int CauseSiblingOther = 5;

		public const int CauseIdleRecent = 6;

		public const int CauseIdle = 7;

		public const int CauseNoHome = 8;

		public const int Causes = 9;

		public readonly long[] Moves = new long[MoveKinds];

		public readonly long[] HotMoves = new long[MoveKinds];

		public long Segments;

		/// <summary>用户会话（会话 ≥ 1）线程在各类核心上的运行时间（毫秒），用于对照卡顿时前台的活在哪类核心上跑。</summary>
		public readonly double[] UserRunMs = new double[Kinds];

		/// <summary>关键线程在 E 核上的运行时间（毫秒），按切入时主核的状态（Cause*）分。</summary>
		public readonly double[] CriticalEMs = new double[Causes];

		/// <summary>全部小核（CpuTopology.MainSmallKind 那一类）同时在运行线程的时间（毫秒，结算到 SchedTracker.AdvanceSmallFull 最近一次推进到的时刻）。</summary>
		public double SmallFullMs;

		public CacheStats Clone()
		{
			CacheStats c = new CacheStats();
			Array.Copy(Moves, c.Moves, MoveKinds);
			Array.Copy(HotMoves, c.HotMoves, MoveKinds);
			c.Segments = Segments;
			Array.Copy(UserRunMs, c.UserRunMs, Kinds);
			Array.Copy(CriticalEMs, c.CriticalEMs, Causes);
			c.SmallFullMs = SmallFullMs;
			return c;
		}
	}

	/// <summary>
	/// 由内核 CSwitch 事件驱动的 PELT 跟踪器，只在 ETW 处理线程上调用，不加锁。
	/// ETW 实时会话按每 CPU 缓冲区投递：同一 CPU 内事件有序，跨 CPU 可能乱序。
	/// 因此每段运行只用同一 CPU 上的切入/切出时刻界定，按段结算到线程；
	/// 较早的段迟到时按线性滤波的叠加原理补回（Pelt.LateRunGain），不依赖跨 CPU 的事件顺序。
	/// 运行时间按 容量×频率 缩放（kernel/sched/pelt.h update_rq_clock_pelt），缩放少走的时间在睡眠后补成衰减（clock_pelt 同步）；
	/// 频率取所在处理器最近一次 PDH 采样（APERF/MPERF 比值，200ms 一次）。
	/// 被抢占/让出（以就绪状态切出）到再次切入之间计入 runnable_avg；从睡眠被唤醒到切入不单独跟踪（不订阅 ReadyThread，内核事件少约四成）。
	/// 同时从 CSwitch 统计线程颠簸：迁移类别与冷热、各线程的 L2 驻留（不收集硬件计数器）。
	/// 超线程物理核的占用（CoreState）按事件到达顺序推进：每个事件先按切换前各兄弟的状态推进到事件时刻，再换线程。
	/// 它要用到兄弟 CPU 的状态，依赖跨 CPU 的顺序（实测跨 CPU 事件按时间顺序到达），兄弟的事件偶尔倒序时不推进、只计数（CoreLateCount）。
	/// bigNoSmt=auto 时 E 核另记一份不算集合含 E 核的 P 核放置线程（bigNoSmt、B 池）的忙碌信号（CpuState.OtherUtil）：开关看的是扣除这些线程自己溢出到 E 核之后的负载，
	/// 否则打开后它们抬高 E 核负载、触发关闭，关闭后负载回落又打开。前台进程来自 Win32k 焦点事件（ForegroundPid）。
	/// 全部小核同时在忙的时间占比（AdvanceSmallFull）与前台进程在 P 核上的运行时间（CountedBigMsNow）都按时间算、不乘频率：
	/// 决策层据此判断小核挤不挤、前台用掉了多少 P 核，降频时不会看轻。
	/// 状态文件用：前台关键线程切入 E 核时看一眼它主核的两个超线程正在跑什么、都空着的话空了多久，把这段 E 核时间按主核的状态分类（CacheStats.CriticalEMs）；
	/// 关键线程在主核上的运行时间与被抢占后排队的时间另记（ThreadDiagnostics.HomeRunMs / QueuedMs）。
	/// 线程切入关键线程主核（ReservedLps，决策层每轮更新）时记下时刻（ThreadState.ReservedRunMs），决策层据此让非前台进程的线程避开主核。
	/// 内核事件会话中断重建后各 CPU 的当前线程不再可信，从头认起（ResetCpus）。
	/// </summary>
	internal sealed class SchedTracker
	{
		private const int ThreadStateWaiting = 5;

		/// <summary>实时优先级下限（16–31 为实时范围）。</summary>
		public const int RealtimePriority = 16;

		/// <summary>BigShare / L2Stay / SmallL2Stay / HomeShare 的时间常数（运行时间，毫秒）。</summary>
		private const double BigShareTauMs = 100.0;

		/// <summary>上一段结束到在别处开始运行不到该时间算热迁移：参考 cachyos-linux CONFIG_CACHY 的 sysctl_sched_migration_cost = 400000ns。</summary>
		public const double HotGapMs = 0.4;

		/// <summary>
		/// 关键线程切入 E 核时主核整个核空着、但被别的线程让出来还不到该时间：多半是它醒来那一刻主核上还有线程（Windows 这时选了 E 核），
		/// 叫醒空闲的 E 核到它切入的这段时间里那个线程走了；比它久的才是主核空着时 Windows 仍选了 E 核（CacheStats.CauseIdleRecent / CauseIdle）。
		/// </summary>
		public const double IdleRecentMs = 0.2;

		/// <summary>小核全忙的时间占比的平滑半衰期：约两个决策周期，几个线程碰巧撞在一起不算，持续挤满时几百毫秒就看得出来。</summary>
		public const double SmallFullHalfMs = 100.0;

		private static readonly double SmallFullTauMs = SmallFullHalfMs / Math.Log(2.0);

		private readonly FrequencySampler _frequency;

		private readonly double[] _capacityScale;

		private readonly bool[] _isBig;

		private readonly int[] _kindOf;

		private readonly int[] _l2Slot;

		/// <summary>逻辑处理器对之间的迁移类别（n×n，同一逻辑处理器为 -1）。</summary>
		private readonly sbyte[] _moveClass;

		/// <summary>逻辑处理器所在超线程物理核的编号（Cores 的下标），不在超线程物理核里为 -1。</summary>
		private readonly int[] _coreOf;

		/// <summary>该逻辑处理器另记不算集合含 E 核的 P 核放置线程的忙碌信号（CpuState.OtherUtil）。</summary>
		private readonly bool[] _trackOther;

		/// <summary>该逻辑处理器是算小核全忙的小核（CpuTopology.MainSmallKind），它们的个数与其中正在运行线程的个数。</summary>
		private readonly bool[] _countsFull;

		private readonly int _fullCount;

		private int _fullBusy;

		/// <summary>小核全忙的时间占比（0～1）与它推进到的时刻，见 AdvanceSmallFull。</summary>
		private double _smallFull;

		private double _smallFullMs;

		/// <summary>CountedPid 的线程在 P 核上已结算的运行时间（毫秒），见 CountedBigMsNow。</summary>
		private double _countedBigMs;

		private readonly int _cpuCount;

		private int _round = 1;

		public readonly CpuState[] Cpus;

		/// <summary>按物理核编号（CpuTopology.Cores 的下标）的占用；只有一个逻辑处理器的核心为 null（占用就是 CpuState.Util）。</summary>
		public readonly CoreState[] Cores;

		public readonly Dictionary<int, ThreadState> Threads = new Dictionary<int, ThreadState>(8192);

		public readonly Dictionary<int, string> ProcessNames = new Dictionary<int, string>(1024);

		/// <summary>进程 → 会话 ID（来自内核进程启动/枚举事件）。</summary>
		public readonly Dictionary<int, int> ProcessSessions = new Dictionary<int, int>(1024);

		/// <summary>本轮运行过的线程（切入或切出时登记一次）：决策层每轮取走后调用 NextRound，不必扫描全部线程。</summary>
		public readonly List<ThreadState> Active = new List<ThreadState>(1024);

		public readonly CacheStats Stats = new CacheStats();

		public double NowMs;

		public long CSwitchCount;

		/// <summary>本 CPU 记录的当前线程与切出线程不符（事件丢失）。</summary>
		public long ResyncCount;

		/// <summary>较早的运行段晚于较新的段到达（跨 CPU 乱序），已按叠加原理补回。</summary>
		public long LateSegmentCount;

		/// <summary>超线程兄弟的事件时间早于物理核占用已推进到的时刻（兄弟之间乱序），这一小段没有按新状态补算。</summary>
		public long CoreLateCount;

		public long OutOfRangeCount;

		public long TidReuseCount;

		/// <summary>前台（焦点）进程，来自 Win32k 焦点事件；-1 为还不知道（没订阅、或服务启动后还没收到）。</summary>
		public int ForegroundPid = -1;

		/// <summary>关键线程主核的逻辑处理器（序号位掩码，决策层每轮设置，0 为没有）：线程切入这些处理器时记下 ThreadState.ReservedRunMs。</summary>
		public ulong ReservedLps;

		/// <summary>决策层当作前台的进程（带宽限期，决策层每轮设置，-1 为不知道）：累计它的线程在 P 核上的运行时间（CountedBigMsNow）。</summary>
		public int CountedPid = -1;

		/// <summary>收到的 Win32k 焦点事件数。</summary>
		public long FocusEvents;

		/// <summary>线程状态被移除或因 ID 复用被替换时回调（用于同步放置记录）。</summary>
		public Action<ThreadState> Dropped;

		/// <summary>进程退出时回调。</summary>
		public Action<int> ProcessStopped;

		public SchedTracker(CpuTopology topology, FrequencySampler frequency)
		{
			_frequency = frequency;
			int n = topology.Cpus.Length;
			_cpuCount = n;
			Cpus = new CpuState[n];
			_capacityScale = new double[n];
			_isBig = new bool[n];
			_kindOf = new int[n];
			_l2Slot = new int[n];
			_countsFull = new bool[n];
			for (int i = 0; i < n; i++)
			{
				LogicalCpu c = topology.Cpus[i];
				Cpus[i] = new CpuState();
				_capacityScale[i] = c.Capacity / (double)Pelt.Scale;
				_isBig[i] = c.Kind == CoreKind.Performance;
				_kindOf[i] = (int)c.Kind;
				_l2Slot[i] = c.L2Id >= 0 && c.L2Id < topology.L2SizeKB.Length ? c.L2Id : topology.L2SizeKB.Length;
				if (c.Kind == topology.MainSmallKind)
				{
					_countsFull[i] = true;
					_fullCount++;
				}
			}
			_coreOf = new int[n];
			for (int i = 0; i < n; i++)
			{
				_coreOf[i] = -1;
			}
			_trackOther = new bool[n];
			Cores = new CoreState[topology.Cores.Length];
			for (int k = 0; k < Cores.Length; k++)
			{
				int[] lps = topology.Cores[k];
				if (lps.Length < 2)
				{
					continue;
				}
				Cores[k] = new CoreState { Lps = lps };
				foreach (int lp in lps)
				{
					_coreOf[lp] = k;
				}
			}
			_moveClass = new sbyte[n * n];
			for (int a = 0; a < n; a++)
			{
				for (int b = 0; b < n; b++)
				{
					_moveClass[a * n + b] = (sbyte)ClassifyMove(topology.Cpus[a], topology.Cpus[b]);
				}
			}
		}

		private static int ClassifyMove(LogicalCpu a, LogicalCpu b)
		{
			if (a.Index == b.Index)
			{
				return -1;
			}
			if (a.CoreId >= 0 && a.CoreId == b.CoreId)
			{
				return CacheStats.MoveSmt;
			}
			if (a.L2Id >= 0 && a.L2Id == b.L2Id)
			{
				return CacheStats.MoveSameL2;
			}
			if (a.L3Id < 0 || b.L3Id < 0 || a.L3Id != b.L3Id)
			{
				return CacheStats.MoveCrossLlc;
			}
			return a.Kind != b.Kind ? CacheStats.MoveCrossKind : CacheStats.MoveCrossL2;
		}

		/// <summary>逻辑处理器所在 L2 的槽位（未报告 L2 的处理器共用最后一个槽位）。</summary>
		public int L2Slot(int cpu)
		{
			return _l2Slot[cpu];
		}

		/// <summary>这些逻辑处理器另记不算集合含 E 核的 P 核放置线程的忙碌信号（bigNoSmt=auto 看 E 核余量用），在开始接收事件前调用。</summary>
		public void TrackOtherUtil(int[] lps)
		{
			foreach (int lp in lps)
			{
				_trackOther[lp] = true;
			}
		}

		/// <summary>PDH 采样的频率缩放；采样不可用时为 null（按满频计）。</summary>
		public double[] FrequencyScale
		{
			get { return _frequency != null && _frequency.Available ? _frequency.Scale : null; }
		}

		/// <summary>上下文切换。oldState 为切出线程的状态（5 = 等待/睡眠，其余为被抢占/让出）。</summary>
		public void OnCSwitch(int cpu, double t, int oldTid, int oldState, int newTid, int newPriority)
		{
			if ((uint)cpu >= (uint)Cpus.Length)
			{
				OutOfRangeCount++;
				return;
			}
			CSwitchCount++;
			if (t > NowMs)
			{
				NowMs = t;
			}
			CpuState c = Cpus[cpu];
			double runMs = t - c.SegmentStartMs;
			double scale = FrequencyOf(cpu) * _capacityScale[cpu];
			AdvanceCpu(c, cpu, t, scale);
			int core = _coreOf[cpu];
			if (core >= 0)
			{
				// 本 CPU 的线程在函数末尾才换，这里推进用的是切换前的状态
				AdvanceCore(Cores[core], t, scale);
			}
			int current = c.CurrentTid;
			if (current >= 0 && current != oldTid)
			{
				// 本 CPU 丢了事件：记录的线程与本次切出的线程不符，这一段无法归属，只清除运行标记
				ThreadState lost = current > 0 ? CurrentOf(c, current) : null;
				if (lost != null && lost.RunningCpu == cpu)
				{
					lost.RunningCpu = -1;
				}
				ResyncCount++;
			}
			else if (oldTid != 0 && current == oldTid)
			{
				ThreadState old = CurrentOf(c, oldTid);
				if (old != null)
				{
					// 这一段运行时间的权重系数：P 核占比、实时占比与 L2 驻留共用（时间常数 BigShareTauMs）
					double raw = runMs > 0.0 ? Pelt.ExpNeg(runMs / BigShareTauMs) : 1.0;
					ApplyRun(old, cpu, c.SegmentStartMs, t, scale, oldState == ThreadStateWaiting, raw);
					if (old.RunningCpu == cpu)
					{
						old.RunningCpu = -1;
					}
					MarkActive(old);
				}
			}
			ThreadState next = null;
			if (newTid != 0)
			{
				next = GetOrCreate(newTid, t);
				if (next.Critical && next.RunningCpu < 0 && !next.Sleeping && next.Diag.LastEndMs >= 0.0 && t > next.Diag.LastEndMs)
				{
					// 关键线程上一段被抢占（以非等待状态切出），到这次切入是排队等处理器的时间；上一段的切出还没处理到（跨 CPU 乱序）时不算
					next.Diag.QueuedMs += t - next.Diag.LastEndMs;
				}
				// 只接受更新的切入：跨 CPU 乱序时，较早的切入不能覆盖较新的运行位置
				if (next.RunningCpu < 0 || t >= next.RunStartMs)
				{
					next.RunningCpu = cpu;
					next.RunStartMs = t;
				}
				next.Priority = newPriority;
				// 关键线程切入 E 核：记下这时主核的状态，这一段 E 核时间切出时按它分类
				next.Diag.ECause = next.Critical && !_isBig[cpu] ? CriticalCause(next, t) : -1;
				if (ReservedLps != 0 && cpu < 64 && (ReservedLps & (1UL << cpu)) != 0)
				{
					next.ReservedRunMs = t;
				}
				MarkActive(next);
			}
			if (_countsFull[cpu])
			{
				CountSmallBusy(c.CurrentTid > 0, newTid > 0, t);
			}
			c.PreviousTid = oldTid;
			c.CurrentTid = newTid;
			c.Current = next;
			c.SegmentStartMs = t;
		}

		/// <summary>
		/// 关键线程 th 在 t 时切入 E 核时主核的状态（CacheStats.Cause*）：主核的主线程在跑线程，按那个线程是本服务放置的、同进程没放置的还是别的进程的分；
		/// 主线程空着、超线程兄弟在跑，同样分；两个都空着，按整个核被让出来多久分（最后离开的是它自己的不算刚让出来）；还没有主核。
		/// </summary>
		private int CriticalCause(ThreadState th, double t)
		{
			int homeLp = th.Diag.HomeLp;
			if (homeLp < 0)
			{
				return CacheStats.CauseNoHome;
			}
			CpuState home = Cpus[homeLp];
			if (home.CurrentTid > 0)
			{
				return Occupant(home, th.Pid, CacheStats.CauseHomePlaced);
			}
			// 整个核空出来的时刻与最后离开的线程
			double idleSince = home.SegmentStartMs;
			int leftTid = home.PreviousTid;
			int core = _coreOf[homeLp];
			if (core >= 0)
			{
				foreach (int lp in Cores[core].Lps)
				{
					if (lp == homeLp)
					{
						continue;
					}
					CpuState sibling = Cpus[lp];
					if (sibling.CurrentTid > 0)
					{
						return Occupant(sibling, th.Pid, CacheStats.CauseSiblingPlaced);
					}
					if (sibling.SegmentStartMs > idleSince)
					{
						idleSince = sibling.SegmentStartMs;
						leftTid = sibling.PreviousTid;
					}
				}
			}
			return t - idleSince < IdleRecentMs && leftTid != th.Tid ? CacheStats.CauseIdleRecent : CacheStats.CauseIdle;
		}

		/// <summary>
		/// 占着该 CPU 的线程是哪一类：本服务放置的（返回 placed），与关键线程同进程（pid）、没放置的（placed + 1），别的进程的（placed + 2）。
		/// placed 为 CauseHomePlaced 或 CauseSiblingPlaced，后两类的序号紧跟在它后面。
		/// </summary>
		private int Occupant(CpuState c, int pid, int placed)
		{
			ThreadState th = CurrentOf(c, c.CurrentTid);
			if (th != null && th.Placement != Placement.None)
			{
				return placed;
			}
			return th != null && th.Pid == pid ? placed + 1 : placed + 2;
		}

		/// <summary>cpu 在主核上：主核的主线程 homeLp，或同一物理核的超线程兄弟（共用 L2）；没有主核（homeLp 为 -1）时为 false。</summary>
		private bool OnHomeCore(int cpu, int homeLp)
		{
			return homeLp >= 0 && (cpu == homeLp || (_coreOf[cpu] >= 0 && _coreOf[cpu] == _coreOf[homeLp]));
		}

		/// <summary>本 CPU 上正在运行的线程 tid 的状态：优先用切入时记下的引用，作废了（线程退出、ID 复用、被清理）再按 ID 查。</summary>
		private ThreadState CurrentOf(CpuState c, int tid)
		{
			ThreadState th = c.Current;
			if (th != null && th.Tid == tid && !th.Gone)
			{
				return th;
			}
			return Threads.TryGetValue(tid, out th) ? th : null;
		}

		/// <summary>刚结束的这一段的频率缩放 = 当前频率 / 最高频率：所在处理器最近一次 PDH 采样，采样不可用时为 1。</summary>
		private double FrequencyOf(int cpu)
		{
			double[] f = FrequencyScale;
			return f != null && cpu < f.Length ? f[cpu] : 1.0;
		}

		/// <summary>本轮第一次运行（切入或切出）时登记进活跃名单。</summary>
		private void MarkActive(ThreadState th)
		{
			if (th.Round != _round)
			{
				th.Round = _round;
				Active.Add(th);
			}
		}

		/// <summary>决策层取走本轮活跃名单后开始新的一轮。</summary>
		public void NextRound()
		{
			Active.Clear();
			_round++;
		}

		/// <summary>
		/// 内核事件会话中断后重建：中断期间各 CPU 换过哪些线程不知道，记录的当前线程不再可信，各 CPU 改为未知（从下一个事件重新认起，中断这段按空闲衰减），
		/// 所有线程都不再算在运行。否则重建后某个 CPU 第一次切出的若正好是中断前在跑的线程，中断的几秒到几十秒会被算成一段运行，util 冲到 1024；
		/// 一直没切出的，决策层按“正在运行”把它的 util 一路估到 1024。在 ETW 线程上、开始处理新会话的事件之前调用。
		/// </summary>
		public void ResetCpus()
		{
			AdvanceSmallFull(NowMs);
			_fullBusy = 0;
			foreach (CpuState c in Cpus)
			{
				c.CurrentTid = -1;
				c.Current = null;
				c.PreviousTid = 0;
			}
			foreach (ThreadState th in Threads.Values)
			{
				th.RunningCpu = -1;
			}
		}

		/// <summary>CPU 忙碌信号推进到 t（调用时本 CPU 还是切换前的线程）。</summary>
		private void AdvanceCpu(CpuState c, int cpu, double t, double scale)
		{
			if (c.LastMs < 0.0)
			{
				c.LastMs = t;
				return;
			}
			double dt = t - c.LastMs;
			if (dt <= 0.0)
			{
				return;
			}
			bool busy = c.CurrentTid > 0;
			AdvanceBusy(ref c.Util, ref c.StolenMs, dt, busy, scale);
			if (_trackOther[cpu])
			{
				AdvanceBusy(ref c.OtherUtil, ref c.OtherStolenMs, dt, busy && !RunsWithE(c), scale);
			}
			c.LastMs = t;
		}

		/// <summary>本 CPU 正在运行的是集合含 E 核的 P 核放置线程（bigNoSmt 或 B 池）。</summary>
		private static bool RunsWithE(CpuState c)
		{
			ThreadState th = c.Current;
			return th != null && th.Tid == c.CurrentTid && PlacementActuator.WithSmall(th.BigSet);
		}

		/// <summary>物理核占用推进到 t（调用时本 CPU 还是切换前的线程）；兄弟的事件时间早于已推进到的时刻时不推进，只计数。</summary>
		private void AdvanceCore(CoreState k, double t, double scale)
		{
			if (k.LastMs < 0.0)
			{
				k.LastMs = t;
				return;
			}
			double dt = t - k.LastMs;
			if (dt <= 0.0)
			{
				if (dt < 0.0)
				{
					CoreLateCount++;
				}
				return;
			}
			int running = RunningLps(k);
			AdvanceBusy(ref k.Util, ref k.StolenMs, dt, running > 0, scale);
			AdvanceBusy(ref k.Both, ref k.BothStolenMs, dt, running == k.Lps.Length, scale);
			k.LastMs = t;
		}

		/// <summary>忙碌 PELT 信号推进 dt：忙时按 scale 缩放后增长，缩放少走的时间记下，空闲时连同它一起衰减（clock_pelt 同步）。</summary>
		private static void AdvanceBusy(ref double util, ref double stolenMs, double dt, bool busy, double scale)
		{
			if (busy)
			{
				double dp = dt * scale;
				util = Pelt.Grow(util, Pelt.Factor(dp));
				stolenMs += dt - dp;
			}
			else
			{
				util *= Pelt.Factor(dt + stolenMs);
				stolenMs = 0.0;
			}
		}

		/// <summary>物理核里正在运行线程（非空闲线程）的逻辑处理器数。</summary>
		private int RunningLps(CoreState k)
		{
			int running = 0;
			foreach (int lp in k.Lps)
			{
				if (Cpus[lp].CurrentTid > 0)
				{
					running++;
				}
			}
			return running;
		}

		/// <summary>一个小核从空闲变忙或从忙变空闲：“全部都忙”因此开始或结束的，先把占比按变化前的状态推进到 t。</summary>
		private void CountSmallBusy(bool wasBusy, bool busy, double t)
		{
			if (wasBusy == busy)
			{
				return;
			}
			int running = _fullBusy + (busy ? 1 : -1);
			if (_fullBusy == _fullCount || running == _fullCount)
			{
				AdvanceSmallFull(t);
			}
			_fullBusy = running;
		}

		/// <summary>
		/// 把小核全忙的时间占比推进到 t 并返回（0～1）：全部小核（CpuTopology.MainSmallKind 那一类）同时在运行线程的时间，按半衰期 SmallFullHalfMs 指数平滑，
		/// 累计时长记在 Stats.SmallFullMs。它量的是“这时醒来的线程找不到空闲的小核”，与频率无关：小核降频跑满时每个核的利用率都不高，按利用率判断会以为还有余量。
		/// 只在“全部都忙”开始、结束时与决策层读的时候算，平时每次切换只比较忙闲。
		/// </summary>
		public double AdvanceSmallFull(double t)
		{
			double dt = t - _smallFullMs;
			if (dt > 0.0)
			{
				double f = Pelt.ExpNeg(dt / SmallFullTauMs);
				_smallFull *= f;
				if (_fullCount > 0 && _fullBusy == _fullCount)
				{
					_smallFull += 1.0 - f;
					Stats.SmallFullMs += dt;
				}
				_smallFullMs = t;
			}
			return _smallFull;
		}

		/// <summary>
		/// CountedPid 的线程在 P 核上的累计运行时间（毫秒，超线程的两个逻辑处理器各算各的），算到 now 为止：正在运行、还没切出的那几段也算上，
		/// 一直不切出的线程否则要等切出才看得到。换了 CountedPid 后只看前后两次的差值。
		/// </summary>
		public double CountedBigMsNow(double now)
		{
			double ms = _countedBigMs;
			if (CountedPid <= 0)
			{
				return ms;
			}
			for (int i = 0; i < Cpus.Length; i++)
			{
				CpuState c = Cpus[i];
				if (!_isBig[i] || c.CurrentTid <= 0 || now <= c.SegmentStartMs)
				{
					continue;
				}
				ThreadState th = CurrentOf(c, c.CurrentTid);
				if (th != null && th.Pid == CountedPid)
				{
					ms += now - c.SegmentStartMs;
				}
			}
			return ms;
		}

		/// <summary>把一段运行 [start, end]（同一 CPU 上的切入/切出）结算到线程；raw 为整段时长的权重系数 e^(-时长/BigShareTauMs)。</summary>
		private void ApplyRun(ThreadState th, int cpu, double start, double end, double scale, bool sleeping, double raw)
		{
			double duration = end - start;
			if (duration < 0.0)
			{
				duration = 0.0;
			}
			th.TotalRunMs += duration;
			if (!_isBig[cpu])
			{
				th.Diag.SmallRunMs += duration;
				if (th.Diag.ECause >= 0 && th.Critical)
				{
					Stats.CriticalEMs[th.Diag.ECause] += duration;
				}
			}
			else
			{
				if (CountedPid > 0 && th.Pid == CountedPid)
				{
					_countedBigMs += duration;
				}
				if (th.Critical && OnHomeCore(cpu, th.Diag.HomeLp))
				{
					th.Diag.HomeRunMs += duration;
				}
			}
			if (th.Session > 0)
			{
				// 会话由决策层第一次收录线程时填上，之前的几段不计
				Stats.UserRunMs[_kindOf[cpu]] += duration;
			}
			if (end > th.LastRunMs)
			{
				th.LastRunMs = end;
			}
			if (start < th.LastMs)
			{
				// 较早的段迟到：先把与已结算区间重叠的部分按叠加原理补回
				LateSegmentCount++;
				double overlapEnd = Math.Min(end, th.LastMs);
				double gain = Pelt.LateRunGain((overlapEnd - start) * scale, th.LastMs - overlapEnd);
				th.Util = Math.Min(Pelt.Scale, th.Util + gain);
				th.Runnable = Math.Min(Pelt.Scale, th.Runnable + gain);
				if (end <= th.LastMs)
				{
					return;
				}
				start = th.LastMs;
				raw = Pelt.ExpNeg((end - start) / BigShareTauMs);
			}
			SettleOff(th, start);
			double runMs = end - start;
			double dp = runMs * scale;
			double d = Pelt.Factor(dp);
			th.Util = Pelt.Grow(th.Util, d);
			th.Runnable = Pelt.Grow(th.Runnable, d);
			th.StolenMs += runMs - dp;
			if (runMs > 0.0)
			{
				double w = 1.0 - raw;
				th.BigShare += ((_isBig[cpu] ? 1.0 : 0.0) - th.BigShare) * w;
				// 这段运行的优先级是切入时记录的 Priority
				th.RealtimeShare += ((th.Priority >= RealtimePriority ? 1.0 : 0.0) - th.RealtimeShare) * w;
				TrackResidency(th, cpu, start, w);
			}
			th.LastMs = end;
			th.LastCpu = cpu;
			th.LastScale = scale;
			th.Diag.LastEndMs = end;
			th.Sleeping = sleeping;
			if (sleeping)
			{
				th.UtilEst = Pelt.UpdateUtilEst(th.UtilEst, th.Util, th.Runnable);
			}
		}

		/// <summary>
		/// 迁移分类（与上一段所在处理器比较）与 L2 驻留：L2Stay 为不换 L2 的比例，SmallL2Stay 为不在小核簇之间换的比例，
		/// HomeL2 为运行时间主要所在的 L2。
		/// </summary>
		private void TrackResidency(ThreadState th, int cpu, double start, double w)
		{
			int slot = _l2Slot[cpu];
			int previous = th.LastCpu;
			if (previous >= 0 && previous != cpu)
			{
				int kind = _moveClass[previous * _cpuCount + cpu];
				if (kind >= 0)
				{
					Stats.Moves[kind]++;
					if (th.Diag.LastEndMs >= 0.0 && start - th.Diag.LastEndMs < HotGapMs)
					{
						Stats.HotMoves[kind]++;
					}
				}
			}
			Stats.Segments++;
			bool sameL2 = previous < 0 || _l2Slot[previous] == slot;
			th.L2Stay += ((sameL2 ? 1.0 : 0.0) - th.L2Stay) * w;
			bool sameCluster = true;
			if (!_isBig[cpu])
			{
				sameCluster = th.LastSmallL2 < 0 || th.LastSmallL2 == slot;
				th.LastSmallL2 = slot;
			}
			th.SmallL2Stay += ((sameCluster ? 1.0 : 0.0) - th.SmallL2Stay) * w;
			if (slot == th.HomeL2)
			{
				th.HomeShare += (1.0 - th.HomeShare) * w;
			}
			else
			{
				th.HomeShare -= th.HomeShare * w;
				if (th.HomeShare < 0.5)
				{
					th.HomeL2 = slot;
					th.HomeShare = 1.0 - th.HomeShare;
				}
			}
		}

		/// <summary>结算 [LastMs, until] 这段不在 CPU 上的时间：睡眠按实时（含补偿）衰减，被抢占后的排队按缩放后的 PELT 时钟衰减并计入 runnable。</summary>
		private static void SettleOff(ThreadState th, double until)
		{
			double gap = until - th.LastMs;
			if (gap <= 0.0)
			{
				return;
			}
			if (th.Sleeping)
			{
				double d = Pelt.Factor(gap + th.StolenMs);
				th.Util *= d;
				th.Runnable *= d;
				th.StolenMs = 0.0;
			}
			else
			{
				double gp = gap * th.LastScale;
				double d = Pelt.Factor(gp);
				th.Util *= d;
				th.Runnable = Pelt.Grow(th.Runnable, d);
				th.StolenMs += gap - gp;
			}
			th.LastMs = until;
		}

		private static double OffDecayed(ThreadState th, double until)
		{
			double gap = until - th.LastMs;
			if (gap <= 0.0)
			{
				return th.Util;
			}
			return th.Util * Pelt.Factor(th.Sleeping ? gap + th.StolenMs : gap * th.LastScale);
		}

		/// <summary>
		/// 不修改状态，估算线程在 now 时刻的 util_avg。正在运行的线程，尚未结束的这一段按该 CPU 满频计（只乘容量）：
		/// 持续运行时 HWP 会把频率升上去，按满频估计让需要 P 核的线程及时提升，切出后按采样频率结算。
		/// </summary>
		public double UtilNow(ThreadState th, double now)
		{
			if (th.RunningCpu >= 0 && th.RunStartMs >= th.LastMs)
			{
				double atStart = OffDecayed(th, th.RunStartMs);
				double dt = now - th.RunStartMs;
				return dt > 0.0 ? Pelt.Grow(atStart, Pelt.Factor(dt * _capacityScale[th.RunningCpu])) : atStart;
			}
			return OffDecayed(th, now);
		}

		/// <summary>不修改状态，计算 CPU 在 now 时刻的忙碌 PELT 信号（尚未结束的运行段同样按满频计）。</summary>
		public double CpuUtilNow(int cpu, double now)
		{
			CpuState c = Cpus[cpu];
			if (c.LastMs < 0.0)
			{
				return 0.0;
			}
			double dt = now - c.LastMs;
			if (dt <= 0.0)
			{
				return c.Util;
			}
			return c.CurrentTid > 0 ? Pelt.Grow(c.Util, Pelt.Factor(dt * _capacityScale[cpu])) : c.Util * Pelt.Factor(dt + c.StolenMs);
		}

		/// <summary>不修改状态，计算 CPU 在 now 时刻不算集合含 E 核的 P 核放置线程的忙碌信号（与 CpuUtilNow 相同，尚未结束的运行段按满频计）；没有另记的处理器为 0。</summary>
		public double OtherUtilNow(int cpu, double now)
		{
			CpuState c = Cpus[cpu];
			if (!_trackOther[cpu] || c.LastMs < 0.0)
			{
				return 0.0;
			}
			double dt = now - c.LastMs;
			if (dt <= 0.0)
			{
				return c.OtherUtil;
			}
			return c.CurrentTid > 0 && !RunsWithE(c) ? Pelt.Grow(c.OtherUtil, Pelt.Factor(dt * _capacityScale[cpu])) : c.OtherUtil * Pelt.Factor(dt + c.OtherStolenMs);
		}

		/// <summary>不修改状态，计算超线程物理核 core 在 now 时刻的占用与同时运行信号（与 CpuUtilNow 相同，尚未结束的运行段按满频计）。</summary>
		public void CoreNow(int core, double now, out double util, out double both)
		{
			CoreState k = Cores[core];
			util = 0.0;
			both = 0.0;
			if (k.LastMs < 0.0)
			{
				return;
			}
			util = k.Util;
			both = k.Both;
			double dt = now - k.LastMs;
			if (dt <= 0.0)
			{
				return;
			}
			int running = RunningLps(k);
			double factor = Pelt.Factor(dt * _capacityScale[k.Lps[0]]);
			util = running > 0 ? Pelt.Grow(k.Util, factor) : k.Util * Pelt.Factor(dt + k.StolenMs);
			both = running == k.Lps.Length ? Pelt.Grow(k.Both, factor) : k.Both * Pelt.Factor(dt + k.BothStolenMs);
		}

		private ThreadState GetOrCreate(int tid, double t)
		{
			ThreadState th;
			if (Threads.TryGetValue(tid, out th))
			{
				return th;
			}
			// 还没收到线程开始/枚举事件（它们记录在别的 CPU 上，可能晚到）：进程号等它补上
			th = NewThread(tid, -1, t);
			Threads.Add(tid, th);
			return th;
		}

		private ThreadState NewThread(int tid, int pid, double t)
		{
			return new ThreadState
			{
				Tid = tid,
				Pid = pid,
				ProcessName = NameOf(pid),
				LastMs = t
			};
		}

		public string NameOf(int pid)
		{
			string name;
			return pid > 0 && ProcessNames.TryGetValue(pid, out name) ? name : null;
		}

		/// <summary>线程开始/枚举：建立线程与进程的对应；同一线程 ID 已属于别的进程说明错过了线程结束，旧状态作废。</summary>
		public void OnThreadStart(int tid, int pid, double t)
		{
			ThreadState existing;
			if (Threads.TryGetValue(tid, out existing))
			{
				if (existing.Pid == pid || pid <= 0)
				{
					return;
				}
				if (existing.Pid <= 0)
				{
					existing.Pid = pid;
					existing.ProcessName = NameOf(pid);
					return;
				}
				TidReuseCount++;
				Threads[tid] = NewThread(tid, pid, t);
				existing.RunningCpu = -1;
				existing.Gone = true;
				Dropped?.Invoke(existing);
				return;
			}
			Threads.Add(tid, NewThread(tid, pid, t));
		}

		public void OnThreadStop(int tid)
		{
			ThreadState th;
			if (!Threads.TryGetValue(tid, out th))
			{
				return;
			}
			Threads.Remove(tid);
			th.RunningCpu = -1;
			th.Gone = true;
			Dropped?.Invoke(th);
		}

		public void OnProcessStart(int pid, string imageName, int session)
		{
			if (pid <= 0)
			{
				return;
			}
			if (!string.IsNullOrEmpty(imageName))
			{
				ProcessNames[pid] = imageName;
			}
			if (session >= 0)
			{
				ProcessSessions[pid] = session;
			}
		}

		public void OnProcessStop(int pid)
		{
			ProcessNames.Remove(pid);
			ProcessSessions.Remove(pid);
			if (pid == ForegroundPid)
			{
				// 进程号会被复用：前台进程退出后不再认它
				ForegroundPid = -1;
			}
			ProcessStopped?.Invoke(pid);
		}

		/// <summary>焦点进程变化（Win32k 事件 26/258）。进程号为 0（焦点不在任何进程的窗口上）时保留原来的前台进程，不为此给它的线程来回换集合。</summary>
		public void OnFocusedProcess(int pid)
		{
			FocusEvents++;
			if (pid > 0)
			{
				ForegroundPid = pid;
			}
		}

		/// <summary>焦点线程变化（Win32k 事件 2）：按线程表换成进程；线程为 0 或还不认识时保留原来的前台进程。</summary>
		public void OnFocusThread(int tid)
		{
			FocusEvents++;
			ThreadState th;
			if (tid > 0 && Threads.TryGetValue(tid, out th) && th.Pid > 0)
			{
				ForegroundPid = th.Pid;
			}
		}

		public int SessionOf(int pid)
		{
			int session;
			return pid > 0 && ProcessSessions.TryGetValue(pid, out session) ? session : -1;
		}

		/// <summary>
		/// 清理长时间未运行、未被放置、且所属进程已退出（或进程未知）的线程状态：错过线程结束事件的残留。
		/// 进程还在的线程不清：线程枚举事件只在会话开始时发一次，清掉后它再运行时补不上属于哪个进程，会被当作未知进程一直不管理。
		/// </summary>
		public int Sweep(double now, double maxIdleMs)
		{
			List<int> stale = null;
			foreach (KeyValuePair<int, ThreadState> kv in Threads)
			{
				ThreadState th = kv.Value;
				if (th.RunningCpu < 0 && th.Placement == Placement.None && now - th.LastMs > maxIdleMs && !ProcessAlive(th.Pid))
				{
					if (stale == null)
					{
						stale = new List<int>();
					}
					stale.Add(kv.Key);
				}
			}
			if (stale == null)
			{
				return 0;
			}
			foreach (int tid in stale)
			{
				Threads[tid].Gone = true;
				Threads.Remove(tid);
			}
			return stale.Count;
		}

		/// <summary>进程还在：收到过它的启动/枚举事件，还没收到结束事件。</summary>
		public bool ProcessAlive(int pid)
		{
			return pid > 0 && (ProcessSessions.ContainsKey(pid) || ProcessNames.ContainsKey(pid));
		}
	}
}
