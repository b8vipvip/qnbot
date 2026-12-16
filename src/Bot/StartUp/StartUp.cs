using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using Bot.AssistWindow.NotifyIcon;
using Bot.Common;
using Bot.Common.Account;
using BotLib;
using BotLib.Extensions;

namespace Bot.SingleStartUp
{
	public class StartUp
	{
		[STAThread]
		public static void Main(string[] args)
		{
			try
			{
                // 检查当前用户是否已经是管理员
                bool isRuningAdmin = IsRuningForAdmin();

                if (!isRuningAdmin)
                {
                    // 如果不是管理员，使用提升权限启动当前应用程序
                    RestartElevated();
                    return;
                }

                bool createdNew;
                using (new Mutex(true, "qnrobot", out createdNew))
				{
					if (createdNew)
					{
                        KillProcess();

                        // 如果永久数据目录被用户误删为空，不要因为旧迁移标记存在而静默启动空数据库。
                        // 清除标记后重新进入旧数据发现/首次初始化流程。
                        ResetMigrationMarkerWhenPersistentDataIsMissing();

                        // 必须在日志、PersistentParams、DbHelper 等任何可能打开数据库的组件之前执行。
                        if (!UserDataMigrationManager.PrepareBeforeAppStartup())
                        {
                            return;
                        }

						AppLife.Init();
                        DbHelper.EnsureInitialized();
						App app = new App();
						app.InitializeComponent();
						app.Run(WndNotifyIcon.Inst);
					}
					else
					{
                        MessageBox.Show("软件已经运行了！", Params.AppName);
						var app = Application.Current;
						if (app != null)
						{
							app.Shutdown();
						}
					}
				}
			}
			catch (Exception ex)
			{
                MessageBox.Show("OnStartup:" + ex.Message, Params.AppName);
				Log.Exception(ex);
			}
		}

        private static void ResetMigrationMarkerWhenPersistentDataIsMissing()
        {
            if (UserDataMigrationManager.HasPendingImportWithMissingInstalledData()) return;

            var markerPath = Path.Combine(PathEx.UserDataRoot, "data-migration-v2.done");
            if (!File.Exists(markerPath))
            {
                return;
            }

            Directory.CreateDirectory(PathEx.DataDir);
            if (!Directory.EnumerateFileSystemEntries(PathEx.DataDir).Any())
            {
                File.Delete(markerPath);
            }
        }

		private static bool IsRuningFromExplorer()
		{
			return Process.GetCurrentProcess().Parent().ProcessName.ToLower() == "explorer";
		}


		private static void KillProcess()
		{
            var processes = Process.GetProcessesByName("Bot");
			var curProcess = Process.GetCurrentProcess();
			foreach (var p in processes.xSafeForEach())
			{
                if (p.Id != curProcess.Id)
				{
					p.Kill();
				}
			}
		}

        private static bool IsRuningForAdmin()
        {
            WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }

        private static void RestartElevated()
        {
            // 获取当前执行的exe文件路径
            string exeName = System.Reflection.Assembly.GetExecutingAssembly().Location;

            // 启动新的进程，以管理员权限运行
            System.Diagnostics.ProcessStartInfo processStartInfo = new System.Diagnostics.ProcessStartInfo();
            processStartInfo.UseShellExecute = true;
            processStartInfo.Verb = "runas";
            processStartInfo.FileName = exeName;

            try
            {
                Process.Start(processStartInfo);
				Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                MessageBox.Show("提升权限失败: " + ex.Message, "错误");
            }
        }

	}
}
