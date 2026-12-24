using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace HybridCoreSched
{
	/// <summary>内核事件的接收方，只在 ProcessTrace 所在的线程上调用（单线程，不加锁）。</summary>
	internal interface IKernelEventSink
	{
		/// <summary>上下文切换。oldState 为切出线程状态（5 = 等待，1/7 = 就绪）。</summary>
		void OnCSwitch(int cpu, double timeMs, int oldTid, int oldState, int newTid, int newPriority);

		void OnThreadStart(double timeMs, int tid, int pid);

		void OnThreadStop(int tid);

		void OnProcessStart(int pid, string imageName, int sessionId);

		void OnProcessStop(int pid);

		/// <summary>焦点（前台）进程变化：Win32k 事件 26 / 258 里的新进程 ID。</summary>
		void OnFocusedProcess(int pid);

		/// <summary>焦点线程变化：Win32k 事件 2 里的新线程 ID。</summary>
		void OnFocusThread(int tid);

		/// <summary>
		/// 程序调用 Present（DXGI 的 Present / PresentMultiplaneOverlay、D3D9 的 Present 开始时）：调用的进程与线程、交换链地址；
		/// test 为 DXGI_PRESENT_TEST（只检查交换链状态，不出帧）。
		/// </summary>
		void OnPresent(double timeMs, int pid, int tid, ulong swapChain, bool test);

		/// <summary>已处理到一批事件的末尾附近（采样到的投递延迟回到近期最小值附近），timeMs 为刚处理的事件时间。</summary>
		void OnCaughtUp(double timeMs);

		/// <summary>处理单个事件时抛出的异常（不中断事件流）。</summary>
		void OnHandlerError(Exception ex);
	}

	/// <summary>
	/// 事件时间基准：QPC（会话 ClientContext = 1，ProcessTrace 按原始时间戳投递），换算为以服务启动为 0 的毫秒数。
	/// 会话重建后时间仍然连续；其它线程用同一时钟可以算出事件的投递延迟。
	/// </summary>
	internal static class EventClock
	{
		private static readonly long Origin;

		private static readonly double MsPerTick;

		static EventClock()
		{
			long frequency;
			NativeMethods.QueryPerformanceFrequency(out frequency);
			MsPerTick = 1000.0 / frequency;
			NativeMethods.QueryPerformanceCounter(out Origin);
		}

		public static double ToMs(long qpc)
		{
			return (qpc - Origin) * MsPerTick;
		}

		public static double NowMs
		{
			get
			{
				long now;
				NativeMethods.QueryPerformanceCounter(out now);
				return ToMs(now);
			}
		}
	}

	/// <summary>
	/// 内核事件会话（取代 TraceEvent 的 TraceEventSession）：
	/// · 系统记录器模式的实时会话，FlushTimer 按毫秒（EVENT_TRACE_USE_MS_FLUSH_TIMER），每 50ms 刷新一次（TraceEvent 固定为 1 秒，决策会晚约 1 秒）：
	///   每次刷新各 CPU 的缓冲区都要投递一次，间隔越短开销越大。事件因此成批送达，每批处理到末尾附近时通知决策层（OnCaughtUp）。
	/// · 事件：进程/线程开始与结束（含会话开始时的枚举）、CSwitch。不订阅 ReadyThread（Dispatcher 组）：它让事件量多出约六成，
	///   只用于就绪等待统计与唤醒者，决策改用利用率判断簇的压力。
	/// · 不收集硬件计数器（PMC）：每次切换都要读计数器、事件变大、逐段累计，开销与缓存占用都不小；缓存方面只用 CSwitch 本身的
	///   换核/换 L2（线程颠簸）与经验规则，频率不变性用 PDH 采样。
	/// · 前台进程：服务在会话 0，GetForegroundWindow 拿不到前台窗口；同一会话里再启用
	///   Microsoft-Windows-Win32k 提供者，按事件 ID 只收焦点变化（2 FocusChange、26 FocusedProcessChange、258 FocusedProcessChangeGained），
	///   切换窗口时才有。这个提供者不请求状态（capture state）就只记变化，启用后请求一次，服务启动前已在前台的进程也尽量报告出来。
	/// · 帧时间（debug=on 时才订阅，只给状态文件用）：同样再启用 Microsoft-Windows-DXGI（事件 42 Present 开始、55 PresentMultiplaneOverlay 开始）
	///   与 Microsoft-Windows-D3D9（事件 1 Present 开始），每帧一个事件，与 PresentMon 取帧间隔（MsBetweenPresents）的来源相同；
	///   Vulkan、OpenGL 的 Present 不经过这两个提供者，没有这些事件。
	/// · 按 x64 布局直接解析 EVENT_RECORD，时间戳是原始 QPC。
	/// </summary>
	internal sealed unsafe class KernelTrace
	{
		/// <summary>缓冲区按该间隔刷新（毫秒）：事件最多晚到这么久（另加处理时间）。</summary>
		public const int FlushMs = 50;

		private const int BufferKB = 32;

		private const int MaxNameChars = 1024;

		private const int PropertiesSize = NativeMethods.EtpSize + MaxNameChars * 2 * 2;

		private const byte OpcodeStart = 1;

		private const byte OpcodeEnd = 2;

		private const byte OpcodeDCStart = 3;

		private const byte OpcodeCSwitch = 36;

		/// <summary>每这么多个事件取一次当前时间，计算投递延迟，并判断是否已处理到这一批事件的末尾。</summary>
		private const long LagSampleMask = 31;

		/// <summary>
		/// 判断已处理到一批事件的末尾：采样到的投递延迟不超过近期最小延迟加上该余量。一批事件里越新的延迟越小，
		/// 处理到末尾时只剩投递本身的延迟（近期最小值）。
		/// </summary>
		private const double CaughtUpMarginMs = 10.0;

		/// <summary>近期最小延迟的统计窗口（事件时间）：取当前与上一个窗口里的最小值，投递延迟变大后最多两个窗口跟上。</summary>
		private const double FloorWindowMs = 1000.0;

		/// <summary>线程（3d6fa8d1-…）与进程（3d6fa8d0-…）事件类 GUID：只有 Data1 不同。</summary>
		private const uint ThreadData1 = 0x3d6fa8d1;

		private const uint ProcessData1 = 0x3d6fa8d0;

		private static readonly Guid ThreadGuid = new Guid("3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c");

		private static readonly ulong GuidTail8;

		private static readonly uint GuidTail4;

		/// <summary>Microsoft-Windows-Win32k 提供者。</summary>
		private static readonly Guid Win32kGuid = new Guid("8c416c79-d49b-4f01-a467-e56d3aa8234c");

		private const uint Win32kData1 = 0x8c416c79;

		private static readonly ulong Win32kTail8;

		private static readonly uint Win32kTail4;

		/// <summary>Win32k 关键字：Focus（0x2000，事件 2）与 UserActivity（0x20000，事件 26、258）。</summary>
		private const ulong FocusKeywords = 0x2000 | 0x20000;

		/// <summary>FocusChange(OldThreadId, NewThreadId)。</summary>
		private const ushort EventFocusChange = 2;

		/// <summary>FocusedProcessChange(SessionId, OldProcessId, NewProcessId)。</summary>
		private const ushort EventFocusedProcessChange = 26;

		/// <summary>FocusedProcessChangeGained(SessionId, NewProcessId, NewProcessCreateTime)。</summary>
		private const ushort EventFocusedProcessGained = 258;

		/// <summary>Microsoft-Windows-DXGI 与 Microsoft-Windows-D3D9 提供者（GUID 与事件 ID 同 PresentMon 的 ETW 头文件）。</summary>
		private static readonly Guid DxgiGuid = new Guid("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9");

		private const uint DxgiData1 = 0xca11c036;

		private static readonly ulong DxgiTail8;

		private static readonly uint DxgiTail4;

		private static readonly Guid D3d9Guid = new Guid("783aca0a-790e-4d7f-8451-aa850511c6b9");

		private const uint D3d9Data1 = 0x783aca0a;

		private static readonly ulong D3d9Tail8;

		private static readonly uint D3d9Tail4;

		/// <summary>两个提供者的 Present 事件都带的关键字：Analytic 通道 | Events。</summary>
		private const ulong PresentKeywords = 0x8000000000000002;

		/// <summary>DXGI Present_Start(pIDXGISwapChain, Flags, SyncInterval) 与 PresentMultiplaneOverlay_Start（字段相同）。</summary>
		private const ushort EventDxgiPresentStart = 42;

		private const ushort EventDxgiPresentMpoStart = 55;

		/// <summary>D3D9 Present_Start(pSwapchain, Flags)。</summary>
		private const ushort EventD3d9PresentStart = 1;

		/// <summary>DXGI_PRESENT_TEST：只检查交换链状态（是否还在全屏等），不出帧，PresentMon 同样不算。</summary>
		private const uint DxgiPresentTest = 1;

		private readonly string _name;

		private readonly IKernelEventSink _sink;

		/// <summary>订阅 Win32k 焦点事件（前台进程）。</summary>
		private readonly bool _focus;

		/// <summary>订阅 DXGI / D3D9 的 Present 事件（帧时间）。</summary>
		private readonly bool _presents;

		private readonly int _minimumBuffers;

		private readonly int _maximumBuffers;

		private readonly NativeMethods.EventRecordCallback _callback;

		private readonly object _lagSync = new object();

		private ulong _session;

		private ulong _trace = NativeMethods.INVALID_PROCESSTRACE_HANDLE;

		private IntPtr _logfile;

		private IntPtr _loggerName;

		private long _events;

		private double _lagSumMs;

		private long _lagCount;

		private double _lagMaxMs;

		/// <summary>当前与上一个统计窗口里采样到的最小投递延迟（只在 ETW 线程上读写）。</summary>
		private double _floorCurrentMs = double.MaxValue;

		private double _floorPreviousMs = double.MaxValue;

		private double _floorWindowStartMs = double.NegativeInfinity;

		static KernelTrace()
		{
			byte[] bytes = ThreadGuid.ToByteArray();
			GuidTail8 = BitConverter.ToUInt64(bytes, 4);
			GuidTail4 = BitConverter.ToUInt32(bytes, 12);
			bytes = Win32kGuid.ToByteArray();
			Win32kTail8 = BitConverter.ToUInt64(bytes, 4);
			Win32kTail4 = BitConverter.ToUInt32(bytes, 12);
			bytes = DxgiGuid.ToByteArray();
			DxgiTail8 = BitConverter.ToUInt64(bytes, 4);
			DxgiTail4 = BitConverter.ToUInt32(bytes, 12);
			bytes = D3d9Guid.ToByteArray();
			D3d9Tail8 = BitConverter.ToUInt64(bytes, 4);
			D3d9Tail4 = BitConverter.ToUInt32(bytes, 12);
		}

		/// <summary>focus：同时订阅 Win32k 焦点事件（前台进程）；presents：同时订阅 DXGI / D3D9 的 Present 事件（帧时间）。</summary>
		public KernelTrace(string name, IKernelEventSink sink, int cpuCount, bool focus, bool presents)
		{
			_name = name;
			_sink = sink;
			_focus = focus;
			_presents = presents;
			// 每个 CPU 一组缓冲区：刷新间隔内各 CPU 至少有 4 个可用，处理暂时落后时最多再扩到 4 倍
			_minimumBuffers = Math.Max(16, cpuCount * 4);
			_maximumBuffers = _minimumBuffers * 4;
			// 委托在会话期间必须保持存活
			_callback = OnEventRecord;
		}

		/// <summary>Win32k 焦点事件的订阅结果：-1 = 没有订阅，0 = 成功，其余为 EnableTraceEx2 的错误码。</summary>
		public int FocusError { get; private set; } = -1;

		/// <summary>Present 事件（DXGI 提供者；D3D9 订阅失败只记日志）的订阅结果：-1 = 没有订阅，0 = 成功，其余为 EnableTraceEx2 的错误码。</summary>
		public int PresentError { get; private set; } = -1;

		public string Describe()
		{
			return "系统记录器，实时，每 " + FlushMs + "ms 刷新，缓冲区 " + BufferKB + "KB × " + _minimumBuffers + "～" + _maximumBuffers +
				(FocusError == 0 ? "；Win32k 焦点事件" : FocusError > 0 ? "；Win32k 焦点事件订阅失败（" + FocusError + "）" : "") +
				(PresentError == 0 ? "；DXGI/D3D9 Present 事件" : PresentError > 0 ? "；Present 事件订阅失败（" + PresentError + "）" : "");
		}

		/// <summary>启动会话：同名会话（上次异常退出留下的）先停止；启用内核事件；打开实时消费者。</summary>
		public void Start()
		{
			IntPtr properties = Marshal.AllocHGlobal(PropertiesSize);
			try
			{
				WriteStartProperties(properties);
				int error = NativeMethods.StartTraceW(out _session, _name, properties);
				if (error == NativeMethods.ERROR_ALREADY_EXISTS)
				{
					ServiceLog.Warn("内核事件会话 " + _name + " 已存在（上次未正常停止），先停止再重建");
					Control(_name, NativeMethods.EVENT_TRACE_CONTROL_STOP);
					WriteStartProperties(properties);
					error = NativeMethods.StartTraceW(out _session, _name, properties);
				}
				if (error != 0)
				{
					throw new Win32Exception(error, "StartTrace 失败（" + error + "）");
				}
			}
			finally
			{
				Marshal.FreeHGlobal(properties);
			}
			try
			{
				ulong flags = NativeMethods.EVENT_TRACE_FLAG_PROCESS | NativeMethods.EVENT_TRACE_FLAG_THREAD | NativeMethods.EVENT_TRACE_FLAG_CSWITCH;
				int error = NativeMethods.TraceSetInformation(_session, NativeMethods.TraceSystemTraceEnableFlagsInfo, &flags, sizeof(ulong));
				if (error != 0)
				{
					throw new Win32Exception(error, "启用内核事件失败（" + error + "）");
				}
				OpenConsumer();
			}
			catch
			{
				Control(_name, NativeMethods.EVENT_TRACE_CONTROL_STOP);
				throw;
			}
			if (_focus)
			{
				// 订阅失败只是认不出前台进程，内核事件照常
				FocusError = EnableFocusEvents();
			}
			if (_presents)
			{
				// 订阅失败只是没有帧时间统计
				PresentError = EnablePresentEvents();
			}
		}

		/// <summary>
		/// 在本会话里启用一个清单提供者，按事件 ID 只收 ids 里的事件。EVENT_FILTER_EVENT_ID 按 ushort 排：
		/// 第一个是 FilterIn = 1 与 Reserved = 0 两个字节，第二个是 Count，之后是各事件 ID。返回 EnableTraceEx2 的错误码（0 = 成功）。
		/// </summary>
		private int EnableProvider(Guid provider, ulong keywords, params ushort[] ids)
		{
			ushort[] filter = new ushort[ids.Length + 2];
			filter[0] = 1;
			filter[1] = (ushort)ids.Length;
			Array.Copy(ids, 0, filter, 2, ids.Length);
			fixed (ushort* p = filter)
			{
				NativeMethods.EVENT_FILTER_DESCRIPTOR descriptor = new NativeMethods.EVENT_FILTER_DESCRIPTOR
				{
					Ptr = (ulong)p,
					Size = (uint)(filter.Length * sizeof(ushort)),
					Type = NativeMethods.EVENT_FILTER_TYPE_EVENT_ID
				};
				NativeMethods.ENABLE_TRACE_PARAMETERS parameters = new NativeMethods.ENABLE_TRACE_PARAMETERS
				{
					Version = NativeMethods.ENABLE_TRACE_PARAMETERS_VERSION_2,
					EnableFilterDesc = (IntPtr)(&descriptor),
					FilterDescCount = 1
				};
				return NativeMethods.EnableTraceEx2(_session, ref provider, NativeMethods.EVENT_CONTROL_CODE_ENABLE_PROVIDER,
					NativeMethods.TRACE_LEVEL_INFORMATION, keywords, 0, 0, ref parameters);
			}
		}

		/// <summary>启用 Win32k 提供者，只收 2/26/258，再请求一次状态。返回启用的错误码（0 = 成功）；请求状态失败只记日志。</summary>
		private int EnableFocusEvents()
		{
			int error = EnableProvider(Win32kGuid, FocusKeywords, EventFocusChange, EventFocusedProcessChange, EventFocusedProcessGained);
			if (error != 0)
			{
				return error;
			}
			Guid provider = Win32kGuid;
			int state = NativeMethods.EnableTraceEx2(_session, ref provider, NativeMethods.EVENT_CONTROL_CODE_CAPTURE_STATE,
				NativeMethods.TRACE_LEVEL_INFORMATION, FocusKeywords, 0, 0, IntPtr.Zero);
			if (state != 0)
			{
				ServiceLog.Warn("请求 Win32k 焦点状态失败（" + state + "）：服务启动前已在前台的程序要切换一次窗口才认得出");
			}
			return 0;
		}

		/// <summary>启用 DXGI（D3D10/11/12 的 Present）与 D3D9 提供者，只收 Present 开始的事件。返回 DXGI 的错误码；D3D9 订阅失败只记日志。</summary>
		private int EnablePresentEvents()
		{
			int error = EnableProvider(DxgiGuid, PresentKeywords, EventDxgiPresentStart, EventDxgiPresentMpoStart);
			if (error != 0)
			{
				return error;
			}
			int d3d9 = EnableProvider(D3d9Guid, PresentKeywords, EventD3d9PresentStart);
			if (d3d9 != 0)
			{
				ServiceLog.Warn("订阅 D3D9 Present 事件失败（" + d3d9 + "）：D3D9 游戏没有帧时间统计");
			}
			return 0;
		}

		private void WriteStartProperties(IntPtr properties)
		{
			Marshal.Copy(new byte[PropertiesSize], 0, properties, PropertiesSize);
			Marshal.WriteInt32(properties, NativeMethods.EtpWnodeBufferSize, PropertiesSize);
			Marshal.Copy(Guid.NewGuid().ToByteArray(), 0, properties + NativeMethods.EtpWnodeGuid, 16);
			// 时间戳用 QPC
			Marshal.WriteInt32(properties, NativeMethods.EtpWnodeClientContext, 1);
			Marshal.WriteInt32(properties, NativeMethods.EtpWnodeFlags, unchecked((int)NativeMethods.WNODE_FLAG_TRACED_GUID));
			Marshal.WriteInt32(properties, NativeMethods.EtpBufferSize, BufferKB);
			Marshal.WriteInt32(properties, NativeMethods.EtpMinimumBuffers, _minimumBuffers);
			Marshal.WriteInt32(properties, NativeMethods.EtpMaximumBuffers, _maximumBuffers);
			Marshal.WriteInt32(properties, NativeMethods.EtpLogFileMode, unchecked((int)(NativeMethods.EVENT_TRACE_REAL_TIME_MODE |
				NativeMethods.EVENT_TRACE_SYSTEM_LOGGER_MODE | NativeMethods.EVENT_TRACE_USE_MS_FLUSH_TIMER | NativeMethods.EVENT_TRACE_INDEPENDENT_SESSION_MODE)));
			Marshal.WriteInt32(properties, NativeMethods.EtpFlushTimer, FlushMs);
			Marshal.WriteInt32(properties, NativeMethods.EtpLoggerNameOffset, NativeMethods.EtpSize);
			Marshal.WriteInt32(properties, NativeMethods.EtpLogFileNameOffset, 0);
			char[] name = _name.ToCharArray();
			Marshal.Copy(name, 0, properties + NativeMethods.EtpSize, Math.Min(name.Length, MaxNameChars - 1));
		}

		/// <summary>按名称控制会话（停止/查询），返回 Win32 错误码；查询时 properties 不为 null 则读出各计数。</summary>
		private static int Control(string name, uint code, Action<IntPtr> read = null)
		{
			IntPtr properties = Marshal.AllocHGlobal(PropertiesSize);
			try
			{
				Marshal.Copy(new byte[PropertiesSize], 0, properties, PropertiesSize);
				Marshal.WriteInt32(properties, NativeMethods.EtpWnodeBufferSize, PropertiesSize);
				Marshal.WriteInt32(properties, NativeMethods.EtpLoggerNameOffset, NativeMethods.EtpSize);
				Marshal.WriteInt32(properties, NativeMethods.EtpLogFileNameOffset, NativeMethods.EtpSize + MaxNameChars * 2);
				int error = NativeMethods.ControlTraceW(0, name, properties, code);
				if (error == 0 && read != null)
				{
					read(properties);
				}
				return error;
			}
			finally
			{
				Marshal.FreeHGlobal(properties);
			}
		}

		private void OpenConsumer()
		{
			_loggerName = Marshal.StringToHGlobalUni(_name);
			_logfile = Marshal.AllocHGlobal(NativeMethods.LogfileSize);
			Marshal.Copy(new byte[NativeMethods.LogfileSize], 0, _logfile, NativeMethods.LogfileSize);
			Marshal.WriteIntPtr(_logfile, NativeMethods.LogfileLoggerName, _loggerName);
			Marshal.WriteInt32(_logfile, NativeMethods.LogfileProcessTraceMode, unchecked((int)(NativeMethods.PROCESS_TRACE_MODE_REAL_TIME |
				NativeMethods.PROCESS_TRACE_MODE_EVENT_RECORD | NativeMethods.PROCESS_TRACE_MODE_RAW_TIMESTAMP)));
			Marshal.WriteIntPtr(_logfile, NativeMethods.LogfileEventRecordCallback, Marshal.GetFunctionPointerForDelegate(_callback));
			_trace = NativeMethods.OpenTraceW(_logfile);
			if (_trace == NativeMethods.INVALID_PROCESSTRACE_HANDLE)
			{
				int error = Marshal.GetLastWin32Error();
				throw new Win32Exception(error, "OpenTrace 失败（" + error + "）");
			}
		}

		/// <summary>在当前线程上处理事件，直到会话停止（RequestStop 或被外部停止）；返回 ProcessTrace 的结果。</summary>
		public int Process()
		{
			return NativeMethods.ProcessTrace(new[] { _trace }, 1, IntPtr.Zero, IntPtr.Zero);
		}

		/// <summary>停止会话（可在任意线程调用）：正在进行的 Process 随之返回。</summary>
		public void RequestStop()
		{
			Control(_name, NativeMethods.EVENT_TRACE_CONTROL_STOP);
		}

		/// <summary>关闭消费者句柄并释放非托管内存（Process 返回后在同一线程调用）。</summary>
		public void Close()
		{
			if (_trace != NativeMethods.INVALID_PROCESSTRACE_HANDLE)
			{
				NativeMethods.CloseTrace(_trace);
				_trace = NativeMethods.INVALID_PROCESSTRACE_HANDLE;
			}
			if (_logfile != IntPtr.Zero)
			{
				Marshal.FreeHGlobal(_logfile);
				_logfile = IntPtr.Zero;
			}
			if (_loggerName != IntPtr.Zero)
			{
				Marshal.FreeHGlobal(_loggerName);
				_loggerName = IntPtr.Zero;
			}
		}

		/// <summary>会话丢失的事件数与实时缓冲区数（ControlTrace 查询）；查询失败返回 -1。</summary>
		public long QueryLost()
		{
			long lost = -1;
			Control(_name, NativeMethods.EVENT_TRACE_CONTROL_QUERY, p =>
			{
				lost = (uint)Marshal.ReadInt32(p, NativeMethods.EtpEventsLost) + (long)(uint)Marshal.ReadInt32(p, NativeMethods.EtpRealTimeBuffersLost);
			});
			return lost;
		}

		/// <summary>取出并清零上次以来的投递延迟（事件时间到处理时刻）：平均与最大（毫秒）。</summary>
		public void TakeLag(out double averageMs, out double maxMs, out long samples)
		{
			lock (_lagSync)
			{
				samples = _lagCount;
				averageMs = _lagCount > 0 ? _lagSumMs / _lagCount : 0.0;
				maxMs = _lagMaxMs;
				_lagSumMs = 0.0;
				_lagCount = 0;
				_lagMaxMs = 0.0;
			}
		}

		private void OnEventRecord(IntPtr record)
		{
			try
			{
				Dispatch((byte*)record);
			}
			catch (Exception ex)
			{
				_sink.OnHandlerError(ex);
			}
		}

		private void Dispatch(byte* r)
		{
			uint data1 = *(uint*)(r + NativeMethods.ErProviderId);
			if (data1 != ThreadData1 && data1 != ProcessData1)
			{
				ulong tail8 = *(ulong*)(r + NativeMethods.ErProviderId + 4);
				uint tail4 = *(uint*)(r + NativeMethods.ErProviderId + 12);
				if (data1 == Win32kData1 && tail8 == Win32kTail8 && tail4 == Win32kTail4)
				{
					DeliverFocus(r);
				}
				else if (data1 == DxgiData1 && tail8 == DxgiTail8 && tail4 == DxgiTail4)
				{
					DeliverPresent(r, true);
				}
				else if (data1 == D3d9Data1 && tail8 == D3d9Tail8 && tail4 == D3d9Tail4)
				{
					DeliverPresent(r, false);
				}
				return;
			}
			if (*(ulong*)(r + NativeMethods.ErProviderId + 4) != GuidTail8 || *(uint*)(r + NativeMethods.ErProviderId + 12) != GuidTail4)
			{
				return;
			}
			ushort flags = *(ushort*)(r + NativeMethods.ErFlags);
			double t = EventClock.ToMs(*(long*)(r + NativeMethods.ErTimeStamp));
			byte* data = *(byte**)(r + NativeMethods.ErUserData);
			if (data != null)
			{
				Deliver(r, data1 == ThreadData1, flags, t, data);
			}
			// 采样放在处理完本事件之后：判断已追上时，决策层看到的状态包含这个事件
			if ((++_events & LagSampleMask) == 0 && SampleLag(t))
			{
				_sink.OnCaughtUp(t);
			}
		}

		/// <summary>按事件类与操作码解析负载并交给接收方。</summary>
		private void Deliver(byte* r, bool thread, ushort flags, double t, byte* data)
		{
			int cpu = (flags & NativeMethods.EVENT_HEADER_FLAG_PROCESSOR_INDEX) != 0 ? *(ushort*)(r + NativeMethods.ErProcessorIndex) : r[NativeMethods.ErProcessorIndex];
			byte opcode = r[NativeMethods.ErOpcode];
			byte version = r[NativeMethods.ErVersion];
			int length = *(ushort*)(r + NativeMethods.ErUserDataLength);
			if (thread)
			{
				switch (opcode)
				{
				case OpcodeCSwitch:
					// NewThreadId(+0) OldThreadId(+4) NewThreadPriority(+8) OldThreadState(+14)
					if (length >= 24)
					{
						_sink.OnCSwitch(cpu, t, *(int*)(data + 4), data[14], *(int*)data, data[8]);
					}
					return;
				case OpcodeStart:
				case OpcodeDCStart:
					// 版本 1 起：ProcessId(+0) TThreadId(+4)
					if (version >= 1 && length >= 8)
					{
						_sink.OnThreadStart(t, *(int*)(data + 4), *(int*)data);
					}
					return;
				case OpcodeEnd:
					if (version >= 1 && length >= 8)
					{
						_sink.OnThreadStop(*(int*)(data + 4));
					}
					return;
				}
				return;
			}
			int pointer = (flags & NativeMethods.EVENT_HEADER_FLAG_32_BIT_HEADER) != 0 ? 4 : 8;
			switch (opcode)
			{
			case OpcodeStart:
			case OpcodeDCStart:
				ParseProcessStart(data, length, version, pointer);
				return;
			case OpcodeEnd:
				// UniqueProcessKey(指针) ProcessId
				if (version >= 1 && length >= pointer + 4)
				{
					_sink.OnProcessStop(*(int*)(data + pointer));
				}
				return;
			}
		}

		/// <summary>
		/// Win32k 焦点事件（各版本新字段加在末尾，只读前面的字段）：26 FocusedProcessChange(SessionId, OldProcessId, NewProcessId)、
		/// 258 FocusedProcessChangeGained(SessionId, NewProcessId, …)、2 FocusChange(OldThreadId, NewThreadId)。
		/// </summary>
		private void DeliverFocus(byte* r)
		{
			byte* data = *(byte**)(r + NativeMethods.ErUserData);
			if (data == null)
			{
				return;
			}
			int length = *(ushort*)(r + NativeMethods.ErUserDataLength);
			switch (*(ushort*)(r + NativeMethods.ErEventId))
			{
			case EventFocusedProcessChange:
				if (length >= 12)
				{
					_sink.OnFocusedProcess(*(int*)(data + 8));
				}
				return;
			case EventFocusedProcessGained:
				if (length >= 8)
				{
					_sink.OnFocusedProcess(*(int*)(data + 4));
				}
				return;
			case EventFocusChange:
				if (length >= 8)
				{
					_sink.OnFocusThread(*(int*)(data + 4));
				}
				return;
			}
		}

		/// <summary>
		/// Present 开始的事件：DXGI 42/55（pIDXGISwapChain, Flags, SyncInterval）、D3D9 1（pSwapchain, Flags）。交换链地址按事件头的位数取 4 或 8 字节
		/// （32 位进程的事件带 EVENT_HEADER_FLAG_32_BIT_HEADER）；调用的进程与线程在事件头里。
		/// </summary>
		private void DeliverPresent(byte* r, bool dxgi)
		{
			ushort id = *(ushort*)(r + NativeMethods.ErEventId);
			if (dxgi ? id != EventDxgiPresentStart && id != EventDxgiPresentMpoStart : id != EventD3d9PresentStart)
			{
				return;
			}
			byte* data = *(byte**)(r + NativeMethods.ErUserData);
			if (data == null)
			{
				return;
			}
			int pointer = (*(ushort*)(r + NativeMethods.ErFlags) & NativeMethods.EVENT_HEADER_FLAG_32_BIT_HEADER) != 0 ? 4 : 8;
			if (*(ushort*)(r + NativeMethods.ErUserDataLength) < pointer + 4)
			{
				return;
			}
			ulong swapChain = pointer == 8 ? *(ulong*)data : *(uint*)data;
			bool test = dxgi && (*(uint*)(data + pointer) & DxgiPresentTest) != 0;
			_sink.OnPresent(EventClock.ToMs(*(long*)(r + NativeMethods.ErTimeStamp)), *(int*)(r + NativeMethods.ErProcessId), *(int*)(r + NativeMethods.ErThreadId), swapChain, test);
		}

		/// <summary>
		/// 进程开始/枚举（Process_V3/V4）：UniqueProcessKey(指针) ProcessId ParentId SessionId ExitStatus DirectoryTableBase(指针) [Flags(V4)] UserSID ImageFileName(ANSI) …
		/// UserSID 为空时占 4 字节，否则是 TOKEN_USER（两个指针大小）+ SID（8 + 4 × 子授权数），与 TraceEvent 的 SkipSID 相同。
		/// </summary>
		private void ParseProcessStart(byte* data, int length, int version, int pointer)
		{
			if (version < 1 || length < pointer + 12)
			{
				return;
			}
			int extra = pointer - 4;
			int pid = *(int*)(data + pointer);
			int session = *(int*)(data + pointer + 8);
			int sid = version >= 4 ? 28 + 2 * extra : (version >= 3 ? 24 + 2 * extra : 20 + extra);
			string image = null;
			if (sid + 4 <= length)
			{
				int name;
				if (*(int*)(data + sid) == 0)
				{
					name = sid + 4;
				}
				else
				{
					int token = 8 + 2 * extra;
					name = sid + token + 1 < length ? sid + token + 8 + 4 * data[sid + token + 1] : length;
				}
				int end = name;
				bool ascii = true;
				while (end < length && data[end] != 0)
				{
					ascii &= data[end] < 0x80;
					end++;
				}
				if (end > name)
				{
					// 这个字段是 8 位字符串，非英文的进程名按 UTF-8 解出来是乱码（实测），exclude/alwaysBig 也就配不上：
					// 这类进程改取映像路径的 Unicode 文件名（每个进程一次）；进程已退出等取不到时仍用这里的字节
					image = (ascii ? null : UnicodeImageName(pid)) ?? new string((sbyte*)data, name, end - name, Encoding.UTF8);
				}
			}
			_sink.OnProcessStart(pid, image, session);
		}

		/// <summary>进程映像的 Unicode 文件名（QueryFullProcessImageNameW 的路径去掉目录），取不到时为 null。</summary>
		private static string UnicodeImageName(int pid)
		{
			IntPtr process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
			if (process == IntPtr.Zero)
			{
				return null;
			}
			try
			{
				char[] buffer = new char[32768];
				uint size = (uint)buffer.Length;
				if (!NativeMethods.QueryFullProcessImageName(process, 0, buffer, ref size))
				{
					return null;
				}
				string path = new string(buffer, 0, (int)size);
				return path.Substring(path.LastIndexOf('\\') + 1);
			}
			finally
			{
				NativeMethods.CloseHandle(process);
			}
		}

		/// <summary>记一次投递延迟（状态文件用），并返回是否已处理到这一批事件的末尾附近（延迟不超过近期最小值加 CaughtUpMarginMs）。</summary>
		private bool SampleLag(double eventMs)
		{
			double lag = EventClock.NowMs - eventMs;
			if (lag < 0.0)
			{
				lag = 0.0;
			}
			lock (_lagSync)
			{
				_lagSumMs += lag;
				_lagCount++;
				if (lag > _lagMaxMs)
				{
					_lagMaxMs = lag;
				}
			}
			if (eventMs - _floorWindowStartMs >= FloorWindowMs)
			{
				_floorPreviousMs = _floorCurrentMs;
				_floorCurrentMs = double.MaxValue;
				_floorWindowStartMs = eventMs;
			}
			if (lag < _floorCurrentMs)
			{
				_floorCurrentMs = lag;
			}
			return lag <= Math.Min(_floorCurrentMs, _floorPreviousMs) + CaughtUpMarginMs;
		}
	}
}
