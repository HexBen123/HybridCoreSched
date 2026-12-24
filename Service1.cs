using System.ServiceProcess;
using System.Threading;

namespace HybridCoreSched
{
	public partial class Service1 : ServiceBase
	{
		private SchedulerHost _host;

		public Service1()
		{
			InitializeComponent();
			CanShutdown = true;
			CanHandlePowerEvent = true;
		}

		protected override void OnStart(string[] args)
		{
			SchedulerHost host = new SchedulerHost();
			Volatile.Write(ref _host, host);
			// 拓扑探测与电源计划写入可能耗时数秒，放到后台线程，避免阻塞服务控制管理器
			Thread starter = new Thread(host.Start) { IsBackground = true, Name = "HybridCoreSched-Start" };
			starter.Start();
		}

		protected override void OnStop()
		{
			RequestAdditionalTime(20000);
			StopHost();
		}

		protected override void OnShutdown()
		{
			SchedulerHost host = Interlocked.Exchange(ref _host, null);
			if (host != null)
			{
				host.Shutdown();
			}
		}

		protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
		{
			SchedulerHost host = Volatile.Read(ref _host);
			if (host != null)
			{
				switch (powerStatus)
				{
				case PowerBroadcastStatus.PowerStatusChange:
					host.NotifyPowerEvent(false);
					break;
				case PowerBroadcastStatus.ResumeAutomatic:
				case PowerBroadcastStatus.ResumeSuspend:
					host.NotifyPowerEvent(true);
					break;
				}
			}
			return true;
		}

		private void StopHost()
		{
			SchedulerHost host = Interlocked.Exchange(ref _host, null);
			if (host != null)
			{
				host.Dispose();
			}
		}
	}
}
