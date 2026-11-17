using System;
using System.Collections.Generic;
using System.Globalization;
using MapRender.Frpc;

namespace MapRender.Route
{
    /// <summary>One waypoint of an outgoing route request - a start, end, or via point.</summary>
    public struct RouteRequestWaypoint
    {
        public long Id;
        public string Source;
        public double Lon;
        public double Lat;

        /// <summary>Seen once, on a destination the requesting account had saved as a favorite
        /// ("favoriteId": "0" in that capture) - optional, omitted unless set. Never seen on a
        /// non-favorite waypoint, so leave null for the normal case.</summary>
        public string FavoriteId;
    }

    /// <summary>Per-request options - the fields that vary by transport mode and by whether this is
    /// a fresh plan or a public-transport page/re-page. Nullable fields control KEY PRESENCE, not
    /// just value - omitting a key is a real, observed difference between modes (see the format
    /// doc's mode-differences table), so "null" here always means "leave the key out entirely",
    /// never "send a default".</summary>
    public sealed class RouteRequestOptions
    {
        /// <summary>routeParams.departure - present as true/false for car/bike/walk/PT, entirely
        /// ABSENT for boat (criterion 144). Default true (the overwhelmingly common case);
        /// set null to omit the key.</summary>
        public bool? Departure = true;

        /// <summary>routeParams.datetime - public transport only. Local time, no zone suffix.
        /// Null (the default) omits the key, which is also valid for PT ("now").</summary>
        public DateTime? DateTimeLocal;

        /// <summary>routeParams.index - public transport paging only (can go negative - see the
        /// format doc's "Previous connection" section). Null omits the key.</summary>
        public int? Index;

        public bool UseTraffic;
        public bool AvoidFerries;

        /// <summary>Top-level "alter" - present (true in every capture) for car/bike/walk/boat,
        /// entirely ABSENT for public transport. Default true; set null to omit for PT.</summary>
        public bool? Alter = true;

        public int ClientVersion = 2;
    }

    /// <summary>The wire half of mapy.com's /api/tplanner "alterRoute" call - request building and
    /// response parsing, no HTTP of its own (same split as PoiPhotoBatchProtocol). Byte-exact
    /// request shape verified against 5 real captures (car/bike/walk/boat/PT) - see
    /// br4-research/PHONE-ROUTE-PLANNING-FORMAT.md and Br4Decoder's "routereqtest".</summary>
    public static class RoutePlanProtocol
    {
        public const string DefaultEndpoint = "https://mapy.com/api/tplanner";
        public const string FrpcMethod = "alterRoute";

        public static byte[] BuildRouteRequest(IList<RouteRequestWaypoint> waypoints, int criterion, RouteRequestOptions options)
        {
            if (waypoints == null) throw new ArgumentNullException(nameof(waypoints));
            if (options == null) options = new RouteRequestOptions();

            var waypointArgs = new List<object>();
            for (int i = 0; i < waypoints.Count; i++)
            {
                RouteRequestWaypoint wp = waypoints[i];
                var wpDict = new Dictionary<string, object>();
                wpDict["id"] = wp.Id;
                wpDict["source"] = wp.Source;
                wpDict["geometry"] = MapyGeometryCodec.EncodePoint(wp.Lon, wp.Lat);
                wpDict["descParams"] = BuildDescParams();

                // routeParams only on the FIRST waypoint - verified across all 5 captures.
                if (i == 0)
                {
                    var routeParams = new Dictionary<string, object>();
                    routeParams["criterion"] = criterion;
                    if (options.DateTimeLocal.HasValue)
                        routeParams["datetime"] = options.DateTimeLocal.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                    if (options.Departure.HasValue)
                        routeParams["departure"] = options.Departure.Value;
                    if (options.Index.HasValue)
                        routeParams["index"] = options.Index.Value;
                    wpDict["routeParams"] = routeParams;
                }

                if (!string.IsNullOrEmpty(wp.FavoriteId))
                    wpDict["favoriteId"] = wp.FavoriteId;

                waypointArgs.Add(wpDict);
            }

            var topOptions = new Dictionary<string, object>();
            topOptions["tollExcludeCountries"] = new List<object>();
            topOptions["useTraffic"] = options.UseTraffic;
            if (options.Alter.HasValue)
                topOptions["alter"] = options.Alter.Value;
            topOptions["avoidFerries"] = options.AvoidFerries;
            topOptions["isPlanable"] = true;
            topOptions["publicPlanable"] = true;
            topOptions["clientVersion"] = options.ClientVersion;

            return FrpcWriter.BuildCall(FrpcMethod, new List<object> { waypointArgs, topOptions });
        }

        private static Dictionary<string, object> BuildDescParams()
        {
            // Sent exactly as captured on every waypoint of every mode - see the format doc's
            // "descParams" note (the request asks for one ratio, the response returns two anyway).
            return new Dictionary<string, object>
            {
                ["fetchPhoto"] = true,
                ["ratios"] = new List<object> { "3x2" },
                ["lang"] = new List<object> { "cs", "sk", "en" },
                ["wikimedia"] = true,
            };
        }

        public static RoutePlan ParseRouteResponse(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            FrpcMessage msg = FrpcReader.Decode(data);
            if (msg.Type != FrpcMessageType.Response)
                throw new FrpcParseException("Expected an FRPC Response message, got " + msg.Type);

            var root = msg.Value as IDictionary<string, object>;
            var plan = new RoutePlan { RawResponse = data };
            if (root == null) return plan;

            // "status" is Int64 200 and "statusMessage" is the string "OK" - NOT the other way
            // round. See RoutePlan.Status's own doc comment for the bug this once caused.
            plan.Status = (int)GetLong(root, "status");
            plan.StatusMessage = GetString(root, "statusMessage");

            var criterions = GetList(root, "planableCriterions");
            if (criterions != null)
                foreach (object c in criterions) plan.PlanableCriterions.Add(Convert.ToInt32(c));

            // Non-OK status still parses cleanly (empty Alternatives) rather than throwing - same
            // graceful-degrade contract as every other client here.
            var altRoutesRaw = GetList(root, "altRoutes");
            if (altRoutesRaw != null)
                foreach (object altObj in altRoutesRaw)
                {
                    var altDict = altObj as IDictionary<string, object>;
                    if (altDict != null) plan.Alternatives.Add(ParseAlternative(altDict));
                }

            return plan;
        }

        private static RouteAlternative ParseAlternative(IDictionary<string, object> altDict)
        {
            var alt = new RouteAlternative { RawFields = altDict };
            alt.TotalTimeSeconds = GetDouble(altDict, "totalTime");
            alt.TotalLengthMeters = GetDouble(altDict, "totalLength");

            var countryData = GetList(altDict, "countryData");
            if (countryData != null)
                foreach (object cObj in countryData)
                {
                    var cDict = cObj as IDictionary<string, object>;
                    string iso3 = cDict != null ? GetString(cDict, "iso3") : null;
                    if (iso3 != null) alt.TollCountryIso3.Add(iso3);
                }

            var stopsRaw = GetList(altDict, "routes"); // the waypoints, NOT the alternatives
            if (stopsRaw != null)
                for (int i = 0; i < stopsRaw.Count; i++)
                {
                    var stopDict = stopsRaw[i] as IDictionary<string, object>;
                    if (stopDict == null) continue;
                    RouteStop stop = ParseStop(stopDict);
                    alt.Stops.Add(stop);
                    if (i == 0) alt.Legs = stop.Legs; // leg geometry hangs off the FIRST waypoint only
                }

            // Public transport: the whole-trip geometry and itinerary live under the first
            // waypoint's routes[0].data too, but shaped differently (data.geometry is the WHOLE
            // trip in one string, data.items[] is the itinerary) - detect it by the presence of
            // "items" rather than by criterion, since ParseAlternative doesn't see the request.
            if (stopsRaw != null && stopsRaw.Count > 0)
            {
                var firstStop = stopsRaw[0] as IDictionary<string, object>;
                var subRoutes = firstStop != null ? GetList(firstStop, "routes") : null;
                var sub0 = subRoutes != null && subRoutes.Count > 0 ? subRoutes[0] as IDictionary<string, object> : null;
                var data = sub0 != null ? GetDict(sub0, "data") : null;
                if (data != null && data.ContainsKey("items"))
                {
                    string geomStr = GetString(data, "geometry");
                    alt.TransitGeometry = DecodeGeometryDeduped(geomStr);
                    alt.TransitItems = new List<RouteTransitLeg>();
                    var items = GetList(data, "items");
                    if (items != null)
                        foreach (object itemObj in items)
                        {
                            var itemDict = itemObj as IDictionary<string, object>;
                            if (itemDict != null) alt.TransitItems.Add(ParseTransitLeg(itemDict));
                        }

                    // payment[] - see the format doc's own note: "price" is CZK as a float, NOT
                    // haleru (a claim this doc once had wrong). "type"=="price" is the whole-
                    // journey total, "partialprice" is one carrier's segment; segments sum to it.
                    var payments = GetList(data, "payment");
                    if (payments != null)
                        foreach (object pObj in payments)
                        {
                            var pDict = pObj as IDictionary<string, object>;
                            if (pDict == null) continue;
                            var payment = new RoutePayment { RawFields = pDict };
                            payment.Price = GetDouble(pDict, "price");
                            payment.Currency = GetString(pDict, "currency_type");
                            payment.Kind = GetString(pDict, "type");
                            var sourceDict = GetDict(pDict, "source");
                            payment.SourceName = sourceDict != null ? GetString(sourceDict, "name") : GetString(pDict, "eshopName");
                            alt.Payments.Add(payment);
                        }
                }
            }

            var altitudeDict = GetDict(altDict, "altitude");
            if (altitudeDict != null) alt.Altitude = ParseAltitude(altitudeDict);

            return alt;
        }

        private static RouteStop ParseStop(IDictionary<string, object> stopDict)
        {
            var stop = new RouteStop { RawFields = stopDict };
            stop.Id = GetLong(stopDict, "id");
            stop.Source = GetString(stopDict, "source");
            stop.Name = GetString(stopDict, "name");
            stop.TypeId = (int)GetLong(stopDict, "typeId");

            var multiTitle = GetList(stopDict, "multiTitle");
            if (multiTitle != null)
                foreach (object t in multiTitle) stop.MultiTitle.Add(t as string);

            var markDict = GetDict(stopDict, "mark");
            if (markDict != null)
                stop.Mark = new GeoPoint(GetDouble(markDict, "lon"), GetDouble(markDict, "lat"));

            // routes[].routes[] - car/bike/walk/boat legs to the NEXT waypoint. Public transport's
            // equivalent (data.items[]) is handled separately in ParseAlternative, since it is
            // shaped completely differently (one trip-wide struct, not per-leg data structs).
            var subRoutes = GetList(stopDict, "routes");
            if (subRoutes != null)
                foreach (object subObj in subRoutes)
                {
                    var subDict = subObj as IDictionary<string, object>;
                    var data = subDict != null ? GetDict(subDict, "data") : null;
                    if (data == null || data.ContainsKey("items")) continue; // skip PT-shaped data here
                    stop.Legs.Add(ParseLeg(data));
                }

            return stop;
        }

        private static RouteLeg ParseLeg(IDictionary<string, object> data)
        {
            var leg = new RouteLeg { RawFields = data, Kind = RouteLegKind.Ride };
            leg.DistanceMeters = GetDouble(data, "length");
            leg.TimeSeconds = GetDouble(data, "time");
            leg.Geometry = DecodeGeometryDeduped(GetString(data, "geometry"));
            return leg;
        }

        private static RouteTransitLeg ParseTransitLeg(IDictionary<string, object> item)
        {
            var leg = new RouteTransitLeg { RawFields = item };
            long type = GetLong(item, "type");
            leg.Kind = type == 0 ? RouteLegKind.Ride : type == 1 ? RouteLegKind.Walk : RouteLegKind.Transfer;

            long vt = GetLong(item, "vehicleType");
            leg.VehicleKind = vt == 1 ? RouteVehicleKind.Bus : vt == 2 ? RouteVehicleKind.Tram :
                               vt == 4 ? RouteVehicleKind.Metro : vt == 7 ? RouteVehicleKind.Train : RouteVehicleKind.Unknown;

            leg.RouteName = GetString(item, "routeName");
            leg.RouteLongName = GetString(item, "routeLongName");
            leg.VehicleName = GetString(item, "vehicleName");
            leg.StartStopName = GetString(item, "startStopName");
            leg.EndStopName = GetString(item, "endStopName");
            leg.DepartureIso = GetString(item, "departureISO");
            leg.ArrivalIso = GetString(item, "arrivalISO");
            leg.DistanceMeters = GetDouble(item, "distance");
            // Platform strings arrive padded ("- /  3      ") - trim, since every consumer of this
            // is putting it straight on screen.
            leg.StartPlatform = Trimmed(GetString(item, "startPlatform"));
            leg.EndPlatform = Trimmed(GetString(item, "endPlatform"));
            // Int64 on the wire, all three - see RouteTransitLeg's own doc comment.
            leg.TripId = GetLong(item, "tripID");
            leg.RouteId = GetLong(item, "routeID");
            leg.RoutePersistentId = GetLong(item, "routePersistentID");

            if (item.ContainsKey("walkFromEntranceToPlatform"))
                leg.WalkFromEntranceToPlatformSeconds = (int)GetLong(item, "walkFromEntranceToPlatform");
            if (item.ContainsKey("walkFromPlatformToExit"))
                leg.WalkFromPlatformToExitSeconds = (int)GetLong(item, "walkFromPlatformToExit");

            string geomStr = GetString(item, "geometry");
            if (geomStr != null) leg.Geometry = DecodeGeometryDeduped(geomStr);

            // BoardingStand/Headsign live at the STOP level (tripData[]), not on the leg itself -
            // see the format doc's "Boarding side" section for why these two are easy to miss.
            var tripData = GetList(item, "tripData");
            if (tripData != null && tripData.Count > 0)
            {
                var lastStop = tripData[tripData.Count - 1] as IDictionary<string, object>;
                if (lastStop != null) leg.Headsign = GetString(lastStop, "stopName");

                // Find the boarding stop: the first tripData entry with in==true. Falls back to
                // index 0 if none is marked (shouldn't happen on a real response, but degrade
                // gracefully rather than throw). While walking the list, also count every
                // in==true entry for StopsToAlight - "every stop actually ridden" per the format
                // doc, boarding and alighting both included, so the rider-facing count is that
                // total minus 1.
                IDictionary<string, object> boardingStop = null;
                int riddenStopCount = 0;
                foreach (object stopObj in tripData)
                {
                    var stopDict = stopObj as IDictionary<string, object>;
                    if (stopDict == null || !stopDict.ContainsKey("in") || !Convert.ToBoolean(stopDict["in"])) continue;
                    riddenStopCount++;
                    if (boardingStop == null) boardingStop = stopDict;

                    // Per-stop itinerary expansion ("9:59 Haj ve Slezsku, 10:03 Jilesovice, ..."):
                    // same in==true scan StopsToAlight already does, just also keeping each ridden
                    // stop's own name/times rather than only counting them.
                    leg.RiddenStops.Add(new RouteTripStop
                    {
                        StopName = GetString(stopDict, "stopName"),
                        ArrivalIso = GetString(stopDict, "arrivalISO"),
                        DepartureIso = GetString(stopDict, "departureISO"),
                    });
                }
                leg.StopsToAlight = riddenStopCount > 0 ? riddenStopCount - 1 : 0;
                if (boardingStop == null) boardingStop = tripData[0] as IDictionary<string, object>;

                var stCodes = boardingStop != null ? GetList(boardingStop, "stCodes") : null;
                if (stCodes != null)
                    foreach (object codeObj in stCodes)
                    {
                        var codeDict = codeObj as IDictionary<string, object>;
                        if (codeDict != null && GetLong(codeDict, "id") == 42)
                        {
                            // Padded on the wire like the platform strings are - and an
                            // all-whitespace entry means "no stand", not a stand named " ".
                            leg.BoardingStand = Trimmed(GetString(codeDict, "text"));
                            break;
                        }
                    }
            }

            var notices = GetList(item, "notices");
            if (notices != null)
                foreach (object nObj in notices)
                {
                    var nDict = nObj as IDictionary<string, object>;
                    string text = nDict != null ? GetString(nDict, "text") : null;
                    if (text != null) leg.Notices.Add(text);
                }

            return leg;
        }

        private static RouteAltitudeProfile ParseAltitude(IDictionary<string, object> altitudeDict)
        {
            var profile = new RouteAltitudeProfile();
            profile.GainMeters = GetDouble(altitudeDict, "gain");
            profile.LossMeters = GetDouble(altitudeDict, "loss");
            profile.MinMeters = GetDouble(altitudeDict, "min");
            profile.MaxMeters = GetDouble(altitudeDict, "max");
            profile.LengthMeters = GetDouble(altitudeDict, "length");

            var samples = GetList(altitudeDict, "data");
            if (samples != null)
                foreach (object sObj in samples)
                {
                    var sDict = sObj as IDictionary<string, object>;
                    if (sDict == null) continue;
                    profile.Samples.Add(new RouteAltitudeProfile.Sample
                    {
                        Point = new GeoPoint(GetDouble(sDict, "lon"), GetDouble(sDict, "lat")),
                        AltitudeMeters = GetDouble(sDict, "alt"),
                        DistanceMeters = GetDouble(sDict, "dist"),
                    });
                }
            return profile;
        }

        /// <summary>Decodes a geometry string and drops consecutive exact duplicates - the PT
        /// capture has 195 of them out of 3974 (~5%), and a ranker/renderer dividing by a zero-
        /// length segment is a real bug, not a hypothetical one.</summary>
        private static List<GeoPoint> DecodeGeometryDeduped(string s)
        {
            List<GeoPoint> raw = MapyGeometryCodec.Decode(s);
            if (raw.Count < 2) return raw;

            var result = new List<GeoPoint>(raw.Count) { raw[0] };
            for (int i = 1; i < raw.Count; i++)
            {
                GeoPoint prev = result[result.Count - 1];
                if (raw[i].Lon != prev.Lon || raw[i].Lat != prev.Lat)
                    result.Add(raw[i]);
            }
            return result;
        }

        /// <summary>Trims a display string, collapsing an empty/whitespace-only result to null so
        /// callers can test it with a plain IsNullOrEmpty instead of also having to trim.</summary>
        private static string Trimmed(string s)
        {
            if (s == null) return null;
            string t = s.Trim();
            return t.Length == 0 ? null : t;
        }

        private static string GetString(IDictionary<string, object> dict, string key)
        {
            object v;
            return dict != null && dict.TryGetValue(key, out v) ? v as string : null;
        }

        private static double GetDouble(IDictionary<string, object> dict, string key)
        {
            object v;
            return dict != null && dict.TryGetValue(key, out v) && v != null ? Convert.ToDouble(v) : 0;
        }

        private static long GetLong(IDictionary<string, object> dict, string key)
        {
            object v;
            return dict != null && dict.TryGetValue(key, out v) && v != null ? Convert.ToInt64(v) : 0;
        }

        private static List<object> GetList(IDictionary<string, object> dict, string key)
        {
            object v;
            return dict != null && dict.TryGetValue(key, out v) ? v as List<object> : null;
        }

        private static IDictionary<string, object> GetDict(IDictionary<string, object> dict, string key)
        {
            object v;
            return dict != null && dict.TryGetValue(key, out v) ? v as IDictionary<string, object> : null;
        }
    }
}
