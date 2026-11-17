using System;
using System.IO;
using System.Text;
using Windows.Storage;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// Last-resort error record for standalone (no debugger) runs: unhandled exceptions used to kill the
    /// app silently, leaving nothing to look at. Appends to LocalFolder\crash.log (capped), readable from
    /// the Settings page. Never throws.
    /// </summary>
    public static class CrashLog
    {
        private const string FileName = "crash.log";
        private const int MaxBytes = 60000;
        private static readonly object _lock = new object();

        public static void Write(string source, Exception ex)
        {
            try
            {
                string text = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + source + "\n" + (ex != null ? ex.ToString() : "(null)") + "\n\n";
                System.Diagnostics.Debug.WriteLine("[CrashLog] " + source + " - " + ex);
                lock (_lock)
                {
                    string old = ReadAll();
                    string all = text + old;
                    if (all.Length > MaxBytes) all = all.Substring(0, MaxBytes);
                    var file = ApplicationData.Current.LocalFolder.CreateFileAsync(FileName, CreationCollisionOption.ReplaceExisting).AsTask().Result;
                    FileIO.WriteTextAsync(file, all).AsTask().Wait();
                }
            }
            catch { }
        }

        /// <summary>Newest entries first. Empty string when there is nothing logged.</summary>
        public static string ReadAll()
        {
            try
            {
                var file = ApplicationData.Current.LocalFolder.GetFileAsync(FileName).AsTask().Result;
                return FileIO.ReadTextAsync(file).AsTask().Result ?? "";
            }
            catch { return ""; }
        }

        /// <summary>The text shown to the user for an exception: message, then the stack (trimmed to what a dialog can hold).</summary>
        public static string Describe(string source, Exception ex)
        {
            string text = source + "\n\n" + (ex != null ? ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace : "(no exception)");
            Exception inner = ex != null ? ex.InnerException : null;
            if (inner != null) text += "\n\nInner: " + inner.GetType().Name + ": " + inner.Message + "\n" + inner.StackTrace;
            return text.Length > 2500 ? text.Substring(0, 2500) + "\n…" : text;
        }

        public static void Clear()
        {
            try
            {
                lock (_lock)
                {
                    var file = ApplicationData.Current.LocalFolder.GetFileAsync(FileName).AsTask().Result;
                    file.DeleteAsync().AsTask().Wait();
                }
            }
            catch { }
        }
    }
}
