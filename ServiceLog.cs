using System;
using System.IO;
using System.Text;

namespace HybridCoreSched
{
	/// <summary>
	/// 服务日志：写在 exe 所在目录的 HybridCoreSched.log，超过 1MB 时轮转为 HybridCoreSched.log.1。
	/// </summary>
	internal static class ServiceLog
	{
		private const long MaxBytes = 1024 * 1024;

		private static readonly object Sync = new object();

		public static readonly string LogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "HybridCoreSched.log");

		private static readonly string BackupPath = LogPath + ".1";

		public static void Info(string message)
		{
			Write("信息", message);
		}

		public static void Warn(string message)
		{
			Write("警告", message);
		}

		public static void Error(string message)
		{
			Write("错误", message);
		}

		public static void Error(string message, Exception ex)
		{
			Write("错误", message + "：" + ex);
		}

		private static void Write(string level, string message)
		{
			string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + level + "] " + message + Environment.NewLine;
			lock (Sync)
			{
				try
				{
					FileInfo info = new FileInfo(LogPath);
					if (info.Exists && info.Length > MaxBytes)
					{
						// 复制后截断，避免删除文件
						File.Copy(LogPath, BackupPath, true);
						File.WriteAllText(LogPath, string.Empty, Encoding.UTF8);
					}
					File.AppendAllText(LogPath, line, Encoding.UTF8);
				}
				catch (IOException)
				{
				}
				catch (UnauthorizedAccessException)
				{
				}
			}
		}
	}
}
