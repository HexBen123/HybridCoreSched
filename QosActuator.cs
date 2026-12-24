using System.Runtime.InteropServices;

namespace HybridCoreSched
{
	/// <summary>
	/// 线程 QoS（SetThreadInformation(ThreadPowerThrottling)）。动态决策层改用 CPU Set 放置线程（见 PlacementActuator），
	/// 不再修改其它进程线程的 QoS；这里只保留服务自身 ETW 处理线程的 HighQoS 设置。
	/// </summary>
	internal static class QosActuator
	{
		private static readonly uint StateSize = (uint)Marshal.SizeOf(typeof(NativeMethods.POWER_THROTTLING_STATE));

		/// <summary>把当前线程设为 HighQoS（ETW 处理线程使用，避免被当作后台线程降频或压到小核）。</summary>
		public static bool SetCurrentThreadHighQos()
		{
			NativeMethods.POWER_THROTTLING_STATE state = new NativeMethods.POWER_THROTTLING_STATE
			{
				Version = NativeMethods.POWER_THROTTLING_CURRENT_VERSION,
				ControlMask = NativeMethods.POWER_THROTTLING_EXECUTION_SPEED,
				StateMask = 0
			};
			return NativeMethods.SetThreadInformation(NativeMethods.GetCurrentThread(), NativeMethods.ThreadPowerThrottling, ref state, StateSize);
		}
	}
}
