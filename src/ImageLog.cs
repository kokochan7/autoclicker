using System;
using System.IO;
using System.Text;

namespace AutoClicker
{
    /// <summary>
    /// A small text log of what the icon watcher saw and did (%APPDATA%\Curad\image-log.txt), so a missed press
    /// can be traced afterwards: the match % each minute, every appearance, press and error. Kept under 1 MB.
    /// </summary>
    internal static class ImageLog
    {
        private const long MaxBytes = 1024 * 1024;
        private static readonly object Gate = new object();

        public static string PathName =>
            Path.Combine(Path.GetDirectoryName(AppSettings.DefaultPath), "image-log.txt");

        public static void Write(string line)
        {
            try
            {
                lock (Gate)
                {
                    string path = PathName;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        string old = path + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch
            {
                // Logging must never break the watcher.
            }
        }
    }
}
