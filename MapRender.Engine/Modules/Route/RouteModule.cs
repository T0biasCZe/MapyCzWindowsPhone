using System;
using System.Collections.Generic;
using MapRender.Route;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Modules.Route
{
    /// <summary>
    /// PHONE-ROUTE-BACKEND-PLAN.md step 6 - owns the active RoutePlan and draws the selected alternative on the map. No picker UI, no
    /// itinerary list, no navigation panel: a plan comes in over the Bus, coloured lines and start/finish balloons go out as the "route" line set
    /// and the "route-ends" marker set of the map (the renderer's line and marker layers draw them, over the POI icons and POI lines).
    ///
    /// The route is drawn as one line PER SEGMENT rather than one for the whole route - a walking leg looks different from a ride, and a metro
    /// ride is coloured by its own line letter. See RebuildSegments for how a RouteAlternative becomes a list of RouteSegment. While a GPS fix is
    /// known the part behind it is drawn grey, thinner and faded, the part ahead a little thicker (the user's own spec).
    ///
    /// The RDP ranking of each segment (PolylineRanker.Rank, the expensive part) runs ONCE per plan/alternative-switch; a redraw only
    /// filters by importance for the current zoom, and happens when the zoom, the plan or the live position on the route changes - never on a pan.
    /// </summary>
    public sealed class RouteModule : IMapModule
    {
        public string Id => "Route";

        private const string LineSet = "route", EndSet = "route-ends";

        /// <summary>Screen pixels of RDP tolerance for the decimated line - 1px is imperceptible as a deviation but keeps the point count low.</summary>
        private const double ToleranceScreenPixels = 1.0;

        /// <summary>Stroke widths in physical pixels: ahead is a little thicker than the travelled part. The white casing extends 2 px past the stroke on each side.</summary>
        private const float AheadStrokeWidthPx = 8f, TravelledStrokeWidthPx = 6f, CasingExtraPx = 2f;

        /// <summary>The travelled part is lighter than the walking colour (#757575) and semi-transparent so it still reads as spent on a walk route.</summary>
        private const float TravelledOpacity = 0.55f;

        // ---- colour palette (r, g, b) ----
        // Walking gets its own colour EVERYWHERE it appears - both a standalone walk route and the connecting walk legs inside a transit trip.
        private static readonly float[] WalkColor = Rgb(0x75, 0x75, 0x75);
        private static readonly float[] BikeColor = Rgb(0xFF, 0x8C, 0x00);
        private static readonly float[] CarColor = Rgb(0x1E, 0x6F, 0xE8);
        private static readonly float[] BoatColor = Rgb(0x00, 0xAC, 0xC1);
        private static readonly float[] DefaultRideColor = Rgb(0x1E, 0x6F, 0xE8);
        private static readonly float[] TravelledColor = Rgb(0x9E, 0x9E, 0x9E);

        // Prague metro lines (A green / B yellow / C red), close enough to the PID colours to read as "the right line" at a glance.
        private static readonly float[] MetroAColor = Rgb(0x0E, 0x8A, 0x3E);
        private static readonly float[] MetroBColor = Rgb(0xFF, 0xCD, 0x12);
        private static readonly float[] MetroCColor = Rgb(0xE3, 0x00, 0x0F);

        // Trams/buses/trains have no per-line colour in this data: one flat, distinct colour per vehicle kind.
        private static readonly float[] TramColor = Rgb(0xC2, 0x18, 0x5B);
        private static readonly float[] BusColor = Rgb(0x7B, 0x1F, 0xA2);
        private static readonly float[] TrainColor = Rgb(0x5D, 0x40, 0x37);

        private static float[] Rgb(byte r, byte g, byte b) { return new[] { r / 255f, g / 255f, b / 255f }; }

        /// <summary>One continuously-drawn stretch of the route: geometry, ranked importance and colour. One per car/bike/walk/boat leg (almost always
        /// exactly one) or per non-transfer transit item (a ride or a connecting walk).</summary>
        private sealed class RouteSegment
        {
            public List<GeoPoint> Geometry;
            public double[] Importance;
            public float[] Color;

            /// <summary>Index into the active alternative's TransitItems this segment came from, or -1 for a non-transit segment - lets a live fix
            /// resolve to "which itinerary item is the rider on right now" for the transit navigation panel.</summary>
            public int SourceItemIndex = -1;
        }

        // Start/finish balloons (mapy.cz's own red and green ones): source PNGs are 77x129 with the balloon's foot at (38,117); drawn 56 px tall.
        private const float MarkerSourceAnchorX = 38f, MarkerSourceAnchorY = 117f, MarkerScale = 56f / 129f;
        private const string StartSprite = "nav-start", EndSprite = "nav-end";

        /// <summary>Metres of perpendicular distance from the route before RouteProgressChanged reports OffRoute: generous enough to tolerate GPS noise and a
        /// decimated line.</summary>
        private const double OffRouteThresholdMeters = 50;

        private IModuleContext _context;
        private RoutePlan _plan;
        private int _criterion;
        private int _selectedAlternative = -1;

        /// <summary>Rebuilt once per plan/alternative-switch, never per frame.</summary>
        private readonly List<RouteSegment> _segments = new List<RouteSegment>();

        /// <summary>Supersede guard for an in-flight plan request: a slow response landing after a newer request was issued must not clobber it.</summary>
        private int _requestGeneration;

        private int _zoom = -1;
        private double _tileSize = MapViewTransform.TileSize;

        // ---- RouteProgress ----
        // A SEPARATE flat concatenation of every segment's geometry, in order - distinct from _segments (which exist for per-leg COLOUR, not for a single
        // continuous distance along the route). Rebuilt once per plan/alternative-switch, never per fix.
        private readonly List<GeoPoint> _progressGeometry = new List<GeoPoint>();
        private double[] _progressCumulative = new double[0];
        private double _progressTotalTimeSeconds;

        /// <summary>Parallel to _progressGeometry: which TransitItems index each point came from (-1 for a non-transit route).</summary>
        private readonly List<int> _progressPointItemIndex = new List<int>();

        /// <summary>Parallel to _progressGeometry: (_segments index, vertex index) of the drawn polyline each progress point came from. RouteProgress
        /// reports positions in the flattened, duplicate-join-stripped space, which does not line up with _segments' own indices.</summary>
        private readonly List<int> _progressPointSegment = new List<int>();
        private readonly List<int> _progressPointVertex = new List<int>();

        // ---- travelled/ahead split ----
        /// <summary>Where the live fix sits on the DRAWN route: segment, the vertex immediately before it, and the interpolated cut point. A negative
        /// segment means "no fix yet" - the whole route then draws as ahead.</summary>
        private int _splitSegment = -1;
        private int _splitVertex = -1;
        private GeoPoint _splitPoint;

        /// <summary>The active alternative's own TransitItems (null for non-transit), so a live fix can resolve an item index to the actual leg.</summary>
        private List<RouteTransitLeg> _transitItems;

        public void Initialize(IModuleContext context)
        {
            _context = context;
            OverlayModel overlays = context.Scene.Overlays;
            var ignored1 = AssetImages.DefineSpriteAsync(overlays, StartSprite, "ms-appx:///Assets/Baloons/NavigationStart.png", MarkerSourceAnchorX, MarkerSourceAnchorY);
            var ignored2 = AssetImages.DefineSpriteAsync(overlays, EndSprite, "ms-appx:///Assets/Baloons/NavigationEnd.png", MarkerSourceAnchorX, MarkerSourceAnchorY);

            _context.Bus.Subscribe<PlanRouteRequested>(OnPlanRouteRequested);
            _context.Bus.Subscribe<SelectRouteAlternativeRequested>(OnSelectAlternativeRequested);
            _context.Bus.Subscribe<RoutePlanCleared>(_ => Clear());
            _context.Bus.Subscribe<RoutePlanAdopted>(OnPlanAdopted);
            _context.Bus.Subscribe<GpsFixChanged>(OnGpsFixChanged);
        }

        public void OnViewChanged(MapViewState view)
        {
            // The line is filtered by importance for the zoom (and tile scale) it is shown at; a pan changes nothing.
            double tileSize = MapViewTransform.TileSize * (view.TileRenderScale > 0 ? view.TileRenderScale : 1.0);
            if (view.Zoom == _zoom && tileSize == _tileSize) return;
            _zoom = view.Zoom;
            _tileSize = tileSize;
            Redraw();
        }

        private void OnGpsFixChanged(GpsFixChanged msg)
        {
            if (!msg.HasFix || _progressGeometry.Count < 2) return;

            RouteProgress.Result result = RouteProgress.Compute(_progressGeometry, _progressCumulative,
                _progressTotalTimeSeconds, msg.Latitude, msg.Longitude, OffRouteThresholdMeters);

            RouteTransitLeg currentItem, nextItem;
            ResolveTransitItems(result.NearestSegmentIndex, out currentItem, out nextItem);

            // Grey out everything behind the fix.
            UpdateProgressSplit(result);

            _context.Bus.Publish(new RouteProgressChanged
            {
                DistanceRemainingMeters = result.DistanceRemainingMeters,
                TimeRemainingSeconds = result.TimeRemainingSeconds,
                OffRoute = result.OffRoute,
                CurrentTransitItem = currentItem,
                NextTransitItem = nextItem,
                BearingAheadDegrees = result.BearingAheadDegrees,
            });
        }

        /// <summary>Maps a live fix's nearest-point index (into _progressGeometry) back to the itinerary item it belongs to, plus the next item after it
        /// (skipping content-free Transfer entries). Both null for a non-transit route.</summary>
        private void ResolveTransitItems(int nearestGeometryIndex, out RouteTransitLeg currentItem, out RouteTransitLeg nextItem)
        {
            currentItem = null;
            nextItem = null;
            if (_transitItems == null) return;

            int itemIndex = (nearestGeometryIndex >= 0 && nearestGeometryIndex < _progressPointItemIndex.Count)
                ? _progressPointItemIndex[nearestGeometryIndex] : -1;
            if (itemIndex < 0 || itemIndex >= _transitItems.Count) return;

            currentItem = _transitItems[itemIndex];
            for (int i = itemIndex + 1; i < _transitItems.Count; i++)
            {
                if (_transitItems[i].Kind == RouteLegKind.Transfer) continue;
                nextItem = _transitItems[i];
                break;
            }
        }

        private void OnPlanRouteRequested(PlanRouteRequested msg)
        {
            int generation = ++_requestGeneration;
            List<RouteRequestWaypoint> waypoints = msg.Waypoints;
            int criterion = msg.Criterion;
            RouteRequestOptions options = msg.Options;

            _context.Background.Run("Route plan (criterion " + criterion + ")",
                () =>
                {
                    RoutePlan plan = RoutePlannerClient.Plan(waypoints, criterion, options);

                    _context.Ui.RunOnUiThread(() =>
                    {
                        if (generation != _requestGeneration) return; // superseded

                        if (plan == null || plan.Alternatives.Count == 0)
                        {
                            _context.Bus.Publish(new RoutePlanFailed { Reason = plan == null ? "request failed" : "no alternatives" });
                            return;
                        }

                        ApplyPlan(plan, 0, criterion);
                        _context.Bus.Publish(new RoutePlanChanged { Plan = plan, AlternativeIndex = 0, Criterion = criterion });
                    });
                },
                ex => _context.Ui.RunOnUiThread(() =>
                {
                    if (generation != _requestGeneration) return;
                    _context.Bus.Publish(new RoutePlanFailed { Reason = ex.Message });
                }));
        }

        private void OnSelectAlternativeRequested(SelectRouteAlternativeRequested msg)
        {
            if (_plan == null || msg.AlternativeIndex < 0 || msg.AlternativeIndex >= _plan.Alternatives.Count)
                return; // out of range / nothing planned - no-op

            ApplyPlan(_plan, msg.AlternativeIndex, _criterion);
            _context.Bus.Publish(new RoutePlanChanged { Plan = _plan, AlternativeIndex = msg.AlternativeIndex, Criterion = _criterion });
        }

        /// <summary>RoutePlanPage already ran the FRPC call itself - this just adopts the chosen alternative, no second round trip. See
        /// Platform.PendingRoutePlan for how the plan physically gets from that page back to this module.</summary>
        private void OnPlanAdopted(RoutePlanAdopted msg)
        {
            if (msg.Plan == null || msg.Plan.Alternatives.Count == 0) return;
            int index = msg.AlternativeIndex >= 0 && msg.AlternativeIndex < msg.Plan.Alternatives.Count ? msg.AlternativeIndex : 0;
            ApplyPlan(msg.Plan, index, msg.Criterion);
            _context.Bus.Publish(new RoutePlanChanged { Plan = msg.Plan, AlternativeIndex = index, Criterion = msg.Criterion });
        }

        private void ApplyPlan(RoutePlan plan, int alternativeIndex, int criterion)
        {
            _plan = plan;
            _selectedAlternative = alternativeIndex;
            _criterion = criterion;
            _splitSegment = -1;
            _splitVertex = -1;

            RouteAlternative alt = plan.Alternatives[alternativeIndex];
            _transitItems = alt.TransitItems;
            RebuildSegments(alt, criterion);
            RebuildProgressGeometry(alt);
            PublishEndpoints();
            Redraw();
        }

        /// <summary>Concatenates every drawn segment's geometry, in order, into one continuous list for RouteProgress. A gap at a transfer (no geometry
        /// at all) is bridged by a straight synthetic hop between the two known endpoints; that slightly over/under-counts a short stretch, which is the
        /// right trade for a value that only ever has to be roughly right.</summary>
        private void RebuildProgressGeometry(RouteAlternative alt)
        {
            _progressGeometry.Clear();
            _progressPointItemIndex.Clear();
            _progressPointSegment.Clear();
            _progressPointVertex.Clear();
            for (int s = 0; s < _segments.Count; s++)
            {
                RouteSegment segment = _segments[s];
                for (int v = 0; v < segment.Geometry.Count; v++)
                {
                    GeoPoint p = segment.Geometry[v];
                    if (_progressGeometry.Count > 0)
                    {
                        GeoPoint last = _progressGeometry[_progressGeometry.Count - 1];
                        if (p.Lon == last.Lon && p.Lat == last.Lat) continue;
                    }
                    _progressGeometry.Add(p);
                    _progressPointItemIndex.Add(segment.SourceItemIndex);
                    _progressPointSegment.Add(s);
                    _progressPointVertex.Add(v);
                }
            }

            _progressCumulative = _progressGeometry.Count >= 2
                ? RouteProgress.ComputeCumulativeDistances(_progressGeometry)
                : new double[0];
            _progressTotalTimeSeconds = alt.TotalTimeSeconds;
        }

        private void Clear()
        {
            _plan = null;
            _selectedAlternative = -1;
            _criterion = 0;
            ++_requestGeneration; // drop any in-flight request's result too

            _segments.Clear();
            _progressGeometry.Clear();
            _progressPointItemIndex.Clear();
            _progressPointSegment.Clear();
            _progressPointVertex.Clear();
            _splitSegment = -1;
            _splitVertex = -1;
            _progressCumulative = new double[0];
            _progressTotalTimeSeconds = 0;
            _transitItems = null;

            _context.Scene.Overlays.RemoveLines(LineSet);
            _context.Scene.Overlays.RemoveMarkers(EndSet);
        }

        /// <summary>Car/bike/walk/boat: one segment per leg (almost always exactly one). Public transport: one segment per non-transfer item (rides and
        /// connecting walks each keep their own geometry - this does NOT use TransitGeometry, since colouring needs the per-leg boundaries that whole-trip
        /// string doesn't carry). Transfer items have no geometry at all and are skipped.</summary>
        private void RebuildSegments(RouteAlternative alt, int criterion)
        {
            _segments.Clear();

            if (alt.TransitItems != null && alt.TransitItems.Count > 0)
            {
                for (int i = 0; i < alt.TransitItems.Count; i++)
                {
                    RouteTransitLeg leg = alt.TransitItems[i];
                    if (leg.Kind == RouteLegKind.Transfer) continue;
                    if (leg.Geometry == null || leg.Geometry.Count < 2) continue;

                    bool walking = leg.Kind == RouteLegKind.Walk;
                    AddSegment(leg.Geometry, walking ? WalkColor : ColorForRide(leg.VehicleKind, leg.RouteName), i);
                }
            }
            else
            {
                List<GeoPoint> merged = MergeLegGeometry(alt.Legs);
                if (merged.Count >= 2) AddSegment(merged, ColorForCriterion(criterion), -1);
            }
        }

        /// <summary>Start/finish balloons, read off the ACTUAL DRAWN GEOMETRY's own endpoints (first segment's first point, last segment's last point)
        /// rather than the plan's stop marks: a route started from the live GPS position comes back with (0,0) stop marks, while the drawn line's own
        /// endpoints are always right.</summary>
        private void PublishEndpoints()
        {
            if (_segments.Count == 0 || _segments[0].Geometry.Count == 0 || _segments[_segments.Count - 1].Geometry.Count == 0)
            {
                _context.Scene.Overlays.RemoveMarkers(EndSet);
                return;
            }
            GeoPoint start = _segments[0].Geometry[0];
            List<GeoPoint> lastGeometry = _segments[_segments.Count - 1].Geometry;
            GeoPoint end = lastGeometry[lastGeometry.Count - 1];
            _context.Scene.Overlays.SetMarkers(EndSet, new List<MapMarker>
            {
                new MapMarker { Texture = StartSprite, Lat = start.Lat, Lon = start.Lon, Scale = MarkerScale, LiftMeters = 2f },
                new MapMarker { Texture = EndSprite, Lat = end.Lat, Lon = end.Lon, Scale = MarkerScale, LiftMeters = 2f },
            });
        }

        /// <summary>Stitches every leg's geometry end to end, dropping an exact duplicate at each join.</summary>
        private static List<GeoPoint> MergeLegGeometry(List<RouteLeg> legs)
        {
            var result = new List<GeoPoint>();
            foreach (RouteLeg leg in legs)
            {
                foreach (GeoPoint p in leg.Geometry)
                {
                    if (result.Count > 0)
                    {
                        GeoPoint last = result[result.Count - 1];
                        if (p.Lon == last.Lon && p.Lat == last.Lat) continue;
                    }
                    result.Add(p);
                }
            }
            return result;
        }

        private void AddSegment(List<GeoPoint> geometry, float[] color, int sourceItemIndex)
        {
            _segments.Add(new RouteSegment
            {
                Geometry = geometry,
                Importance = PolylineRanker.Rank(geometry),
                Color = color,
                SourceItemIndex = sourceItemIndex,
            });
        }

        private static float[] ColorForRide(RouteVehicleKind kind, string routeName)
        {
            if (kind == RouteVehicleKind.Metro)
            {
                switch ((routeName ?? "").Trim())
                {
                    case "A": return MetroAColor;
                    case "B": return MetroBColor;
                    case "C": return MetroCColor;
                    default: return DefaultRideColor; // an unseen 4th line - degrade, don't guess
                }
            }
            switch (kind)
            {
                case RouteVehicleKind.Tram: return TramColor;
                case RouteVehicleKind.Bus: return BusColor;
                case RouteVehicleKind.Train: return TrainColor;
                default: return DefaultRideColor;
            }
        }

        private static float[] ColorForCriterion(int criterion)
        {
            switch (criterion)
            {
                case 132: return WalkColor;
                case 121: return BikeColor;
                case 111: return CarColor;
                case 144: return BoatColor;
                default: return DefaultRideColor;
            }
        }

        /// <summary>Publishes the route as lines for the current zoom: every segment's points above the zoom's importance tolerance, cut at the live position
        /// into a travelled (grey) and an ahead (coloured) part.</summary>
        private void Redraw()
        {
            if (_segments.Count == 0 || _zoom < 0)
            {
                if (_segments.Count == 0) _context.Scene.Overlays.RemoveLines(LineSet);
                return;
            }

            double tolerance = PolylineRanker.ToleranceFor(_zoom, _tileSize, ToleranceScreenPixels);
            var lines = new List<MapLine>(_segments.Count * 2);
            var ahead = new List<GeoPoint>();
            var behind = new List<GeoPoint>();

            for (int s = 0; s < _segments.Count; s++)
            {
                RouteSegment segment = _segments[s];
                int n = segment.Geometry.Count;

                // Which side of the live position this segment falls on: -1 = wholly ahead (also the no-fix case), int.MaxValue = wholly travelled,
                // otherwise the vertex the cut sits just after, within THIS segment.
                int cutVertex;
                if (_splitSegment < 0) cutVertex = -1;
                else if (s < _splitSegment) cutVertex = int.MaxValue;
                else if (s > _splitSegment) cutVertex = -1;
                else cutVertex = _splitVertex;

                ahead.Clear(); behind.Clear();
                for (int i = 0; i < n; i++)
                {
                    if (!(i == 0 || i == n - 1 || segment.Importance[i] > tolerance)) continue;
                    bool isBehind = cutVertex == int.MaxValue || (cutVertex >= 0 && i <= cutVertex);
                    (isBehind ? behind : ahead).Add(segment.Geometry[i]);
                }

                // Both halves get the exact cut point, so they meet with no gap or overlap.
                bool haveCut = cutVertex >= 0 && cutVertex != int.MaxValue;
                if (haveCut)
                {
                    if (behind.Count > 0) behind.Add(_splitPoint);
                    if (ahead.Count > 0) ahead.Insert(0, _splitPoint);
                }

                if (behind.Count >= 2) lines.Add(Line(behind, TravelledColor, TravelledStrokeWidthPx, TravelledOpacity));
                if (ahead.Count >= 2) lines.Add(Line(ahead, segment.Color, AheadStrokeWidthPx, 1f));
            }
            _context.Scene.Overlays.SetLines(LineSet, lines);
        }

        private static MapLine Line(List<GeoPoint> points, float[] color, float width, float opacity)
        {
            var lat = new double[points.Count];
            var lon = new double[points.Count];
            for (int i = 0; i < lat.Length; i++) { lat[i] = points[i].Lat; lon[i] = points[i].Lon; }
            return new MapLine
            {
                Lat = lat, Lon = lon,
                Width = width, R = color[0], G = color[1], B = color[2], A = opacity,
                CasingWidth = width + 2f * CasingExtraPx, CasingR = 1f, CasingG = 1f, CasingB = 1f, CasingA = opacity,
            };
        }

        /// <summary>Moves the travelled/ahead cut to wherever the live fix currently projects onto the route, then redraws. Once per GPS fix (~1 Hz).</summary>
        private void UpdateProgressSplit(RouteProgress.Result result)
        {
            int i = result.NearestSegmentIndex;
            if (i < 0 || i >= _progressPointSegment.Count)
            {
                _splitSegment = -1;
                return;
            }

            _splitSegment = _progressPointSegment[i];
            _splitVertex = _progressPointVertex[i];
            _splitPoint = result.NearestPoint;
            Redraw();
        }
    }
}
