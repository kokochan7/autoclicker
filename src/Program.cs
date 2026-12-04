using System;
using System.Threading;
using System.Windows.Forms;

namespace AutoClicker
{
    /// <summary>Counts playing macros and keeps the 1 ms Windows timer on while at least one plays.</summary>
    internal static class TimerResolution
    {
        private static readonly object Gate = new object();
        private static int _count;

        public static void Hint(bool playing)
        {
            lock (Gate)
            {
                if (playing) { if (_count++ == 0) Native.timeBeginPeriod(1); }
                else if (_count > 0 && --_count == 0) Native.timeEndPeriod(1);
            }
        }

        public static void ReleaseAll()
        {
            lock (Gate)
            {
                if (_count > 0) Native.timeEndPeriod(1);
                _count = 0;
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, @"Local\Curad.SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show(AppInfo.Name + " is already running. Look for its icon in the system tray.", AppInfo.Name,
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                try { Native.SetProcessDPIAware(); } catch { }
                // Windows 11 slows down apps that sit hidden in the tray (power throttling), and stops honouring
                // their 1 ms timer. Opt out, so the icon watcher and key repeat keep their timing in the background.
                Native.DisablePowerThrottling();
                // 1 ms timer resolution so short delays (like 10 ms) are accurate, but only while a macro plays:
                // keeping it on all the time costs power, especially on laptops.
                MacroRunner.PlayingHint = TimerResolution.Hint;
                ForegroundApp.Start();
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);

                    string path = AppSettings.DefaultPath;
                    var settings = AppSettings.LoadDefault();
                    if (settings.Macros.Count == 0)
                        settings.Macros.Add(new Macro { Name = "Auto repeat", Mode = PlaybackMode.Toggle, DelayMs = 200 });

                    bool startHidden = Array.Exists(args, a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
                    Application.Run(new MainForm(settings, path, startHidden));
                }
                catch (Exception ex)
                {
                    MessageBox.Show(AppInfo.Name + " hit an error and has to close:\n\n" + ex.Message, AppInfo.Name,
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally
                {
                    TimerResolution.ReleaseAll();
                }
            }
        }
    }
}
