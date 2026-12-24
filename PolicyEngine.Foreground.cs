using System;
using System.Collections.Generic;

namespace HybridCoreSched
{
	/// <summary>
	/// 动态决策层：前台进程、bigNoSmt、前台关键线程与 B 池（Intel 游戏线程指南：关键路径放高性能核、去掉超线程兄弟，其余的活用 E 核）。
	/// 三者互不依赖，各有配置开关；都要认前台进程。
	/// · 前台进程来自 Win32k 焦点事件；焦点换到别的进程持续 ForegroundGraceMs 才换（弹窗短暂抢走焦点不换）。按交互规则提升的“前台程序”另按焦点即时判断（InFocus）
	/// · bigNoSmt（超线程开启、有 E 核时，只对前台进程）：前台进程的线程放到 P 核时 CPU Set 为各 P 核主线程 + E 核，P 核主线程都忙时 Windows 用 E 核，
	///   不用超线程兄弟；auto 按扣除这些线程之后的 E 核负载开关
	/// · 前台关键线程（有没有超线程都有；前台进程放在 P 核的线程里 util_avg 最高的，以及放在哪个 E 核上都满足不了的，最多 P 核数的一半）先挑主核（最快的 P 核），
	///   主核从本服务放置的其它线程的集合里去掉；有超线程时连超线程兄弟也去掉（整核空着：Windows 选空闲处理器时先挑整个物理核都空的），
	///   前台进程自己把 P 核用忙了才只去掉主线程（HomesGiveWay）。关键线程自己的集合：bigNoSmt 打开时为主线程 + E 核（P 核主线程都忙时不会等），其中基础优先级高于同进程其它忙线程的只用各 P 核主线程
	///   （不用 E 核，主线程都忙时按优先级抢占，见 AbovePeers、CriticalNoEMinCores）；否则为全部 P 核
	/// · 有关键线程时（多半在打游戏），其它进程的线程不放到 P 核，已放的交还（YieldsP）；它们跑到关键线程主核上过的，集合改为全部核心去掉主核（Fenced）。
	///   前台进程用掉的 P 核不多时（一个重线程的桌面软件也会有关键线程）留一个出口：小核全忙照样把后台线程分流到主核以外的 P 核（ForegroundHoldsP、Relieves）
	/// · B 池：P 核忙时，前台进程放在 P 核的非关键线程（集合里本来没有 E 核的）改用全部 P 核 + E 核、只去掉关键线程的主核，P 核都忙时 Windows 用 E 核，
	///   不在 P 核上排队；关键线程留在 P 核
	/// · P 核忙闲（UpdatePBusy）：B 池按它切换；关键线程个数、是否整核保留还要看是不是前台自己用忙的
	/// </summary>
	internal sealed partial class PolicyEngine
	{
		/// <summary>
		/// 焦点换到别的进程持续该时间才换前台（原前台进程已退出、或之前还不知道前台时立即换）：弹窗、通知短暂抢走焦点时，
		/// 关键线程不取消，前台线程的集合也不来回换。
		/// </summary>
		public const double ForegroundGraceMs = 1000.0;

		/// <summary>
		/// bigNoSmt=auto 的门槛（扣除 bigNoSmt 线程之后的 E 核负载占容量）：不超过 NoSmtOnRatio 打开、达到 NoSmtOffRatio 关闭。
		/// 按 80% 装载上限，60% 时 4 个 E 核还空约 0.8 个核，75% 时只剩 0.2 个，溢出过去只能和后台抢。
		/// </summary>
		public const double NoSmtOnRatio = 0.6;

		public const double NoSmtOffRatio = 0.75;

		/// <summary>bigNoSmt=auto：切换条件持续该时间才切换，短暂的负载起伏不切。</summary>
		public const double NoSmtHoldMs = 1000.0;

		/// <summary>bigNoSmt=auto：每次切换后至少保持该时间（切换要给前台进程已在 P 核的线程重设 CPU Set）。</summary>
		public const double NoSmtDwellMs = 5000.0;

		/// <summary>前台关键线程的进入/退出条件持续该时间才改变：主核变了，本服务放置的其它线程都要重设 CPU Set，工作线程短暂冲高不改。</summary>
		public const double CriticalHoldMs = 1000.0;

		/// <summary>前台候选里 util_avg 最高的线程（按较低的门槛成为关键线程）上一轮挑中的还是候选时，别的候选要超过它这么多倍才换（见 LeadCandidate）。</summary>
		public const double LeadSwitchRatio = 1.1;

		/// <summary>
		/// 关键线程用不用 E 核看基础优先级（进程优先级类 + 线程相对优先级）：高于同进程其它忙线程（最近 PeerWindowMs 内运行过、util_avg 达到 ClusterMinNeed）的，
		/// bigNoSmt 打开时只用各 P 核主线程，不用 E 核。Windows 给醒来的线程选处理器时，集合里有空闲的处理器就用（E 核空着就去 E 核，不比优先级）；
		/// 都不空闲才选理想处理器，优先级比它上面正在跑的线程高才抢占，相等或更低就排队。去掉 E 核后主厨要靠抢占回到 P 核，占着它主核的多半是同进程的帮厨，
		/// 所以只在开发者把主厨设得比帮厨高时（Intel 给游戏的建议：关键路径的线程优先级调高）这样做。不看 CSwitch 里的当前优先级：线程醒来、窗口收到输入时
		/// 都会被临时抬高，醒得勤的普通线程大部分时间都显示高于 8；同进程线程同级（例如整个进程是高优先级类）时主厨抢不过帮厨，保留 E 核。
		/// 基础优先级读一次在 BasePriorityTtlMs 内有效；同进程最多看 PeerQueryMax 个线程。
		/// </summary>
		public const double PeerWindowMs = 1000.0;

		public const double BasePriorityTtlMs = 10000.0;

		private const int PeerQueryMax = 64;

		/// <summary>
		/// 关键线程不用 E 核至少要有的 P 核数：微软 GDK 的混合架构指南建议，至少 3 个高性能核时才把帧关键线程限定在高性能核上，
		/// 并让它能在这些核之间换；更少时让它也能用别的核。
		/// </summary>
		public const int CriticalNoEMinCores = 3;

		/// <summary>非前台进程的线程最近这么久内在关键线程主核上切入过（且需求不小），就让它避开主核（见 Fenced）。</summary>
		public const double FenceTouchMs = 1000.0;

		/// <summary>
		/// P 核忙闲：其余 P 核（不含关键线程的主核）的负载（占用 / 容量，超线程的 P 核按物理核占用）持续 PBusyHoldMs 达到 PBusyRatio 算忙，
		/// 持续 PBusyHoldMs 不超过 PFreeRatio 算不忙，切换后至少保持 PBusyDwellMs（第一次切换不受此限）。P 核忙时：
		/// · 前台进程自己用掉的 P 核也多的话（HomesGiveWay），只留一个关键线程（每个关键线程都占掉前台其它线程一个 P 核），有超线程时主核让出兄弟、只保留主线程——
		///   兄弟空着是给关键线程的保险，P 核忙时前台的其它线程更需要它；
		/// · B 池打开：前台进程放在 P 核的非关键线程可以用 E 核，不在 P 核上排队。
		/// </summary>
		public const double PBusyRatio = 0.75;

		public const double PFreeRatio = 0.6;

		public const double PBusyHoldMs = 1000.0;

		public const double PBusyDwellMs = 5000.0;

		/// <summary>
		/// 前台进程用掉的 P 核个数（它的线程在 P 核上的运行时间 / 经过的时间，按 ForegroundCoresTauMs 平滑）达到 P 核数的 ForegroundHeavyShare、且不少于
		/// ForegroundHeavyMinCores，算在大量用 P 核；不超过该数的 ForegroundLightRatio 倍持续 LightHoldMs 才算用得不多（见 ForegroundHoldsP）。
		/// 实机打游戏时 P 核至少用掉 26%，多数过半。一个线程最多用掉 1 个 P 核，P 核少的处理器上它就占四分之一以上，所以另有最低个数。
		/// 按时间而不按利用率：利用率乘了频率，P 核降频时会把游戏看轻。
		/// </summary>
		public const double ForegroundHeavyShare = 0.25;

		public const double ForegroundHeavyMinCores = 1.5;

		public const double ForegroundLightRatio = 0.8;

		public const double ForegroundCoresTauMs = 500.0;

		public const double LightHoldMs = 1000.0;

		/// <summary>bigNoSmt 的取值；本机没有这个集合（超线程关闭或没有 E 核）时为 Off。</summary>
		private readonly NoSmtMode _noSmtMode;

		/// <summary>bigNoSmt=auto 看余量的 E 核逻辑处理器（不含 LPE，集合里也没有 LPE）与它们的容量之和。</summary>
		private readonly int[] _eLps;

		private readonly double _eCapacity;

		/// <summary>bigNoSmt 当前打开（On；on 一直打开，auto 按 E 核余量开关）：打开时前台进程放到 P 核的线程用各 P 核主线程 + E 核。</summary>
		private readonly HoldToggle _noSmt;

		/// <summary>本轮扣除 bigNoSmt 线程之后的 E 核负载（利用率 / 容量），auto 时才算。</summary>
		private double _noSmtELoad;

		/// <summary>本轮的前台进程，-1 为不知道。</summary>
		private int _foregroundPid = -1;

		/// <summary>焦点所在、还在宽限期里的进程（-1 为没有）与焦点换过去的时刻。</summary>
		private int _pendingForegroundPid = -1;

		private double _pendingForegroundSinceMs;

		/// <summary>前台进程算在大量用 P 核的个数（见 ForegroundHeavyShare）。</summary>
		private readonly double _foregroundHeavyCores;

		/// <summary>前台进程用掉的 P 核个数（平滑后），以及上一轮时它的线程在 P 核上的累计运行时间（SchedTracker.CountedBigMsNow）。</summary>
		private double _foregroundCores;

		private double _foregroundBigMs;

		/// <summary>前台进程用掉的 P 核不多（On）。从“大量在用”开始；区分关键线程时才更新（见 UpdateForegroundCores）。</summary>
		private readonly HoldToggle _foregroundLight = new HoldToggle(false);

		/// <summary>
		/// 前台关键线程个数上限（P 核数的一半）：P 核少的处理器上主核都保留的话，别的线程只剩很少的 P 核。
		/// 只有一个 P 核时为 0：它的主核去掉后其它 P 核放置就没有 P 核可用了。
		/// </summary>
		private readonly int _criticalCap;

		/// <summary>区分前台关键线程：配置 critical 开着、动态决策层执行（要设主核）、至少 2 个 P 核；与 bigNoSmt 无关。</summary>
		private readonly bool _criticalEnabled;

		/// <summary>前台 util_avg 最高的线程以外，成为关键线程的 util_avg（最大小核容量：放在哪个 E 核上都满足不了）。</summary>
		private readonly double _criticalExtraUtil;

		/// <summary>关键线程可以不用 E 核：区分关键线程、bigNoSmt 在本机起作用（有“各 P 核主线程 + E 核”的集合）、至少 CriticalNoEMinCores 个 P 核。</summary>
		private readonly bool _criticalNoEAllowed;

		/// <summary>上一轮前台候选里 util_avg 最高的线程（见 LeadCandidate），没有为 null。</summary>
		private ThreadState _leadThread;

		/// <summary>读基础优先级时这一次已读过的进程优先级类（每次判断前清空）。</summary>
		private readonly Dictionary<int, uint> _priorityClasses = new Dictionary<int, uint>();

		/// <summary>本轮关键线程主核的主线程（逻辑处理器序号位掩码）：bigNoSmt 集合（前台非关键线程）去掉它们。</summary>
		private ulong _criticalPrimaries;

		/// <summary>本轮其余 P 核放置与软限定去掉的逻辑处理器：关键线程主核的全部超线程（整核保留），让出兄弟时（HomesGiveWay）只有主线程（没有超线程时两者相同）。</summary>
		private ulong _criticalMask;

		private int _criticalCount;

		/// <summary>B 池：配置 poolB 开着、动态决策层执行、本机有 P 核与小核；与 bigNoSmt、关键线程无关。</summary>
		private readonly bool _poolBEnabled;

		/// <summary>P 核忙（On，见 PBusyRatio）：B 池打开，前台自己用得多时关键线程让出一部分 P 核（HomesGiveWay）。从不忙开始；区分关键线程或 B 池开着时才更新。</summary>
		private readonly HoldToggle _pBusy = new HoldToggle(false);

		/// <summary>本轮其余 P 核（不含关键线程的主核）的负载：占用 / 容量（超线程的 P 核按物理核占用，两个超线程同时运行只算一次）。</summary>
		private double _otherPLoad;

		/// <summary>前台关键线程个数上限。</summary>
		public int CriticalCap
		{
			get { return _criticalCap; }
		}

		/// <summary>区分前台关键线程（见 _criticalEnabled）。</summary>
		public bool CriticalEnabled
		{
			get { return _criticalEnabled; }
		}

		/// <summary>关键线程可以不用 E 核（见 _criticalNoEAllowed）。</summary>
		public bool CriticalNoEAllowed
		{
			get { return _criticalNoEAllowed; }
		}

		/// <summary>前台进程算在大量用 P 核的个数（见 ForegroundHeavyShare）。</summary>
		public double ForegroundHeavyCores
		{
			get { return _foregroundHeavyCores; }
		}

		/// <summary>B 池起作用（见 _poolBEnabled）。</summary>
		public bool PoolBEnabled
		{
			get { return _poolBEnabled; }
		}

		/// <summary>要算 P 核忙闲：区分关键线程或 B 池开着。</summary>
		private bool TracksPBusy
		{
			get { return _criticalEnabled || _poolBEnabled; }
		}

		/// <summary>
		/// 每个决策周期取前台进程：焦点换到别的进程持续 ForegroundGraceMs 才换；焦点所在的进程退出了（跟踪器清成 -1）而前台进程还在时不换；
		/// 前台进程已退出、或之前还不知道前台时立即换。宽限期里焦点回到前台进程的，计一次焦点短暂离开。
		/// </summary>
		private void UpdateForeground(double now)
		{
			int pid = _tracker.ForegroundPid;
			bool alive = _foregroundPid > 0 && _tracker.ProcessAlive(_foregroundPid);
			if (pid == _foregroundPid || (pid <= 0 && alive))
			{
				if (_pendingForegroundPid > 0)
				{
					_counters.FocusBlips++;
					_pendingForegroundPid = -1;
				}
				return;
			}
			if (!alive)
			{
				_foregroundPid = pid;
				_pendingForegroundPid = -1;
				return;
			}
			if (pid != _pendingForegroundPid)
			{
				_pendingForegroundPid = pid;
				_pendingForegroundSinceMs = now;
			}
			if (now - _pendingForegroundSinceMs >= ForegroundGraceMs)
			{
				_foregroundPid = pid;
				_pendingForegroundPid = -1;
			}
		}

		/// <summary>
		/// 前台进程用掉几个 P 核（见 ForegroundHeavyShare）：两轮之间它的线程在 P 核上的运行时间 / 经过的时间，再平滑。超线程的两个逻辑处理器各算各的，
		/// 两个都在跑前台的线程时算 2 个：宁可看重一些，P 核留给前台。换了前台进程从现在重新计，平滑值接着用——新前台要持续 CriticalHoldMs 才有关键线程，那时已经跟上了。
		/// </summary>
		private void UpdateForegroundCores(double now)
		{
			if (!_criticalEnabled)
			{
				return;
			}
			if (_tracker.CountedPid != _foregroundPid)
			{
				_tracker.CountedPid = _foregroundPid;
				_foregroundBigMs = _tracker.CountedBigMsNow(now);
			}
			double ran = _tracker.CountedBigMsNow(now);
			double dt = now - _lastTickMs;
			if (dt > 0.0)
			{
				double cores = Math.Max(0.0, ran - _foregroundBigMs) / dt;
				_foregroundCores += (cores - _foregroundCores) * (1.0 - Pelt.ExpNeg(dt / ForegroundCoresTauMs));
			}
			_foregroundBigMs = ran;
			if (_foregroundLight.On)
			{
				_foregroundLight.Update(_foregroundCores >= _foregroundHeavyCores, now, 0.0, 0.0);
			}
			else
			{
				_foregroundLight.Update(_foregroundCores <= _foregroundHeavyCores * ForegroundLightRatio, now, LightHoldMs, 0.0);
			}
		}

		/// <summary>前台进程用掉的 P 核不多（见 ForegroundHeavyShare）。能效模式不把后台线程分流到 P 核，不看用掉多少，都算多。</summary>
		private bool ForegroundLight
		{
			get { return _params.RelieveSmall && _foregroundLight.On; }
		}

		/// <summary>P 核全部留给前台进程：它有关键线程、用掉的 P 核也多（打游戏）。小核全忙也不把后台线程分流过去，已在 P 核的让出来。</summary>
		private bool ForegroundHoldsP
		{
			get { return _criticalCount > 0 && !ForegroundLight; }
		}

		/// <summary>
		/// P 核忙时关键线程让出一部分 P 核：只留一个关键线程、主核只保留主线程（见 PBusyRatio）。这是让给前台进程自己的其它线程用的；前台用得不多时，
		/// P 核是别的程序占忙的（多半是小核全忙分流过去的），不让：后台线程在主核的超线程兄弟上跑，会和关键线程抢同一个物理核，把它拖慢。
		/// </summary>
		private bool HomesGiveWay
		{
			get { return _pBusy.On && !ForegroundLight; }
		}

		/// <summary>
		/// bigNoSmt=auto 按扣除 bigNoSmt 线程之后的 E 核负载开关：打开时持续 NoSmtHoldMs 达到 NoSmtOffRatio 关闭，关闭时持续 NoSmtHoldMs 不超过 NoSmtOnRatio 打开，
		/// 切换后至少保持 NoSmtDwellMs。不扣除的话，打开后前台溢出到 E 核的活抬高负载触发关闭，关闭后负载回落又打开。
		/// 开关或前台变了，已在 P 核的线程在主循环里换集合（ChangeSet）。
		/// </summary>
		private void UpdateNoSmt(double now)
		{
			if (_noSmtMode == NoSmtMode.Off)
			{
				return;
			}
			CountNoSmtTime(now);
			if (_noSmtMode != NoSmtMode.Auto)
			{
				return;
			}
			double other = 0.0;
			foreach (int lp in _eLps)
			{
				other += _tracker.OtherUtilNow(lp, now);
			}
			_noSmtELoad = _eCapacity > 0.0 ? other / _eCapacity : 0.0;
			if (_noSmt.Update(_noSmt.On ? _noSmtELoad >= NoSmtOffRatio : _noSmtELoad <= NoSmtOnRatio, now, NoSmtHoldMs, NoSmtDwellMs))
			{
				_counters.NoSmtSwitches++;
			}
		}

		/// <summary>
		/// 前台关键线程：前台进程放在 P 核的线程（用哪种 P 核集合都算）里，util_avg 最高的那个（LeadCandidate，带迟滞）持续 CriticalHoldMs 超过本模式小核放不下的需求
		/// （CriticalLeadRatio），其余的持续超过最大小核容量，就成为关键线程，最多 _criticalCap 个；util_avg 持续 CriticalHoldMs 低于成为时门槛的 ReturnMargin，
		/// 或不再是前台进程、离开 P 核时取消。已是关键线程的保留名额，不被 util 更高的新线程顶掉（主核不来回换）。
		/// 按 util_avg 而不按需求：线程停下后 util_est 不变，按需求的话它会一直空占着主核；util_avg 停下后约 1 秒就降下来。
		/// 最高的那个门槛低一些：游戏主线程的需求常跨在最大小核容量上下，按它判断的话主核时有时无。
		/// P 核忙闲在这里一起更新（按留下的关键线程的主核以外的 P 核算）：前台自己把 P 核用忙了（HomesGiveWay）就只留 util_avg 最高的一个关键线程。
		/// 不区分关键线程时（见 _criticalEnabled）只按全部 P 核更新 P 核忙闲（B 池要用）；设理想处理器被拒绝（受保护进程）的线程没有主核，也不算。
		/// 最后把要保留的主核告诉跟踪器（SchedTracker.ReservedLps），非前台进程的线程切入主核时记下来（见 Fenced）。
		/// </summary>
		private void UpdateCritical(double now)
		{
			_criticalPrimaries = 0;
			_criticalMask = 0;
			_criticalCount = 0;
			if (!_criticalEnabled)
			{
				if (_poolBEnabled)
				{
					UpdatePBusy(now, 0UL);
				}
				return;
			}
			// 前台候选里 util_avg 最高的线程（多半是主线程）按较低的门槛
			Entry top = LeadCandidate();
			// 先看已有的关键线程，取消的让出名额
			int count = 0;
			ulong homes = 0;
			Entry highest = null;
			foreach (Entry e in _entries)
			{
				ThreadState th = e.Thread;
				if (!th.Critical)
				{
					continue;
				}
				if (!CriticalCandidate(e) || Persists(th, e.UtilNow < th.CriticalExitUtil, now))
				{
					SetCritical(e, false, 0.0, now);
					continue;
				}
				count++;
				homes |= HomeBits(th, false);
				if (highest == null || e.UtilNow > highest.UtilNow)
				{
					highest = e;
				}
			}
			UpdatePBusy(now, homes);
			bool giveWay = HomesGiveWay;
			if (giveWay && count > 1)
			{
				// 前台自己把 P 核用忙了：只留 util_avg 最高的一个关键线程，别的主核让出来
				foreach (Entry e in _entries)
				{
					if (e.Thread.Critical && e != highest)
					{
						SetCritical(e, false, 0.0, now);
					}
				}
				count = 1;
			}
			int limit = giveWay ? Math.Min(1, _criticalCap) : _criticalCap;
			double leadUtil = _topology.SmallCapacityMax * CriticalLeadRatio(_params);
			foreach (Entry e in _entries)
			{
				ThreadState th = e.Thread;
				if (th.Critical)
				{
					continue;
				}
				if (!CriticalCandidate(e))
				{
					th.CriticalCondMs = -1.0;
					continue;
				}
				double bar = e == top ? leadUtil : _criticalExtraUtil;
				if (Persists(th, e.UtilNow > bar, now) && count < limit)
				{
					SetCritical(e, true, bar * ReturnMargin, now);
					count++;
				}
			}
			ulong primaries = 0;
			ulong cores = 0;
			foreach (Entry e in _entries)
			{
				if (e.Thread.Critical)
				{
					primaries |= HomeBits(e.Thread, false);
					cores |= HomeBits(e.Thread, true);
				}
			}
			_criticalPrimaries = primaries;
			_criticalMask = giveWay ? primaries : cores;
			_criticalCount = count;
			_tracker.ReservedLps = _criticalMask;
		}

		/// <summary>
		/// 前台候选里 util_avg 最高的线程（多半是主线程，按较低的门槛成为关键线程），没有候选为 null。上一轮挑中的还是候选时，别的候选要超过它 LeadSwitchRatio 倍才换：
		/// 两个 util 相近的线程每轮轮流当最高的话，不是最高的那个按较高的门槛判断，各自持续 CriticalHoldMs 的计时都会被清零，哪个也成不了关键线程。
		/// </summary>
		private Entry LeadCandidate()
		{
			Entry best = null;
			Entry previous = null;
			foreach (Entry e in _entries)
			{
				if (!CriticalCandidate(e))
				{
					continue;
				}
				if (e.Thread == _leadThread)
				{
					previous = e;
				}
				if (best == null || e.UtilNow > best.UtilNow)
				{
					best = e;
				}
			}
			Entry lead = previous != null && best.UtilNow <= previous.UtilNow * LeadSwitchRatio ? previous : best;
			_leadThread = lead != null ? lead.Thread : null;
			return lead;
		}

		/// <summary>本模式下前台 util_avg 最高的线程成为关键线程的门槛（占最大小核容量的比例）：小核优先填充按前台程序的填充上限，能耗模型按放得下的上限。</summary>
		public static double CriticalLeadRatio(ModeParams p)
		{
			return p.UseEnergyModel ? Pelt.FitsRatio : p.FillRatio;
		}

		/// <summary>能成为关键线程的线程：前台进程放在 P 核（bigNoSmt 集合或全部 P 核都行）、能设主核的。</summary>
		private bool CriticalCandidate(Entry e)
		{
			ThreadState th = e.Thread;
			return th.Placement == Placement.Big && !th.NoIdeal && IsForeground(th);
		}

		/// <summary>
		/// P 核忙闲（见 PBusyRatio）：按其余 P 核（不含关键线程的主核 homes，没有关键线程时为全部 P 核）的负载，持续 PBusyHoldMs 达到 PBusyRatio 变忙、
		/// 不超过 PFreeRatio 变不忙，切换后至少保持 PBusyDwellMs（第一次切换不受此限）。负载按物理核占用（超线程的 P 核两个超线程同时运行只算一次），
		/// 与过载的判法相同：两个超线程利用率相加会把同一个物理核算两遍，超线程机器上更容易判成忙，一忙就让出整核保留、只留 1 个关键线程。
		/// </summary>
		private void UpdatePBusy(double now, ulong homes)
		{
			CountPBusyTime(now);
			double occupancy = 0.0;
			double capacity = 0.0;
			for (int i = 0; i < _domains.Length; i++)
			{
				Domain d = _domains[i];
				if (d.Big && !Reserved(i, homes))
				{
					occupancy += d.Occupancy;
					capacity += d.Capacity;
				}
			}
			_otherPLoad = capacity > 0.0 ? occupancy / capacity : 0.0;
			if (_pBusy.Update(_pBusy.On ? _otherPLoad <= PFreeRatio : _otherPLoad >= PBusyRatio, now, PBusyHoldMs, PBusyDwellMs))
			{
				_counters.PBusySwitches++;
			}
		}

		/// <summary>关键线程的进入/退出条件持续成立 CriticalHoldMs；不成立时重新计时。</summary>
		private static bool Persists(ThreadState th, bool condition, double now)
		{
			if (!condition)
			{
				th.CriticalCondMs = -1.0;
				return false;
			}
			if (th.CriticalCondMs < 0.0)
			{
				th.CriticalCondMs = now;
			}
			return now - th.CriticalCondMs >= CriticalHoldMs;
		}

		/// <summary>
		/// 成为（exitUtil 为取消的 util_avg）/ 不再是关键线程。用不用 E 核在成为关键线程时按基础优先级定下（见 AbovePeers），当关键线程期间不变：
		/// 开发者很少在运行中改线程优先级，集合也不必跟着来回换。
		/// </summary>
		private void SetCritical(Entry e, bool critical, double exitUtil, double now)
		{
			ThreadState th = e.Thread;
			string from = _config.Debug ? WhereText(th) : null;
			th.Critical = critical;
			th.CriticalCondMs = -1.0;
			th.CriticalExitUtil = exitUtil;
			th.CriticalPeerPriority = -1;
			th.CriticalNoE = critical && _criticalNoEAllowed && AbovePeers(th, now);
			_counters.CriticalChanges++;
			if (critical)
			{
				// 状态文件按快照间的差值统计关键线程在主核、E 核上的运行时间与排队时间，从成为关键线程时算起
				th.Diag.SnapRunMs = th.TotalRunMs;
				th.Diag.SnapSmallRunMs = th.Diag.SmallRunMs;
				th.Diag.SnapHomeRunMs = th.Diag.HomeRunMs;
				th.Diag.SnapQueuedMs = th.Diag.QueuedMs;
			}
			LogChange(e, from, !critical ? "不再是关键线程" : CriticalEnterText(th), now);
		}

		/// <summary>成为关键线程的记录：能不用 E 核的机器上注明它与同进程其它忙线程的基础优先级。</summary>
		private string CriticalEnterText(ThreadState th)
		{
			if (!_criticalNoEAllowed)
			{
				return "成为关键线程";
			}
			return "成为关键线程（基础优先级 " + PriorityText(th.BasePriority) + "，同进程其它忙线程最高 " + PriorityText(th.CriticalPeerPriority) +
				(th.CriticalNoE ? "，不用 E 核）" : "）");
		}

		/// <summary>优先级显示：-1（读不到）为 "?"。</summary>
		public static string PriorityText(int priority)
		{
			return priority >= 0 ? priority.ToString() : "?";
		}

		/// <summary>
		/// 关键线程的基础优先级是否高于同进程其它忙线程（最近 PeerWindowMs 内运行过、util_avg 达到 ClusterMinNeed、不是关键线程，最多看 PeerQueryMax 个）的最高基础优先级；
		/// 同进程没有这样的线程时与进程优先级类的普通级别比（普通类 8、高优先级类 13）。比较对象记在 CriticalPeerPriority。读不到关键线程自己的基础优先级时为 false（保留 E 核）。
		/// 只在成为关键线程时读，每次几次到几十次系统调用。
		/// </summary>
		private bool AbovePeers(ThreadState chef, double now)
		{
			_priorityClasses.Clear();
			int own = BasePriorityOf(chef, now);
			if (own < 0)
			{
				return false;
			}
			int peers = -1;
			int queried = 0;
			foreach (ThreadState th in _tracker.Threads.Values)
			{
				if (th == chef || th.Pid != chef.Pid || th.Critical || th.Gone || (th.RunningCpu < 0 && now - th.LastRunMs > PeerWindowMs) ||
					_tracker.UtilNow(th, now) < ClusterMinNeed)
				{
					continue;
				}
				if (++queried > PeerQueryMax)
				{
					break;
				}
				peers = Math.Max(peers, BasePriorityOf(th, now));
			}
			if (peers < 0)
			{
				uint priorityClass = PlacementActuator.ProcessPriorityClass(chef.Pid, _priorityClasses);
				peers = priorityClass != 0 ? PlacementActuator.BaseOf(priorityClass, 0) : -1;
			}
			chef.CriticalPeerPriority = peers;
			return peers >= 0 && own > peers;
		}

		/// <summary>线程的基础优先级：BasePriorityTtlMs 内读过的直接用，否则重读（读不到为 -1）。</summary>
		private int BasePriorityOf(ThreadState th, double now)
		{
			if (th.BasePriorityMs < 0.0 || now - th.BasePriorityMs > BasePriorityTtlMs)
			{
				th.BasePriority = PlacementActuator.BasePriority(th.Pid, th.Tid, _priorityClasses);
				th.BasePriorityMs = now;
			}
			return th.BasePriority;
		}

		/// <summary>
		/// 线程主核在逻辑处理器位掩码里的位：whole 为全部超线程，否则只有主线程（没有超线程时两者相同）；没有主核为 0。
		/// 序号 64 以上的逻辑处理器不在掩码里，这样的主核不保留。
		/// </summary>
		private ulong HomeBits(ThreadState th, bool whole)
		{
			if (th.HomeDomain < 0)
			{
				return 0;
			}
			int[] lps = _domains[th.HomeDomain].Lps;
			ulong bits = 0;
			for (int k = 0; k < (whole ? lps.Length : 1); k++)
			{
				if (lps[k] < 64)
				{
					bits |= 1UL << lps[k];
				}
			}
			return bits;
		}

		/// <summary>P 核域的主线程在 mask（逻辑处理器位掩码）里：关键线程的主核。</summary>
		private bool Reserved(int domain, ulong mask)
		{
			if (mask == 0)
			{
				return false;
			}
			int lp = _domains[domain].Lps[0];
			return lp < 64 && (mask & (1UL << lp)) != 0;
		}

		/// <summary>线程属于本轮的前台进程（带宽限期，见 UpdateForeground）。</summary>
		private bool IsForeground(ThreadState th)
		{
			return _foregroundPid > 0 && th.Pid == _foregroundPid;
		}

		/// <summary>
		/// 线程属于前台程序（需求与提升按交互规则）：焦点进程，或与它同名、同会话的进程（浏览器、Electron 程序干活的多是子进程）。
		/// 按焦点即时判断，不等前台的宽限期：切到一个程序马上按它的突发提升。弹窗短暂抢走焦点时，游戏线程这一会儿按 util_avg 判断，
		/// 已在 P 核的要持续到交还延迟才交还，关键线程与“P 核让给前台”按带宽限期的前台进程照旧。
		/// 焦点不知道（订阅失败、服务启动后还没收到、焦点所在的进程刚退出）时按用户会话判断（与 2.27 相同）。
		/// </summary>
		private bool InFocus(ThreadState th)
		{
			if (_focusPid <= 0)
			{
				return th.Session != 0;
			}
			return th.Pid == _focusPid ||
				(_focusName != null && th.Session == _focusSession && string.Equals(th.ProcessName, _focusName, StringComparison.OrdinalIgnoreCase));
		}

		/// <summary>放到 P 核时用各 P 核主线程 + E 核的集合：bigNoSmt 打开（on，或 auto 且 E 核有余量）时只对前台进程的线程（本机有这个集合时）。</summary>
		private bool BigNoSmt(Entry e)
		{
			return _noSmt.On && IsForeground(e.Thread);
		}

		/// <summary>
		/// 放到 P 核时用 B 池（全部 P 核 + E 核）：B 池开着、P 核忙时，前台进程的非关键线程（用 bigNoSmt 集合的本来就有 E 核，不算）。
		/// 关键线程留在 P 核：它的主核从别的放置线程的集合里去掉了，醒来时主核多半空着。
		/// </summary>
		private bool PoolB(Entry e)
		{
			return _poolBEnabled && _pBusy.On && IsForeground(e.Thread) && !e.Thread.Critical;
		}

		/// <summary>线程放到 P 核时用的集合：bigNoSmt（不用 E 核的关键线程只用各 P 核主线程）、B 池，或全部 P 核。</summary>
		private BigSetKind BigSetFor(Entry e)
		{
			if (BigNoSmt(e))
			{
				return e.Thread.Critical && e.Thread.CriticalNoE ? BigSetKind.Primaries : BigSetKind.NoSmt;
			}
			return PoolB(e) ? BigSetKind.PoolB : BigSetKind.P;
		}

		/// <summary>
		/// 线程要把 P 核让给前台进程：前台进程有关键线程（多半在打游戏）时，其它进程的线程不按负载放到 P 核（放不进小核、小核已满、能耗、小核过载都不放，
		/// alwaysBig 照常），已放在 P 核的按交还的迟滞交还，交给 Windows（电源设置让非前台的 QoS 首选小核，P 核有空闲时 Windows 仍会用）。
		/// 否则它们的集合是全部 P 核（只去掉关键线程的主核，超线程兄弟也能用），需求高的还先挑快核作主核，和前台的线程抢 P 核。
		/// 与 Android 的 cpuset（后台进程不进大核，大核留给前台应用）、macOS 把后台的活放到 E 核同一个思路。
		/// 前台进程用掉的 P 核不多时（见 ForegroundHoldsP），小核全忙仍会分流后台线程（Relieves），分流过去的按平常的规则留在 P 核、交还。
		/// </summary>
		private bool YieldsP(Entry e)
		{
			return _criticalCount > 0 && !IsForeground(e.Thread) && (ForegroundHoldsP || e.Thread.Placement != Placement.Big);
		}

		/// <summary>
		/// 非前台进程的线程避开关键线程的主核（Placement.Fence：全部核心去掉 _criticalMask，没让出兄弟时连超线程兄弟）。2.27 起有关键线程时它们让出 P 核、交给 Windows，
		/// 本服务不放置它们，“主核从其它放置线程的集合里去掉”对它们不起作用；而没放置的线程占着主核，一直是关键线程去 E 核的头号原因。
		/// 条件：有关键线程且主核已定、它不是前台进程的、不是关键线程、按规则交给 Windows（含让出 P 核的），并且已经在避开，或需求不小（Significant）、
		/// 最近 FenceTouchMs 内在主核上切入过。已在避开的跑不到主核上，不再要求“最近切入过”，关键线程都取消或它成了前台进程才放开。
		/// 只少一个核，别的 P 核与 E 核照样能用，判断错了也几乎没有代价。
		/// </summary>
		private bool Fenced(Entry e, double now)
		{
			ThreadState th = e.Thread;
			if (_criticalMask == 0 || th.Critical || IsForeground(th))
			{
				return false;
			}
			return th.Placement == Placement.Fence || (Significant(e) && th.ReservedRunMs >= 0.0 && now - th.ReservedRunMs <= FenceTouchMs);
		}

		/// <summary>
		/// 放置的集合里还要去掉的 P 核逻辑处理器（位掩码）：关键线程以外的 P 核放置与软限定去掉关键线程的主核——bigNoSmt 集合（前台其它线程）只有主线程可去，
		/// 全部 P 核的集合（其它进程，以及 bigNoSmt 没打开时的前台进程）、B 池、软限定（簇 + P 核）与避开主核的放置按 _criticalMask（没让出兄弟时连超线程兄弟）；
		/// 关键线程自己、硬限定与交给 Windows 为 0。
		/// </summary>
		private ulong ExcludedFor(Entry e, Placement placement, bool soft)
		{
			if (e.Thread.Critical)
			{
				return 0UL;
			}
			switch (placement)
			{
			case Placement.Big:
				return BigNoSmt(e) ? _criticalPrimaries : _criticalMask;
			case Placement.Small:
				return soft ? _criticalMask : 0UL;
			case Placement.Fence:
				return _criticalMask;
			default:
				return 0UL;
			}
		}

		/// <summary>
		/// 已放置的线程的集合与现在的规则不符：P 核放置的集合种类变了（bigNoSmt 开关、前台、P 核忙闲或是否关键线程变了），
		/// 或 P 核放置、软限定、避开主核的放置要避开的关键线程主核变了（关键线程增减、换主核、P 核忙闲切换）。
		/// </summary>
		private bool SetStale(Entry e)
		{
			ThreadState th = e.Thread;
			switch (th.Placement)
			{
			case Placement.Big:
				return th.BigSet != BigSetFor(e) || th.ExcludedLps != ExcludedFor(e, Placement.Big, false);
			case Placement.Small:
				return th.Soft && th.ExcludedLps != ExcludedFor(e, Placement.Small, true);
			case Placement.Fence:
				return th.ExcludedLps != ExcludedFor(e, Placement.Fence, false);
			default:
				return false;
			}
		}

		/// <summary>
		/// 迟滞开关（bigNoSmt=auto、P 核忙闲共用）：切换条件持续 holdMs 才切换，切换后至少保持 dwellMs（第一次切换不受此限）。只在 ETW 线程上用。
		/// </summary>
		private sealed class HoldToggle
		{
			/// <summary>上次切换的时刻（-1 为还没切换过）与切换条件开始连续成立的时刻（-1 为不成立）。</summary>
			private double _switchedMs = -1.0;

			private double _condSinceMs = -1.0;

			public HoldToggle(bool on)
			{
				On = on;
			}

			public bool On { get; private set; }

			/// <summary>flip：切换条件此刻成立（开着时是关的条件，关着时是开的条件）。切换了返回 true。</summary>
			public bool Update(bool flip, double now, double holdMs, double dwellMs)
			{
				if (!flip)
				{
					_condSinceMs = -1.0;
					return false;
				}
				if (_condSinceMs < 0.0)
				{
					_condSinceMs = now;
				}
				if (now - _condSinceMs < holdMs || (_switchedMs >= 0.0 && now - _switchedMs < dwellMs))
				{
					return false;
				}
				On = !On;
				_switchedMs = now;
				_condSinceMs = -1.0;
				return true;
			}
		}
	}
}
