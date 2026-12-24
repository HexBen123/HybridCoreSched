using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace HybridCoreSched
{
	/// <summary>
	/// 定期把运行状态写到 exe 目录下的 HybridCoreSched.status.txt，便于实机核对拓扑、容量、缓存、利用率、决策与本服务自身的开销。
	/// 只在 HybridCoreSched.ini 的 debug 为 on 时创建（普通用户用不到）。
	/// 前台进程的帧间隔突增（卡顿）后，另存一份当时的状态到 HybridCoreSched.hitch-NN.txt（HitchSlots 个文件轮流覆盖），不用再赶在 1 分钟内手动拷状态文件。
	/// </summary>
	internal sealed class StatusReporter : IDisposable
	{
		public const string FileName = "HybridCoreSched.status.txt";

		/// <summary>卡顿快照的文件名（NN 为 01..HitchSlots，轮流覆盖，不删除文件）。</summary>
		private const string HitchFilePrefix = "HybridCoreSched.hitch-";

		private const int HitchSlots = 20;

		/// <summary>中断与 DPC 占用最多的核列几个。</summary>
		private const int TopInterruptCount = 3;

		/// <summary>卡顿快照取卡顿之后至少这么久的状态（事件时间）：时间线里要有卡顿那一秒，和之后一点。</summary>
		private const double HitchCaptureDelayMs = 2000.0;

		/// <summary>两份卡顿快照至少隔这么久（事件时间）；这期间又卡的，到点再存一份（时间线有 60 秒，都包括在内）。</summary>
		private const double HitchCaptureGapMs = 30000.0;

		/// <summary>“最近 1 分钟”CPU 占用的窗口。</summary>
		private const double MinuteMs = 60000.0;

		/// <summary>启动后这段时间（枚举进程线程、建立跟踪状态）不计入 CPU 占用的最高值。</summary>
		private const double PeakAfterMs = 30000.0;

		private readonly SchedulerHost _host;

		private readonly InterruptMeter _interrupts;

		private readonly int _intervalMs;

		private readonly string _path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FileName);

		private readonly ManualResetEvent _stop = new ManualResetEvent(false);

		/// <summary>进程周期数的历史（EventClock 毫秒，累计周期数），保留最近 1 分钟。</summary>
		private readonly Queue<KeyValuePair<double, ulong>> _cycleHistory = new Queue<KeyValuePair<double, ulong>>();

		private Thread _thread;

		/// <summary>周期计数的速率（每毫秒周期数），0 表示校准失败。</summary>
		private double _cyclesPerMs;

		/// <summary>上一次状态输出时的进程周期数与时刻（-1 表示还没有）。</summary>
		private ulong _lastCycles;

		private double _lastCyclesMs = -1.0;

		private double _peakPercent;

		/// <summary>上一次状态输出时各登记线程的周期数（按线程拆分开销）。</summary>
		private readonly Dictionary<string, ulong> _lastThreadCycles = new Dictionary<string, ulong>();

		/// <summary>读线程基础优先级时这一次已读过的进程优先级类（每次生成前清空）。</summary>
		private readonly Dictionary<int, uint> _priorityClasses = new Dictionary<int, uint>();

		/// <summary>已存进卡顿快照的最近一次卡顿与上一份快照的时刻（事件时间），存过的份数与最近一份的文件名、本地时间。</summary>
		private double _capturedHitchMs = -1.0;

		private double _lastCaptureMs = double.NegativeInfinity;

		private int _captureCount;

		private string _lastCaptureName;

		private DateTime _lastCaptureTime;

		public StatusReporter(SchedulerHost host, int intervalMs)
		{
			_host = host;
			_interrupts = new InterruptMeter(host.Topology);
			_intervalMs = intervalMs;
		}

		public void Start()
		{
			_thread = new Thread(Loop) { IsBackground = true, Name = "HybridCoreSched-Status" };
			_thread.Start();
		}

		private void Loop()
		{
			ThreadCycleMeter.Register("状态文件");
			int failures = 0;
			_cyclesPerMs = CalibrateCycles();
			while (!_stop.WaitOne(_intervalMs))
			{
				try
				{
					EngineSnapshot snap = _host.Engine.Snapshot;
					string text = Build(snap);
					File.WriteAllText(_path, text, Encoding.UTF8);
					CaptureHitch(snap, text);
				}
				catch (Exception ex)
				{
					// 后台线程未处理的异常会终止整个服务进程，这里只记录（前 5 次与之后每 100 次）
					failures++;
					if (failures <= 5 || failures % 100 == 0)
					{
						ServiceLog.Error("生成状态文件失败（第 " + failures + " 次）", ex);
					}
				}
			}
		}

		/// <summary>
		/// 有新的帧间隔突增、快照已在它 HitchCaptureDelayMs 之后、离上一份卡顿快照至少 HitchCaptureGapMs 时，把这次的状态另存一份（前面加一行说明）。
		/// 文件按 01..HitchSlots 轮流覆盖。
		/// </summary>
		private void CaptureHitch(EngineSnapshot snap, string text)
		{
			if (snap == null || snap.LastHitch.TimeMs <= _capturedHitchMs || snap.TimeMs < snap.LastHitch.TimeMs + HitchCaptureDelayMs ||
				snap.TimeMs < _lastCaptureMs + HitchCaptureGapMs)
			{
				return;
			}
			FrameHitch hitch = snap.LastHitch;
			string name = HitchFilePrefix + ((_captureCount % HitchSlots) + 1).ToString("00") + ".txt";
			DateTime at = DateTime.Now.AddMilliseconds(hitch.TimeMs - EventClock.NowMs);
			// 进程名取快照里的（跟踪器的表只在 ETW 线程上读写）
			string process = hitch.Pid == snap.ForegroundPid && snap.ForegroundName != null ? snap.ForegroundName : "?";
			string header = "卡顿快照：前台 " + process + "（PID " + hitch.Pid + "）在 " + at.ToString("HH:mm:ss.fff") + " 帧间隔突增到 " +
				hitch.IntervalMs.ToString("F1") + "ms（近期 " + hitch.BaselineMs.ToString("F1") + "ms）；下面是之后 " + ((snap.TimeMs - hitch.TimeMs) / 1000.0).ToString("F1") +
				" 秒的运行状态，[最近 60 秒] 与 [最近放置变化] 里能对上那一刻（放置变化里记为“帧间隔突增”）";
			File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name), header + Environment.NewLine + Environment.NewLine + text, Encoding.UTF8);
			_captureCount++;
			_capturedHitchMs = hitch.TimeMs;
			_lastCaptureMs = snap.TimeMs;
			_lastCaptureName = name;
			_lastCaptureTime = at;
			ServiceLog.Info("已存卡顿快照 " + name + "（" + at.ToString("HH:mm:ss.fff") + " 帧间隔 " + hitch.IntervalMs.ToString("F1") + "ms）");
		}

		private string Build(EngineSnapshot snap)
		{
			StringBuilder sb = new StringBuilder(16384);
			CpuTopology topo = _host.Topology;
			TimeSpan uptime = DateTime.Now - _host.StartTime;
			sb.AppendLine("HybridCoreSched 运行状态（" + SchedulerHost.Version + "）");
			sb.AppendLine("更新时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "    已运行：" + (int)uptime.TotalHours + uptime.ToString(@"\:mm\:ss"));
			sb.AppendLine();
			sb.AppendLine("[处理器]");
			sb.AppendLine(topo.Describe());
			sb.AppendLine();
			sb.AppendLine("[缓存拓扑]");
			sb.AppendLine(topo.DescribeCaches());
			sb.AppendLine();
			sb.AppendLine("[配置]");
			sb.AppendLine(_host.Config.ToString());
			sb.AppendLine();
			AppendOverhead(sb, topo, snap, uptime);
			AppendPower(sb);
			AppendTracing(sb, snap);
			AppendModel(sb, topo, _host.Config, _host.Engine, _host.Actuator);
			AppendEngine(sb, topo, snap, _host.FocusError);
			AppendFrames(sb, snap, _host.PresentError);
			AppendCache(sb, snap);
			AppendCpus(sb, topo, snap);
			AppendTimeline(sb, topo, snap);
			AppendThreads(sb, snap);
			AppendChanges(sb, topo, snap);
			return sb.ToString();
		}

		/// <summary>
		/// 进程/线程的周期时间按 TSC 计（恒定速率）：让本线程空转 3 次、每次 2ms，用 QPC 计时，取最大的速率（被抢占的那次偏低）。
		/// 只在状态线程启动时做一次，约 6ms CPU。
		/// </summary>
		private static double CalibrateCycles()
		{
			IntPtr thread = NativeMethods.GetCurrentThread();
			double best = 0.0;
			for (int i = 0; i < 3; i++)
			{
				ulong c0;
				ulong c1;
				if (!NativeMethods.QueryThreadCycleTime(thread, out c0))
				{
					return 0.0;
				}
				double t0 = EventClock.NowMs;
				double t1;
				do
				{
					t1 = EventClock.NowMs;
				}
				while (t1 - t0 < 2.0);
				if (!NativeMethods.QueryThreadCycleTime(thread, out c1))
				{
					return 0.0;
				}
				best = Math.Max(best, (c1 - c0) / (t1 - t0));
			}
			return best;
		}

		/// <summary>
		/// 本服务自身的开销：进程周期数（QueryProcessCycleTime，与任务管理器同口径）换算成占全部逻辑处理器的百分比，
		/// 给出最近一个状态间隔、最近 1 分钟、运行以来的平均与状态间隔里的最高值；最近间隔再按线程拆开；另列决策周期的次数与耗时。
		/// </summary>
		private void AppendOverhead(StringBuilder sb, CpuTopology topo, EngineSnapshot snap, TimeSpan uptime)
		{
			sb.AppendLine("[本服务开销]  CPU 占用按进程周期数计（与任务管理器同口径），占全部逻辑处理器的百分比");
			ulong cycles;
			int lps = topo.Cpus.Length;
			if (_cyclesPerMs <= 0.0 || lps == 0 || !NativeMethods.QueryProcessCycleTime(NativeMethods.GetCurrentProcess(), out cycles))
			{
				sb.AppendLine("CPU 占用：无法读取周期数");
			}
			else
			{
				double now = EventClock.NowMs;
				double capacityPerMs = _cyclesPerMs * lps;
				string recent = "-";
				string byThread = null;
				List<KeyValuePair<string, ulong>> threads = ThreadCycleMeter.Read();
				if (_lastCyclesMs >= 0.0 && now > _lastCyclesMs)
				{
					double window = (now - _lastCyclesMs) * capacityPerMs;
					double percent = 100.0 * (cycles - _lastCycles) / window;
					if (uptime.TotalMilliseconds >= PeakAfterMs)
					{
						_peakPercent = Math.Max(_peakPercent, percent);
					}
					recent = percent.ToString("F3") + "%（" + ((now - _lastCyclesMs) / 1000.0).ToString("F1") + " 秒）";
					StringBuilder parts = new StringBuilder();
					double named = 0.0;
					foreach (KeyValuePair<string, ulong> thread in threads)
					{
						ulong last;
						if (_lastThreadCycles.TryGetValue(thread.Key, out last) && thread.Value >= last)
						{
							double share = 100.0 * (thread.Value - last) / window;
							named += share;
							parts.Append((parts.Length > 0 ? "，" : "") + thread.Key + " " + share.ToString("F3") + "%");
						}
					}
					if (parts.Length > 0)
					{
						byThread = parts + "，其余（线程池、GC、电源模式通知等）" + Math.Max(0.0, percent - named).ToString("F3") + "%";
					}
				}
				foreach (KeyValuePair<string, ulong> thread in threads)
				{
					_lastThreadCycles[thread.Key] = thread.Value;
				}
				_lastCycles = cycles;
				_lastCyclesMs = now;
				while (_cycleHistory.Count > 0 && now - _cycleHistory.Peek().Key > MinuteMs)
				{
					_cycleHistory.Dequeue();
				}
				string minute = "-";
				if (_cycleHistory.Count > 0)
				{
					KeyValuePair<double, ulong> oldest = _cycleHistory.Peek();
					minute = (100.0 * (cycles - oldest.Value) / ((now - oldest.Key) * capacityPerMs)).ToString("F3") + "%";
				}
				_cycleHistory.Enqueue(new KeyValuePair<double, ulong>(now, cycles));
				double sinceStart = uptime.TotalMilliseconds > 0.0 ? 100.0 * cycles / (uptime.TotalMilliseconds * capacityPerMs) : 0.0;
				sb.AppendLine("CPU 占用：最近 " + recent + "，最近 1 分钟 " + minute + "，运行以来 " + sinceStart.ToString("F3") +
					"%（含启动），启动 " + (PeakAfterMs / 1000.0).ToString("F0") + " 秒后各状态间隔里最高 " + _peakPercent.ToString("F3") +
					"%；周期速率 " + (_cyclesPerMs / 1000.0).ToString("F0") + "MHz");
				if (byThread != null)
				{
					sb.AppendLine("最近间隔按线程：" + byThread);
				}
			}
			if (snap != null && snap.TickCount > 0 && snap.TickSeconds > 0.0)
			{
				double average = snap.TickTotalMs / snap.TickCount;
				sb.AppendLine("决策周期（ETW 线程上，每批事件处理到末尾时一次，含每秒一次的快照）：每秒 " + (snap.TickCount / snap.TickSeconds).ToString("F1") + " 次，平均 " +
					(average * 1000.0).ToString("F0") + "µs，最大 " + (snap.TickMaxMs * 1000.0).ToString("F0") + "µs，约占全部逻辑处理器的 " +
					(100.0 * snap.TickTotalMs / (snap.TickSeconds * 1000.0 * Math.Max(1, lps))).ToString("F3") + "%；其余为事件处理（内核事件每秒 " +
					snap.CSwitchPerSec.ToString("F0") + " 个）与状态、频率采样、电源设置核对线程");
			}
			sb.AppendLine("本服务自己的线程：" + (_host.OwnSmallLps > 0 ? "只用小核（" + _host.OwnSmallLps + " 个逻辑处理器，进程默认 CPU Set），不占 P 核与关键线程的主核" : "没有限定（没有小核或设置失败）") +
				"；以上不含内核写 CSwitch 等事件的开销（记在被切换的线程头上，在本进程里测不出来）");
			sb.AppendLine();
		}

		/// <summary>
		/// 当前模式的放置规则：小核填充上限（单线程需求界限）或性能模式的能耗模型档位，bigNoSmt、前台关键线程、B 池与 P 核忙闲（配置开着的列出，本机不起作用的注明），
		/// 以及各项迟滞与缓存规则。
		/// </summary>
		private static void AppendModel(StringBuilder sb, CpuTopology topo, SchedulerConfig config, PolicyEngine engine, PlacementActuator actuator)
		{
			SchedMode mode = engine.Mode;
			bool softUseful = actuator != null && actuator.AnySoftSet;
			NoSmtMode bigNoSmt = config.BigNoSmt;
			bool noSmtSet = actuator != null && actuator.HasNoSmtSet;
			ModeParams p = ModeParams.For(mode);
			// 小核簇的限定：能效模式为硬限定；软限定只在平衡模式、有多个小核簇时做；性能模式不做。不做的规则不列出
			bool softRules = p.SoftLocality && softUseful;
			bool clusterRules = p.HardLimit || softRules;
			sb.AppendLine("[放置规则]  模式：" + ModeName(mode) + "；需求：前台程序（焦点所在的进程及同名、同会话的进程，按焦点即时判断）的线程 = max(util_avg, util_est)，" +
				"其余线程（后台服务与不在前台的程序）= util_avg；焦点不知道时按用户会话判断");
			if (p.UseEnergyModel)
			{
				sb.AppendLine("前台程序的线程按能耗模型：核心类型附加代价 LPE " + p.CostLpe + " / E " + p.CostE + " / P " + p.CostP +
					"；状态代价 = 频率值 2..5 + 附加代价，所需性能 = " + EnergyModel.PerfMargin.ToString("0.##") + " × 利用率；P 核与小核能耗相差不到 1/" +
					(1.0 / PolicyEngine.EnergyTieRatio).ToString("F0") + " 视为相同，已在 P 核的保持、不新放到 P 核");
				AppendClass(sb, "P", topo.PCapacity, p.CostP);
				AppendClass(sb, "E", topo.ECapacity, p.CostE);
				AppendClass(sb, "LPE", topo.LpeCapacity, p.CostLpe);
			}
			else
			{
				sb.AppendLine("前台程序的线程小核优先填充：单个小核放到容量的 " + (p.FillRatio * 100).ToString("F0") + "% 为止" + FillText(topo, p.FillRatio) +
					"，超过（放不进）或小核簇都已填满（溢出）才放到 P 核；已在 P 核的要降到上限的 " + Ratio(PolicyEngine.ReturnMargin) + " 才回小核");
			}
			sb.AppendLine("其余线程小核优先填充：单个小核放到容量的 " + (ModeParams.BackgroundFillRatio * 100).ToString("F0") + "% 为止" + FillText(topo, ModeParams.BackgroundFillRatio) +
				(p.RelieveSmall
					? "，放不进的才放到 P 核（不在前台的用户程序" + DelayText(p.UnfocusedPromoteDelayMs) + "，系统服务" + DelayText(p.BackgroundPromoteDelayMs) + "）"
					: "，只有小核全部过载时才放到 P 核"));
			if (p.RelieveSmall)
			{
				sb.AppendLine("小核全忙时分流（看全部 " + CpuTopology.KindName(topo.MainSmallKind) + " 核同时在忙的时间占比，约 " + SchedTracker.SmallFullHalfMs.ToString("F0") +
					"ms 平滑；不看利用率，小核降频时利用率看不出挤满）：达到 " + Ratio(PolicyEngine.FullRatio) + " 时，每轮从每个小核簇把一个需求最大（≥ " +
					PolicyEngine.MinRelieveNeed.ToString("F0") + "）的后台线程（不在前台的程序与系统服务）马上放到 P 核，直到小核有空位；低于 " +
					Ratio(PolicyEngine.FullReturnRatio) + " 才从 P 核交还");
			}
			sb.AppendLine("小核簇限定：" + (p.HardLimit
				? "硬限定（CPU Set 只含该簇，用户程序与系统服务一样），需要 P 核时立即放开"
				: (!p.SoftLocality ? "不做（性能模式）"
					: "软限定（簇 + P 核，用户程序与系统服务一样）" + (softUseful
						? "，只在簇里排队、所在的小核过载或小核压力大时放开（碰巧跑在忙的 P 核上不算）"
						: "，本机只有一个小核簇，等于不限定、不设置")) +
					"；没有限定的按电源设置交给 Windows（" + (mode == SchedMode.Performance ? "前台首选 P 核" : "前台自动") + "，其余首选小核）") +
				"；P 核放置按各物理核的空余容量，不限线程个数");
			if (bigNoSmt != NoSmtMode.Off)
			{
				string value = "bigNoSmt=" + SchedulerConfig.NoSmtText(bigNoSmt);
				sb.AppendLine(noSmtSet
					? "P 核放置不用超线程兄弟（" + value + "，只对前台进程）：前台进程的线程放到 P 核时 CPU Set 为各 P 核的主线程 + E 核，P 核主线程都忙时 Windows 用 E 核；" +
						"放置时只按物理核的空余，不把超线程兄弟算作容量" +
						(bigNoSmt == NoSmtMode.Auto
							? "；按 E 核余量自动开关：扣除这些线程自己在 E 核上的负载后，E 核负载持续 " + (PolicyEngine.NoSmtHoldMs / 1000).ToString("F0") + " 秒不超过 " +
								(PolicyEngine.NoSmtOnRatio * 100).ToString("F0") + "% 打开、达到 " + (PolicyEngine.NoSmtOffRatio * 100).ToString("F0") + "% 关闭，切换后至少保持 " +
								(PolicyEngine.NoSmtDwellMs / 1000).ToString("F0") + " 秒，开关变了或前台换了，已在 P 核的线程（含暂时没运行的）换集合"
							: "") +
						"；其它进程的线程放到 P 核时用全部 P 核"
					: "P 核放置：" + value + "，但本机没有开超线程或没有 E 核，不起作用");
			}
			bool noSmtUses = bigNoSmt != NoSmtMode.Off && noSmtSet;
			if (config.Critical)
			{
				AppendCriticalRules(sb, topo, p, noSmtUses, engine);
			}
			if (config.PoolB)
			{
				AppendPoolBRules(sb, topo, actuator, noSmtUses, engine.CriticalEnabled, engine.PoolBEnabled);
			}
			if (engine.CriticalEnabled || engine.PoolBEnabled)
			{
				string users = engine.CriticalEnabled
					? (topo.SmtActive ? "关键线程个数、主核整核保留" : "关键线程个数") + (engine.PoolBEnabled ? "与 B 池" : "")
					: "B 池";
				sb.AppendLine("P 核忙闲（" + users + "按它切换）：其余 P 核（不含关键线程的主核）负载" + (topo.SmtActive ? "（物理核占用 / 容量，两个超线程同时运行只算一次，与过载同一判法）" : "") +
					"持续 " + (PolicyEngine.PBusyHoldMs / 1000).ToString("F0") + " 秒达到 " + Ratio(PolicyEngine.PBusyRatio) + " 算忙、不超过 " +
					Ratio(PolicyEngine.PFreeRatio) + " 算不忙，切换后至少保持 " + (PolicyEngine.PBusyDwellMs / 1000).ToString("F0") + " 秒");
			}
			List<string> foregroundUsers = new List<string>();
			if (noSmtUses)
			{
				foregroundUsers.Add("bigNoSmt");
			}
			if (engine.CriticalEnabled)
			{
				foregroundUsers.Add("前台关键线程");
			}
			if (engine.PoolBEnabled)
			{
				foregroundUsers.Add("B 池");
			}
			sb.AppendLine("前台由 Win32k 焦点事件识别（切换窗口时）：按交互规则提升的前台程序按焦点即时判断" +
				(foregroundUsers.Count > 0 ? "；" + string.Join("、", foregroundUsers) + "用的前台进程要焦点换到别的进程持续 " +
					(PolicyEngine.ForegroundGraceMs / 1000).ToString("0.#") + " 秒才换（原前台进程退出时立即换）" : ""));
			sb.AppendLine("迟滞：前台程序的线程提升 " + p.PromoteDelayMs + "ms（过载时 " + p.OverutilizedPromoteDelayMs + "ms）" +
				(p.UseEnergyModel ? "，能耗迁移 " + p.EnergyDelayMs + "ms" : "") +
				"，交还 " + p.ReleaseDelayMs + "ms；P 核放置连续 " + (ModeParams.BigIdleReleaseMs / 1000).ToString("F0") + " 秒不运行才回收" +
				(p.HardLimit ? "，小核簇硬限定空闲 " + (ModeParams.SmallIdleReleaseMs / 1000).ToString("F0") + " 秒即回收（系统服务 " +
					(ModeParams.BackgroundSmallIdleReleaseMs / 1000).ToString("F0") + " 秒）" : "") +
				(softRules ? "，软限定 " + (ModeParams.SoftIdleReleaseMs / 1000).ToString("F0") + " 秒" : "") +
				(engine.CriticalEnabled ? "，避开关键线程主核的放置 " + (ModeParams.FenceIdleReleaseMs / 1000).ToString("F0") + " 秒" : "") +
				(p.Pack ? "；收回小核 " + p.PackDelayMs + "ms，上限小核容量的 " + (p.PackLimit * 100).ToString("F0") + "%，超过 " + (p.PackRelease * 100).ToString("F0") + "% 放开" : "；不收回小核"));
			string thrash = Ratio(PolicyEngine.ThrashRatio);
			// 不做簇限定（性能模式，或本机只有一个小核簇）时只剩 P 核的主核
			sb.AppendLine("缓存感知（只用 CSwitch 与经验规则，不收集硬件计数器）：" + (!clusterRules ? "不做簇限定；" :
				"需求 ≥ " + PolicyEngine.ClusterMinNeed.ToString("F0") + "、且" +
				(softRules ? "在小核簇之间颠簸（换簇 ≥ " : "在 L2 之间颠簸（换 L2 ≥ ") + thrash + "）" +
				"或待在不该在的簇里的小核线程限定在一个共享 L2 的簇（" + PolicyEngine.LocalityDelayMs.ToString("F0") + "ms）；选簇先隔离（系统服务 → 后台簇，用户程序 → 其它簇），" +
				(softRules ? "再优先没满的簇（簇里限定的线程数未达到核数，都满就不限定），" : "") +
				"再局部性（当前簇 " + PolicyEngine.CurrentClusterWeight.ToString("0.#") + "、同进程 ≤" + PolicyEngine.ProcessWeight.ToString("0.#") +
				"、近期 L2 ≤" + PolicyEngine.HomeWeight.ToString("0.#") + "），最后重线程（需求 ≥ 小核容量 " + Ratio(PolicyEngine.HeavyRatio) + "）分散、其余集中；" +
				"用户程序的线程不放没有 L3 的 LPE 簇；") +
				"P 核活跃线程各设主核（理想处理器：前台关键线程先挑，再是前台进程的其它线程，最后其它进程的；同一类里需求高的先挑 HWP 最高性能最高的 P 核；" +
				"已有主核的不占别的 P 核线程的主核，主核被先挑的线程拿走、又挑不到别的核的还原原来的理想处理器）；正在运行的线程非紧急换 L2 推迟最多 " +
				PolicyEngine.CacheNiceTries + " 轮；非紧急改变间隔 " + PolicyEngine.MinHoldMs.ToString("F0") + "ms ×（1 + 近期改变次数），最多 " + PolicyEngine.MaxHoldFactor.ToString("F0") +
				" 倍" + (!clusterRules ? "" :
				"；小核类利用率 ≤ " + Ratio(PolicyEngine.LocalityLimitRatio) + " 才做新的簇限定、> " + Ratio(PolicyEngine.LocalityReleaseRatio) + " 全部放开；" +
				"线程排队（runnable 比 util 高 " + PolicyEngine.WaitMargin.ToString("F0") + " 以上）放开" +
				(softRules ? "，软限定因小核压力/排队放开的 " + (PolicyEngine.PressureHoldMs / 1000).ToString("F0") + " 秒内不再限定到簇" : "")));
			sb.AppendLine();
		}

		/// <summary>提升延迟：0 为立即。</summary>
		private static string DelayText(double ms)
		{
			return ms > 0.0 ? "持续 " + ms + "ms" : "立即";
		}

		/// <summary>前台关键线程的规则（配置 critical=on 时）；noSmt：bigNoSmt 在本机起作用（前台进程的 P 核放置可能用主线程 + E 核）。</summary>
		private static void AppendCriticalRules(StringBuilder sb, CpuTopology topo, ModeParams p, bool noSmt, PolicyEngine engine)
		{
			int criticalCap = engine.CriticalCap;
			if (!engine.CriticalEnabled)
			{
				sb.AppendLine("前台关键线程（critical=on）：" + (criticalCap == 0 ? "只有一个 P 核" : "动态决策层不执行") + "，不区分");
				return;
			}
			string hold = (PolicyEngine.CriticalHoldMs / 1000).ToString("F0");
			string giveWay = p.RelieveSmall ? "P 核忙、而且前台进程自己用掉的 P 核也多时" : "P 核忙时";
			sb.AppendLine("前台关键线程（critical=on，与 bigNoSmt 无关）：前台进程放在 P 核的线程里，util_avg 最高的（别的线程要超过它 " +
				PolicyEngine.LeadSwitchRatio.ToString("0.#") + " 倍才换）持续 " + hold + " 秒超过 " +
				(topo.SmallCapacityMax * PolicyEngine.CriticalLeadRatio(p)).ToString("F0") + "（本模式小核放不下的需求），其余持续超过 " + topo.SmallCapacityMax +
				"（最大小核容量，放在哪个 E 核上都满足不了），最多 " + criticalCap + " 个（P 核数的一半），util_avg 持续 " + hold + " 秒低于各自门槛的 " +
				Ratio(PolicyEngine.ReturnMargin) + " 取消（线程停下约 1 秒后取消）；关键线程自己的集合：" + CriticalSetText(noSmt, engine.CriticalNoEAllowed) + "；先挑主核（最快的 P 核），主核" +
				(topo.SmtActive ? "的主线程" : "") + "从本服务放置的其它线程（前台其它线程、其它进程放到 P 核的线程、软限定）的集合里去掉，也不给它们当主核；" +
				"一个关键线程跑到另一个关键线程的主核上时两者互换主核（只改理想处理器，保留的核不变）；" +
				(topo.SmtActive
					? "连超线程兄弟也去掉（整核空着：Windows 选空闲处理器时先挑整个物理核都空的，兄弟上有线程时宁可选空闲的 E 核），" +
						giveWay + "才让出兄弟、只留 1 个关键线程"
					: giveWay + "只留 1 个关键线程（每个关键线程都占掉前台其它线程一个 P 核）") +
				"；有关键线程时（多半在打游戏），其它进程的线程不放到 P 核（放不进小核、小核已满、能耗、小核过载都不放，alwaysBig 照常），已放在 P 核的按交还延迟交还，" +
				"都交给 Windows（非前台的 QoS 首选小核，P 核空着时仍可用）；" +
				(p.RelieveSmall
					? "前台进程用掉的 P 核不多时（它的线程在 P 核上的运行时间折合不超过 " + (engine.ForegroundHeavyCores * PolicyEngine.ForegroundLightRatio).ToString("0.0#") + " 个 P 核、持续 " +
						(PolicyEngine.LightHoldMs / 1000).ToString("F0") + " 秒，达到 " + engine.ForegroundHeavyCores.ToString("0.0#") +
						" 个恢复）留一个出口：小核全忙时照样分流到主核以外的 P 核，已在 P 核的按平常的规则交还；"
					: "") +
				"交给 Windows 的这些线程里，需求 ≥ " + PolicyEngine.ClusterMinNeed.ToString("F0") + "、最近 " +
				(PolicyEngine.FenceTouchMs / 1000).ToString("F0") + " 秒内在主核" + (topo.SmtActive ? "（没让出兄弟时含超线程兄弟）" : "") +
				"上跑过的，集合改为全部核心去掉主核（只少这一个核），关键线程都取消或它成了前台进程才放开");
		}

		/// <summary>关键线程自己的集合（不去掉任何核）：bigNoSmt 打开时看基础优先级用不用 E 核，否则为全部 P 核。</summary>
		private static string CriticalSetText(bool noSmt, bool noE)
		{
			if (!noSmt)
			{
				return "全部 P 核";
			}
			if (!noE)
			{
				return "bigNoSmt 打开时为各 P 核主线程 + E 核，P 核主线程都忙时不等（本机 P 核不到 " + PolicyEngine.CriticalNoEMinCores +
					" 个，基础优先级高的关键线程也保留 E 核）；否则为全部 P 核";
			}
			return "bigNoSmt 打开时，成为关键线程时基础优先级（进程优先级类 + 线程优先级，不含 Windows 的临时提升）高于同进程其它忙线程（最近 " +
				(PolicyEngine.PeerWindowMs / 1000).ToString("F0") + " 秒内运行过、util_avg ≥ " + PolicyEngine.ClusterMinNeed.ToString("F0") +
				"；没有时与进程优先级类的普通级别比）的只用各 P 核主线程、不用 E 核（主线程都忙时 Windows 按优先级抢占它主核上优先级更低的线程，不去 E 核），" +
				"其余为各 P 核主线程 + E 核（主线程都忙时不等），用哪种在成为关键线程时定下、当关键线程期间不变；bigNoSmt 不打开时为全部 P 核";
		}

		/// <summary>
		/// B 池的规则（配置 poolB=on 时）；noSmt：bigNoSmt 在本机起作用（用 bigNoSmt 集合的线程本来就有 E 核），critical：区分关键线程（关键线程留在 P 核、它的主核要去掉）。
		/// </summary>
		private static void AppendPoolBRules(StringBuilder sb, CpuTopology topo, PlacementActuator actuator, bool noSmt, bool critical, bool poolBEnabled)
		{
			if (!poolBEnabled || actuator == null)
			{
				sb.AppendLine("B 池（poolB=on）：动态决策层不执行，不起作用");
				return;
			}
			string small = CpuTopology.KindName(actuator.PoolBSmallKind) + " 核";
			List<string> except = new List<string>();
			if (critical)
			{
				except.Add("关键线程除外，它留在 P 核");
			}
			if (noSmt)
			{
				except.Add("用 bigNoSmt 集合的本来就有 E 核，不变");
			}
			sb.AppendLine("B 池（poolB=on，与 bigNoSmt、关键线程无关）：P 核忙时，前台进程放到 P 核的线程" + (except.Count > 0 ? "（" + string.Join("；", except) + "）" : "") +
				"集合改为全部 P 核 + 全部 " + small + (critical ? "，只去掉关键线程的主核" : "") +
				"：P 核都忙时由 Windows 放到 " + small + "，不在 P 核上排队；P 核不忙时换回原来的集合；其它进程的线程不变" +
				(actuator.PoolBIsAll ? "（本机这个集合" + (critical ? "就是除关键线程主核以外的全部核心" : "就是全部核心，只留主核（理想处理器）") + "）" : ""));
		}

		private static string FillText(CpuTopology topo, double ratio)
		{
			StringBuilder text = new StringBuilder();
			if (topo.ECapacity > 0)
			{
				text.Append("（E 核单线程需求 ≤ " + (topo.ECapacity * ratio).ToString("F0"));
			}
			if (topo.LpeCapacity > 0)
			{
				text.Append(text.Length == 0 ? "（" : "，");
				text.Append("LPE 核单线程需求 ≤ " + (topo.LpeCapacity * ratio).ToString("F0"));
			}
			if (text.Length > 0)
			{
				text.Append("）");
			}
			return text.ToString();
		}

		private static void AppendClass(StringBuilder sb, string name, int capacity, int cost)
		{
			if (capacity <= 0)
			{
				return;
			}
			StringBuilder line = new StringBuilder();
			line.Append(name + " 核：容量 " + capacity + "，单任务需求 ≤");
			for (int state = 0; state < EnergyModel.StateCount; state++)
			{
				double limit = EnergyModel.StatePerformance(state, capacity) / EnergyModel.PerfMargin;
				line.Append((state == 0 ? " " : " / ") + limit.ToString("F0") + "（代价 " + EnergyModel.StateCost(state, cost) + "）");
			}
			line.Append("，放得下的上限（" + Ratio(Pelt.FitsRatio) + "）" + (capacity * Pelt.FitsRatio).ToString("F0"));
			sb.AppendLine(line.ToString());
		}

		private void AppendPower(StringBuilder sb)
		{
			PowerModeMonitor power = _host.Power;
			sb.AppendLine("[电源]");
			sb.AppendLine("有效电源模式：" + PowerModeMonitor.ModeName(power.Mode) +
				(power.RegisteredVersion != 0 ? "（通知 V" + power.RegisteredVersion + "）" : "（未注册通知）") +
				"，电源：" + (power.OnAc ? "交流" : "电池") +
				"，节电模式：" + (power.BatterySaver ? "开" : "关") +
				" → 调度模式：" + ModeName(power.SchedulingMode));
			sb.AppendLine("当前电源计划：" + PowerSettingsCheck.ActiveSchemeText() + "；生效的电源模式覆盖方案：" + PowerSettingsCheck.EffectiveOverlayText());
			PowerSettingsCheck check = _host.PowerCheck;
			sb.AppendLine("电源设置核对：" + (check != null ? check.StatusText : "未启用（非混合架构或没有 " + PowerSettingsCheck.RegFileName + "）"));
			if (check != null)
			{
				sb.AppendLine(check.BackgroundText);
			}
			sb.AppendLine();
		}

		private void AppendTracing(StringBuilder sb, EngineSnapshot snap)
		{
			sb.AppendLine("[事件跟踪]");
			sb.AppendLine("内核事件会话：" + _host.EtwState + (_host.EtwDetail.Length > 0 ? "（" + _host.EtwDetail + "）" : "") +
				"，丢失事件 " + _host.EventsLost + "，事件处理异常 " + _host.HandlerErrors);
			double lagAvg;
			double lagMax;
			long lagSamples;
			if (_host.TakeEventLag(out lagAvg, out lagMax, out lagSamples) && lagSamples > 0)
			{
				sb.AppendLine("事件投递延迟（事件发生到处理）：平均 " + lagAvg.ToString("F1") + "ms，最大 " + lagMax.ToString("F1") + "ms（最近 " + lagSamples + " 个样本）");
			}
			if (snap != null)
			{
				sb.AppendLine("CSwitch：累计 " + snap.CSwitchCount + "，每秒 " + snap.CSwitchPerSec.ToString("F0") +
					"；跨 CPU 乱序补算 " + snap.LateSegmentCount + (snap.SmtActive ? "，超线程兄弟间乱序（物理核占用未补算）" + snap.CoreLateCount : "") +
					"，同 CPU 事件缺失 " + snap.ResyncCount +
					"，线程 ID 复用 " + snap.TidReuseCount + "，跟踪线程 " + snap.ThreadCount + "；不收集硬件计数器");
			}
			sb.AppendLine("频率不变性：按 PDH 采样（% Processor Performance × 标称频率 / 最高频率，各段按所在处理器最近一次采样）；正在运行、尚未切出的一段按满频估计");
			FrequencySampler freq = _host.Frequency;
			sb.AppendLine("PDH 频率采样：" + freq.StatusText + "，样本 " + freq.Samples);
			sb.AppendLine();
		}

		/// <summary>focusError：Win32k 焦点事件的订阅结果（-1 = 没有订阅，0 = 成功，其余为错误码）。</summary>
		private static void AppendEngine(StringBuilder sb, CpuTopology topo, EngineSnapshot snap, int focusError)
		{
			sb.AppendLine("[动态决策层]");
			if (snap == null)
			{
				sb.AppendLine("等待首个快照……");
				sb.AppendLine();
				return;
			}
			sb.AppendLine("状态：" + (snap.Acting ? "执行中" : "仅观察（不放置线程）") + "，模式：" + ModeName(snap.Mode) +
				"，收回小核 " + (snap.PackEnabled ? "开" : "关"));
			OverutilizedStats recent = new OverutilizedStats();
			int recentSeconds = 0;
			double criticalRun = 0.0;
			double criticalSmall = 0.0;
			double criticalHome = 0.0;
			double criticalQueued = 0.0;
			double smallFull = 0.0;
			long relieved = 0;
			double[] recentCauses = new double[CacheStats.Causes];
			if (snap.Timeline != null)
			{
				foreach (TimelineEntry t in snap.Timeline)
				{
					recent.Add(t.Over);
					smallFull += t.SmallFull;
					relieved += t.Relieved;
					criticalRun += t.CriticalRunMs;
					criticalSmall += t.CriticalSmallMs;
					criticalHome += t.CriticalHomeMs;
					criticalQueued += t.CriticalQueuedMs;
					if (t.CriticalCauseMs != null)
					{
						for (int k = 0; k < recentCauses.Length; k++)
						{
							recentCauses[k] += t.CriticalCauseMs[k];
						}
					}
				}
				recentSeconds = snap.Timeline.Length;
			}
			OverutilizedStats total = snap.OverTotal;
			sb.AppendLine("过载（overutilized：任一域超过容量 " + Ratio(Pelt.FitsRatio) +
				(snap.SmtActive ? "，超线程的 P 核按物理核占用判断（至少一个超线程在运行的时间，两个同时运行只算一次，与没有超线程的核心同一判法）" : "") +
				"，不再按能耗模型或小核优先填充放置，只做 misfit 迁移与小核过载均衡；" +
				"P 核上的线程在需求能放回原来的小核、小核类利用率 ≤ " + Ratio(PolicyEngine.SmallRelaxedRatio) + "、且按未过载时的规则也不需要 P 核时才交还）：当前" +
				(snap.Overutilized ? "过载" : "未过载") +
				"；最近 " + recentSeconds + " 秒占决策周期 " + Percent(recent.Over, recent.Ticks) + "，进入 " + recent.Enters + " 次" +
				"；累计占 " + Percent(total.Over, total.Ticks) + "，进入 " + total.Enters + " 次");
			sb.AppendLine("过载来源（占决策周期，同一周期可能两者都有）：P 核 最近 " + Percent(recent.BigOver, recent.Ticks) + "、累计 " + Percent(total.BigOver, total.Ticks) +
				"，小核 最近 " + Percent(recent.SmallOver, recent.Ticks) + "、累计 " + Percent(total.SmallOver, total.Ticks));
			sb.AppendLine("负载：小核 " + Percent(snap.SmallUtil, snap.SmallCapacity) + "（过载 " + snap.SmallBusy + "/" + snap.SmallDomains + " 个域），P 核 " +
				Percent(snap.BigUtil, snap.BigCapacity) +
				(snap.SmtActive ? "（两个超线程相加；物理核占用 " + Percent(snap.BigOccupancy, snap.BigCapacity) + "，其中两个超线程同时运行 " + Ratio(snap.CoRun) + "；" : "（") +
				"有空余 " + snap.PSpareCores + "/" + snap.PCoreDomains + " 个物理核）");
			sb.AppendLine("小核全忙的时间占比（全部 " + CpuTopology.KindName(topo.MainSmallKind) + " 核同时在忙）：当前 " + Ratio(snap.SmallFull) + "，最近 " + recentSeconds + " 秒 " +
				Percent(smallFull, recentSeconds) + "，运行以来 " + Ratio(snap.SmallFullShare) + "；因此分流到 P 核 最近 " + recentSeconds + " 秒 " + relieved + " 次、累计 " + snap.Counters.Relieved +
				" 次" + (!snap.RelieveSmall ? "（本模式不分流）" : snap.ForegroundHoldsP ? "（现在 P 核全部留给前台，不分流）" : ""));
			sb.AppendLine("占小核最多的程序（最近一秒，占全部小核时间的比例）：" + SmallUseText(snap.TopSmall));
			sb.AppendLine("当前放置：P 核 " + snap.PlacedBig + "（活跃 " + snap.ActiveBig + "，设了主核 " + snap.HomeCores + "），小核簇 " + snap.PlacedSmall +
				"（软限定 " + snap.PlacedSoft + "，硬锁在小核 " + (snap.PlacedSmall - snap.PlacedSoft) + "）" + (snap.CriticalEnabled ? "，避开关键线程主核 " + snap.FencedThreads : ""));
			string foreground = snap.ForegroundPid > 0 ? (snap.ForegroundName ?? "?") + "（PID " + snap.ForegroundPid + "）" :
				focusError > 0 ? "认不出（订阅 Win32k 焦点事件失败，错误码 " + focusError + "，交互规则按用户会话判断）" :
				"还不知道（服务启动后还没收到 Win32k 焦点事件，切换一次窗口即可；这期间交互规则按用户会话判断）";
			string focus = snap.FocusPid <= 0 || snap.FocusPid == snap.ForegroundPid ? "" :
				"，焦点此刻在 " + (snap.FocusName ?? "?") + "（PID " + snap.FocusPid + "，交互规则已按它，前台进程等宽限期）";
			sb.AppendLine("前台进程 " + foreground + focus + "；Win32k 焦点事件 " + snap.FocusEvents + " 个，焦点短暂离开（不到 " +
				(PolicyEngine.ForegroundGraceMs / 1000).ToString("0.#") + " 秒又回来，没换前台）" + snap.Counters.FocusBlips + " 次；已放置的线程留在原放置只换集合累计 " +
				snap.Counters.SetChanges + " 次（bigNoSmt 开关、前台、P 核忙闲或要避开的关键线程主核变了）");
			if (snap.PBusyTracked)
			{
				sb.AppendLine("P 核忙闲：当前" + (snap.PBusy ? "忙" : "不忙") + "（其余 P 核" + (snap.SmtActive ? "物理核占用 " : "负载 ") + Ratio(snap.OtherPLoad) + "），切换 " + snap.Counters.PBusySwitches +
					" 次，运行以来忙 " + Ratio(snap.PBusyShare) + " 的时间" +
					(snap.PoolBEnabled ? "；B 池" + (snap.PBusy ? "打开" : "关闭") + "，前台进程放在 P 核、集合加了小核的线程 " + snap.PoolBThreads + " 个" : ""));
			}
			if (snap.NoSmtMode != NoSmtMode.Off)
			{
				sb.AppendLine("bigNoSmt=" + SchedulerConfig.NoSmtText(snap.NoSmtMode) + "：当前" + (snap.NoSmtOn ? "打开" : "关闭") +
					(snap.NoSmtMode == NoSmtMode.Auto
						? "，扣除 bigNoSmt 线程之后 E 核负载 " + Ratio(snap.NoSmtELoad) + "，开关切换 " + snap.Counters.NoSmtSwitches + " 次，运行以来打开 " + Ratio(snap.NoSmtOnShare) + " 的时间"
						: "") +
					"；前台进程放在 P 核、用主线程 + E 核的线程 " + snap.NoSmtThreads + " 个");
			}
			if (snap.CriticalEnabled)
			{
				sb.AppendLine("前台关键线程：" + snap.CriticalCount + " 个（上限 " + snap.CriticalCap + (snap.HomesGiveWay ? "，P 核忙、只留 1 个" : "") + "）" +
					(snap.CriticalNoEAllowed ? "，其中基础优先级高于同进程其它忙线程、bigNoSmt 打开时不用 E 核的 " + snap.CriticalNoECount + " 个" : "") +
					(snap.ReservedCores != null ? "，主核 " + snap.ReservedCores + (snap.SmtActive ? (snap.HomesGiveWay ? " 的主线程" : " 整核") : "") + "不给本服务放置的其它线程用" : "") +
					"；成为/不再是关键线程累计 " + snap.Counters.CriticalChanges + " 次，互换主核 " + snap.Counters.HomeSwaps + " 次；前台进程用掉 " +
					snap.ForegroundCores.ToString("F1") + " 个 P 核" + (snap.CriticalCount == 0 ? "" : snap.ForegroundHoldsP ? "，P 核全部留给它" : "，用得不多，小核全忙时仍给后台分流"));
				sb.AppendLine("非前台进程跑到过主核上的线程避开主核（全部核心去掉主核）：现在 " + snap.FencedThreads + " 个，累计设置 " + snap.Counters.Fences + " 次");
				sb.AppendLine("关键线程运行时间里在主核上" + (snap.SmtActive ? "（含主核的超线程兄弟）" : "") + "的比例：最近 " + recentSeconds + " 秒 " +
					Percent(criticalHome, criticalRun) + "（" + criticalHome.ToString("F0") + " / " + criticalRun.ToString("F0") + " ms），运行以来 " +
					Percent(snap.CriticalHomeRunMs, snap.CriticalRunMs) +
					(snap.NoSmtMode != NoSmtMode.Off
						? "；在 E 核上的比例：最近 " + recentSeconds + " 秒 " + Percent(criticalSmall, criticalRun) + "（" + criticalSmall.ToString("F0") + " / " +
							criticalRun.ToString("F0") + " ms），运行以来 " + Percent(snap.CriticalSmallRunMs, snap.CriticalRunMs)
						: "（关键线程的集合只有 P 核）"));
				sb.AppendLine("关键线程被抢占后排队的时间（以非等待状态切出到再次切入；从睡眠醒来到上核之间等的看不到）占运行时间：最近 " + recentSeconds + " 秒 " +
					Percent(criticalQueued, criticalRun) + "（" + criticalQueued.ToString("F0") + " / " + criticalRun.ToString("F0") + " ms），运行以来 " +
					Percent(snap.CriticalQueuedMs, snap.CriticalRunMs));
				if (snap.NoSmtMode != NoSmtMode.Off)
				{
					sb.AppendLine("关键线程去 E 核时主核的状态（占它在 E 核上的时间，最近 " + recentSeconds + " 秒 / 运行以来）：" +
						CauseText(recentCauses, snap.Stats != null ? snap.Stats.CriticalEMs : null));
				}
				sb.AppendLine("关键线程的理想处理器（每秒核对是不是本服务设的主核）：核对 " + snap.Counters.IdealChecks + " 次，不是 " + snap.Counters.IdealMismatches + " 次" +
					(snap.LastIdealMismatch != null ? "（最近一次：" + snap.LastIdealMismatch + "）" : ""));
			}
			long[] pr = snap.Promotions;
			sb.AppendLine("累计放到 P 核：放不进小核 " + pr[(int)PlaceReason.Misfit] + "，小核已满 " + pr[(int)PlaceReason.Spill] +
				"，能耗更低 " + pr[(int)PlaceReason.Energy] + "，小核过载迁移 " + pr[(int)PlaceReason.Overload] + "，小核全忙 " + pr[(int)PlaceReason.Crowded] +
				"，alwaysBig " + pr[(int)PlaceReason.AlwaysBig] +
				"；P 核容量不足未执行 " + snap.Counters.Blocked + " 次");
			EngineCounters n = snap.Counters;
			sb.AppendLine("累计放到小核簇：缓存局部性 " + n.LocalityPlacements + "，收回小核 " + n.Packs + "，簇间调整 " + n.ClusterMoves +
				"；小核余量不足未执行 " + n.PackBlocked + " 次；P 核主核设置 " + n.HomeSets + " 次，分不到主核还原理想处理器 " + n.HomeDrops + " 次；热迁移推迟 " + n.Deferred +
				" 次，往返抑制 " + n.HoldBlocked + " 次");
			long[] rl = snap.Releases;
			sb.AppendLine("累计交还：判定不再需要 " + rl[(int)ReleaseKind.Decision] + "，过载时放回小核 " + rl[(int)ReleaseKind.Overutilized] +
				"，空闲回收 " + rl[(int)ReleaseKind.Idle] +
				"，小核压力/排队 " + rl[(int)ReleaseKind.Pressure] + "，硬限定的线程需要 P 核 " + rl[(int)ReleaseKind.NeedBig] +
				"，放置无效 " + rl[(int)ReleaseKind.Ineffective] + "，排除 " + rl[(int)ReleaseKind.Excluded] + "，P 核让给前台 " + rl[(int)ReleaseKind.Yield]);
			sb.AppendLine("线程已退出 " + n.Exited + "，程序自管 CPU Set 跳过 " + n.AppManaged + "，受保护进程跳过 " + n.Denied +
				"，失败 " + n.Failures + (n.Failures > 0 ? "（最近错误码 " + n.LastFailureError + "）" : ""));
			sb.AppendLine();
		}

		/// <summary>
		/// 前台进程的帧时间（debug=on 时订阅 DXGI / D3D9 的 Present 事件）：最近 60 秒的帧数、平均帧率、1% low / 0.1% low（最慢 1% / 0.1% 帧的平均帧间隔换成帧率）、
		/// 最长帧间隔，帧间隔突增与卡顿快照，以及 Present 事件计数。presentError：订阅结果（-1 = 还没订阅，0 = 成功，其余为错误码）。
		/// </summary>
		private void AppendFrames(StringBuilder sb, EngineSnapshot snap, int presentError)
		{
			sb.AppendLine("[前台帧时间]  帧间隔 = 前台进程相邻两次 Present 调用的间隔（PresentMon 的 MsBetweenPresents，同一进程有几个交换链时取 Present 最多的那个）；" +
				"只有经过 DXGI（D3D10/11/12）与 D3D9 的 Present，Vulkan、OpenGL 游戏没有");
			if (presentError != 0)
			{
				sb.AppendLine(presentError > 0 ? "Present 事件订阅失败（错误码 " + presentError + "），没有帧时间统计" : "Present 事件还没有订阅（内核事件会话未启动）");
				sb.AppendLine();
				return;
			}
			if (snap == null || !snap.FramesTracked)
			{
				sb.AppendLine("等待首个快照……");
				sb.AppendLine();
				return;
			}
			int windowSeconds = (int)(FrameTracker.WindowMs / 1000);
			string who = snap.FramePid > 0
				? ((snap.FramePid == snap.ForegroundPid ? snap.ForegroundName : null) ?? "?") + "（PID " + snap.FramePid + "）"
				: "（还不知道前台进程）";
			float[] intervals = snap.FrameIntervals;
			if (intervals == null || intervals.Length == 0)
			{
				sb.AppendLine("前台 " + who + "：最近 " + windowSeconds + " 秒没有帧（不经过 DXGI/D3D9，或没有出帧）");
			}
			else
			{
				float[] sorted = (float[])intervals.Clone();
				Array.Sort(sorted);
				double sum = 0.0;
				foreach (float v in sorted)
				{
					sum += v;
				}
				double average = sum / sorted.Length;
				sb.AppendLine("前台 " + who + " 最近 " + windowSeconds + " 秒：" + sorted.Length + " 帧，平均 " + Fps(average) + " fps（" + average.ToString("F2") + "ms），1% low " +
					Fps(WorstAverage(sorted, 0.01)) + " fps，0.1% low " + Fps(WorstAverage(sorted, 0.001)) + " fps（最慢 1% / 0.1% 帧的平均帧间隔换成帧率），最长 " +
					sorted[sorted.Length - 1].ToString("F1") + "ms");
			}
			int recentHitches = 0;
			int recentSeconds = 0;
			if (snap.Timeline != null)
			{
				foreach (TimelineEntry t in snap.Timeline)
				{
					if (t.Frames.Frames >= 0)
					{
						recentHitches += t.Frames.Hitches;
						recentSeconds++;
					}
				}
			}
			FrameTotals totals = snap.FrameTotals;
			string last = "";
			if (snap.LastHitch.TimeMs >= 0.0)
			{
				DateTime at = DateTime.Now.AddMilliseconds(snap.LastHitch.TimeMs - EventClock.NowMs);
				last = "，最近一次 " + at.ToString("HH:mm:ss.fff") + " " + snap.LastHitch.IntervalMs.ToString("F1") + "ms（近期 " + snap.LastHitch.BaselineMs.ToString("F1") + "ms）";
			}
			sb.AppendLine("帧间隔突增（达到近期基线的 " + FrameTracker.HitchFactor.ToString("0.#") + " 倍且不少于 " + FrameTracker.HitchMinMs.ToString("F0") + "ms；近期基线 = 帧间隔按 " +
				(FrameTracker.BaselineTauMs / 1000).ToString("0.#") + " 秒时间常数的平均）：最近 " + recentSeconds + " 秒 " + recentHitches + " 次，累计 " + totals.Hitches + " 次" + last +
				"；卡顿快照" + (_captureCount > 0
					? "已存 " + _captureCount + " 份（" + HitchFilePrefix + "01～" + HitchSlots.ToString("00") + ".txt 轮流覆盖），最近一份 " + _lastCaptureName +
						"（卡顿在 " + _lastCaptureTime.ToString("HH:mm:ss") + "）"
					: "还没有") +
				"（卡顿后约 " + (HitchCaptureDelayMs / 1000).ToString("F0") + " 秒存，两份至少隔 " + (HitchCaptureGapMs / 1000).ToString("F0") + " 秒）");
			sb.AppendLine("Present 事件累计：收到 " + totals.Received + "（前台进程的 " + totals.Foreground + "，其中只检查交换链状态、不出帧的 " + totals.Tests + "），跨 CPU 乱序到得太晚丢弃 " +
				totals.Late + "，帧间隔超过 " + (FrameTracker.PauseMs / 1000).ToString("F0") + " 秒算暂停（加载、切出去）" + totals.Pauses + " 次");
			sb.AppendLine();
		}

		/// <summary>帧间隔（毫秒）换成帧率。</summary>
		private static string Fps(double ms)
		{
			return ms > 0.0 ? (1000.0 / ms).ToString("F1") : "-";
		}

		/// <summary>最慢的 share（按帧数，至少 1 帧）帧的平均帧间隔；sorted 从短到长排好。</summary>
		private static double WorstAverage(float[] sorted, double share)
		{
			int n = Math.Max(1, (int)Math.Ceiling(sorted.Length * share));
			double sum = 0.0;
			for (int k = sorted.Length - n; k < sorted.Length; k++)
			{
				sum += sorted[k];
			}
			return sum / n;
		}

		/// <summary>最近一个快照间隔内的迁移（线程颠簸，来自 CSwitch）与各簇状态。</summary>
		private static void AppendCache(StringBuilder sb, EngineSnapshot snap)
		{
			if (snap == null || snap.Stats == null || snap.PreviousStats == null || snap.StatsSeconds <= 0.0)
			{
				return;
			}
			CacheStats now = snap.Stats;
			CacheStats before = snap.PreviousStats;
			double seconds = snap.StatsSeconds;
			sb.AppendLine("[缓存与迁移]  最近 " + seconds.ToString("F1") + " 秒");
			long moves = 0;
			long hot = 0;
			StringBuilder line = new StringBuilder("线程换处理器（每秒）：");
			string[] names = { "超线程兄弟", "同 L2", "跨 L2 同类型", "跨类型 P↔E", "跨 LLC（进出 LPE）" };
			for (int k = 0; k < CacheStats.MoveKinds; k++)
			{
				long m = now.Moves[k] - before.Moves[k];
				long h = now.HotMoves[k] - before.HotMoves[k];
				moves += m;
				hot += h;
				line.Append((k > 0 ? "，" : "") + names[k] + " " + (m / seconds).ToString("F0") + "（热 " + (h / seconds).ToString("F0") + "）");
			}
			long segments = now.Segments - before.Segments;
			line.Append("；共占运行段 " + Percent(moves, segments) + "，其中热迁移（上一段结束不到 0.4ms）" + Percent(hot, moves));
			sb.AppendLine(line.ToString());
			if (snap.Clusters != null && snap.Clusters.Count > 0)
			{
				StringBuilder clusters = new StringBuilder("小核簇：");
				for (int i = 0; i < snap.Clusters.Count; i++)
				{
					ClusterView c = snap.Clusters[i];
					clusters.Append((i > 0 ? "；" : "") + c.Name + (c.Background ? "（后台）" : "") + " 负载 " + Percent(c.Util, c.Capacity) +
						"，限定线程 " + c.Placed + "，重线程 " + c.Heavy);
				}
				sb.AppendLine(clusters.ToString());
			}
			sb.AppendLine();
		}

		/// <summary>占小核最多的几个程序与各自的比例。</summary>
		private static string SmallUseText(SmallCoreUse[] uses)
		{
			if (uses.Length == 0)
			{
				return "-";
			}
			List<string> parts = new List<string>();
			foreach (SmallCoreUse use in uses)
			{
				parts.Add(use.Name + " " + Ratio(use.Share));
			}
			return string.Join("、", parts);
		}

		private static string Percent(double util, double capacity)
		{
			return capacity > 0.0 ? (100.0 * util / capacity).ToString("F0") + "%" : "-";
		}

		/// <summary>0～1 的比例显示为百分数，负数（不适用）显示为 "-"。</summary>
		private static string Ratio(double ratio)
		{
			return ratio >= 0.0 ? (100.0 * ratio).ToString("F0") + "%" : "-";
		}

		/// <summary>0～1 的比例显示为带一位小数的百分数（中断与 DPC 的占比多半只有百分之几）。</summary>
		private static string Tenths(double ratio)
		{
			return (100.0 * ratio).ToString("F1") + "%";
		}

		/// <summary>中断与 DPC 占用（两项相加）最多的几个逻辑处理器，从多到少，没有占用的不列。</summary>
		private static string TopInterruptText(CpuTopology topo, double[] interrupt, double[] dpc)
		{
			List<LogicalCpu> cpus = new List<LogicalCpu>(topo.Cpus);
			cpus.Sort((a, b) => (interrupt[b.Index] + dpc[b.Index]).CompareTo(interrupt[a.Index] + dpc[a.Index]));
			List<string> parts = new List<string>();
			foreach (LogicalCpu c in cpus)
			{
				double share = interrupt[c.Index] + dpc[c.Index];
				if (parts.Count == TopInterruptCount || share <= 0.0)
				{
					break;
				}
				parts.Add(CpuTopology.KindName(c.Kind) + " " + c.Index + " " + Tenths(share));
			}
			return parts.Count > 0 ? string.Join("、", parts) : "-";
		}

		/// <summary>关键线程在 E 核上的时间按切入时主核的状态分（CacheStats.Cause*）：每类显示“最近一段 / 运行以来”各占的比例，没有 E 核时间时为 "-"。</summary>
		private static string CauseText(double[] recent, double[] total)
		{
			return "主核的主线程被占 " + CauseShare(recent, total, CacheStats.CauseHomePlaced, CacheStats.CauseHomeProcess, CacheStats.CauseHomeOther) +
				"（" + OccupantText(recent, total, CacheStats.CauseHomePlaced) + "）；主线程空着、超线程兄弟被占 " +
				CauseShare(recent, total, CacheStats.CauseSiblingPlaced, CacheStats.CauseSiblingProcess, CacheStats.CauseSiblingOther) +
				"（" + OccupantText(recent, total, CacheStats.CauseSiblingPlaced) + "）；两个都空着 " + CauseShare(recent, total, CacheStats.CauseIdleRecent, CacheStats.CauseIdle) +
				"（其中别的线程刚让出来、不到 " + SchedTracker.IdleRecentMs.ToString("0.0") + " ms 的 " + CauseShare(recent, total, CacheStats.CauseIdleRecent) +
				"）；还没有主核 " + CauseShare(recent, total, CacheStats.CauseNoHome);
		}

		/// <summary>占着主核（或兄弟）的线程按类别分：placed 为“本服务放置的”那一类，同进程没放置的、别的进程的依次紧跟其后（见 CacheStats）。</summary>
		private static string OccupantText(double[] recent, double[] total, int placed)
		{
			return "本服务放置的线程 " + CauseShare(recent, total, placed) + "，同进程没放置的线程 " + CauseShare(recent, total, placed + 1) +
				"，别的进程的线程 " + CauseShare(recent, total, placed + 2);
		}

		private static string CauseShare(double[] recent, double[] total, params int[] causes)
		{
			return Share(recent, causes) + " / " + Share(total, causes);
		}

		private static string Share(double[] ms, int[] causes)
		{
			if (ms == null)
			{
				return "-";
			}
			double all = 0.0;
			double part = 0.0;
			foreach (double v in ms)
			{
				all += v;
			}
			foreach (int k in causes)
			{
				part += ms[k];
			}
			return Percent(part, all);
		}

		/// <summary>时间线的过载列：处于过载的决策周期占比 / 进入过载的次数。</summary>
		private static string OverText(OverutilizedStats s)
		{
			return Percent(s.Over, s.Ticks) + "/" + s.Enters;
		}

		private void AppendCpus(StringBuilder sb, CpuTopology topo, EngineSnapshot snap)
		{
			bool[] parked = topo.ReadParked();
			FrequencySampler freq = _host.Frequency;
			double[] ratio = freq.Ratio;
			double[] interrupt;
			double[] dpc;
			bool interruptKnown = _interrupts.Read(out interrupt, out dpc);
			sb.AppendLine("[逻辑处理器]  容量与利用率量纲：最大核心满频 = 1024；PDH MHz = % Processor Performance × 基准频率；" +
				"缩放 = 当前频率/最高频率（PDH）；簇 = 共享 L2 的小核簇" +
				(topo.SmtActive ? "；核占用 = 所在物理核至少一个超线程在运行的时间（与利用率同量纲，两个同时运行只算一次），超线程的 P 核按它判断过载；" +
					"同时 = 两个超线程同时运行的时间占核占用的比例" : "") +
				"；中断、DPC = 上次刷新以来处理中断、DPC 的时间占比（网卡、磁盘、USB 等设备的中断派给哪个核，哪个核就高）");
			sb.AppendLine(" LP 类型 能效类 核心 线程  L2  L3  簇    容量  HWP最高/保证/能效/最低  基准MHz  最高MHz  PDH MHz  缩放  利用率" +
				(topo.SmtActive ? "  核占用  同时" : "") + "  过载  停放 中断     DPC");
			for (int i = 0; i < topo.Cpus.Length; i++)
			{
				LogicalCpu c = topo.Cpus[i];
				double util = snap != null ? snap.CpuUtil[i] : 0.0;
				double coreUtil = snap != null ? snap.CoreUtil[i] : -1.0;
				double coreBoth = snap != null ? snap.CoreBoth[i] : -1.0;
				double scale = snap != null && snap.FreqScale != null ? snap.FreqScale[i] : 1.0;
				double pdhMhz = i < ratio.Length ? ratio[i] * c.BaseMhz : 0.0;
				string hwp = c.HighestPerf > 0 ? c.HighestPerf + "/" + c.GuaranteedPerf + "/" + c.EfficientPerf + "/" + c.LowestPerf : "-";
				int cluster = i < topo.ClusterOfCpu.Length ? topo.ClusterOfCpu[i] : -1;
				// 超线程物理核的过载按物理核占用（与决策层相同），其余按本逻辑处理器的利用率
				bool fits = Pelt.Fits(coreUtil >= 0.0 ? coreUtil : util, c.Capacity);
				string core = !topo.SmtActive ? "" : string.Format("  {0,6}  {1,4}",
					coreUtil >= 0.0 ? coreUtil.ToString("F0") : "-",
					coreUtil > 0.0 ? Ratio(coreBoth / coreUtil) : "-");
				sb.AppendLine(string.Format("{0,3} {1,-4} {2,5} {3,5} {4,4} {5,4} {6,4} {7,-5} {8,4}  {9,-21} {10,7}  {11,7} {12,8}  {13,4:F2} {14,7:F0}{17}  {15,-4} {16}  {18,6}  {19,6}",
					c.Index,
					CpuTopology.KindName(c.Kind),
					c.EfficiencyClass,
					c.CoreId,
					c.SmtIndex,
					c.L2Id,
					c.L3Id,
					cluster >= 0 ? topo.SmallClusters[cluster].Name : "-",
					c.Capacity,
					hwp,
					c.BaseMhz,
					c.MaxMhz > 0 ? c.MaxMhz.ToString() : "-",
					pdhMhz > 0.0 ? pdhMhz.ToString("F0") : "-",
					scale,
					util,
					fits ? "否" : "是",
					parked[i] ? "是" : "否",
					core,
					interruptKnown ? Tenths(interrupt[i]) : "-",
					interruptKnown ? Tenths(dpc[i]) : "-"));
			}
			if (interruptKnown)
			{
				sb.AppendLine("中断与 DPC 占用最多的核：" + TopInterruptText(topo, interrupt, dpc));
			}
			sb.AppendLine();
		}

		/// <summary>
		/// 最近 60 秒每秒一行（新的在后）。卡顿时记下时刻，1 分钟内把状态文件拷出来，就能看到那几秒前台的活在哪类核心上跑、
		/// 小核频率、决策层有没有及时放到 P 核，以及决策看到的事件落后多久。
		/// </summary>
		private static void AppendTimeline(StringBuilder sb, CpuTopology topo, EngineSnapshot snap)
		{
			if (snap == null || snap.Timeline == null || snap.Timeline.Length == 0)
			{
				return;
			}
			sb.AppendLine("[最近 60 秒]  每秒一行（新的在后），对照卡顿时刻：用户线程运行 = 用户会话线程这一秒在 P 核 / 小核上的运行时间（ms，各逻辑处理器合计）；");
			sb.AppendLine("负载 = 秒末小核类 / P 核利用率占容量；频率 = 秒末 PDH 频率（各逻辑处理器平均，MHz）；提升/受阻/放开/限定 = 这一秒放到 P 核、P 核放不下未能提升、交还或放开、限定到小核簇的次数；");
			bool noSmt = snap.NoSmtMode == NoSmtMode.Auto;
			bool pBusy = snap.PBusyTracked;
			bool critical = snap.CriticalEnabled;
			bool frames = snap.FramesTracked;
			// 关键线程的集合只有用 bigNoSmt 集合时才含 E 核，否则只列主核
			bool criticalE = critical && snap.NoSmtMode != NoSmtMode.Off;
			sb.AppendLine("过载 = 这一秒处于过载的决策周期占比 / 进入过载的次数；小核全忙 = 这一秒全部 " + CpuTopology.KindName(topo.MainSmallKind) +
				" 核同时在忙的时间占比 / 因此分流到 P 核的次数" +
				(snap.SmtActive ? "；P同时 = 秒末 P 核两个超线程同时运行的时间占物理核占用的比例" : "") +
				(noSmt ? "；noSmt = 秒末 bigNoSmt 开/关与扣除 bigNoSmt 线程之后的 E 核负载" : "") +
				(pBusy ? "；P忙 = 秒末 P 核忙/闲与其余 P 核（不含关键线程的主核）" + (snap.SmtActive ? "物理核占用" : "负载") + (snap.PoolBEnabled ? "（忙时 B 池打开）" : "") : "") +
				(critical ? "；关键" + (criticalE ? "主/E/排队/总" : "主/排队/总") + " = 这一秒前台关键线程在主核上" + (snap.SmtActive ? "（含超线程兄弟）" : "") +
					(criticalE ? " / 在 E 核上" : "") + "的运行时间 / 被抢占后排队的时间 / 总运行时间（ms）" : "") +
				(frames ? "；帧数/最长 = 这一秒前台进程的帧数 / 最长帧间隔（ms），!n 为帧间隔突增 n 次（比其它列晚约 " + FrameTracker.ReorderMs.ToString("F0") + "ms 结算）" : "") +
				"；延迟 = 这一秒决策时最新事件落后的最大时间；占小核最多 = 这一秒在小核上运行时间最多的程序与它占全部小核时间的比例；" +
				"最后是秒末需求最大的用户会话线程（进程 TID 需求 所在核 放置）");
			sb.AppendLine("时间      用户线程运行(P/小核)   负载(小核/P)  频率MHz(小核/P)  提升/受阻/放开/限定  过载（占比/进入）  小核全忙" + (snap.SmtActive ? "  P同时" : "") +
				(noSmt ? "  noSmt" : "") + (pBusy ? "   P忙" : "") + (critical ? (criticalE ? "  关键主/E/排队/总" : "  关键主/排队/总") : "") +
				(frames ? "     帧数/最长" : "") + "  延迟ms  占小核最多                 需求最大的用户线程");
			DateTime wallNow = DateTime.Now;
			double clockNow = EventClock.NowMs;
			foreach (TimelineEntry t in snap.Timeline)
			{
				DateTime at = wallNow.AddMilliseconds(t.TimeMs - clockNow);
				string top = "-";
				if (t.TopTid > 0)
				{
					string name = t.TopName ?? "?";
					if (name.Length > 24)
					{
						name = name.Substring(0, 24);
					}
					top = name + " " + t.TopTid + " " + t.TopNeed.ToString("F0") + " " + t.TopCpu + " " + t.TopWhere;
				}
				string topSmall = "-";
				if (t.TopSmall.Name != null)
				{
					topSmall = (t.TopSmall.Name.Length > 20 ? t.TopSmall.Name.Substring(0, 20) : t.TopSmall.Name) + " " + Ratio(t.TopSmall.Share);
				}
				string coRun = snap.SmtActive ? Ratio(t.CoRun).PadLeft(5) + "  " : "";
				string noSmtState = noSmt ? ((t.NoSmtOn ? "开 " : "关 ") + Ratio(t.NoSmtELoad)).PadLeft(6) + "  " : "";
				string pBusyState = pBusy ? ((t.PBusy ? "忙 " : "闲 ") + Ratio(t.OtherPLoad)).PadLeft(6) + "  " : "";
				string criticalRun = critical
					? (t.CriticalRunMs > 0.0
						? t.CriticalHomeMs.ToString("F0") + (criticalE ? "/" + t.CriticalSmallMs.ToString("F0") : "") + "/" + t.CriticalQueuedMs.ToString("F0") +
							"/" + t.CriticalRunMs.ToString("F0")
						: "-").PadLeft(criticalE ? 18 : 13) + "  "
					: "";
				string frameRun = frames
					? (t.Frames.Frames > 0
						? t.Frames.Frames + "/" + t.Frames.MaxMs.ToString("F1") + (t.Frames.Hitches > 0 ? " !" + t.Frames.Hitches : "")
						: "-").PadLeft(14) + "  "
					: "";
				sb.AppendLine(string.Format("{0,-9} {1,7:F0} / {2,-7:F0}      {3,4:F0}% / {4,-4:F0}%   {5,5} / {6,-5}    {7,3}/{8,3}/{9,3}/{10,-3}   {13,-10}  {19,8}  {14}{15}{16}{17}{18}{11,5:F0}  {20,-25}  {12}",
					at.ToString("HH:mm:ss"),
					t.UserRunP,
					t.UserRunSmall,
					t.SmallLoad * 100.0,
					t.BigLoad * 100.0,
					t.SmallMhz > 0.0 ? t.SmallMhz.ToString("F0") : "-",
					t.BigMhz > 0.0 ? t.BigMhz.ToString("F0") : "-",
					t.Promoted,
					t.Blocked,
					t.Released,
					t.Locked,
					t.LagMs,
					top,
					OverText(t.Over),
					coRun,
					noSmtState,
					pBusyState,
					criticalRun,
					frameRun,
					Ratio(t.SmallFull) + "/" + t.Relieved,
					topSmall));
			}
			sb.AppendLine();
		}

		private void AppendThreads(StringBuilder sb, EngineSnapshot snap)
		{
			sb.AppendLine("[活跃线程 Top]  类别：前台 = 前台程序（焦点进程及同名进程，需求与提升按交互规则），用户 = 其余用户会话线程（按后台规则提升），后台 = 会话 0 服务；" +
				"优先级 = 当前（最近一次切入时，含 Windows 的临时提升）/ 基础（进程优先级类 + 线程优先级，读不到为 ?）；P 占比 = 最近运行时间在 P 核上的比例；" +
				"放置/目标：大 = 限定 P 核，小 = 硬限定小核簇，软 = 软限定（簇 + P 核），避 = 避开关键线程主核（全部核心去掉主核），- = 交给 Windows；");
			sb.AppendLine("位置 = 所在簇（+P 为软限定）或 P 核主核（+E 为 bigNoSmt：各 P 核主线程 + E 核，-E 为只有各 P 核主线程：不用 E 核的关键线程，+B 为 B 池：全部 P 核 + 小核，* 为前台关键线程：主核不给本服务放置的其它线程用），" +
				"全-* = 全部核心去掉关键线程主核；换 L2 = 运行段换了 L2 的比例，换簇 = 在小核簇之间换了的运行段比例（P 核上的段算不换；都来自 CSwitch 统计）；" +
				"标记：H = 重线程（需求达到小核容量的 " + Ratio(PolicyEngine.HeavyRatio) + "），T = 颠簸（达到 " + Ratio(PolicyEngine.ThrashRatio) + "：软限定的线程看换簇，其余看换 L2）");
			if (snap == null || snap.TopThreads == null)
			{
				return;
			}
			_priorityClasses.Clear();
			sb.AppendLine("    PID 进程                         TID  类别 优先级   util  util_est   需求  所在核  P占比  放置(原因)            目标  位置   换L2  换簇 标记 运行");
			foreach (ThreadView v in snap.TopThreads)
			{
				string name = v.Name ?? "?";
				if (name.Length > 26)
				{
					name = name.Substring(0, 26);
				}
				string flags = (v.Heavy ? "H" : "") + (v.Thrashing ? "T" : "");
				// 基础优先级在这里（状态线程）读，不占 ETW 线程的时间
				string priority = v.Priority + "/" + PolicyEngine.PriorityText(PlacementActuator.BasePriority(v.Pid, v.Tid, _priorityClasses));
				sb.AppendLine(string.Format("{0,7} {1,-26} {2,7}  {3,-2} {4,5} {5,7:F0} {6,8:F0} {7,7:F0}  {8,-3}{9,3}  {10,4:F0}%  {11,-20} {12,-4} {13,-6} {14,4:F0}% {15,4:F0}% {16,-4} {17}",
					v.Pid,
					name,
					v.Tid,
					v.Foreground ? "前台" : v.Interactive ? "用户" : "后台",
					priority,
					v.Util,
					v.UtilEst,
					v.Need,
					CpuTopology.KindName(v.Kind),
					v.Cpu,
					v.BigShare * 100.0,
					PlacementName(v.Placement, v.Soft) + (v.Placement != Placement.None ? "（" + PolicyEngine.ReasonText(v.Reason) + "）" : ""),
					PlacementName(v.Target, v.TargetSoft),
					v.Where,
					v.L2Moves * 100.0,
					v.SmallL2Moves * 100.0,
					flags.Length > 0 ? flags : "-",
					v.Running ? "是" : "否"));
			}
			sb.AppendLine();
		}

		/// <summary>最近的放置变化（新的在后），时间换算成本地时间，便于与卡顿发生的时刻对照。</summary>
		private static void AppendChanges(StringBuilder sb, CpuTopology topo, EngineSnapshot snap)
		{
			if (snap == null || snap.Changes == null)
			{
				return;
			}
			sb.AppendLine("[最近放置变化]  最近 " + snap.Changes.Length + " 条（新的在后）；位置：P / Pn = P 核（n 为主核，+E 为 bigNoSmt：各 P 核主线程 + E 核，-E 为只有各 P 核主线程：不用 E 核的关键线程，+B 为 B 池：全部 P 核 + 小核，* 为前台关键线程），E0、E1、LPE0… = 小核簇（+P 为软限定），" +
				"全-* = 全部核心去掉关键线程主核，- = 交给 Windows；需求为改变时的值；原因为“帧间隔突增”的不是放置变化，是前台进程那一帧的卡顿（时刻为那一帧 Present 的时间）");
			sb.AppendLine("时间           PID 进程                         TID  从    →  到    原因                  需求  所在核");
			DateTime wallNow = DateTime.Now;
			double clockNow = EventClock.NowMs;
			foreach (PlacementChange c in snap.Changes)
			{
				string name = c.Name ?? "?";
				if (name.Length > 26)
				{
					name = name.Substring(0, 26);
				}
				DateTime at = wallNow.AddMilliseconds(c.TimeMs - clockNow);
				string cpu = c.Cpu >= 0 && c.Cpu < topo.Cpus.Length ? CpuTopology.KindName(topo.Cpus[c.Cpu].Kind) + " " + c.Cpu : "-";
				sb.AppendLine(string.Format("{0,-12} {1,6} {2,-26} {3,7}  {4,-5} →  {5,-5} {6,-20} {7,5}  {8}",
					at.ToString("HH:mm:ss.fff"),
					c.Pid,
					name,
					c.Tid,
					c.From,
					c.To,
					c.Why,
					c.Need >= 0.0 ? c.Need.ToString("F0") : "-",
					cpu));
			}
		}

		private static string PlacementName(Placement placement, bool soft)
		{
			switch (placement)
			{
			case Placement.Big:
				return "大";
			case Placement.Fence:
				return "避";
			case Placement.Small:
				return soft ? "软" : "小";
			default:
				return "-";
			}
		}

		private static string ModeName(SchedMode mode)
		{
			switch (mode)
			{
			case SchedMode.Performance:
				return "性能";
			case SchedMode.Efficiency:
				return "能效";
			default:
				return "平衡";
			}
		}

		public void Dispose()
		{
			_stop.Set();
			if (_thread != null)
			{
				_thread.Join(3000);
			}
		}
	}
}
