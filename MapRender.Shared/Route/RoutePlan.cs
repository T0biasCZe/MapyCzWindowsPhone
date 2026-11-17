using System.Collections.Generic;

namespace MapRender.Route
{
    /// <summary>Leg kind, per PHONE-ROUTE-PLANNING-FORMAT.md ("items[].type" for public transport;
    /// car/bike/walk/boat legs are always effectively Ride/Walk depending on mode). Unknown is the
    /// explicit fallback for a value this app has never captured - never throw on it.</summary>
    public enum RouteLegKind
    {
        Unknown = -1,
        Ride = 0,
        Walk = 1,
        Transfer = 2,
    }

    /// <summary>items[].vehicleType, confirmed values only (bus/trolleybus/funicular/ferry remain
    /// unseen in any capture - see the format doc).</summary>
    public enum RouteVehicleKind
    {
        Unknown = -1,
        Bus = 1,
        Tram = 2,
        Metro = 4,
        Train = 7,
    }

    /// <summary>Root of a decoded /api/tplanner "alterRoute" response. Faithful to the wire shape
    /// but not exhaustive - RawFields is the escape hatch everywhere, matching PoiPhoto/SuggestItem.</summary>
    public sealed class RoutePlan
    {
        /// <summary>The FRPC response this plan was parsed from (so a plan can be stored and parsed again later).</summary>
        public byte[] RawResponse;

        /// <summary>**200 on success** - an HTTP-style integer code, NOT a string. (It was modeled
        /// as a string once; the response's own `statusMessage` is the string "OK" and `status` is
        /// Int64 200, so a string read silently yielded null and made every successful plan look
        /// like a failure on-device. See RouteParseTest, which now pins this.) Callers must check
        /// this before trusting Alternatives; a non-200 response still parses (Alternatives may be
        /// empty) rather than throwing.</summary>
        public int Status;

        /// <summary>The human-readable half of the status pair - "OK" on success.</summary>
        public string StatusMessage;

        public List<RouteAlternative> Alternatives = new List<RouteAlternative>();

        /// <summary>planableCriterions - the mode ids this specific pair of waypoints can actually
        /// be planned for (e.g. a route with no PT nearby omits 200). Raw ints, not resolved to a
        /// mode enum - the mode picker owns that mapping.</summary>
        public List<int> PlanableCriterions = new List<int>();
    }

    public sealed class RouteAlternative
    {
        public double TotalTimeSeconds;
        public double TotalLengthMeters;

        /// <summary>The echoed waypoints (start/end/via), NOT one entry per leg. The leg geometry
        /// hangs off the FIRST entry's own Legs - see RouteStop.Legs.</summary>
        public List<RouteStop> Stops = new List<RouteStop>();

        /// <summary>Convenience flattening of Stops[0].Legs - what almost every caller actually
        /// wants. Empty for a public-transport alternative, which carries its trip in
        /// TransitGeometry/TransitItems instead (a PT response's legs don't join up end to end -
        /// see the format doc's "type 2 has no geometry" note).</summary>
        public List<RouteLeg> Legs = new List<RouteLeg>();

        /// <summary>Public-transport only: the whole trip as one polyline (data.geometry) and its
        /// itinerary items (data.items[]). Null for car/bike/walk/boat.</summary>
        public List<GeoPoint> TransitGeometry;
        public List<RouteTransitLeg> TransitItems;

        public RouteAltitudeProfile Altitude;
        public List<RoutePayment> Payments = new List<RoutePayment>();

        /// <summary>Per-country toll breakdown (countryData[]). Empty for public transport.</summary>
        public List<string> TollCountryIso3 = new List<string>();

        public IDictionary<string, object> RawFields;
    }

    /// <summary>One echoed waypoint (routes[] entry) - start, end, or a via point.</summary>
    public sealed class RouteStop
    {
        public long Id;
        public string Source;
        public string Name;
        public List<string> MultiTitle = new List<string>();
        public GeoPoint Mark;
        public int TypeId;

        /// <summary>Legs FROM this stop to the next one - only ever non-empty on the first stop,
        /// per the format doc ("the leg geometry hangs off the FIRST waypoint").</summary>
        public List<RouteLeg> Legs = new List<RouteLeg>();

        public IDictionary<string, object> RawFields;
    }

    /// <summary>One car/bike/walk/boat leg (routes[].routes[].data). Public transport does not use
    /// this - see RouteAlternative.TransitItems instead.</summary>
    public sealed class RouteLeg
    {
        public RouteLegKind Kind = RouteLegKind.Unknown;
        public double DistanceMeters;
        public double TimeSeconds;
        public List<GeoPoint> Geometry = new List<GeoPoint>();

        public IDictionary<string, object> RawFields;
    }

    /// <summary>One public-transport itinerary item (data.items[] entry) - ride, walk, or
    /// transfer/wait. See PHONE-ROUTE-PLANNING-FORMAT.md's "Boarding side" section for how
    /// BoardingStand/Headsign differ from the more obvious-looking fields.</summary>
    public sealed class RouteTransitLeg
    {
        public RouteLegKind Kind = RouteLegKind.Unknown;
        public RouteVehicleKind VehicleKind = RouteVehicleKind.Unknown;

        public string RouteName;       // display-ready, e.g. "C", "4", "R61 / Sp 1629"
        public string RouteLongName;   // internal id, e.g. "L993", "MS-R61"
        public string VehicleName;     // named-train label when one exists, e.g. "Silesia"
        public string AgencyName;

        public string StartStopName;
        public string EndStopName;
        public string DepartureIso;
        public string ArrivalIso;
        public double DistanceMeters;

        /// <summary>Train/single-bus platform-or-track free text ("3 / 2", "- /  3"). Null for
        /// every tram/metro leg - that is NOT "no stand data", see BoardingStand.</summary>
        public string StartPlatform;
        public string EndPlatform;

        /// <summary>The A/B/C-style stand letter at a multi-stand stop
        /// (tripData[boardingIndex].stCodes[id==42].text) - the real "there's an A, B, C stand"
        /// disambiguator. Null when the stop has only one stand (the common case) or the field is
        /// simply absent. Sometimes a full location string instead of a bare letter (a split stop
        /// like Zelivskeho) - treat as opaque display text, never a single-char enum.</summary>
        public string BoardingStand;

        /// <summary>The real "smer ..." headsign (tripData[last].stopName - the vehicle's actual
        /// terminus), NOT EndStopName (only where this rider gets off) and NOT derived from the
        /// raw direction +1/-1 field. Null for walk/transfer items.</summary>
        public string Headsign;

        /// <summary>Static "za N zastavek" count for a ride leg - the number of stops from
        /// boarding to alighting, i.e. (count of tripData[] entries with in==true) - 1. A rider
        /// who boards and alights at the very next stop gets 1, not 0 or 2. This is a snapshot
        /// computed once from the plan, NOT a live decreasing counter - matching a real position
        /// within tripData to the rider's current GPS fix is future work (RouteRefresh territory,
        /// not this). 0 for walk/transfer items or when tripData carried no in==true entries.</summary>
        public int StopsToAlight;

        /// <summary>Metro only, seconds.</summary>
        public int? WalkFromEntranceToPlatformSeconds;
        public int? WalkFromPlatformToExitSeconds;

        /// <summary>Ride-only identity fields - see the format doc's "connection identity" section
        /// for how these are meant to be used for a delay-refresh re-search. **All three are Int64
        /// on the wire**, not strings (same trap as RoutePlan.Status - reading them as strings
        /// silently yields null). 0 means absent, the normal case on a walk/transfer item.
        /// RouteRefresh's planned signature already expects a `long expectedTripId`, so this is
        /// also the type that design needs.</summary>
        public long TripId;
        public long RouteId;
        public long RoutePersistentId;

        public List<GeoPoint> Geometry = new List<GeoPoint>();
        public List<string> Notices = new List<string>();

        /// <summary>Every stop actually ridden on this leg - tripData[] entries with in==true, in
        /// vehicle order (boarding through alighting inclusive, same scan RoutePlanProtocol uses
        /// for StopsToAlight - RiddenStops.Count == StopsToAlight+1 whenever both are populated).
        /// Empty for walk/transfer items. Built for the per-stop itinerary expansion ("9:59 Haj ve
        /// Slezsku, 10:03 Jilesovice, ..." - real user request) - each entry's own scheduled
        /// arrival/departure, not a live/delay-adjusted time.</summary>
        public List<RouteTripStop> RiddenStops = new List<RouteTripStop>();

        public IDictionary<string, object> RawFields;
    }

    /// <summary>One tripData[] entry actually ridden (in==true) on a RouteTransitLeg - see
    /// RouteTransitLeg.RiddenStops's own doc comment.</summary>
    public struct RouteTripStop
    {
        public string StopName;
        public string ArrivalIso;
        public string DepartureIso;
    }

    public sealed class RoutePayment
    {
        public double Price;      // CZK, a float - NOT haleru (was wrong about this once, see the format doc)
        public string Currency;
        public string Kind;
        public string SourceName;

        public IDictionary<string, object> RawFields;
    }

    public sealed class RouteAltitudeProfile
    {
        public struct Sample { public GeoPoint Point; public double AltitudeMeters; public double DistanceMeters; }

        public List<Sample> Samples = new List<Sample>();
        public double GainMeters;
        public double LossMeters;
        public double MinMeters;
        public double MaxMeters;
        public double LengthMeters;
    }
}
