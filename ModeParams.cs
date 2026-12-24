namespace HybridCoreSched
{
	internal enum SchedMode
	{
		Performance,
		Balanced,
		Efficiency
	}

	internal enum PlaceReason
	{
		None,

		/// <summary>单个线程的需求超过小核的填充上限（放不进小核，对应 task_fits_cpu 不成立）。</summary>
		Misfit,

		/// <summary>线程本身放得进小核，但所有小核簇都已填到上限（小核已满，溢出到 P 核）；前台程序的线程才单独按它提升，其余见 Crowded。</summary>
		Spill,

		/// <summary>性能模式下能耗模型判定放在 P 核能量更低（find_energy_efficient_cpu）。</summary>
		Energy,

		/// <summary>过载时所在小核过载而 P 核有空余，按负载均衡迁走需求最大的线程（前台程序的线程，与能效模式）。</summary>
		Overload,

		/// <summary>小核全忙（全部小核同时在忙的时间占比达到 PolicyEngine.FullRatio）时，从每个小核簇分流出去的需求最大的后台线程（见 PolicyEngine.Relieves）。</summary>
		Crowded,

		/// <summary>配置 alwaysBig 指定的进程。</summary>
		AlwaysBig,

		/// <summary>应在小核，但 Windows 持续把它放在 P 核：收回到一个小核簇。</summary>
		Pack,

		/// <summary>缓存局部性：需求较大的小核线程限定在一个小核簇（共享 L2），不随 Windows 在簇之间来回换。</summary>
		Locality,

		/// <summary>有前台关键线程时，非前台进程跑到过关键线程主核上的线程避开主核（全部核心去掉主核，见 Placement.Fence）。</summary>
		Fence
	}

	internal enum ReleaseKind
	{
		/// <summary>判定不再需要该放置，或换到了不做这种限定的模式。</summary>
		Decision,

		/// <summary>过载时，放到 P 核的线程需求能放回原来的小核、小核类不忙，且按未过载时的规则也不再需要 P 核（DecideOverutilized）。</summary>
		Overutilized,

		/// <summary>长时间不运行。</summary>
		Idle,

		/// <summary>小核类负载升高或线程在小核上排队等待，放开限定在簇里的线程（软限定的线程需要 P 核时也只因此放开）。</summary>
		Pressure,

		/// <summary>硬限定在簇里的线程需要 P 核，但提升还没到期或 P 核放不下：先放开交给 Windows（目标保留，到期照常提升）。</summary>
		NeedBig,

		/// <summary>放置后线程并没有跑到目标核心上（程序设置了硬亲和性等）。</summary>
		Ineffective,

		/// <summary>进程被加入排除列表，或线程的实时优先级运行占比过半。</summary>
		Excluded,

		/// <summary>前台进程有关键线程、又在大量用 P 核（打游戏）时，其它进程的线程不放到 P 核：已放在 P 核的交还，限定在小核簇里又要 P 核的放开，都交给 Windows。</summary>
		Yield,

		Count
	}

	/// <summary>各调度模式的放置规则与迟滞参数；只适用于部分模式的参数，在其它模式里不设（为 0）。</summary>
	internal sealed class ModeParams
	{
		/// <summary>前台程序以外的线程（后台服务与不在前台的程序）的小核填充上限：小核放到 80%（fits_capacity）才考虑 P 核。</summary>
		public const double BackgroundFillRatio = 0.8;

		/// <summary>
		/// P 核放置连续不运行超过该时间才回收：对应 Linux 的 util_est 跨睡眠保留，线程下次运行直接回到 P 核；
		/// 不再需要的放置在它下次运行时按需求交还。
		/// </summary>
		public const double BigIdleReleaseMs = 30000.0;

		/// <summary>
		/// 交互线程的小核簇硬限定（只有能效模式做）连续不运行超过该时间就回收：空闲这么久 L2 已被别的线程挤掉，限定没有缓存收益，
		/// 醒来时仍锁在小核上的话，突发负载只能挤在小核上等决策层提升。
		/// </summary>
		public const double SmallIdleReleaseMs = 1000.0;

		/// <summary>软限定（簇 + P 核）连续不运行超过该时间才回收：它含全部 P 核，醒来不受限；空闲 1 秒就放开的话，周期性醒来的线程会被反复限定、回收。</summary>
		public const double SoftIdleReleaseMs = 30000.0;

		/// <summary>后台线程（会话 0 服务）的小核簇硬限定（只有能效模式做）连续不运行超过该时间才回收：周期性突发直接在原簇里跑，不反复限定、放开。</summary>
		public const double BackgroundSmallIdleReleaseMs = 30000.0;

		/// <summary>避开关键线程主核的放置（Placement.Fence）连续不运行超过该时间才回收：只少一个核，留着没有代价；周期性醒来的线程不反复设置。</summary>
		public const double FenceIdleReleaseMs = 30000.0;

		public SchedMode Mode;

		/// <summary>前台程序的线程按能耗模型放置（性能模式）；否则按小核优先填充。</summary>
		public bool UseEnergyModel;

		/// <summary>能耗模型的核心类型附加代价（intel_pstate hybrid_get_cost：LPE 0、E 1、P 2），按能耗模型放置时才用。</summary>
		public int CostLpe;

		public int CostE;

		public int CostP;

		/// <summary>前台程序的线程的小核填充上限（占单个小核容量的比例），按小核优先填充时才用。</summary>
		public double FillRatio;

		/// <summary>前台程序的线程的提升延迟（未过载 / 过载）。</summary>
		public double PromoteDelayMs;

		public double OverutilizedPromoteDelayMs;

		/// <summary>能耗模型判定 P 核更省时的迁移延迟，按能耗模型放置时才用。</summary>
		public double EnergyDelayMs;

		/// <summary>
		/// 不在前台的用户程序的线程放不进小核时的提升延迟；无穷大表示只有小核全部过载时才提升。平衡模式不等：下载、解压这类一阵一阵的活每阵都从头计时，
		/// 要求连续重 1 秒的话总也凑不够，P 核空着也用不上；打游戏时由“P 核让给前台”拦住它们（PolicyEngine.YieldsP），不靠这个延迟。
		/// </summary>
		public double UnfocusedPromoteDelayMs;

		/// <summary>后台服务（会话 0）的线程放不进小核时的提升延迟；无穷大表示只有小核全部过载时才提升。</summary>
		public double BackgroundPromoteDelayMs;

		/// <summary>
		/// 小核挤满时按“小核全忙的时间占比”把后台线程分流到 P 核（PolicyEngine.Relieves）：前台程序以外、本身放得进小核的线程只这样提升，不看小核的利用率。
		/// 能效模式不这样做，仍是小核全部过载时才提升。
		/// </summary>
		public bool RelieveSmall;

		/// <summary>交还延迟：判定不再需要 P 核并持续该时间后才交还。</summary>
		public double ReleaseDelayMs;

		/// <summary>
		/// 小核簇的限定是硬限定（CPU Set 只含该簇），只有能效模式这样做，用户程序与系统服务都一样。其余模式只做软限定（簇 + P 核）：
		/// 锁在小核上的线程在小核挤满时只能排队，窗口线程突然拖动/缩放、服务突然忙起来，都要等决策层发现。
		/// </summary>
		public bool HardLimit;

		/// <summary>
		/// 做软限定（缓存局部性：簇 + P 核），只有平衡模式做：性能模式（含游戏模式）以性能为先，软限定只会减少 Windows 可用的核心；
		/// 能效模式是硬限定。
		/// </summary>
		public bool SoftLocality;

		/// <summary>把 Windows 持续放在 P 核上的线程收回小核，只有硬限定的模式能做。不收回的模式里，P 核上的线程也不因缓存局部性硬限定到小核。</summary>
		public bool Pack;

		/// <summary>收回小核的迟滞，只在收回小核的模式用。</summary>
		public double PackDelayMs;

		/// <summary>把负载从 P 核移到小核（收回，或从 P 核硬限定到簇）后小核类预计利用率的上限，只在收回小核的模式用。</summary>
		public double PackLimit;

		/// <summary>小核类利用率超过该比例时放开收回的线程，只在收回小核的模式用。</summary>
		public double PackRelease;

		public static ModeParams For(SchedMode mode)
		{
			switch (mode)
			{
			case SchedMode.Performance:
				// 前台程序的线程按 intel_pstate 能耗模型，P 核附加代价与 E 核相同：小核需要更高档位时就放到 P 核；不收回小核，也不做簇限定
				return new ModeParams
				{
					Mode = mode,
					UseEnergyModel = true,
					CostLpe = 0,
					CostE = 1,
					CostP = 1,
					PromoteDelayMs = 0.0,
					OverutilizedPromoteDelayMs = 0.0,
					EnergyDelayMs = 50.0,
					UnfocusedPromoteDelayMs = 200.0,
					BackgroundPromoteDelayMs = 200.0,
					RelieveSmall = true,
					ReleaseDelayMs = 2000.0
				};
			case SchedMode.Efficiency:
				// 前台程序的线程小核放到 80% 才用 P 核；其余线程只在小核全部过载时用 P 核；小核簇的限定是硬限定，Windows 持续放在 P 核上的收回小核
				return new ModeParams
				{
					Mode = mode,
					UseEnergyModel = false,
					FillRatio = 0.8,
					PromoteDelayMs = 200.0,
					OverutilizedPromoteDelayMs = 32.0,
					UnfocusedPromoteDelayMs = double.PositiveInfinity,
					BackgroundPromoteDelayMs = double.PositiveInfinity,
					ReleaseDelayMs = 500.0,
					HardLimit = true,
					Pack = true,
					PackDelayMs = 200.0,
					PackLimit = 0.75,
					PackRelease = 0.85
				};
			default:
			{
				// 前台程序的线程小核放到 60% 就用 P 核（intel_pstate 能耗模型注释：E 核用到 60% 以上才开始用 P 核），放不下时下一轮决策立即提升
				// （Linux 的 misfit 迁移也不另加延迟，PELT 本身已经平滑）；其余线程小核放到 80%，放不进的用户程序同样立即用 P 核、系统服务持续 1 秒才用，
				// 小核挤满时另按全忙的时间占比分流；只做软限定，不收回小核；前台放在哪类核心由电源设置设为“自动”交给 Windows，其余 QoS 首选小核
				return new ModeParams
				{
					Mode = mode,
					UseEnergyModel = false,
					FillRatio = 0.6,
					PromoteDelayMs = 0.0,
					OverutilizedPromoteDelayMs = 0.0,
					UnfocusedPromoteDelayMs = 0.0,
					BackgroundPromoteDelayMs = 1000.0,
					RelieveSmall = true,
					ReleaseDelayMs = 1000.0,
					SoftLocality = true
				};
			}
			}
		}

		public int CostOf(CoreKind kind)
		{
			switch (kind)
			{
			case CoreKind.Performance:
				return CostP;
			case CoreKind.Efficient:
				return CostE;
			default:
				return CostLpe;
			}
		}
	}
}
