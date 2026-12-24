using System;

namespace HybridCoreSched
{
	// 动态决策层：放置判定（小核优先填充、能耗模型、过载迁移、小核全忙时的分流）与执行前的迟滞判断。
	internal sealed partial class PolicyEngine
	{
		/// <summary>
		/// 判定本轮的目标放置：过载时只做迁移（DecideOverutilized），否则按模式的规则（DecideNormal）；小核全忙时轮到的后台线程分流到 P 核（Relieves）；
		/// 前台进程有关键线程时，其它进程的线程不按负载放到 P 核（YieldsP，alwaysBig 照常）；再按簇的规则修正（FitClusterRules）；
		/// 交给 Windows 的非前台线程跑到过关键线程主核上的，改为避开主核（Fenced）。
		/// 记下目标（迟滞从目标变化时算起）。上次评估后隔了 TargetForgetMs 以上才再运行的未放置线程，旧目标作废。
		/// </summary>
		private Decision Decide(Entry e, double now)
		{
			ThreadState th = e.Thread;
			if (th.Placement == Placement.None && th.TargetSinceMs >= 0.0 && now - th.EvaluatedMs > TargetForgetMs)
			{
				ForgetTarget(th);
			}
			th.EvaluatedMs = now;
			Decision d = _overutilized ? DecideOverutilized(e) : DecideNormal(e, _newLocality);
			if (d.Desired == Placement.Fence)
			{
				// “保持现在的放置”（不允许提升时）对避开主核的线程就是交给 Windows，要不要继续避开在下面判断
				d = Decision.None;
			}
			if (Relieves(e))
			{
				if (d.Desired != Placement.Big)
				{
					d = Decision.None;
					d.Desired = Placement.Big;
					d.Reason = PlaceReason.Crowded;
				}
				d.Relief = true;
			}
			else if (d.Desired == Placement.Big && d.Reason != PlaceReason.AlwaysBig && YieldsP(e))
			{
				// 已在 P 核的按交还的迟滞交还，限定在小核簇里的放开，都交给 Windows
				d = Decision.None;
				d.Yield = true;
			}
			FitClusterRules(e, ref d, now);
			if (d.Desired == Placement.None && Fenced(e, now))
			{
				// 从 P 核放置直接改成避开主核的，仍按“P 核让给前台”计一次交还（见 Apply）
				bool yield = d.Yield;
				d = Decision.Fence;
				d.Yield = yield;
			}
			NoteTarget(th, d, now);
			return d;
		}

		/// <summary>
		/// 小核放置按簇的规则修正：没有可用的簇时已限定的留在原簇、其余交给 Windows；本模式不做软限定（性能模式）或软限定没有约束
		/// （只有一个小核簇且没有 LPE，“簇 + P 核”就是全部核心）时交给 Windows；新限定到簇（含换簇）在软限定放开后的冷却期内、
		/// 或软限定的簇已满时不做，已限定的留在原簇（目标域在被拒的簇里，不再用于预计利用率）。不是小核放置时没有目标簇。
		/// </summary>
		private void FitClusterRules(Entry e, ref Decision d, double now)
		{
			ThreadState th = e.Thread;
			if (d.Desired == Placement.Small && d.Cluster < 0)
			{
				d.Desired = th.Placement == Placement.Small ? Placement.Small : Placement.None;
				d.Cluster = th.Cluster;
			}
			if (d.Desired == Placement.Small && e.Soft && (!_params.SoftLocality || !_actuator.HasSoftSet(d.Cluster)))
			{
				d.Desired = Placement.None;
				d.Reason = PlaceReason.None;
			}
			else if (d.Desired == Placement.Small && (th.Placement != Placement.Small || th.Cluster != d.Cluster) && !ClusterOpen(th, d.Cluster, e.Soft, now))
			{
				d.Desired = th.Placement == Placement.Small ? Placement.Small : Placement.None;
				d.Cluster = th.Cluster;
				d.Domain = -1;
				d.Reason = d.Desired == Placement.Small ? th.Reason : PlaceReason.None;
			}
			if (d.Desired != Placement.Small)
			{
				d.Cluster = -1;
			}
		}

		/// <summary>记下目标；目标（放置或簇）变了从现在重新计迟滞，推迟轮数与受阻计数也重新开始。</summary>
		private static void NoteTarget(ThreadState th, Decision d, double now)
		{
			if (d.Desired != th.Target || d.Cluster != th.TargetCluster)
			{
				th.Target = d.Desired;
				th.TargetCluster = d.Cluster;
				th.TargetSinceMs = now;
				th.DeferTicks = 0;
				ClearTargetCounts(th);
			}
			th.TargetReason = d.Reason;
		}

		/// <summary>线程颠簸：换 L2 的运行段比例（CSwitch 统计）达到 ThrashRatio。</summary>
		private static bool IsThrashing(ThreadState th)
		{
			return 1.0 - th.L2Stay >= ThrashRatio;
		}

		/// <summary>
		/// 限定到簇用的颠簸判断：硬限定看全部运行段换 L2 的比例；软限定（簇 + P 核）管不到 P 核之间的迁移，只看在小核簇之间换的比例（P 核上的段算不换），
		/// 否则 P 核各自独享 L2 时，常驻 P 核的线程在 P 核之间挪动也会被判为颠簸、软限定进簇，毫无效果。
		/// </summary>
		private static bool IsThrashing(ThreadState th, bool soft)
		{
			return soft ? 1.0 - th.SmallL2Stay >= ThrashRatio : IsThrashing(th);
		}

		/// <summary>线程在排队等 CPU：runnable_avg 比 util_avg 高出 WaitMargin 以上。</summary>
		private static bool Queueing(ThreadState th)
		{
			return th.Runnable - th.Util > WaitMargin;
		}

		/// <summary>线程可以提升到 P 核：前台程序的线程，或本模式此刻允许提升的其余线程（能效模式只在小核全部过载时）。</summary>
		private bool Promotable(Entry e)
		{
			return e.Foreground || _backgroundPromotable;
		}

		/// <summary>本身放得进小核、只因小核已满或过载才要 P 核的，不按小核的利用率提升，只在小核全忙时分流（Relieves）：前台程序以外的线程，在按全忙占比判断的模式里。</summary>
		private bool OnlyByRelief(Entry e)
		{
			return _params.RelieveSmall && !e.Foreground;
		}

		/// <summary>
		/// 小核全忙时轮到这个线程分流到 P 核：每轮每个小核簇挪走一个后台线程，按需求从高到低轮到、P 核放得下的第一个（本轮已有后台线程从该簇挪走的不再挑），
		/// 下一轮按新的占比再判断，直到小核有空位。后台线程 = 前台程序以外的，含系统服务（它们也占着小核），以及前台有关键线程时要让出 P 核的；
		/// 前台程序的线程按自己的规则提升。前台进程在大量用 P 核时（ForegroundHoldsP，打游戏）不分流，P 核留给它。
		/// 只挪跑在 _smallFull 所看的那类小核上的。
		/// </summary>
		private bool Relieves(Entry e)
		{
			if (!_relieving || e.Thread.Placement == Placement.Big || e.Need < MinRelieveNeed || ForegroundHoldsP || (e.Foreground && !YieldsP(e)))
			{
				return false;
			}
			int cluster = _clusterOfDomain[e.Domain];
			return cluster >= 0 && !_clusters[cluster].Relieved && _clusters[cluster].Info.Kind == _topology.MainSmallKind;
		}

		/// <summary>未过载时的判定：性能模式的前台程序按能耗模型，其余按小核优先填充（前台程序按模式的填充上限，其余 80%）。newLocality：可以做新的簇限定。</summary>
		private Decision DecideNormal(Entry e, bool newLocality)
		{
			if (_params.UseEnergyModel && e.Foreground)
			{
				return DecideEnergy(e, newLocality);
			}
			return DecideFill(e, e.Foreground ? _params.FillRatio : ModeParams.BackgroundFillRatio, newLocality);
		}

		/// <summary>
		/// 小核优先填充：找一个在填充上限内放得下该需求的小核簇（选簇规则见 ChooseCluster）。
		/// 找到就留在/回到小核；找不到时，需求本身超过上限为 misfit，否则为小核已满，放到有空余的 P 核域；
		/// 只是小核已满的后台线程不在这里提升，等小核全忙时分流（OnlyByRelief）。
		/// </summary>
		private Decision DecideFill(Entry e, double fillRatio, bool newLocality)
		{
			ThreadState th = e.Thread;
			if (IsAlwaysBig(th))
			{
				return AlwaysBigDecision(e);
			}
			Decision d = Decision.None;
			double ratio = th.Placement == Placement.Big ? fillRatio * ReturnMargin : fillRatio;
			d.Cluster = ChooseCluster(e, ratio, out d.Domain);
			if (d.Cluster >= 0)
			{
				d.Desired = SmallDecision(e, newLocality, ref d.Reason);
				return d;
			}
			bool misfit = e.Need > _topology.SmallCapacityMax * ratio;
			if (!Promotable(e) || (!misfit && OnlyByRelief(e)))
			{
				// 不提升：放开限定在簇里的线程；已在 P 核的保持到小核放得下为止，避免来回迁移
				d.Desired = th.Placement == Placement.Small ? Placement.None : th.Placement;
				return d;
			}
			d.Reason = misfit ? PlaceReason.Misfit : PlaceReason.Spill;
			d.Domain = BestBigDomain(e.Need, AllowSmt(e), ExcludedFor(e, Placement.Big, false));
			d.Desired = BigDecision(th, d.Reason);
			return d;
		}

		/// <summary>
		/// 选簇。先看能否放下（ClusterFitDomain：簇内有小核在上限内放得下、整簇不过载），再按顺序比较：
		/// 1. 隔离：后台服务优先后台簇，交互线程优先其它簇（只有一个簇时不区分）；
		/// 2. 软限定时没满的簇优先（限定的线程数未达到簇的核数，见 ClusterOpen）：同一进程的线程不全挤进一个簇；
		/// 3. 局部性：当前所在簇、同进程线程所在簇（按需求占比）、近期主要运行的 L2（按驻留占比）加权；
		/// 4. 效率（经验规则）：重线程选重线程最少、负载最低的簇（分散，各自多占 L2），其余选负载最高的簇（集中，空闲的簇整簇休眠）。
		/// 返回簇序号与簇内的目标域（用于预计利用率），放不下返回 -1；满不满不影响放不放得下。
		/// </summary>
		private int ChooseCluster(Entry e, double ratio, out int domain)
		{
			ThreadState th = e.Thread;
			domain = -1;
			int best = -1;
			bool bestMatch = false;
			bool bestFree = false;
			double bestLocality = 0.0;
			double bestEfficiency = 0.0;
			bool backgroundClass = !e.Interactive;
			ProcAgg proc = null;
			if (th.Pid > 0)
			{
				_procs.TryGetValue(th.Pid, out proc);
			}
			double procOther = proc != null ? proc.SmallNeed - (e.Location >= 0 ? e.Need : 0.0) : 0.0;
			for (int i = 0; i < _clusters.Length; i++)
			{
				ClusterState c = _clusters[i];
				if (!AllowedCluster(c, e, proc))
				{
					continue;
				}
				int dom = ClusterFitDomain(c, e, ratio);
				if (dom < 0)
				{
					continue;
				}
				bool match = !_hasBackground || c.Info.Background == backgroundClass;
				bool free = !e.Soft || c.Limited < c.Domains.Length || (th.Placement == Placement.Small && th.Cluster == i);
				double locality = 0.0;
				if (th.Placement == Placement.Small && th.Cluster == i)
				{
					locality += CurrentClusterWeight;
				}
				if (procOther >= ClusterMinNeed)
				{
					locality += ProcessWeight * Math.Max(0.0, proc.ClusterNeed[i] - (e.Location == i ? e.Need : 0.0)) / procOther;
				}
				if (Array.IndexOf(c.L2Slots, th.HomeL2) >= 0)
				{
					locality += HomeWeight * th.HomeShare;
				}
				double fill = c.Capacity > 0.0 ? (c.Projected - SelfOn(c, e)) / c.Capacity : 0.0;
				double efficiency = e.Heavy ? -(c.HeavyCount - (e.Location == i ? 1 : 0)) - fill * 0.5 : fill;
				if (best < 0 || Better(match, free, locality, efficiency, bestMatch, bestFree, bestLocality, bestEfficiency))
				{
					best = i;
					domain = dom;
					bestMatch = match;
					bestFree = free;
					bestLocality = locality;
					bestEfficiency = efficiency;
				}
			}
			return best;
		}

		private static bool Better(bool match, bool free, double locality, double efficiency, bool bestMatch, bool bestFree, double bestLocality, double bestEfficiency)
		{
			if (match != bestMatch)
			{
				return match;
			}
			if (free != bestFree)
			{
				return free;
			}
			if (Math.Abs(locality - bestLocality) > 1e-6)
			{
				return locality > bestLocality;
			}
			return efficiency > bestEfficiency;
		}

		/// <summary>
		/// 没有 L3 的 LPE 簇（有带 L3 的小核簇时）：交互线程不放（与 P/E 上的线程共享数据要经内存）；
		/// 进程已有可观的负载在有 L3 的核心上时，它的线程也不拆到这里。
		/// </summary>
		private bool AllowedCluster(ClusterState c, Entry e, ProcAgg proc)
		{
			if (c.Info.L3Id >= 0 || !_hasL3Small)
			{
				return true;
			}
			if (e.Interactive)
			{
				return false;
			}
			double l3Other = proc != null ? proc.L3Need - (LocationHasL3(e.Location) ? e.Need : 0.0) : 0.0;
			return l3Other < ClusterMinNeed;
		}

		/// <summary>
		/// 簇能否放下该线程，返回簇内负载最低且在上限内放得下的域，放不下返回 -1。
		/// 另要求整簇不超过容量的 Pelt.FitsRatio。
		/// </summary>
		private int ClusterFitDomain(ClusterState c, Entry e, double ratio)
		{
			if (!Pelt.Fits(c.Projected - SelfOn(c, e) + e.Need, c.Capacity))
			{
				return -1;
			}
			int best = -1;
			double bestBase = double.MaxValue;
			foreach (int d in c.Domains)
			{
				Domain dom = _domains[d];
				double baseUtil = dom.Projected;
				if (d == e.Domain)
				{
					baseUtil -= Math.Min(baseUtil, e.UtilNow);
				}
				if (baseUtil + e.Need > dom.Capacity * ratio)
				{
					continue;
				}
				if (baseUtil < bestBase || (baseUtil == bestBase && d == e.Domain))
				{
					bestBase = baseUtil;
					best = d;
				}
			}
			return best;
		}

		/// <summary>线程自身在该簇上的利用率（正在该簇里运行时从簇的预计利用率里扣除）。</summary>
		private double SelfOn(ClusterState c, Entry e)
		{
			return _clusterOfDomain[e.Domain] == c.Index ? Math.Min(_domains[e.Domain].Projected, e.UtilNow) : 0.0;
		}

		/// <summary>
		/// 性能模式的前台程序：find_energy_efficient_cpu。对每个能放下该线程（util_fits_cpu）的域计算能量增量，
		/// 线程自身的利用率先从它所在的域扣除（cpu_util(cpu, p, -1)），同等能量（P 核与小核相差不到 EnergyTieRatio）时留在原处：
		/// 已放在 P 核的保持，没放的不新放。判定在小核时按选簇规则选簇。
		/// 需求低于 EnergyMinNeed 的线程不因能耗放到 P 核，已因能耗放在 P 核的交还（放不进小核的照常提升）。
		/// </summary>
		private Decision DecideEnergy(Entry e, bool newLocality)
		{
			ThreadState th = e.Thread;
			if (IsAlwaysBig(th))
			{
				return AlwaysBigDecision(e);
			}
			Decision d = Decision.None;
			Domain current = _domains[e.Domain];
			int bestSmall = -1;
			int bestBig = -1;
			double bestSmallDelta = double.MaxValue;
			double bestBigDelta = double.MaxValue;
			// 关键线程以外的线程用不了关键线程的主核，不拿它比较
			ulong excluded = ExcludedFor(e, Placement.Big, false);
			for (int i = 0; i < _domains.Length; i++)
			{
				Domain dom = _domains[i];
				if (dom.Big && Reserved(i, excluded))
				{
					continue;
				}
				double baseUtil = dom.Projected;
				if (i == e.Domain)
				{
					baseUtil -= Math.Min(baseUtil, e.UtilNow);
				}
				if (!Pelt.Fits(baseUtil + e.Need, dom.Capacity))
				{
					continue;
				}
				double delta = EnergyModel.Delta(baseUtil, e.Need, dom.Capacity, _params.CostOf(dom.Kind));
				// 同一类核心内同等能量时优先原来的域（prev_cpu），其次空余容量更大的域
				if (dom.Big)
				{
					if (delta < bestBigDelta || (delta == bestBigDelta && (i == e.Domain || (bestBig != e.Domain && dom.Projected < _domains[bestBig].Projected))))
					{
						bestBigDelta = delta;
						bestBig = i;
					}
				}
				else if (delta < bestSmallDelta || (delta == bestSmallDelta && (i == e.Domain || (bestSmall != e.Domain && dom.Projected < _domains[bestSmall].Projected))))
				{
					bestSmallDelta = delta;
					bestSmall = i;
				}
			}
			bool onBig = OnBig(th, current);
			bool wantBig;
			if (bestSmall < 0 && bestBig < 0)
			{
				// 哪里都放不下：原处不动；在小核上则按 misfit 尝试 P 核（容量检查在执行时）。留在 P 核同样是需要 P 核：
				// 需求放不进小核为 misfit，否则为小核已满（与小核优先填充一致）
				wantBig = onBig || !Pelt.Fits(e.Need, current.Capacity);
				d.Reason = !wantBig ? PlaceReason.None :
					(!onBig || !Pelt.Fits(e.Need, _topology.SmallCapacityMax) ? PlaceReason.Misfit : PlaceReason.Spill);
			}
			else if (bestSmall < 0)
			{
				wantBig = true;
				d.Reason = PlaceReason.Misfit;
				d.Domain = bestBig;
			}
			else if (bestBig < 0)
			{
				wantBig = false;
			}
			else if (ClearlyCheaper(bestBigDelta, bestSmallDelta))
			{
				wantBig = e.Need >= EnergyMinNeed;
				d.Reason = wantBig ? PlaceReason.Energy : PlaceReason.None;
				d.Domain = wantBig ? bestBig : -1;
			}
			else if (ClearlyCheaper(bestSmallDelta, bestBigDelta))
			{
				wantBig = false;
			}
			else
			{
				// 能量相同或相差不到 EnergyTieRatio（多半只是两边核心上残留利用率的差别）：留在原处，已放在 P 核的保持，没放的不新放——
				// 这里放到 P 核是限定，线程恰好在 P 核上就限定的话，会随 P 核负载跨过档位反复放置、交还
				wantBig = th.Placement == Placement.Big && e.Need >= EnergyMinNeed;
				d.Domain = wantBig ? bestBig : -1;
				d.Reason = wantBig ? PlaceReason.Energy : PlaceReason.None;
			}
			if (wantBig)
			{
				d.Desired = BigDecision(th, d.Reason);
				return d;
			}
			// 同类小核之间能量相同，由选簇规则决定去哪个簇；选不出时用能量最低的小核所在的簇
			int domain;
			int cluster = ChooseCluster(e, Pelt.FitsRatio, out domain);
			if (cluster < 0 && bestSmall >= 0)
			{
				cluster = _clusterOfDomain[bestSmall];
				domain = bestSmall;
			}
			d.Cluster = cluster;
			d.Domain = domain;
			d.Desired = SmallDecision(e, newLocality, ref d.Reason);
			return d;
		}

		/// <summary>能量增量 delta 比 other 低出 other 的 EnergyTieRatio 以上；差得更少视为相同。</summary>
		private static bool ClearlyCheaper(double delta, double other)
		{
			return delta < other - other * EnergyTieRatio;
		}

		/// <summary>
		/// 目标是 P 核：已放在 P 核的保持。放不进小核/小核已满/过载迁移一律限定到 P 核——电源设置让多数 QoS 首选小核（平衡模式的前台为自动），
		/// Windows 眼下把它放在 P 核可能只是因为当时小核忙，下次醒来有空闲小核又可能回到小核；
		/// 其余（能耗判定等）Windows 已经持续把它放在 P 核的不必限定。
		/// </summary>
		private static Placement BigDecision(ThreadState th, PlaceReason reason)
		{
			bool needed = reason == PlaceReason.Misfit || reason == PlaceReason.Spill || reason == PlaceReason.Overload;
			// 避开主核的线程也是交给 Windows 放（只少一个核）
			if (!needed && (th.Placement == Placement.None || th.Placement == Placement.Fence) && th.BigShare >= OnBigShare)
			{
				return Placement.None;
			}
			return Placement.Big;
		}

		/// <summary>
		/// 目标是小核（e.Soft：只做软限定，簇 + P 核，也就不收回小核；只有能效模式硬限定）：
		/// · 已限定在簇里的：收回的限定在当前模式不收回小核时放开（按换模式交还）；小核类压力大（收回的按 PackRelease，缓存局部性的按 LocalityReleaseRatio）
		///   或线程排队时放开，否则留在（选出的）簇；
		/// · 放在 P 核的：需求不小且颠簸时直接限定到选出的簇（不收回小核时不这样做），否则交还给 Windows（按电源设置放置）；
		/// · 交给 Windows 的：Windows 持续放在 P 核的收回到簇（硬限定时）；需求不小、且颠簸或待在不该在的簇里的
		///   限定到簇（小核类利用率不超过 LocalityLimitRatio 时）。
		/// 能效模式 pack=off 时，Windows 正放在 P 核上的线程不因缓存局部性硬限定到小核；软限定含 P 核，不受此限。
		/// </summary>
		private Placement SmallDecision(Entry e, bool newLocality, ref PlaceReason reason)
		{
			ThreadState th = e.Thread;
			bool soft = e.Soft;
			switch (th.Placement)
			{
			case Placement.Small:
				if (PackDropped(th) || SmallPressure(th) || Queueing(th))
				{
					reason = PlaceReason.None;
					return Placement.None;
				}
				reason = !soft && th.Reason == PlaceReason.Pack ? PlaceReason.Pack : PlaceReason.Locality;
				return Placement.Small;
			case Placement.Big:
				if (newLocality && _localityRoom && Significant(e) && (soft || _packEnabled) && IsThrashing(th, soft))
				{
					reason = PlaceReason.Locality;
					return Placement.Small;
				}
				reason = PlaceReason.None;
				return Placement.None;
			}
			if (!soft && _packEnabled && !_packPressure && th.BigShare >= PackShare && th.Priority < PackMaxPriority)
			{
				reason = PlaceReason.Pack;
				return Placement.Small;
			}
			if (newLocality && _localityRoom && Significant(e) && (soft || _packEnabled || !_domains[e.Domain].Big) &&
				(IsThrashing(th, soft) || Misplaced(e)))
			{
				reason = PlaceReason.Locality;
				return Placement.Small;
			}
			reason = PlaceReason.None;
			return Placement.None;
		}

		/// <summary>收回到小核簇的线程，当前模式（或配置）不再收回小核：按换模式交还，不算小核压力。</summary>
		private bool PackDropped(ThreadState th)
		{
			return th.Reason == PlaceReason.Pack && !_packEnabled;
		}

		/// <summary>
		/// 能否新限定到该簇（含换簇）：软限定因小核压力或排队放开后的冷却期内不行（PressureHoldMs）；软限定的簇里限定的线程数已达到簇的核数时不行——
		/// 更多的线程同时忙起来只能在簇里排队，而软限定不让它们用别的小核簇（选簇时已优先没满的簇，这里是都满了的情况）。
		/// </summary>
		private bool ClusterOpen(ThreadState th, int cluster, bool soft, double now)
		{
			if (now < th.ClusterHoldUntilMs)
			{
				return false;
			}
			return !soft || _clusters[cluster].Limited < _clusters[cluster].Domains.Length;
		}

		/// <summary>线程正在不该在的簇里：后台线程在交互簇，或交互线程在后台簇（只有一个小核簇时没有这种情况）。</summary>
		private bool Misplaced(Entry e)
		{
			return _hasBackground && e.Location >= 0 && _clusters[e.Location].Info.Background == e.Interactive;
		}

		/// <summary>值得限定到簇的线程：需求不小、不是 TIME_CRITICAL/dwm 级别。</summary>
		private static bool Significant(Entry e)
		{
			return e.Need >= ClusterMinNeed && e.Thread.Priority < PackMaxPriority;
		}

		/// <summary>放开限定在簇里的线程的小核类压力：收回的线程按模式的 PackRelease，缓存局部性限定的按 LocalityReleaseRatio。</summary>
		private bool SmallPressure(ThreadState th)
		{
			return th.Reason == PlaceReason.Pack ? _packPressure : _localityPressure;
		}

		/// <summary>
		/// 过载：小核上的 misfit 线程提升到 P 核；过载小核迁走需求最大的一个线程（每个域每轮一个；后台线程不按这个迁，看小核全忙的时间占比分流，见 OnlyByRelief）；
		/// 已提升的线程在需求能放回原小核、小核类不再繁忙、且按未过载时的规则（DecideNormal）也不再留在 P 核时交还，目标域为判定放得下的小核
		/// （两套规则判断一致，过载状态时有时无时不会交还了又放回）。
		/// 限定在簇里的线程在所在的小核过载、小核类压力大或排队时放开，否则留在原簇（过载时不做新的簇限定与换簇）；
		/// 软限定的线程碰巧跑在忙的 P 核上不算，放开只多出别的小核簇，那个 P 核并不会因此变闲。
		/// 不允许提升（能效模式的后台线程且小核未全部过载）时不提升。
		/// </summary>
		private Decision DecideOverutilized(Entry e)
		{
			ThreadState th = e.Thread;
			if (IsAlwaysBig(th))
			{
				return AlwaysBigDecision(e);
			}
			Decision d = Decision.None;
			Domain current = _domains[e.Domain];
			switch (th.Placement)
			{
			case Placement.Big:
				if (th.OriginCapacity > 0 && Pelt.Fits(e.Need * Pelt.CapacityMargin, th.OriginCapacity) && _smallRelaxed)
				{
					// 过载时不做新的簇限定
					Decision normal = DecideNormal(e, false);
					if (normal.Desired != Placement.Big)
					{
						d.Domain = normal.Domain;
						return d;
					}
				}
				d.Desired = Placement.Big;
				d.Reason = th.Reason;
				return d;
			case Placement.Small:
				if (Promotable(e) && !Pelt.Fits(e.Need, current.Capacity))
				{
					d.Desired = Placement.Big;
					d.Reason = PlaceReason.Misfit;
					return d;
				}
				if (PackDropped(th) || (current.Busy && !current.Big) || SmallPressure(th) || Queueing(th))
				{
					return d;
				}
				d.Desired = Placement.Small;
				d.Reason = th.Reason == PlaceReason.Pack ? PlaceReason.Pack : PlaceReason.Locality;
				d.Cluster = th.Cluster;
				return d;
			}
			if (current.Big || !Promotable(e))
			{
				return d;
			}
			if (!Pelt.Fits(e.Need, current.Capacity))
			{
				d.Desired = Placement.Big;
				d.Reason = PlaceReason.Misfit;
				return d;
			}
			if (current.Busy && !current.Relieved && e.Need >= MinRelieveNeed && !YieldsP(e) && !OnlyByRelief(e))
			{
				// 每个过载域每轮只迁走需求最大的一个线程（entries 按需求降序），下一轮按新的利用率再判断；
				// 要把 P 核让给前台的线程不占这个名额，轮到同一个域里前台进程的线程
				current.Relieved = true;
				d.Desired = Placement.Big;
				d.Reason = PlaceReason.Overload;
			}
			return d;
		}

		private static Decision AlwaysBigDecision(Entry e)
		{
			Decision d = Decision.None;
			if (e.Need >= AlwaysBigMinUtil || e.Thread.Placement == Placement.Big)
			{
				d.Desired = Placement.Big;
				d.Reason = PlaceReason.AlwaysBig;
			}
			return d;
		}

		/// <summary>目标持续成立的时间是否已达到对应迁移的迟滞；非紧急改变还要满足往返抑制的间隔。</summary>
		private bool Due(Entry e, Decision d, double now)
		{
			ThreadState th = e.Thread;
			double held = now - th.TargetSinceMs;
			if (!Urgent(th, d.Desired, d.Reason) && th.ChangedMs >= 0.0 && now - th.ChangedMs < HoldMs(th, now))
			{
				CountHold(th);
				return false;
			}
			switch (d.Desired)
			{
			case Placement.Big:
				if (d.Relief || d.Reason == PlaceReason.AlwaysBig)
				{
					return true;
				}
				if (!e.Foreground)
				{
					// 前台程序以外的线程：不在前台的用户程序与系统服务各按自己的延迟；能效模式下小核全部过载时按过载延迟
					double delay = e.Interactive ? _params.UnfocusedPromoteDelayMs : _params.BackgroundPromoteDelayMs;
					return held >= (double.IsPositiveInfinity(delay) ? _params.OverutilizedPromoteDelayMs : delay);
				}
				if (d.Reason == PlaceReason.Energy)
				{
					return held >= _params.EnergyDelayMs;
				}
				return held >= (_overutilized ? _params.OverutilizedPromoteDelayMs : _params.PromoteDelayMs);
			case Placement.Small:
				if (th.Placement == Placement.Big)
				{
					// 从 P 核回到小核簇与交还一样
					return ReturnDue(th, held, now);
				}
				return held >= (d.Reason == PlaceReason.Pack ? _params.PackDelayMs : LocalityDelayMs);
			default:
				if (th.Placement == Placement.Big)
				{
					return ReturnDue(th, held, now);
				}
				// 限定在簇里的线程放开不等待：小核压力或排队已经说明需要更多 CPU
				return true;
			}
		}

		/// <summary>
		/// 从 P 核交还（交给 Windows，或限定到小核簇）：不再需要 P 核持续交还延迟，且小核不再挤着（FullReturnRatio）——挤着时放回去马上又要挪走。
		/// 前台进程在大量用 P 核时不等小核空出来，P 核要让给它。
		/// </summary>
		private bool ReturnDue(ThreadState th, double held, double now)
		{
			return held >= _params.ReleaseDelayMs && now - th.PlacedSinceMs >= MinHoldMs && (!_smallCrowded || ForegroundHoldsP);
		}

		/// <summary>紧急改变：需求放不下小核/小核已满/过载迁移/小核全忙分流/alwaysBig 的提升，以及放开限定在簇里的线程。</summary>
		private static bool Urgent(ThreadState th, Placement desired, PlaceReason reason)
		{
			switch (desired)
			{
			case Placement.Big:
				return reason == PlaceReason.Misfit || reason == PlaceReason.Spill || reason == PlaceReason.Overload || reason == PlaceReason.Crowded || reason == PlaceReason.AlwaysBig;
			case Placement.None:
				return th.Placement == Placement.Small;
			default:
				return false;
			}
		}

		/// <summary>非紧急改变的最小间隔：MinHoldMs ×（1 + 衰减后的改变次数），最多 MaxHoldFactor 倍。</summary>
		private static double HoldMs(ThreadState th, double now)
		{
			double flips = th.FlipScore * Math.Exp(-(now - th.ChangedMs) / FlipTauMs);
			return MinHoldMs * Math.Min(MaxHoldFactor, 1.0 + flips);
		}

		/// <summary>改变后线程要换 L2 才算需要推迟的迁移：交给 Windows、限定到它正在运行的簇、正在 P 核上的线程软限定（含 P 核）都不算。</summary>
		private bool CrossesL2(Entry e, Placement desired, int targetCluster, bool soft)
		{
			switch (desired)
			{
			case Placement.Small:
				if (soft && _domains[e.Domain].Big)
				{
					return false;
				}
				return _clusterOfDomain[e.Domain] != targetCluster;
			case Placement.Big:
				return !_domains[e.Domain].Big;
			default:
				return false;
			}
		}

		/// <summary>放置后线程是否仍然没有跑到目标类型的核心上（软限定含 P 核、bigNoSmt 与 B 池的 P 核放置含 E 核、避开主核的放置哪类核心都有，不检查）。</summary>
		private static bool IsIneffective(ThreadState th, double now)
		{
			if (th.Placement == Placement.Fence || th.Soft || PlacementActuator.WithSmall(th.BigSet) || now - th.PlacedSinceMs < EffectCheckMs ||
				th.TotalRunMs - th.RunAtPlacementMs < EffectMinRunMs)
			{
				return false;
			}
			return th.Placement == Placement.Big ? th.BigShare < 0.5 : th.BigShare > 0.5;
		}

		private static bool OnBig(ThreadState th, Domain current)
		{
			switch (th.Placement)
			{
			case Placement.Big:
				return true;
			case Placement.Small:
				return false;
			default:
				return current.Big;
			}
		}

		/// <summary>P 核放置能否把超线程兄弟算作容量：小核全部过载时才算；bigNoSmt 的线程用不到超线程兄弟，不算。</summary>
		private bool AllowSmt(Entry e)
		{
			return _smallSaturated && !BigNoSmt(e);
		}

		/// <summary>
		/// 空余最多且放得下该需求的 P 核域；allowSmt 时超线程兄弟也算作可用容量；excluded（逻辑处理器位掩码）里的主核不算（关键线程以外的线程不用关键线程的主核）。
		/// 需求大到哪个 P 核域都放不下（接近满载的单线程）时，取空余最多、且空余超过一个小核容量的 P 核域：
		/// 对应 misfit 迁移只要求目标容量更大，线程在那里拿到的算力仍多于任何一个小核。
		/// </summary>
		private int BestBigDomain(double need, bool allowSmt, ulong excluded)
		{
			int best = -1;
			int roomiest = -1;
			double roomiestSpare = 0.0;
			for (int i = 0; i < _domains.Length; i++)
			{
				Domain d = _domains[i];
				if (!d.Big || Reserved(i, excluded))
				{
					continue;
				}
				double capacity = allowSmt && d.Lps.Length > 1 ? (double)d.Capacity * d.Lps.Length : d.Capacity;
				bool fits = Pelt.Fits(d.Projected + need, d.Capacity) || (allowSmt && d.Lps.Length > 1 && Pelt.Fits(d.Projected + need, capacity));
				if (fits && (best < 0 || d.Projected < _domains[best].Projected))
				{
					best = i;
				}
				double spare = capacity - d.Projected;
				if (spare > roomiestSpare)
				{
					roomiestSpare = spare;
					roomiest = i;
				}
			}
			if (best >= 0)
			{
				return best;
			}
			return roomiestSpare > _topology.SmallCapacityMax ? roomiest : -1;
		}

		/// <summary>进程在配置 alwaysBig 里（收录线程时按进程名对照一次，见 AddEntry）。</summary>
		private static bool IsAlwaysBig(ThreadState th)
		{
			return th.ConfigAlwaysBig;
		}

		private bool IsExcluded(ThreadState th)
		{
			if (th.Pid <= 0 || th.Pid == SystemPid || th.Pid == _ownPid)
			{
				return true;
			}
			if (th.RealtimeShare >= RealtimeShareLimit)
			{
				th.RealtimeSeen = true;
			}
			if (th.RealtimeSeen)
			{
				return true;
			}
			return th.ConfigExcluded;
		}
	}
}
