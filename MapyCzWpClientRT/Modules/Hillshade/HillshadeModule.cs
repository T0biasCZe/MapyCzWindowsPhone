using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using SharpDX;
using MapRender.D3D;
using MapRender.Perf;
using MapRender.Style;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Hillshade
{
    /// <summary>
    /// PHONE-HILLSHADE-PLAN.md (separate-overlay rewrite) Stage 3 - hillshade as its own
    /// IMapModule/IMapOverlay, entirely decoupled from RendererModule's vector tile lifecycle.
    /// Two things this buys over the original baked-into-every-vector-tile-pixel-buffer port
    /// (see RendererModule.cs's git history for that version):
    ///
    ///   1. One GPU shade pass per ELEVATION tile, not per display tile - at the phone's real
    ///      z16 data one terrain-v1 PNG covers a 2x2 grid of display tiles, so the old port
    ///      shaded the SAME source 4 separate times to produce 4 quarters of one continuous
    ///      image. This module shades it once (HillshadeBaker.ShadeElevationTile) and displays
    ///      the result stretched across its whole footprint, at reduced resolution (see
    ///      HillshadeBaker.PickOutputSizePx) - hillshade is low-frequency/soft shading, so the
    ///      softening from that stretch is not visually significant.
    ///   2. A rotation reshade can now only ever touch THIS module's own (much smaller) active-
    ///      tile set - RendererModule's vector tiles are structurally never touched by it any
    ///      more, which is what fixes the "sometimes all tiles disappear until rerendered"
    ///      bug: that bug's proximate trigger (MapView's accidental-zoom-on-rotate) is Stage 0's
    ///      fix, but reshading vector tile pixels at all was always incidental, unnecessary risk
    ///      once hillshade is a translucent overlay instead of baked-in pixels.
    ///
    /// Own Canvas + TransformGroup(Rotate, Translate) - a near copy of RendererModule.
    /// CreateLayerVisual's own setup, deliberately NOT shared (matches the existing
    /// one-canvas-per-module pattern every module already uses). Own, much smaller elevation-
    /// tile grid tracking - no two-tier render queue/concurrency cap the way RendererModule
    /// needs for dozens of vector tiles; a handful of elevation tiles at once is cheap enough
    /// to fire directly.
    /// </summary>
    public sealed class HillshadeModule : IMapModule, IMapOverlay
    {
        private const int BaseTileSize = MapViewTransform.TileSize;
        private double _tileRenderScale = 1.0;
        private int TileSize => (int)Math.Round(BaseTileSize * _tileRenderScale);

        /// <summary>Same overscan fraction as RendererModule's own OverscanFraction - not
        /// functionally required to match (this module's tiles are independent), but keeping it
        /// equal means hillshade coverage never runs out before the vector tiles it's shading
        /// do, panning-wise.</summary>
        private const double OverscanFraction = 0.5;

        public string Id => "Hillshade";
        public MapLayerBand Band => MapLayerBand.Terrain;

        private Canvas _canvas;
        private TranslateTransform _canvasTransform;
        private RotateTransform _canvasRotateTransform;

        private IModuleContext _context;
        private MapStyle _style;
        private RTTileStore _tileStore;
        private RTImageDecoder _imageDecoder;

        /// <summary>Read once on Initialize - HillshadeSettings' own "set once, forget"
        /// reasoning (see that class's doc comment). False means this module does no work at
        /// all beyond exposing an empty Canvas - no style load, no OnViewChanged work, zero
        /// cost when the user has hillshade turned off.</summary>
        private bool _enabled;

        private int _currentDisplayZoom = -1;

        // key = "{elevationTileZoom}_{ex}_{ey}" - deliberately NOT the display zoom, since one
        // elevation tile can (and does) outlive several different display zooms' worth of
        // shift/n/output-size as long as the SAME elevation source still covers the view; a
        // zoom change just changes which keys are wanted, handled the same as panning does.
        private readonly Dictionary<string, Image> _activeTiles = new Dictionary<string, Image>();
        private readonly HashSet<string> _pending = new HashSet<string>();

        /// <summary>Per-key (ex, ey, shift, outputSizePx) - shift/outputSizePx are derived from
        /// the DISPLAY zoom in effect when the tile was queued, and stay fixed for that tile's
        /// lifetime (a display zoom change invalidates the whole grid via ClearAll instead of
        /// trying to re-derive them). Kept so ReshadeActiveTilesForRotation can re-request a
        /// shade at the same resolution/position without re-deriving from the key string.</summary>
        private readonly Dictionary<string, Tuple<long, long, int, int>> _activeTileMeta =
            new Dictionary<string, Tuple<long, long, int, int>>();

        private HashSet<string> _lastWantedKeys = new HashSet<string>();

        private MapViewState _latestView;

        /// <summary>PHONE-HILLSHADE-PLAN.md Stage 4 - rotation snapped to the nearest of 16
        /// buckets (0, 22.5, 45, ..., 337.5 degrees). What's actually baked into every active
        /// tile's shading right now - distinct from the live view's RotationDegrees, which the
        /// canvas's own RotateTransform tracks continuously regardless (see RepositionCanvas) -
        /// a small rotation nudge that still rounds to the same bucket never touches this.</summary>
        private const double BucketSizeDegrees = 22.5;
        private double _currentRotationBucket;
        private bool _hasBakedOnce;
        private bool _reshadeInFlight;
        private DispatcherTimer _reshadeTimer;
        private const double ReshadeDebounceMs = 300;

        // See HillshadeReshadeStateChanged's own doc comment - tracks the last value actually
        // published so this only fires the bus message on a real edge, not on every one of the
        // (possibly many) call sites that touch _reshadeInFlight/_activeRenderCount.
        private bool _publishedHillshadeInFlight;

        /// <summary>Publishes HillshadeReshadeStateChanged iff the combined "is either kind of
        /// background GPU work active" state actually changed since the last publish - called
        /// from every call site that sets _reshadeInFlight or changes _activeRenderCount, since
        /// either one going true/false can flip the combined state.</summary>
        private void PublishHillshadeInFlightIfChanged()
        {
            bool inFlight = _reshadeInFlight || _activeRenderCount > 0;
            if (inFlight == _publishedHillshadeInFlight) return;
            _publishedHillshadeInFlight = inFlight;
            _context.Bus.Publish(new HillshadeReshadeStateChanged { InFlight = inFlight });
        }

        public object CreateLayerVisual()
        {
            _canvas = new Canvas();
            _canvasRotateTransform = new RotateTransform();
            _canvasTransform = new TranslateTransform();
            var group = new TransformGroup();
            group.Children.Add(_canvasRotateTransform);
            group.Children.Add(_canvasTransform);
            _canvas.RenderTransform = group;
            return _canvas;
        }

        public void Initialize(IModuleContext context)
        {
            _context = context;
            _enabled = HillshadeSettings.Load();
            if (!_enabled) return; // empty Canvas, no further work ever - see _enabled's doc comment

            _tileStore = new RTTileStore();
            _imageDecoder = new RTImageDecoder();
            try
            {
                byte[] styleBytes = _tileStore.GetStyleBytes();
                using (var ms = new MemoryStream(styleBytes))
                    _style = StyleReader.Load(ms);
                context.Log.Info(Id, "style loaded");
            }
            catch (Exception ex)
            {
                context.Log.Error(Id, "style load failed - hillshade disabled this session", ex);
                _enabled = false;
            }
        }

        public void OnViewChanged(MapViewState view)
        {
            if (!_enabled || _style == null || view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;

            using (PerfCounters.Time("Hillshade/OnViewChanged", onUiThread: true))
            {
                _latestView = view;
                _tileRenderScale = view.TileRenderScale > 0 ? view.TileRenderScale : 1.0;

                RepositionCanvas(view);

                double bucket = SnapRotation(view.RotationDegrees);
                if (bucket != _currentRotationBucket || !_hasBakedOnce)
                    ScheduleReshade();

                RecomputeGrid(view);
            }
        }

        /// <summary>O(1) regardless of active tile count - same technique as RendererModule.
        /// RepositionCanvas (one RenderTransform for the whole layer instead of per-tile
        /// repositioning). Run unconditionally on every OnViewChanged call - cheap, and keeps
        /// panning/rotating visually smooth exactly in step with the vector tiles underneath,
        /// which use the identical mapSize/centerPx/centerPy/RotationDegrees math.</summary>
        private void RepositionCanvas(MapViewState view)
        {
            double mapSize = TileSize * Math.Pow(2, view.Zoom);
            double centerPx = view.CenterX * mapSize;
            double centerPy = view.CenterY * mapSize;
            double startX = Math.Round(centerPx - view.ViewportWidth / 2);
            double startY = Math.Round(centerPy - view.ViewportHeight / 2);

            _canvasRotateTransform.Angle = view.RotationDegrees;
            _canvasRotateTransform.CenterX = centerPx;
            _canvasRotateTransform.CenterY = centerPy;

            _canvasTransform.X = -startX;
            _canvasTransform.Y = -startY;
        }

        /// <summary>Rounds any raw rotation angle to the nearest of 16 buckets - user's own
        /// explicit ask: "limited so that the hillshade rotation is locked to 22.5 degree
        /// increments... if it's rotated by just 10 degrees it won't rerender".</summary>
        private static double SnapRotation(double degrees)
        {
            double normalized = ((degrees % 360.0) + 360.0) % 360.0;
            double bucket = Math.Round(normalized / BucketSizeDegrees) * BucketSizeDegrees;
            if (bucket >= 360.0) bucket -= 360.0;
            return bucket;
        }

        /// <summary>Direct port of RendererModule's identically-named helpers (see their own
        /// doc comments for the full derivation) - screen-relative light: rotates the sun
        /// vector by the NEGATIVE of the map rotation so it appears fixed relative to the
        /// physical screen once this module's own canvas rotation is applied on top. Out params
        /// rather than a C#7 tuple return - this project's toolchain has no System.ValueTuple.</summary>
        private static void RotateScreenToMap(double dx, double dy, double mapDegrees, out double rx, out double ry)
        {
            double rad = -mapDegrees * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            rx = dx * cos - dy * sin;
            ry = dx * sin + dy * cos;
        }

        private static Vector3 GetEffectiveSunDirection(double rotationDegrees)
        {
            var s = HillshadeConstants.DefaultSunDirection;
            double x, y;
            RotateScreenToMap(s.X, s.Y, rotationDegrees, out x, out y);
            return new Vector3((float)x, (float)y, s.Z);
        }

        /// <summary>(Re)starts a debounce timer, same QuietDebounceMs-style shape as
        /// RendererModule.ScheduleHillshadeReshade - fires once rotation goes quiet, not on
        /// every ManipulationDelta during a live gesture.</summary>
        private void ScheduleReshade()
        {
            if (_reshadeTimer == null)
            {
                _reshadeTimer = new DispatcherTimer();
                _reshadeTimer.Tick += (s, e) =>
                {
                    _reshadeTimer.Stop();
                    ReshadeActiveTilesForRotation(SnapRotation(_latestView.RotationDegrees));
                };
            }
            _reshadeTimer.Stop();
            _reshadeTimer.Interval = TimeSpan.FromMilliseconds(ReshadeDebounceMs);
            _reshadeTimer.Start();
        }

        /// <summary>Re-runs the GPU shade pass for every currently-active elevation tile at the
        /// new rotation bucket's sun direction - direct port of RendererModule.
        /// ReshadeActiveTilesForRotation's debounce+re-entrancy-guard shape (see that method's
        /// doc comment for the exact "tiles disappearing and reappearing out of order" bug this
        /// guard fixes), now operating over this module's OWN elevation-tile set, so
        /// RendererModule's vector tiles are structurally never reachable from here at all.</summary>
        private void ReshadeActiveTilesForRotation(double bucket)
        {
            if (!_enabled) return;
            if (bucket == _currentRotationBucket && _hasBakedOnce) return;
            if (_reshadeInFlight) return; // completion callback re-checks and re-schedules itself

            // Real device perf logs showed Hillshade/Bake (total) ballooning to 10x+ its own
            // substeps' sum (avg 2470ms, max 9296ms against ~200ms of real GpuUpload+GpuDraw+
            // Readback+Decode work) - root cause: this reshade batch's own background task was
            // NOT gated by MaxConcurrentHillshadeRenders (PumpRenderQueue below), so a freshly-
            // queued tile bake (from panning/zooming) could run CONCURRENTLY with this whole
            // batch, both contending for HillshadeGpuHost.Gate and CPU time with everything
            // else (vector tile renders, label rebuilds) on a dual-core phone - each call's own
            // "Hillshade/Bake (total)" timer includes that lock-wait, which is what made the
            // number so much bigger than its own substeps. Deferring here (instead of starting
            // alongside an active fresh bake) and blocking PumpRenderQueue below while a reshade
            // is in flight makes hillshade's own GPU/CPU work ONE serialized stream regardless
            // of which code path triggered it, matching MaxConcurrentHillshadeRenders' whole
            // point.
            if (_activeRenderCount > 0)
            {
                ScheduleReshade(); // re-check once the debounce timer fires again
                return;
            }

            _reshadeInFlight = true;
            PublishHillshadeInFlightIfChanged();
            _currentRotationBucket = bucket;
            _hasBakedOnce = true;

            var snapshot = new List<Tuple<string, int, long, long, int, int>>(); // key, tileZoom, ex, ey, shift, outputSize
            foreach (var kv in _activeTileMeta)
            {
                string key = kv.Key;
                if (!_activeTiles.ContainsKey(key)) continue;
                string[] parts = key.Split('_');
                int tileZoom;
                if (parts.Length != 3 || !int.TryParse(parts[0], out tileZoom)) continue;
                snapshot.Add(Tuple.Create(key, tileZoom, kv.Value.Item1, kv.Value.Item2, kv.Value.Item3, kv.Value.Item4));
            }
            if (snapshot.Count == 0)
            {
                _reshadeInFlight = false;
                PublishHillshadeInFlightIfChanged();
                return;
            }

            // Real device perf logs (after the decode/downscale cache started actually hitting)
            // showed a full reshade batch is now GPU-bound, not CPU-bound - but with 20-39
            // active elevation tiles observed at once, even a fast ~30-45ms/tile GPU round trip
            // sums to the reported "1-2s before hillshade catches up after rotating": the batch
            // used to shade tiles in _activeTileMeta's own (arbitrary dictionary) order and only
            // apply ANY of them to the screen after the WHOLE sequential loop finished, so the
            // user saw nothing update until every tile - including ones off in the overscan
            // margin the user isn't even looking at - had been reshaded. Two independent fixes
            // below address this without reducing the actual GPU work needed:
            //   1. Sort the snapshot by distance from the current viewport center (in the same
            //      absolute tile-grid space DisplayElevTile positions tiles in) - visible tiles
            //      get shaded before overscan-margin ones, so what the user is actually looking
            //      at updates first.
            //   2. Apply each tile's result to its WriteableBitmap as soon as ITS shade
            //      finishes (a separate RunOnUiThread hop per tile - cheap, IDispatcher.
            //      RunOnUiThread is fire-and-forget and CoreDispatcher runs queued work in FIFO
            //      order, so per-tile updates land on screen in the same visible-first order
            //      they were computed) instead of accumulating every result and only showing
            //      them once the entire batch completes. The total compute time is unchanged,
            //      but the map now visibly starts updating almost immediately and finishes
            //      progressively, rather than looking frozen for the full ~1-2s then popping
            //      all at once.
            double mapSize = TileSize * Math.Pow(2, _latestView.Zoom);
            double viewCenterPx = _latestView.CenterX * mapSize;
            double viewCenterPy = _latestView.CenterY * mapSize;
            snapshot.Sort((a, b) =>
            {
                double da = TileCenterDistanceSq(a, viewCenterPx, viewCenterPy);
                double db = TileCenterDistanceSq(b, viewCenterPx, viewCenterPy);
                return da.CompareTo(db);
            });

            int mercatorTileSizePx = TileSize;
            var sunDirection = GetEffectiveSunDirection(bucket);

            _context.Background.Run("Hillshade reshade (rotation)",
                () =>
                {
                    foreach (var t in snapshot)
                    {
                        var pixels = MapyCzWpClientRT.Modules.Renderer.HillshadeBaker.ShadeElevationTile(
                            t.Item2, t.Item3, t.Item4, t.Item6, mercatorTileSizePx, _style, _tileStore, _imageDecoder, sunDirection);
                        if (pixels == null) continue;

                        string key = t.Item1;
                        int outputSize = t.Item6;
                        _context.Ui.RunOnUiThread(() =>
                        {
                            Image img;
                            if (!_activeTiles.TryGetValue(key, out img)) return; // scrolled off since the snapshot
                            var wb = img.Source as WriteableBitmap;
                            if (wb != null && wb.PixelWidth == outputSize) WriteBitmapInPlace(wb, pixels);
                        });
                    }

                    _context.Ui.RunOnUiThread(() =>
                    {
                        _reshadeInFlight = false;
                        PublishHillshadeInFlightIfChanged();
                        PumpRenderQueue(); // resume any fresh bakes PumpRenderQueue held back while this ran
                        double latestBucket = SnapRotation(_latestView.RotationDegrees);
                        if (_enabled && latestBucket != _currentRotationBucket)
                            ScheduleReshade();
                    });
                },
                ex =>
                {
                    // IBackgroundRunner.Run's onFailure runs on the SAME background thread as
                    // `body` (see BackgroundRunner.Run's own catch block) - NOT marshaled to the
                    // UI thread the way the success path above is. Hop over explicitly before
                    // touching _reshadeInFlight/_renderQueue, same discipline StartRender's own
                    // failure handler already uses.
                    _context.Ui.RunOnUiThread(() =>
                    {
                        _reshadeInFlight = false;
                        PublishHillshadeInFlightIfChanged();
                        PumpRenderQueue();
                        _context.Log.Error(Id, "Hillshade reshade failed", ex);
                    });
                });
        }

        /// <summary>Squared distance (no need for a real sqrt, only used for ordering) from a
        /// snapshot entry's tile-footprint CENTER to the viewport center, both in the same
        /// absolute tile-grid pixel space DisplayElevTile positions tiles in - see
        /// ReshadeActiveTilesForRotation's own doc comment for why this ordering matters. Tuple
        /// shape matches ReshadeActiveTilesForRotation's snapshot: (key, tileZoom, ex, ey,
        /// shift, outputSize). Instance method (not static) since it needs the CURRENT TileSize
        /// (folds in the live tile-render-scale setting), same as DisplayElevTile's own footprint
        /// math.</summary>
        private double TileCenterDistanceSq(Tuple<string, int, long, long, int, int> tile, double viewCenterPx, double viewCenterPy)
        {
            long ex = tile.Item3, ey = tile.Item4;
            int shift = tile.Item5;
            double footprint = (1 << shift) * (double)TileSize;
            double left = (ex << shift) * TileSize;
            double top = (ey << shift) * TileSize;
            double dx = (left + footprint / 2) - viewCenterPx;
            double dy = (top + footprint / 2) - viewCenterPy;
            return dx * dx + dy * dy;
        }

        private static void WriteBitmapInPlace(WriteableBitmap wb, int[] pixels)
        {
            using (var stream = wb.PixelBuffer.AsStream())
            {
                var bytes = new byte[pixels.Length * 4];
                Buffer.BlockCopy(pixels, 0, bytes, 0, bytes.Length);
                stream.Write(bytes, 0, bytes.Length);
            }
            wb.Invalidate();
        }

        /// <summary>The full elevation-tile-grid walk - unlike RendererModule's equivalent
        /// (OnViewChangedCore), this runs on EVERY OnViewChanged call with no debounce: the
        /// active set here is a handful of coarse elevation tiles (not dozens of vector tiles
        /// plus label arbitration), so the walk itself is cheap enough not to need deferring -
        /// see the class doc comment's "much smaller elevation-tile grid tracking".</summary>
        private void RecomputeGrid(MapViewState view)
        {
            int z = view.Zoom;

            RasterLayer hsLayer;
            if (!_style.RasterLayers.TryGetValue("hillshadeAndSlopeLayer", out hsLayer)) { ClearAll(); return; }

            RasterLayerSource source;
            if (!hsLayer.SourcesByZoom.TryGetValue(z, out source)) { ClearAll(); return; } // no elevation source at this display zoom

            int shift = z - source.TileZoom;
            if (shift < 0) { ClearAll(); return; } // shouldn't happen for real data - guard anyway

            if (z != _currentDisplayZoom)
            {
                // A display zoom change invalidates shift/outputSizePx for every existing tile -
                // simplest correct thing is to drop the whole set and let it repopulate at the
                // new zoom, same blunt-invalidation choice RendererModule's own scale-changed
                // branch makes (see that method's doc comment) rather than trying to re-derive
                // in place.
                ClearAll();
                _currentDisplayZoom = z;
            }

            double mapSize = TileSize * Math.Pow(2, z);
            double centerPx = view.CenterX * mapSize;
            double centerPy = view.CenterY * mapSize;

            double rotationRadians = view.RotationDegrees * Math.PI / 180.0;
            double absCos = Math.Abs(Math.Cos(rotationRadians));
            double absSin = Math.Abs(Math.Sin(rotationRadians));
            double bboxHalfW = (view.ViewportWidth * absCos + view.ViewportHeight * absSin) / 2;
            double bboxHalfH = (view.ViewportWidth * absSin + view.ViewportHeight * absCos) / 2;
            double overscan = Math.Min(view.ViewportWidth, view.ViewportHeight) * OverscanFraction;

            int startTileX = (int)Math.Floor((centerPx - bboxHalfW - overscan) / TileSize);
            int startTileY = (int)Math.Floor((centerPy - bboxHalfH - overscan) / TileSize);
            int endTileX = (int)Math.Floor((centerPx + bboxHalfW + overscan) / TileSize);
            int endTileY = (int)Math.Floor((centerPy + bboxHalfH + overscan) / TileSize);

            int maxDisplayTiles = (int)Math.Pow(2, z);
            int outputSizePx = MapyCzWpClientRT.Modules.Renderer.HillshadeBaker.PickOutputSizePx(shift);
            int mercatorTileSizePx = TileSize;

            var wanted = new HashSet<string>();
            for (int x = startTileX; x <= endTileX; x++)
            {
                int wrappedX = ((x % maxDisplayTiles) + maxDisplayTiles) % maxDisplayTiles;
                long ex = wrappedX >> shift;
                for (int y = startTileY; y <= endTileY; y++)
                {
                    if (y < 0 || y >= maxDisplayTiles) continue;
                    long ey = y >> shift;

                    string key = source.TileZoom + "_" + ex + "_" + ey;
                    wanted.Add(key);

                    if (!_activeTiles.ContainsKey(key) && !_pending.Contains(key))
                        EnqueueRender(source.TileZoom, ex, ey, key, shift, outputSizePx, mercatorTileSizePx, z);
                }
            }

            foreach (var staleKey in _activeTiles.Keys.Except(wanted).ToList())
            {
                _canvas.Children.Remove(_activeTiles[staleKey]);
                _activeTiles.Remove(staleKey);
                _activeTileMeta.Remove(staleKey);
            }

            // Prune queued-but-not-yet-started renders that scrolled out before their turn -
            // same reasoning as RendererModule's own queue pruning: with
            // MaxConcurrentHillshadeRenders capping this to 1 at a time, an unpruned stale
            // entry would waste that one slot on a tile nobody wants any more instead of
            // whatever's actually still visible.
            if (_renderQueue.Count > 0)
            {
                for (int i = _renderQueue.Count - 1; i >= 0; i--)
                {
                    if (!wanted.Contains(_renderQueue[i].Key))
                    {
                        _pending.Remove(_renderQueue[i].Key);
                        _renderQueue.RemoveAt(i);
                    }
                }
            }

            _lastWantedKeys = wanted;
        }

        private void ClearAll()
        {
            foreach (var img in _activeTiles.Values) _canvas.Children.Remove(img);
            _activeTiles.Clear();
            _activeTileMeta.Clear();
            _lastWantedKeys.Clear();

            // Drop queued-but-not-yet-started renders outright (nothing wants them any more -
            // same zoom-change invalidation RendererModule's own CancelQueuedRenders does).
            // Renders already ACTIVE (_activeRenderCount) are left to run to completion - their
            // own capturedZoom/_lastWantedKeys check already no-ops them harmlessly on landing.
            foreach (var t in _renderQueue) _pending.Remove(t.Key);
            _renderQueue.Clear();
        }

        /// <summary>PHONE-HILLSHADE-PLAN.md follow-up fix - real device perf logs (Hillshade/
        /// Bake (total) averaging 5-10x its own substeps' sum, e.g. avg=5801ms against a
        /// GpuUpload+GpuDraw+Readback+Decode+Store sum of a few hundred ms) showed the original
        /// "fire directly, no queue" design (see this method's own git history for that
        /// version's doc comment - "a handful of coarse elevation tiles is cheap enough to just
        /// fire") was wrong: RecomputeGrid can want several elevation tiles at once (a zoom
        /// change, a fast pan), and firing all of them as concurrent Task.Run bodies stacks
        /// CPU-bound PNG decode work (Hillshade/Decode alone: up to 358ms for one ~516x516
        /// elevation tile) on top of RendererModule's own 2 concurrent vector tile renders,
        /// oversubscribing this dual-core phone - exactly the contention RendererModule's own
        /// MaxConcurrentRenders/MaxConcurrentOverscanRenders already exists to avoid, just not
        /// yet applied here. One at a time (MaxConcurrentHillshadeRenders=1) is deliberately more
        /// conservative than RendererModule's own cap - hillshade is a nice-to-have overlay, not
        /// content the user is waiting on, so it should never contend for a core the vector tiles
        /// or UI thread could use instead. The actual GPU pass was already serialized via
        /// HillshadeGpuHost.Gate regardless; this just stops the CPU-side decode work from also
        /// piling up unbounded ahead of it.</summary>
        private const int MaxConcurrentHillshadeRenders = 1;
        private int _activeRenderCount;

        /// <summary>One queued-but-not-yet-started render request - a plain struct instead of a
        /// Tuple since System.Tuple.Create tops out at 7 direct type parameters (an 8-argument
        /// call silently nests into Tuple&lt;T1..T7,Tuple&lt;T8&gt;&gt; instead, which doesn't
        /// match a flat 8-param field type - not worth the confusion for a purely internal,
        /// short-lived queue entry).</summary>
        private struct QueuedRender
        {
            public int TileZoom;
            public long Ex, Ey;
            public string Key;
            public int Shift, OutputSizePx, MercatorTileSizePx, CapturedZoom;
        }
        private readonly List<QueuedRender> _renderQueue = new List<QueuedRender>();

        private void EnqueueRender(int tileZoom, long ex, long ey, string key, int shift, int outputSizePx, int mercatorTileSizePx, int capturedZoom)
        {
            _pending.Add(key);
            _renderQueue.Add(new QueuedRender
            {
                TileZoom = tileZoom, Ex = ex, Ey = ey, Key = key,
                Shift = shift, OutputSizePx = outputSizePx, MercatorTileSizePx = mercatorTileSizePx, CapturedZoom = capturedZoom,
            });
            PumpRenderQueue();
        }

        /// <summary>Starts queued renders up to MaxConcurrentHillshadeRenders - called on every
        /// enqueue and every completion (success or failure), same shape as RendererModule.
        /// PumpRenderQueue. Also blocked while _reshadeInFlight - see
        /// ReshadeActiveTilesForRotation's own doc comment for why a fresh bake and a rotation
        /// reshade must never run concurrently.</summary>
        private void PumpRenderQueue()
        {
            if (_reshadeInFlight) return; // reshade's own completion callback re-pumps this
            while (_activeRenderCount < MaxConcurrentHillshadeRenders && _renderQueue.Count > 0)
            {
                var t = _renderQueue[0];
                _renderQueue.RemoveAt(0);
                _activeRenderCount++;
                PublishHillshadeInFlightIfChanged();
                StartRender(t.TileZoom, t.Ex, t.Ey, t.Key, t.Shift, t.OutputSizePx, t.MercatorTileSizePx, t.CapturedZoom);
            }
        }

        private void StartRender(int tileZoom, long ex, long ey, string key, int shift, int outputSizePx, int mercatorTileSizePx, int capturedZoom)
        {
            var sunDirection = GetEffectiveSunDirection(_currentRotationBucket);

            _context.Background.Run("Hillshade bake " + key,
                () =>
                {
                    var pixels = MapyCzWpClientRT.Modules.Renderer.HillshadeBaker.ShadeElevationTile(
                        tileZoom, ex, ey, outputSizePx, mercatorTileSizePx, _style, _tileStore, _imageDecoder, sunDirection);

                    _context.Ui.RunOnUiThread(() =>
                    {
                        _pending.Remove(key);
                        _activeRenderCount--;
                        PublishHillshadeInFlightIfChanged();
                        PumpRenderQueue();

                        if (pixels == null)
                        {
                            PerfCounters.Increment("Hillshade.TileSkipped");
                            return;
                        }
                        if (capturedZoom != _currentDisplayZoom) return; // stale - zoom changed since this was queued
                        if (!_lastWantedKeys.Contains(key)) return; // scrolled off since this was queued

                        PerfCounters.Increment("Hillshade.TileBaked");
                        DisplayElevTile(pixels, outputSizePx, key, ex, ey, shift);
                    });
                },
                ex2 =>
                {
                    _context.Ui.RunOnUiThread(() =>
                    {
                        _pending.Remove(key);
                        _activeRenderCount--;
                        PublishHillshadeInFlightIfChanged();
                        PumpRenderQueue();
                        _context.Log.Error(Id, "Hillshade bake failed for " + key, ex2);
                    });
                });
        }

        /// <summary>Positioned/sized in ABSOLUTE tile-grid space, same convention as
        /// RendererModule.DisplayTile - (ex&lt;&lt;shift)*TileSize is this elevation tile's
        /// top-left in that space, and n*TileSize is its full footprint (n x n display tiles).
        /// The actual WriteableBitmap is only outputSizePx x outputSizePx - Image stretches it
        /// to fill Width/Height, which is exactly the deliberate reduced-resolution tradeoff
        /// (see HillshadeBaker.PickOutputSizePx's doc comment).</summary>
        private void DisplayElevTile(int[] pixels, int outputSizePx, string key, long ex, long ey, int shift)
        {
            double left = (ex << shift) * TileSize;
            double top = (ey << shift) * TileSize;
            double footprint = (1 << shift) * (double)TileSize;

            var wb = new WriteableBitmap(outputSizePx, outputSizePx);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                var bytes = new byte[pixels.Length * 4];
                Buffer.BlockCopy(pixels, 0, bytes, 0, bytes.Length);
                stream.Write(bytes, 0, bytes.Length);
            }
            wb.Invalidate();

            var image = new Image { Source = wb, Width = footprint, Height = footprint, Stretch = Stretch.Fill };
            Canvas.SetLeft(image, left);
            Canvas.SetTop(image, top);

            Image existing;
            if (_activeTiles.TryGetValue(key, out existing))
                _canvas.Children.Remove(existing);

            _canvas.Children.Add(image);
            _activeTiles[key] = image;
            // Item3 = shift - kept for documentation/debugging even though reshade only needs
            // Item1/Item2/Item4 (ex/ey/outputSizePx); the footprint is already fixed into the
            // Image's own Width/Height, so a reshade never needs to re-derive it.
            _activeTileMeta[key] = Tuple.Create(ex, ey, shift, outputSizePx);
        }
    }
}
