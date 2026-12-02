using System;
using System.Collections.Generic;
using System.Globalization;
using MapRender.Poi;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Poi
{
    /// <summary>One physical stop pole to render on StopMapPage - id/lat/lon/designation only.
    /// Designation is resolved BEFORE this module is ever constructed (StopSignsClient's own
    /// batch "description" fetch, made by PlacePage/ConnectionPage while the user is still
    /// reading the schedule) - StopSignsModule itself never touches the network, see its own
    /// doc comment for why that matters.</summary>
    public sealed class StopSignEntry
    {
        public long Id;
        public double Lat;
        public double Lon;
        /// <summary>Already the short, per-pole label ("H1", "4") - StopSignsClient has already
        /// stripped the station-name prefix and the ♿ marker by the time this reaches here.</summary>
        public string Designation;
    }

    /// <summary>
    /// Shared by PlacePage and ConnectionPage's own "Zobrazit stanoviště" buttons - resolves the
    /// real per-sign designation ("H1", "L2", a bare "4") for every sign at a station via ONE
    /// batched description() call, keyed by id. extend.signs[].title on a detail() response is
    /// NOT usable for this - it echoes the CLICKED sign's own title for every sibling (a
    /// confirmed server-side bug, see br4-research/poidata/POI-TRANSIT-STOPS-PLAN.md's
    /// CORRECTION section) - description() is the one call that gives each sign its own real
    /// title.
    ///
    /// Blocking/synchronous, same convention as MapyHttpClient's own methods - callers wrap this
    /// in Task.Run, it never touches the UI thread itself.
    /// </summary>
    public static class StopSignsClient
    {
        /// <summary>Never throws and never returns fewer entries than were asked for - a sign
        /// whose designation couldn't be resolved (network failure, or a small stop where every
        /// pole genuinely shares one identical title - see the class doc comment above) still
        /// gets a StopSignEntry, just with an ordinal ("1", "2", ...) instead of a real
        /// designation, so it's still a real, positioned pin on StopMapPage rather than silently
        /// dropped.</summary>
        public static List<StopSignEntry> ResolveDesignations(List<PoiSign> signs)
        {
            var result = new List<StopSignEntry>();
            if (signs == null || signs.Count == 0) return result;

            var ids = new List<long>();
            foreach (PoiSign sign in signs) ids.Add(sign.Id);

            var titleById = new Dictionary<long, string>();
            try
            {
                byte[] request = PoiDescriptionProtocol.BuildDescriptionCall(ids);
                byte[] response = MapyHttpClient.PostFrpc(PoiAggProtocol.DefaultEndpoint, request);
                if (response != null)
                {
                    List<PoiSignDesignation> parsed = PoiDescriptionProtocol.ParseDescriptionResponse(response);
                    foreach (PoiSignDesignation d in parsed)
                    {
                        string clean = string.IsNullOrEmpty(d.Title) ? "" : d.Title.Replace("♿", "").Trim();
                        titleById[d.Id] = clean;
                    }
                }
            }
            catch
            {
                // Graceful miss - titleById stays empty, every sign below falls back to its
                // ordinal position instead of a real designation.
            }

            string commonPrefix = DeriveCommonPrefix(titleById.Values);

            for (int i = 0; i < signs.Count; i++)
            {
                PoiSign sign = signs[i];

                string title;
                string designation = null;
                if (titleById.TryGetValue(sign.Id, out title) && title.Length > commonPrefix.Length)
                    designation = title.Substring(commonPrefix.Length).Trim();

                if (string.IsNullOrEmpty(designation))
                    designation = (i + 1).ToString(CultureInfo.InvariantCulture);

                result.Add(new StopSignEntry { Id = sign.Id, Lat = sign.Lat, Lon = sign.Lon, Designation = designation });
            }

            return result;
        }

        /// <summary>All signs at one station share the same base name ("Sad B. Němcové X",
        /// "Svinov mosty H1") - the longest prefix common to every resolved title IS that base
        /// name, discovered purely from the batch response itself rather than needing to already
        /// know it from elsewhere (PlacePage only has the TAPPED sign's own full title, not the
        /// station's bare name in isolation).</summary>
        private static string DeriveCommonPrefix(IEnumerable<string> titles)
        {
            string prefix = null;
            foreach (string title in titles)
            {
                if (string.IsNullOrEmpty(title)) continue;
                if (prefix == null) { prefix = title; continue; }

                int max = Math.Min(prefix.Length, title.Length);
                int i = 0;
                while (i < max && prefix[i] == title[i]) i++;
                prefix = prefix.Substring(0, i);
            }
            return prefix ?? "";
        }
    }
}
