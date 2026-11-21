using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.Background;
using Windows.Devices.Geolocation;
using Windows.Storage;
using MapyCzWpClientRT.Sharing;

namespace MapyCzWpClientRT.Background
{
    /// <summary>
    /// Timer background task for "Find phone" (sends this phone's position to Mapy.com).
    /// Runs in backgroundtaskhost.exe, NOT in the app process: no shared memory with the app, state goes through
    /// ApplicationData. WP8.1 limits: CPU 2 s per 15 min, wall clock about 30 s, memory 16 to 40 MB, minimum TimeTrigger
    /// interval 30 min, no run in Battery Saver. See br4-research/PHONE-ACCOUNT-SHARING-PLAN.md.
    ///
    /// Work: one GPS fix, then PositionUploader (token refresh if needed + one POST to pro.mapy.com/share-position). Wall time and process CPU of
    /// each phase are stored in LocalSettings ("BgTask.*") and shown on Settings > Diagnostika, the account/upload state in "Sharing.*".
    /// </summary>
    public sealed class SharePositionTask : IBackgroundTask
    {
        /// <summary>Changes whenever the task logic changes; shown in Settings so a stale deployed .winmd is obvious.</summary>
        private const string BuildStamp = "6: run history";

        public void Run(IBackgroundTaskInstance taskInstance)
        {
            BackgroundTaskDeferral deferral = taskInstance.GetDeferral();
            var cts = new CancellationTokenSource();
            bool cancelled = false;
            taskInstance.Canceled += delegate (IBackgroundTaskInstance sender, BackgroundTaskCancellationReason reason)
            {
                cancelled = true;
                Record("BgTask.LastCancelReason", reason.ToString());
                try { cts.Cancel(); } catch (Exception) { }
            };
            DoWork(taskInstance, deferral, cts, delegate { return cancelled; });
        }

        private static async void DoWork(IBackgroundTaskInstance taskInstance, BackgroundTaskDeferral deferral,
                                         CancellationTokenSource cts, Func<bool> isCancelled)
        {
            Stopwatch wall = Stopwatch.StartNew();
            string cpuError;
            long cpuAtStart = CpuTime.ProcessCpu100ns(out cpuError);
            DateTimeOffset startedAt = DateTimeOffset.Now;
            string trigger = "?", gpsInfo = "-", outcome = "?";
            int cpuRunMs = -1;
            _tries = 0;
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                int runs = values.ContainsKey("BgTask.Runs") ? (int)values["BgTask.Runs"] : 0;
                values["BgTask.Runs"] = runs + 1;
                values["BgTask.LastStartUtc"] = DateTimeOffset.UtcNow.ToString("o");
                values["BgTask.Build"] = BuildStamp;
                try { if (taskInstance.Task != null) trigger = taskInstance.Task.Name; else trigger = "(bez registrace, např. z VS)"; }
                catch (Exception ex) { trigger = "chyba: " + ex.GetType().Name; }
                values["BgTask.LastTrigger"] = trigger;

                if (!SharingSettings.Enabled) { values["BgTask.P.Upload"] = "skipped: sharing is off"; outcome = "sharing is off"; }
                else if (SharingSettings.Paused)
                {
                    values["BgTask.P.Upload"] = "skipped: paused";
                    SharingSettings.LastUploadResult = "background: paused"; outcome = "paused";
                }
                else if (!AccountStore.HasAccount)
                {
                    values["BgTask.P.Upload"] = "skipped: not signed in";
                    SharingSettings.LastUploadResult = "background: not signed in"; outcome = "not signed in";
                }
                else if (await TokenOrNull() == null)
                {
                    // Refresh failed (refresh token rejected = the account was signed out locally, or no network): no point waiting for the GPS.
                    values["BgTask.P.Upload"] = "skipped: no access token";
                    SharingSettings.LastUploadResult = "background: no access token (" + SznAuth.LastTokenError + ")"; outcome = "no access token";
                }
                else
                {
                    Geoposition pos = null;
                    await Phase("Gps", async delegate { pos = await ReadGps(cts.Token); return "fix, accuracy " + (int)pos.Coordinate.Accuracy + " m, age " + (int)(DateTimeOffset.Now - pos.Coordinate.Timestamp).TotalSeconds + " s"; });
                    if (pos != null)
                        gpsInfo = pos.Coordinate.Point.Position.Latitude.ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture) + ", " +
                                  pos.Coordinate.Point.Position.Longitude.ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture) + " +-" + (int)pos.Coordinate.Accuracy + " m, fix age " +
                                  (int)(DateTimeOffset.Now - pos.Coordinate.Timestamp).TotalSeconds + " s";
                    if (pos != null && !isCancelled())
                    {
                        BasicGeoposition bp = pos.Coordinate.Point.Position;
                        double? az = pos.Coordinate.Heading;
                        await Phase("Upload", delegate { return PositionUploader.UploadAsync(bp.Latitude, bp.Longitude, pos.Coordinate.Accuracy, az, pos.Coordinate.Timestamp, "background"); });
                    }
                    else if (pos == null) SharingSettings.LastUploadResult = "background: no GPS fix";
                    outcome = SharingSettings.LastUploadResult;
                }

                values["BgTask.LastElapsedMs"] = (int)wall.ElapsedMilliseconds;
                values["BgTask.LastCancelled"] = isCancelled();

                // CPU time (user + kernel) of this process: during the run, and in total since the host process started
                // (the total includes the host's own start-up, which presumably also counts against the 2 s quota).
                long cpuAtEnd = CpuTime.ProcessCpu100ns(out cpuError);
                if (cpuAtStart >= 0 && cpuAtEnd >= 0)
                {
                    cpuRunMs = (int)((cpuAtEnd - cpuAtStart) / 10000);
                    values["BgTask.LastCpuRunMs"] = cpuRunMs;
                    values["BgTask.LastCpuProcessMs"] = (int)(cpuAtEnd / 10000);
                    values.Remove("BgTask.CpuError");
                }
                else values["BgTask.CpuError"] = cpuError;
            }
            catch (Exception ex)
            {
                Record("BgTask.LastError", ex.GetType().Name + ": " + ex.Message);
                outcome = "error " + ex.GetType().Name;
            }
            finally
            {
                await AppendHistory(startedAt, wall.ElapsedMilliseconds, cpuRunMs, trigger, gpsInfo, _tries, outcome + (isCancelled() ? " (cancelled by system)" : ""));
                deferral.Complete();
            }
        }

        /// <summary>Runs one measured phase and stores "BgTask.P.&lt;name&gt;" = "result, wall ms, cpu ms".</summary>
        private static async Task Phase(string name, Func<Task<string>> work)
        {
            Stopwatch sw = Stopwatch.StartNew();
            string err;
            long c0 = CpuTime.ProcessCpu100ns(out err);
            string result;
            try { result = await work(); }
            catch (OperationCanceledException) { result = "cancelled"; }
            catch (Exception ex) { result = ex.GetType().Name + ": " + ex.Message; if (result.Length > 120) result = result.Substring(0, 120); }
            long c1 = CpuTime.ProcessCpu100ns(out err);
            string cpu = (c0 >= 0 && c1 >= 0) ? ((c1 - c0) / 10000) + " ms CPU" : "CPU ?";
            Record("BgTask.P." + name, result + " | " + sw.ElapsedMilliseconds + " ms wall, " + cpu);
        }

        /// <summary>
        /// A position fix that wakes the GPS chip and refines: the first request asks for a FRESH fix (maximumAge 0, a cached one would not wake the chip),
        /// then it asks again every 2.5 s and keeps the most accurate one, stopping early at 50 m or better, at the latest after 20 s (wall clock only,
        /// waiting costs no CPU; each request is ~15-46 ms CPU) or when the process CPU time passes 1.2 s of the 2 s quota (the upload still needs ~0.9 s).
        /// A fresh but poor fix (after a reboot: +-1 km) is still preferred to an old one; only when nothing fresh arrives at all a fix up to 10 min old is
        /// used (its own timestamp goes to the server, so the age is visible).
        /// </summary>
        private static async Task<Geoposition> ReadGps(CancellationToken ct)
        {
            var geo = new Geolocator { DesiredAccuracyInMeters = 10 };
            Stopwatch wall = Stopwatch.StartNew();
            Geoposition best = null;
            int tries = 0;
            while (wall.Elapsed < TimeSpan.FromSeconds(20) && !ct.IsCancellationRequested)
            {
                tries++;
                try
                {
                    TimeSpan left = TimeSpan.FromSeconds(20) - wall.Elapsed;
                    Geoposition g = await geo.GetGeopositionAsync(TimeSpan.Zero, left < TimeSpan.FromSeconds(6) ? left : TimeSpan.FromSeconds(6)).AsTask(ct);
                    if (best == null || g.Coordinate.Accuracy < best.Coordinate.Accuracy) best = g;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { /* no fix within this request: try again until the deadline */ }

                if (best != null && best.Coordinate.Accuracy <= 50) break;
                string err;
                long cpu = CpuTime.ProcessCpu100ns(out err);
                if (best != null && cpu > 12000000L) break;          // 1.2 s CPU
                await Task.Delay(2500, ct);
            }
            _tries = tries;
            Record("BgTask.GpsTries", tries.ToString());
            if (best != null) return best;
            return await geo.GetGeopositionAsync(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(2)).AsTask(ct);
        }

        /// <summary>A valid access token (refreshing it when needed), checked BEFORE the GPS wait; the refreshed token is stored and reused by the upload.</summary>
        private static async Task<string> TokenOrNull()
        {
            try { return await SznAuth.GetAccessTokenAsync(false); }
            catch (Exception) { return null; }
        }

        private static int _tries;

        /// <summary>One line per run into the history file (see BgHistory): start time, duration, CPU, trigger, final GPS fix, number of GPS requests, outcome.</summary>
        private static async Task AppendHistory(DateTimeOffset start, long elapsedMs, int cpuMs, string trigger, string gps, int tries, string outcome)
        {
            string line = start.ToString("yyyy-MM-dd HH:mm:ss") + " | " + (elapsedMs / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s | CPU " + (cpuMs >= 0 ? cpuMs + " ms" : "?") +
                          " | " + trigger + " | GPS " + gps + " | requests " + tries + " | " + outcome;
            await BgHistory.AppendAsync(line);
        }

        private static void Record(string key, string value)
        {
            try { ApplicationData.Current.LocalSettings.Values[key] = value; }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// Process CPU time via Win32 GetProcessTimes (P/Invoke through the API set, since kernel32.dll is not reachable
    /// from a WP8.1 app). Works on WP8.1 (verified on the device: 62 ms run / 218 ms process for the empty task).
    /// On any failure it returns -1 and the reason.
    /// </summary>
    internal static class CpuTime
    {
        [DllImport("api-ms-win-core-processthreads-l1-1-0.dll", EntryPoint = "GetProcessTimes", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

        /// <summary>User + kernel CPU time of the current process in 100 ns units, or -1.</summary>
        public static long ProcessCpu100ns(out string error)
        {
            error = null;
            try
            {
                long creation, exit, kernel, user;
                // (IntPtr)(-1) is the pseudo handle of the current process (what GetCurrentProcess returns).
                if (GetProcessTimes(new IntPtr(-1), out creation, out exit, out kernel, out user))
                    return kernel + user;
                error = "GetProcessTimes failed, Win32 error " + Marshal.GetLastWin32Error();
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
            }
            return -1;
        }
    }
}
