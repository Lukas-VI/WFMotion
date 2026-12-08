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

            bool selftest = args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase));
            bool gaze = args.Any(a => a.Equals("--gaze", StringComparison.OrdinalIgnoreCase));

            Func<Form> factory = gaze ? () => new GazeForm() : () => new MainForm();

            if (selftest)
            {
                // build the window, pump messages briefly, exit 0 -> lets CI check the UI boots
                using var form = factory();
                form.Show();
                var until = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < until)
                {
                    Application.DoEvents();
                    Thread.Sleep(30);
                }
                form.Close();
                return;
            }

            Application.Run(factory());
        }
    }
}
