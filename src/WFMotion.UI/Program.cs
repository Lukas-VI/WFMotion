using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace WFMotion.UI
{
    internal static class Native
    {
        public const int SW_RESTORE = 9;
        [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    }

    internal static class Program
    {
        private static string CrashLog =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WFMotion", "crash.log");

        private static void Log(string what, Exception ex)
        {
            try
            {
                string path = CrashLog;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.AppendAllText(path, $"[{DateTime.Now:u}] {what}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
            }
            catch { }
        }

        private static void Trace(string s)
        {
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WFMotion", "startup.log");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {s}{Environment.NewLine}");
            }
            catch { }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            Trace("Main args=[" + string.Join("|", args) + "]");
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("UnhandledException", e.ExceptionObject as Exception ?? new Exception("?"));
            Application.ThreadException += (_, e) => Log("ThreadException", e.Exception);

            try
            {
                // 单实例：重复双击时把已有窗口顶到前面，而不是静默退出
                using var mutex = new System.Threading.Mutex(true, @"Local\WFMotion.SingleInstance", out bool isFirst);
                if (!isFirst)
                {
                    var existing = System.Diagnostics.Process.GetProcessesByName("WFMotion")
                        .FirstOrDefault(p => p.Id != Environment.ProcessId);
                    if (existing != null)
                    {
                        Native.ShowWindow(existing.MainWindowHandle, Native.SW_RESTORE);
                        Native.SetForegroundWindow(existing.MainWindowHandle);
                    }
                    return;
                }

                ApplicationConfiguration.Initialize();
                Trace("Initialize ok");

                if (args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
                {
                    using var form = new MainWindow(args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)));
                    Trace("selftest: ctor ok");
                    form.Show();
                    var until = DateTime.UtcNow.AddSeconds(2);
                    while (DateTime.UtcNow < until)
                    {
                        Application.DoEvents();
                        Thread.Sleep(30);
                    }
                    form.Close();
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "wfmotion-selftest.txt"),
                                      "MainWindow ok " + DateTime.Now.ToString("HH:mm:ss"));
                    return;
                }

                var mw = new MainWindow();
                Trace("MainWindow ctor ok, Visible=" + mw.Visible + " Bounds=" + mw.Bounds);
                Application.Run(mw);
                Trace("Application.Run returned");
            }
            catch (Exception ex)
            {
                Log("Startup", ex);
                MessageBox.Show("WFMotion 启动失败：\r\n\r\n" + ex.Message + "\r\n\r\n详细信息已写入：\r\n" + CrashLog,
                                "WFMotion", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}




