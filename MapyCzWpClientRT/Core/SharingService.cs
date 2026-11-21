using System;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using Windows.Web.Http;
using MapyCzWpClientRT.Sharing;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// App-side orchestration of account + "Find phone" sharing: switching it on / off (background task registration, server side clean-up),
    /// signing out, one immediate upload. The low-level pieces (SznAuth, SharePositionApi, PositionUploader, settings) live in Sharing/ and are
    /// shared with the background task; this class is only for the app process.
    /// </summary>
    public static class SharingService
    {
        /// <summary>Raised (any thread) after sign-in / sign-out / sharing on or off: the map module reloads, the panel redraws.</summary>
        public static event Action StateChanged;

        public static void RaiseChanged()
        {
            Action a = StateChanged;
            if (a != null) { try { a(); } catch (Exception) { } }
        }

        public static bool SignedIn { get { return AccountStore.HasAccount; } }
        public static string AccountName { get { return SharingSettings.AccountName; } }
        public static bool Enabled { get { return SharingSettings.Enabled; } }

        /// <summary>Signs in with the Seznam e-mail and password. Returns null on success, otherwise "kind|detail" (kind: bad-credentials, unsupported, network, server).</summary>
        public static async Task<string> SignInAsync(string email, string password)
        {
            LoginOutcome o = await SznAuth.LoginAsync(email.Trim(), password);
            if (o.Ok) { RaiseChanged(); return null; }
            return o.Error + "|" + o.Detail;
        }

        /// <summary>Switches sharing on: needs a signed-in account; registers the timer task. False + reason when it cannot.</summary>
        public static async Task<string> EnableAsync()
        {
            if (!SignedIn) return "not-signed-in";
            SharingSettings.Enabled = true;
            string denied = await RegisterBackgroundAsync();
            RaiseChanged();
            return denied; // null = fine
        }

        /// <summary>Switches sharing off: stops the timer task, cancels the phone's "device" sharing on the server (best effort).</summary>
        public static async Task DisableAsync()
        {
            SharingSettings.Enabled = false;
            SharingBackgroundTask.Unregister();
            await CancelDeviceSharingAsync();
            RaiseChanged();
        }

        public static async Task SignOutAsync()
        {
            if (SharingSettings.Enabled) { SharingSettings.Enabled = false; SharingBackgroundTask.Unregister(); }
            await CancelAllMySharingsAsync();
            SznAuth.SignOut();
            SharingSettings.DeviceSharingId = "";
            SharingSettings.ExtraSharingIds = null;
            RaiseChanged();
        }

        /// <summary>Re-registers the timer task with the interval from the settings. Returns null when fine, otherwise a reason.</summary>
        public static async Task<string> RegisterBackgroundAsync()
        {
            try
            {
                bool ok = await SharingBackgroundTask.RegisterAsync((uint)Math.Max(30, SharingSettings.IntervalMinutes));
                if (ok) Windows.Storage.ApplicationData.Current.LocalSettings.Values["Sharing.BgPackageVersion"] = CurrentPackageVersion();
                return ok ? null : "access-denied";
            }
            catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
        }

        /// <summary>At app start: when sharing is on, make sure the timer task is registered, and re-request background access after an app update
        /// (otherwise the platform silently stops running the task).</summary>
        public static async Task EnsureBackgroundAsync()
        {
            try
            {
                if (!SharingSettings.Enabled || !SignedIn) return;
                object stored;
                Windows.Storage.ApplicationData.Current.LocalSettings.Values.TryGetValue("Sharing.BgPackageVersion", out stored);
                bool updated = !(stored is string) || (string)stored != CurrentPackageVersion();
                if (updated) await SharingBackgroundTask.RefreshAccessAfterUpdate();
                if (updated || !SharingBackgroundTask.IsRegistered) await RegisterBackgroundAsync();
            }
            catch (Exception) { }
        }

        private static string CurrentPackageVersion()
        {
            var v = Windows.ApplicationModel.Package.Current.Id.Version;
            return v.Major + "." + v.Minor + "." + v.Build + "." + v.Revision;
        }

        /// <summary>One GPS fix and an upload right now. Returns the result text of the uploader ("ok" or the problem).</summary>
        public static async Task<string> UploadNowAsync()
        {
            if (!SharingSettings.Enabled) return "disabled";
            try
            {
                Geoposition pos = await new Geolocator { DesiredAccuracyInMeters = 50 }.GetGeopositionAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15));
                Geocoordinate c = pos.Coordinate;
                return await PositionUploader.UploadAsync(c.Point.Position.Latitude, c.Point.Position.Longitude, c.Accuracy, c.Heading, c.Timestamp, "app (now)");
            }
            catch (Exception ex)
            {
                string r = "no GPS fix: " + ex.GetType().Name;
                SharingSettings.LastUploadResult = r;
                return r;
            }
        }

        private static async Task CancelDeviceSharingAsync()
        {
            string id = SharingSettings.DeviceSharingId;
            if (!string.IsNullOrEmpty(id))
            {
                try { await SharePositionApi.StopSharingAsync(id); } catch (Exception) { }
                SharingSettings.DeviceSharingId = "";
            }
        }

        private static async Task CancelAllMySharingsAsync()
        {
            await CancelDeviceSharingAsync();
            foreach (string id in SharingSettings.ExtraSharingIds)
            {
                try { await SharePositionApi.StopSharingAsync(id); } catch (Exception) { }
            }
            SharingSettings.ExtraSharingIds = null;
        }

        /// <summary>Text for the status line: "12 min ago", "just now" ...</summary>
        public static string AgoText(DateTimeOffset t)
        {
            TimeSpan d = DateTimeOffset.UtcNow - t.ToUniversalTime();
            if (d < TimeSpan.Zero) d = TimeSpan.Zero;
            if (d.TotalSeconds < 60) return Platform.Loc.S("Share_Ago_Now", "právě teď");
            if (d.TotalMinutes < 60) return Platform.Loc.S("Share_Ago_Min", "před {0} min").Replace("{0}", ((int)d.TotalMinutes).ToString());
            if (d.TotalHours < 48) return Platform.Loc.S("Share_Ago_Hour", "před {0} h").Replace("{0}", ((int)d.TotalHours).ToString());
            return Platform.Loc.S("Share_Ago_Day", "před {0} dny").Replace("{0}", ((int)d.TotalDays).ToString());
        }
    }
}
