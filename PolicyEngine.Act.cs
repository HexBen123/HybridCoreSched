using System;
using System.Collections.Generic;

namespace HybridCoreSched
{
	// 动态决策层：执行放置、交还与 P 核主核（理想处理器），以及线程/进程退出时的同步。
	internal sealed partial class PolicyEngine
	{
		private readonly List<Entry> _activeBig = new List<Entry>();

		/// <summary>本轮各 P 核域已分给的线程（分主核时两个线程不共用一个主核）。</summary>
		private readonly ThreadState[] _homeOwner;

		/// <summary>本轮各 P 核域是否是某个 P 核线程（含暂时没运行的）原来的主核（分主核时尽量不抢别人的）。</summary>
		private readonly bool[] _homeClaimed;

		/// <summary>本轮各 P 核域是否是某个前台关键线程原来的主核（关键线程先挑主核时不抢别的关键线程的）。</summary>
		private readonly bool[] _criticalClaimed;

		/// <summary>
		/// 判定与现在的放置不同时执行：迟滞到期（Due）、P 核放得下、硬限定到小核时小核类有余量、缓存热的非紧急换 L2 迁移推迟（最多 CacheNiceTries 轮）之后才放置；
		/// 没放成、又限定在小核簇里需要 P 核的线程先放开限定（ReleaseLockForBig）。调用时本轮还有预算。
		/// </summary>
		private void Act(Entry e, Decision d, double now)
		{
			ThreadState th = e.Thread;
			bool allowed = Due(e, d, now);
			// 硬限定到小核：把负载从 P 核移到小核，要看小核类的预计利用率；软限定不强制离开 P 核
			bool ontoSmall = d.Desired == Placement.Small && !e.Soft && _domains[e.Domain].Big;
			if (d.Desired == Placement.Big && d.Reason != PlaceReason.AlwaysBig)
			{
				if (d.Domain < 0)
				{
					d.Domain = BestBigDomain(e.Need, AllowSmt(e), ExcludedFor(e, Placement.Big, false));
				}
				if (allowed && d.Domain < 0)
				{
					// P 核没有放得下的物理核（按空余容量，不按线程个数）
					CountBlocked(th, false);
					allowed = false;
				}
			}
			else if (allowed && ontoSmall && _smallProjected + e.Need > _smallCapacity * _params.PackLimit)
			{
				CountBlocked(th, true);
				allowed = false;
			}
			if (allowed && th.RunningCpu >= 0 && !Urgent(th, d.Desired, d.Reason) && CrossesL2(e, d.Desired, d.Cluster, e.Soft) && th.DeferTicks < CacheNiceTries)
			{
				// 线程正在运行、缓存正热：非紧急的换 L2 迁移推迟到它停下来
				th.DeferTicks++;
				_counters.Deferred++;
				allowed = false;
			}
			if (allowed)
			{
				_budget--;
				if (Apply(e, d, now) && ontoSmall)
				{
					_smallProjected += e.Need;
				}
			}
			else if (d.Desired == Placement.Big && th.Placement == Placement.Small && Urgent(th, d.Desired, d.Reason))
			{
				ReleaseLockForBig(e, now);
			}
		}

		/// <summary>
		/// 限定在小核簇里的线程需要 P 核，但这一轮没放成（提升还没到期或 P 核放不下）：硬限定先放开交给 Windows，小核忙时它能立即用空闲的 P 核，
		/// 目标保留，到期且有空余时照常提升；软限定（簇 + 全部 P 核）本来就能用空闲的 P 核，放开只多出别的小核簇，
		/// 只在簇里排队或小核压力大时放开（按小核压力计并冷却 PressureHoldMs）。
		/// </summary>
		private void ReleaseLockForBig(Entry e, double now)
		{
			ThreadState th = e.Thread;
			if (!th.Soft)
			{
				_budget--;
				Release(e, ReleaseKind.NeedBig, now);
			}
			else if (SmallPressure(th) || Queueing(th))
			{
				_budget--;
				Release(e, ReleaseKind.Pressure, now);
			}
		}

		/// <summary>执行放置（小核放置按 e.Soft 做软限定或硬限定）；成功返回 true。</summary>
		private bool Apply(Entry e, Decision d, double now)
		{
			ThreadState th = e.Thread;
			Placement previous = th.Placement;
			int previousCluster = th.Cluster;
			// 放置变化记录只给状态文件用（debug=on）
			string from = _config.Debug ? WhereText(th) : null;
			// 换到不做这种限定的模式后放开（收回的线程换到不收回小核的模式、能效 → 平衡/性能的硬限定、平衡 → 性能的软限定）：按判定交还计，不是小核压力
			bool converted = d.Desired == Placement.None && previous == Placement.Small &&
				(PackDropped(th) || (e.Soft && (!th.Soft || !_params.SoftLocality)));
			bool soft = e.Soft && d.Desired == Placement.Small;
			BigSetKind bigSet = d.Desired == Placement.Big ? BigSetFor(e) : BigSetKind.P;
			ulong excluded = d.Desired == Placement.None ? 0UL : ExcludedFor(e, d.Desired, soft);
			ActResult result = d.Desired == Placement.None ? _actuator.Clear(th.Tid) : _actuator.Place(th.Tid, th.Pid, d.Desired, d.Cluster, soft, bigSet, excluded);
			if (!Succeeded(th, result, d.Desired, previous))
			{
				return false;
			}
			NoteChange(th, now);
			th.DeferTicks = 0;
			if (previous == Placement.Big && d.Desired != Placement.Big)
			{
				th.HomeDomain = -1;
				th.Diag.HomeLp = -1;
			}
			if (d.Desired == Placement.None)
			{
				// 过载时 P 核放置的交还只来自 DecideOverutilized，单独计，便于对照过载状态的来回切换；P 核让给前台的单独计
				ReleaseKind kind = d.Yield ? ReleaseKind.Yield :
					(previous == Placement.Small && !converted ? ReleaseKind.Pressure :
					(previous == Placement.Big && _overutilized ? ReleaseKind.Overutilized : ReleaseKind.Decision));
				_releases[(int)kind]++;
				if (kind == ReleaseKind.Pressure && th.Soft)
				{
					// 软限定的线程在簇里拿不到足够的 CPU：冷却期内不再新限定到簇（硬限定照常按迟滞恢复）
					th.ClusterHoldUntilMs = now + PressureHoldMs;
				}
				if (previous == Placement.Big)
				{
					// 交还 P 核上的线程：需求记到判定放得下的那个小核上，同一轮后面的线程按扣掉后的余量判断，一次不会交还超过小核接得住的数量
					MoveProjected(e, d.Domain);
				}
				bool wasCritical = ResetPlacement(th);
				LogChange(e, from, ReleaseText(kind) + CriticalEndText(wasCritical), now);
				return true;
			}
			if (d.Desired == Placement.Big)
			{
				_promotions[(int)d.Reason]++;
				if (d.Relief)
				{
					_counters.Relieved++;
				}
				Domain current = _domains[e.Domain];
				if (!current.Big)
				{
					th.OriginCapacity = current.Capacity;
					int left = _clusterOfDomain[e.Domain];
					if (left >= 0 && (d.Relief || !e.Foreground))
					{
						// 本轮已从这个簇挪走一个后台线程：小核全忙时的分流下一轮再从它挑（见 Relieves）
						_clusters[left].Relieved = true;
					}
				}
				else if (previous != Placement.Big && th.OriginCapacity == 0)
				{
					th.OriginCapacity = _topology.SmallCapacityMax;
				}
			}
			else if (d.Desired == Placement.Fence)
			{
				_counters.Fences++;
				if (previous == Placement.Big && d.Yield)
				{
					// P 核放置让给前台、同时改为避开主核：交还计数与直接交给 Windows 时一致
					_releases[(int)ReleaseKind.Yield]++;
				}
			}
			else if (previous == Placement.Small && previousCluster != d.Cluster)
			{
				_counters.ClusterMoves++;
			}
			else if (d.Reason == PlaceReason.Pack)
			{
				_counters.Packs++;
			}
			else
			{
				_counters.LocalityPlacements++;
			}
			if (d.Desired == Placement.Small && (previous != Placement.Small || previousCluster != d.Cluster))
			{
				_clusters[d.Cluster].Limited++;
			}
			th.Placement = d.Desired;
			th.Cluster = d.Desired == Placement.Small ? d.Cluster : -1;
			th.Soft = soft;
			th.BigSet = bigSet;
			th.ExcludedLps = excluded;
			th.Reason = d.Reason;
			th.PlacedSinceMs = now;
			th.RunAtPlacementMs = th.TotalRunMs;
			_placedThreads.Add(th);
			if (!(soft && _domains[e.Domain].Big))
			{
				// 软限定含 P 核，正在 P 核上的线程不一定离开，预计利用率不动；避开主核的放置没有目标域（d.Domain 为 -1）
				MoveProjected(e, d.Domain);
			}
			LogChange(e, from, ReasonText(d.Reason), now);
			return true;
		}

		/// <summary>交还时线程原来是关键线程，交还记录后面加上的说明。</summary>
		private static string CriticalEndText(bool wasCritical)
		{
			return wasCritical ? "，不再是关键线程" : "";
		}

		/// <summary>执行层的结果：成功返回 true；线程已退出、程序自管 CPU Set、受保护进程或调用失败时计数、整理放置状态并返回 false。</summary>
		private bool Succeeded(ThreadState th, ActResult result, Placement desired, Placement previous)
		{
			switch (result)
			{
			case ActResult.Ok:
				return true;
			case ActResult.Gone:
				_counters.Exited++;
				_actuator.Forget(th.Tid);
				ResetPlacement(th);
				ForgetTarget(th);
				return false;
			case ActResult.AppManaged:
				_counters.AppManaged++;
				ResetPlacement(th);
				th.Unmanageable = true;
				return false;
			case ActResult.Denied:
				_counters.Denied++;
				ResetPlacement(th);
				th.Unmanageable = true;
				return false;
			default:
				_counters.Failures++;
				_counters.LastFailureError = _actuator.LastError;
				if (desired != Placement.None)
				{
					if (previous != Placement.None)
					{
						// 改放置失败：清除原来的放置，交给 Windows
						_actuator.Clear(th.Tid);
					}
					ResetPlacement(th);
					th.Unmanageable = true;
				}
				return false;
			}
		}

		/// <summary>
		/// 留在原放置、只换集合：P 核放置在全部 P 核、“各 P 核主线程 + E 核”（bigNoSmt）、只有各 P 核主线程（不用 E 核的关键线程）与 B 池之间换
		/// （bigNoSmt 开关、前台、P 核忙闲或是否关键线程变了），
		/// 或 P 核放置、软限定要避开的关键线程主核变了（关键线程增减、换主核、P 核忙闲切换）；主核（理想处理器）由 AssignHomeCores 跟着调整。
		/// 不是放置类型的改变，不计提升、不计往返。换集合种类时放置有效性检查重新算：用含 E 核的集合时在 E 核上跑的那段还留在 P 核占比里，
		/// 换回全部 P 核后马上检查会误判为放置无效。
		/// </summary>
		private void ChangeSet(Entry e, double now)
		{
			ThreadState th = e.Thread;
			Placement placement = th.Placement;
			bool soft = th.Soft;
			BigSetKind bigSet = placement == Placement.Big ? BigSetFor(e) : BigSetKind.P;
			ulong excluded = ExcludedFor(e, placement, soft);
			string from = _config.Debug && bigSet != th.BigSet ? WhereText(th) : null;
			ActResult result = _actuator.Place(th.Tid, th.Pid, placement, th.Cluster, soft, bigSet, excluded);
			if (!Succeeded(th, result, placement, placement))
			{
				return;
			}
			BigSetKind previous = th.BigSet;
			th.BigSet = bigSet;
			th.ExcludedLps = excluded;
			_counters.SetChanges++;
			if (bigSet != previous)
			{
				th.PlacedSinceMs = now;
				th.RunAtPlacementMs = th.TotalRunMs;
				LogChange(e, from, SetChangeText(bigSet), now);
			}
			// 只是要避开的关键线程主核变了的不逐条记：每次关键线程增减、换主核或 P 核忙闲切换，本服务放置的线程都要换一遍，会挤掉别的记录
		}

		/// <summary>换 P 核集合种类的记录文字。</summary>
		private string SetChangeText(BigSetKind bigSet)
		{
			switch (bigSet)
			{
			case BigSetKind.NoSmt:
				return "改用主线程 + E 核";
			case BigSetKind.Primaries:
				return "改用各 P 核主线程";
			case BigSetKind.PoolB:
				return "改用 B 池（P 核 + " + CpuTopology.KindName(_actuator.PoolBSmallKind) + " 核）";
			default:
				return "改用全部 P 核";
			}
		}

		private static void NoteChange(ThreadState th, double now)
		{
			th.FlipScore = (th.ChangedMs >= 0.0 ? th.FlipScore * Math.Exp(-(now - th.ChangedMs) / FlipTauMs) : 0.0) + 1.0;
			th.ChangedMs = now;
		}

		/// <summary>预计利用率：线程的利用率从原域（及其簇）移到目标域（及其簇），后续线程的判定能看到这次迁移。</summary>
		private void MoveProjected(Entry e, int targetDomain)
		{
			if (targetDomain < 0 || targetDomain == e.Domain)
			{
				return;
			}
			Domain current = _domains[e.Domain];
			double moved = Math.Min(current.Projected, e.UtilNow);
			current.Projected -= moved;
			int from = _clusterOfDomain[e.Domain];
			if (from >= 0)
			{
				_clusters[from].Projected -= Math.Min(_clusters[from].Projected, moved);
			}
			_domains[targetDomain].Projected += e.Need;
			int to = _clusterOfDomain[targetDomain];
			if (to >= 0)
			{
				_clusters[to].Projected += e.Need;
			}
		}

		/// <summary>
		/// 清掉线程的放置状态。关键线程只当 P 核放置的线程，放置没了也就不再是关键线程：照样计一次“成为/不再是关键线程”，返回 true，
		/// 交还记录里由调用者注明（线程退出、调用失败的只计数）。
		/// </summary>
		private bool ResetPlacement(ThreadState th)
		{
			bool wasCritical = th.Critical;
			if (wasCritical)
			{
				_counters.CriticalChanges++;
			}
			th.Placement = Placement.None;
			th.Cluster = -1;
			th.Soft = false;
			th.BigSet = BigSetKind.P;
			th.ExcludedLps = 0;
			th.Critical = false;
			th.CriticalNoE = false;
			th.CriticalCondMs = -1.0;
			th.HomeDomain = -1;
			th.Diag.HomeLp = -1;
			th.Reason = PlaceReason.None;
			_placedThreads.Remove(th);
			return wasCritical;
		}

		private void Release(Entry e, ReleaseKind kind, double now)
		{
			ThreadState th = e.Thread;
			string from = _config.Debug ? WhereText(th) : null;
			if (kind == ReleaseKind.Pressure && th.Soft)
			{
				// 软限定的线程在簇里拿不到足够的 CPU：冷却期内不再新限定到簇（同 Apply 里的放开）
				th.ClusterHoldUntilMs = now + PressureHoldMs;
			}
			ActResult result = _actuator.Clear(th.Tid);
			if (result == ActResult.Failed)
			{
				_counters.Failures++;
				_counters.LastFailureError = _actuator.LastError;
			}
			else if (result == ActResult.Gone)
			{
				_counters.Exited++;
			}
			bool wasCritical = ResetPlacement(th);
			if (kind != ReleaseKind.NeedBig && kind != ReleaseKind.Pressure)
			{
				// 需要 P 核时放开的（硬限定提升未到期或 P 核放不下、软限定在簇里排队）目标保留，到期且有空余时照常提升
				ForgetTarget(th);
			}
			NoteChange(th, now);
			_releases[(int)kind]++;
			LogChange(e, from, ReleaseText(kind) + CriticalEndText(wasCritical), now);
		}

		private static void ForgetTarget(ThreadState th)
		{
			th.Target = Placement.None;
			th.TargetCluster = -1;
			th.TargetReason = PlaceReason.None;
			th.TargetSinceMs = -1.0;
			th.DeferTicks = 0;
			ClearTargetCounts(th);
		}

		/// <summary>
		/// P 核主核：活跃的 P 核线程（含 alwaysBig）依次挑一个空着的 P 核作为主核（理想处理器设在它的主线程上），前台关键线程先挑，
		/// 再是前台进程的其它线程，最后是其它进程的线程，同一类里按需求从高到低（见 CompareHomeOrder）；
		/// 先挑容量（HWP 最高性能）最高的，最吃单核性能的线程落在最快的 P 核上（同 Linux ITMT 按核心优先级放置）——只按负载挑的话，
		/// 最慢的 P 核因为 Windows 平时避开它而常常最空，反倒会把游戏主线程放过去。
		/// 同容量里依次优先原来的主核（不来回换）、不是别的线程原来主核的（不抢）、最近运行的那个（L2 还热）、预计负载最低的；
		/// 已有主核的线程只换到不是别的 P 核线程（含暂时没运行的）主核的 P 核，关键线程只是不抢别的关键线程的（见 ChooseHome）。活跃的 P 核线程多于 P 核时，
		/// 挑不到的线程不设新主核，原来的主核被先挑的线程拿走的还原原来的理想处理器（DropHome）。先做关键线程之间的主核互换（SwapCriticalHomes）。
		/// </summary>
		private void AssignHomeCores(double now)
		{
			if (!_acting || _pDomainCount == 0)
			{
				return;
			}
			SwapCriticalHomes();
			_activeBig.Clear();
			Array.Clear(_homeClaimed, 0, _homeClaimed.Length);
			Array.Clear(_criticalClaimed, 0, _criticalClaimed.Length);
			foreach (Entry e in _entries)
			{
				ThreadState th = e.Thread;
				if (th.Placement != Placement.Big)
				{
					continue;
				}
				if (th.HomeDomain >= 0)
				{
					// 暂时没运行的也占着主核（P 核放置连续 30 秒不运行才回收）：停顿时别的线程挪进它的主核，它回来后又得挪走一个
					_homeClaimed[th.HomeDomain] = true;
					if (th.Critical)
					{
						_criticalClaimed[th.HomeDomain] = true;
					}
				}
				// alwaysBig 的线程不计入 P 核容量保护，但同样需要主核
				if (!th.NoIdeal && RanRecently(th, now))
				{
					_activeBig.Add(e);
				}
			}
			if (_activeBig.Count == 0)
			{
				return;
			}
			_activeBig.Sort(CompareHomeOrder);
			Array.Clear(_homeOwner, 0, _homeOwner.Length);
			foreach (Entry e in _activeBig)
			{
				ThreadState th = e.Thread;
				int target = ChooseHome(e);
				if (target < 0)
				{
					if (th.HomeDomain >= 0)
					{
						if (!TakeBudget())
						{
							break;
						}
						DropHome(th);
					}
					continue;
				}
				if (target == th.HomeDomain)
				{
					_homeOwner[target] = th;
					continue;
				}
				if (!TakeBudget())
				{
					break;
				}
				if (MoveHome(th, target))
				{
					_homeOwner[target] = th;
				}
			}
		}

		/// <summary>
		/// 线程分不到主核（原来的主核被先挑的线程拿走、又没有它能挑的 P 核）：还原原来的理想处理器（Windows 建线程时按进程轮流分的，各线程分散在不同的处理器上），
		/// 不再留着旧主核。集合里没有空闲处理器时，Windows 把醒来的线程排到它理想处理器的队里：留着旧主核的线程排在拿走主核的线程后面；
		/// 分不到的线程一多，好几个线程的理想处理器落在同一个核上，就排在同一个核的队里（Intel GameDev 2023 讲过线程因理想处理器排在一个核上、
		/// 掉帧 135ms 的案例，那个案例还叠加了核心停放）。
		/// </summary>
		private void DropHome(ThreadState th)
		{
			_actuator.RestoreIdeal(th.Tid);
			th.HomeDomain = -1;
			th.Diag.HomeLp = -1;
			_counters.HomeDrops++;
		}

		/// <summary>把线程的主核设为 P 核域 domain（理想处理器设在它的主线程上）；被拒绝（受保护进程）的线程以后不再设主核。</summary>
		private bool MoveHome(ThreadState th, int domain)
		{
			ActResult result = _actuator.SetIdeal(th.Tid, _topology.Cpus[_domains[domain].Lps[0]]);
			if (result == ActResult.Ok)
			{
				th.HomeDomain = domain;
				th.Diag.HomeLp = _domains[domain].Lps[0];
				_counters.HomeSets++;
				return true;
			}
			if (result == ActResult.Denied)
			{
				th.NoIdeal = true;
			}
			return false;
		}

		/// <summary>
		/// 关键线程主核互换：一个关键线程正跑在另一个关键线程主核的主线程上，就把两个的主核对调，只改这两个线程的理想处理器。
		/// 关键线程的集合里有别的关键线程的主核（P 核主线程都忙时宁可用 E 核也不等），被挤下自己主核的那个，Windows 常把它放到
		/// 另一个整核空着的最快的核上，也就是另一个关键线程的主核；它一直在跑的话坐下就不走，那个关键线程醒来只好去 E 核。
		/// 对调后保留的还是那几个核，其它线程的集合不用改；被占了主核的那个下次醒来去对方让出来的核，顺着 Windows 把最久运行的线程放在最快核上的倾向。
		/// 只换成一个的（线程退出、被拒绝），没换成的那个先不设主核，接着在 AssignHomeCores 里按规则重新挑，两个线程不会共用一个主核。
		/// </summary>
		private void SwapCriticalHomes()
		{
			if (_criticalCount < 2)
			{
				return;
			}
			foreach (Entry e in _entries)
			{
				ThreadState a = e.Thread;
				if (!a.Critical || a.HomeDomain < 0 || a.RunningCpu < 0)
				{
					continue;
				}
				int d = _domainOf[a.RunningCpu];
				if (d < 0 || d == a.HomeDomain || !_domains[d].Big || _domains[d].Lps[0] != a.RunningCpu)
				{
					continue;
				}
				ThreadState b = CriticalHomeOwner(d);
				if (b == null)
				{
					continue;
				}
				if (_budget < 2)
				{
					return;
				}
				_budget -= 2;
				int old = a.HomeDomain;
				bool movedA = MoveHome(a, d);
				bool movedB = MoveHome(b, old);
				if (movedA && movedB)
				{
					_counters.HomeSwaps++;
				}
				else if (movedA != movedB)
				{
					ThreadState stuck = movedA ? b : a;
					stuck.HomeDomain = -1;
					stuck.Diag.HomeLp = -1;
				}
			}
		}

		/// <summary>主核是 P 核域 domain 的关键线程，没有为 null。</summary>
		private ThreadState CriticalHomeOwner(int domain)
		{
			foreach (Entry e in _entries)
			{
				if (e.Thread.Critical && e.Thread.HomeDomain == domain)
				{
					return e.Thread;
				}
			}
			return null;
		}

		/// <summary>
		/// 线程的主核：本轮还空着的 P 核域里按 BetterHome 挑最好的，没有可挑的返回 -1。已有主核的线程只换到不是别人原来主核的 P 核
		/// （别人含暂时没运行的 P 核线程），不和别的线程互换：P 核都有主人时，需求接近的两个线程排序来回变、或快核的主人停顿片刻，
		/// 都会反复对调快核与慢核的理想处理器。关键线程（先挑）可以拿走非关键线程原来的主核，只是不抢别的关键线程的。
		/// 集合里去掉了的主核（关键线程的主核，按已设的集合与现在的规则）不挑；原来的主核被去掉了，当作没有主核，可以挑别人原来的主核。
		/// </summary>
		private int ChooseHome(Entry e)
		{
			ThreadState th = e.Thread;
			ulong excluded = th.ExcludedLps | ExcludedFor(e, Placement.Big, false);
			int own = th.HomeDomain;
			if (own >= 0 && Reserved(own, excluded))
			{
				own = -1;
			}
			int warm = th.LastCpu >= 0 ? _domainOf[th.LastCpu] : -1;
			int best = -1;
			for (int i = 0; i < _domains.Length; i++)
			{
				if (!_domains[i].Big || _homeOwner[i] != null || Reserved(i, excluded))
				{
					continue;
				}
				if (th.Critical ? (i != own && _criticalClaimed[i]) : (own >= 0 && i != own && _homeClaimed[i]))
				{
					continue;
				}
				if (best < 0 || BetterHome(i, best, own, warm))
				{
					best = i;
				}
			}
			return best;
		}

		/// <summary>
		/// 分主核的顺序：前台关键线程先挑，再是前台进程的其它线程，最后是其它进程的线程，同一类里按需求从高到低：
		/// 只按需求排的话，别的程序需求高的线程会先占走快核（A 上 Bucky64.exe 需求 1023，拿走了另一个最快的 P 核）。
		/// </summary>
		private int CompareHomeOrder(Entry a, Entry b)
		{
			if (a.Thread.Critical != b.Thread.Critical)
			{
				return a.Thread.Critical ? -1 : 1;
			}
			bool foregroundA = IsForeground(a.Thread);
			if (foregroundA != IsForeground(b.Thread))
			{
				return foregroundA ? -1 : 1;
			}
			return b.Need.CompareTo(a.Need);
		}

		/// <summary>主核候选 a 是否比 b 好：容量高的、原来的主核、不是别人原来的主核、最近运行的、预计负载低的，依次比较。</summary>
		private bool BetterHome(int a, int b, int own, int warm)
		{
			if (_domains[a].Capacity != _domains[b].Capacity)
			{
				return _domains[a].Capacity > _domains[b].Capacity;
			}
			if ((a == own) != (b == own))
			{
				return a == own;
			}
			if (_homeClaimed[a] != _homeClaimed[b])
			{
				return !_homeClaimed[a];
			}
			if ((a == warm) != (b == warm))
			{
				return a == warm;
			}
			return _domains[a].Projected < _domains[b].Projected;
		}

		/// <summary>
		/// 服务停止时调用：清除所有放置，还原理想处理器。只用执行层自己（加锁）的记录，不碰 ETW 线程的跟踪状态，
		/// ETW 线程没有按时退出时也不会和它同时读写线程表。
		/// </summary>
		public int ReleaseAll()
		{
			return _actuator.ReleaseAll();
		}

		/// <summary>线程状态被丢弃（退出或 ID 复用）。</summary>
		public void OnThreadDropped(ThreadState th)
		{
			ResetPlacement(th);
			_actuator.Forget(th.Tid);
		}

		public void OnProcessStopped(int pid)
		{
			_actuator.ForgetProcess(pid);
		}
	}
}
