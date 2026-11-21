using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Data.Json;

namespace MapyCzWpClientRT.Sharing
{
    /// <summary>
    /// Sends this phone's position to Mapy.com: one POST that updates the "device" sharing (Find phone: the owner sees the phone on mapy.com) and every
    /// sharing the user created for other people. Creates the device sharing on first use / when the server no longer knows it.
    /// Called from the foreground (GPS module, at most every 2 min) and from the background timer task. Shared (linked file).
    /// </summary>
    internal static class PositionUploader
    {
        /// <summary>Returns a short result: "ok", "disabled", "not-signed-in", or an error text. Also stores it in SharingSettings.LastUploadResult.</summary>
        public static async Task<string> UploadAsync(double lat, double lon, double accuracy, double? azimuth, DateTimeOffset fixTime, string who)
        {
            string result = await UploadCore(lat, lon, accuracy, azimuth, fixTime);
            SharingSettings.LastUploadResult = who + ": " + result;
            if (result == "ok") SharingSettings.LastUploadUtc = DateTimeOffset.UtcNow.ToString("o");
            return result;
        }

        private static async Task<string> UploadCore(double lat, double lon, double accuracy, double? azimuth, DateTimeOffset fixTime)
        {
            if (!SharingSettings.Enabled) return "disabled";
            if (SharingSettings.Paused) return "paused";
            if (!AccountStore.HasAccount) return "not-signed-in";

            // 1. make sure the device sharing exists
            string deviceSharing = SharingSettings.DeviceSharingId;
            bool created = false;
            if (string.IsNullOrEmpty(deviceSharing))
            {
                ApiResponse c = await SharePositionApi.CreateSharingAsync("device", null, false, lat, lon, accuracy, fixTime);
                if (!c.Ok || c.Json == null || !c.Json.ContainsKey("sharingId")) return "create " + c.Short + " " + Cut(c.Body);
                deviceSharing = c.Json.GetNamedString("sharingId");
                SharingSettings.DeviceSharingId = deviceSharing;
                created = true;
            }

            List<string> extras = SharingSettings.ExtraSharingIds;
            if (created && extras.Count == 0) return "ok"; // the creation call already carried the position

            // 2. one upload for all sharings
            var ids = new List<string>();
            if (!created) ids.Add(deviceSharing);
            ids.AddRange(extras);
            ApiResponse r = await SharePositionApi.UploadAsync(ids, lat, lon, accuracy, azimuth, fixTime);
            if (!r.Ok) return "upload " + r.Short + " " + Cut(r.Body);

            // 3. per-sharing results: forget sharings the server no longer accepts
            JsonObject map = null;
            if (r.Json != null && r.Json.ContainsKey("result") && r.Json["result"].ValueType == JsonValueType.Object) map = r.Json.GetNamedObject("result");
            if (map != null)
            {
                bool deviceGone = false;
                var keep = new List<string>();
                foreach (string id in ids)
                {
                    double status = map.ContainsKey(id) && map[id].ValueType == JsonValueType.Number ? map.GetNamedNumber(id) : 200;
                    bool good = status >= 200 && status < 300;
                    if (id == deviceSharing) { if (!good) deviceGone = true; }
                    else if (good) keep.Add(id);
                }
                if (keep.Count != extras.Count) SharingSettings.ExtraSharingIds = keep;
                if (deviceGone)
                {
                    SharingSettings.DeviceSharingId = "";   // re-created by the next upload
                    return "device sharing gone, will be re-created";
                }
            }
            return "ok";
        }

        private static string Cut(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length > 120 ? s.Substring(0, 120) : s;
        }
    }
}
