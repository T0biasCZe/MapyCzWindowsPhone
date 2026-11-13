using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;
using MapRender.Perf;
using MapRender.Poi;
using MapRender.Raster;
using MapRender.Route;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Poi
{
    /// <summary>
    /// PHONE-POI-PLAN Stage 3 - POI icons as individual, upright XAML Image elements (see the
    /// approved plan's Context section for why: LabelModule's own precedent already draws this
    /// exact line - a few hundred TextBlocks is fine, thousands is not - and real desktop POI
    /// counts, ~130 for one area, sit comfortably in the "fine" bucket).
    ///
    /// Band = PoiIcons, an UPRIGHT sibling canvas per PHONE-APP-PLAN.md's layer-bands rule (bands
    /// 0-2 rotate with the map; 3-8 do not) - unlike RendererModule/HillshadeModule, _canvas here
    /// carries NO RenderTransform at all: every icon's OWN screen position is individually
    /// recomputed every OnViewChanged via the same RotateAroundViewportCenter math LabelModule's
    /// point labels already use, so the icon sprite itself never rotates while its position
    /// correctly tracks the (possibly rotated) map underneath - see RepositionActiveIcons.
    ///
    /// Data source is the live /poiagg endpoint (PoiAggProtocol, MapRender.Shared, already
    /// portable), fetched in 4x4-tile-ALIGNED blocks (PoiGridCache) rather than a per-viewport
    /// bbox - a block's boundaries never shift with panning, so a POI belongs to exactly one
    /// block by construction (no edge-of-bbox duplication/gaps), and repeat visits to an area hit
    /// PoiGridCache's disk cache instead of re-fetching.
    /// </summary>
    public sealed class PoiModule : IMapModule, IMapOverlay, IMapTapTarget
    {
        /// <summary>"4x4 aligned block" - the approved plan's own explicit ask.</summary>
        private const int BlockTiles = 4;

        private const double OverscanFraction = 0.5;
        private const int MaxConcurrentPoiFetches = 2; // network I/O, not CPU-bound like HillshadeModule's decode work - a couple concurrent is fine
        private const double IconSizePx = 32.0;
        private const double SameMarkSpiralStepPx = 20.0; // SameMarkSpiral's own doc comment: "a reading, not a proof" - matches pointsymbolizer width="20"
        private const double IconScale = 2.0; // matches SpikePageRT's own proven request

        public string Id => "Poi";
        public MapLayerBand Band => MapLayerBand.PoiIcons;

        private Canvas _canvas;
        private IModuleContext _context;
        private RTImageDecoder _imageDecoder;
        private MapViewState _latestView;
        private int _currentDisplayZoom = int.MinValue;

        private PoiIconCatalog _catalog;
        private bool _catalogRequested;

        // icon id (PoiIconCatalog's URL-bearing id, NOT typeId) -> decoded bitmap, shared across
        // every Image element using that icon - small, reused table (many typeIds share one icon).
        private readonly Dictionary<long, WriteableBitmap> _iconImages = new Dictionary<long, WriteableBitmap>();
        private readonly HashSet<long> _iconRequestsInFlight = new HashSet<long>();

        // block key -> markers already fetched for it. The key bakes in the display zoom the
        // block was requested at (see PoiGridCache.Key's own doc comment for why - real /poiagg
        // density genuinely varies by zoom), so a display-zoom change makes the OLD zoom's
        // entries simply unwanted (not in _lastWantedBlocks any more) rather than valid-but-
        // wrong-density data. Known, accepted limitation: entries for a zoom the user has since
        // left are never actively pruned from this in-memory dictionary (only PoiGridCache's own
        // on-disk copy is LRU-capped) - each entry is a small List<PoiPlacement>, so this is slow
        // unbounded growth over a very long session rather than an acute problem; revisit only if
        // that's ever actually measured to matter.
        private readonly Dictionary<string, List<PoiPlacement>> _blockData = new Dictionary<string, List<PoiPlacement>>();
        private readonly HashSet<string> _pendingBlocks = new HashSet<string>();
        private HashSet<string> _lastWantedBlocks = new HashSet<string>();

        private struct QueuedBlock { public int BlockX, BlockY, RequestZoom; public string Key; }
        private readonly List<QueuedBlock> _blockQueue = new List<QueuedBlock>();
        private int _activeBlockFetches;

        // Currently on-screen icon elements, keyed by POI id (assumed unique within the dataset -
        // PoiMarker.Id, per MapRender.Poi.PoiMarker's own doc comment).
        private readonly Dictionary<long, Image> _activeIcons = new Dictionary<long, Image>();

        // Each active icon's arbitrated MAP-SPACE position (already includes any same-mark
        // spiral offset) plus its source PoiPlacement - RepositionActiveIcons reads this every
        // frame to derive screen position; ResolveIconImage/ApplyIconToWaitingElements read it to
        // find which active elements want a just-finished icon fetch.
        private readonly Dictionary<long, Tuple<PoiPlacement, double, double>> _acceptedPlacements =
            new Dictionary<long, Tuple<PoiPlacement, double, double>>();

        /// <summary>One placement's decoded linestring geometry ("Trasa metra A/B/C" and friends
        /// - see PoiPlacement.LineParts's own doc comment), reprojected fresh every OnViewChanged
        /// exactly like RouteModule.RouteSegment does (MapPx/MapPy are a reused per-part scratch
        /// buffer, not reallocated per frame). One ActiveLine per geometry PART, so a
        /// placement with N parts owns N of these.</summary>
        private sealed class ActiveLine
        {
            public List<GeoPoint> Geometry;
            public double[] MapPx;
            public double[] MapPy;
            public Polyline Visual;

            /// <summary>A second, wider Polyline drawn BEHIND Visual using the same geometry -
            /// the light outline/casing real mapy.cz draws under every linestring POI (its own
            /// "outlineColor"/"outlineWidth"/"outlineOpacity" style fields). Null when the style
            /// carries no usable outline width. RedrawLinePart computes the screen points once and
            /// copies them into a SEPARATE PointCollection per Polyline - WinRT XAML detaches a
            /// PointCollection from whichever element it was previously assigned to the moment a
            /// second element claims it, so the two visuals can't share one instance.</summary>
            public Polyline OutlineVisual;
        }

        // placement id -> its line-part visuals. A placement never has entries in BOTH this and
        // _activeIcons being meaningful at once in practice (a linestring POI's own typeId
        // resolves no icon in every sample seen), but nothing here assumes that - the icon Image
        // is still created for every placement exactly as before, this is purely additive.
        private readonly Dictionary<long, List<ActiveLine>> _activeLines = new Dictionary<long, List<ActiveLine>>();

        /// <summary>Set true while a route is planned/drawn (RouteModule's own RoutePlanChanged/
        /// RoutePlanAdopted/RoutePlanCleared - see Initialize's subscriptions). Real captured data
        /// shows this module's own linestring POIs (Prague's metro-line overlay) use almost the
        /// EXACT SAME hex colours RouteModule already picked for its metro segments (both read
        /// off the real PID line colours) - explicit user request: dim/desaturate the POI line
        /// while a route is showing so the route's own, undimmed line stays the one that reads as
        /// "your path" instead of the two competing for the same pixels.</summary>
        private bool _dimLines;

        /// <summary>Multiplies a linestring POI's own "opacity" style value while _dimLines is
        /// set, on top of the colour desaturation/darkening in DimColor - a plain, cheap knob, not
        /// derived from anything mapy.cz sends.</summary>
        private const double DimOpacityFactor = 0.55;

        public object CreateLayerVisual()
        {
            // IsHitTestVisible=false - same choice LabelModule's own canvases make. Tapping a POI
            // is handled by PoiHitTester's geometric test at tap time (PHONE-POI-PLAN Stage 4),
            // not XAML's own per-element hit-testing - avoids wiring/unwiring an event handler
            // per Image as elements churn, and matches the desktop version's own mechanism.
            _canvas = new Canvas { IsHitTestVisible = false };
            return _canvas;
        }

        public void Initialize(IModuleContext context)
        {
            _context = context;
            _imageDecoder = new RTImageDecoder();
            EnsureCatalogRequested();

            // Modules never reference each other directly (see class doc comment on _dimLines) -
            // subscribing to RouteModule's OWN lifecycle messages is the "ask/act" pattern every
            // other cross-module signal in this app already uses. RoutePlanFailed is deliberately
            // NOT subscribed here - it fires on a failed re-plan attempt that may leave an EARLIER
            // plan still drawn (or not), so it carries no reliable "is a route showing" signal of
            // its own; RoutePlanChanged/RoutePlanAdopted/RoutePlanCleared already cover every case
            // that actually changes what's on screen.
            _context.Bus.Subscribe<RoutePlanChanged>(msg => SetLineDim(true));
            _context.Bus.Subscribe<RoutePlanAdopted>(msg => SetLineDim(true));
            _context.Bus.Subscribe<RoutePlanCleared>(msg => SetLineDim(false));
        }

        public void OnViewChanged(MapViewState view)
        {
            if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;

            using (PerfCounters.Time("Poi/OnViewChanged", onUiThread: true))
            {
                _latestView = view;
                EnsureCatalogRequested();
                RecomputeGrid(view);
                RepositionActiveIcons(view);
                RepositionActiveLines(view);
            }
        }

        /// <summary>Startup-once (per PoiIconCatalog's own doc comment: "a startup-once,
        /// rarely-changing table") - checks the long-lived disk cache first, only reaches the
        /// network on a genuine miss or an unusable cached catalog (TypeCount==0, per that
        /// class's own contract). Re-armed on failure (HANDOFF invariant #1: background work must
        /// reset its own state on failure, not get stuck) so the next OnViewChanged call retries
        /// rather than leaving this module permanently icon-less for the rest of the session.</summary>
        private void EnsureCatalogRequested()
        {
            if (_catalogRequested || _catalog != null) return;
            _catalogRequested = true;

            _context.Background.Run("Poi catalog fetch",
                () =>
                {
                    PoiIconCatalog catalog = null;
                    byte[] cached = PoiIconCache.TryLoadCatalogBytes();
                    if (cached != null)
                    {
                        try { catalog = PoiIconCatalog.Parse(cached); }
                        catch { catalog = null; }
                    }

                    if (catalog == null || catalog.TypeCount == 0)
                    {
                        byte[] resp = MapyHttpClient.PostFrpc(PoiAggProtocol.DefaultEndpoint, PoiIconCatalog.BuildRequest());
                        if (resp != null)
                        {
                            try
                            {
                                var fetched = PoiIconCatalog.Parse(resp);
                                if (fetched.TypeCount > 0)
                                {
                                    catalog = fetched;
                                    PoiIconCache.SaveCatalogBytes(resp);
                                }
                            }
                            catch { /* leave catalog null - graceful miss */ }
                        }
                    }

                    _context.Ui.RunOnUiThread(() =>
                    {
                        if (catalog != null)
                        {
                            _catalog = catalog;
                            PerfCounters.Increment("Poi.CatalogLoaded");

                            // Same class of bug as RebuildPlacements' own completion (see that
                            // call site's doc comment): the catalog fetch and a block's POI-data
                            // fetch are two independent async requests, so whichever finishes
                            // FIRST determines what ResolveIconImage saw. If block data (and
                            // therefore RebuildPlacements -> ResolveIconImage) landed before the
                            // catalog did, every Image element created in that window got no icon
                            // at all (ResolveIconImage's own catalog==null early-return) and was
                            // never revisited - re-resolving every currently active icon here
                            // catches that up the moment the catalog actually arrives, instead of
                            // leaving them blank until the next unrelated rebuild happens to
                            // recreate them (which never happens for an element that already
                            // exists in _activeIcons).
                            foreach (var stored in _acceptedPlacements.Values)
                            {
                                Image img;
                                if (_activeIcons.TryGetValue(stored.Item1.Id, out img)) ResolveIconImage(stored.Item1.TypeId, img);
                            }
                        }
                        else
                        {
                            PerfCounters.Increment("Poi.CatalogFailed");
                            _catalogRequested = false; // retry next OnViewChanged
                        }
                    });
                },
                ex =>
                {
                    _context.Ui.RunOnUiThread(() =>
                    {
                        _catalogRequested = false;
                        _context.Log.Error(Id, "Poi catalog fetch failed", ex);
                    });
                });
        }

        /// <summary>Converts the current viewport+overscan into a lon/lat area (BoundingBox.
        /// FromCenter - the exact, real-capture-verified projection RendererModule's own tile math
        /// doesn't need but this DOES, since /poiagg speaks lon/lat, not tile x/y), then walks
        /// which 4x4-tile-aligned blocks that area touches, queuing a fetch for any not already
        /// cached/pending. Runs on every OnViewChanged with no debounce, same as
        /// HillshadeModule.RecomputeGrid - the active set here is similarly small (block count,
        /// not raw POI count) so the walk itself is cheap.
        ///
        /// Blocks are addressed at the LIVE DISPLAY ZOOM (view.Zoom), not a fixed grid zoom - an
        /// earlier version of this method used one constant PoiGridZoom for both block
        /// partitioning AND the "zoom" field sent to /poiagg, which meant every request always
        /// asked for the SAME density of POIs no matter what zoom the user was actually viewing
        /// at (PoiLookupOptions.ZoomCorrection's own doc comment shows real captured density
        /// varying a lot by zoom: 13 markers at zoom 16 vs 34 at zoom 17, for the identical
        /// area) - a real, reported bug: POIs that only exist in the denser zoom-17 answer never
        /// got fetched at all after zooming in from 16, since the grid never re-asked at the new
        /// zoom. PoiGridCache's key already includes zoom as its own component, so using
        /// view.Zoom here means a display-zoom change naturally invalidates the old zoom's block
        /// keys (they just stop being in _lastWantedBlocks, exactly like a vector-tile zoom
        /// change - see RendererModule.OnViewChangedCore's own "z != _currentZoom" branch for the
        /// same blunt-invalidation-via-wanted-set pattern) with no separate ClearAll needed.</summary>
        private void RecomputeGrid(MapViewState view)
        {
            int requestZoom = view.Zoom;

            double lon, lat;
            LonLatFromNormalized(view.CenterX, view.CenterY, out lon, out lat);

            double rotationRadians = view.RotationDegrees * Math.PI / 180.0;
            double absCos = Math.Abs(Math.Cos(rotationRadians));
            double absSin = Math.Abs(Math.Sin(rotationRadians));
            double bboxW = view.ViewportWidth * absCos + view.ViewportHeight * absSin;
            double bboxH = view.ViewportWidth * absSin + view.ViewportHeight * absCos;
            double overscanPx = Math.Min(view.ViewportWidth, view.ViewportHeight) * OverscanFraction;

            var bbox = BoundingBox.FromCenter(lon, lat, requestZoom, bboxW + 2 * overscanPx, bboxH + 2 * overscanPx);

            double gx0, gy0, gx1, gy1;
            PoiAggProtocol.ToGlobalPixels(bbox.MinLon, bbox.MaxLat, requestZoom, MapViewTransform.TileSize, out gx0, out gy0); // top-left
            PoiAggProtocol.ToGlobalPixels(bbox.MaxLon, bbox.MinLat, requestZoom, MapViewTransform.TileSize, out gx1, out gy1); // bottom-right

            int minTileX = (int)Math.Floor(gx0 / MapViewTransform.TileSize);
            int minTileY = (int)Math.Floor(gy0 / MapViewTransform.TileSize);
            int maxTileX = (int)Math.Floor(gx1 / MapViewTransform.TileSize);
            int maxTileY = (int)Math.Floor(gy1 / MapViewTransform.TileSize);

            int minBlockX = minTileX >> 2, maxBlockX = maxTileX >> 2;
            int minBlockY = minTileY >> 2, maxBlockY = maxTileY >> 2;

            var wanted = new HashSet<string>();
            for (int bx = minBlockX; bx <= maxBlockX; bx++)
            {
                for (int by = minBlockY; by <= maxBlockY; by++)
                {
                    string key = PoiGridCache.Key(requestZoom, bx, by);
                    wanted.Add(key);

                    if (_blockData.ContainsKey(key) || _pendingBlocks.Contains(key)) continue;
                    EnqueueBlockFetch(bx, by, requestZoom, key);
                }
            }

            _lastWantedBlocks = wanted;
            bool zoomChanged = view.Zoom != _currentDisplayZoom;
            _currentDisplayZoom = view.Zoom;

            // Rebuild whenever the wanted set or the display zoom changed - a zoom change moves
            // every lon/lat -> map-pixel position (LonLatToMapPixel below depends on view.Zoom),
            // so even already-cached block data needs re-arbitrating at the new zoom.
            RebuildPlacements(view, zoomChanged);
        }

        private void EnqueueBlockFetch(int blockX, int blockY, int requestZoom, string key)
        {
            _pendingBlocks.Add(key);
            _blockQueue.Add(new QueuedBlock { BlockX = blockX, BlockY = blockY, RequestZoom = requestZoom, Key = key });
            PumpBlockQueue();
        }

        private void PumpBlockQueue()
        {
            while (_activeBlockFetches < MaxConcurrentPoiFetches && _blockQueue.Count > 0)
            {
                var q = _blockQueue[0];
                _blockQueue.RemoveAt(0);
                _activeBlockFetches++;
                StartBlockFetch(q.BlockX, q.BlockY, q.RequestZoom, q.Key);
            }
        }

        private void StartBlockFetch(int blockX, int blockY, int requestZoom, string key)
        {
            _context.Background.Run("Poi block fetch " + key,
                () =>
                {
                    byte[] respBytes = PoiGridCache.TryLoad(key);
                    bool fromCache = respBytes != null;

                    if (respBytes == null)
                    {
                        double gx0 = blockX * (double)(BlockTiles * MapViewTransform.TileSize);
                        double gy0 = blockY * (double)(BlockTiles * MapViewTransform.TileSize);
                        double gx1 = gx0 + BlockTiles * MapViewTransform.TileSize;
                        double gy1 = gy0 + BlockTiles * MapViewTransform.TileSize;

                        double lon0, lat0, lon1, lat1;
                        PoiAggProtocol.FromGlobalPixels(gx0, gy0, requestZoom, MapViewTransform.TileSize, out lon0, out lat0); // top-left -> maxLat
                        PoiAggProtocol.FromGlobalPixels(gx1, gy1, requestZoom, MapViewTransform.TileSize, out lon1, out lat1); // bottom-right -> minLat

                        var blockBbox = new BoundingBox(lon0, lat1, lon1, lat0);
                        byte[] req = PoiAggProtocol.BuildLookupBox(blockBbox, requestZoom, new PoiLookupOptions { MapsetId = MapyCzWpClientRT.Core.MapStyleSettings.Current.PoiMapsetId });
                        respBytes = MapyHttpClient.PostFrpc(PoiAggProtocol.DefaultEndpoint, req);
                        if (respBytes != null) PoiGridCache.Save(key, respBytes);
                    }

                    List<PoiPlacement> placements = null;
                    if (respBytes != null)
                    {
                        try
                        {
                            var result = PoiAggProtocol.ParseLookupResponse(respBytes);
                            placements = new List<PoiPlacement>(result.Markers.Count);
                            foreach (var m in result.Markers)
                            {
                                var placement = new PoiPlacement
                                {
                                    Lat = m.Lat,
                                    Lon = m.Lon,
                                    TypeId = m.TypeId,
                                    Id = m.Id,
                                    Title = m.Title,
                                    // PHONE-POI-PLAN "place page" follow-on - carried through so
                                    // a later detail/photos/reviews fetch can build the exact
                                    // request those need (see PoiPlacement.Source's own doc
                                    // comment); this is the ONLY place that value is available.
                                    Source = m.Source,
                                    // GlobalX/GlobalY deliberately left 0 here - always recomputed
                                    // fresh from Lat/Lon at the CURRENT display zoom in
                                    // RebuildPlacements, since the display zoom can change after
                                    // this block was fetched/cached (a stale precomputed value
                                    // would silently misplace every POI in this block after any
                                    // zoom change).
                                };

                                // Line-geometry POIs (Prague's metro-line overlay and, per the
                                // same "geom.type" field, presumably marked hiking/bike trails
                                // too - both share this one mechanism on the real site) - see
                                // PoiPlacement.LineParts's own doc comment. Decoding here (a
                                // background thread, same as the icon-fetch work below) keeps
                                // MapyGeometryCodec's per-character work off the UI thread; a
                                // malformed geometry string degrades to "no line for this POI",
                                // the same graceful-miss contract every other lookup here has.
                                if (m.Geometry != null && m.Geometry.Type == "linestring" && m.Geometry.Data.Count > 0)
                                {
                                    var parts = new List<List<GeoPoint>>(m.Geometry.Data.Count);
                                    foreach (var raw in m.Geometry.Data)
                                    {
                                        try
                                        {
                                            var pts = MapyGeometryCodec.Decode(raw);
                                            if (pts.Count >= 2) parts.Add(pts);
                                        }
                                        catch (FormatException) { /* graceful miss */ }
                                    }
                                    if (parts.Count > 0)
                                    {
                                        placement.LineParts = parts;
                                        placement.LineStyle = ParseLineStyle(m.Geometry.Style);
                                    }
                                }

                                placements.Add(placement);
                            }
                        }
                        catch { placements = null; }
                    }

                    _context.Ui.RunOnUiThread(() =>
                    {
                        _pendingBlocks.Remove(key);
                        _activeBlockFetches--;
                        PumpBlockQueue();

                        if (placements != null)
                        {
                            _blockData[key] = placements;
                            PerfCounters.Increment(fromCache ? "Poi.GridCacheHit" : "Poi.GridCacheMiss");
                            if (_lastWantedBlocks.Contains(key))
                            {
                                // RebuildPlacements only creates/reconciles Image ELEMENTS - it
                                // never sets Canvas.Left/Top itself (that's RepositionActiveIcons'
                                // own job, see its doc comment). OnViewChanged's own body always
                                // calls both in sequence, but THIS completion runs asynchronously,
                                // outside any OnViewChanged call - a block fetch typically finishes
                                // well after the view-changed event that queued it returned. Without
                                // this explicit follow-up call, a newly created icon sat at its
                                // XAML default position (effectively off/wrong on screen) until the
                                // next real pan/zoom/rotate happened to call RepositionActiveIcons
                                // for an unrelated reason - exactly the reported "icons only show up
                                // after I nudge the view by a pixel" bug, both on cold start (every
                                // block fetch is async) and after a zoom change (the new zoom's
                                // blocks are all cache/network misses, so their data always arrives
                                // after the zoom's own OnViewChanged call already returned).
                                RebuildPlacements(_latestView, false);
                                RepositionActiveIcons(_latestView);
                                // Same bug class this call site's own doc comment already warns
                                // about, for lines this time: a newly-created Polyline starts with
                                // NO Points at all until something projects its geometry - without
                                // this, a line placement that arrived from an async block fetch (as
                                // opposed to a real OnViewChanged) sat invisible until the next
                                // pan/zoom/rotate happened to call RepositionActiveLines anyway.
                                // Real on-device report: "on load/after zoom, [the metro line] only
                                // appears after I pan a little".
                                RepositionActiveLines(_latestView);
                            }
                        }
                        else
                        {
                            PerfCounters.Increment("Poi.BlockFetchFailed");
                        }
                    });
                },
                ex =>
                {
                    _context.Ui.RunOnUiThread(() =>
                    {
                        _pendingBlocks.Remove(key);
                        _activeBlockFetches--;
                        PumpBlockQueue();
                        _context.Log.Error(Id, "Poi block fetch failed for " + key, ex);
                    });
                });
        }

        /// <summary>Gathers every marker from currently-WANTED blocks and applies same-mark
        /// spiral spreading (MapRender.Poi.SameMarkSpiral, reused as-is) for exact-duplicate
        /// positions. Reconciles the result against _activeIcons (create/update/remove Image
        /// elements) - positions themselves are set by RepositionActiveIcons, not here, so a
        /// rebuild never needs to duplicate that math.
        ///
        /// Deliberately does NOT suppress/skip nearby-but-distinct POIs any more - an earlier
        /// version of this method dropped a candidate outright if it fell within IconSizePx of an
        /// already-placed icon (a "simple density control", see this method's own git history).
        /// Real device testing showed two real problems with that: (1) at normal POI density it
        /// suppressed far more icons than intended - "some icons missing" was a design bug, not
        /// user error, and (2) a suppressed candidate was never added to _acceptedPlacements at
        /// all, so it was not just invisible but UNREACHABLE by tap - the exact anti-pattern
        /// PoiHitTester's own doc comment warns against ("a hidden POI that cannot be tapped is
        /// simply unreachable"). PoiHitTester already returns every hit in a crowded spot,
        /// nearest first, specifically so a chooser can disambiguate - suppressing candidates
        /// before they ever reach that mechanism defeated the whole point of it. Visually
        /// overlapping icons in a dense area is an accepted, ordinary map look; being unable to
        /// reach a POI by tapping is not.</summary>
        private void RebuildPlacements(MapViewState view, bool forceEvenIfSameWanted)
        {
            double tileSize = MapViewTransform.TileSize * (view.TileRenderScale > 0 ? view.TileRenderScale : 1.0);
            double mapSize = tileSize * Math.Pow(2, view.Zoom);

            var candidates = new List<PoiPlacement>();
            var mapX = new List<double>();
            var mapY = new List<double>();
            foreach (var key in _lastWantedBlocks)
            {
                List<PoiPlacement> list;
                if (!_blockData.TryGetValue(key, out list)) continue;
                foreach (var p in list)
                {
                    double mx, my;
                    LonLatToMapPixel(p.Lon, p.Lat, mapSize, out mx, out my);
                    candidates.Add(p);
                    mapX.Add(mx);
                    mapY.Add(my);
                }
            }

            // Same-mark grouping - exact (rounded) duplicate position.
            var groups = new Dictionary<string, List<int>>();
            for (int i = 0; i < candidates.Count; i++)
            {
                string posKey = Math.Round(mapX[i]) + "_" + Math.Round(mapY[i]);
                List<int> g;
                if (!groups.TryGetValue(posKey, out g)) groups[posKey] = g = new List<int>();
                g.Add(i);
            }
            var adjX = new double[candidates.Count];
            var adjY = new double[candidates.Count];
            foreach (var g in groups.Values)
            {
                g.Sort((a, b) => candidates[a].Id.CompareTo(candidates[b].Id)); // stable, deterministic order within a group
                for (int order = 0; order < g.Count; order++)
                {
                    int idx = g[order];
                    float ox, oy;
                    SameMarkSpiral.GetOffset(order, out ox, out oy);
                    adjX[idx] = mapX[idx] + ox * SameMarkSpiralStepPx;
                    adjY[idx] = mapY[idx] + oy * SameMarkSpiralStepPx;
                }
            }

            var acceptedIds = new HashSet<long>();
            for (int i = 0; i < candidates.Count; i++)
            {
                var placement = candidates[i];
                acceptedIds.Add(placement.Id);
                _acceptedPlacements[placement.Id] = Tuple.Create(placement, adjX[i], adjY[i]);

                Image img;
                if (!_activeIcons.TryGetValue(placement.Id, out img))
                {
                    img = new Image { Width = IconSizePx, Height = IconSizePx, Stretch = Stretch.Uniform };
                    // Explicit ZIndex, not add-order - a linestring POI's own icon (if its typeId
                    // ever resolves one) and every ordinary point icon must stay above any line
                    // drawn under it regardless of which element churned in more recently.
                    Canvas.SetZIndex(img, 10);
                    _canvas.Children.Add(img);
                    _activeIcons[placement.Id] = img;
                    ResolveIconImage(placement.TypeId, img);
                }

                if (placement.LineParts != null && !_activeLines.ContainsKey(placement.Id))
                {
                    bool wantsOutline = placement.LineStyle.HasValue && placement.LineStyle.Value.OutlineWidth > 0;
                    var lines = new List<ActiveLine>(placement.LineParts.Count);
                    foreach (var part in placement.LineParts)
                    {
                        Polyline outlineVisual = null;
                        if (wantsOutline)
                        {
                            // Added to the canvas FIRST (and given the lower ZIndex below) so it
                            // paints underneath the main stroke - the casing/outline look real
                            // mapy.cz uses on this same overlay.
                            outlineVisual = new Polyline
                            {
                                StrokeLineJoin = PenLineJoin.Round,
                                StrokeStartLineCap = PenLineCap.Round,
                                StrokeEndLineCap = PenLineCap.Round,
                                IsHitTestVisible = false,
                            };
                            Canvas.SetZIndex(outlineVisual, -1);
                            _canvas.Children.Add(outlineVisual);
                        }

                        var visual = new Polyline
                        {
                            StrokeLineJoin = PenLineJoin.Round,
                            StrokeStartLineCap = PenLineCap.Round,
                            StrokeEndLineCap = PenLineCap.Round,
                            IsHitTestVisible = false,
                        };
                        Canvas.SetZIndex(visual, 0);
                        _canvas.Children.Add(visual);
                        lines.Add(new ActiveLine
                        {
                            Geometry = part,
                            MapPx = new double[part.Count],
                            MapPy = new double[part.Count],
                            Visual = visual,
                            OutlineVisual = outlineVisual,
                        });
                    }
                    _activeLines[placement.Id] = lines;
                    ApplyLineStyle(placement, lines);
                }
            }

            foreach (var oldId in _activeIcons.Keys.Except(acceptedIds).ToList())
            {
                _canvas.Children.Remove(_activeIcons[oldId]);
                _activeIcons.Remove(oldId);
                _acceptedPlacements.Remove(oldId);
            }

            foreach (var oldId in _activeLines.Keys.Except(acceptedIds).ToList())
            {
                foreach (var line in _activeLines[oldId])
                {
                    _canvas.Children.Remove(line.Visual);
                    if (line.OutlineVisual != null) _canvas.Children.Remove(line.OutlineVisual);
                }
                _activeLines.Remove(oldId);
            }
        }

        /// <summary>Re-styles every already-active line in place (colour/opacity only - geometry
        /// is untouched) when a route starts/stops being drawn. No full RebuildPlacements needed;
        /// this is the only thing SetLineDim ever needs to change.</summary>
        private void SetLineDim(bool dim)
        {
            if (_dimLines == dim) return;
            _dimLines = dim;

            foreach (var kv in _activeLines)
            {
                Tuple<PoiPlacement, double, double> stored;
                if (_acceptedPlacements.TryGetValue(kv.Key, out stored)) ApplyLineStyle(stored.Item1, kv.Value);
            }
        }

        /// <summary>Sets Stroke/StrokeThickness/Opacity on every part of one placement's line from
        /// its own PoiLineStyle, applying DimColor/DimOpacityFactor when a route is showing (see
        /// _dimLines's own doc comment) - called both when a line's visuals are first created and
        /// whenever SetLineDim flips.</summary>
        private void ApplyLineStyle(PoiPlacement placement, List<ActiveLine> lines)
        {
            PoiLineStyle style = placement.LineStyle.Value;
            Color color = ParseHexColor(style.Color);
            if (_dimLines) color = DimColor(color);
            var brush = new SolidColorBrush(color);
            double opacity = _dimLines ? style.Opacity * DimOpacityFactor : style.Opacity;
            double width = style.Width > 0 ? style.Width : 4.0;

            // The outline/casing is a WIDER stroke of the same geometry drawn behind the main
            // one, real mapy.cz's own "outlineWidth" describing how far it extends past the main
            // stroke on EACH side (so total thickness is width + 2*outlineWidth, not outlineWidth
            // itself) - same convention as a typical route-casing line.
            Color outlineColor = ParseHexColor(style.OutlineColor);
            if (_dimLines) outlineColor = DimColor(outlineColor);
            var outlineBrush = new SolidColorBrush(outlineColor);
            double outlineOpacity = _dimLines ? style.OutlineOpacity * DimOpacityFactor : style.OutlineOpacity;
            double outlineThickness = width + 2.0 * style.OutlineWidth;

            foreach (var line in lines)
            {
                line.Visual.Stroke = brush;
                line.Visual.StrokeThickness = width;
                line.Visual.Opacity = opacity;

                if (line.OutlineVisual != null)
                {
                    line.OutlineVisual.Stroke = outlineBrush;
                    line.OutlineVisual.StrokeThickness = outlineThickness;
                    line.OutlineVisual.Opacity = outlineOpacity;
                }
            }
        }

        /// <summary>The one O(n) per-frame scan for every active line part, mirroring
        /// RouteModule.RedrawSegment's own MapPx/MapPy scratch-buffer pattern (reused arrays, no
        /// per-frame allocation beyond the PointCollection XAML itself requires). No RDP
        /// importance filtering (unlike RouteModule) - real captures so far are a handful of lines
        /// a few hundred points long each, comfortably below where that would start to matter;
        /// revisit if a real device run with a dense trail network shows otherwise.</summary>
        private void RepositionActiveLines(MapViewState view)
        {
            if (_activeLines.Count == 0) return;

            double mapSize = MapProjection.MapSize(view);
            double centerPx = view.CenterX * mapSize, centerPy = view.CenterY * mapSize;
            double radius = 0.5 * Math.Sqrt(view.ViewportWidth * view.ViewportWidth + view.ViewportHeight * view.ViewportHeight);
            double radiusSq = radius * radius;

            foreach (var lines in _activeLines.Values)
                foreach (var line in lines)
                    RedrawLinePart(line, view, centerPx, centerPy, radiusSq);
        }

        private void RedrawLinePart(ActiveLine line, MapViewState view, double centerPx, double centerPy, double radiusSq)
        {
            int n = line.Geometry.Count;
            bool anyInside = false;
            for (int i = 0; i < n; i++)
            {
                double mx, my;
                MapProjection.LatLonToMapPixels(view, line.Geometry[i].Lat, line.Geometry[i].Lon, out mx, out my);
                line.MapPx[i] = mx; line.MapPy[i] = my;
                double dx = mx - centerPx, dy = my - centerPy;
                if (dx * dx + dy * dy <= radiusSq) anyInside = true;
            }

            if (!anyInside)
            {
                line.Visual.Points = new PointCollection();
                if (line.OutlineVisual != null) line.OutlineVisual.Points = new PointCollection();
                return;
            }

            var points = new PointCollection();
            for (int i = 0; i < n; i++)
            {
                double sx, sy;
                MapProjection.MapToScreen(view, line.MapPx[i], line.MapPy[i], out sx, out sy);
                points.Add(new Point(sx, sy));
            }
            line.Visual.Points = points;

            // A SEPARATE PointCollection, not the same instance reused on both Polylines - a
            // PointCollection is owned by whichever DependencyObject it's assigned to in WinRT
            // XAML (assigning the same instance to a second element silently detaches it from the
            // first), so the outline needs its own copy of the identical points.
            if (line.OutlineVisual != null)
            {
                var outlinePoints = new PointCollection();
                foreach (Point p in points) outlinePoints.Add(p);
                line.OutlineVisual.Points = outlinePoints;
            }
        }

        /// <summary>Leniently pulls a linestring POI's style dict into PoiLineStyle - values may
        /// arrive as a string, a boxed double, or a boxed long (see [[frpc-field-types-must-be-
        /// checked]]); Convert.ToDouble/ToString handle all three. Falls back to a plain visible
        /// default rather than throwing on an unexpected/missing field, same graceful-miss
        /// contract as ResolveIconImage's own catalog lookup.</summary>
        private static PoiLineStyle ParseLineStyle(IDictionary<string, object> style)
        {
            return new PoiLineStyle
            {
                Color = GetStyleString(style, "color", "#3388FF"),
                Width = GetStyleDouble(style, "width", 4.0),
                Opacity = GetStyleDouble(style, "opacity", 0.8),
                OutlineColor = GetStyleString(style, "outlineColor", "#FFFFFF"),
                OutlineWidth = GetStyleDouble(style, "outlineWidth", 0.0),
                OutlineOpacity = GetStyleDouble(style, "outlineOpacity", 0.0),
            };
        }

        private static string GetStyleString(IDictionary<string, object> style, string key, string fallback)
        {
            object v;
            if (style != null && style.TryGetValue(key, out v) && v != null)
            {
                string s = v as string;
                if (!string.IsNullOrEmpty(s)) return s;
            }
            return fallback;
        }

        private static double GetStyleDouble(IDictionary<string, object> style, string key, double fallback)
        {
            object v;
            if (style != null && style.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
                catch (Exception) { /* fall through to default */ }
            }
            return fallback;
        }

        private static Color ParseHexColor(string hex)
        {
            if (string.IsNullOrEmpty(hex) || hex.Length != 7 || hex[0] != '#') return Colors.Gray;
            try
            {
                byte r = Convert.ToByte(hex.Substring(1, 2), 16);
                byte g = Convert.ToByte(hex.Substring(3, 2), 16);
                byte b = Convert.ToByte(hex.Substring(5, 2), 16);
                return Color.FromArgb(0xFF, r, g, b);
            }
            catch (FormatException) { return Colors.Gray; }
        }

        /// <summary>Desaturates + darkens a POI line colour so it stops competing with
        /// RouteModule's own line - explicit user request, since real Prague metro POI colours and
        /// RouteModule's metro-segment colours are both sourced from the same real PID line
        /// colours and land within a few hex digits of each other. Blends each channel 35% toward
        /// its own perceptual-luminance gray (desaturate) then scales by 0.8 (darken) - deliberately
        /// mild, not a near-greyscale wash (2026-09-11, on-device report: "keep a little bit of
        /// colour, just [enough] that it's recognizable" - the line's own colour is still how you
        /// tell which metro line it is, only muted enough that RouteModule's own undimmed line
        /// unambiguously reads as "the route"). A plain, cheap approximation, not true HSL
        /// desaturation.</summary>
        private static Color DimColor(Color c)
        {
            const double towardGray = 0.35;
            const double darkenFactor = 0.8;
            double gray = c.R * 0.299 + c.G * 0.587 + c.B * 0.114;
            return Color.FromArgb(c.A,
                ScaleChannel(c.R, gray, towardGray, darkenFactor),
                ScaleChannel(c.G, gray, towardGray, darkenFactor),
                ScaleChannel(c.B, gray, towardGray, darkenFactor));
        }

        private static byte ScaleChannel(byte channel, double gray, double towardGray, double darkenFactor)
        {
            double blended = channel + (gray - channel) * towardGray;
            double darkened = blended * darkenFactor;
            return (byte)Math.Max(0, Math.Min(255, Math.Round(darkened)));
        }

        /// <summary>Cheap, O(active icon count) per-frame reposition - the "upright" half of this
        /// module's design (see class doc comment): every icon's stored MAP-SPACE position is
        /// re-projected to screen space fresh every call via the same RotateAroundViewportCenter
        /// formula LabelModule's point labels already use, so the icon sprite itself never
        /// rotates while its on-screen position correctly tracks the (possibly rotated) map. No
        /// XAML element churn here - only Canvas.Left/Top property sets.</summary>
        private void RepositionActiveIcons(MapViewState view)
        {
            double halfIcon = IconSizePx / 2.0;
            foreach (var kv in _activeIcons)
            {
                Tuple<PoiPlacement, double, double> stored;
                if (!_acceptedPlacements.TryGetValue(kv.Key, out stored)) continue;

                double screenX, screenY;
                MapToScreen(view, stored.Item2, stored.Item3, out screenX, out screenY);

                Canvas.SetLeft(kv.Value, screenX - halfIcon);
                Canvas.SetTop(kv.Value, screenY - halfIcon);
            }
        }

        /// <summary>Shared by RepositionActiveIcons (every frame) and TryHandleTap (only at tap
        /// time, per IMapTapTarget's own doc comment on why hit positions must be derived fresh
        /// rather than cached in screen space). The maths itself now lives in Map/MapProjection -
        /// it moved there unchanged once GpsMarkerModule became its third caller (LabelModule's
        /// point labels being the second, with their own copy of the same formula).</summary>
        private static void MapToScreen(MapViewState view, double mapX, double mapY, out double screenX, out double screenY)
        {
            MapProjection.MapToScreen(view, mapX, mapY, out screenX, out screenY);
        }

        // ----- IMapTapTarget -----

        /// <summary>50, per PHONE-APP-PLAN.md's own suggested ordering table (Interaction 100,
        /// Markers 60, PoiIcons 50, MapOverlay 40, base map 0).</summary>
        public int TapPriority => 50;

        /// <summary>Builds every active icon's CURRENT screen-space PoiHitTarget fresh, right
        /// here, from the map-space positions RebuildPlacements/RepositionActiveIcons already
        /// track - never a persisted screen-space list (HANDOFF invariant #4, see
        /// IMapTapTarget's own doc comment). Suppressed (arbitration-lost) POIs are NOT included
        /// yet - see class doc comment's own note on this being a simpler-than-desktop density
        /// control for now; a real device run showing suppressed POIs are frequently what users
        /// reach for is the trigger to carry PoiHitTarget.Drawn=false entries here too.</summary>
        public bool TryHandleTap(MapTapContext context)
        {
            if (_acceptedPlacements.Count == 0) return false;

            double halfIcon = IconSizePx / 2.0;
            var targets = new List<PoiHitTarget>(_acceptedPlacements.Count);
            foreach (var stored in _acceptedPlacements.Values)
            {
                double screenX, screenY;
                MapToScreen(context.View, stored.Item2, stored.Item3, out screenX, out screenY);
                targets.Add(new PoiHitTarget
                {
                    ScreenX = screenX,
                    ScreenY = screenY,
                    HalfSize = halfIcon,
                    Poi = stored.Item1,
                    Drawn = true,
                });
            }

            var hits = PoiHitTester.HitTest(targets, context.ScreenX, context.ScreenY, context.SlopPixels);
            if (hits.Count == 0) return false;

            PerfCounters.Increment("Poi.TapHits", hits.Count);

            // A single hit needs no disambiguation - go straight to the place page instead of
            // popping a one-item chooser the user would just have to tap again.
            if (hits.Count == 1)
            {
                RequestOpenPlace(hits[0].Poi);
            }
            else
            {
                ShowChooser(hits);
            }
            return true;
        }

        /// <summary>The only thing this module does with a resolved tap/choice - publishes the
        /// portable id+title (see OpenPlaceRequested's own doc comment for why nothing more
        /// platform-specific lives here) and lets MapView turn that into a real navigation.</summary>
        private void RequestOpenPlace(PoiPlacement poi)
        {
            _context.Bus.Publish(new OpenPlaceRequested { PoiId = poi.Id, Title = poi.Title, Source = poi.Source, Lat = poi.Lat, Lon = poi.Lon });
        }

        private Popup _chooserPopup;

        /// <summary>Minimal chooser - a translucent list of icon+title rows in a Popup centered
        /// on screen; picking one closes the popup and opens that POI's place page via
        /// RequestOpenPlace, same as the single-hit path in TryHandleTap.
        ///
        /// Centered on the SCREEN, not near the tap - an earlier version positioned this at the
        /// tapped icon's own screen position, which for a crowded spot near a screen edge put
        /// most of the popup off-screen (it grows down-right from its HorizontalOffset/
        /// VerticalOffset, with no on-screen-bounds clamping). Centering sidesteps that
        /// entirely - a chooser is a modal-feeling disambiguation step, not something that
        /// needs to visually anchor to the icon the way a tooltip would.</summary>
        private void ShowChooser(List<PoiHitTarget> hits)
        {
            var panel = new StackPanel { MinWidth = 220 };
            foreach (var hit in hits)
            {
                var poi = hit.Poi;

                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 10, 12, 10) };

                // Reuse the SAME bitmap the on-map marker already resolved (ResolveIconImage) -
                // by the time a POI is tappable it already has an active Image element with its
                // icon set (or still pending, in which case this row is simply icon-less, same
                // graceful-miss contract as the marker itself before its fetch lands).
                Image markerImg;
                var bitmap = _activeIcons.TryGetValue(poi.Id, out markerImg) ? markerImg.Source : null;
                if (bitmap != null)
                {
                    row.Children.Add(new Image { Source = bitmap, Width = 28, Height = 28, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 10, 0) });
                }

                row.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrEmpty(poi.Title) ? Platform.Loc.S("Common_Unnamed", "(bez nazvu)") : poi.Title,
                    Foreground = new SolidColorBrush(Colors.Black),
                    FontSize = 18,
                    VerticalAlignment = VerticalAlignment.Center,
                });

                row.Tapped += (s, e) =>
                {
                    e.Handled = true; // don't let this bubble to RootGrid_Tapped and re-open something
                    if (_chooserPopup != null) _chooserPopup.IsOpen = false;
                    RequestOpenPlace(poi);
                };
                panel.Children.Add(row);
            }

            var border = new Border
            {
                // Translucent white per explicit request, not the fully-opaque white this used
                // to be - lets a hint of the map show through behind the chooser.
                Background = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Colors.Gray),
                BorderThickness = new Thickness(1),
                Child = panel,
            };

            // Popup.HorizontalOffset/VerticalOffset are logical/DIP window coordinates (same
            // space Window.Current.Bounds reports - see PageHeaderBand.xaml.cs's own use of
            // Window.Current.Bounds for exactly this reason), NOT the raw-device-pixel screen
            // space every other coordinate in this module uses (MapToScreen/MapTapContext.
            // ScreenX). Measure the border first so its actual rendered size can be centered
            // rather than guessed - a Popup has no auto-centering of its own.
            border.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size desired = border.DesiredSize;
            Rect windowBounds = Window.Current.Bounds;

            if (_chooserPopup == null) _chooserPopup = new Popup();
            _chooserPopup.Child = border;
            _chooserPopup.HorizontalOffset = Math.Max(0, (windowBounds.Width - desired.Width) / 2.0);
            _chooserPopup.VerticalOffset = Math.Max(0, (windowBounds.Height - desired.Height) / 2.0);

            // Explicit request: tapping outside the chooser did nothing - the Popup had no full-
            // screen scrim of its own, so an outside tap fell straight through to whatever was
            // behind it (RootGrid_Tapped) with nothing listening to actually close this. WinRT's
            // own light-dismiss does exactly what's wanted here (tap/back outside -> closes) with
            // no extra scrim element or event wiring needed - it's the platform's built-in
            // behaviour for exactly this "modal popup, closeable by tapping away" shape.
            _chooserPopup.IsLightDismissEnabled = true;
            _chooserPopup.IsOpen = true;
        }

        /// <summary>Resolves typeId -&gt; icon bitmap: catalog lookup (typeId has no icon at all
        /// for some types, per PoiIconCatalog's own doc comment - a graceful no-op, not an
        /// error), then the shared in-memory/disk icon cache, then network as a last resort.
        /// Multiple Image elements can be waiting on the SAME icon id concurrently (many typeIds
        /// share one icon) - _iconRequestsInFlight dedupes the actual fetch, and
        /// ApplyIconToWaitingElements below applies the result to every currently-active element
        /// of that typeId once it lands, not just the one that triggered the fetch.</summary>
        private readonly HashSet<long> _iconFailed = new HashSet<long>();

        private void ResolveIconImage(long typeId, Image targetImage)
        {
            if (_catalog == null) return;
            PoiIconInfo info;
            if (!_catalog.TryGetIcon(typeId, out info)) return;

            WriteableBitmap existing;
            if (_iconImages.TryGetValue(info.Id, out existing))
            {
                targetImage.Source = existing;
                return;
            }

            if (_iconRequestsInFlight.Contains(info.Id)) return;
            if (_iconFailed.Contains(info.Id)) return;   // already failed this session: do not refetch/redecode on every rebuild
            _iconRequestsInFlight.Add(info.Id);
            long iconId = info.Id;

            _context.Background.Run("Poi icon fetch " + iconId,
                () =>
                {
                    byte[] pngBytes = PoiIconCache.TryLoadIcon(iconId, IconScale);
                    if (pngBytes == null)
                    {
                        pngBytes = MapyHttpClient.GetBytes(PoiIconCatalog.IconUrl(iconId, IconScale));
                        if (pngBytes != null) PoiIconCache.SaveIcon(iconId, IconScale, pngBytes);
                    }

                    SpriteImage decoded = pngBytes != null ? _imageDecoder.Decode(pngBytes) : null;

                    _context.Ui.RunOnUiThread(() =>
                    {
                        _iconRequestsInFlight.Remove(iconId);
                        if (decoded == null)
                        {
                            _iconFailed.Add(iconId);
                            PerfCounters.Increment("Poi.IconFetchFailed");
                            return;
                        }

                        // SpriteImage.Pixels is STRAIGHT (non-premultiplied) alpha, per that
                        // class's own doc comment - but WinRT's WriteableBitmap compositing
                        // expects PREMULTIPLIED BGRA (the exact same lesson already learned for
                        // hillshade - see HillshadeBaker.RenderToPixels's own doc comment). A
                        // straight-alpha copy here was the "beige background instead of
                        // transparent" bug: PNG encoders routinely leave a non-zero, non-
                        // meaningful RGB fill (a background/matte color) under fully- or
                        // partially-transparent pixels, and WITHOUT premultiplying, that fill
                        // color shows through at full strength instead of fading toward
                        // transparent along with alpha.
                        var wb = new WriteableBitmap(decoded.Width, decoded.Height);
                        using (var stream = wb.PixelBuffer.AsStream())
                        {
                            var bytes = new byte[decoded.Pixels.Length * 4];
                            for (int i = 0; i < decoded.Pixels.Length; i++)
                            {
                                int p = decoded.Pixels[i];
                                byte a = (byte)(p >> 24), r = (byte)(p >> 16), g = (byte)(p >> 8), b = (byte)p;
                                int o = i * 4;
                                bytes[o + 0] = (byte)(b * a / 255); // B
                                bytes[o + 1] = (byte)(g * a / 255); // G
                                bytes[o + 2] = (byte)(r * a / 255); // R
                                bytes[o + 3] = a;                   // A
                            }
                            stream.Write(bytes, 0, bytes.Length);
                        }
                        wb.Invalidate();

                        _iconImages[iconId] = wb;
                        PerfCounters.Increment("Poi.IconLoaded");
                        ApplyIconToWaitingElements(typeId, wb);
                    });
                },
                ex =>
                {
                    _context.Ui.RunOnUiThread(() =>
                    {
                        _iconRequestsInFlight.Remove(iconId);
                        _iconFailed.Add(iconId);
                        _context.Log.Error(Id, "Poi icon fetch failed for icon " + iconId, ex);
                    });
                });
        }

        private void ApplyIconToWaitingElements(long typeId, WriteableBitmap wb)
        {
            foreach (var kv in _acceptedPlacements)
            {
                if (kv.Value.Item1.TypeId != typeId) continue;
                Image img;
                if (_activeIcons.TryGetValue(kv.Key, out img)) img.Source = wb;
            }
        }

        /// <summary>Web Mercator lon/lat -&gt; map-pixel-space, in doubles throughout (unlike
        /// PoiAggProtocol.ToGlobalPixels, which takes an int tileSizePixels - not usable directly
        /// against this app's render-SCALED tile size, e.g. 384 for a 1.5x PHONE-TILE-SCALE-PLAN
        /// setting, without a lossy round-trip). Same formula, just double-typed.</summary>
        private static void LonLatToMapPixel(double lon, double lat, double mapSize, out double x, out double y)
        {
            x = (lon + 180.0) / 360.0 * mapSize;
            double sinLat = Math.Sin(lat * Math.PI / 180.0);
            y = (0.5 - Math.Log((1.0 + sinLat) / (1.0 - sinLat)) / (4.0 * Math.PI)) * mapSize;
        }

        /// <summary>MapViewState.CenterX/CenterY are already normalized (0..1) Web Mercator, per
        /// that struct's own doc comment - independent of any particular zoom, so mapSize=256 (a
        /// nominal zoom-0 tile) is just a convenient unit to run PoiAggProtocol.FromGlobalPixels
        /// through unchanged, not a meaningful "zoom" here.</summary>
        private static void LonLatFromNormalized(double centerX, double centerY, out double lon, out double lat)
        {
            PoiAggProtocol.FromGlobalPixels(centerX * MapViewTransform.TileSize, centerY * MapViewTransform.TileSize,
                0, MapViewTransform.TileSize, out lon, out lat);
        }
    }
}
