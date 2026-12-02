using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Windows.Storage;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// A trail of what the app was doing, for crashes that leave nothing else behind: a native fault or running out of memory kills the process before
    /// any exception handler runs. The last lines (page changes, memory use every few seconds) are kept in LocalFolder\breadcrumbs.log; the app writes
    /// "SUSPEND" there when it is suspended or closed in the ordinary way. At the next start, a trail that does not end in SUSPEND means the previous
    /// run died, and <see cref="TakePreviousRunReport"/> returns it so it can be shown and put into the crash log.
    /// </summary>
    public static class Breadcrumbs
    {
        private const string FileName = "breadcrumbs.log";
        private const int MaxLines = 40;
        private static readonly object _lock = new object();
        private static readonly List<string> _lines = new List<string>();
        private static bool _stopped;

        /// <summary>Reads the previous run's trail. Null when it ended normally (or there is none). Call before the first <see cref="Add"/>.</summary>
        public static string TakePreviousRunReport()
        {
            try
            {
                StorageFile file = ApplicationData.Current.LocalFolder.GetFileAsync(FileName).AsTask().Result;
                string text = FileIO.ReadTextAsync(file).AsTask().Result ?? "";
                string trimmed = text.TrimEnd();
                if (trimmed.Length == 0 || trimmed.EndsWith("SUSPEND") || trimmed.EndsWith("HIDDEN")) return null;
                return trimmed;
            }
            catch { return null; }
        }

        public static void Add(string what)
        {
            try
            {
                lock (_lock)
                {
                    if (_stopped) return;
                    _lines.Add(DateTime.Now.ToString("HH:mm:ss") + " " + what + "  [" + MemoryText() + "]");
                    if (_lines.Count > MaxLines) _lines.RemoveAt(0);
                }
                Task.Run(() => Flush());
            }
            catch { }
        }

        /// <summary>Marks the run as ended normally (app suspended). Nothing is added after it until <see cref="Resume"/>.</summary>
        public static void Suspend() { Stop("SUSPEND"); }

        /// <summary>The window left the screen (the app was swiped away from the running-apps list, or the user went elsewhere). With a debugger attached
        /// (F5) Windows does not suspend the app, so no Suspending event comes and the process is simply killed: this is the marker that tells the next start
        /// the run ended on purpose.</summary>
        public static void Hidden() { Stop("HIDDEN"); }

        private static void Stop(string marker)
        {
            try
            {
                lock (_lock)
                {
                    _lines.Add(DateTime.Now.ToString("HH:mm:ss") + " " + marker);
                    if (_lines.Count > MaxLines) _lines.RemoveAt(0);
                    _stopped = true;
                    WriteFile();
                }
            }
            catch { }
        }

        public static void Resume()
        {
            lock (_lock) { _stopped = false; }
            Add("RESUME");
        }

        private static void Flush()
        {
            lock (_lock) { WriteFile(); }
        }

        private static void WriteFile()
        {
            try
            {
                string text = string.Join("\n", _lines.ToArray()) + "\n";
                StorageFile file = ApplicationData.Current.LocalFolder.CreateFileAsync(FileName, CreationCollisionOption.ReplaceExisting).AsTask().Result;
                FileIO.WriteTextAsync(file, text).AsTask().Wait();
            }
            catch { }
        }

        private static string MemoryText()
        {
            try
            {
                return (Windows.System.MemoryManager.AppMemoryUsage / 1048576UL) + "/" + (Windows.System.MemoryManager.AppMemoryUsageLimit / 1048576UL) + " MB";
            }
            catch { return "mem ?"; }
        }
    }
}
