using System;
using System.Collections.Generic;
using System.Threading;

namespace HybridCoreSched
{
	// 动态决策层：状态文件用的计数、快照、时间线与放置变化记录（快照与记录只在 debug=on 时生成），不参与决策。
	internal sealed partial class PolicyEngine
	{
		/// <summary>快照间隔（事件时间）。</summary>
		private const double SnapshotMs = 1000.0;

		/// <summary>快照里需求最高的线程条数。</summary>
		private const int TopCount = 16;

		/// <summary>保留的最近放置变化条数。</summary>
		private const int ChangeLogSize = 128;

		/// <summary>时间线保留的秒数（每个快照一条）。</summary>
		private const int TimelineSize = 60;

		/// <summary>快照里占小核最多的程序个数。</summary>
		private const int TopSmallCount = 5;

		/// <summary>累计次数（快照时整体复制）。</summary>
		private EngineCounters _counters;

		/// <summary>按原因的提升次数（PlaceReason 序号）与按类别的交还次数（ReleaseKind 序号）。</summary>
		private readonly long[] _promotions = new long[(int)PlaceReason.Fence + 1];

		private readonly long[] _releases = new long[(int)ReleaseKind.Count];

		/// <summary>最近的放置变化（环形缓冲区，_changeCount 为累计条数）。</summary>
		private readonly PlacementChange[] _changes = new PlacementChange[ChangeLogSize];

		private long _changeCount;

		/// <summary>每秒一条的时间线（环形缓冲区，_timelineCount 为累计条数）。</summary>
		private readonly TimelineEntry[] _timeline = new TimelineEntry[TimelineSize];

		private long _timelineCount;

		/// <summary>上一条时间线时的提升/受阻/交还/限定累计次数（求这一秒的次数）。</summary>
		private long _lastPromotedTotal;

		private long _lastBlockedTotal;

		private long _lastReleasedTotal;

		private long _lastLockedTotal;

		private long _lastRelievedTotal;

		/// <summary>各程序（按进程名合计）自上次快照以来在小核上的运行时间（毫秒）。</summary>
		private readonly Dictionary<string, double> _smallRunByName = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

		/// <summary>收到第一个事件的时刻：运行以来的占比从这里算起。</summary>
		private double _firstEventMs;

		/// <summary>上次快照以来各决策周期开始时的最大事件投递延迟（毫秒）。</summary>
		private double _lagMaxMs;

		/// <summary>启动以来的过载统计、上一条时间线时的值（求这一秒的增量），以及上一个决策周期是否过载（数进入过载的次数）。</summary>
		private OverutilizedStats _overTotal;

		private OverutilizedStats _lastOverTotal;

		private bool _wasOverutilized;

		private long _lastSnapshotCSwitch;

		/// <summary>上次快照以来决策周期的次数与耗时（毫秒，QPC 计）。</summary>
		private long _tickCount;

		private double _tickTotalMs;

		private double _tickMaxMs;

		private CacheStats _lastStats;

		private double _lastStatsMs;

		/// <summary>运行以来（按快照累计）关键线程的运行时间，与其中在小核上、在主核上的时间，以及被抢占后排队的时间（毫秒）。</summary>
		private double _criticalRunMs;

		private double _criticalSmallRunMs;

		private double _criticalHomeRunMs;

		private double _criticalQueuedMs;

		/// <summary>最近一次关键线程的理想处理器不是本服务设的主核的说明。</summary>
		private string _lastIdealMismatch;

		/// <summary>运行以来 bigNoSmt 打开的时间与总时间（事件时间，毫秒，按决策周期累计）。</summary>
		private double _noSmtOnMs;

		private double _noSmtTotalMs;

		/// <summary>运行以来 P 核忙的时间与算了 P 核忙闲的总时间（事件时间，毫秒，按决策周期累计）。</summary>
		private double _pBusyMs;

		private double _pBusyTotalMs;

		private EngineSnapshot _snapshot;

		public EngineSnapshot Snapshot
		{
			get { return Volatile.Read(ref _snapshot); }
		}

		/// <summary>记下决策周期开始时最新事件落后的时间。</summary>
		private void NoteLag(double lagMs)
		{
			if (lagMs > _lagMaxMs)
			{
				_lagMaxMs = lagMs;
			}
		}

		/// <summary>记下一个决策周期（含快照与清理）的耗时。</summary>
		private void NoteTickCost(double costMs)
		{
			_tickCount++;
			_tickTotalMs += costMs;
			if (costMs > _tickMaxMs)
			{
				_tickMaxMs = costMs;
			}
		}

		/// <summary>bigNoSmt 打开的时间与总时间：距上个决策周期的时长记到这一轮切换前的状态上。</summary>
		private void CountNoSmtTime(double now)
		{
			double dt = now - _lastTickMs;
			if (dt > 0.0)
			{
				_noSmtTotalMs += dt;
				if (_noSmt.On)
				{
					_noSmtOnMs += dt;
				}
			}
		}

		/// <summary>P 核忙的时间与总时间：距上个决策周期的时长记到这一轮切换前的状态上。</summary>
		private void CountPBusyTime(double now)
		{
			double dt = now - _lastTickMs;
			if (dt > 0.0)
			{
				_pBusyTotalMs += dt;
				if (_pBusy.On)
				{
					_pBusyMs += dt;
				}
			}
		}

		/// <summary>每个决策周期记一次过载状态（时间线与累计的过载统计）。</summary>
		private void CountOverutilized()
		{
			_overTotal.Ticks++;
			if (_overutilized)
			{
				_overTotal.Over++;
				if (!_wasOverutilized)
				{
					_overTotal.Enters++;
				}
				if (_pSpare < _pDomainCount)
				{
					_overTotal.BigOver++;
				}
				if (_smallBusy > 0)
				{
					_overTotal.SmallOver++;
				}
			}
			_wasOverutilized = _overutilized;
		}

		/// <summary>当前目标因 P 核放不下（pack 为小核余量不足）未执行：每个目标只计一次。</summary>
		private void CountBlocked(ThreadState th, bool pack)
		{
			if (th.Diag.BlockCounted)
			{
				return;
			}
			th.Diag.BlockCounted = true;
			if (pack)
			{
				_counters.PackBlocked++;
			}
			else
			{
				_counters.Blocked++;
			}
		}

		/// <summary>当前目标因往返抑制未执行：每个目标只计一次。</summary>
		private void CountHold(ThreadState th)
		{
			if (th.Diag.HoldCounted)
			{
				return;
			}
			th.Diag.HoldCounted = true;
			_counters.HoldBlocked++;
		}

		/// <summary>目标变了或作废：受阻与往返抑制重新计数。</summary>
		private static void ClearTargetCounts(ThreadState th)
		{
			th.Diag.BlockCounted = false;
			th.Diag.HoldCounted = false;
		}

		/// <summary>记一条放置变化（环形缓冲区，快照时复制给状态文件）；debug=off 时不记。</summary>
		private void LogChange(Entry e, string from, string why, double now)
		{
			if (!_config.Debug)
			{
				return;
			}
			ThreadState th = e.Thread;
			_changes[(int)(_changeCount++ % ChangeLogSize)] = new PlacementChange
			{
				TimeMs = now,
				Pid = th.Pid,
				Tid = th.Tid,
				Name = th.ProcessName,
				From = from,
				To = WhereText(th),
				Why = why,
				Need = e.Need,
				Cpu = th.RunningCpu >= 0 ? th.RunningCpu : th.LastCpu
			};
		}

		/// <summary>
		/// 前台进程的帧间隔突增（FrameTracker 判定的卡顿）：也记进放置变化，与前后的放置变化按时间排在一起，时间是突增那一帧 Present 的时刻。
		/// 这一条没有位置、需求与所在核（Need、Cpu 为 -1）。
		/// </summary>
		private void LogHitch(FrameHitch hitch)
		{
			_changes[(int)(_changeCount++ % ChangeLogSize)] = new PlacementChange
			{
				TimeMs = hitch.TimeMs,
				Pid = hitch.Pid,
				Tid = hitch.Tid,
				Name = _tracker.NameOf(hitch.Pid),
				From = "-",
				To = "-",
				Why = "帧间隔突增 " + hitch.IntervalMs.ToString("F1") + "ms（近期 " + hitch.BaselineMs.ToString("F1") + "ms）",
				Need = -1.0,
				Cpu = -1
			};
		}

		/// <summary>由容量/负载判定提升到 P 核（不含 alwaysBig）且最近仍在运行的线程。</summary>
		private static bool IsActiveBig(ThreadState th, double now)
		{
			return th.Placement == Placement.Big && th.Reason != PlaceReason.AlwaysBig && RanRecently(th, now);
		}

		/// <summary>P 核域的占用之和，以及超线程 P 核两个超线程同时运行的时间占物理核占用的比例（按占用加权，没有超线程的 P 核域为 -1）。</summary>
		private void OccupancyTotals(out double occupancy, out double coRun)
		{
			occupancy = 0.0;
			double smtOccupancy = 0.0;
			double both = 0.0;
			bool smt = false;
			foreach (Domain d in _domains)
			{
				if (!d.Big)
				{
					continue;
				}
				occupancy += d.Occupancy;
				if (d.Core >= 0)
				{
					smt = true;
					smtOccupancy += d.Occupancy;
					both += d.Both;
				}
			}
			coRun = !smt ? -1.0 : smtOccupancy > 0.0 ? both / smtOccupancy : 0.0;
		}

		public static string ReasonText(PlaceReason reason)
		{
			switch (reason)
			{
			case PlaceReason.Misfit:
				return "放不进小核";
			case PlaceReason.Spill:
				return "小核已满";
			case PlaceReason.Energy:
				return "能耗";
			case PlaceReason.Overload:
				return "小核过载";
			case PlaceReason.Crowded:
				return "小核全忙";
			case PlaceReason.AlwaysBig:
				return "alwaysBig";
			case PlaceReason.Pack:
				return "收回";
			case PlaceReason.Locality:
				return "缓存局部性";
			case PlaceReason.Fence:
				return "避开关键线程主核";
			default:
				return "-";
			}
		}

		public static string ReleaseText(ReleaseKind kind)
		{
			switch (kind)
			{
			case ReleaseKind.Decision:
				return "交还：不再需要";
			case ReleaseKind.Overutilized:
				return "交还：过载时放回小核";
			case ReleaseKind.Idle:
				return "交还：空闲";
			case ReleaseKind.Pressure:
				return "放开：小核压力/排队";
			case ReleaseKind.NeedBig:
				return "放开：需要 P 核";
			case ReleaseKind.Ineffective:
				return "交还：放置无效";
			case ReleaseKind.Excluded:
				return "交还：排除";
			case ReleaseKind.Yield:
				return "交还：P 核让给前台";
			default:
				return "-";
			}
		}

		private void BuildSnapshot(double now)
		{
			// 先核对理想处理器，计数随下面的累计次数一起复制
			CheckIdeals();
			EngineSnapshot snap = new EngineSnapshot();
			snap.TimeMs = now;
			snap.Mode = Mode;
			snap.Acting = _acting;
			snap.PackEnabled = ParamsOf(snap.Mode).Pack && _config.PackEnabled;
			snap.Overutilized = _overutilized;
			snap.OverTotal = _overTotal;
			snap.SmtActive = _topology.SmtActive;
			snap.CpuUtil = (double[])_cpuUtil.Clone();
			snap.CoreUtil = new double[_cpuUtil.Length];
			snap.CoreBoth = new double[_cpuUtil.Length];
			for (int i = 0; i < snap.CoreUtil.Length; i++)
			{
				snap.CoreUtil[i] = -1.0;
				snap.CoreBoth[i] = -1.0;
			}
			foreach (Domain d in _domains)
			{
				if (d.Core < 0)
				{
					continue;
				}
				foreach (int lp in d.Lps)
				{
					snap.CoreUtil[lp] = d.Occupancy;
					snap.CoreBoth[lp] = d.Both;
				}
			}
			double coRun;
			OccupancyTotals(out snap.BigOccupancy, out coRun);
			snap.CoRun = coRun;
			double[] freq = _tracker.FrequencyScale;
			snap.FreqScale = freq != null ? (double[])freq.Clone() : null;
			snap.PSpareCores = _pSpare;
			snap.PCoreDomains = _pDomainCount;
			snap.SmallBusy = _smallBusy;
			snap.SmallDomains = _smallDomains;
			snap.SmallUtil = _smallUtil;
			snap.SmallCapacity = _smallCapacity;
			snap.BigUtil = _bigUtil;
			snap.BigCapacity = _bigCapacity;
			snap.SmallFull = _smallFull;
			snap.SmallFullShare = now > _firstEventMs ? _tracker.Stats.SmallFullMs / (now - _firstEventMs) : 0.0;
			snap.RelieveSmall = ParamsOf(snap.Mode).RelieveSmall;
			snap.ForegroundCores = _foregroundCores;
			snap.ForegroundHoldsP = ForegroundHoldsP;
			snap.HomesGiveWay = HomesGiveWay;
			snap.Promotions = (long[])_promotions.Clone();
			snap.Releases = (long[])_releases.Clone();
			snap.Counters = _counters;
			snap.NoSmtMode = _noSmtMode;
			snap.NoSmtOn = _noSmt.On;
			snap.NoSmtELoad = _noSmtMode == NoSmtMode.Auto ? _noSmtELoad : -1.0;
			snap.NoSmtOnShare = _noSmtTotalMs > 0.0 ? _noSmtOnMs / _noSmtTotalMs : -1.0;
			snap.ForegroundPid = _foregroundPid;
			snap.ForegroundName = _foregroundPid > 0 ? _tracker.NameOf(_foregroundPid) : null;
			snap.FocusPid = _focusPid;
			snap.FocusName = _focusName;
			snap.FocusEvents = _tracker.FocusEvents;
			snap.CSwitchCount = _tracker.CSwitchCount;
			snap.ResyncCount = _tracker.ResyncCount;
			snap.LateSegmentCount = _tracker.LateSegmentCount;
			snap.CoreLateCount = _tracker.CoreLateCount;
			snap.TidReuseCount = _tracker.TidReuseCount;
			double seconds = (now - _lastSnapshotMs) / 1000.0;
			snap.CSwitchPerSec = seconds > 0.0 ? (_tracker.CSwitchCount - _lastSnapshotCSwitch) / seconds : 0.0;
			_lastSnapshotCSwitch = _tracker.CSwitchCount;
			snap.TickCount = _tickCount;
			snap.TickTotalMs = _tickTotalMs;
			snap.TickMaxMs = _tickMaxMs;
			snap.TickSeconds = seconds;
			_tickCount = 0;
			_tickTotalMs = 0.0;
			_tickMaxMs = 0.0;
			int kept = (int)Math.Min(_changeCount, ChangeLogSize);
			snap.Changes = new PlacementChange[kept];
			for (int k = 0; k < kept; k++)
			{
				snap.Changes[k] = _changes[(int)((_changeCount - kept + k) % ChangeLogSize)];
			}
			CacheStats stats = _tracker.Stats.Clone();
			CacheStats previous = _lastStats;
			snap.Stats = stats;
			snap.PreviousStats = previous;
			snap.StatsSeconds = previous != null ? (now - _lastStatsMs) / 1000.0 : 0.0;
			_lastStats = stats;
			_lastStatsMs = now;
			int[] placedInCluster = new int[_clusters.Length];
			// 需求最高的 TopCount 个最近运行或已放置的线程（插入排序，只为它们生成视图）
			ThreadState[] top = new ThreadState[TopCount];
			double[] topNeed = new double[TopCount];
			double[] topUtil = new double[TopCount];
			int topCount = 0;
			int placedBig = 0;
			int placedSmall = 0;
			int placedSoft = 0;
			int activeBig = 0;
			int homeCores = 0;
			int noSmtThreads = 0;
			int poolBThreads = 0;
			int fenced = 0;
			// 这一秒前台关键线程的运行时间，与其中在小核上、在主核上的时间，以及被抢占后排队的时间（毫秒）
			double criticalRun = 0.0;
			double criticalSmall = 0.0;
			double criticalHome = 0.0;
			double criticalQueued = 0.0;
			int criticalNoE = 0;
			// 需求最大的、最近运行过的用户会话线程（时间线用）
			ThreadState topUser = null;
			double topUserNeed = 0.0;
			_smallRunByName.Clear();
			foreach (ThreadState th in _tracker.Threads.Values)
			{
				CountSmallRun(th);
				if (th.Placement == Placement.Big)
				{
					placedBig++;
					if (IsActiveBig(th, now))
					{
						activeBig++;
					}
					if (th.HomeDomain >= 0)
					{
						homeCores++;
					}
					if (th.BigSet == BigSetKind.NoSmt)
					{
						noSmtThreads++;
					}
					else if (th.BigSet == BigSetKind.PoolB)
					{
						poolBThreads++;
					}
					if (th.Critical)
					{
						criticalRun += th.TotalRunMs - th.Diag.SnapRunMs;
						criticalSmall += th.Diag.SmallRunMs - th.Diag.SnapSmallRunMs;
						criticalHome += th.Diag.HomeRunMs - th.Diag.SnapHomeRunMs;
						criticalQueued += th.Diag.QueuedMs - th.Diag.SnapQueuedMs;
						th.Diag.SnapRunMs = th.TotalRunMs;
						th.Diag.SnapSmallRunMs = th.Diag.SmallRunMs;
						th.Diag.SnapHomeRunMs = th.Diag.HomeRunMs;
						th.Diag.SnapQueuedMs = th.Diag.QueuedMs;
						if (th.CriticalNoE)
						{
							criticalNoE++;
						}
					}
				}
				else if (th.Placement == Placement.Small)
				{
					placedSmall++;
					if (th.Soft)
					{
						placedSoft++;
					}
					if (th.Cluster >= 0 && th.Cluster < placedInCluster.Length)
					{
						placedInCluster[th.Cluster]++;
					}
				}
				else if (th.Placement == Placement.Fence)
				{
					fenced++;
				}
				bool recent = th.RunningCpu >= 0 || now - th.LastRunMs <= SnapshotMs;
				int cpu = th.RunningCpu >= 0 ? th.RunningCpu : th.LastCpu;
				if ((!recent && th.Placement == Placement.None) || cpu < 0)
				{
					continue;
				}
				double util = _tracker.UtilNow(th, now);
				// 与决策层同一口径：前台程序的线程 = max(util_avg, util_est)，其余 = util_avg
				double need = InFocus(th) ? Math.Max(util, th.UtilEst) : util;
				if (recent && th.Session > 0 && need > topUserNeed)
				{
					topUser = th;
					topUserNeed = need;
				}
				if (topCount == TopCount && need <= topNeed[TopCount - 1])
				{
					continue;
				}
				int pos = topCount < TopCount ? topCount++ : TopCount - 1;
				while (pos > 0 && topNeed[pos - 1] < need)
				{
					top[pos] = top[pos - 1];
					topNeed[pos] = topNeed[pos - 1];
					topUtil[pos] = topUtil[pos - 1];
					pos--;
				}
				top[pos] = th;
				topNeed[pos] = need;
				topUtil[pos] = util;
			}
			List<ThreadView> views = new List<ThreadView>(topCount);
			for (int k = 0; k < topCount; k++)
			{
				views.Add(ViewOf(top[k], topUtil[k], topNeed[k]));
			}
			List<ClusterView> clusters = new List<ClusterView>();
			foreach (ClusterState c in _clusters)
			{
				clusters.Add(new ClusterView
				{
					Name = c.Info.Name,
					Kind = c.Info.Kind,
					Background = c.Info.Background,
					Capacity = c.Capacity,
					Util = c.Util,
					Placed = placedInCluster[c.Index],
					Heavy = c.HeavyCount
				});
			}
			snap.Clusters = clusters;
			snap.TopThreads = views;
			snap.ThreadCount = _tracker.Threads.Count;
			snap.PlacedBig = placedBig;
			snap.PlacedSmall = placedSmall;
			snap.PlacedSoft = placedSoft;
			snap.TopSmall = TopSmallPrograms(seconds);
			snap.ActiveBig = activeBig;
			snap.HomeCores = homeCores;
			snap.NoSmtThreads = noSmtThreads;
			snap.PoolBEnabled = _poolBEnabled;
			snap.PoolBThreads = poolBThreads;
			snap.PBusyTracked = TracksPBusy;
			snap.PBusy = _pBusy.On;
			snap.PBusyShare = _pBusyTotalMs > 0.0 ? _pBusyMs / _pBusyTotalMs : -1.0;
			_criticalRunMs += criticalRun;
			_criticalSmallRunMs += criticalSmall;
			_criticalHomeRunMs += criticalHome;
			_criticalQueuedMs += criticalQueued;
			snap.CriticalEnabled = _criticalEnabled;
			snap.CriticalCount = _criticalCount;
			snap.CriticalCap = _criticalCap;
			snap.CriticalNoEAllowed = _criticalNoEAllowed;
			snap.CriticalNoECount = criticalNoE;
			snap.CriticalRunMs = _criticalRunMs;
			snap.CriticalSmallRunMs = _criticalSmallRunMs;
			snap.CriticalHomeRunMs = _criticalHomeRunMs;
			snap.CriticalQueuedMs = _criticalQueuedMs;
			List<string> reserved = new List<string>();
			for (int i = 0; i < _domains.Length; i++)
			{
				if (_domains[i].Big && Reserved(i, _criticalPrimaries))
				{
					reserved.Add("P" + _topology.Cpus[_domains[i].Lps[0]].CoreId);
				}
			}
			snap.ReservedCores = reserved.Count > 0 ? string.Join("、", reserved) : null;
			snap.OtherPLoad = _otherPLoad;
			snap.LastIdealMismatch = _lastIdealMismatch;
			snap.FencedThreads = fenced;
			FrameSecond frames = new FrameSecond { Frames = -1 };
			if (_frames != null)
			{
				frames = _frames.TakeSecond(now);
				snap.FramesTracked = true;
				snap.FramePid = _frames.Pid;
				snap.FrameIntervals = _frames.CopyWindow(now);
				snap.FrameTotals = _frames.Totals;
				snap.LastHitch = _frames.LastHitch;
			}
			long promoted;
			long released;
			long locked;
			ChangeTotals(out promoted, out released, out locked);
			if (previous != null)
			{
				AddTimeline(now, stats, previous, freq, topUser, topUserNeed, promoted, released, locked, coRun, criticalRun, criticalSmall, criticalHome, criticalQueued, frames, snap);
			}
			_lastPromotedTotal = promoted;
			_lastBlockedTotal = _counters.Blocked;
			_lastReleasedTotal = released;
			_lastLockedTotal = locked;
			_lastRelievedTotal = _counters.Relieved;
			_lastOverTotal = _overTotal;
			_lagMaxMs = 0.0;
			int timelineKept = (int)Math.Min(_timelineCount, TimelineSize);
			snap.Timeline = new TimelineEntry[timelineKept];
			for (int k = 0; k < timelineKept; k++)
			{
				snap.Timeline[k] = _timeline[(int)((_timelineCount - timelineKept + k) % TimelineSize)];
			}
			Volatile.Write(ref _snapshot, snap);
		}

		/// <summary>线程自上次快照以来在小核上的运行时间记到它的程序名下；还在跑、没切出的那一段等切出后再算。</summary>
		private void CountSmallRun(ThreadState th)
		{
			double ran = th.Diag.SmallRunMs - th.Diag.ListedSmallRunMs;
			if (ran <= 0.0)
			{
				return;
			}
			th.Diag.ListedSmallRunMs = th.Diag.SmallRunMs;
			string name = th.ProcessName ?? _tracker.NameOf(th.Pid) ?? (th.Pid > 0 ? "PID " + th.Pid : "?");
			double sum;
			_smallRunByName.TryGetValue(name, out sum);
			_smallRunByName[name] = sum + ran;
		}

		/// <summary>占小核最多的 TopSmallCount 个程序（从多到少）；seconds 为距上次快照的时间，比例按全部小核逻辑处理器的时间算。</summary>
		private SmallCoreUse[] TopSmallPrograms(double seconds)
		{
			double total = seconds * 1000.0 * _smallDomains;
			List<SmallCoreUse> uses = new List<SmallCoreUse>(_smallRunByName.Count);
			if (total > 0.0)
			{
				foreach (KeyValuePair<string, double> run in _smallRunByName)
				{
					uses.Add(new SmallCoreUse { Name = run.Key, Share = run.Value / total });
				}
			}
			uses.Sort((a, b) => b.Share.CompareTo(a.Share));
			if (uses.Count > TopSmallCount)
			{
				uses.RemoveRange(TopSmallCount, uses.Count - TopSmallCount);
			}
			return uses.ToArray();
		}

		/// <summary>
		/// 记一条时间线：这一秒（两次快照之间）用户会话线程在两类核心上的运行时间、前台关键线程的运行时间与其中在小核上（按切入 E 核时主核的状态分）、在主核上的时间
		/// 和被抢占后排队的时间、放置变化次数与事件延迟、小核全忙的时间占比与分流次数、占小核最多的程序、前台进程的帧数与最长帧间隔，
		/// 以及秒末的负载、频率、超线程同时运行占比、bigNoSmt 开关、P 核忙闲与需求最大的用户会话线程。
		/// </summary>
		private void AddTimeline(double now, CacheStats stats, CacheStats previous, double[] freq, ThreadState topUser, double topUserNeed, long promoted, long released, long locked, double coRun,
			double criticalRun, double criticalSmall, double criticalHome, double criticalQueued, FrameSecond frames, EngineSnapshot snap)
		{
			int p = (int)CoreKind.Performance;
			int e = (int)CoreKind.Efficient;
			int lpe = (int)CoreKind.LowPowerEfficient;
			// 秒末的 PDH 频率：缩放 × 最高频率，按两类核心各自平均
			double smallMhz = 0.0;
			double bigMhz = 0.0;
			int smallCount = 0;
			int bigCount = 0;
			if (freq != null)
			{
				for (int i = 0; i < freq.Length && i < _topology.Cpus.Length; i++)
				{
					LogicalCpu c = _topology.Cpus[i];
					if (c.MaxMhz == 0)
					{
						continue;
					}
					if (c.Kind == CoreKind.Performance)
					{
						bigMhz += freq[i] * c.MaxMhz;
						bigCount++;
					}
					else
					{
						smallMhz += freq[i] * c.MaxMhz;
						smallCount++;
					}
				}
			}
			double[] causes = new double[CacheStats.Causes];
			for (int k = 0; k < causes.Length; k++)
			{
				causes[k] = stats.CriticalEMs[k] - previous.CriticalEMs[k];
			}
			TimelineEntry entry = new TimelineEntry
			{
				TimeMs = now,
				UserRunP = stats.UserRunMs[p] - previous.UserRunMs[p],
				UserRunSmall = stats.UserRunMs[e] - previous.UserRunMs[e] + stats.UserRunMs[lpe] - previous.UserRunMs[lpe],
				SmallLoad = _smallCapacity > 0.0 ? _smallUtil / _smallCapacity : 0.0,
				BigLoad = _bigCapacity > 0.0 ? _bigUtil / _bigCapacity : 0.0,
				SmallMhz = smallCount > 0 ? smallMhz / smallCount : 0.0,
				BigMhz = bigCount > 0 ? bigMhz / bigCount : 0.0,
				Promoted = promoted - _lastPromotedTotal,
				Blocked = _counters.Blocked - _lastBlockedTotal,
				Released = released - _lastReleasedTotal,
				Locked = locked - _lastLockedTotal,
				LagMs = _lagMaxMs,
				Over = _overTotal.Since(_lastOverTotal),
				SmallFull = snap.StatsSeconds > 0.0 ? (stats.SmallFullMs - previous.SmallFullMs) / (snap.StatsSeconds * 1000.0) : 0.0,
				Relieved = _counters.Relieved - _lastRelievedTotal,
				TopSmall = snap.TopSmall.Length > 0 ? snap.TopSmall[0] : new SmallCoreUse(),
				CoRun = coRun,
				NoSmtOn = _noSmt.On,
				NoSmtELoad = _noSmtMode == NoSmtMode.Auto ? _noSmtELoad : -1.0,
				PBusy = _pBusy.On,
				OtherPLoad = TracksPBusy ? _otherPLoad : -1.0,
				CriticalRunMs = criticalRun,
				CriticalSmallMs = criticalSmall,
				CriticalHomeMs = criticalHome,
				CriticalQueuedMs = criticalQueued,
				CriticalCauseMs = causes,
				Frames = frames
			};
			if (topUser != null)
			{
				int cpu = topUser.RunningCpu >= 0 ? topUser.RunningCpu : topUser.LastCpu;
				entry.TopName = topUser.ProcessName ?? _tracker.NameOf(topUser.Pid);
				entry.TopTid = topUser.Tid;
				entry.TopNeed = topUserNeed;
				entry.TopCpu = cpu >= 0 ? CpuTopology.KindName(_topology.Cpus[cpu].Kind) + " " + cpu : "-";
				entry.TopWhere = WhereText(topUser);
			}
			_timeline[(int)(_timelineCount++ % TimelineSize)] = entry;
		}

		/// <summary>
		/// 核对关键线程现在的理想处理器还是不是本服务设的主核（每个快照一次，只在 debug=on 时）：游戏或别的程序自己改了的话，
		/// Windows 按改过的核放它，主核保留和“关键线程去 E 核时主核的状态”都按错的核算。只记次数与最近一次，不改回去。
		/// </summary>
		private void CheckIdeals()
		{
			foreach (Entry e in _entries)
			{
				ThreadState th = e.Thread;
				if (!th.Critical || th.Diag.HomeLp < 0)
				{
					continue;
				}
				NativeMethods.PROCESSOR_NUMBER ideal;
				if (!_actuator.GetIdeal(th.Tid, out ideal))
				{
					continue;
				}
				_counters.IdealChecks++;
				LogicalCpu home = _topology.Cpus[th.Diag.HomeLp];
				if (ideal.Group == home.Group && ideal.Number == home.Number)
				{
					continue;
				}
				_counters.IdealMismatches++;
				_lastIdealMismatch = (th.ProcessName ?? _tracker.NameOf(th.Pid)) + " " + th.Tid + " 主核 LP " + th.Diag.HomeLp + "，实际 " + LpText(ideal);
			}
		}

		/// <summary>处理器编号对应的逻辑处理器（"LP n"），对不上时显示组与组内编号。</summary>
		private string LpText(NativeMethods.PROCESSOR_NUMBER number)
		{
			foreach (LogicalCpu c in _topology.Cpus)
			{
				if (c.Group == number.Group && c.Number == number.Number)
				{
					return "LP " + c.Index;
				}
			}
			return "组 " + number.Group + " 处理器 " + number.Number;
		}

		/// <summary>提升到 P 核、交还/放开、限定到小核簇（含收回、换簇）的累计次数。</summary>
		private void ChangeTotals(out long promoted, out long released, out long locked)
		{
			promoted = 0;
			foreach (long n in _promotions)
			{
				promoted += n;
			}
			released = 0;
			foreach (long n in _releases)
			{
				released += n;
			}
			locked = _counters.LocalityPlacements + _counters.Packs + _counters.ClusterMoves;
		}

		private ThreadView ViewOf(ThreadState th, double util, double need)
		{
			int cpu = th.RunningCpu >= 0 ? th.RunningCpu : th.LastCpu;
			bool soft = !ParamsOf(Mode).HardLimit;
			return new ThreadView
			{
				Pid = th.Pid,
				Tid = th.Tid,
				Priority = th.Priority,
				Cpu = cpu,
				Name = th.ProcessName ?? _tracker.NameOf(th.Pid),
				Util = util,
				UtilEst = th.UtilEst,
				Need = need,
				Interactive = th.Session != 0,
				Foreground = InFocus(th),
				Kind = _topology.Cpus[cpu].Kind,
				Running = th.RunningCpu >= 0,
				BigShare = th.BigShare,
				Placement = th.Placement,
				Soft = th.Soft,
				Reason = th.Reason,
				Target = th.Target,
				TargetSoft = soft,
				Where = WhereText(th),
				L2Moves = 1.0 - th.L2Stay,
				SmallL2Moves = 1.0 - th.SmallL2Stay,
				Heavy = need >= _heavyNeed,
				Thrashing = IsThrashing(th, soft)
			};
		}

		private string WhereText(ThreadState th)
		{
			if (th.Placement == Placement.Small && th.Cluster >= 0 && th.Cluster < _clusters.Length)
			{
				return _clusters[th.Cluster].Info.Name + (th.Soft ? "+P" : "");
			}
			if (th.Placement == Placement.Big)
			{
				// +E：bigNoSmt 的集合（各 P 核主线程 + E 核）；-E：只有各 P 核主线程（不用 E 核的关键线程）；+B：B 池（全部 P 核 + E 核）；
				// * 为前台关键线程（主核不给本服务放置的其它线程用）
				return (th.HomeDomain >= 0 ? "P" + _topology.Cpus[_domains[th.HomeDomain].Lps[0]].CoreId : "P") + SetMark(th.BigSet) + (th.Critical ? "*" : "");
			}
			// 全部核心去掉关键线程（*）的主核
			return th.Placement == Placement.Fence ? "全-*" : "-";
		}

		/// <summary>位置里 P 核放置集合的标记：+E、-E、+B，全部 P 核没有标记。</summary>
		private static string SetMark(BigSetKind bigSet)
		{
			switch (bigSet)
			{
			case BigSetKind.NoSmt:
				return "+E";
			case BigSetKind.Primaries:
				return "-E";
			case BigSetKind.PoolB:
				return "+B";
			default:
				return "";
			}
		}
	}
}
