using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using MapyCzWpClientRT.Modules.Renderer;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>One app that has registered itself in the shared folder (see <see cref="AppRegistry"/>).</summary>
    public sealed class RegisteredApp
    {
        /// <summary>The app's package family name: unique, and what <c>LauncherOptions.PreferredApplicationPackageFamilyName</c> wants.</summary>
        public string Id;
        public string Name;
        public string Version;
        /// <summary>The link scheme the app handles (<c>mapyczrt</c> for Mapy.cz), empty when it handles none.</summary>
        public string Scheme;
        /// <summary>When the app last started and wrote its entry (UTC).</summary>
        public DateTime LastSeenUtc;

        public override string ToString() { return Name + " " + Version + (string.IsNullOrEmpty(Scheme) ? "" : " [" + Scheme + ":]") + ", last run " + LastSeenUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
    }

    /// <summary>
    /// The list of apps that use the shared map folder (Documents\MapyCzCache), kept in its <c>settings.ini</c> as one line per app: <c>app.&lt;package family name&gt;=name=..&amp;ver=..&amp;scheme=..&amp;seen=..</c>.
    /// Every app that uses the map library writes its own line when it starts (the Mapy.cz app, the map control of an embedding host), so one app can see which others are on the phone - e.g.
    /// a host sees that Mapy.cz is there and may open POIs in it (<see cref="FindHandler"/>) and learns its package family name for the launch.
    ///
    /// It is a list of apps that HAVE RUN, not a live installation list: Windows Phone 8.1 has no way to ask for installed packages and no uninstall hook, so an uninstalled app keeps its line
    /// (with an ever older <see cref="RegisteredApp.LastSeenUtc"/>). Callers that care can look at that date. Best effort throughout: without the shared folder (no documents capability)
    /// nothing is written and the list is empty. All calls block on file access - use the Async versions from the UI thread.
    /// </summary>
    public static class AppRegistry
    {
        private const string KeyPrefix = "app.";

        /// <summary>Writes (or refreshes) the line of the running app. <paramref name="scheme"/>: the link scheme this app handles, null for none; <paramref name="displayName"/>: null = the package name (a GUID for most apps, so pass a readable one).</summary>
        public static void Register(string scheme = null, string displayName = null)
        {
            try
            {
                Windows.ApplicationModel.Package package = Windows.ApplicationModel.Package.Current;
                string id = package.Id.FamilyName;
                Windows.ApplicationModel.PackageVersion v = package.Id.Version;
                var sb = new StringBuilder();
                sb.Append("name=").Append(Uri.EscapeDataString(string.IsNullOrEmpty(displayName) ? package.Id.Name : displayName));
                sb.Append("&ver=").Append(v.Major).Append('.').Append(v.Minor).Append('.').Append(v.Build).Append('.').Append(v.Revision);
                if (!string.IsNullOrEmpty(scheme)) sb.Append("&scheme=").Append(Uri.EscapeDataString(scheme));
                sb.Append("&seen=").Append(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                CacheRoot.WriteSetting(KeyPrefix + id, sb.ToString());
            }
            catch (Exception ex)
            {
                MapyCzWpClientRT.Terrain3D.Terrain3DLog.Write("app registry: register failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        public static Task RegisterAsync(string scheme = null, string displayName = null)
        {
            return Task.Run(() => Register(scheme, displayName));
        }

        /// <summary>Every registered app (empty when the shared folder is not available).</summary>
        public static List<RegisteredApp> ReadAll()
        {
            var apps = new List<RegisteredApp>();
            try
            {
                foreach (KeyValuePair<string, string> setting in CacheRoot.ReadAllSettings())
                {
                    if (!setting.Key.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var app = new RegisteredApp { Id = setting.Key.Substring(KeyPrefix.Length), Name = "", Version = "", Scheme = "" };
                    foreach (string pair in setting.Value.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        int eq = pair.IndexOf('=');
                        if (eq <= 0) continue;
                        string key = pair.Substring(0, eq), value = Uri.UnescapeDataString(pair.Substring(eq + 1));
                        if (key == "name") app.Name = value;
                        else if (key == "ver") app.Version = value;
                        else if (key == "scheme") app.Scheme = value;
                        else if (key == "seen")
                        {
                            DateTime seen;
                            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out seen)) app.LastSeenUtc = seen;
                        }
                    }
                    apps.Add(app);
                }
            }
            catch (Exception ex)
            {
                MapyCzWpClientRT.Terrain3D.Terrain3DLog.Write("app registry: read failed: " + ex.GetType().Name + ": " + ex.Message);
            }
            return apps;
        }

        public static Task<List<RegisteredApp>> ReadAllAsync()
        {
            return Task.Run(() => ReadAll());
        }

        /// <summary>The most recently seen app that handles the link scheme, or null.</summary>
        public static RegisteredApp FindHandler(string scheme)
        {
            RegisteredApp best = null;
            foreach (RegisteredApp app in ReadAll())
                if (string.Equals(app.Scheme, scheme, StringComparison.OrdinalIgnoreCase) && (best == null || app.LastSeenUtc > best.LastSeenUtc)) best = app;
            return best;
        }

        public static Task<RegisteredApp> FindHandlerAsync(string scheme)
        {
            return Task.Run(() => FindHandler(scheme));
        }
    }
}
