namespace HybridCoreSched
{
	/// <summary>
	/// 混合架构能耗模型，参考 cachyos-linux：
	/// · drivers/cpufreq/intel_pstate.c hybrid_active_power / hybrid_get_cost：每个 CPU 一个性能域，
	///   4 个性能状态对应容量的 40%/60%/80%/100%（频率值 2..5），代价 = 频率值 + 核心类型附加值（LPE 0、E 1、P 2），
	///   即“LPE 用到 60% 以上才开始用 E，E 用到 60% 以上才开始用 P”；
	/// · include/linux/energy_model.h em_cpu_energy：能量 = 所选状态的代价 × 域内利用率之和，
	///   状态取第一个性能不低于 schedutil 需求（map_util_perf：利用率 × 1.25）的状态，超出时取最高状态；
	/// · kernel/sched/fair.c compute_energy / find_energy_efficient_cpu：放置一个任务的能量增量 = 放入后能量 − 放入前能量。
	/// 容量来自各核 HWP 最高性能，所以各代小核（Gracemont / Crestmont / Skymont / Darkmont）的强弱直接体现在档位上。
	/// </summary>
	internal static class EnergyModel
	{
		public const int StateCount = 4;

		/// <summary>第一个状态的频率值；最高状态的频率值为 FirstFreq + StateCount - 1 = 5。</summary>
		private const int FirstFreq = 2;

		private const int MaxFreq = FirstFreq + StateCount - 1;

		/// <summary>map_util_perf：所需性能 = 利用率 × 该系数（留 25% 余量）。</summary>
		public const double PerfMargin = 1.25;

		/// <summary>性能状态 i 的性能 = 容量 × (2 + i) / 5。</summary>
		public static double StatePerformance(int state, int capacity)
		{
			return capacity * (double)(FirstFreq + state) / MaxFreq;
		}

		/// <summary>状态 state 的代价：频率值（2..5）+ 核心类型附加代价（hybrid_get_cost）。</summary>
		public static int StateCost(int state, int typeCost)
		{
			return FirstFreq + state + typeCost;
		}

		/// <summary>em_pd_get_efficient_state：第一个性能不低于 map_util_perf(util) 的状态。</summary>
		public static int StateOf(double util, int capacity)
		{
			double required = util * PerfMargin;
			for (int i = 0; i < StateCount; i++)
			{
				if (StatePerformance(i, capacity) >= required)
				{
					return i;
				}
			}
			return StateCount - 1;
		}

		/// <summary>em_cpu_energy：代价 × 利用率（利用率不超过容量，对应 busy_time 的 pd_cap 上限）。</summary>
		public static double Energy(double util, int capacity, int typeCost)
		{
			if (util <= 0.0)
			{
				return 0.0;
			}
			double busy = util < capacity ? util : capacity;
			return StateCost(StateOf(util, capacity), typeCost) * busy;
		}

		/// <summary>
		/// 在已有利用率 baseUtil 的域上放入需求 taskUtil 的任务带来的能量增量。放入前后档位相同、也没超过容量时，
		/// 增量就是 单位代价 × 需求，直接这样算：两次能量相减带进的浮点舍入会把本来相等的增量比出大小，“同等能量留在原处”失效。
		/// </summary>
		public static double Delta(double baseUtil, double taskUtil, int capacity, int typeCost)
		{
			double total = baseUtil + taskUtil;
			int state = StateOf(total, capacity);
			if (total <= capacity && StateOf(baseUtil, capacity) == state)
			{
				return StateCost(state, typeCost) * taskUtil;
			}
			return Energy(total, capacity, typeCost) - Energy(baseUtil, capacity, typeCost);
		}
	}
}
