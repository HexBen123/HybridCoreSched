using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using OpenLibSys;

namespace HybridCoreSched
{
	internal enum CoreKind
	{
		Performance,
		Efficient,
		LowPowerEfficient
	}

	internal sealed class LogicalCpu
	{
		/// <summary>全局索引，与 ETW ProcessorNumber 一致（组偏移 + 组内编号）。</summary>
		public int Index;

		public ushort Group;

		public byte Number;

		public uint CpuSetId;

		public byte EfficiencyClass;

		public byte LlcIndex;

		public int CoreId = -1;

		/// <summary>在物理核心内的线程序号，0 为主线程，1 为超线程兄弟。</summary>
		public int SmtIndex;

		public int L2Id = -1;

		public int L3Id = -1;

		/// <summary>CPUID.1AH:EAX[31:24]，0x40 = Core，0x20 = Atom，0 = 未知。</summary>
		public int CpuidCoreType;

		/// <summary>IA32_HWP_CAPABILITIES 各字段，0 表示未读取。</summary>
		public int HighestPerf;

		public int GuaranteedPerf;

		public int EfficientPerf;

		public int LowestPerf;

		public uint BaseMhz;

		/// <summary>MSR_TURBO_RATIO_LIMIT[7:0]（在该逻辑处理器上读取的单核睿频倍频），0 表示未读取。</summary>
		public int TurboRatio;

		/// <summary>最高频率（MHz），频率不变性的分母；0 表示未知（按满频计，不做频率缩放）。见 CpuTopology.ComputeMaxFrequency。</summary>
		public uint MaxMhz;

		public CoreKind Kind;

		/// <summary>与 Linux arch_scale_cpu_capacity 相同的量纲：最大核心为 1024。</summary>
		public int Capacity = 1024;

		public bool HasL3
		{
			get { return L3Id >= 0; }
		}
	}

	/// <summary>
	/// 小核缓存簇：共享同一个 L2 的一组小核（Gracemont/Crestmont/Skymont/Darkmont 每 4 核一簇，对应 Linux 的 CLS 调度域，
	/// cpu_clustergroup_mask = cpu_l2c_shared_mask）。P 核每核独享 L2，不在这里。
	/// </summary>
	internal sealed class CacheCluster
	{
		public int Index;

		public CoreKind Kind;

		/// <summary>-1 表示 Windows 没有报告该组的 L2。</summary>
		public int L2Id;

		/// <summary>-1 表示没有 L3（LPE 低功耗岛：不经过计算模块的 L3）。</summary>
		public int L3Id;

		public int[] Lps;

		public int Cores;

		public int L2SizeKB;

		/// <summary>各逻辑处理器容量之和。</summary>
		public int Capacity;

		/// <summary>
		/// 后台簇：后台服务线程与 L3 高缺失（流式）线程优先放这里，交互线程优先放其它簇，
		/// 让它们的 L2 污染留在这一簇；有 LPE 时就是 LPE（没有 L3，不污染 P/E 共享的 L3）。
		/// </summary>
		public bool Background;

		public string Name;
	}

	/// <summary>
	/// 处理器拓扑与容量。容量按 Linux intel_pstate 混合架构的做法取 1024 × HWP 最高性能 / 全局最高性能
	/// （HWP 性能单位在 P/E 核之间可比，见 drivers/cpufreq/intel_pstate.c hybrid_set_cpu_capacity）。
	/// </summary>
	internal sealed class CpuTopology
	{
		public const int CpuidCoreTypeAtom = 0x20;

		public const int CpuidCoreTypeCore = 0x40;

		private const uint MsrHwpCapabilities = 0x771;

		private const uint MsrTurboRatioLimit = 0x1AD;

		/// <summary>HWP 性能单位对应的频率（kHz）：非混合架构与小核（Atom 类型）为 100MHz（intel_pstate core_get_scaling）。</summary>
		private const int CoreScalingKhz = 100000;

		public LogicalCpu[] Cpus = new LogicalCpu[0];

		/// <summary>物理核心 → 逻辑处理器索引（按线程序号排列）。</summary>
		public int[][] Cores = new int[0][];

		public CoreKind[] CoreKinds = new CoreKind[0];

		public int GroupCount;

		public bool Hybrid;

		public bool SmtActive;

		public bool CpuidAvailable;

		public bool HybridFlag;

		public bool HwpSupported;

		public bool HwpRead;

		public bool CapacityKnown;

		public string CapacitySource = "未知";

		/// <summary>最高频率的来源说明（状态输出用）。</summary>
		public string MaxFreqSource = "未知";

		public int SmallCapacityMax;

		public string Brand = "";

		public string Vendor = "";

		public int Family;

		public int Model;

		public int Stepping;

		public string Platform = "未知平台";

		/// <summary>P 核 / E 核 / LPE 核微架构名称（按 Family/Model 登记，仅用于显示）。</summary>
		public string PArch = "?";

		public string EArch = "?";

		public string LpeArch = "?";

		/// <summary>各类核心的最大容量（0 表示没有该类核心）。</summary>
		public int PCapacity;

		public int ECapacity;

		public int LpeCapacity;

		public int PCores;

		public int ECores;

		public int LpeCores;

		public int PThreads;

		public int EThreads;

		public int LpeThreads;

		/// <summary>
		/// 主要的小核类型：有 E 核时为 E，没有时为 LPE。“小核全忙”只看这一类（SchedTracker.AdvanceSmallFull）：没有 L3 的 LPE 不给交互线程用，
		/// E 核都忙时它空着也帮不上忙。
		/// </summary>
		public CoreKind MainSmallKind
		{
			get { return ECores > 0 ? CoreKind.Efficient : CoreKind.LowPowerEfficient; }
		}

		/// <summary>各 L2 / L3 的容量（KB），按 L2Id / L3Id 索引。</summary>
		public int[] L2SizeKB = new int[0];

		public int[] L3SizeKB = new int[0];

		/// <summary>小核缓存簇（E 簇在前、LPE 簇在后）与每个逻辑处理器所属的簇（P 核为 -1）。</summary>
		public CacheCluster[] SmallClusters = new CacheCluster[0];

		public int[] ClusterOfCpu = new int[0];

		public static CpuTopology Detect(Ols ols)
		{
			CpuTopology t = new CpuTopology();
			t.GroupCount = NativeMethods.GetActiveProcessorGroupCount();
			if (t.GroupCount < 1)
			{
				t.GroupCount = 1;
			}
			int[] groupOffset = new int[t.GroupCount];
			int total = 0;
			for (ushort g = 0; g < t.GroupCount; g++)
			{
				groupOffset[g] = total;
				total += (int)NativeMethods.GetActiveProcessorCount(g);
			}
			t.Cpus = ReadCpuSets(groupOffset, total);
			ReadProcessorRelations(t, groupOffset);
			ReadModel(t);
			ReadBaseMhz(t);
			if (ols != null)
			{
				ReadCpuidAndHwp(t, ols);
			}
			Classify(t);
			ComputeCapacity(t);
			ComputeMaxFrequency(t);
			BuildClusters(t);
			return t;
		}

		private static LogicalCpu[] ReadCpuSets(int[] groupOffset, int total)
		{
			LogicalCpu[] cpus = new LogicalCpu[total];
			uint length;
			NativeMethods.GetSystemCpuSetInformation(IntPtr.Zero, 0, out length, IntPtr.Zero, 0);
			if (length == 0)
			{
				throw new Win32Exception(Marshal.GetLastWin32Error(), "GetSystemCpuSetInformation 查询长度失败");
			}
			IntPtr buffer = Marshal.AllocHGlobal((int)length);
			try
			{
				if (!NativeMethods.GetSystemCpuSetInformation(buffer, length, out length, IntPtr.Zero, 0))
				{
					throw new Win32Exception(Marshal.GetLastWin32Error(), "GetSystemCpuSetInformation 失败");
				}
				int offset = 0;
				while (offset + 8 <= (int)length)
				{
					IntPtr p = buffer + offset;
					int size = Marshal.ReadInt32(p, 0);
					int type = Marshal.ReadInt32(p, 4);
					if (size <= 0)
					{
						break;
					}
					if (type == 0)
					{
						LogicalCpu c = new LogicalCpu();
						c.CpuSetId = (uint)Marshal.ReadInt32(p, NativeMethods.CpuSetIdOffset);
						c.Group = (ushort)Marshal.ReadInt16(p, NativeMethods.CpuSetGroupOffset);
						c.Number = Marshal.ReadByte(p, NativeMethods.CpuSetLpIndexOffset);
						c.LlcIndex = Marshal.ReadByte(p, NativeMethods.CpuSetLlcIndexOffset);
						c.EfficiencyClass = Marshal.ReadByte(p, NativeMethods.CpuSetEfficiencyClassOffset);
						if (c.Group < groupOffset.Length)
						{
							c.Index = groupOffset[c.Group] + c.Number;
							if (c.Index < total)
							{
								cpus[c.Index] = c;
							}
						}
					}
					offset += size;
				}
			}
			finally
			{
				Marshal.FreeHGlobal(buffer);
			}
			for (int i = 0; i < total; i++)
			{
				if (cpus[i] == null)
				{
					ServiceLog.Warn("CPU Set 信息缺少逻辑处理器 " + i + "，按默认属性处理");
					cpus[i] = new LogicalCpu { Index = i };
				}
			}
			return cpus;
		}

		private static void ReadProcessorRelations(CpuTopology t, int[] groupOffset)
		{
			uint length = 0;
			NativeMethods.GetLogicalProcessorInformationEx(NativeMethods.RelationAll, IntPtr.Zero, ref length);
			if (length == 0)
			{
				throw new Win32Exception(Marshal.GetLastWin32Error(), "GetLogicalProcessorInformationEx 查询长度失败");
			}
			IntPtr buffer = Marshal.AllocHGlobal((int)length);
			try
			{
				if (!NativeMethods.GetLogicalProcessorInformationEx(NativeMethods.RelationAll, buffer, ref length))
				{
					throw new Win32Exception(Marshal.GetLastWin32Error(), "GetLogicalProcessorInformationEx 失败");
				}
				List<int[]> cores = new List<int[]>();
				List<int> l2Sizes = new List<int>();
				List<int> l3Sizes = new List<int>();
				int offset = 0;
				while (offset + 8 <= (int)length)
				{
					IntPtr p = buffer + offset;
					int relationship = Marshal.ReadInt32(p, 0);
					int size = Marshal.ReadInt32(p, 4);
					if (size <= 0)
					{
						break;
					}
					if (relationship == NativeMethods.RelationProcessorCore)
					{
						List<int> lps = ReadGroupMasks(p, NativeMethods.SlpiProcGroupCountOffset, NativeMethods.SlpiProcGroupMaskOffset, groupOffset, t.Cpus.Length);
						for (int k = 0; k < lps.Count; k++)
						{
							LogicalCpu c = t.Cpus[lps[k]];
							c.CoreId = cores.Count;
							c.SmtIndex = k;
						}
						// 只看当前实际启用的线程数：BIOS 关闭超线程后每核只剩 1 个逻辑处理器
						if (lps.Count > 1)
						{
							t.SmtActive = true;
						}
						cores.Add(lps.ToArray());
					}
					else if (relationship == NativeMethods.RelationCache)
					{
						byte level = Marshal.ReadByte(p, NativeMethods.SlpiCacheLevelOffset);
						int type = Marshal.ReadInt32(p, NativeMethods.SlpiCacheTypeOffset);
						if ((level == 2 || level == 3) && (type == NativeMethods.CacheUnified || type == NativeMethods.CacheData))
						{
							int sizeKB = Marshal.ReadInt32(p, NativeMethods.SlpiCacheSizeOffset) / 1024;
							List<int> sizes = level == 2 ? l2Sizes : l3Sizes;
							int id = sizes.Count;
							sizes.Add(sizeKB);
							foreach (int index in ReadGroupMasks(p, NativeMethods.SlpiCacheGroupCountOffset, NativeMethods.SlpiCacheGroupMaskOffset, groupOffset, t.Cpus.Length))
							{
								if (level == 2)
								{
									t.Cpus[index].L2Id = id;
								}
								else
								{
									t.Cpus[index].L3Id = id;
								}
							}
						}
					}
					offset += size;
				}
				t.Cores = cores.ToArray();
				t.L2SizeKB = l2Sizes.ToArray();
				t.L3SizeKB = l3Sizes.ToArray();
			}
			finally
			{
				Marshal.FreeHGlobal(buffer);
			}
		}

		private static List<int> ReadGroupMasks(IntPtr record, int groupCountOffset, int maskOffset, int[] groupOffset, int total)
		{
			List<int> result = new List<int>();
			int groupCount = (ushort)Marshal.ReadInt16(record, groupCountOffset);
			if (groupCount == 0)
			{
				groupCount = 1;
			}
			for (int g = 0; g < groupCount; g++)
			{
				IntPtr affinity = record + maskOffset + g * NativeMethods.GroupAffinitySize;
				ulong mask = (ulong)Marshal.ReadInt64(affinity, 0);
				int group = (ushort)Marshal.ReadInt16(affinity, 8);
				if (group >= groupOffset.Length)
				{
					continue;
				}
				for (int bit = 0; bit < 64; bit++)
				{
					if (((mask >> bit) & 1UL) != 0)
					{
						int index = groupOffset[group] + bit;
						if (index < total)
						{
							result.Add(index);
						}
					}
				}
			}
			return result;
		}

		private static void ReadModel(CpuTopology t)
		{
			using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
			{
				if (key == null)
				{
					return;
				}
				t.Brand = ((key.GetValue("ProcessorNameString") as string) ?? "").Trim();
				t.Vendor = ((key.GetValue("VendorIdentifier") as string) ?? "").Trim();
				string identifier = (key.GetValue("Identifier") as string) ?? "";
				Match m = Regex.Match(identifier, @"Family\s+(\d+)\s+Model\s+(\d+)\s+Stepping\s+(\d+)");
				if (m.Success)
				{
					t.Family = int.Parse(m.Groups[1].Value);
					t.Model = int.Parse(m.Groups[2].Value);
					t.Stepping = int.Parse(m.Groups[3].Value);
				}
			}
			PlatformInfo info = LookupPlatform(t.Family, t.Model);
			t.Platform = info.Name;
			t.PArch = info.PArch;
			t.EArch = info.EArch;
			t.LpeArch = info.LpeArch;
		}

		/// <summary>
		/// 平台登记：名称、各类核心微架构，以及读不到 HWP 时使用的典型容量比（小核 / P 核）。
		/// 容量比 = (小核最高频率 / 100MHz) ÷ (P 核最高频率 / intel_pstate 的 P 核每单位频率)，HWP 性能单位在两类核心间按性能对齐：
		/// ADL/RPL 按 3.5GHz÷4.7GHz、4.3GHz÷5.8GHz（单位 78.741MHz）分别约 0.586、0.584，取 0.58；MTL 按 3.8/2.5GHz÷4.8GHz（单位 80MHz）约 0.63/0.42；
		/// LNL 按 3.7GHz÷4.8GHz（单位 86.957MHz）约 0.67；ARL-H 按 4.5/2.5GHz÷5.4GHz 约 0.72/0.40；ARL-S 按 4.6GHz÷5.7GHz 约 0.70。
		/// 有 HWP 数据时一律以实测为准，这里只作后备。
		/// </summary>
		private static PlatformInfo LookupPlatform(int family, int model)
		{
			if (family == 6)
			{
				switch (model)
				{
				case 0x97:
					return new PlatformInfo("Alder Lake-S（12 代）", "Golden Cove", "Gracemont", "-", 0.58, 0.0);
				case 0x9A:
					return new PlatformInfo("Alder Lake-P/H/U（12 代）", "Golden Cove", "Gracemont", "-", 0.58, 0.0);
				case 0xBE:
					return new PlatformInfo("Alder Lake-N", "-", "Gracemont", "-", 0.0, 0.0);
				case 0xB7:
				case 0xBF:
					return new PlatformInfo("Raptor Lake-S/HX（13/14 代）", "Raptor Cove", "Gracemont", "-", 0.58, 0.0);
				case 0xBA:
					return new PlatformInfo("Raptor Lake-P/H/U（13 代）", "Raptor Cove", "Gracemont", "-", 0.58, 0.0);
				case 0xAA:
				case 0xAC:
					return new PlatformInfo("Meteor Lake（Core Ultra 100）", "Redwood Cove", "Crestmont", "Crestmont LP", 0.63, 0.42);
				case 0xB5:
					return new PlatformInfo("Arrow Lake-U（Core Ultra 200U）", "Redwood Cove", "Crestmont", "Crestmont LP", 0.63, 0.42);
				case 0xC5:
					return new PlatformInfo("Arrow Lake-H（Core Ultra 200H）", "Lion Cove", "Skymont", "Skymont LP", 0.72, 0.40);
				case 0xC6:
					return new PlatformInfo("Arrow Lake-S/HX（Core Ultra 200S/HX）", "Lion Cove", "Skymont", "-", 0.70, 0.0);
				case 0xBD:
					// Lunar Lake 的小核在低功耗岛上、没有 L3，按 LPE 归类
					return new PlatformInfo("Lunar Lake（Core Ultra 200V）", "Lion Cove", "-", "Skymont", 0.0, 0.67);
				case 0xCC:
					return new PlatformInfo("Panther Lake（Core Ultra 300）", "Cougar Cove", "Darkmont", "Darkmont LP", 0.72, 0.40);
				case 0xD5:
					return new PlatformInfo("Wildcat Lake", "Cougar Cove", "Darkmont", "Darkmont LP", 0.72, 0.40);
				}
			}
			else if (family == 18 && (model == 0x01 || model == 0x03))
			{
				return new PlatformInfo("Nova Lake", "Coyote Cove", "Arctic Wolf", "Arctic Wolf LP", 0.70, 0.40);
			}
			return new PlatformInfo("未登记型号", "?", "?", "?", 0.70, 0.40);
		}

		private sealed class PlatformInfo
		{
			public readonly string Name;

			public readonly string PArch;

			public readonly string EArch;

			public readonly string LpeArch;

			public readonly double ERatio;

			public readonly double LpeRatio;

			public PlatformInfo(string name, string pArch, string eArch, string lpeArch, double eRatio, double lpeRatio)
			{
				Name = name;
				PArch = pArch;
				EArch = eArch;
				LpeArch = lpeArch;
				ERatio = eRatio;
				LpeRatio = lpeRatio;
			}
		}

		private static void ReadBaseMhz(CpuTopology t)
		{
			if (t.GroupCount != 1 || t.Cpus.Length == 0)
			{
				return;
			}
			int count = t.Cpus.Length;
			int size = count * NativeMethods.ProcessorPowerInformationSize;
			IntPtr buffer = Marshal.AllocHGlobal(size);
			try
			{
				uint status = NativeMethods.CallNtPowerInformation(NativeMethods.ProcessorInformation, IntPtr.Zero, 0, buffer, (uint)size);
				if (status != 0)
				{
					ServiceLog.Warn("CallNtPowerInformation(ProcessorInformation) 失败：0x" + status.ToString("X8"));
					return;
				}
				for (int i = 0; i < count; i++)
				{
					IntPtr p = buffer + i * NativeMethods.ProcessorPowerInformationSize;
					int number = Marshal.ReadInt32(p, 0);
					uint maxMhz = (uint)Marshal.ReadInt32(p, NativeMethods.ProcessorPowerInformationMaxMhzOffset);
					if (number >= 0 && number < count)
					{
						t.Cpus[number].BaseMhz = maxMhz;
					}
				}
			}
			finally
			{
				Marshal.FreeHGlobal(buffer);
			}
		}

		private static void ReadCpuidAndHwp(CpuTopology t, Ols ols)
		{
			if (t.GroupCount != 1 || t.Cpus.Length > 64)
			{
				ServiceLog.Info("多处理器组系统，跳过按逻辑处理器的 CPUID/MSR 读取");
				return;
			}
			if (ols.IsCpuid() == 0)
			{
				return;
			}
			uint eax = 0;
			uint ebx = 0;
			uint ecx = 0;
			uint edx = 0;
			if (ols.Cpuid(0, ref eax, ref ebx, ref ecx, ref edx) == 0)
			{
				return;
			}
			uint maxLeaf = eax;
			t.CpuidAvailable = true;
			if (maxLeaf >= 7 && ols.Cpuid(7, ref eax, ref ebx, ref ecx, ref edx) != 0)
			{
				t.HybridFlag = ((edx >> 15) & 1) != 0;
			}
			if (maxLeaf >= 6 && ols.Cpuid(6, ref eax, ref ebx, ref ecx, ref edx) != 0)
			{
				t.HwpSupported = ((eax >> 7) & 1) != 0;
			}
			bool msr = ols.IsMsr() != 0;
			foreach (LogicalCpu c in t.Cpus)
			{
				UIntPtr mask = (UIntPtr)(1UL << c.Number);
				if (maxLeaf >= 0x1A && ols.CpuidTx(0x1A, ref eax, ref ebx, ref ecx, ref edx, mask) != 0)
				{
					c.CpuidCoreType = (int)(eax >> 24);
				}
				if (t.HwpSupported && msr)
				{
					uint lo = 0;
					uint hi = 0;
					if (ols.RdmsrTx(MsrHwpCapabilities, ref lo, ref hi, mask) != 0)
					{
						c.HighestPerf = (int)(lo & 0xFF);
						c.GuaranteedPerf = (int)((lo >> 8) & 0xFF);
						c.EfficientPerf = (int)((lo >> 16) & 0xFF);
						c.LowestPerf = (int)((lo >> 24) & 0xFF);
					}
				}
				if (msr)
				{
					uint lo = 0;
					uint hi = 0;
					if (ols.RdmsrTx(MsrTurboRatioLimit, ref lo, ref hi, mask) != 0)
					{
						c.TurboRatio = (int)(lo & 0xFF);
					}
				}
			}
			bool all = t.Cpus.Length > 0;
			foreach (LogicalCpu c in t.Cpus)
			{
				all &= c.HighestPerf > 0;
			}
			t.HwpRead = all;
		}

		private static void Classify(CpuTopology t)
		{
			byte maxClass = 0;
			foreach (LogicalCpu c in t.Cpus)
			{
				if (c.EfficiencyClass > maxClass)
				{
					maxClass = c.EfficiencyClass;
				}
			}
			foreach (LogicalCpu c in t.Cpus)
			{
				bool isCore;
				if (c.CpuidCoreType == CpuidCoreTypeCore)
				{
					isCore = true;
				}
				else if (c.CpuidCoreType == CpuidCoreTypeAtom)
				{
					isCore = false;
				}
				else
				{
					isCore = c.EfficiencyClass == maxClass;
				}
				// 与 intel_pstate hybrid_has_l3 一致：没有 L3 的 Atom 核视为 LPE（低功耗岛）
				c.Kind = isCore ? CoreKind.Performance : (c.HasL3 ? CoreKind.Efficient : CoreKind.LowPowerEfficient);
			}
			HashSet<CoreKind> kinds = new HashSet<CoreKind>();
			foreach (LogicalCpu c in t.Cpus)
			{
				kinds.Add(c.Kind);
			}
			t.Hybrid = kinds.Count > 1;
			t.CoreKinds = new CoreKind[t.Cores.Length];
			for (int i = 0; i < t.Cores.Length; i++)
			{
				int[] lps = t.Cores[i];
				CoreKind kind = lps.Length > 0 ? t.Cpus[lps[0]].Kind : CoreKind.Performance;
				t.CoreKinds[i] = kind;
				switch (kind)
				{
				case CoreKind.Performance:
					t.PCores++;
					t.PThreads += lps.Length;
					break;
				case CoreKind.Efficient:
					t.ECores++;
					t.EThreads += lps.Length;
					break;
				default:
					t.LpeCores++;
					t.LpeThreads += lps.Length;
					break;
				}
			}
		}

		private static void ComputeCapacity(CpuTopology t)
		{
			if (t.Cpus.Length == 0)
			{
				return;
			}
			if (t.HwpRead)
			{
				int max = 0;
				foreach (LogicalCpu c in t.Cpus)
				{
					max = Math.Max(max, c.HighestPerf);
				}
				foreach (LogicalCpu c in t.Cpus)
				{
					c.Capacity = (int)Math.Round(1024.0 * c.HighestPerf / max);
				}
				t.CapacityKnown = true;
				t.CapacitySource = "HWP_CAPABILITIES（MSR 0x771）最高性能";
			}
			else if (!t.Hybrid)
			{
				t.CapacityKnown = true;
				t.CapacitySource = "非混合架构，统一 1024";
			}
			else
			{
				// 读不到 HWP（WinRing0 不可用）：Windows 报告的基准频率在各类核心上相同，不能反映强弱，按平台典型容量比
				PlatformInfo info = LookupPlatform(t.Family, t.Model);
				double eRatio = info.ERatio > 0.0 ? info.ERatio : info.LpeRatio;
				double lpeRatio = info.LpeRatio > 0.0 ? info.LpeRatio : info.ERatio;
				foreach (LogicalCpu c in t.Cpus)
				{
					double ratio = c.Kind == CoreKind.Performance ? 1.0 : (c.Kind == CoreKind.Efficient ? eRatio : lpeRatio);
					c.Capacity = (int)Math.Round(1024.0 * ratio);
				}
				t.CapacityKnown = eRatio > 0.0;
				t.CapacitySource = "未读到 HWP，按平台典型容量比估算（E " + eRatio.ToString("F2") + "，LPE " + lpeRatio.ToString("F2") + "）";
			}
			t.SmallCapacityMax = 0;
			foreach (LogicalCpu c in t.Cpus)
			{
				switch (c.Kind)
				{
				case CoreKind.Performance:
					t.PCapacity = Math.Max(t.PCapacity, c.Capacity);
					break;
				case CoreKind.Efficient:
					t.ECapacity = Math.Max(t.ECapacity, c.Capacity);
					break;
				default:
					t.LpeCapacity = Math.Max(t.LpeCapacity, c.Capacity);
					break;
				}
				if (c.Kind != CoreKind.Performance)
				{
					t.SmallCapacityMax = Math.Max(t.SmallCapacityMax, c.Capacity);
				}
			}
		}

		/// <summary>
		/// 各逻辑处理器的最高频率，即频率不变性的分母（Linux arch_set_cpu_capacity 的 cap_freq）：
		/// · HWP 最高性能 × 每单位频率，每单位频率同 intel_pstate hwp_get_cpu_scaling：非混合架构 100MHz；
		///   登记了 P 核单位的混合架构型号（hybrid_scaling_factor：ADL/RPL 78.741MHz、MTL 80MHz、LNL 86.957MHz）P 核用它、小核（Atom 类型）100MHz；
		///   其它混合架构型号（如 Arrow Lake）每个核心各按 ACPI CPPC 的标称频率 ÷ 标称性能（intel_pstate_cppc_get_scaling），小核也不是 100MHz
		///   （ARL-S 小核约 71.1MHz）。这里用 Windows 报告的标称频率 ÷ HWP 保证性能代替，取不到时该逻辑处理器只看睿频倍频；
		/// · 单核睿频倍频（MSR_TURBO_RATIO_LIMIT[7:0]，在该逻辑处理器上读取）× 100MHz，低于标称频率的读数不用（intel_pstate core_get_turbo_pstate）；
		///   Arrow Lake 在小核上读到的也是 P 核的倍频，只能当上限；
		/// 两者都有时取较小者，只有一个时用它，都没有时为 0（该逻辑处理器不做频率缩放，按满频计）。
		/// 不能用观测到的 % Processor Performance 最大值自校准：近乎空闲的采样间隔里该计数器会远超实际上限，缩放被压低，小核满载也算不到放不下。
		/// </summary>
		private static void ComputeMaxFrequency(CpuTopology t)
		{
			int pScalingKhz = HybridScalingKhz(t.Family, t.Model);
			bool nominal = t.Hybrid && pScalingKhz == 0;
			bool anyHwp = false;
			bool anyTurbo = false;
			bool anyUnknown = false;
			foreach (LogicalCpu c in t.Cpus)
			{
				int unitKhz = !t.Hybrid ? CoreScalingKhz : (nominal ? NominalScalingKhz(c) : (c.Kind == CoreKind.Performance ? pScalingKhz : CoreScalingKhz));
				uint byHwp = c.HighestPerf > 0 && unitKhz > 0 ? (uint)((long)c.HighestPerf * unitKhz / 1000) : 0;
				uint byTurbo = c.TurboRatio > 0 ? (uint)(c.TurboRatio * 100) : 0;
				if (byTurbo > 0 && c.BaseMhz > 0 && byTurbo < c.BaseMhz)
				{
					byTurbo = 0;
				}
				c.MaxMhz = byHwp > 0 && byTurbo > 0 ? Math.Min(byHwp, byTurbo) : Math.Max(byHwp, byTurbo);
				anyHwp |= byHwp > 0;
				anyTurbo |= byTurbo > 0;
				anyUnknown |= c.MaxMhz == 0;
			}
			string unit = "每单位频率（" + (!t.Hybrid ? "100MHz" :
				(nominal ? "未登记型号按标称频率 ÷ HWP 保证性能：" + NominalUnitText(t) : "P 核 " + (pScalingKhz / 1000.0).ToString("0.###") + "MHz、小核 100MHz")) + "）";
			if (anyHwp && anyTurbo)
			{
				t.MaxFreqSource = "HWP 最高性能 × " + unit + "与单核睿频倍频 × 100MHz（MSR 0x1AD）取较小者";
			}
			else if (anyHwp)
			{
				t.MaxFreqSource = "HWP 最高性能 × " + unit;
			}
			else if (anyTurbo)
			{
				t.MaxFreqSource = "单核睿频倍频 × 100MHz（MSR 0x1AD）";
			}
			else
			{
				t.MaxFreqSource = "未知（读不到 HWP 与睿频倍频），不做频率缩放，按满频计";
				return;
			}
			if (anyUnknown)
			{
				t.MaxFreqSource += "；部分逻辑处理器未知，这些按满频计";
			}
		}

		/// <summary>按标称频率 ÷ HWP 保证性能算出的每单位频率（kHz，取整同 intel_pstate_cppc_get_scaling），取不到时为 0。</summary>
		private static int NominalScalingKhz(LogicalCpu c)
		{
			return c.BaseMhz > 0 && c.GuaranteedPerf > 0 ? (int)(c.BaseMhz * 1000L / c.GuaranteedPerf) : 0;
		}

		/// <summary>各类核心按标称频率算出的每单位频率（取该类第一个算得出的逻辑处理器），状态输出用。</summary>
		private static string NominalUnitText(CpuTopology t)
		{
			List<string> parts = new List<string>();
			foreach (CoreKind kind in new[] { CoreKind.Performance, CoreKind.Efficient, CoreKind.LowPowerEfficient })
			{
				foreach (LogicalCpu c in t.Cpus)
				{
					int khz = c.Kind == kind ? NominalScalingKhz(c) : 0;
					if (khz > 0)
					{
						parts.Add(KindName(kind) + " 核 " + (khz / 1000.0).ToString("0.###") + "MHz");
						break;
					}
				}
			}
			return parts.Count > 0 ? string.Join("、", parts) : "取不到";
		}

		/// <summary>混合架构 P 核的 HWP 性能单位（kHz），即 intel_pstate 的 intel_hybrid_scaling_factor 表；未登记的型号返回 0。</summary>
		private static int HybridScalingKhz(int family, int model)
		{
			if (family != 6)
			{
				return 0;
			}
			switch (model)
			{
			case 0x97:
			case 0x9A:
			case 0xB7:
			case 0xBA:
			case 0xBF:
				return 78741;
			case 0xAA:
				return 80000;
			case 0xBD:
				return 86957;
			default:
				return 0;
			}
		}

		/// <summary>各类核心的最高频率（MHz），没有该类核心或未知时为 0。</summary>
		public uint MaxMhzOf(CoreKind kind)
		{
			uint max = 0;
			foreach (LogicalCpu c in Cpus)
			{
				if (c.Kind == kind && c.MaxMhz > max)
				{
					max = c.MaxMhz;
				}
			}
			return max;
		}

		/// <summary>
		/// 按共享的 L2 把小核分簇（E 簇在前、LPE 簇在后，各按首个逻辑处理器排序），并指定后台簇：
		/// 同时有 E 簇与 LPE 簇时 LPE 簇是后台簇（没有 L3，后台流量不进 P/E 共享的 L3）；
		/// 否则 E 簇不少于 2 个时最后一个 E 簇是后台簇；只有一个小核簇时不区分。
		/// </summary>
		private static void BuildClusters(CpuTopology t)
		{
			t.ClusterOfCpu = new int[t.Cpus.Length];
			Dictionary<string, List<int>> groups = new Dictionary<string, List<int>>();
			List<string> order = new List<string>();
			for (int i = 0; i < t.Cpus.Length; i++)
			{
				t.ClusterOfCpu[i] = -1;
				LogicalCpu c = t.Cpus[i];
				if (c.Kind == CoreKind.Performance)
				{
					continue;
				}
				// 没有 L2 信息的小核按类型归为一组
				string key = c.Kind + "|" + c.L2Id;
				List<int> lps;
				if (!groups.TryGetValue(key, out lps))
				{
					lps = new List<int>();
					groups.Add(key, lps);
					order.Add(key);
				}
				lps.Add(i);
			}
			order.Sort((a, b) =>
			{
				LogicalCpu ca = t.Cpus[groups[a][0]];
				LogicalCpu cb = t.Cpus[groups[b][0]];
				int kind = ca.Kind.CompareTo(cb.Kind);
				return kind != 0 ? kind : ca.Index.CompareTo(cb.Index);
			});
			List<CacheCluster> clusters = new List<CacheCluster>();
			int eCount = 0;
			int lpeCount = 0;
			foreach (string key in order)
			{
				List<int> lps = groups[key];
				LogicalCpu first = t.Cpus[lps[0]];
				HashSet<int> cores = new HashSet<int>();
				int capacity = 0;
				foreach (int lp in lps)
				{
					cores.Add(t.Cpus[lp].CoreId);
					capacity += t.Cpus[lp].Capacity;
					t.ClusterOfCpu[lp] = clusters.Count;
				}
				CacheCluster cluster = new CacheCluster
				{
					Index = clusters.Count,
					Kind = first.Kind,
					L2Id = first.L2Id,
					L3Id = first.L3Id,
					Lps = lps.ToArray(),
					Cores = cores.Count,
					L2SizeKB = first.L2Id >= 0 && first.L2Id < t.L2SizeKB.Length ? t.L2SizeKB[first.L2Id] : 0,
					Capacity = capacity
				};
				if (first.Kind == CoreKind.Efficient)
				{
					cluster.Name = "E" + eCount++;
				}
				else
				{
					cluster.Name = "LPE" + lpeCount++;
				}
				clusters.Add(cluster);
			}
			if (eCount > 0 && lpeCount > 0)
			{
				foreach (CacheCluster c in clusters)
				{
					c.Background = c.Kind == CoreKind.LowPowerEfficient;
				}
			}
			else if (eCount >= 2)
			{
				clusters[eCount - 1].Background = true;
			}
			t.SmallClusters = clusters.ToArray();
		}

		/// <summary>缓存层级概要：P 核每核 L2、各小核簇的 L2 与 L3 归属。</summary>
		public string DescribeCaches()
		{
			StringBuilder sb = new StringBuilder();
			int pL2 = 0;
			HashSet<int> pL2Ids = new HashSet<int>();
			foreach (LogicalCpu c in Cpus)
			{
				if (c.Kind == CoreKind.Performance && c.L2Id >= 0 && pL2Ids.Add(c.L2Id) && c.L2Id < L2SizeKB.Length)
				{
					pL2 = Math.Max(pL2, L2SizeKB[c.L2Id]);
				}
			}
			if (PCores > 0)
			{
				sb.AppendLine("P 核：" + PCores + " 核各自独享 L2" + (pL2 > 0 ? " " + pL2 + "KB" : "") + "（共 " + pL2Ids.Count + " 个 L2）");
			}
			foreach (CacheCluster c in SmallClusters)
			{
				sb.AppendLine(c.Name + " 簇：" + CpuTopology.KindName(c.Kind) + " " + c.Cores + " 核共享 L2" + (c.L2Id >= 0 ? " #" + c.L2Id : "（未报告）") +
					(c.L2SizeKB > 0 ? " " + c.L2SizeKB + "KB" : "") + "，逻辑处理器 " + RangeText(c.Lps) + "，容量 " + c.Capacity +
					"，" + (c.L3Id >= 0 ? "L3 #" + c.L3Id : "没有 L3") + (c.Background ? "，后台簇（后台服务与 L3 高缺失线程优先）" : ""));
			}
			for (int i = 0; i < L3SizeKB.Length; i++)
			{
				StringBuilder kinds = new StringBuilder();
				foreach (CoreKind kind in new[] { CoreKind.Performance, CoreKind.Efficient, CoreKind.LowPowerEfficient })
				{
					foreach (LogicalCpu c in Cpus)
					{
						if (c.L3Id == i && c.Kind == kind)
						{
							kinds.Append(kinds.Length > 0 ? "/" : "").Append(KindName(kind));
							break;
						}
					}
				}
				sb.AppendLine("L3 #" + i + "：" + L3SizeKB[i] + "KB，" + kinds + " 共享");
			}
			return sb.ToString().TrimEnd();
		}

		private static string RangeText(int[] lps)
		{
			if (lps.Length == 0)
			{
				return "-";
			}
			bool contiguous = true;
			for (int i = 1; i < lps.Length; i++)
			{
				contiguous &= lps[i] == lps[i - 1] + 1;
			}
			return contiguous && lps.Length > 1 ? lps[0] + "-" + lps[lps.Length - 1] : string.Join(",", lps);
		}

		/// <summary>重新读取各逻辑处理器当前的停放（Parked）状态，用于状态输出。</summary>
		public bool[] ReadParked()
		{
			bool[] parked = new bool[Cpus.Length];
			uint length;
			NativeMethods.GetSystemCpuSetInformation(IntPtr.Zero, 0, out length, IntPtr.Zero, 0);
			if (length == 0)
			{
				return parked;
			}
			IntPtr buffer = Marshal.AllocHGlobal((int)length);
			try
			{
				if (!NativeMethods.GetSystemCpuSetInformation(buffer, length, out length, IntPtr.Zero, 0))
				{
					return parked;
				}
				Dictionary<uint, int> byId = new Dictionary<uint, int>();
				foreach (LogicalCpu c in Cpus)
				{
					byId[c.CpuSetId] = c.Index;
				}
				int offset = 0;
				while (offset + 8 <= (int)length)
				{
					IntPtr p = buffer + offset;
					int size = Marshal.ReadInt32(p, 0);
					if (size <= 0)
					{
						break;
					}
					if (Marshal.ReadInt32(p, 4) == 0)
					{
						uint id = (uint)Marshal.ReadInt32(p, NativeMethods.CpuSetIdOffset);
						int index;
						if (byId.TryGetValue(id, out index))
						{
							parked[index] = (Marshal.ReadByte(p, NativeMethods.CpuSetFlagsOffset) & NativeMethods.CpuSetFlagParked) != 0;
						}
					}
					offset += size;
				}
			}
			finally
			{
				Marshal.FreeHGlobal(buffer);
			}
			return parked;
		}

		public static string KindName(CoreKind kind)
		{
			switch (kind)
			{
			case CoreKind.Performance:
				return "P";
			case CoreKind.Efficient:
				return "E";
			default:
				return "LPE";
			}
		}

		public string RegimeName
		{
			get
			{
				if (!Hybrid)
				{
					return "非混合架构（不启用混合调度）";
				}
				return "能效调度：未过载时平衡/能效模式按小核优先填充、性能模式按能耗模型放置，过载时只做 misfit 迁移与小核过载均衡" +
					(SmtActive ? "；超线程开启时 P 核按物理核作为一个性能域，按物理核占用（至少一个超线程在运行的时间）判断过载" : "");
			}
		}

		public string Describe()
		{
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("处理器：" + (Brand.Length > 0 ? Brand : "未知") + "（Family " + Family + " Model 0x" + Model.ToString("X2") + " Stepping " + Stepping + "，" + Platform + "）");
			sb.AppendLine("微架构：P " + PArch + "，E " + EArch + "，LPE " + LpeArch);
			sb.AppendLine("拓扑：逻辑处理器 " + Cpus.Length + "，处理器组 " + GroupCount + "，混合架构 " + (Hybrid ? "是" : "否") + "，超线程 " + (SmtActive ? "开启" : "关闭"));
			sb.AppendLine("核心：P " + PCores + " 核/" + PThreads + " 线程，E " + ECores + " 核/" + EThreads + " 线程，LPE " + LpeCores + " 核/" + LpeThreads + " 线程");
			sb.AppendLine("调度体制：" + RegimeName);
			sb.AppendLine("CPUID：" + (CpuidAvailable ? "可用" : "不可用") + "，Hybrid 标志 " + (HybridFlag ? "1" : "0") + "，HWP " + (HwpSupported ? "支持" : "不支持/未知") + "，HWP 能力读取 " + (HwpRead ? "成功" : "未完成"));
			sb.AppendLine("容量来源：" + CapacitySource);
			sb.AppendLine("最高频率（频率不变性的分母）：P " + MhzText(MaxMhzOf(CoreKind.Performance)) + "，E " + MhzText(MaxMhzOf(CoreKind.Efficient)) +
				"，LPE " + MhzText(MaxMhzOf(CoreKind.LowPowerEfficient)) + "；来源：" + MaxFreqSource);
			sb.Append("各类核心容量（最大核心满频 = 1024）：P " + PCapacity + "，E " + RatioText(ECapacity) + "，LPE " + RatioText(LpeCapacity));
			return sb.ToString();
		}

		private static string MhzText(uint mhz)
		{
			return mhz > 0 ? mhz + "MHz" : "-";
		}

		private string RatioText(int capacity)
		{
			if (capacity <= 0)
			{
				return "-";
			}
			return PCapacity > 0 ? capacity + "（相当于 P 核的 " + (100.0 * capacity / PCapacity).ToString("F0") + "%）" : capacity.ToString();
		}
	}
}
