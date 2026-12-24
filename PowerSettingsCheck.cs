using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HybridCoreSched
{
	/// <summary>
	/// 电源设置核对（只读）。调度器需要的处理器电源设置由“导入并锁定电源设置.bat”导入 HybridCoreSched-power.reg 并锁定，
	/// 服务本身不写电源计划。这里用电源 API 读平衡计划与 reg 里写到的电源模式覆盖方案（最佳性能、最佳能效）上这些设置的当前值（读覆盖方案得到的是该模式下生效的值），
	/// 与 HybridCoreSched-power.reg 里写给它们的用户层取值比较；各 QoS 级别（profile）的取值没有读取的 API，直接读注册表里 reg 写入的那一层来比较。
	/// 结果有变化时写日志，提示没有导入、被改回或当前不是平衡计划。
	/// </summary>
	internal sealed class PowerSettingsCheck
	{
		public const string RegFileName = "HybridCoreSched-power.reg";

		private const string UserSchemesKey = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\";

		/// <summary>各 QoS 级别的取值在这一项的 处理器子组\设置\级别\方案 下。</summary>
		private const string PowerSettingsKey = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\";

		/// <summary>日志里最多逐项列出的不一致项。</summary>
		private const int MaxListed = 12;

		private const int ErrorMoreData = 234;

		private static readonly Guid SubProcessor = new Guid("54533251-82be-4824-96c1-47b60b740d00");

		private static readonly Guid SchemeBalanced = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");

		private static readonly Guid OverlayBestPerformance = new Guid("ded574b5-45a0-4f42-8737-46345c09c238");

		/// <summary>能效偏好（PERFEPP1 / PERFEPP）与最高频率（PROCFREQMAX1 / PROCFREQMAX）：依次为 P 核、小核。</summary>
		private static readonly Guid EnergyP = new Guid("36687f9e-e3a5-4dbf-b1dc-15eb381c6864");

		private static readonly Guid EnergyE = new Guid("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");

		private static readonly Guid MaxFrequencyP = new Guid("75b0ae3f-bce0-45a7-8c89-c9611c25e101");

		private static readonly Guid MaxFrequencyE = new Guid("75b0ae3f-bce0-45a7-8c89-c9611c25e100");

		/// <summary>后台的三个 QoS 级别 Medium、Low、Utility，从上一级到下一级。</summary>
		private static readonly Guid[] BackgroundLevels =
		{
			new Guid("a4a61b5f-f42c-4d23-b3ab-5c27df9f0f18"),
			new Guid("c04a802d-2205-4910-ae98-3b51e3bb72f2"),
			new Guid("33cc3a0d-45ee-43ca-86c4-695bfc9a313b")
		};

		private static readonly Dictionary<Guid, string> TargetNames = new Dictionary<Guid, string>
		{
			{ SchemeBalanced, "平衡计划" },
			{ new Guid("3af9b8d9-7c97-431d-ad78-34a8bfea439f"), "较高性能" },
			{ OverlayBestPerformance, "最佳性能" },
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
			{ new Guid("0cc5b647-c1df-4637-891a-dec35c318584"), "CPMINCORES1" },
			{ EnergyE, "PERFEPP" },
			{ EnergyP, "PERFEPP1" },
			{ MaxFrequencyE, "PROCFREQMAX" },
			{ MaxFrequencyP, "PROCFREQMAX1" }
		};

		/// <summary>QoS 级别（profile）的名称：Medium、Low、Utility、Eco、Media。</summary>
		private static readonly Dictionary<Guid, string> LevelNames = new Dictionary<Guid, string>
		{
			{ BackgroundLevels[0], "可见窗口" },
			{ BackgroundLevels[1], "后台程序" },
			{ BackgroundLevels[2], "系统服务" },
			{ new Guid("336c7511-f109-4172-bb3a-3ea51f815ada"), "节能程序" },
			{ new Guid("0c3d5326-944b-4aab-8ad8-fe422a0e50e0"), "媒体缓冲" }
		};

		private readonly List<Expected> _expected;

		/// <summary>reg 里写到的方案名称，按出现顺序（核对结果用），例如“平衡计划、最佳性能、最佳能效”。</summary>
		private readonly string _targetsText;

		private readonly object _sync = new object();

		/// <summary>上一次核对的结果（与这次相同时不再写日志）。</summary>
		private string _lastResult;

		private string _statusText = "尚未核对";

		private string _backgroundText = "后台省电程度：尚未读取";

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

		/// <summary>最近一次核对时后台各级别的省电程度与最高频率（状态文件用，两行）。</summary>
		public string BackgroundText
		{
			get
			{
				lock (_sync)
				{
					return _backgroundText;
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

		/// <summary>
		/// 取出用户层（User\PowerSchemes\方案\处理器子组\设置）的 ACSettingIndex / DCSettingIndex，与各 QoS 级别
		/// （PowerSettings\处理器子组\设置\级别\方案）的 OverrideACSettingIndex / OverrideDCSettingIndex，只认上面登记的方案、设置与级别。
		/// </summary>
		private static List<Expected> Parse(string text)
		{
			List<Expected> result = new List<Expected>();
			Guid scheme = Guid.Empty;
			Guid level = Guid.Empty;
			Guid setting = Guid.Empty;
			bool inKey = false;
			foreach (string raw in text.Split('\n'))
			{
				string line = raw.Trim();
				if (line.StartsWith("[", StringComparison.Ordinal))
				{
					inKey = TryParseKey(line, out scheme, out level, out setting);
					continue;
				}
				if (!inKey)
				{
					continue;
				}
				string prefix = level == Guid.Empty ? "\"" : "\"Override";
				bool ac = line.StartsWith(prefix + "ACSettingIndex\"=dword:", StringComparison.OrdinalIgnoreCase);
				if (!ac && !line.StartsWith(prefix + "DCSettingIndex\"=dword:", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				uint value;
				if (uint.TryParse(line.Substring(line.IndexOf(':') + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
				{
					result.Add(new Expected { Scheme = scheme, Level = level, Setting = setting, Ac = ac, Value = value });
				}
			}
			return result;
		}

		private static bool TryParseKey(string line, out Guid scheme, out Guid level, out Guid setting)
		{
			scheme = Guid.Empty;
			level = Guid.Empty;
			setting = Guid.Empty;
			if (!line.EndsWith("]", StringComparison.Ordinal))
			{
				return false;
			}
			string key = line.Substring(1, line.Length - 2);
			string[] parts;
			Guid sub;
			if (key.StartsWith(UserSchemesKey, StringComparison.OrdinalIgnoreCase))
			{
				parts = key.Substring(UserSchemesKey.Length).Split('\\');
				return parts.Length == 3 && Guid.TryParse(parts[0], out scheme) && Guid.TryParse(parts[1], out sub) && sub == SubProcessor &&
					Guid.TryParse(parts[2], out setting) && TargetNames.ContainsKey(scheme) && SettingNames.ContainsKey(setting);
			}
			if (key.StartsWith(PowerSettingsKey, StringComparison.OrdinalIgnoreCase))
			{
				parts = key.Substring(PowerSettingsKey.Length).Split('\\');
				return parts.Length == 4 && Guid.TryParse(parts[0], out sub) && sub == SubProcessor && Guid.TryParse(parts[1], out setting) &&
					Guid.TryParse(parts[2], out level) && Guid.TryParse(parts[3], out scheme) &&
					TargetNames.ContainsKey(scheme) && SettingNames.ContainsKey(setting) && LevelNames.ContainsKey(level);
			}
			return false;
		}

		/// <summary>读取并比较，结果与上次不同时写日志（在电源设置核对线程上调用）。</summary>
		public void Check()
		{
			List<string> mismatched = new List<string>();
			List<string> unreadable = new List<string>();
			foreach (Expected e in _expected)
			{
				if (e.Level != Guid.Empty)
				{
					uint? written = ReadLevel(e.Scheme, e.Level, e.Setting, e.Ac ? "OverrideACSettingIndex" : "OverrideDCSettingIndex");
					if (written != e.Value)
					{
						mismatched.Add(Label(e) + (written == null ? " 没有写入" : " = " + written) + "，应为 " + e.Value);
					}
					continue;
				}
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
						"。请以管理员身份运行“导入并锁定电源设置.bat”");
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
			string background = DescribeBackground();
			bool changed;
			lock (_sync)
			{
				changed = result != _lastResult;
				_lastResult = result;
				_statusText = result + "（核对于 " + DateTime.Now.ToString("HH:mm:ss") + "）";
				_backgroundText = background;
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
			return TargetNames[e.Scheme] + " " + SettingNames[e.Setting] + (e.Level != Guid.Empty ? " " + LevelNames[e.Level] : "") + (e.Ac ? " 交流" : " 直流");
		}

		/// <summary>读某个 QoS 级别在某个方案下的一层取值，没有写时返回 null。</summary>
		private static uint? ReadLevel(Guid scheme, Guid level, Guid setting, string valueName)
		{
			object value = Registry.GetValue(PowerSettingsKey + SubProcessor + "\\" + setting + "\\" + level + "\\" + scheme, valueName, null);
			return value is int ? (uint?)unchecked((uint)(int)value) : null;
		}

		/// <summary>
		/// 接电时前台与后台各级别的省电程度和最高频率：平衡、处理器厂商给平衡预置的取值、最佳性能。
		/// 线程在 P 核上频率上不去时，看这里就知道是不是被后台级别的省电设置压住。
		/// </summary>
		private static string DescribeBackground()
		{
			return "后台省电程度（接电时，P 核/小核；0 最快、100 最省电，后一级不会比前一级快，- 为没有单独设、与前一级相同）：" + DescribeLevels(EnergyP, EnergyE) +
				Environment.NewLine + "后台最高频率（接电时，P 核/小核；MHz，0 为不限，- 同上）：" + DescribeLevels(MaxFrequencyP, MaxFrequencyE);
		}

		private static string DescribeLevels(Guid settingP, Guid settingE)
		{
			List<string> balanced = new List<string>();
			List<string> preset = new List<string>();
			List<string> best = new List<string>();
			balanced.Add("前台 " + PlanValue(SchemeBalanced, settingP) + "/" + PlanValue(SchemeBalanced, settingE));
			best.Add("前台 " + PlanValue(OverlayBestPerformance, settingP) + "/" + PlanValue(OverlayBestPerformance, settingE));
			foreach (Guid level in BackgroundLevels)
			{
				string name = LevelNames[level] + " ";
				balanced.Add(name + LevelValue(SchemeBalanced, level, settingP, true) + "/" + LevelValue(SchemeBalanced, level, settingE, true));
				preset.Add(name + LevelValue(SchemeBalanced, level, settingP, false) + "/" + LevelValue(SchemeBalanced, level, settingE, false));
				best.Add(name + LevelValue(OverlayBestPerformance, level, settingP, true) + "/" + LevelValue(OverlayBestPerformance, level, settingE, true));
			}
			return "平衡 " + string.Join("，", balanced) + "（厂商预置 " + string.Join("，", preset) + "）；最佳性能 " + string.Join("，", best);
		}

		/// <summary>方案本身接电时的取值，即前台（High 级别）用的值。</summary>
		private static string PlanValue(Guid scheme, Guid setting)
		{
			Guid sub = SubProcessor;
			uint value;
			return NativeMethods.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out value) == 0 ? value.ToString() : "?";
		}

		/// <summary>某个 QoS 级别接电时单独设的值：written 为 true 时先看 reg 与 powercfg 写入的一层，没有再看处理器厂商预置的一层；都没有时为“-”。</summary>
		private static string LevelValue(Guid scheme, Guid level, Guid setting, bool written)
		{
			uint? value = written ? ReadLevel(scheme, level, setting, "OverrideACSettingIndex") : null;
			if (value == null)
			{
				value = ReadLevel(scheme, level, setting, "ProvAcSettingIndex");
			}
			return value == null ? "-" : value.ToString();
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

			/// <summary>QoS 级别；Guid.Empty 为方案本身的取值（用户层）。</summary>
			public Guid Level;

			public Guid Setting;

			public bool Ac;

			public uint Value;
		}
	}
}
