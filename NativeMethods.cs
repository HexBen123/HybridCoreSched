using System;
using System.Runtime.InteropServices;

namespace HybridCoreSched
{
	/// <summary>
	/// 所有 Win32 P/Invoke 声明集中在这里。结构体偏移均按 x64 布局。
	/// </summary>
	internal static class NativeMethods
	{
		// ───────────────────────── 线程 / 进程 QoS ─────────────────────────

		public const int ThreadPowerThrottling = 3;
		public const uint POWER_THROTTLING_CURRENT_VERSION = 1;
		public const uint POWER_THROTTLING_EXECUTION_SPEED = 0x1;

		[StructLayout(LayoutKind.Sequential)]
		public struct POWER_THROTTLING_STATE
		{
			public uint Version;
			public uint ControlMask;
			public uint StateMask;
		}

		[DllImport("kernel32.dll", SetLastError = true)]
		public static extern IntPtr OpenThread(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwThreadId);

		[DllImport("kernel32.dll", SetLastError = true)]
		public static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool CloseHandle(IntPtr hObject);

		/// <summary>进程映像的完整路径（dwFlags = 0：Win32 路径格式），需要 PROCESS_QUERY_LIMITED_INFORMATION；size 传入缓冲区字符数，返回写入的字符数（不含结尾的 0）。</summary>
		[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool SetThreadInformation(IntPtr hThread, int threadInformationClass, ref POWER_THROTTLING_STATE threadInformation, uint threadInformationSize);

		[DllImport("kernel32.dll")]
		public static extern IntPtr GetCurrentThread();

		[DllImport("kernel32.dll")]
		public static extern uint GetCurrentThreadId();

		// ───────────────────────── 线程基础优先级（关键线程用不用 E 核） ─────────────────────────

		/// <summary>GetThreadPriority 失败时的返回值。</summary>
		public const int THREAD_PRIORITY_ERROR_RETURN = int.MaxValue;

		public const int THREAD_PRIORITY_IDLE = -15;
		public const int THREAD_PRIORITY_TIME_CRITICAL = 15;

		public const uint IDLE_PRIORITY_CLASS = 0x40;
		public const uint BELOW_NORMAL_PRIORITY_CLASS = 0x4000;
		public const uint NORMAL_PRIORITY_CLASS = 0x20;
		public const uint ABOVE_NORMAL_PRIORITY_CLASS = 0x8000;
		public const uint HIGH_PRIORITY_CLASS = 0x80;
		public const uint REALTIME_PRIORITY_CLASS = 0x100;

		/// <summary>线程相对优先级（-2..2，或 THREAD_PRIORITY_IDLE / TIME_CRITICAL），与进程优先级类一起决定基础优先级。需要 THREAD_QUERY_LIMITED_INFORMATION。</summary>
		[DllImport("kernel32.dll", SetLastError = true)]
		public static extern int GetThreadPriority(IntPtr hThread);

		/// <summary>进程优先级类，失败返回 0。需要 PROCESS_QUERY_LIMITED_INFORMATION。</summary>
		[DllImport("kernel32.dll", SetLastError = true)]
		public static extern uint GetPriorityClass(IntPtr hProcess);

		/// <summary>线程创建时间等（FILETIME，100ns，UTC）。需要 THREAD_QUERY_LIMITED_INFORMATION。</summary>
		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool GetThreadTimes(IntPtr hThread, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

		/// <summary>开机以来的毫秒数（含睡眠时间）：判断上次运行是不是在本次开机之后。</summary>
		[DllImport("kernel32.dll")]
		public static extern ulong GetTickCount64();

		// ───────────────────────── CPU Set（线程放置） ─────────────────────────

		public const uint THREAD_SET_INFORMATION = 0x0020;
		public const uint THREAD_SET_LIMITED_INFORMATION = 0x0400;
		public const uint THREAD_QUERY_LIMITED_INFORMATION = 0x0800;
		public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

		[StructLayout(LayoutKind.Sequential)]
		public struct PROCESSOR_NUMBER
		{
			public ushort Group;
			public byte Number;
			public byte Reserved;
		}

		/// <summary>理想处理器：调度器在它空闲时优先在它上面运行线程（软偏好，不限制可运行的处理器）。需要 THREAD_SET_INFORMATION。</summary>
		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool SetThreadIdealProcessorEx(IntPtr thread, ref PROCESSOR_NUMBER idealProcessor, out PROCESSOR_NUMBER previousIdealProcessor);

		/// <summary>读线程现在的理想处理器。需要 THREAD_QUERY_LIMITED_INFORMATION。</summary>
		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool GetThreadIdealProcessorEx(IntPtr thread, out PROCESSOR_NUMBER idealProcessor);

		/// <summary>OpenThread/OpenProcess 对已退出的线程或进程 ID 返回该错误。</summary>
		public const int ERROR_INVALID_PARAMETER = 87;

		/// <summary>受保护进程（PPL 等）的线程无法以设置权限打开。</summary>
		public const int ERROR_ACCESS_DENIED = 5;

		/// <summary>CpuSetIds 为 null 且数量为 0 时清除线程的 CPU Set 选择，回到进程默认。</summary>
		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool SetThreadSelectedCpuSets(IntPtr thread, uint[] cpuSetIds, uint cpuSetIdCount);

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool GetThreadSelectedCpuSets(IntPtr thread, [Out] uint[] cpuSetIds, uint cpuSetIdCount, out uint requiredIdCount);

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool GetProcessDefaultCpuSets(IntPtr process, [Out] uint[] cpuSetIds, uint cpuSetIdCount, out uint requiredIdCount);

		/// <summary>进程默认 CPU Set：之后创建、没有自己设 CPU Set 的线程都用它（本服务自己的线程只用小核）。</summary>
		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool SetProcessDefaultCpuSets(IntPtr process, uint[] cpuSetIds, uint cpuSetIdCount);

		// ───────────────────────── 处理器拓扑 ─────────────────────────

		public const int RelationProcessorCore = 0;
		public const int RelationCache = 2;
		public const int RelationAll = 0xFFFF;
		public const int ERROR_INSUFFICIENT_BUFFER = 122;
		public const int CacheUnified = 0;
		public const int CacheData = 2;

		// SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX：Relationship(+0) Size(+4) 联合体(+8)
		// PROCESSOR_RELATIONSHIP：Flags(+8) EfficiencyClass(+9) GroupCount(+30) GroupMask[](+32，每项 16 字节)
		// CACHE_RELATIONSHIP：Level(+8) Associativity(+9) LineSize(+10) CacheSize(+12) Type(+16) GroupCount(+38，旧系统为 0 视作 1) GroupMask[](+40)
		// GROUP_AFFINITY：Mask(+0，8 字节) Group(+8，WORD)
		public const int SlpiProcGroupCountOffset = 30;
		public const int SlpiProcGroupMaskOffset = 32;
		public const int SlpiCacheLevelOffset = 8;
		public const int SlpiCacheSizeOffset = 12;
		public const int SlpiCacheTypeOffset = 16;
		public const int SlpiCacheGroupCountOffset = 38;
		public const int SlpiCacheGroupMaskOffset = 40;
		public const int GroupAffinitySize = 16;

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);

		// SYSTEM_CPU_SET_INFORMATION：Size(+0) Type(+4) Id(+8) Group(+12) LogicalProcessorIndex(+14) CoreIndex(+15)
		// LastLevelCacheIndex(+16) NumaNodeIndex(+17) EfficiencyClass(+18) AllFlags(+19，bit0=Parked) SchedulingClass(+20) AllocationTag(+24)
		public const int CpuSetIdOffset = 8;
		public const int CpuSetGroupOffset = 12;
		public const int CpuSetLpIndexOffset = 14;
		public const int CpuSetLlcIndexOffset = 16;
		public const int CpuSetEfficiencyClassOffset = 18;
		public const int CpuSetFlagsOffset = 19;
		public const byte CpuSetFlagParked = 0x1;

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool GetSystemCpuSetInformation(IntPtr information, uint bufferLength, out uint returnedLength, IntPtr process, uint flags);

		[DllImport("kernel32.dll")]
		public static extern ushort GetActiveProcessorGroupCount();

		[DllImport("kernel32.dll")]
		public static extern uint GetActiveProcessorCount(ushort groupNumber);

		// CallNtPowerInformation(ProcessorInformation)：每个逻辑处理器一个 PROCESSOR_POWER_INFORMATION（6 个 ULONG）
		public const int ProcessorInformation = 11;
		public const int ProcessorPowerInformationSize = 24;
		public const int ProcessorPowerInformationMaxMhzOffset = 4;

		[DllImport("powrprof.dll")]
		public static extern uint CallNtPowerInformation(int informationLevel, IntPtr inputBuffer, uint inputBufferLength, IntPtr outputBuffer, uint outputBufferLength);

		// ───────────────────────── 电源状态 / 有效电源模式 ─────────────────────────

		[StructLayout(LayoutKind.Sequential)]
		public struct SYSTEM_POWER_STATUS
		{
			public byte ACLineStatus;
			public byte BatteryFlag;
			public byte BatteryLifePercent;
			public byte SystemStatusFlag;
			public uint BatteryLifeTime;
			public uint BatteryFullLifeTime;
		}

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS systemPowerStatus);

		public const uint EFFECTIVE_POWER_MODE_V1 = 1;
		public const uint EFFECTIVE_POWER_MODE_V2 = 2;

		[UnmanagedFunctionPointer(CallingConvention.Winapi)]
		public delegate void EffectivePowerModeCallback(int mode, IntPtr context);

		[DllImport("powrprof.dll")]
		public static extern int PowerRegisterForEffectivePowerModeNotifications(uint version, EffectivePowerModeCallback callback, IntPtr context, out IntPtr registrationHandle);

		[DllImport("powrprof.dll")]
		public static extern int PowerUnregisterFromEffectivePowerModeNotifications(IntPtr registrationHandle);

		// ───────────────────────── 电源计划（只读：电源设置核对） ─────────────────────────

		[DllImport("powrprof.dll")]
		public static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

		[DllImport("powrprof.dll")]
		public static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupOfPowerSettingsGuid, IntPtr powerSettingGuid, IntPtr buffer, ref uint bufferSize);

		/// <summary>当前生效的电源模式覆盖方案（overlay）；平衡模式下为全零 GUID。powrprof 导出但未写入 SDK 文档，旧系统可能不存在。</summary>
		[DllImport("powrprof.dll")]
		public static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

		[DllImport("powrprof.dll")]
		public static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out uint acValueIndex);

		[DllImport("powrprof.dll")]
		public static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out uint dcValueIndex);

		[DllImport("kernel32.dll")]
		public static extern IntPtr LocalFree(IntPtr hMem);

		// ───────────────────────── PDH 性能计数器 ─────────────────────────

		public const uint PDH_FMT_DOUBLE = 0x00000200;
		public const uint PDH_FMT_NOCAP100 = 0x00008000;
		public const uint PDH_MORE_DATA = 0x800007D2;
		public const uint PDH_CSTATUS_VALID_DATA = 0x0;
		public const uint PDH_CSTATUS_NEW_DATA = 0x1;

		// PDH_FMT_COUNTERVALUE_ITEM_W（x64）：szName(+0，指针) CStatus(+8) doubleValue(+16)，共 24 字节
		public const int PdhItemSize = 24;
		public const int PdhItemStatusOffset = 8;
		public const int PdhItemValueOffset = 16;

		[DllImport("pdh.dll", CharSet = CharSet.Unicode)]
		public static extern uint PdhOpenQueryW(string dataSource, IntPtr userData, out IntPtr query);

		[DllImport("pdh.dll", CharSet = CharSet.Unicode)]
		public static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

		[DllImport("pdh.dll")]
		public static extern uint PdhCollectQueryData(IntPtr query);

		[DllImport("pdh.dll", CharSet = CharSet.Unicode)]
		public static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr itemBuffer);

		[DllImport("pdh.dll")]
		public static extern uint PdhCloseQuery(IntPtr query);

		// ───────────────────────── 各逻辑处理器的中断与 DPC 时间 ─────────────────────────

		public const int SystemProcessorPerformanceInformation = 8;

		/// <summary>SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION（x64，48 字节）：开机以来的累计时间（100ns），KernelTime 里含空闲、DPC 与中断。</summary>
		[StructLayout(LayoutKind.Sequential)]
		public struct SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
		{
			public long IdleTime;
			public long KernelTime;
			public long UserTime;
			public long DpcTime;
			public long InterruptTime;
			public uint InterruptCount;
		}

		/// <summary>processorGroup 是要查询的处理器组（输入长度 2 字节），返回 NTSTATUS（0 为成功）。</summary>
		[DllImport("ntdll.dll")]
		public static extern int NtQuerySystemInformationEx(int systemInformationClass, ref ushort processorGroup, uint processorGroupLength,
			[Out] SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[] systemInformation, uint systemInformationLength, out uint returnLength);

		// ───────────────────────── ETW 内核事件会话 ─────────────────────────

		public const int ERROR_ALREADY_EXISTS = 183;

		public const uint WNODE_FLAG_TRACED_GUID = 0x00020000;

		/// <summary>FlushTimer 以毫秒计（evntrace/ntwmi.h，Windows 7 起内核识别）；不设时实时会话最快每秒刷新一次。</summary>
		public const uint EVENT_TRACE_USE_MS_FLUSH_TIMER = 0x00000010;
		public const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
		public const uint EVENT_TRACE_SYSTEM_LOGGER_MODE = 0x02000000;
		public const uint EVENT_TRACE_INDEPENDENT_SESSION_MODE = 0x08000000;

		public const uint EVENT_TRACE_CONTROL_QUERY = 0;
		public const uint EVENT_TRACE_CONTROL_STOP = 1;

		public const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
		public const uint PROCESS_TRACE_MODE_RAW_TIMESTAMP = 0x00001000;
		public const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;

		public const ulong INVALID_PROCESSTRACE_HANDLE = ulong.MaxValue;

		// 系统记录器的内核事件组（EnableFlags）
		public const ulong EVENT_TRACE_FLAG_PROCESS = 0x00000001;
		public const ulong EVENT_TRACE_FLAG_THREAD = 0x00000002;
		public const ulong EVENT_TRACE_FLAG_CSWITCH = 0x00000010;

		// TRACE_INFO_CLASS
		public const int TraceSystemTraceEnableFlagsInfo = 4;

		// EVENT_TRACE_PROPERTIES（x64，120 字节）：WNODE_HEADER(+0，48 字节) 之后依次为各 ULONG 字段，LoggerThreadId 为指针
		public const int EtpSize = 120;
		public const int EtpWnodeBufferSize = 0;
		public const int EtpWnodeGuid = 24;
		public const int EtpWnodeClientContext = 40;
		public const int EtpWnodeFlags = 44;
		public const int EtpBufferSize = 48;
		public const int EtpMinimumBuffers = 52;
		public const int EtpMaximumBuffers = 56;
		public const int EtpLogFileMode = 64;
		public const int EtpFlushTimer = 68;
		public const int EtpEventsLost = 88;
		public const int EtpRealTimeBuffersLost = 100;
		public const int EtpLogFileNameOffset = 112;
		public const int EtpLoggerNameOffset = 116;

		// EVENT_TRACE_LOGFILEW（x64，448 字节）：CurrentEvent(+32，88 字节) LogfileHeader(+120，280 字节) 之后为回调与上下文
		public const int LogfileSize = 448;
		public const int LogfileLoggerName = 8;
		public const int LogfileProcessTraceMode = 28;
		public const int LogfileEventRecordCallback = 424;

		// EVENT_RECORD（x64）：EVENT_HEADER(+0，80 字节) BufferContext(+80) ExtendedDataCount(+84) UserDataLength(+86) ExtendedData(+88) UserData(+96)
		// EVENT_HEADER：Size(+0) HeaderType(+2) Flags(+4) EventProperty(+6) ThreadId(+8) ProcessId(+12) TimeStamp(+16) ProviderId(+24)
		// EVENT_HEADER 里的 EVENT_DESCRIPTOR(+40)：Id(+40) Version(+42) Channel(+43) Level(+44) Opcode(+45) Task(+46) Keyword(+48)
		public const int ErFlags = 4;
		public const int ErThreadId = 8;
		public const int ErProcessId = 12;
		public const int ErTimeStamp = 16;
		public const int ErProviderId = 24;
		public const int ErEventId = 40;
		public const int ErVersion = 42;
		public const int ErOpcode = 45;
		public const int ErProcessorIndex = 80;
		public const int ErUserDataLength = 86;
		public const int ErUserData = 96;

		public const ushort EVENT_HEADER_FLAG_32_BIT_HEADER = 0x0020;
		public const ushort EVENT_HEADER_FLAG_PROCESSOR_INDEX = 0x0200;

		[UnmanagedFunctionPointer(CallingConvention.Winapi)]
		public delegate void EventRecordCallback(IntPtr eventRecord);

		[DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
		public static extern int StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

		[DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
		public static extern int ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

		[DllImport("advapi32.dll")]
		public static extern unsafe int TraceSetInformation(ulong sessionHandle, int informationClass, void* traceInformation, int informationLength);

		// 系统记录器会话里再启用普通（清单）提供者：EnableTraceEx2，按事件 ID 过滤（Windows 8.1 起）
		public const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
		public const uint EVENT_CONTROL_CODE_CAPTURE_STATE = 2;
		public const byte TRACE_LEVEL_INFORMATION = 4;
		public const uint ENABLE_TRACE_PARAMETERS_VERSION_2 = 2;
		public const uint EVENT_FILTER_TYPE_EVENT_ID = 0x80000200;

		/// <summary>EVENT_FILTER_DESCRIPTOR：Ptr(+0) Size(+8) Type(+12)，16 字节。</summary>
		[StructLayout(LayoutKind.Sequential)]
		public struct EVENT_FILTER_DESCRIPTOR
		{
			public ulong Ptr;
			public uint Size;
			public uint Type;
		}

		/// <summary>ENABLE_TRACE_PARAMETERS（x64，48 字节）：Version(+0) EnableProperty(+4) ControlFlags(+8) SourceId(+12) EnableFilterDesc(+32) FilterDescCount(+40)。</summary>
		[StructLayout(LayoutKind.Sequential)]
		public struct ENABLE_TRACE_PARAMETERS
		{
			public uint Version;
			public uint EnableProperty;
			public uint ControlFlags;
			public Guid SourceId;
			public IntPtr EnableFilterDesc;
			public uint FilterDescCount;
		}

		[DllImport("advapi32.dll")]
		public static extern int EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level, ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, ref ENABLE_TRACE_PARAMETERS enableParameters);

		[DllImport("advapi32.dll")]
		public static extern int EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level, ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

		[DllImport("advapi32.dll", SetLastError = true)]
		public static extern ulong OpenTraceW(IntPtr logfile);

		[DllImport("advapi32.dll")]
		public static extern int ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

		[DllImport("advapi32.dll")]
		public static extern int CloseTrace(ulong traceHandle);

		[DllImport("kernel32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool QueryPerformanceCounter(out long performanceCount);

		[DllImport("kernel32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool QueryPerformanceFrequency(out long frequency);

		// ───────────────────────── 本服务的 CPU 开销（按周期计，与任务管理器一致） ─────────────────────────

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool QueryProcessCycleTime(IntPtr processHandle, out ulong cycleTime);

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool QueryThreadCycleTime(IntPtr threadHandle, out ulong cycleTime);

		[DllImport("kernel32.dll")]
		public static extern IntPtr GetCurrentProcess();
	}
}
