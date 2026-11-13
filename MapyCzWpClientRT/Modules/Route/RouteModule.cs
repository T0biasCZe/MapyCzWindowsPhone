using System;
using System.Collections.Generic;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;
using MapRender.Route;

namespace MapyCzWpClientRT.Modules.Route
{
    /// <summary>
    /// PHONE-ROUTE-BACKEND-PLAN.md step 6 - owns the active RoutePlan and draws the selected
    /// alternative's line on the map. This is the seam the backend plan stops at: no picker UI,
    /// no itinerary list, no navigation panel - just "a plan comes in over the Bus, a coloured
    /// line comes out on screen".
    ///
    /// Band = Markers (6), same band SearchPinsModule already uses to draw over POI icons -
    /// changed from the original MapOverlay (2) (2026-09-11, on-device report): PoiModule's own
    /// linestring-POI overlay (the Prague metro-line rendering, [[phone-poi-line-overlay]]) lives
    /// in PoiIcons (5), ABOVE the old MapOverlay band, so the planned route was rendering UNDER
    /// that dimmed/greyscale overlay - literally darkening the route line wherever they
    /// coincided (most obviously exactly where you'd navigate BY metro). Markers sits above
    /// PoiIcons, so the route now draws over both POI icons and the POI line overlay, same as
    /// SearchPinsModule's own pins already do - registration order in MapPage.xaml.cs still
    /// matters within a shared band (RouteModule is registered last, so it wins every tie).
    ///
    /// The line is drawn as one XAML Polyline PER SEGMENT rather than a single polyline for the
    /// whole route - a walking leg looks different from a ride, and a metro ride is coloured by
    /// its own line letter (real request: "everything being blue isn't that clear"). See
    /// BuildSegments for how a RouteAlternative becomes a list of RouteSegment.
    ///
    /// Per-frame budget (see [[phone-label-threading-plan]] for why this matters on this
    /// platform): OnViewChanged still does exactly one O(n) scan in total across every segment's
    /// geometry - cull to viewport radius first, then filter by importance - writing into a
    /// reused list rather than allocating one per frame. The RDP ranking itself (Rank, which is
    /// the expensive part) runs ONCE per segment per plan/alternative-switch, never per frame.
    /// </summary>
    public sealed class RouteModule : IMapModule, IMapOverlay
    {
        public string Id => "Route";
        public MapLayerBand Band => MapLayerBand.Markers;

        /// <summary>Screen pixels of RDP tolerance for the decimated line - 1px is imperceptible
        /// as a deviation but keeps the point count low at low zoom (see PolylineRanker's own
        /// z8..z18 numbers: a few hundred points even for a 377 km route).</summary>
        private const double ToleranceScreenPixels = 1.0;

        /// <summary>Stroke width in physical pixels - a plain, visible "you're on this road"
        /// line, not trying to look like mapy.cz's own multi-layer route styling.</summary>
        private const double StrokeWidthPx = 6.0;

        /// <summary>How far the white outline/casing (OutlineBrush) extends past the main stroke
        /// on EACH side - real user request, same casing look PoiModule's own linestring-POI
        /// overlay already got ([[phone-poi-line-overlay]]). Total outline thickness is
        /// StrokeWidthPx + 2*OutlineWidthPx, not OutlineWidthPx itself.</summary>
        private const double OutlineWidthPx = 2.0;
        private static readonly SolidColorBrush OutlineBrush = Brush(0xFF, 0xFF, 0xFF);

        // ---- colour palette --------------------------------------------------------------------
        // Walking gets its own colour+dash treatment EVERYWHERE it appears - both a standalone
        // walk-mode route and the connecting walk legs inside an MHD trip - so the same visual
        // language means the same thing on screen regardless of which mode produced it.
        private static readonly SolidColorBrush WalkBrush = Brush(0x75, 0x75, 0x75);
        private static readonly SolidColorBrush BikeBrush = Brush(0xFF, 0x8C, 0x00);
        private static readonly SolidColorBrush CarBrush = Brush(0x1E, 0x6F, 0xE8);
        private static readonly SolidColorBrush BoatBrush = Brush(0x00, 0xAC, 0xC1);
        private static readonly SolidColorBrush DefaultRideBrush = Brush(0x1E, 0x6F, 0xE8);

        // Prague metro's own line colours (A green / B yellow / C red - the exact hex isn't
        // sourced from an official PID palette, just close enough to read as "the right line" at
        // a glance). routeName for a metro item is the bare letter, per the format doc.
        private static readonly SolidColorBrush MetroABrush = Brush(0x0E, 0x8A, 0x3E);
        private static readonly SolidColorBrush MetroBBrush = Brush(0xFF, 0xCD, 0x12);
        private static readonly SolidColorBrush MetroCBrush = Brush(0xE3, 0x00, 0x0F);

        // Trams/buses/trains have no per-line colour in this data (unlike Prague's 3 metro
        // lines) - one flat, mutually-distinct colour per VEHICLE KIND instead.
        private static readonly SolidColorBrush TramBrush = Brush(0xC2, 0x18, 0x5B);
        private static readonly SolidColorBrush BusBrush = Brush(0x7B, 0x1F, 0xA2);
        private static readonly SolidColorBrush TrainBrush = Brush(0x5D, 0x40, 0x37);

        private static SolidColorBrush Brush(byte r, byte g, byte b)
        {
            return new SolidColorBrush(Color.FromArgb(0xFF, r, g, b));
        }

        /// <summary>One continuously-drawn stretch of the route: its own geometry, ranked
        /// importance, colour, and a small per-point scratch buffer reused every frame so the
        /// per-frame cull doesn't reallocate. One RouteSegment per car/bike/walk/boat leg (almost
        /// always exactly one) or per non-transfer MHD item (a ride or a connecting walk).</summary>
        private sealed class RouteSegment
        {
            public List<GeoPoint> Geometry;
            public double[] Importance;
            public double[] MapPx;
            public double[] MapPy;
            public bool[] Inside;
            public SolidColorBrush Brush;
            public bool Dashed;
            public Polyline Visual;

            /// <summary>A second, wider Polyline drawn BEHIND Visual using the same geometry - the
            /// white outline/casing real user request. Always non-null (every segment gets one,
            /// Travelled half of this segment - grey, thinner, faded. Separate elements rather
            /// than a brush swap because the split lands mid-segment, so one segment can need
            /// BOTH looks at once.
            public Polyline TravelledVisual;
            public Polyline TravelledOutlineVisual;

            /// unlike PoiModule's per-marker OutlineVisual which is conditional on the source data
            /// carrying an outline width) - RouteModule draws its own line regardless of what any
            /// upstream style says.</summary>
            public Polyline OutlineVisual;

            /// <summary>Index into the active alternative's TransitItems this segment came from,
            /// or -1 for a non-PT segment (car/bike/walk/boat) - lets OnGpsFixChanged map a live
            /// fix's nearest point back to "which itinerary item is the rider on right now" for
            /// the PT nav panel variant. See RouteModule's own _progressPointItemIndex.</summary>
            public int SourceItemIndex = -1;
        }

        private IModuleContext _context;
        private Canvas _root;

        private RoutePlan _plan;
        private int _selectedAlternative = -1;
        private int _criterion;

        /// <summary>Rebuilt once per plan/alternative-switch, never per frame - see the class's
        /// own doc comment.</summary>
        private readonly List<RouteSegment> _segments = new List<RouteSegment>();

        /// <summary>Reused across frames so OnViewChanged's per-frame scan doesn't allocate.</summary>
        private readonly List<int> _visibleIndices = new List<int>();

        /// <summary>Supersede guard for an in-flight plan request - same "generation" idea
        /// LabelModule._resolveGeneration uses: a slow response landing after a newer request was
        /// already issued (user changed the mode, or asked for a different destination) must not
        /// clobber the newer one.</summary>
        private int _requestGeneration;

        private MapViewState _lastView;
        private bool _haveView;

        // ---- RouteProgress (UI plan step 6) --------------------------------------------------
        // A SEPARATE flat concatenation of every segment's geometry, in order - distinct from
        // _segments above (which exist for per-leg COLOUR, not for a single continuous distance-
        // along-route). Rebuilt once per plan/alternative-switch alongside _segments, never per
        // fix - RouteProgress.ComputeCumulativeDistances is the "rank once" half of its own
        // rank-once/query-cheap discipline.
        private readonly List<GeoPoint> _progressGeometry = new List<GeoPoint>();
        private double[] _progressCumulative = new double[0];
        private double _progressTotalTimeSeconds;

        /// <summary>Parallel to _progressGeometry - which TransitItems index each point came
        /// from (-1 for a non-PT route, where "which leg" doesn't apply). Lets a live fix's
        /// NearestSegmentIndex (from RouteProgress.Result) resolve to an actual RouteTransitLeg
        /// for the PT nav panel variant - see OnGpsFixChanged.</summary>
        private readonly List<int> _progressPointItemIndex = new List<int>();

        /// <summary>Parallel to _progressGeometry, mapping each progress point back to the DRAWN
        /// polyline it came from - (_segments index, vertex index within that segment). Needed
        /// because RouteProgress reports positions in _progressGeometry's flattened,
        /// duplicate-join-stripped space, which does not line up with _segments' own indices.
        /// Used to cut the drawn route into travelled/ahead halves.</summary>
        private readonly List<int> _progressPointSegment = new List<int>();
        private readonly List<int> _progressPointVertex = new List<int>();

        // ---- travelled/ahead split (2026-09-12, user request: "it doesnt gray out part of the
        // path that is already behind") -------------------------------------------------------

        /// <summary>Where the live fix currently sits on the DRAWN route: segment index, the
        /// vertex immediately before it, and the exact interpolated cut point. _splitSegment < 0
        /// means "no fix yet" - the whole route then draws as ahead, which is the right look
        /// before navigation starts.</summary>
        private int _splitSegment = -1;
        private int _splitVertex = -1;
        private GeoPoint _splitPoint;

        /// <summary>Ahead is deliberately THICKER than the old single width and travelled keeps
        /// it, per the explicit request: "the path behind is current thickness, and gray, and the
        /// path ahead gets little bit thicker than it is now".</summary>
        private const double AheadStrokeWidthPx = 8.0;

        /// <summary>Lighter than WalkBrush's own #757575 AND semi-transparent, so the travelled
        /// half still reads as spent on a WALK route - which is itself drawn grey, and would
        /// otherwise be nearly indistinguishable from it (the user's own call when asked).</summary>
        private static readonly SolidColorBrush TravelledBrush = Brush(0x9E, 0x9E, 0x9E);
        private const double TravelledOpacity = 0.55;

        /// <summary>The active alternative's own TransitItems (null for non-PT) - kept alongside
        /// _progressGeometry/_progressPointItemIndex purely so OnGpsFixChanged can resolve an
        /// item index to the actual leg without re-deriving anything from _segments.</summary>
        private List<RouteTransitLeg> _transitItems;

        /// <summary>Metres of perpendicular distance from the route before RouteProgressChanged
        /// reports OffRoute=true. Generous enough to tolerate ordinary GPS noise and a decimated
        /// (not full-resolution) drawn line without flagging false positives while genuinely on
        /// the route.</summary>
        private const double OffRouteThresholdMeters = 50;

        // ---- start/finish balloon markers ----------------------------------------------------
        // Real user request, same visual mapy.cz itself used ("red and green balloons") - PNGs
        // supplied directly (Assets/Baloons/NavigationStart.png = green, NavigationEnd.png =
        // red), NOT drawn from the existing BalloonRedNormal search-pin family (SearchPinsModule's
        // own asset), since these have their own shape. Source PNGs are 77x129, anchor (38,117)
        // per the user's own measurement (the balloon's little foot, not the image's bottom
        // edge) - scaled proportionally to whatever MarkerDisplayWidth/Height renders at.
        private const double MarkerSourceWidth = 77.0, MarkerSourceHeight = 129.0;
        private const double MarkerSourceAnchorX = 38.0, MarkerSourceAnchorY = 117.0;
        private const double MarkerDisplayHeight = 56.0;
        private const double MarkerDisplayWidth = MarkerDisplayHeight * (MarkerSourceWidth / MarkerSourceHeight);
        private const double MarkerAnchorX = MarkerDisplayWidth * (MarkerSourceAnchorX / MarkerSourceWidth);
        private const double MarkerAnchorY = MarkerDisplayHeight * (MarkerSourceAnchorY / MarkerSourceHeight);

        private Image _startMarker;
        private Image _endMarker;
        private double _startLat, _startLon, _endLat, _endLon;
        private bool _haveEndpoints;

        public void Initialize(IModuleContext context)
        {
            _context = context;
            _context.Bus.Subscribe<PlanRouteRequested>(OnPlanRouteRequested);
            _context.Bus.Subscribe<SelectRouteAlternativeRequested>(OnSelectAlternativeRequested);
            _context.Bus.Subscribe<RoutePlanCleared>(_ => Clear());
            _context.Bus.Subscribe<RoutePlanAdopted>(OnPlanAdopted);
            _context.Bus.Subscribe<GpsFixChanged>(OnGpsFixChanged);
        }

        private void OnGpsFixChanged(GpsFixChanged msg)
        {
            if (!msg.HasFix || _progressGeometry.Count < 2) return;

            RouteProgress.Result result = RouteProgress.Compute(_progressGeometry, _progressCumulative,
                _progressTotalTimeSeconds, msg.Latitude, msg.Longitude, OffRouteThresholdMeters);

            RouteTransitLeg currentItem, nextItem;
            ResolveTransitItems(result.NearestSegmentIndex, out currentItem, out nextItem);

            // Grey out everything behind the fix - see UpdateProgressSplit.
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

        /// <summary>Maps a live fix's nearest-point index (into _progressGeometry) back to the
        /// itinerary item it belongs to, plus the next item after it (skipping content-free
        /// Transfer entries - see RouteTransitProgressChanged's own doc comment). Both null for a
        /// non-PT route, or before _progressPointItemIndex has anything to look up.</summary>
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

        public object CreateLayerVisual()
        {
            _root = new Canvas { IsHitTestVisible = false };

            // Created once here (unlike the per-segment Polylines, which RebuildSegments/Clear
            // both wipe via _root.Children.Clear() and recreate fresh) so their own Image/Source
            // isn't re-decoded on every replan - RebuildSegments re-adds these two same instances
            // to the canvas each time instead. Collapsed until a plan actually has endpoints.
            try
            {
                _startMarker = CreateMarkerImage("ms-appx:///Assets/Baloons/NavigationStart.png");
                _endMarker = CreateMarkerImage("ms-appx:///Assets/Baloons/NavigationEnd.png");
                _context.Log.Info(Id, "endpoint marker images created OK, size=" + MarkerDisplayWidth + "x" + MarkerDisplayHeight);
            }
            catch (Exception ex)
            {
                _context.Log.Error(Id, "endpoint marker image creation failed", ex);
            }

            return _root;
        }

        private static Image CreateMarkerImage(string uri)
        {
            return new Image
            {
                Width = MarkerDisplayWidth,
                Height = MarkerDisplayHeight,
                Stretch = Stretch.Uniform,
                Source = new BitmapImage(new Uri(uri)),
                Visibility = Visibility.Collapsed,
            };
        }

        public void OnViewChanged(MapViewState view)
        {
            _lastView = view;
            _haveView = true;
            RedrawVisible();
            RepositionEndpointMarkers(view);
        }

        /// <summary>Upright placement, same convention PoiModule's own icons and GpsMarkerModule
        /// use (Markers is a non-rotating band - see class doc comment - so the balloon sprite
        /// itself never rotates, only its Canvas.Left/Top tracks the possibly-rotated map
        /// underneath). Cheap - two points, every frame, no allocation beyond what Canvas.SetLeft/
        /// Top already require.</summary>
        private void RepositionEndpointMarkers(MapViewState view)
        {
            if (!_haveEndpoints) return;

            double mx, my, sx, sy;
            MapProjection.LatLonToMapPixels(view, _startLat, _startLon, out mx, out my);
            MapProjection.MapToScreen(view, mx, my, out sx, out sy);
            Canvas.SetLeft(_startMarker, sx - MarkerAnchorX);
            Canvas.SetTop(_startMarker, sy - MarkerAnchorY);

            MapProjection.LatLonToMapPixels(view, _endLat, _endLon, out mx, out my);
            MapProjection.MapToScreen(view, mx, my, out sx, out sy);
            Canvas.SetLeft(_endMarker, sx - MarkerAnchorX);
            Canvas.SetTop(_endMarker, sy - MarkerAnchorY);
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
                        if (generation != _requestGeneration) return; // superseded - see _requestGeneration's doc comment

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
                return; // out of range / nothing planned - no-op, per the message's own doc comment

            ApplyPlan(_plan, msg.AlternativeIndex, _criterion);
            _context.Bus.Publish(new RoutePlanChanged { Plan = _plan, AlternativeIndex = msg.AlternativeIndex, Criterion = _criterion });
        }

        /// <summary>RoutePlanPage already ran the FRPC call itself (so results state 2 has
        /// something to show before the user ever picks one) - this just adopts the chosen
        /// alternative, no second network round trip. See Platform.PendingRoutePlan's own doc
        /// comment for how the plan physically gets from that page back to this module.</summary>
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

            RouteAlternative alt = plan.Alternatives[alternativeIndex];
            _transitItems = alt.TransitItems;
            RebuildSegments(alt, criterion);
            RebuildProgressGeometry(alt);
            RedrawVisible();
        }

        /// <summary>Concatenates every drawn segment's geometry, in order, into one continuous
        /// list for RouteProgress - separate from _segments (which exist for colour, not for a
        /// single distance-along-route). A gap at an MHD transfer (no geometry at all - see the
        /// format doc) is bridged by a straight synthetic hop between the two known endpoints;
        /// slightly over/under-counts that short stretch, which is the right trade for a value
        /// that only ever has to be roughly right.</summary>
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
                    // Parallel arrays back to the DRAWN geometry - RouteProgress works on this
                    // flattened, de-duplicated list, so its NearestSegmentIndex cannot address a
                    // _segments polyline directly. Same shape as _progressPointItemIndex above.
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
            if (_root != null) _root.Children.Clear();
            _haveEndpoints = false;

            _progressGeometry.Clear();
            _progressPointItemIndex.Clear();
            _progressPointSegment.Clear();
            _progressPointVertex.Clear();
            _splitSegment = -1;
            _splitVertex = -1;
            _progressCumulative = new double[0];
            _progressTotalTimeSeconds = 0;
            _transitItems = null;
        }

        /// <summary>Car/bike/walk/boat: one segment per leg (almost always exactly one leg).
        /// Public transport: one segment per non-transfer item (rides and connecting walks each
        /// keep their own geometry - unlike the old single-polyline design, this does NOT use
        /// TransitGeometry, since colouring needs the per-leg boundaries that whole-trip string
        /// doesn't carry). Transfer items (`type == 2`) have no geometry at all and are skipped,
        /// same as they always were.</summary>
        private void RebuildSegments(RouteAlternative alt, int criterion)
        {
            _segments.Clear();
            if (_root != null) _root.Children.Clear();

            if (alt.TransitItems != null && alt.TransitItems.Count > 0)
            {
                for (int i = 0; i < alt.TransitItems.Count; i++)
                {
                    RouteTransitLeg leg = alt.TransitItems[i];
                    if (leg.Kind == RouteLegKind.Transfer) continue;
                    if (leg.Geometry == null || leg.Geometry.Count < 2) continue;

                    bool walking = leg.Kind == RouteLegKind.Walk;
                    AddSegment(leg.Geometry, walking ? WalkBrush : BrushForRide(leg.VehicleKind, leg.RouteName), walking, i);
                }
            }
            else
            {
                List<GeoPoint> merged = MergeLegGeometry(alt.Legs);
                if (merged.Count >= 2)
                    AddSegment(merged, BrushForCriterion(criterion), criterion == 132, -1);
            }

            // Start/finish balloons - real user request, "mapy.cz rendered red and green balloons
            // ... so I would do it the same". Read off the ACTUAL DRAWN GEOMETRY's own endpoints
            // (first segment's first point, last segment's last point) rather than
            // alt.Stops[].Mark - real on-device bug found via the diagnostic logging below:
            // Stops[].Mark came back (0,0) for a route that started from the live GPS position
            // (LastKnownGps, not a named suggest pick - RoutePlanPage's own "current location"
            // path apparently echoes waypoints without the usual "mark" sub-object). The drawn
            // line's own endpoints are guaranteed correct (that's exactly why the outline/route
            // itself already rendered right) and need no separate field to trust.
            _haveEndpoints = _segments.Count > 0 && _segments[0].Geometry.Count > 0 &&
                _segments[_segments.Count - 1].Geometry.Count > 0;
            _context.Log.Info(Id, "endpoint markers: haveEndpoints=" + _haveEndpoints +
                " segments=" + _segments.Count +
                " root=" + (_root != null) + " startMarker=" + (_startMarker != null) + " endMarker=" + (_endMarker != null));
            if (_haveEndpoints && _root != null)
            {
                try
                {
                    GeoPoint startPoint = _segments[0].Geometry[0];
                    List<GeoPoint> lastGeometry = _segments[_segments.Count - 1].Geometry;
                    GeoPoint endPoint = lastGeometry[lastGeometry.Count - 1];
                    _startLat = startPoint.Lat; _startLon = startPoint.Lon;
                    _endLat = endPoint.Lat; _endLon = endPoint.Lon;

                    // _root.Children.Clear() above wiped these back out - re-add the SAME two
                    // Image instances (see CreateLayerVisual's own doc comment on why they're not
                    // recreated here) rather than building new ones every replan. Explicit ZIndex
                    // so they always paint above every segment's outline/main Polyline, not just
                    // whichever happened to be added most recently.
                    Canvas.SetZIndex(_startMarker, 5);
                    Canvas.SetZIndex(_endMarker, 5);
                    _startMarker.Visibility = Visibility.Visible;
                    _endMarker.Visibility = Visibility.Visible;
                    _root.Children.Add(_startMarker);
                    _root.Children.Add(_endMarker);

                    _context.Log.Info(Id, "endpoint markers added to canvas: start=(" + _startLat + "," + _startLon +
                        ") end=(" + _endLat + "," + _endLon + ") childCount=" + _root.Children.Count);

                    if (_haveView)
                    {
                        RepositionEndpointMarkers(_lastView);
                        _context.Log.Info(Id, "endpoint markers positioned: startLeft=" + Canvas.GetLeft(_startMarker) +
                            " startTop=" + Canvas.GetTop(_startMarker) + " endLeft=" + Canvas.GetLeft(_endMarker) +
                            " endTop=" + Canvas.GetTop(_endMarker) + " viewport=" + _lastView.ViewportWidth + "x" + _lastView.ViewportHeight);
                    }
                    else
                    {
                        _context.Log.Info(Id, "endpoint markers: no view yet, not positioned this call");
                    }
                }
                catch (Exception ex)
                {
                    _context.Log.Error(Id, "endpoint marker setup failed", ex);
                }
            }
        }

        /// <summary>Stitches every leg's geometry end to end, dropping an exact duplicate at each
        /// join (a leg's own decode already dedupes internally - see
        /// RoutePlanProtocol.DecodeGeometryDeduped - this only guards the JOIN between two legs).
        /// Car/bike/walk/boat have exactly one leg in every capture seen so far, but this stays
        /// correct if a multi-via-point route ever produces more than one.</summary>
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

        private void AddSegment(List<GeoPoint> geometry, SolidColorBrush brush, bool dashed, int sourceItemIndex)
        {
            var segment = new RouteSegment
            {
                Geometry = geometry,
                Importance = PolylineRanker.Rank(geometry),
                MapPx = new double[geometry.Count],
                MapPy = new double[geometry.Count],
                Inside = new bool[geometry.Count],
                Brush = brush,
                Dashed = dashed,
                SourceItemIndex = sourceItemIndex,
            };

            // Outline FIRST (and given the lower ZIndex below) so it paints underneath the main
            // stroke - not dashed regardless of the main line's own Dashed, a solid casing reads
            // better as a background than a dashed one would.
            var outlineVisual = new Polyline
            {
                Stroke = OutlineBrush,
                StrokeThickness = AheadStrokeWidthPx + 2.0 * OutlineWidthPx,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };
            Canvas.SetZIndex(outlineVisual, 0);
            segment.OutlineVisual = outlineVisual;

            var visual = new Polyline
            {
                Stroke = brush,
                StrokeThickness = AheadStrokeWidthPx,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };
            if (dashed) visual.StrokeDashArray = new DoubleCollection { 3, 2 };
            Canvas.SetZIndex(visual, 2);
            segment.Visual = visual;

            // Travelled pair - keeps the ORIGINAL StrokeWidthPx, so the ahead line is visibly the
            // thicker of the two. ZIndex below the ahead fill so the junction reads cleanly.
            var travelledOutline = new Polyline
            {
                Stroke = OutlineBrush,
                StrokeThickness = StrokeWidthPx + 2.0 * OutlineWidthPx,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = TravelledOpacity,
            };
            Canvas.SetZIndex(travelledOutline, 0);
            segment.TravelledOutlineVisual = travelledOutline;

            var travelledVisual = new Polyline
            {
                Stroke = TravelledBrush,
                StrokeThickness = StrokeWidthPx,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = TravelledOpacity,
            };
            if (dashed) travelledVisual.StrokeDashArray = new DoubleCollection { 3, 2 };
            Canvas.SetZIndex(travelledVisual, 1);
            segment.TravelledVisual = travelledVisual;

            _segments.Add(segment);
            if (_root != null)
            {
                _root.Children.Add(travelledOutline);
                _root.Children.Add(travelledVisual);
                _root.Children.Add(outlineVisual);
                _root.Children.Add(visual);
            }
        }

        private static SolidColorBrush BrushForRide(RouteVehicleKind kind, string routeName)
        {
            if (kind == RouteVehicleKind.Metro)
            {
                switch ((routeName ?? "").Trim())
                {
                    case "A": return MetroABrush;
                    case "B": return MetroBBrush;
                    case "C": return MetroCBrush;
                    default: return DefaultRideBrush; // an unseen 4th line - degrade, don't guess
                }
            }
            switch (kind)
            {
                case RouteVehicleKind.Tram: return TramBrush;
                case RouteVehicleKind.Bus: return BusBrush;
                case RouteVehicleKind.Train: return TrainBrush;
                default: return DefaultRideBrush;
            }
        }

        private static SolidColorBrush BrushForCriterion(int criterion)
        {
            switch (criterion)
            {
                case 132: return WalkBrush;
                case 121: return BikeBrush;
                case 111: return CarBrush;
                case 144: return BoatBrush;
                default: return DefaultRideBrush;
            }
        }

        /// <summary>The one O(n) per-frame scan (now summed across every segment rather than one
        /// polyline's worth, but the same total point count as before): cull to a viewport-
        /// centered radius (generous enough to stay correct under rotation, where the visible
        /// area is a diamond, not the axis-aligned viewport box), keep the point immediately
        /// outside that radius on each side of a visible run so a segment still reaches the
        /// screen edge instead of visibly detaching, then drop everything else below this zoom's
        /// importance tolerance.</summary>
        private void RedrawVisible()
        {
            if (!_haveView || _segments.Count == 0) return;

            MapViewState view = _lastView;
            double tileSize = MapViewTransform.TileSize * (view.TileRenderScale > 0 ? view.TileRenderScale : 1.0);
            double tolerance = PolylineRanker.ToleranceFor(view.Zoom, tileSize, ToleranceScreenPixels);

            double mapSize = MapProjection.MapSize(view);
            double centerPx = view.CenterX * mapSize, centerPy = view.CenterY * mapSize;
            double radius = 0.5 * Math.Sqrt(view.ViewportWidth * view.ViewportWidth + view.ViewportHeight * view.ViewportHeight);
            double radiusSq = radius * radius;

            for (int s = 0; s < _segments.Count; s++)
                RedrawSegment(s, _segments[s], view, tolerance, centerPx, centerPy, radiusSq);
        }

        private void RedrawSegment(int segmentIndex, RouteSegment segment, MapViewState view, double tolerance,
            double centerPx, double centerPy, double radiusSq)
        {
            int n = segment.Geometry.Count;
            for (int i = 0; i < n; i++)
            {
                double mx, my;
                MapProjection.LatLonToMapPixels(view, segment.Geometry[i].Lat, segment.Geometry[i].Lon, out mx, out my);
                segment.MapPx[i] = mx; segment.MapPy[i] = my;
                double dx = mx - centerPx, dy = my - centerPy;
                segment.Inside[i] = dx * dx + dy * dy <= radiusSq;
            }

            _visibleIndices.Clear();
            for (int i = 0; i < n; i++)
            {
                bool inside = segment.Inside[i];
                bool boundary = !inside && ((i > 0 && segment.Inside[i - 1]) || (i + 1 < n && segment.Inside[i + 1]));
                bool keepByImportance = i == 0 || i == n - 1 || segment.Importance[i] > tolerance;

                if ((inside && keepByImportance) || boundary)
                    _visibleIndices.Add(i);
            }

            // Which side of the live position this segment falls on. -1 = wholly ahead (also the
            // no-fix-yet case), int.MaxValue = wholly travelled, otherwise the vertex the cut
            // sits just after, within THIS segment.
            int cutVertex;
            if (_splitSegment < 0) cutVertex = -1;                       // no fix yet
            else if (segmentIndex < _splitSegment) cutVertex = int.MaxValue; // entirely behind us
            else if (segmentIndex > _splitSegment) cutVertex = -1;        // entirely ahead
            else cutVertex = _splitVertex;

            // The exact cut point, projected like any other vertex, so both halves share one
            // pixel-identical endpoint and the line shows no gap or overlap at the join.
            double cutSx = 0, cutSy = 0;
            bool haveCut = cutVertex >= 0 && cutVertex != int.MaxValue;
            if (haveCut)
            {
                double cmx, cmy;
                MapProjection.LatLonToMapPixels(view, _splitPoint.Lat, _splitPoint.Lon, out cmx, out cmy);
                MapProjection.MapToScreen(view, cmx, cmy, out cutSx, out cutSy);
            }

            // A fresh PointCollection each frame (Polyline.Points has no efficient in-place
            // bulk-replace API) - the visible point count per segment is already bounded to a few
            // hundred at most by the importance filter above, so this is a small allocation.
            // FOUR of them now: every Polyline needs its OWN instance, because WinRT XAML detaches
            // a PointCollection from whichever element held it the moment another claims it (see
            // PoiModule's own RedrawLinePart, which hit this first).
            var points = new PointCollection();
            var outlinePoints = new PointCollection();
            var travelledPoints = new PointCollection();
            var travelledOutlinePoints = new PointCollection();

            foreach (int idx in _visibleIndices)
            {
                double sx, sy;
                MapProjection.MapToScreen(view, segment.MapPx[idx], segment.MapPy[idx], out sx, out sy);
                var pt = new Windows.Foundation.Point(sx, sy);

                bool behind = cutVertex == int.MaxValue || (cutVertex >= 0 && idx <= cutVertex);
                if (behind)
                {
                    travelledPoints.Add(pt);
                    travelledOutlinePoints.Add(pt);
                }
                else
                {
                    points.Add(pt);
                    outlinePoints.Add(pt);
                }
            }

            // Both halves get the cut point, so they meet exactly rather than leaving the
            // sub-vertex stretch between them undrawn.
            if (haveCut)
            {
                var cut = new Windows.Foundation.Point(cutSx, cutSy);
                if (travelledPoints.Count > 0) { travelledPoints.Add(cut); travelledOutlinePoints.Add(cut); }
                if (points.Count > 0) { points.Insert(0, cut); outlinePoints.Insert(0, cut); }
            }

            segment.Visual.Points = points;
            segment.OutlineVisual.Points = outlinePoints;
            segment.TravelledVisual.Points = travelledPoints;
            segment.TravelledOutlineVisual.Points = travelledOutlinePoints;
        }

        /// <summary>Moves the travelled/ahead cut to wherever the live fix currently projects onto
        /// the route, then redraws. Called once per GPS fix (~1 Hz), so this is not a hot path -
        /// but it does a full RedrawVisible, same as any pan, which is already the per-frame
        /// budget this module is built for.</summary>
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
            RedrawVisible();
        }
    }
}
