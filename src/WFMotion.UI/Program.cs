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

            // --selftest: build the window, pump a few messages, exit with 0.
            // Lets CI / the console verify the UI comes up without leaving a window open.
            if (args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
            {
                using var form = new MainForm();
                form.Show();
                var until = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < until)
                {
                    Application.DoEvents();
                    Thread.Sleep(30);
                }
                form.Close();
                Console.WriteLine("selftest ok");
                return;
            }

            Application.Run(new MainForm());
        }
    }
}
