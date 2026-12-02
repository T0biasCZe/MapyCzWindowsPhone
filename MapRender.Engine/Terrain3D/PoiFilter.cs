using System;
using System.Collections.Generic;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>Ready-made groups of POI types for <see cref="PoiCategories"/>; combine with |.</summary>
    [Flags]
    public enum PoiCategory
    {
        None = 0,
        /// <summary>Cable cars, gondolas, chair lifts, T-bars, sledding lifts (lines and their icons).</summary>
        Lifts = 1,
        /// <summary>Ski runs.</summary>
        SkiRuns = 2,
        /// <summary>Peaks (summit signposts).</summary>
        Peaks = 4,
        /// <summary>Restaurants, fast food, pubs, breweries, inns.</summary>
        Food = 8,
        /// <summary>Hotels, apartments, guest houses.</summary>
        Accommodation = 16,
        /// <summary>Metro, tram, bus, rail and funicular stops.</summary>
        PublicTransport = 32,
        /// <summary>Lookouts and viewpoints.</summary>
        Viewpoints = 64,
        /// <summary>Mountain huts, hunting lodges and shelters.</summary>
        Huts = 128,
        /// <summary>Ski resorts and ski areas.</summary>
        SkiAreas = 256,
        /// <summary>Car parks.</summary>
        Parking = 512,
        /// <summary>Pharmacies and the mountain rescue service.</summary>
        Health = 1024,
    }

    /// <summary>
    /// POI type ids (mapy.cz /poiagg <c>typeId</c>) grouped into the <see cref="PoiCategory"/> values. The ids were read from real responses (Br4Decoder poilist, Prague, Jasna,
    /// Spindleruv Mlyn, Lysa hora, mapsets 3 and 7); the server has no name list for them, so a category covers the ids SEEN so far, not necessarily every id of its kind.
    /// A host that needs others uses <see cref="PoiTypeStats"/> (what types actually arrive, with sample titles) and its own predicate.
    /// </summary>
    public static class PoiCategories
    {
        private static readonly Dictionary<PoiCategory, long[]> Ids = new Dictionary<PoiCategory, long[]>
        {
            { PoiCategory.Lifts, new long[] { 1015, 1024, 1026 } },
            { PoiCategory.SkiRuns, new long[] { 1043 } },
            { PoiCategory.Peaks, new long[] { 1117 } },
            { PoiCategory.Food, new long[] { 5316, 5322, 5324, 5329 } },
            { PoiCategory.Viewpoints, new long[] { 1443, 1444 } },
            { PoiCategory.Huts, new long[] { 1111, 1116, 5422 } },
            { PoiCategory.SkiAreas, new long[] { 5428, 5431 } },
            { PoiCategory.Parking, new long[] { 1051, 1053, 1061, 1062 } },
            { PoiCategory.Health, new long[] { 5610, 5611 } },
        };

        /// <summary>The type ids of one category (ranges excluded: accommodation 5500-5599, public transport 6000-6099 and 6500-6599).</summary>
        public static IEnumerable<long> TypeIds(PoiCategory category)
        {
            long[] ids;
            return Ids.TryGetValue(category, out ids) ? ids : new long[0];
        }

        public static bool Matches(PoiCategory categories, long typeId)
        {
            foreach (KeyValuePair<PoiCategory, long[]> c in Ids)
                if ((categories & c.Key) != 0 && Array.IndexOf(c.Value, typeId) >= 0) return true;
            if ((categories & PoiCategory.Accommodation) != 0 && typeId >= 5500 && typeId <= 5599) return true;
            if ((categories & PoiCategory.PublicTransport) != 0 && ((typeId >= 6000 && typeId <= 6099) || (typeId >= 6500 && typeId <= 6599))) return true;
            return false;
        }

        /// <summary>The predicate for a combination of categories (null for <see cref="PoiCategory.None"/> would hide everything, so None gives a predicate that matches nothing).</summary>
        public static Func<long, bool> Filter(PoiCategory categories)
        {
            return typeId => Matches(categories, typeId);
        }
    }

    /// <summary>One POI type that arrived from the server: how many markers, and a sample title (to work out what the id means).</summary>
    public sealed class PoiTypeInfo
    {
        public long TypeId;
        public int Count;
        public string Sample;
    }

    /// <summary>What POI types have been seen in the loaded blocks, before any filter. Thread-safe.</summary>
    public sealed class PoiTypeStats
    {
        private readonly object _lock = new object();
        private readonly Dictionary<long, PoiTypeInfo> _types = new Dictionary<long, PoiTypeInfo>();

        internal void Note(long typeId, string title)
        {
            lock (_lock)
            {
                PoiTypeInfo t;
                if (!_types.TryGetValue(typeId, out t)) _types[typeId] = t = new PoiTypeInfo { TypeId = typeId };
                t.Count++;
                if (string.IsNullOrEmpty(t.Sample) && !string.IsNullOrEmpty(title)) t.Sample = title;
            }
        }

        /// <summary>A copy, most frequent first.</summary>
        public List<PoiTypeInfo> Snapshot()
        {
            lock (_lock)
            {
                var list = new List<PoiTypeInfo>(_types.Count);
                foreach (PoiTypeInfo t in _types.Values) list.Add(new PoiTypeInfo { TypeId = t.TypeId, Count = t.Count, Sample = t.Sample });
                list.Sort((a, b) => b.Count.CompareTo(a.Count));
                return list;
            }
        }
    }
}
