using System;
using System.Collections.Generic;
using Windows.Data.Json;
using MapyCzWpClientRT.Sharing;

namespace MapyCzWpClientRT.Modules.Sharing
{
    /// <summary>Somebody (or one of my own devices) whose position I can see: one entry of GET subscriptions/me.</summary>
    public sealed class ShareSubscription
    {
        public string SubscriptionId;
        public string SharingType;       // device | generic | navigation
        public string SharingStatus;     // active | ...
        public string UserName, DeviceName, Name, AvatarUrl;
        public bool HasPosition;
        public double Lat, Lon, Accuracy;
        public double? Azimuth;
        public DateTimeOffset? PositionTime;
        public int Battery = -1;
        public bool ShowOnMap;

        public bool IsDevice { get { return SharingType == "device"; } }

        /// <summary>What to call it: the device name for a phone, the person's name otherwise.</summary>
        public string Title
        {
            get
            {
                string t = IsDevice ? (!string.IsNullOrEmpty(DeviceName) ? DeviceName : Name) : (!string.IsNullOrEmpty(UserName) ? UserName : Name);
                return string.IsNullOrEmpty(t) ? "?" : t;
            }
        }

        public string Initials
        {
            get
            {
                string t = Title.Trim();
                if (t.Length == 0) return "?";
                string[] parts = t.Split(new[] { ' ', '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
                string s = parts.Length >= 2 ? parts[0].Substring(0, 1) + parts[1].Substring(0, 1) : t.Substring(0, Math.Min(2, t.Length));
                return s.ToUpperInvariant();
            }
        }

        public TimeSpan? Age { get { return PositionTime.HasValue ? DateTimeOffset.Now - PositionTime.Value : (TimeSpan?)null; } }

        /// <summary>Active on the server and a position newer than SharingSettings.StaleMinutes (the owner's choice; the web uses 5).</summary>
        public bool IsLive
        {
            get
            {
                TimeSpan? age = Age;
                return SharingStatus == "active" && HasPosition && age.HasValue && age.Value < TimeSpan.FromMinutes(SharingSettings.StaleMinutes);
            }
        }

        /// <summary>Stable colour slot 0..5 from the subscription id.</summary>
        public int ColorIndex
        {
            get
            {
                int h = 17;
                foreach (char c in SubscriptionId ?? "") h = unchecked(h * 31 + c);
                return Math.Abs(h % 6);
            }
        }
    }

    /// <summary>One of MY sharings (an invitation I created): GET invitations/me.</summary>
    public sealed class MySharing
    {
        public string InvitationId, SharingId, Url, Status, SharingType, DeviceName, DeviceId;
        public DateTimeOffset? Expires;
        public bool Mutual;

        /// <summary>The server uses year 3000 for "never".</summary>
        /// <summary>Created by this phone (its uploads feed it).</summary>
        public bool OwnDevice { get { return DeviceId == SharingSettings.DeviceId; } }

        public bool NeverExpires { get { return Expires.HasValue && Expires.Value.Year >= 2900; } }
    }

    /// <summary>JSON (Windows.Data.Json) to the models above.</summary>
    public static class SharingParser
    {
        public static List<ShareSubscription> ParseSubscriptions(JsonObject root)
        {
            var list = new List<ShareSubscription>();
            if (root == null || !root.ContainsKey("items") || root["items"].ValueType != JsonValueType.Array) return list;
            foreach (IJsonValue v in root.GetNamedArray("items"))
            {
                if (v.ValueType != JsonValueType.Object) continue;
                ShareSubscription s = ParseSubscription(v.GetObject());
                if (s != null) list.Add(s);
            }
            return list;
        }

        public static ShareSubscription ParseSubscription(JsonObject o)
        {
            string id = Str(o, "subscriptionId");
            if (id == null) return null;
            var s = new ShareSubscription { SubscriptionId = id };
            Merge(s, o);
            return s;
        }

        /// <summary>Copies every field present in the JSON onto <paramref name="s"/> (the slim "current" items carry only the changing ones).</summary>
        public static void Merge(ShareSubscription s, JsonObject o)
        {
            string v;
            if ((v = Str(o, "sharingType")) != null) s.SharingType = v;
            if ((v = Str(o, "sharingStatus")) != null) s.SharingStatus = v;
            if ((v = Str(o, "name")) != null) s.Name = v;
            if ((v = Str(o, "deviceName")) != null) s.DeviceName = v;
            JsonObject user = Obj(o, "user");
            if (user != null)
            {
                if ((v = Str(user, "name")) != null) s.UserName = v;
                if ((v = Str(user, "avatarUrl")) != null) s.AvatarUrl = v;
            }
            JsonObject pos = Obj(o, "position");
            if (pos != null && pos.ContainsKey("lat") && pos.ContainsKey("lon") && pos["lat"].ValueType == JsonValueType.Number && pos["lon"].ValueType == JsonValueType.Number)
            {
                s.Lat = pos.GetNamedNumber("lat");
                s.Lon = pos.GetNamedNumber("lon");
                s.Accuracy = pos.ContainsKey("accuracy") && pos["accuracy"].ValueType == JsonValueType.Number ? pos.GetNamedNumber("accuracy") : 0;
                s.Azimuth = pos.ContainsKey("azimuth") && pos["azimuth"].ValueType == JsonValueType.Number ? (double?)pos.GetNamedNumber("azimuth") : null;
                s.HasPosition = true;
            }
            if ((v = Str(o, "positionTime")) != null) { DateTimeOffset t; if (DateTimeOffset.TryParse(v, out t)) s.PositionTime = t; }
            JsonObject dev = Obj(o, "deviceInfo");
            if (dev != null && dev.ContainsKey("battery") && dev["battery"].ValueType == JsonValueType.Number) s.Battery = (int)dev.GetNamedNumber("battery");
            JsonObject attr = Obj(o, "attributes");
            if (attr != null && attr.ContainsKey("showOnMap") && attr["showOnMap"].ValueType == JsonValueType.Boolean) s.ShowOnMap = attr.GetNamedBoolean("showOnMap");
        }

        public static List<MySharing> ParseInvitations(JsonObject root)
        {
            var list = new List<MySharing>();
            if (root == null || !root.ContainsKey("items") || root["items"].ValueType != JsonValueType.Array) return list;
            foreach (IJsonValue v in root.GetNamedArray("items"))
            {
                if (v.ValueType != JsonValueType.Object) continue;
                JsonObject o = v.GetObject();
                JsonObject sh = Obj(o, "sharing");
                if (sh == null) continue;
                var m = new MySharing
                {
                    InvitationId = Str(o, "invitationId"),
                    Url = Str(o, "url"),
                    Status = Str(sh, "sharingStatus") ?? Str(o, "invitationStatus"),
                    SharingId = Str(sh, "sharingId"),
                    SharingType = Str(sh, "sharingType"),
                    DeviceName = Str(sh, "deviceName"),
                    DeviceId = Str(sh, "deviceId"),
                };
                DateTimeOffset t;
                string e = Str(sh, "expires");
                if (e != null && DateTimeOffset.TryParse(e, out t)) m.Expires = t;
                if (sh.ContainsKey("flags") && sh["flags"].ValueType == JsonValueType.Array)
                    foreach (IJsonValue f in sh.GetNamedArray("flags")) if (f.ValueType == JsonValueType.String && f.GetString() == "mutual_sharing") m.Mutual = true;
                list.Add(m);
            }
            return list;
        }

        private static string Str(JsonObject o, string key)
        {
            return o != null && o.ContainsKey(key) && o[key].ValueType == JsonValueType.String ? o.GetNamedString(key) : null;
        }

        private static JsonObject Obj(JsonObject o, string key)
        {
            return o != null && o.ContainsKey(key) && o[key].ValueType == JsonValueType.Object ? o.GetNamedObject(key) : null;
        }
    }

    // ---- bus messages (see Core/Messages.cs for the conventions) ----

    /// <summary>Published by SharingModule whenever the list of people / devices I can see changed (or its loading state).</summary>
    public sealed class SharingListChanged
    {
        public List<ShareSubscription> Items = new List<ShareSubscription>();
        public bool Loading;
        /// <summary>Null = fine; otherwise a short reason the last refresh failed (not signed in, network, HTTP code).</summary>
        public string Error;
    }

    /// <summary>The "Moje Mapy" panel asks the module to reload now (after a change: invitation accepted, subscription removed ...).</summary>
    public sealed class SharingRefreshRequested { }

    /// <summary>The panel is open / closed: while open every subscription is drawn on the map and polled every 10 s.</summary>
    public sealed class SharingPanelOpenChanged { public bool Open; }

    /// <summary>A marker of a person / device was tapped on the map.</summary>
    public sealed class SharingMarkerTapped { public string SubscriptionId; }

    /// <summary>Fly to this person / device and keep its marker on the map (the panel closes after a tap on a row).</summary>
    public sealed class SharingFocusRequested { public string SubscriptionId; }

    /// <summary>Sharing was switched on / off or the account changed: modules and the panel re-read the settings.</summary>
    public sealed class SharingStateChanged { }
}
