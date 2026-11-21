using System;
using System.Collections.Generic;
using Windows.Foundation.Collections;
using Windows.Storage;

namespace MapyCzWpClientRT.Sharing
{
    /// <summary>
    /// Settings of "Find phone" / location sharing, in LocalSettings so that the app and the background task (another process, same app data)
    /// see the same values. NOT secret: tokens live in <see cref="AccountStore"/> (PasswordVault).
    ///
    /// This file is compiled into BOTH the app and the MapyCzWpClientRT.Background component (linked file), that is why it only uses
    /// APIs available in a background task and is internal.
    /// </summary>
    internal static class SharingSettings
    {
        private static IPropertySet Values { get { return ApplicationData.Current.LocalSettings.Values; } }

        private static T Get<T>(string key, T fallback)
        {
            try
            {
                object o;
                if (Values.TryGetValue(key, out o) && o is T) return (T)o;
            }
            catch (Exception) { }
            return fallback;
        }

        private static void Set(string key, object value)
        {
            try { if (value == null) Values.Remove(key); else Values[key] = value; }
            catch (Exception) { }
        }

        /// <summary>The master switch: this phone uploads its position (Find phone + the sharings the user created).</summary>
        public static bool Enabled { get { return Get("Sharing.Enabled", false); } set { Set("Sharing.Enabled", value); } }

        /// <summary>Temporary pause of the UPLOAD only (switch in My Maps): the sharings on the server stay, nothing is sent until it is switched back.</summary>
        public static bool Paused { get { return Get("Sharing.Paused", false); } set { Set("Sharing.Paused", value); } }

        /// <summary>Background interval in minutes (the platform minimum for a timer task on the phone is 30).</summary>
        public static int IntervalMinutes { get { return Get("Sharing.IntervalMinutes", 30); } set { Set("Sharing.IntervalMinutes", value); } }

        /// <summary>While the app is open and has a GPS fix, upload at most every <see cref="ForegroundSeconds"/>.</summary>
        public static bool ForegroundUpload { get { return Get("Sharing.ForegroundUpload", true); } set { Set("Sharing.ForegroundUpload", value); } }

        public const int ForegroundSeconds = 120;

        /// <summary>A person / device marker turns grey when its last position is older than this (owner's decision; the web uses 5 minutes).</summary>
        public const int StaleMinutes = 10;

        /// <summary>Random v4 GUID generated once; identifies this phone towards the server (any persistent GUID works).</summary>
        public static string DeviceId
        {
            get
            {
                string id = Get<string>("Sharing.DeviceId", null);
                if (string.IsNullOrEmpty(id))
                {
                    id = Guid.NewGuid().ToString();
                    Set("Sharing.DeviceId", id);
                }
                return id;
            }
        }

        /// <summary>The id of this phone's "device" sharing on the server ("" = not created yet).</summary>
        public static string DeviceSharingId { get { return Get("Sharing.DeviceSharingId", ""); } set { Set("Sharing.DeviceSharingId", value ?? ""); } }

        /// <summary>Ids of the sharings the user created for other people (generic), updated by the same upload as the device sharing.</summary>
        public static List<string> ExtraSharingIds
        {
            get
            {
                var list = new List<string>();
                string joined = Get("Sharing.ExtraIds", "");
                foreach (string s in joined.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) list.Add(s);
                return list;
            }
            set { Set("Sharing.ExtraIds", string.Join(",", value ?? new List<string>())); }
        }

        public static string AccountName { get { return Get("Sharing.AccountName", ""); } set { Set("Sharing.AccountName", value ?? ""); } }

        /// <summary>Expiry of the stored access token, ms since 1970 UTC (0 = unknown / none).</summary>
        public static long TokenExpiryMs { get { return Get("Sharing.TokenExpiryMs", 0L); } set { Set("Sharing.TokenExpiryMs", value); } }

        /// <summary>Last successful upload (ISO "o"), "" = never.</summary>
        public static string LastUploadUtc { get { return Get("Sharing.LastUploadUtc", ""); } set { Set("Sharing.LastUploadUtc", value ?? ""); } }

        /// <summary>Short machine readable result of the last attempt (ok / not-signed-in / gps / http-NNN / network ...), plus who did it.</summary>
        public static string LastUploadResult { get { return Get("Sharing.LastUploadResult", ""); } set { Set("Sharing.LastUploadResult", value ?? ""); } }

        public static DateTimeOffset? LastUpload
        {
            get
            {
                DateTimeOffset t;
                return DateTimeOffset.TryParse(LastUploadUtc, out t) ? (DateTimeOffset?)t : null;
            }
        }
    }
}
