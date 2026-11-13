using System;
using System.Diagnostics;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>
    /// Debug-output log for the 3D terrain page: every line carries the wall-clock time, the
    /// milliseconds since the page was entered, and the managed thread id, so a pasted log shows
    /// both WHEN things happened and WHETHER two things really ran in parallel (or one sat
    /// waiting on another). Written to Debug.WriteLine, i.e. the Visual Studio Output window
    /// while debugging.
    ///
    /// Static and unsynchronised on purpose: Debug.WriteLine is thread-safe, and the only shared
    /// state is the stopwatch reference, replaced once per page visit.
    /// </summary>
    internal static class Terrain3DLog
    {
        private static Stopwatch _clock = Stopwatch.StartNew();

        public static void Reset()
        {
            _clock = Stopwatch.StartNew();
            Write("======== 3D terrain page entered ========");
        }

        public static long ElapsedMs { get { return _clock.ElapsedMilliseconds; } }

        public static void Write(string message)
        {
            Debug.WriteLine("[T3D " + DateTime.Now.ToString("HH:mm:ss.fff") + " +" + _clock.ElapsedMilliseconds +
                            "ms t" + Environment.CurrentManagedThreadId + "] " + message);
        }
    }
}
