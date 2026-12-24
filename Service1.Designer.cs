using System.ComponentModel;
using System.ServiceProcess;

namespace HybridCoreSched
{
	public partial class Service1
	{
		private IContainer components;

		protected override void Dispose(bool disposing)
		{
			if (disposing && components != null)
			{
				components.Dispose();
			}
			base.Dispose(disposing);
		}

		private void InitializeComponent()
		{
			components = new Container();
			// 与 HybridCoreSched-service.ps1 里 sc create 的服务名一致（也是事件日志里的来源名）
			base.ServiceName = "HybridCoreSched";
		}
	}
}
