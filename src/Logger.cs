using System;
using System.IO;
using System.Text;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    /// <summary>批打日志：同时写命令行与文件。文件放在 %APPDATA%\MPlot\logs，绝不写进图纸目录。</summary>
    public static class Logger
    {
        private static readonly object _lock = new object();
        private static string _sessionFile;
        private static bool _disabled;
        // 新模块可在同步调用范围内临时重定向既有扫描器的诊断输出；默认 null，原打印日志行为不变。
        [System.ThreadStatic]
        private static Action<string, string, bool> _scopedSink;

        private sealed class ScopedLog : IDisposable
        {
            private readonly Action<string, string, bool> _previous;
            private bool _disposed;
            public ScopedLog(Action<string, string, bool> previous) { _previous = previous; }
            public void Dispose()
            {
                if (_disposed) return;
                _scopedSink = _previous;
                _disposed = true;
            }
        }

        /// <summary>临时隔离可复用扫描器的日志；离开 using 后恢复主打印模块原日志通道。</summary>
        public static IDisposable BeginScoped(Action<string, string, bool> sink)
        {
            Action<string, string, bool> previous = _scopedSink;
            _scopedSink = sink;
            return new ScopedLog(previous);
        }

        public static string SessionFile
        {
            get
            {
                if (_sessionFile == null)
                {
                    string dir = Path.Combine(FrameLibrary.EnsureDir(), "logs");
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    _sessionFile = Path.Combine(dir, "MPlot-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
                }
                return _sessionFile;
            }
        }

        public static void ResetSession() { _sessionFile = null; }

        public static void Info(string msg) { Write("INFO ", msg, true); }
        public static void Warn(string msg) { Write("WARN ", msg, true); }
        public static void Error(string msg) { Write("ERROR", msg, true); }
        public static void Error(string msg, Exception ex)
        {
            Write("ERROR", msg + Environment.NewLine + (ex == null ? "" : ex.ToString()), true);
        }
        /// <summary>只写文件、不刷命令行，避免高频输出打断交互。</summary>
        public static void Verbose(string msg) { Write("DEBUG", msg, false); }

        private static void Write(string level, string msg, bool toConsole)
        {
            Action<string, string, bool> scoped = _scopedSink;
            if (scoped != null)
            {
                try { scoped(level, msg, toConsole); } catch { }
                return;
            }
            if (_disabled) return;
            try
            {
                lock (_lock)
                {
                    string line = DateTime.Now.ToString("HH:mm:ss.fff") + " [" + level + "] " + msg;
                    File.AppendAllText(SessionFile, line + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch { _disabled = true; }   // 日志盘不可写时绝不拖垮批打

            if (!toConsole) return;
            try
            {
                var doc = AcCore.DocumentManager.MdiActiveDocument;
                if (doc != null && doc.Editor != null) doc.Editor.WriteMessage("\nM批打: " + msg);
            }
            catch { }
        }
    }
}
