using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace HybridCoreSched
{
	/// <summary>
	/// 电源设置核对（只读）。调度器需要的处理器电源设置由“导入并锁定电源设置.bat”导入 HybridCoreSched-power.reg 并锁定，
	/// 服务本身不写电源计划。这里用电源 API 读平衡计划与 reg 里写到的电源模式覆盖方案（最佳性能、最佳能效）上这些设置的当前值（读覆盖方案得到的是该模式下生效的值），
	/// 与 HybridCoreSched-power.reg 里写给它们的用户层取值比较；结果有变化时写日志，提示没有导入、被改回或当前不是平衡计划。
	/// 各 QoS 级别（profile）的取值只有 powercfg /qhp 能读，要启动进程，这里不核对。
	/// </summary>
	internal sealed class PowerSettingsCheck
	{
		public const string RegFileName = "HybridCoreSched-power.reg";

		private const string UserSchemesKey = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\";

		/// <summary>日志里最多逐项列出的不一致项。</summary>
		private const int MaxListed = 12;

		private const int ErrorMoreData = 234;

		private static readonly Guid SubProcessor = new Guid("54533251-82be-4824-96c1-47b60b740d00");

		private static readonly Guid SchemeBalanced = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");

		private static readonly Dictionary<Guid, string> TargetNames = new Dictionary<Guid, string>
		{
			{ SchemeBalanced, "平衡计划" },
			{ new Guid("3af9b8d9-7c97-431d-ad78-34a8bfea439f"), "较高性能" },
			{ new Guid("ded574b5-45a0-4f42-8737-46345c09c238"), "最佳性能" },
			{ new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"), "最佳能效" }
		};

		private static readonly Dictionary<Guid, string> SettingNames = new Dictionary<Guid, string>
		{
			{ new Guid("93b8b6dc-0698-4d1c-9ee4-0644e900c85d"), "SCHEDPOLICY" },
			{ new Guid("bae08b81-2d5e-4688-ad6a-13243356654b"), "SHORTSCHEDPOLICY" },
			{ new Guid("7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5"), "HETEROPOLICY" },
			{ new Guid("b28a6829-c5f7-444e-8f61-10e24e85c532"), "SMTUNPARKPOLICY" },
			{ new Guid("8baa4a8a-14c6-4451-8e8b-14bdbd197537"), "PERFAUTONOMOUS" },
			{ new Guid("0cc5b647-c1df-4637-891a-dec35c318583"), "CPMINCORES" },
			{ new Guid("0cc5b647-c1df-4637-891a-dec35c318584"), "CPMINCORES1" }
		};

		private readonly List<Expected> _expected;

		/// <summary>reg 里写到的方案名称，按出现顺序（核对结果用），例如“平衡计划、最佳性能、最佳能效”。</summary>
		private readonly string _targetsText;

		private readonly object _sync = new object();

		/// <summary>上一次核对的结果（与这次相同时不再写日志）。</summary>
		private string _lastResult;

		private string _statusText = "尚未核对";

		private PowerSettingsCheck(List<Expected> expected)
		{
			_expected = expected;
			List<string> names = new List<string>();
			foreach (Expected e in expected)
			{
				string name = TargetNames[e.Scheme];
				if (!names.Contains(name))
				{
					names.Add(name);
				}
			}
			_targetsText = string.Join("、", names);
		}

		/// <summary>最近一次核对的结果（状态文件用）。</summary>
		public string StatusText
		{
			get
			{
				lock (_sync)
				{
					return _statusText;
				}
			}
		}

		public int Count
		{
			get { return _expected.Count; }
		}

		/// <summary>读取 exe 目录下的 HybridCoreSched-power.reg；没有这个文件或里面没有可核对的取值时返回 null（不核对）。</summary>
		public static PowerSettingsCheck Load()
		{
			string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, RegFileName);
			if (!File.Exists(path))
			{
				ServiceLog.Warn("未找到 " + RegFileName + "，不核对电源设置");
				return null;
			}
			string text;
			try
			{
				// 带 BOM 的 UTF-16，按 BOM 识别
				text = File.ReadAllText(path);
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				ServiceLog.Warn("读取 " + RegFileName + " 失败，不核对电源设置：" + ex.Message);
				return null;
			}
			List<Expected> expected = Parse(text);
			if (expected.Count == 0)
			{
				ServiceLog.Warn(RegFileName + " 里没有平衡计划与电源模式的取值，不核对电源设置");
				return null;
			}
			return new PowerSettingsCheck(expected);
		}

		/// <summary>取出用户层（User\PowerSchemes\方案\处理器子组\设置）的 ACSettingIndex / DCSettingIndex，只认上面登记的方案与设置。</summary>
		private static List<Expected> Parse(string text)
		{
			List<Expected> result = new List<Expected>();
			Guid scheme = Guid.Empty;
			Guid setting = Guid.Empty;
			bool inKey = false;
			foreach (string raw in text.Split('\n'))
			{
				string line = raw.Trim();
				if (line.StartsWith("[", StringComparison.Ordinal))
				{
					inKey = TryParseUserKey(line, out scheme, out setting);
					continue;
				}
				if (!inKey)
				{
					continue;
				}
				bool ac = line.StartsWith("\"ACSettingIndex\"=dword:", StringComparison.OrdinalIgnoreCase);
				if (!ac && !line.StartsWith("\"DCSettingIndex\"=dword:", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				uint value;
				if (uint.TryParse(line.Substring(line.IndexOf(':') + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
				{
					result.Add(new Expected { Scheme = scheme, Setting = setting, Ac = ac, Value = value });
				}
			}
			return result;
		}

		private static bool TryParseUserKey(string line, out Guid scheme, out Guid setting)
		{
			scheme = Guid.Empty;
			setting = Guid.Empty;
			if (!line.EndsWith("]", StringComparison.Ordinal))
			{
				return false;
			}
			string key = line.Substring(1, line.Length - 2);
			if (!key.StartsWith(UserSchemesKey, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			string[] parts = key.Substring(UserSchemesKey.Length).Split('\\');
			Guid sub;
			return parts.Length == 3 && Guid.TryParse(parts[0], out scheme) && Guid.TryParse(parts[1], out sub) && sub == SubProcessor &&
				Guid.TryParse(parts[2], out setting) && TargetNames.ContainsKey(scheme) && SettingNames.ContainsKey(setting);
		}

		/// <summary>读取并比较，结果与上次不同时写日志（在电源设置核对线程上调用）。</summary>
		public void Check()
		{
			List<string> mismatched = new List<string>();
			List<string> unreadable = new List<string>();
			foreach (Expected e in _expected)
			{
				Guid scheme = e.Scheme;
				Guid sub = SubProcessor;
				Guid setting = e.Setting;
				uint value;
				uint rc = e.Ac
					? NativeMethods.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out value)
					: NativeMethods.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out value);
				if (rc != 0)
				{
					unreadable.Add(Label(e) + "（错误 " + rc + "）");
				}
				else if (value != e.Value)
				{
					mismatched.Add(Label(e) + " = " + value + "，应为 " + e.Value);
				}
			}
			Guid active;
			string plan = null;
			if (!TryGetActiveScheme(out active))
			{
				plan = "读取当前电源计划失败";
			}
			else if (active != SchemeBalanced)
			{
				plan = "当前电源计划是“" + (SchemeName(active) ?? active.ToString()) + "”，不是平衡计划，这些设置不生效，请切换到平衡计划";
			}
			bool good = mismatched.Count == 0 && unreadable.Count == 0 && plan == null;
			string result;
			if (good)
			{
				result = _targetsText + "的 " + _expected.Count + " 项与 " + RegFileName + " 一致";
			}
			else
			{
				List<string> parts = new List<string>();
				if (mismatched.Count > 0)
				{
					parts.Add(mismatched.Count + " 项与 " + RegFileName + " 不一致：" + ListText(mismatched) +
						"。请以管理员身份运行“导入并锁定电源设置.bat”，然后重启电脑");
				}
				if (unreadable.Count > 0)
				{
					parts.Add(unreadable.Count + " 项读不出：" + ListText(unreadable));
				}
				if (plan != null)
				{
					parts.Add(plan);
				}
				result = string.Join("；", parts);
			}
			bool changed;
			lock (_sync)
			{
				changed = result != _lastResult;
				_lastResult = result;
				_statusText = result + "（核对于 " + DateTime.Now.ToString("HH:mm:ss") + "）";
			}
			if (!changed)
			{
				return;
			}
			if (good)
			{
				ServiceLog.Info("电源设置核对：" + result);
			}
			else
			{
				ServiceLog.Warn("电源设置核对：" + result);
			}
		}

		private static string ListText(List<string> items)
		{
			if (items.Count <= MaxListed)
			{
				return string.Join("；", items);
			}
			return string.Join("；", items.GetRange(0, MaxListed)) + "……";
		}

		private static string Label(Expected e)
		{
			return TargetNames[e.Scheme] + " " + SettingNames[e.Setting] + (e.Ac ? " 交流" : " 直流");
		}

		/// <summary>当前电源计划的名称与 GUID（状态文件用）。</summary>
		public static string ActiveSchemeText()
		{
			Guid active;
			if (!TryGetActiveScheme(out active))
			{
				return "读取失败";
			}
			return (SchemeName(active) ?? "?") + " {" + active + "}";
		}

		/// <summary>当前生效的电源模式覆盖方案（状态文件用）。</summary>
		public static string EffectiveOverlayText()
		{
			Guid overlay;
			try
			{
				if (NativeMethods.PowerGetEffectiveOverlayScheme(out overlay) != 0)
				{
					return "未知";
				}
			}
			catch (EntryPointNotFoundException)
			{
				return "系统不支持查询";
			}
			if (overlay == Guid.Empty || overlay == SchemeBalanced)
			{
				return "无（平衡模式，使用计划本身的值）";
			}
			string name;
			return TargetNames.TryGetValue(overlay, out name) ? name + " {" + overlay + "}" : "{" + overlay + "}（未登记）";
		}

		private static bool TryGetActiveScheme(out Guid active)
		{
			IntPtr pointer;
			uint rc = NativeMethods.PowerGetActiveScheme(IntPtr.Zero, out pointer);
			if (rc != 0 || pointer == IntPtr.Zero)
			{
				active = Guid.Empty;
				return false;
			}
			try
			{
				active = (Guid)Marshal.PtrToStructure(pointer, typeof(Guid));
				return true;
			}
			finally
			{
				NativeMethods.LocalFree(pointer);
			}
		}

		private static string SchemeName(Guid scheme)
		{
			Guid g = scheme;
			uint size = 0;
			uint rc = NativeMethods.PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
			if ((rc != 0 && rc != ErrorMoreData) || size == 0)
			{
				return null;
			}
			IntPtr buffer = Marshal.AllocHGlobal((int)size);
			try
			{
				rc = NativeMethods.PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, buffer, ref size);
				return rc == 0 ? Marshal.PtrToStringUni(buffer) : null;
			}
			finally
			{
				Marshal.FreeHGlobal(buffer);
			}
		}

		/// <summary>HybridCoreSched-power.reg 里写给某个方案的一项取值。</summary>
		private sealed class Expected
		{
			public Guid Scheme;

			public Guid Setting;

			public bool Ac;

			public uint Value;
		}
	}
}
