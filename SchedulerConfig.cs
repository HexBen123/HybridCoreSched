using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HybridCoreSched
{
	/// <summary>bigNoSmt 的取值：off 不用；on 前台进程一直用；auto 前台进程按 E 核余量自动开关。</summary>
	internal enum NoSmtMode
	{
		Off,
		On,
		Auto
	}

	/// <summary>
	/// exe 目录下的 HybridCoreSched.ini（key=value，# 开头为注释）。文件不存在时写出一份带说明的默认配置。
	/// </summary>
	internal sealed class SchedulerConfig
	{
		public const string FileName = "HybridCoreSched.ini";

		private const string Template =
			"# HybridCoreSched 配置文件（修改后重启服务生效）\r\n" +
			"\r\n" +
			"# 动态决策层：按线程 PELT 利用率与能耗模型（EAS）决定线程放在 P 核还是小核，用 CPU Set 执行（on/off）\r\n" +
			"dynamic=on\r\n" +
			"\r\n" +
			"# 收回小核（只在能效模式起作用，on/off）：判定应在小核、但 Windows 持续放在 P 核的线程，限定到小核；\r\n" +
			"# 平衡、性能模式不收回，也不把线程锁在小核上\r\n" +
			"pack=on\r\n" +
			"\r\n" +
			"# P 核放置不用超线程兄弟（只对前台进程，只在开了超线程、有 E 核的处理器上起作用，off/on/auto）：前台进程的线程放到 P 核时，\r\n" +
			"# CPU Set 改为各 P 核的主线程 + 全部 E 核，P 核主线程都忙时由 Windows 放到 E 核，而不是挤在 P 核的超线程兄弟上；\r\n" +
			"# auto 按 E 核余量自动开关：扣除这些线程自己在 E 核上的负载后，E 核负载持续 1 秒不超过 60% 时打开、达到 75% 时关闭（切换后至少保持 5 秒）；\r\n" +
			"# on 一直打开。其它进程的线程放到 P 核时用全部 P 核\r\n" +
			"bigNoSmt=auto\r\n" +
			"\r\n" +
			"# 前台关键线程（与 bigNoSmt 无关，有没有超线程都起作用；需要至少 2 个 P 核，on/off）：前台进程放到 P 核的线程里最忙的那个，\r\n" +
			"# 以及一个 E 核满足不了的线程（最多 P 核数的一半）先挑最快的 P 核作主核，主核不给本服务放置的其它线程用\r\n" +
			"# （有超线程时连超线程兄弟也空着，前台自己把其余 P 核用忙了才让出兄弟），关键线程醒来时多半直接回主核；一个关键线程跑到另一个的主核上时两者互换主核。\r\n" +
			"# bigNoSmt 打开时，基础优先级（进程优先级类 + 线程优先级，不含 Windows 的临时提升）高于同进程其它忙线程的关键线程不用 E 核（至少 3 个 P 核时）：\r\n" +
			"# P 核主线程都忙时抢占优先级更低的线程，不去 E 核；有关键线程时（多半在打游戏），其它进程的线程不放到 P 核（alwaysBig 除外），交给 Windows，\r\n" +
			"# 其中跑到过关键线程主核上的，集合改为全部核心去掉主核（只少这一个核）；前台用掉的 P 核不到四分之一时（P 核不到 6 个的按 1.5 个算，\r\n" +
			"# 例如只有一个重线程的软件），小核挤满仍会把后台线程挪到主核以外的 P 核\r\n" +
			"critical=on\r\n" +
			"\r\n" +
			"# B 池（与 bigNoSmt、关键线程无关，有没有超线程都起作用，on/off）：P 核忙时（除关键线程主核外的 P 核负载持续 1 秒达到 75%，\r\n" +
			"# 降到 60% 以下恢复），前台进程放到 P 核的线程（关键线程除外）集合加上 E 核（没有 E 核时为 LPE 核），只去掉关键线程的主核：\r\n" +
			"# P 核都忙时由 Windows 放到 E 核，不在 P 核上排队；bigNoSmt 打开时前台进程的集合本来就有 E 核，不受影响；其它进程的线程不受影响\r\n" +
			"poolB=on\r\n" +
			"\r\n" +
			"# 前台由 Win32k 的焦点事件识别（切换窗口时）。前台程序（焦点进程及同名进程，例如浏览器的子进程）的线程按交互规则及时提升到 P 核，\r\n" +
			"# 其余线程（系统服务与不在前台的程序）小核放到 80%，放不进的才提升；小核挤满时（全部 E 核同时在忙的时间达到四分之一），\r\n" +
			"# 每轮从每组小核把最忙的一个挪到 P 核，直到小核有空位（能效模式不挪）。这里的前台按焦点即时判断；\r\n" +
			"# bigNoSmt、前台关键线程与 B 池说的前台进程要焦点换到别的程序持续 1 秒才算换了（弹窗短暂抢走焦点不算）\r\n" +
			"\r\n" +
			"# 电源设置（异构调度与停放策略）不在这里配置：用“导入并锁定电源设置.bat”导入 HybridCoreSched-power.reg 并锁定，\r\n" +
			"# 服务只读取核对，不一致时写日志\r\n" +
			"\r\n" +
			"# 不受动态层管理的进程，分号分隔，例如 exclude=obs64.exe;vmware-vmx.exe\r\n" +
			"exclude=\r\n" +
			"\r\n" +
			"# 活跃线程始终放在 P 核的进程，分号分隔，例如 alwaysBig=game.exe\r\n" +
			"alwaysBig=\r\n" +
			"\r\n" +
			"# 调试：on 时按 statusInterval 定期把运行状态写到 HybridCoreSched.status.txt，并订阅 DXGI/D3D9 的 Present 事件统计前台进程的帧时间，\r\n" +
			"# 帧间隔突增（卡顿）后另存一份当时的状态到 HybridCoreSched.hitch-01.txt～20.txt（轮流覆盖）；off 不创建也不写入这些文件（on/off）\r\n" +
			"debug=off\r\n" +
			"\r\n" +
			"# 状态文件 HybridCoreSched.status.txt 的刷新间隔（毫秒，500-60000），debug=on 时才用到\r\n" +
			"statusInterval=2000\r\n";

		public bool DynamicEnabled = true;

		public bool PackEnabled = true;

		/// <summary>bigNoSmt：前台进程的线程放到 P 核时用“各 P 核主线程 + E 核”（不用超线程兄弟），只在超线程开启、有 E 核时起作用（默认 auto）。</summary>
		public NoSmtMode BigNoSmt = NoSmtMode.Auto;

		/// <summary>critical：前台关键线程（先挑最快的 P 核作主核，主核不给本服务放置的其它线程用），与 bigNoSmt 无关（默认 on）。</summary>
		public bool Critical = true;

		/// <summary>poolB：P 核忙时前台进程放到 P 核的非关键线程集合加上 E 核（B 池），与 bigNoSmt、关键线程无关（默认 on）。</summary>
		public bool PoolB = true;

		public readonly HashSet<string> Exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public readonly HashSet<string> AlwaysBig = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public int StatusIntervalMs = 2000;

		/// <summary>debug：on 时才创建并定期写入状态文件（默认 off）。</summary>
		public bool Debug;

		public static SchedulerConfig Load()
		{
			SchedulerConfig config = new SchedulerConfig();
			string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FileName);
			try
			{
				if (!File.Exists(path))
				{
					File.WriteAllText(path, Template, Encoding.UTF8);
					ServiceLog.Info("未找到配置文件，已写出默认配置：" + path);
					return config;
				}
				foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8))
				{
					string line = rawLine.Trim();
					if (line.Length == 0 || line[0] == '#' || line[0] == ';')
					{
						continue;
					}
					int eq = line.IndexOf('=');
					if (eq <= 0)
					{
						continue;
					}
					config.Apply(line.Substring(0, eq).Trim(), line.Substring(eq + 1).Trim());
				}
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				ServiceLog.Warn("读取配置文件失败，使用默认配置：" + ex.Message);
			}
			return config;
		}

		private void Apply(string key, string value)
		{
			switch (key.ToLowerInvariant())
			{
			case "dynamic":
				DynamicEnabled = ParseSwitch(key, value, DynamicEnabled);
				break;
			case "pack":
				PackEnabled = ParseSwitch(key, value, PackEnabled);
				break;
			case "cache":
			case "balancedenergy":
				// 2.28 起去掉了这两个对照用的开关（缓存感知一直开着，平衡模式按小核优先填充），旧配置文件里的这两项不起作用
				ServiceLog.Info("配置项 " + key + " 已不再使用（缓存感知一直开着，平衡模式按小核优先填充），忽略；可从配置文件中删除");
				break;
			case "pmc":
				// 2.6 起不再收集硬件计数器，旧配置文件里的这一项不起作用
				ServiceLog.Info("配置项 pmc 已不再使用（不收集硬件计数器），忽略；可从配置文件中删除");
				break;
			case "bignosmt":
				BigNoSmt = ParseNoSmt(key, value, BigNoSmt);
				break;
			case "critical":
				Critical = ParseSwitch(key, value, Critical);
				break;
			case "poolb":
				PoolB = ParseSwitch(key, value, PoolB);
				break;
			case "powerplan":
				// 2.9 起服务不再写电源计划（改由导入注册表并锁定），旧配置文件里的这一项不起作用
				ServiceLog.Info("配置项 powerplan 已不再使用（电源设置由“导入并锁定电源设置.bat”导入，服务只读取核对），忽略；可从配置文件中删除");
				break;
			case "exclude":
				ParseList(value, Exclude);
				break;
			case "alwaysbig":
				ParseList(value, AlwaysBig);
				break;
			case "debug":
				Debug = ParseSwitch(key, value, Debug);
				break;
			case "statusinterval":
			{
				int ms;
				if (int.TryParse(value, out ms) && ms >= 500 && ms <= 60000)
				{
					StatusIntervalMs = ms;
				}
				else
				{
					ServiceLog.Warn("配置项 statusInterval 取值无效：" + value);
				}
				break;
			}
			default:
				ServiceLog.Warn("未知配置项：" + key);
				break;
			}
		}

		private static bool ParseSwitch(string key, string value, bool current)
		{
			switch (value.ToLowerInvariant())
			{
			case "on":
			case "true":
			case "1":
				return true;
			case "off":
			case "false":
			case "0":
				return false;
			default:
				ServiceLog.Warn("配置项 " + key + " 取值无效：" + value);
				return current;
			}
		}

		/// <summary>off/on/auto（on/off 的其它写法同开关项）。</summary>
		private static NoSmtMode ParseNoSmt(string key, string value, NoSmtMode current)
		{
			switch (value.ToLowerInvariant())
			{
			case "auto":
				return NoSmtMode.Auto;
			case "on":
			case "true":
			case "1":
				return NoSmtMode.On;
			case "off":
			case "false":
			case "0":
				return NoSmtMode.Off;
			default:
				ServiceLog.Warn("配置项 " + key + " 取值无效：" + value);
				return current;
			}
		}

		public static string NoSmtText(NoSmtMode mode)
		{
			switch (mode)
			{
			case NoSmtMode.On:
				return "on";
			case NoSmtMode.Auto:
				return "auto";
			default:
				return "off";
			}
		}

		private static void ParseList(string value, HashSet<string> target)
		{
			foreach (string item in value.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
			{
				string name = item.Trim();
				if (name.Length > 0)
				{
					target.Add(name);
				}
			}
		}

		public override string ToString()
		{
			return "dynamic=" + (DynamicEnabled ? "on" : "off") +
				" pack=" + (PackEnabled ? "on" : "off") +
				" bigNoSmt=" + NoSmtText(BigNoSmt) +
				" critical=" + (Critical ? "on" : "off") +
				" poolB=" + (PoolB ? "on" : "off") +
				" exclude=[" + string.Join(";", Exclude) + "]" +
				" alwaysBig=[" + string.Join(";", AlwaysBig) + "]" +
				" statusInterval=" + StatusIntervalMs +
				" debug=" + (Debug ? "on" : "off");
		}
	}
}
