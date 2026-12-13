using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace MPlot.AutoFrame
{
    /// <summary>V2 自动套图框模块独立日志；不碰原打印模块的 Logger。</summary>
    internal static class AutoFrameLog
    {
        private static readonly object Gate = new object();
        private static string LogPath
        {
            get { return Path.Combine(FrameLibrary.EnsureDir(), "AutoFrame", "auto-frame.log"); }
        }

        public static void Write(string level, string message, Exception error)
        {
            try
            {
                string path = LogPath;
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                lock (Gate)
                {
                    FileInfo fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > 1024 * 1024)
                    {
                        string old = path + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                        + " [AutoFrame/" + level + "] " + (message ?? "")
                        + (error == null ? "" : " | " + error.ToString()) + Environment.NewLine;
                    File.AppendAllText(path, line, new UTF8Encoding(false));
                }
            }
            catch { }
        }

        public static void Error(string message, Exception error) { Write("ERROR", message, error); }
        public static void Warn(string message) { Write("WARN", message, null); }
        public static void Info(string message) { Write("INFO", message, null); }
    }
}
