using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using OpenLibSys;

namespace HybridCoreSched
{
	/// <summary>
	/// 组装各层并管理生命周期：
	/// 观测层（拓扑/容量/缓存簇、频率采样、内核事件 + PELT 跟踪）→ 动态决策层 → 状态输出；
	/// 电源设置由“导入并锁定电源设置.bat”导入注册表，服务只读核对（PowerSettingsCheck），不写电源计划。
	/// WinRing0 只在启动时探测拓扑用，探测完就关闭；本服务自己的线程只用小核（不占 P 核和关键线程的主核）。
	/// </summary>
	internal sealed class SchedulerHost : IDisposable, IKernelEventSink
	{
		public const string Version = "2.32，小核优先 + 缓存感知";

		private const string SessionName = "HybridCoreSched-Kernel";

		/// <summary>
		/// 运行标记（exe 目录）：启动时写 running，正常停止、清除放置之后写 stopped。启动时读到 running、且是本次开机后写的，说明上次没有正常停止，
		/// 线程上可能留着上次设的 CPU Set，这次才接管（见 PlacementActuator.CheckExisting）。只改写内容，不删除文件。
		/// </summary>
		private const string MarkerFileName = "HybridCoreSched.run";

		private const string MarkerRunning = "running";

		private const string MarkerStopped = "stopped";

		/// <summary>PDH 频率采样间隔：频率不变性的来源（各段运行按所在处理器最近一次采样的频率缩放）。</summary>
		private const int FrequencyIntervalMs = 200;

		/// <summary>电源设置定期核对的间隔；电源模式、交直流变化或唤醒后也核对一次（锁定后其它程序通常改不了，这里只为发现没导入或被改回）。</summary>
		private const int CheckIntervalMs = 600000;

		private const int PowerDebounceMs = 300;

		private readonly object _lifecycle = new object();

		private readonly ManualResetEvent _stop = new ManualResetEvent(false);

		private readonly AutoResetEvent _powerSignal = new AutoResetEvent(false);

		private readonly DateTime _startTime = DateTime.Now;

		private readonly string _markerPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, MarkerFileName);

		/// <summary>启动时写了运行标记：停止时才改写成 stopped（启动早期失败、没写标记时不写）。</summary>
		private bool _markerWritten;

		private Thread _etwThread;

		private Thread _checkThread;

		private StatusReporter _reporter;

		private KernelTrace _trace;

		private long _handlerErrors;

		private volatile bool _stopping;

		private volatile string _etwState = "未启动";

		private volatile string _etwDetail = "";

		private volatile int _focusError = -1;

		private volatile int _presentError = -1;

		/// <summary>本服务自己的线程只用的小核（逻辑处理器数，0 为没有限定：没有小核或设置失败）。</summary>
		private int _ownSmallLps;

		public SchedulerConfig Config { get; private set; }

		public CpuTopology Topology { get; private set; }

		public FrequencySampler Frequency { get; private set; }

		public PowerModeMonitor Power { get; private set; }

		/// <summary>电源设置核对；非混合架构或没有 HybridCoreSched-power.reg 时为 null。</summary>
		public PowerSettingsCheck PowerCheck { get; private set; }

		public SchedTracker Tracker { get; private set; }

		public PolicyEngine Engine { get; private set; }

		public PlacementActuator Actuator { get; private set; }

		public DateTime StartTime
		{
			get { return _startTime; }
		}

		public string EtwState
		{
			get { return _etwState; }
		}

		/// <summary>会话参数（刷新间隔、缓冲区）。</summary>
		public string EtwDetail
		{
			get { return _etwDetail; }
		}

		public long HandlerErrors
		{
			get { return Interlocked.Read(ref _handlerErrors); }
		}

		/// <summary>Win32k 焦点事件最近一次的订阅结果：-1 = 没有订阅，0 = 成功，其余为错误码。</summary>
		public int FocusError
		{
			get { return _focusError; }
		}

		/// <summary>Present 事件（DXGI / D3D9，帧时间统计用，debug=on 时才订阅）最近一次的订阅结果：-1 = 没有订阅，0 = 成功，其余为错误码。</summary>
		public int PresentError
		{
			get { return _presentError; }
		}

		/// <summary>本服务自己的线程只用的小核逻辑处理器数，0 为没有限定。</summary>
		public int OwnSmallLps
		{
			get { return _ownSmallLps; }
		}

		/// <summary>仅用于状态显示；会话可能正在重建，没有会话时返回 0，查询失败返回 -1。</summary>
		public long EventsLost
		{
			get
			{
				KernelTrace trace = Volatile.Read(ref _trace);
				return trace != null ? trace.QueryLost() : 0;
			}
		}

		/// <summary>取出上次以来的事件投递延迟（状态线程调用）。</summary>
		public bool TakeEventLag(out double averageMs, out double maxMs, out long samples)
		{
			KernelTrace trace = Volatile.Read(ref _trace);
			if (trace == null)
			{
				averageMs = 0.0;
				maxMs = 0.0;
				samples = 0;
				return false;
			}
			trace.TakeLag(out averageMs, out maxMs, out samples);
			return true;
		}

		public void Start()
		{
			lock (_lifecycle)
			{
				if (_stopping)
				{
					return;
				}
				try
				{
					StartCore();
				}
				catch (Exception ex)
				{
					ServiceLog.Error("启动失败", ex);
				}
			}
		}

		private void StartCore()
		{
			int ownPid;
			using (Process self = Process.GetCurrentProcess())
			{
				ownPid = self.Id;
			}
			ServiceLog.Info("==== HybridCoreSched 启动（" + Version + "），PID " + ownPid + " ====");
			Config = SchedulerConfig.Load();
			ServiceLog.Info("配置：" + Config);
			// WinRing0 只用来读 CPUID 与 HWP 能力，探测完就关闭：驱动不一直开着，停止后马上重启时也不会撞上旧实例正在卸载驱动
			Ols ols = OpenOls();
			try
			{
				Topology = CpuTopology.Detect(ols);
			}
			finally
			{
				if (ols != null)
				{
					ols.Dispose();
					ServiceLog.Info("WinRing0 已关闭（拓扑探测完成）");
				}
			}
			ServiceLog.Info("处理器拓扑：" + Environment.NewLine + Topology.Describe() + Environment.NewLine + Topology.DescribeCaches());
			// 下面创建的线程（频率采样、电源设置核对、事件处理、状态文件）都继承进程默认 CPU Set，只用小核
			PinOwnThreads();
			bool unclean = PreviousRunUnclean();
			if (unclean)
			{
				ServiceLog.Warn("上次运行没有正常停止：接管本次启动前就有的线程上与本服务集合相同的 CPU Set（上次的残留）");
			}
			_markerWritten = WriteMarker(MarkerRunning);
			bool hybrid = Topology.Hybrid;
			bool acting = Config.DynamicEnabled && hybrid && Topology.CapacityKnown;
			if (!hybrid)
			{
				ServiceLog.Info("非混合架构：动态决策层与电源设置核对不启用，仅输出状态");
			}
			else if (!Topology.CapacityKnown)
			{
				ServiceLog.Warn("无法确定各核心容量，动态决策层只观察不执行");
			}
			Frequency = new FrequencySampler(Topology, FrequencyIntervalMs);
			Frequency.Start();
			// 小核按共享 L2 分簇放置
			CacheCluster[] clusters = Topology.SmallClusters;
			Actuator = new PlacementActuator(Topology, clusters, unclean ? _startTime.ToFileTimeUtc() : 0L);
			if (Config.BigNoSmt != NoSmtMode.Off && !Actuator.HasNoSmtSet)
			{
				ServiceLog.Info("配置 bigNoSmt=" + SchedulerConfig.NoSmtText(Config.BigNoSmt) + "：本机没有开超线程或没有 E 核，不起作用");
			}
			Tracker = new SchedTracker(Topology, Frequency);
			Engine = new PolicyEngine(Topology, Tracker, Actuator, Config, clusters, acting, ownPid);
			if (Config.Critical && acting && !Engine.CriticalEnabled)
			{
				ServiceLog.Info("配置 critical=on：只有一个 P 核，不区分前台关键线程");
			}
			Tracker.Dropped = Engine.OnThreadDropped;
			Tracker.ProcessStopped = Engine.OnProcessStopped;
			Power = new PowerModeMonitor();
			Power.Changed += OnPowerChanged;
			Power.Start();
			Engine.SetMode(Power.SchedulingMode);
			if (hybrid)
			{
				PowerCheck = PowerSettingsCheck.Load();
			}
			if (PowerCheck != null)
			{
				_checkThread = new Thread(CheckLoop) { IsBackground = true, Name = "HybridCoreSched-PowerCheck" };
				_checkThread.Start();
			}
			// 只用小核，又要在小核挤满时及时分流：优先级调高（普通优先级类里的 10），不和挤在小核上的普通线程一起排队
			_etwThread = new Thread(EtwLoop) { IsBackground = true, Name = "HybridCoreSched-ETW", Priority = ThreadPriority.Highest };
			_etwThread.Start();
			if (Config.Debug)
			{
				_reporter = new StatusReporter(this, Config.StatusIntervalMs);
				_reporter.Start();
			}
			ServiceLog.Info("启动完成：动态决策层 " + (acting ? "执行" : "仅观察") + "，电源设置核对 " +
				(PowerCheck != null ? "开（" + PowerCheck.Count + " 项）" : "未启用") + "，状态文件 " + (Config.Debug ? "写入（debug=on）" : "不写（debug=off）"));
		}

		private static Ols OpenOls()
		{
			Ols ols;
			try
			{
				ols = new Ols();
			}
			catch (Exception ex)
			{
				ServiceLog.Warn("WinRing0 加载失败：" + ex.Message + "；改用纯 API 拓扑与容量估算");
				return null;
			}
			uint status = ols.GetStatus();
			uint dllStatus = status == 0 ? ols.GetDllStatus() : 0;
			if (status == 0 && dllStatus == 0)
			{
				ServiceLog.Info("WinRing0 已加载");
				return ols;
			}
			ServiceLog.Warn("WinRing0 不可用（Status=" + status + "，DllStatus=" + dllStatus + "）；改用纯 API 拓扑与容量估算");
			ols.Dispose();
			return null;
		}

		/// <summary>
		/// 本服务自己的线程只用小核（有 E 核用 E 核，否则用 LPE 核；没有小核时不限定）：设成进程默认 CPU Set，之后创建的线程都继承。
		/// 事件处理线程每 50ms 处理一批事件（P 核上约 1.6ms），它是 HighQoS，Windows 多半把它放到 P 核，可能正好是关键线程刚离开的主核；
		/// 它属于本服务进程，决策层不管它（IsExcluded），主核保护对它不起作用。在 E 核上每批约 2.7ms，比刷新间隔小得多；HighQoS 保留，E 核照样跑满频；
		/// 小核挤满时靠调高的线程优先级先跑（见 StartCore）。
		/// </summary>
		private void PinOwnThreads()
		{
			List<uint> e = new List<uint>();
			List<uint> lpe = new List<uint>();
			foreach (LogicalCpu c in Topology.Cpus)
			{
				if (c.Kind == CoreKind.Efficient)
				{
					e.Add(c.CpuSetId);
				}
				else if (c.Kind == CoreKind.LowPowerEfficient)
				{
					lpe.Add(c.CpuSetId);
				}
			}
			uint[] set = (e.Count > 0 ? e : lpe).ToArray();
			if (set.Length == 0)
			{
				return;
			}
			if (!NativeMethods.SetProcessDefaultCpuSets(NativeMethods.GetCurrentProcess(), set, (uint)set.Length))
			{
				ServiceLog.Warn("设置本服务自己的线程只用小核失败：" + Marshal.GetLastWin32Error());
				return;
			}
			_ownSmallLps = set.Length;
			ServiceLog.Info("本服务自己的线程只用 " + (e.Count > 0 ? "E" : "LPE") + " 核（" + set.Length + " 个逻辑处理器）");
		}

		/// <summary>
		/// 上次运行没有正常停止：运行标记是 running，且是本次开机后写的（开机前设的 CPU Set 随重启没了）。
		/// 没有标记（第一次运行、从没写标记的旧版本升级）或读不到时按正常停止算：不接管，线程已有的 CPU Set 都当作程序自己设的。
		/// </summary>
		private bool PreviousRunUnclean()
		{
			try
			{
				if (!File.Exists(_markerPath) || File.ReadAllText(_markerPath, Encoding.ASCII).Trim() != MarkerRunning)
				{
					return false;
				}
				DateTime boot = DateTime.UtcNow - TimeSpan.FromMilliseconds(NativeMethods.GetTickCount64());
				return File.GetLastWriteTimeUtc(_markerPath) > boot;
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				ServiceLog.Warn("读取运行标记失败：" + ex.Message + "；不接管线程上已有的 CPU Set");
				return false;
			}
		}

		/// <summary>改写运行标记（running / stopped），成功返回 true。</summary>
		private bool WriteMarker(string state)
		{
			try
			{
				File.WriteAllText(_markerPath, state, Encoding.ASCII);
				return true;
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				ServiceLog.Warn("写运行标记失败：" + ex.Message);
				return false;
			}
		}

		/// <summary>服务收到电源事件：交直流变化时更新状态，唤醒后重新核对电源设置。</summary>
		public void NotifyPowerEvent(bool resumed)
		{
			PowerModeMonitor power = Power;
			if (power != null)
			{
				power.NotifyPowerStatusChanged();
			}
			if (resumed)
			{
				_powerSignal.Set();
			}
		}

		private void OnPowerChanged()
		{
			PolicyEngine engine = Engine;
			PowerModeMonitor power = Power;
			if (engine != null && power != null)
			{
				engine.SetMode(power.SchedulingMode);
			}
			_powerSignal.Set();
		}

		/// <summary>电源设置核对线程：启动时核对一次，之后每 CheckIntervalMs，以及电源模式/交直流变化或唤醒后（合并连续的变化）再核对。</summary>
		private void CheckLoop()
		{
			ThreadCycleMeter.Register("电源设置核对");
			WaitHandle[] handles = { _stop, _powerSignal };
			int index = -1;
			do
			{
				if (index == 1)
				{
					// 合并短时间内连续到达的模式/电源变化
					while (_powerSignal.WaitOne(PowerDebounceMs))
					{
					}
					if (_stop.WaitOne(0))
					{
						break;
					}
				}
				try
				{
					PowerCheck.Check();
				}
				catch (Exception ex)
				{
					ServiceLog.Error("电源设置核对异常", ex);
				}
				index = WaitHandle.WaitAny(handles, CheckIntervalMs);
			}
			while (index != 0);
		}

		/// <summary>
		/// ETW 线程：建立内核事件会话并在本线程处理事件（ProcessTrace 回调就在这里，跟踪器与决策层因此不需要加锁）。
		/// 会话异常结束时按 2、4、6……最多 30 秒的间隔重建；重建后各 CPU 的当前线程从头认起（SchedTracker.ResetCpus）。
		/// Win32k 焦点事件一直订阅（前台程序按交互规则提升，只在切换窗口时有事件）；Present 事件只在 debug=on 时订阅（帧时间统计只给状态文件用）。
		/// </summary>
		private void EtwLoop()
		{
			ThreadCycleMeter.Register("事件处理与决策");
			// HighQoS：不被当作后台线程降频；处理稍有延迟只影响决策时效，不影响正确性（只用小核，见 PinOwnThreads）
			if (!QosActuator.SetCurrentThreadHighQos())
			{
				ServiceLog.Warn("ETW 处理线程设置 HighQoS 失败：" + Marshal.GetLastWin32Error());
			}
			int attempt = 0;
			while (!_stopping)
			{
				KernelTrace trace = new KernelTrace(SessionName, this, Topology.Cpus.Length, true, Config.Debug);
				try
				{
					trace.Start();
					Volatile.Write(ref _trace, trace);
					_etwDetail = trace.Describe();
					_focusError = trace.FocusError;
					_presentError = trace.PresentError;
					if (_stopping)
					{
						break;
					}
					_etwState = "运行中";
					ServiceLog.Info("内核事件会话已启动：" + SessionName + "（" + trace.Describe() + "）");
					if (trace.FocusError > 0)
					{
						ServiceLog.Warn("订阅 Win32k 焦点事件失败（" + trace.FocusError + "）：认不出前台进程，交互规则改按用户会话判断，bigNoSmt、前台关键线程、B 池与帧时间统计不起作用");
					}
					if (trace.PresentError > 0)
					{
						ServiceLog.Warn("订阅 Present 事件失败（" + trace.PresentError + "）：没有帧时间统计");
					}
					attempt = 0;
					// 上一个会话中断期间的切换不知道，各 CPU 的当前线程从下一个事件重新认起
					Tracker.ResetCpus();
					int result = trace.Process();
					if (!_stopping)
					{
						ServiceLog.Warn("内核事件处理结束（ProcessTrace 返回 " + result + "）");
					}
				}
				catch (Exception ex)
				{
					if (!_stopping)
					{
						ServiceLog.Error("内核事件会话异常", ex);
					}
				}
				finally
				{
					Volatile.Write(ref _trace, null);
					trace.RequestStop();
					trace.Close();
				}
				if (_stopping)
				{
					break;
				}
				attempt++;
				_etwState = "会话中断，第 " + attempt + " 次重试";
				ServiceLog.Warn("内核事件会话已结束，" + Math.Min(30, 2 * attempt) + " 秒后重试");
				if (_stop.WaitOne(Math.Min(30000, 2000 * attempt)))
				{
					break;
				}
			}
			_etwState = "已停止";
		}

		void IKernelEventSink.OnCSwitch(int cpu, double timeMs, int oldTid, int oldState, int newTid, int newPriority)
		{
			Tracker.OnCSwitch(cpu, timeMs, oldTid, oldState, newTid, newPriority);
			Engine.OnEvent(timeMs);
		}

		void IKernelEventSink.OnThreadStart(double timeMs, int tid, int pid)
		{
			Tracker.OnThreadStart(tid, pid, timeMs);
		}

		void IKernelEventSink.OnThreadStop(int tid)
		{
			Tracker.OnThreadStop(tid);
		}

		void IKernelEventSink.OnProcessStart(int pid, string imageName, int sessionId)
		{
			Tracker.OnProcessStart(pid, imageName, sessionId);
		}

		void IKernelEventSink.OnProcessStop(int pid)
		{
			Tracker.OnProcessStop(pid);
		}

		void IKernelEventSink.OnFocusedProcess(int pid)
		{
			Tracker.OnFocusedProcess(pid);
		}

		void IKernelEventSink.OnFocusThread(int tid)
		{
			Tracker.OnFocusThread(tid);
		}

		void IKernelEventSink.OnPresent(double timeMs, int pid, int tid, ulong swapChain, bool test)
		{
			Engine.OnPresent(timeMs, pid, tid, swapChain, test);
		}

		void IKernelEventSink.OnCaughtUp(double timeMs)
		{
			Engine.OnCaughtUp(timeMs);
		}

		/// <summary>单个事件处理出错不应中断整个事件流；记录前 20 次与之后每 10000 次。</summary>
		void IKernelEventSink.OnHandlerError(Exception ex)
		{
			long n = Interlocked.Increment(ref _handlerErrors);
			if (n <= 20 || n % 10000 == 0)
			{
				ServiceLog.Error("事件处理异常（第 " + n + " 次）", ex);
			}
		}

		/// <summary>系统关机时停止（与停止服务相同：清除线程放置；服务不写电源计划，没有要还原的）。</summary>
		public void Shutdown()
		{
			Dispose();
		}

		public void Dispose()
		{
			_stopping = true;
			_stop.Set();
			KernelTrace trace = Volatile.Read(ref _trace);
			if (trace != null)
			{
				try
				{
					trace.RequestStop();
				}
				catch (Exception ex)
				{
					ServiceLog.Warn("停止内核事件会话时出错：" + ex.Message);
				}
			}
			lock (_lifecycle)
			{
				if (_etwThread != null && !_etwThread.Join(5000))
				{
					ServiceLog.Warn("ETW 处理线程未在 5 秒内退出");
				}
				if (_checkThread != null)
				{
					_checkThread.Join(5000);
				}
				if (_reporter != null)
				{
					_reporter.Dispose();
				}
				if (Engine != null)
				{
					ServiceLog.Info("已清除 " + Engine.ReleaseAll() + " 个线程的放置（交还系统调度，理想处理器已还原）");
				}
				if (_markerWritten)
				{
					// 放置都清除了：下次启动不必接管什么
					WriteMarker(MarkerStopped);
				}
				if (Power != null)
				{
					Power.Dispose();
				}
				if (Frequency != null)
				{
					Frequency.Dispose();
				}
				ServiceLog.Info("==== HybridCoreSched 已停止 ====");
			}
		}
	}
}
