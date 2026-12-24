using System.Collections.Generic;

namespace HybridCoreSched
{
	internal sealed class ThreadView
	{
		public int Pid;

		public int Tid;

		public int Priority;

		public int Cpu;

		public string Name;

		public double Util;

		public double UtilEst;

		public double Need;

		/// <summary>用户会话的线程（平衡/性能模式只做软限定）。</summary>
		public bool Interactive;

		/// <summary>前台程序（焦点进程及同名进程）的线程：需求与提升按交互规则。</summary>
		public bool Foreground;

		public CoreKind Kind;

		public bool Running;

		public double BigShare;

		public Placement Placement;

		/// <summary>小核放置是软限定（簇 + P 核）。</summary>
		public bool Soft;

		public PlaceReason Reason;

		public Placement Target;

		/// <summary>目标为小核时是软限定（除能效模式外都是）。</summary>
		public bool TargetSoft;

		/// <summary>所在簇（小核放置，软限定带“+P”）或主核（P 核放置），"-" 表示交给 Windows。</summary>
		public string Where;

		/// <summary>换 L2 的运行段比例 = 1 − L2Stay（按运行时间加权）。</summary>
		public double L2Moves;

		/// <summary>在小核簇之间换的运行段比例 = 1 − SmallL2Stay（按运行时间加权，P 核上的段算不换）。</summary>
		public double SmallL2Moves;

		/// <summary>重线程（需求达到小核容量的 PolicyEngine.HeavyRatio，按经验占用的缓存也多，选簇时分散）。</summary>
		public bool Heavy;

		/// <summary>线程颠簸（限定到簇用的判断）：软限定的线程看换簇，其余看换 L2。</summary>
		public bool Thrashing;
	}

	internal sealed class ClusterView
	{
		public string Name;

		public CoreKind Kind;

		public bool Background;

		public double Capacity;

		public double Util;

		public int Placed;

		/// <summary>本轮位于该簇的重线程数。</summary>
		public int Heavy;
	}

	/// <summary>一个程序（按进程名合计）一段时间里占了多少小核。</summary>
	internal struct SmallCoreUse
	{
		public string Name;

		/// <summary>它的线程在小核上的运行时间占全部小核时间的比例。</summary>
		public double Share;
	}

	/// <summary>一次放置变化（状态文件的“最近放置变化”，用于对照卡顿发生的时刻）。</summary>
	internal struct PlacementChange
	{
		/// <summary>事件时间（毫秒，EventClock）。</summary>
		public double TimeMs;

		public int Pid;

		public int Tid;

		public string Name;

		/// <summary>改变前后的位置：P、簇名或 -（交给 Windows）。</summary>
		public string From;

		public string To;

		public string Why;

		public double Need;

		/// <summary>改变时线程所在（或最近运行）的逻辑处理器。</summary>
		public int Cpu;
	}

	/// <summary>
	/// 过载统计（每个决策周期记一次）：决策周期数、其中处于过载（任一域超过容量的 Pelt.FitsRatio）的周期数、进入过载的次数，
	/// 以及过载周期里有 P 核域 / 小核域过载的周期数（过载来源，同一周期可能两者都有）。
	/// </summary>
	internal struct OverutilizedStats
	{
		public long Ticks;

		public long Over;

		public long Enters;

		public long BigOver;

		public long SmallOver;

		/// <summary>从 earlier 到现在的增量。</summary>
		public OverutilizedStats Since(OverutilizedStats earlier)
		{
			return new OverutilizedStats
			{
				Ticks = Ticks - earlier.Ticks,
				Over = Over - earlier.Over,
				Enters = Enters - earlier.Enters,
				BigOver = BigOver - earlier.BigOver,
				SmallOver = SmallOver - earlier.SmallOver
			};
		}

		public void Add(OverutilizedStats other)
		{
			Ticks += other.Ticks;
			Over += other.Over;
			Enters += other.Enters;
			BigOver += other.BigOver;
			SmallOver += other.SmallOver;
		}
	}

	/// <summary>决策层的累计次数（只在 ETW 线程上累加，快照时整体复制给状态文件）。</summary>
	internal struct EngineCounters
	{
		/// <summary>限定到小核簇：收回小核、缓存局部性、在簇之间换。</summary>
		public long Packs;

		public long LocalityPlacements;

		public long ClusterMoves;

		/// <summary>设置 P 核主核（理想处理器）的次数、关键线程互换主核的次数，以及分不到主核、还原原来理想处理器的次数。</summary>
		public long HomeSets;

		public long HomeSwaps;

		public long HomeDrops;

		/// <summary>缓存热的非紧急迁移推迟的次数，以及往返抑制挡下的改变（每个目标只计一次）。</summary>
		public long Deferred;

		public long HoldBlocked;

		/// <summary>P 核放不下未能提升、小核余量不足未能移到小核的次数（每个目标只计一次）。</summary>
		public long Blocked;

		public long PackBlocked;

		/// <summary>执行层的结果：线程已退出、程序自管 CPU Set、受保护进程、失败与最近一次的错误码。</summary>
		public long Exited;

		public long AppManaged;

		public long Denied;

		public long Failures;

		public int LastFailureError;

		/// <summary>bigNoSmt=auto 的开关切换、已放置的线程留在原放置只换集合、P 核忙闲切换、成为/不再是关键线程的次数。</summary>
		public long NoSmtSwitches;

		public long SetChanges;

		public long PBusySwitches;

		public long CriticalChanges;

		/// <summary>焦点离开前台进程、不到 PolicyEngine.ForegroundGraceMs 又回来（没有换前台）的次数。</summary>
		public long FocusBlips;

		/// <summary>核对关键线程理想处理器的次数，以及不是本服务设的主核的次数（每个快照一次）。</summary>
		public long IdealChecks;

		public long IdealMismatches;

		/// <summary>让非前台进程的线程避开关键线程主核（Placement.Fence）的次数。</summary>
		public long Fences;

		/// <summary>小核全忙时把后台线程从小核簇分流到 P 核的次数（含本来就放不进小核、没等到提升延迟就先放过去的）。</summary>
		public long Relieved;
	}

	/// <summary>每秒一条的时间线（状态文件的“最近 60 秒”，用于对照卡顿发生的那几秒前台线程在哪类核心上跑、决策层做了什么）。</summary>
	internal struct TimelineEntry
	{
		/// <summary>事件时间（毫秒，EventClock）。</summary>
		public double TimeMs;

		/// <summary>这一秒用户会话线程在 P 核 / 小核（E + LPE）上的运行时间（毫秒，全部逻辑处理器合计）。</summary>
		public double UserRunP;

		public double UserRunSmall;

		/// <summary>秒末小核类 / P 核的利用率占容量的比例。</summary>
		public double SmallLoad;

		public double BigLoad;

		/// <summary>秒末小核 / P 核的 PDH 频率（各逻辑处理器平均，MHz），采样不可用时为 0。</summary>
		public double SmallMhz;

		public double BigMhz;

		/// <summary>这一秒提升到 P 核、因 P 核放不下未能提升、交还或放开、限定到小核簇的次数。</summary>
		public long Promoted;

		public long Blocked;

		public long Released;

		public long Locked;

		/// <summary>这一秒各决策周期开始时最新事件的最大投递延迟（毫秒）：决策看到的状态落后实际多久。</summary>
		public double LagMs;

		/// <summary>这一秒的过载统计。</summary>
		public OverutilizedStats Over;

		/// <summary>这一秒全部小核同时在忙的时间占比，与小核全忙时分流到 P 核的次数。</summary>
		public double SmallFull;

		public long Relieved;

		/// <summary>这一秒占小核最多的程序，没有时 Name 为 null。</summary>
		public SmallCoreUse TopSmall;

		/// <summary>秒末超线程 P 核两个超线程同时运行的时间占物理核占用的比例（按占用加权），没有超线程为 -1。</summary>
		public double CoRun;

		/// <summary>秒末 bigNoSmt 是否打开，以及扣除 bigNoSmt 线程之后的 E 核负载（auto 时，否则为 -1）。</summary>
		public bool NoSmtOn;

		public double NoSmtELoad;

		/// <summary>秒末 P 核是否忙，以及其余 P 核（不含关键线程的主核）的负载（算 P 核忙闲时，否则为 -1）。</summary>
		public bool PBusy;

		public double OtherPLoad;

		/// <summary>
		/// 这一秒前台关键线程的运行时间，与其中在小核上、在主核（含主核的超线程兄弟）上的时间，以及被抢占后排队的时间
		/// （以非等待状态切出到再次切入；毫秒，各关键线程合计）。
		/// </summary>
		public double CriticalRunMs;

		public double CriticalSmallMs;

		public double CriticalHomeMs;

		public double CriticalQueuedMs;

		/// <summary>这一秒关键线程在 E 核上的运行时间按切入时主核的状态（CacheStats.Cause*）分（毫秒）。</summary>
		public double[] CriticalCauseMs;

		/// <summary>这一秒前台进程结算的帧数、最长帧间隔与帧间隔突增次数（没有帧时间统计时帧数为 -1；结算比其它列晚约 FrameTracker.ReorderMs）。</summary>
		public FrameSecond Frames;

		/// <summary>秒末需求最大的用户会话线程。</summary>
		public string TopName;

		public int TopTid;

		public double TopNeed;

		/// <summary>该线程所在核心（类型 + 编号）与放置。</summary>
		public string TopCpu;

		public string TopWhere;
	}

	internal sealed class EngineSnapshot
	{
		public double TimeMs;

		public SchedMode Mode;

		public bool Acting;

		public bool PackEnabled;

		public bool Overutilized;

		/// <summary>服务启动以来的过载统计。</summary>
		public OverutilizedStats OverTotal;

		/// <summary>超线程开启：P 核按物理核作为一个域，按物理核占用判断过载。</summary>
		public bool SmtActive;

		public double[] CpuUtil;

		/// <summary>各逻辑处理器所在超线程物理核的占用 / 全部超线程同时运行的信号（与利用率同量纲），不在超线程物理核里为 -1。</summary>
		public double[] CoreUtil;

		public double[] CoreBoth;

		/// <summary>P 核域的占用之和（超线程物理核按物理核占用；没有超线程时等于 BigUtil）。</summary>
		public double BigOccupancy;

		/// <summary>超线程 P 核两个超线程同时运行的时间占物理核占用的比例（按占用加权），没有超线程为 -1。</summary>
		public double CoRun;

		/// <summary>PDH 采样的频率缩放；没有采样时为 null。</summary>
		public double[] FreqScale;

		/// <summary>上次快照以来决策周期（含快照与清理）的次数与耗时（毫秒），以及这段事件时间（秒）。</summary>
		public long TickCount;

		public double TickTotalMs;

		public double TickMaxMs;

		public double TickSeconds;

		/// <summary>最近的放置变化（按时间先后）。</summary>
		public PlacementChange[] Changes;

		/// <summary>最近每秒一条的时间线（按时间先后）。</summary>
		public TimelineEntry[] Timeline;

		public List<ThreadView> TopThreads;

		public List<ClusterView> Clusters;

		public int ThreadCount;

		public int PlacedBig;

		public int PlacedSmall;

		/// <summary>小核放置里的软限定（簇 + P 核）个数，其余是硬限定（只在簇里）。</summary>
		public int PlacedSoft;

		public int ActiveBig;

		public int HomeCores;

		public int PSpareCores;

		public int PCoreDomains;

		public int SmallBusy;

		public int SmallDomains;

		public double SmallUtil;

		public double SmallCapacity;

		public double BigUtil;

		public double BigCapacity;

		/// <summary>
		/// 小核全忙的时间占比（约 SchedTracker.SmallFullHalfMs 平滑）、运行以来全部小核同时在忙的时间占比，本模式是否据此分流后台线程（PolicyEngine.Relieves），
		/// 以及最近一秒占小核最多的几个程序（从多到少）。
		/// </summary>
		public double SmallFull;

		public double SmallFullShare;

		public bool RelieveSmall;

		public SmallCoreUse[] TopSmall = new SmallCoreUse[0];

		/// <summary>按原因的累计提升次数（PlaceReason 序号）与按类别的累计交还次数（ReleaseKind 序号）。</summary>
		public long[] Promotions;

		public long[] Releases;

		/// <summary>决策层的其余累计次数。</summary>
		public EngineCounters Counters;

		/// <summary>bigNoSmt 的取值（本机没有这个集合时为 Off）与当前是否打开。</summary>
		public NoSmtMode NoSmtMode;

		public bool NoSmtOn;

		/// <summary>扣除 bigNoSmt 线程之后的 E 核负载（利用率 / 容量），auto 时才有，否则为 -1。</summary>
		public double NoSmtELoad;

		/// <summary>运行以来 bigNoSmt 打开的时间占比（-1 为还没有）与现在用“主线程 + E 核”的线程数。</summary>
		public double NoSmtOnShare;

		public int NoSmtThreads;

		/// <summary>B 池起作用（配置 poolB 开着、动态决策层执行、有 P 核与小核）与现在用 B 池集合的线程数。</summary>
		public bool PoolBEnabled;

		public int PoolBThreads;

		/// <summary>算 P 核忙闲（区分关键线程或 B 池开着）、当前 P 核是否忙、运行以来忙的时间占比（-1 为还没有）。</summary>
		public bool PBusyTracked;

		public bool PBusy;

		public double PBusyShare;

		/// <summary>区分前台关键线程（配置 critical 开着、动态决策层执行、至少 2 个 P 核；与 bigNoSmt 无关）。</summary>
		public bool CriticalEnabled;

		/// <summary>前台关键线程数与上限、它们的主核（"P3、P5"，没有为 null）。</summary>
		public int CriticalCount;

		public int CriticalCap;

		public string ReservedCores;

		/// <summary>本机关键线程可以不用 E 核（bigNoSmt 起作用、至少 3 个 P 核），以及现在的关键线程里基础优先级高于同进程其它忙线程、不用 E 核的个数。</summary>
		public bool CriticalNoEAllowed;

		public int CriticalNoECount;

		/// <summary>其余 P 核（不含关键线程的主核）的负载（P 核忙闲按它切换）。</summary>
		public double OtherPLoad;

		/// <summary>前台进程用掉的 P 核个数（区分关键线程时才算），以及 P 核是否全部留给它（PolicyEngine.ForegroundHoldsP）。</summary>
		public double ForegroundCores;

		public bool ForegroundHoldsP;

		/// <summary>前台自己把 P 核用忙了，关键线程让出一部分 P 核：只留一个、主核只保留主线程（PolicyEngine.HomesGiveWay）。</summary>
		public bool HomesGiveWay;

		/// <summary>最近一次关键线程的理想处理器不是本服务设的主核的说明（没有为 null）。</summary>
		public string LastIdealMismatch;

		/// <summary>现在避开关键线程主核的非前台线程数（Placement.Fence）。</summary>
		public int FencedThreads;

		/// <summary>有帧时间统计（debug=on），统计的进程（-1 为没有）、最近 FrameTracker.WindowMs 的帧间隔（毫秒，按时间先后）、Present 事件计数与最近一次帧间隔突增。</summary>
		public bool FramesTracked;

		public int FramePid = -1;

		public float[] FrameIntervals;

		public FrameTotals FrameTotals;

		public FrameHitch LastHitch = new FrameHitch { TimeMs = -1.0 };

		/// <summary>运行以来关键线程的运行时间，与其中在小核上、在主核（含主核的超线程兄弟）上的时间，以及被抢占后排队的时间（毫秒）。</summary>
		public double CriticalRunMs;

		public double CriticalSmallRunMs;

		public double CriticalHomeRunMs;

		public double CriticalQueuedMs;

		/// <summary>前台进程（Win32k 焦点事件，带宽限期，-1 为不知道）、进程名，以及收到的焦点事件数。</summary>
		public int ForegroundPid;

		public string ForegroundName;

		/// <summary>焦点此刻所在的进程（不经宽限期，交互规则按它，-1 为不知道）与进程名。</summary>
		public int FocusPid = -1;

		public string FocusName;

		public long FocusEvents;

		public long CSwitchCount;

		public long ResyncCount;

		public long LateSegmentCount;

		public long CoreLateCount;

		public long TidReuseCount;

		public double CSwitchPerSec;

		/// <summary>本次与上次快照时的缓存统计累计值，差值除以 StatsSeconds 即每秒。</summary>
		public CacheStats Stats;

		public CacheStats PreviousStats;

		public double StatsSeconds;
	}
}
