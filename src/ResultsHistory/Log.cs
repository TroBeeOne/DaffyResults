using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace ResultsHistory
{
    /// <summary>
    /// Diagnostics go to an Output window pane named "Results History" (in memory, never to disk).
    /// Never logs result data or connection strings.
    /// </summary>
    internal static class Log
    {
        private static readonly Guid PaneGuid = new Guid("0f6e4c2a-8b1d-4e3f-a5c7-9d2b4f6e8a13");
        private static IVsOutputWindowPane _pane;

        public static void Initialize(IVsOutputWindow outputWindow)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var g = PaneGuid;
                outputWindow.CreatePane(ref g, "Results History", 1, 0);
                outputWindow.GetPane(ref g, out _pane);
            }
            catch { _pane = null; }
        }

        public static void Info(string message) => Write("info", message);

        public static void Error(string where, Exception ex) =>
            Write("error", $"{where}: {(ex is System.Reflection.TargetInvocationException t && t.InnerException != null ? t.InnerException : ex)}");

        private static void Write(string level, string message)
        {
            try
            {
                var line = $"[{DateTime.Now:HH:mm:ss.fff}] {level} t{Thread.CurrentThread.ManagedThreadId}: {message}\r\n";
                if (_pane != null) _pane.OutputStringThreadSafe(line);
                else Debug.Write(line);
            }
            catch { /* logging must never throw */ }
        }
    }
}
