using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace HybridCoreSched
{
	/// <summary>EFFECTIVE_POWER_MODE（powersetting.h），EnergySaver* 是同值别名。</summary>
	internal enum EffectivePowerMode
	{
		Unknown = -1,
		BatterySaver = 0,
		BetterBattery = 1,
		Balanced = 2,
		HighPerformance = 3,
		MaxPerformance = 4,
		GameMode = 5,
		MixedReality = 6
	}

	/// <summary>
	/// 有效电源模式（PowerRegisterForEffectivePowerModeNotifications，注册时立即回调一次当前值）
	/// 与交直流状态（服务的 PBT_APMPOWERSTATUSCHANGE 触发 GetSystemPowerStatus）。
	/// </summary>
	internal sealed class PowerModeMonitor : IDisposable
	{
		private readonly NativeMethods.EffectivePowerModeCallback _callback;

		private IntPtr _registration;

		private int _mode = (int)EffectivePowerMode.Unknown;

		private int _onAc = 1;

		private int _batterySaver;

		public PowerModeMonitor()
		{
			// 委托必须在注册期间保持存活
			_callback = OnEffectivePowerMode;
		}

		public event Action Changed;

		public uint RegisteredVersion { get; private set; }

		public EffectivePowerMode Mode
		{
			get { return (EffectivePowerMode)Volatile.Read(ref _mode); }
		}

		public bool OnAc
		{
			get { return Volatile.Read(ref _onAc) != 0; }
		}

		public bool BatterySaver
		{
			get { return Volatile.Read(ref _batterySaver) != 0; }
		}

		public SchedMode SchedulingMode
		{
			get { return ToSchedMode(Mode, BatterySaver); }
		}

		public void Start()
		{
			RefreshPowerStatus();
			int hr = NativeMethods.PowerRegisterForEffectivePowerModeNotifications(NativeMethods.EFFECTIVE_POWER_MODE_V2, _callback, IntPtr.Zero, out _registration);
			if (hr == 0)
			{
				RegisteredVersion = NativeMethods.EFFECTIVE_POWER_MODE_V2;
				return;
			}
			int hrV2 = hr;
			hr = NativeMethods.PowerRegisterForEffectivePowerModeNotifications(NativeMethods.EFFECTIVE_POWER_MODE_V1, _callback, IntPtr.Zero, out _registration);
			if (hr == 0)
			{
				RegisteredVersion = NativeMethods.EFFECTIVE_POWER_MODE_V1;
				ServiceLog.Info("有效电源模式通知使用 V1（V2 注册返回 0x" + hrV2.ToString("X8") + "）");
				return;
			}
			_registration = IntPtr.Zero;
			ServiceLog.Warn("注册有效电源模式通知失败：0x" + hr.ToString("X8") + "，按平衡模式运行");
		}

		/// <summary>服务收到电源状态变化（交直流切换、唤醒）时调用。</summary>
		public void NotifyPowerStatusChanged()
		{
			if (RefreshPowerStatus())
			{
				Raise();
			}
		}

		private bool RefreshPowerStatus()
		{
			NativeMethods.SYSTEM_POWER_STATUS status;
			if (!NativeMethods.GetSystemPowerStatus(out status))
			{
				return false;
			}
			// ACLineStatus：0 = 电池，1 = 交流，255 = 未知（台式机按交流处理）
			int onAc = status.ACLineStatus == 0 ? 0 : 1;
			int saver = (status.SystemStatusFlag & 1) != 0 ? 1 : 0;
			int oldAc = Interlocked.Exchange(ref _onAc, onAc);
			int oldSaver = Interlocked.Exchange(ref _batterySaver, saver);
			return oldAc != onAc || oldSaver != saver;
		}

		private void OnEffectivePowerMode(int mode, IntPtr context)
		{
			int old = Interlocked.Exchange(ref _mode, mode);
			if (old != mode)
			{
				RefreshPowerStatus();
				Raise();
			}
		}

		private void Raise()
		{
			Action handler = Changed;
			if (handler == null)
			{
				return;
			}
			try
			{
				handler();
			}
			catch (Exception ex)
			{
				ServiceLog.Error("电源模式变化处理异常", ex);
			}
		}

		public static SchedMode ToSchedMode(EffectivePowerMode mode, bool batterySaver)
		{
			switch (mode)
			{
			case EffectivePowerMode.BatterySaver:
			case EffectivePowerMode.BetterBattery:
				return SchedMode.Efficiency;
			case EffectivePowerMode.HighPerformance:
			case EffectivePowerMode.MaxPerformance:
			case EffectivePowerMode.GameMode:
				return SchedMode.Performance;
			case EffectivePowerMode.Balanced:
			case EffectivePowerMode.MixedReality:
				return SchedMode.Balanced;
			default:
				return batterySaver ? SchedMode.Efficiency : SchedMode.Balanced;
			}
		}

		public static string ModeName(EffectivePowerMode mode)
		{
			switch (mode)
			{
			case EffectivePowerMode.BatterySaver:
				return "节电模式";
			case EffectivePowerMode.BetterBattery:
				return "最佳能效";
			case EffectivePowerMode.Balanced:
				return "平衡";
			case EffectivePowerMode.HighPerformance:
				return "高性能";
			case EffectivePowerMode.MaxPerformance:
				return "最佳性能";
			case EffectivePowerMode.GameMode:
				return "游戏模式";
			case EffectivePowerMode.MixedReality:
				return "混合现实";
			default:
				return "未知";
			}
		}

		public void Dispose()
		{
			if (_registration != IntPtr.Zero)
			{
				NativeMethods.PowerUnregisterFromEffectivePowerModeNotifications(_registration);
				_registration = IntPtr.Zero;
			}
			GC.KeepAlive(_callback);
		}
	}
}
