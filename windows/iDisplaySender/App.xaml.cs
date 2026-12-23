using System;
using System.IO;
using System.Windows;
using System.Runtime.InteropServices;

namespace iDisplaySender
{
    /// <summary>把关键运行日志持久化到本地，便于排查连接异常（超过 128KB 自动截断）。</summary>
    internal static class AppLog
    {
        private static readonly object Sync = new object();
        internal static Action<string> OnMessage;

        private static string LogPath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iDisplayClone");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return Path.Combine(dir, "session.log");
            }
        }

        public static void Write(string msg)
        {
            try
            {
                string line = DateTime.Now.ToString("HH:mm:ss") + " " + msg;
                Action<string> h = OnMessage;
                if (h != null) h(line);
                lock (Sync)
                {
                    string p = LogPath;
                    FileInfo fi = new FileInfo(p);
                    if (fi.Exists && fi.Length > 128 * 1024) File.Delete(p);
                    File.AppendAllText(p, line + Environment.NewLine);
                }
            }
            catch { }
        }
    }

    public partial class App : Application
    {
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();

        protected override void OnStartup(StartupEventArgs e)
        {
            try { SetProcessDPIAware(); } catch { }
            DispatcherUnhandledException += App_DispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;

            // 一次性管理员安装虚拟扩展屏：不打开主窗口，静默完成后退出
            if (e.Args != null && e.Args.Length > 0 && e.Args[0] == VirtualDisplayManager.SetupArg)
            {
                int cw = 2048, ch = 1536;
                if (e.Args.Length >= 3)
                {
                    int w, h;
                    if (int.TryParse(e.Args[1], out w) && w >= 64 && w <= 16384) cw = w;
                    if (int.TryParse(e.Args[2], out h) && h >= 64 && h <= 16384) ch = h;
                }
                VirtualDisplayManager.RunSetup(AppLog.Write, cw, ch);
                Shutdown();
                return;
            }

            StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
            base.OnStartup(e);
        }

        private static void App_DispatcherUnhandledException(object sender,
            System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            AppLog.Write("UI 未捕获异常: " + e.Exception.GetType().Name + ": " + e.Exception.Message +
                         Environment.NewLine + e.Exception.StackTrace);
            e.Handled = true;
        }

        private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            Exception ex = e.ExceptionObject as Exception;
            if (ex != null)
                AppLog.Write("后台未捕获异常: " + ex.GetType().Name + ": " + ex.Message +
                             Environment.NewLine + ex.StackTrace);
        }
    }
}
