using System;
using System.Collections.Generic;
using Windows.Data.Json;
using Windows.Storage;
using MapyCzWpClientRT.Modules.Search;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// The last few things searched for, offered when the search bar is tapped with nothing typed. An entry is a suggestion the user picked (a place, with
    /// its position and id) or a query typed and submitted (text only); tapping it later does exactly what tapping that suggestion did. Newest first,
    /// <see cref="MaxEntries"/> of them, in LocalSettings as one small JSON array. A storage failure only means an empty history.
    /// </summary>
    public static class SearchHistoryStore
    {
        public const int MaxEntries = 5;
        private const string Key = "SearchHistory";

        public static List<SuggestItem> Load()
        {
            var result = new List<SuggestItem>();
            try
            {
                object stored;
                if (!ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out stored) || !(stored is string)) return result;
                JsonArray array;
                if (!JsonArray.TryParse((string)stored, out array)) return result;
                foreach (IJsonValue value in array)
                {
                    if (value.ValueType != JsonValueType.Object) continue;
                    JsonObject o = value.GetObject();
                    var item = new SuggestItem
                    {
                        Text = o.GetNamedString("text", ""),
                        Subtitle = o.GetNamedString("subtitle", ""),
                        HasPosition = o.GetNamedBoolean("hasPosition", false),
                        Lat = o.GetNamedNumber("lat", 0),
                        Lon = o.GetNamedNumber("lon", 0),
                        HasPlaceId = o.GetNamedBoolean("hasPlaceId", false),
                        Id = (long)o.GetNamedNumber("id", 0),
                        Source = o.GetNamedString("source", ""),
                    };
                    if (!string.IsNullOrEmpty(item.Text)) result.Add(item);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[SearchHistory] load failed: " + ex.Message);
            }
            return result;
        }

        /// <summary>Puts the entry first; the same place or the same text is not kept twice.</summary>
        public static void Add(SuggestItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Text)) return;
            try
            {
                List<SuggestItem> all = Load();
                all.RemoveAll(e => SameEntry(e, item));
                all.Insert(0, item);
                if (all.Count > MaxEntries) all.RemoveRange(MaxEntries, all.Count - MaxEntries);

                var array = new JsonArray();
                foreach (SuggestItem e in all)
                {
                    var o = new JsonObject();
                    o.SetNamedValue("text", JsonValue.CreateStringValue(e.Text ?? ""));
                    o.SetNamedValue("subtitle", JsonValue.CreateStringValue(e.Subtitle ?? ""));
                    o.SetNamedValue("hasPosition", JsonValue.CreateBooleanValue(e.HasPosition));
                    o.SetNamedValue("lat", JsonValue.CreateNumberValue(e.Lat));
                    o.SetNamedValue("lon", JsonValue.CreateNumberValue(e.Lon));
                    o.SetNamedValue("hasPlaceId", JsonValue.CreateBooleanValue(e.HasPlaceId));
                    o.SetNamedValue("id", JsonValue.CreateNumberValue(e.Id));
                    o.SetNamedValue("source", JsonValue.CreateStringValue(e.Source ?? ""));
                    array.Add(o);
                }
                ApplicationData.Current.LocalSettings.Values[Key] = array.Stringify();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[SearchHistory] save failed: " + ex.Message);
            }
        }

        private static bool SameEntry(SuggestItem a, SuggestItem b)
        {
            if (a.HasPlaceId && b.HasPlaceId) return a.Id == b.Id && a.Source == b.Source;
            return !a.HasPlaceId && !b.HasPlaceId && string.Equals(a.Text, b.Text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
