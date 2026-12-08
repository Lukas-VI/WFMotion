using System;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace WFMotion.UI
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            ApplicationConfiguration.Initialize();

            if (args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
            {
                using var form = new MainWindow();
                form.Show();
                var until = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < until)
                {
                    Application.DoEvents();
                    Thread.Sleep(30);
                }
                form.Close();
                try
                {
                    System.IO.File.WriteAllText(
                        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wfmotion-selftest.txt"),
                        "MainWindow ok " + DateTime.Now.ToString("HH:mm:ss"));
                }
                catch { }
                return;
            }

            Application.Run(new MainWindow());
        }
    }
}
