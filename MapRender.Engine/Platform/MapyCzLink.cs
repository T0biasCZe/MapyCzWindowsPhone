using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>What a <c>mapyczrt:</c> link asks the Mapy.cz app to do.</summary>
    public sealed class MapyCzLinkRequest
    {
        /// <summary>"place" or "map".</summary>
        public string Action;
        public long PoiId;
        public string Source;
        public string Title;
        public double Lat, Lon;
        public bool HasPosition;
        public int Zoom = 15;
    }

    /// <summary>
    /// The app's own link scheme, so other apps can open it:
    ///   <c>mapyczrt:place?id=123456&amp;source=osm&amp;title=Chata&amp;lat=49.1&amp;lon=19.2</c>  - the place page of a POI (id + source as the map's POI data gives them),
    ///   <c>mapyczrt:map?lat=49.1&amp;lon=19.2&amp;zoom=15</c>                                       - the map centred there.
    /// The form with slashes (<c>mapyczrt://place?...</c>) is read the same way. This class only builds and parses links and asks the system to open them (it is shared by the
    /// Mapy.cz app, which declares the scheme in its manifest and handles the activation, and by an embedding host); it does not depend on which app is installed.
    /// </summary>
    public static class MapyCzLink
    {
        public const string Scheme = "mapyczrt";

        public static Uri BuildPlace(long poiId, string source, string title, double lat, double lon)
        {
            var sb = new StringBuilder(Scheme + ":place?id=");
            sb.Append(poiId.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(source)) sb.Append("&source=").Append(Uri.EscapeDataString(source));
            if (!string.IsNullOrEmpty(title)) sb.Append("&title=").Append(Uri.EscapeDataString(title));
            sb.Append("&lat=").Append(lat.ToString("R", CultureInfo.InvariantCulture));
            sb.Append("&lon=").Append(lon.ToString("R", CultureInfo.InvariantCulture));
            return new Uri(sb.ToString());
        }

        public static Uri BuildMap(double lat, double lon, int zoom)
        {
            return new Uri(Scheme + ":map?lat=" + lat.ToString("R", CultureInfo.InvariantCulture) + "&lon=" + lon.ToString("R", CultureInfo.InvariantCulture) +
                           "&zoom=" + zoom.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>Reads a link; null when it is not a usable <c>mapyczrt:</c> link (wrong scheme, unknown action, a place without an id or a map without a position).</summary>
        public static MapyCzLinkRequest TryParse(Uri uri)
        {
            if (uri == null || !string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)) return null;

            // "mapyczrt:place?x" has the action as its (opaque) path, "mapyczrt://place?x" as the host.
            string action = !string.IsNullOrEmpty(uri.Host) ? uri.Host : uri.AbsolutePath;
            action = (action ?? "").Trim('/').ToLowerInvariant();

            var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string query = uri.Query;
            if (!string.IsNullOrEmpty(query) && query[0] == '?') query = query.Substring(1);
            foreach (string pair in query.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                string key = Uri.UnescapeDataString(eq < 0 ? pair : pair.Substring(0, eq));
                string value = eq < 0 ? "" : Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                q[key] = value;
            }

            var r = new MapyCzLinkRequest { Action = action };
            double lat, lon;
            string s;
            if (q.TryGetValue("lat", out s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out lat) &&
                q.TryGetValue("lon", out s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out lon) &&
                lat >= -90 && lat <= 90 && lon >= -180 && lon <= 180)
            {
                r.Lat = lat; r.Lon = lon; r.HasPosition = true;
            }
            int zoom;
            if (q.TryGetValue("zoom", out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out zoom)) r.Zoom = Math.Max(1, Math.Min(20, zoom));

            if (action == "place")
            {
                long id;
                if (!q.TryGetValue("id", out s) || !long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out id) || id == 0) return null;
                r.PoiId = id;
                q.TryGetValue("source", out r.Source);
                q.TryGetValue("title", out r.Title);
                return r;
            }
            if (action == "map") return r.HasPosition ? r : null;
            return null;
        }

        /// <summary>
        /// Opens a link in the app that handles <c>mapyczrt:</c>. Windows Phone 8.1 cannot be asked beforehand whether such an app is installed (QueryUriSupportAsync is
        /// not there), so when none is, the SYSTEM reacts: its "no app for this link" dialog. Passing the app's package family name makes that dialog point at exactly the
        /// Mapy.cz app in the Store instead of a general search, and makes the launch go to that app even if another one claims the scheme. False when the launch failed.
        /// </summary>
        public static async Task<bool> LaunchAsync(Uri link, string preferredPackageFamilyName = null)
        {
            try
            {
                if (string.IsNullOrEmpty(preferredPackageFamilyName)) return await Windows.System.Launcher.LaunchUriAsync(link);
                var options = new Windows.System.LauncherOptions
                {
                    PreferredApplicationPackageFamilyName = preferredPackageFamilyName,
                    PreferredApplicationDisplayName = "Mapy.cz",
                };
                return await Windows.System.Launcher.LaunchUriAsync(link, options);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
