using System;
using System.Collections.Generic;

namespace HybridCoreSched
{
	/// <summary>
	/// 本服务各长期线程的 CPU 周期（QueryThreadCycleTime，与进程周期数同口径）：线程开始时登记自己，状态线程定期读取，
	/// 把本服务的开销拆到事件处理与决策、PDH 频率采样、状态文件、电源设置核对各部分。句柄随进程退出关闭。
	/// </summary>
	internal static class ThreadCycleMeter
	{
		private static readonly object Sync = new object();

		private static readonly List<KeyValuePair<string, IntPtr>> Threads = new List<KeyValuePair<string, IntPtr>>();

		/// <summary>由要计量的线程自己调用一次。</summary>
		public static void Register(string name)
		{
			IntPtr handle = NativeMethods.OpenThread(NativeMethods.THREAD_QUERY_LIMITED_INFORMATION, false, NativeMethods.GetCurrentThreadId());
			if (handle == IntPtr.Zero)
			{
				return;
			}
			lock (Sync)
			{
				Threads.Add(new KeyValuePair<string, IntPtr>(name, handle));
			}
		}

		/// <summary>各登记线程当前的累计周期数（读取失败的线程不在结果里）。</summary>
		public static List<KeyValuePair<string, ulong>> Read()
		{
			List<KeyValuePair<string, ulong>> result = new List<KeyValuePair<string, ulong>>();
			lock (Sync)
			{
				foreach (KeyValuePair<string, IntPtr> thread in Threads)
				{
					ulong cycles;
					if (NativeMethods.QueryThreadCycleTime(thread.Value, out cycles))
					{
						result.Add(new KeyValuePair<string, ulong>(thread.Key, cycles));
					}
				}
			}
			return result;
		}
	}
}
