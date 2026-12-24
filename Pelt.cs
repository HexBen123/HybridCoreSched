using System;

namespace HybridCoreSched
{
	/// <summary>
	/// PELT（Per-Entity Load Tracking）的连续时间形式，常量与判定式参考 cachyos-linux：
	/// kernel/sched/pelt.c（半衰期 32ms，y^32 = 0.5）、kernel/sched/fair.c（fits_capacity、util_est_update）。
	/// 内核按 1024us 周期做几何级数累加，这里用等价的指数衰减 e^(-t/τ)，τ = 32ms / ln2。
	/// </summary>
	internal static class Pelt
	{
		public const double HalfLifeMs = 32.0;

		public const int Scale = 1024;

		/// <summary>UTIL_EST_MARGIN = SCHED_CAPACITY_SCALE / 100。</summary>
		public const double UtilEstMargin = Scale / 100;

		public static readonly double TauMs = HalfLifeMs / Math.Log(2.0);

		/// <summary>ExpNeg 用展开式的上限：x 小于它时三阶展开的误差不超过 x⁴/24（约 3.4e-8）。</summary>
		private const double FastExpLimit = 0.03;

		/// <summary>经过 dt（PELT 时间）的衰减系数 e^(-dt/τ)；同一段时间上的几个信号共用一次计算（Grow / 直接相乘）。</summary>
		public static double Factor(double dtMs)
		{
			return dtMs > 0.0 ? ExpNeg(dtMs / TauMs) : 1.0;
		}

		/// <summary>
		/// e^(-x)，x ≥ 0。每个 CSwitch 都要算几次：多数运行段与事件间隔不到 1ms，x 很小，这时用三阶泰勒展开代替 Math.Exp 调用；
		/// x 较大（长时间睡眠等）时仍调用 Math.Exp。
		/// </summary>
		public static double ExpNeg(double x)
		{
			return x < FastExpLimit ? 1.0 - x * (1.0 - x * (0.5 - x * (1.0 / 6.0))) : Math.Exp(-x);
		}

		/// <summary>按衰减系数 factor 累加（运行）：以 1024 为渐近值；不运行时直接乘以 factor（纯衰减）。</summary>
		public static double Grow(double value, double factor)
		{
			return value * factor + Scale * (1.0 - factor);
		}

		/// <summary>
		/// 迟到的运行片段对当前值的增量。连续 PELT 是线性滤波（dx/dt = (u - x)/τ），
		/// 运行 durationMs（PELT 时间）、结束于 ageMs 之前的一段输入，在当前时刻贡献 1024·(1 - e^(-d/τ))·e^(-age/τ)。
		/// </summary>
		public static double LateRunGain(double durationMs, double ageMs)
		{
			if (durationMs <= 0.0)
			{
				return 0.0;
			}
			return Scale * (1.0 - ExpNeg(durationMs / TauMs)) * ExpNeg(Math.Max(0.0, ageMs) / TauMs);
		}

		/// <summary>fits_capacity 的比例：利用率低于容量的该比例才算放得下（与 Fits 同一判据）。</summary>
		public const double FitsRatio = 0.8;

		/// <summary>fits_capacity(cap, max)：cap * 1280 &lt; max * 1024，即利用率低于容量的 80%。</summary>
		public static bool Fits(double util, int capacity)
		{
			return Fits(util, (double)capacity);
		}

		/// <summary>同上，容量为非整数（几个逻辑处理器的容量之和等）。</summary>
		public static bool Fits(double util, double capacity)
		{
			return util * 1280.0 < capacity * 1024.0;
		}

		/// <summary>
		/// capacity_greater(cap1, cap2) 的余量：cap1 * 1024 &gt; cap2 * 1078，约 5%。提升到 P 核的线程过载时交还，要求需求加上这份余量仍放得回原来的小核，
		/// 刚好放得下就交还的话，需求在边上起伏时会来回迁移。
		/// </summary>
		public const double CapacityMargin = 1078.0 / 1024.0;

		/// <summary>
		/// util_est_update：任务睡眠出队时更新 EWMA（权重 1/4）。利用率上升时立即跟随；
		/// 与上次估计相差不足 1% 时不更新；任务没有拿到想要的 CPU 时间（runnable 明显高于 util）时不下调。
		/// </summary>
		public static double UpdateUtilEst(double ewma, double dequeued, double runnable)
		{
			if (ewma <= dequeued)
			{
				return dequeued;
			}
			double diff = ewma - dequeued;
			if (diff < UtilEstMargin)
			{
				return ewma;
			}
			if (dequeued + UtilEstMargin < runnable)
			{
				return ewma;
			}
			// ewma = (ewma * 4 - diff) / 4，UTIL_EST_WEIGHT_SHIFT = 2
			return ewma - diff / 4.0;
		}
	}
}
