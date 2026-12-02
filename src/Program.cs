using System;
using System.Threading;
using System.Windows.Forms;

namespace AutoClicker
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, @"Local\AutoClicker.SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("AutoClicker is already running. Look for its icon in the system tray.", "AutoClicker",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                try { Native.SetProcessDPIAware(); } catch { }
                // 1 ms timer resolution so short delays (like 10 ms) are accurate.
                Native.timeBeginPeriod(1);
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);

                    string path = AppSettings.DefaultPath;
                    var settings = AppSettings.Load(path);
                    if (settings.Macros.Count == 0)
                        settings.Macros.Add(new Macro { Name = "Auto repeat", Mode = PlaybackMode.Toggle, DelayMs = 200 });

                    bool startHidden = Array.Exists(args, a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
                    Application.Run(new MainForm(settings, path, startHidden));
                }
                catch (Exception ex)
                {
                    MessageBox.Show("AutoClicker hit an error and has to close:\n\n" + ex.Message, "AutoClicker",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally
                {
                    Native.timeEndPeriod(1);
                }
            }
        }
    }
}
