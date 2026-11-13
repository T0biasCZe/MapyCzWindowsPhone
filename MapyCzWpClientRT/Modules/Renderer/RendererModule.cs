using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using MapRender.D3D.Tiles;
using MapRender.Label;
using MapRender.Perf;
using MapRender.Raster;
using MapRender.Render;
using MapRender.Style;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// Stage 1 - see PHONE-APP-PLAN.md's staging table. Tile grid + .br4 render + pan/zoom,
    /// ported from MapRender.TestApp's UpdateTiles/LoadTile/DisplayTile/BuildFallback
    /// (MainWindow.xaml.cs:265-628) with the WPF WriteableBitmap.WritePixels swapped for
    /// wpa81's WriteableBitmap.PixelBuffer (confirmed shape in Phase P's S4 spike) and the tile
    /// source unchanged - TileRenderer.Render is platform-agnostic already.
    ///
    /// Includes the desktop's cross-zoom render cache and ancestor/descendant fallback
    /// synthesis (ported verbatim - see BuildFallback's doc comment) so a zoom with no real
    /// data, or a tile still in flight while panning/zooming, shows a scaled approximation of
    /// whatever IS cached instead of a background-colour hole or a blank screen.
    ///
    /// Deliberately no hillshade any more (see PHONE-HILLSHADE-PLAN.md's separate-overlay
    /// rewrite, Stage 5 - hillshade was baked directly into these tiles' own pixel buffers for
    /// one iteration of this project, then pulled back out into its own module,
    /// Modules/Hillshade/HillshadeModule.cs, entirely decoupled from this render path). No POI
    /// yet either - its own later stage and module; this one only proves the seam
    /// (IMapModule/IMapOverlay) carries real, useful work end to end.
    /// </summary>
    public sealed class RendererModule : IMapModule, IMapOverlay
    {
        // PHONE-TILE-SCALE-PLAN.md Design §2 - BaseTileSize (256) stays the fixed addressing
        // unit (z/x/y, dataGrid mapping never changes); every position/grid/buffer computation
        // in this class that used to read the old `TileSize` constant now reads this property
        // instead, which folds in the user-selectable render scale. _tileRenderScale is kept
        // up to date from the live view on every OnViewChanged call (see OnViewChangedFast);
        // _currentTileRenderScale is the scale actually baked into _activeTiles/_renderCache
        // right now - see OnViewChangedCore's scale-changed branch for why they're tracked
        // separately (same "current vs latest" split _currentZoom already needed).
        private const int BaseTileSize = MapViewTransform.TileSize;
        private double _tileRenderScale = 1.0;
        private double _currentTileRenderScale = 1.0;
        private int TileSize => (int)Math.Round(BaseTileSize * _tileRenderScale);
        private const int MinZoom = 1;
        private const int MaxZoom = 20;
        private const int MaxAncestorSearchDepth = 8;
        private const int MaxDescendantSearchDepth = 3;
        private const int MaxCachedTiles = 400;

        /// <summary>See OnViewChanged's overscan comment - fraction of the viewport's shorter
        /// edge to load/render beyond the strict visible rect, on every side.
        ///
        /// LabelModule.DrawMarginFraction must be kept equal to this. The overscan's payoff is
        /// that panning within it changes nothing (no new tiles, so no label rebuild); if the
        /// label layer only draws to a SMALLER margin, its own pan budget - which is bounded by
        /// how far it actually drew - forces a rebuild earlier than the loaded tiles require,
        /// and the extra tiles loaded here are paid for without buying the reduced rebuild
        /// rate they were meant to buy. That mismatch was a real (briefly-shipped) bug; see
        /// DrawMarginFraction's own doc comment.</summary>
        private const double OverscanFraction = 0.5;

        public string Id => "Renderer";
        public MapLayerBand Band => MapLayerBand.BaseTiles;

        private Canvas _canvas;
        private IModuleContext _context;
        private MapStyle _style;
        private RTTileStore _tileStore;
        private RTImageDecoder _imageDecoder;
        private int _currentZoom;

        // All of these are touched ONLY on the UI thread - RenderTileAsync's background body
        // touches nothing but TileRenderer.Render/the tile store; every dictionary mutation
        // below happens after marshaling back via context.Ui, same discipline the desktop
        // TestApp's Dispatcher.BeginInvoke split uses. Mixing threads here was a real bug this
        // module had already (onFailure was removing from _pending on the background thread) -
        // see the fix note on RenderTileAsync.
        private readonly Dictionary<string, Image> _activeTiles = new Dictionary<string, Image>();
        private readonly HashSet<string> _pending = new HashSet<string>();
        private readonly Dictionary<string, int[]> _renderCache = new Dictionary<string, int[]>();
        private readonly List<string> _cacheOrder = new List<string>();

        /// <summary>How many tile renders may run concurrently on the thread pool - see
        /// EnqueueRender's doc comment for the real freeze this caps. 2 leaves headroom for
        /// the UI thread on a phone-class core count without serializing renders down to one
        /// at a time; tune down further if logs still show contention on real hardware. This
        /// is the ceiling used while VISIBLE-tier tiles are still queued - see
        /// MaxConcurrentOverscanRenders for the lower cap applied once only overscan-margin
        /// work is left.</summary>
        private const int MaxConcurrentRenders = 2;

        /// <summary>User-reported, real device: panning while overscan-margin tiles rendered
        /// in the background dropped to ~2-3fps. Root cause - this is a dual-core phone, and
        /// two concurrent CPU-bound render threads (200-800ms each, see MaxConcurrentRenders's
        /// doc comment) saturate BOTH cores, leaving nothing for the UI thread to composite/
        /// handle input with. Full 2-thread concurrency is worth that cost while NEWLY VISIBLE
        /// tiles are still queued (get them on screen fast, a comparatively short burst), but
        /// not while only background overscan tiles remain - see PumpRenderQueue, which caps
        /// concurrency to this value once the visible tier is empty, freeing one core back to
        /// the UI thread for the (potentially long) tail of background-only rendering during a
        /// sustained pan.</summary>
        private const int MaxConcurrentOverscanRenders = 1;

        private int _activeRenderCount;

        /// <summary>PHONE-TILE-QUEUE-PLAN.md's two-tier queue, replacing a single FIFO
        /// Queue&lt;T&gt;. Visible tier always drains first (see PumpRenderQueue) so tiles the
        /// user is actually looking at a hole for don't wait behind overscan-margin tiles
        /// queued earlier in a row-major scan - see OnViewChangedCore's classification/
        /// upgrade/downgrade/pruning logic. LinkedList (not Queue) because a tile needs to be
        /// removable/movable by key mid-queue (tier change, or pruning a tile that scrolled
        /// out before its turn) - Queue&lt;T&gt; has no such operation, LinkedList's node-based
        /// removal is O(1) given the node reference. _queuedNodes maps key -> node regardless
        /// of which tier list currently holds it, for O(1) lookup without scanning either
        /// list; a key present here means "queued but not yet started" - once PumpRenderQueue
        /// dequeues it to start the actual render, it's removed from here (still present in
        /// _pending, whose meaning - queued OR active - is unchanged).</summary>
        private readonly LinkedList<Tuple<int, int, int, string>> _visibleQueue = new LinkedList<Tuple<int, int, int, string>>();
        private readonly LinkedList<Tuple<int, int, int, string>> _overscanQueue = new LinkedList<Tuple<int, int, int, string>>();
        private readonly Dictionary<string, LinkedListNode<Tuple<int, int, int, string>>> _queuedNodes = new Dictionary<string, LinkedListNode<Tuple<int, int, int, string>>>();

        /// <summary>PHONE-GPU-RENDERER-PLAN.md Stage 2's A/B flag - flip to false to fall back
        /// to the CPU PixelBufferSink path (today's behaviour) for a same-device comparison.
        /// True by default now that Stage 0/1 are both confirmed working on real hardware.</summary>
        private const bool UseGpuTileSink = true;

        /// <summary>Lazily created on the first render attempt if <see cref="UseGpuTileSink"/>,
        /// then reused for the app's lifetime - device/texture creation is real, measurable
        /// cost that a per-tile allocation would waste (see D2DDeviceHost's own doc comment).
        /// Stays null forever (silently falling back to the CPU sink) if creation ever throws -
        /// see GetOrCreateGpuHost's doc comment on why that's a deliberate one-time fallback,
        /// not a per-tile retry.</summary>
        // STATIC, app-lifetime, never disposed - and that is the point, not an oversight.
        //
        // These used to be per-instance. MapPage builds a brand-new ModuleBus (and so a new
        // RendererModule) on every navigation to it, and nothing ever disposed the old one, so
        // navigating Map -> Settings left a D2DDeviceHost - a D3D11 Device, two Texture2Ds, a
        // D2D Factory1/Device/DeviceContext and a target Bitmap1 - unreachable and up to the
        // GC. SharpDX gives every COM wrapper its own finalizer, so the runtime then released
        // them on the finalizer thread in whatever order it liked; D2DDeviceHost.Dispose exists
        // precisely because that order matters (target bitmap and context BEFORE the device and
        // factory they were built from), and releasing a Factory1/Device out from under a live
        // DeviceContext is a textbook access violation. That is the 0xC0000005 on entering
        // Settings.
        //
        // Keeping one host for the whole app session removes the finalizer race entirely
        // (nothing is ever unreachable), and is a straight win otherwise: the device is built
        // once instead of per navigation, and it is already sized for the largest render scale
        // (see GetOrCreateGpuHost) so it stays valid across a tile-scale change. Concurrent use
        // by an old and a new module during a navigation is safe - every draw+readback runs
        // under D2DDeviceHost.Gate, and each module discards results for a stale zoom/scale.
        private static D2DDeviceHost _gpuHost;
        private static bool _gpuHostInitAttempted;
        private static readonly object _gpuHostInitLock = new object();

        /// <summary>Parallel to _renderCache, same key, same eviction (CacheTile drives both) -
        /// see MainWindow.xaml.cs's _labelCache doc comment for the exact bug this mirrors
        /// fixing: without a cache parallel to the pixel cache, a tile whose PIXELS come back
        /// from _renderCache (the common pan-back case) would silently have no labels, since
        /// nothing re-derives labels from already-cached pixels.</summary>
        private readonly Dictionary<string, List<LabelCandidate>> _labelCache = new Dictionary<string, List<LabelCandidate>>();

        /// <summary>Tiles that rendered to pure background (no BR4 data tile at all). Kept out
        /// of _renderCache on purpose - caching a blank would poison BuildFallback with an
        /// authoritative-looking empty tile - but they still have to be remembered somewhere,
        /// or every pan frame re-queues a render that's already known to produce nothing.
        /// Unbounded, but each entry is one short string and the count is bounded by how much
        /// empty area the user actually visits.</summary>
        private readonly HashSet<string> _knownEmpty = new HashSet<string>();

        /// <summary>Chunked fallback-tile display - see ProcessFallbackChunk's doc comment.
        /// Rebuilt wholesale every OnViewChangedCore call (not accumulated across calls) - a
        /// stale entry from a superseded call is harmless (ProcessFallbackChunk re-checks
        /// _activeTiles/zoom before doing any work), so simply replacing the list each call is
        /// simpler than trying to merge/dedupe against whatever's still queued from the last
        /// one.</summary>
        private List<Tuple<int, int, int, string>> _pendingFallbacks = new List<Tuple<int, int, int, string>>();
        private int _fallbackIndex;
        private DispatcherTimer _fallbackTimer;
        private const double FallbackBudgetMsPerTick = 8;

        /// <summary>True from the moment a ZOOM CHANGE is detected until every tile it queued
        /// has finished rendering (or the pending set is otherwise emptied) - see
        /// PublishActiveLabels' doc comment for why this needs to be a SEPARATE flag from
        /// TilesInFlight rather than reusing it directly: TilesInFlight also covers ordinary
        /// overscan tiles streaming in during a plain pan, which SpinnerModule should NOT show
        /// a spinner for (only genuinely new zoom-level content, per the user's own explicit
        /// ask - "spin only when tiles of a different zoom level are loading, so the user knows
        /// the zoom gesture succeeded").</summary>
        private bool _zoomLoadInFlight;

        /// <summary>The whole tile canvas's view-relative offset, as ONE RenderTransform -
        /// see RepositionCanvas's doc comment. Mutated in place (X/Y set directly) rather than
        /// replaced with a fresh TranslateTransform every frame - one object for the module's
        /// whole lifetime, zero per-frame allocation for the single cheapest, most frequent
        /// operation in this class.</summary>
        private TranslateTransform _canvasTransform;

        /// <summary>Rotation half of the same group - see br4-research/PHONE-ROTATION-PLAN.md
        /// Design §3. CenterX/CenterY are set every RepositionCanvas call to the current view
        /// center IN ABSOLUTE TILE-GRID SPACE (same space DisplayTile positions tiles in,
        /// before the group's Translate half runs) - deliberately NOT RenderTransformOrigin's
        /// relative-fraction form, which needs an accurate ActualWidth/Height and _canvas (a
        /// bare Canvas nested inside BandRoot, not a Grid cell) doesn't reliably have one.
        /// Composed as [Rotate, Translate] in that order in the TransformGroup below - a
        /// TransformGroup applies its Children in list order (first entry closest to the
        /// object), so this rotates around the view center FIRST, in local space, then
        /// translates the whole rotated result into screen space - matching PublishActiveLabels'
        /// manual replication of this same math below.</summary>
        private RotateTransform _canvasRotateTransform;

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
                context.Log.Error(Id, "style load failed - no tiles will render", ex);
            }

            context.Bus.Subscribe<CancelPendingRendersRequested>(_ => CancelQueuedRenders());
        }

        /// <summary>See CancelPendingRendersRequested's doc comment for the caller-side "why".
        /// Drops every tile still sitting in _visibleQueue/_overscanQueue (queued, not yet
        /// started) from both the queue lists AND _pending/_queuedNodes, WITHOUT touching
        /// _activeRenderCount or anything already running on the thread pool - those still run
        /// to completion normally (RenderTileAsync's own UI-thread completion callback already
        /// no-ops safely for a stale/cancelled key via DisplayTile's z-check and CacheTile,
        /// neither of which cares whether this method ever ran). Once this returns, _pending
        /// only contains ACTIVE keys, so TilesInFlight (== _pending.Count > 0) goes false as
        /// soon as those finish - a couple hundred ms to ~1-2s, not however long the whole
        /// original queue would have taken.</summary>
        private void CancelQueuedRenders()
        {
            foreach (var t in _visibleQueue) _pending.Remove(t.Item4);
            foreach (var t in _overscanQueue) _pending.Remove(t.Item4);
            _visibleQueue.Clear();
            _overscanQueue.Clear();
            _queuedNodes.Clear();
        }

        /// <summary>How long to wait for panning to go quiet before running the expensive tile
        /// grid recompute (new-tile enqueue/prune/PublishActiveLabels) - mirrors LabelModule's
        /// own QuietDebounceMs, same 300ms starting point.</summary>
        private const double QuietDebounceMs = 300;

        /// <summary>Belt-and-suspenders only - NOT the primary mechanism that keeps a fast pan
        /// from outrunning the loaded tile area. That job belongs entirely to
        /// OnViewChangedFast's own `panned > overscan` check below, which fires the INSTANT the
        /// loaded margin is actually exceeded, on whichever frame that happens - precise, and
        /// unrelated to elapsed time. A pan that stays within the margin has nothing new to
        /// load by definition, so this timer firing during one doesn't accomplish anything tile-
        /// wise; it exists only for the narrow edge case of continuous panning that keeps
        /// juuust barely re-arming the 300ms quiet timer without ever tripping the overscan
        /// check (e.g. oscillating right at the boundary) - kept for parity with LabelModule's
        /// identical-purpose SafetyValveIntervalMs and because a small, rarely-taken periodic
        /// catch-up costs nothing. 4000ms per the user's own suggestion - not derived from the
        /// overscan pixel budget the way it arguably should be, since the precise check already
        /// covers the case that budget matters for; revisit only if real-device testing shows
        /// this value actually needs to matter.</summary>
        private const double SafetyValveIntervalMs = 4000;

        private DispatcherTimer _viewChangeTimer;
        private MapViewState _latestView;
        private bool _hasRecomputedOnce;
        private double _lastRecomputeStartX, _lastRecomputeStartY;
        private int _lastRecomputeTickCount;

        public void OnViewChanged(MapViewState view)
        {
            if (_style == null || view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;

            // Fires on every ManipulationDelta while panning - was previously logged per-call
            // above an 8ms threshold, which still flooded the Output window across a long pan
            // or a big initial load (dozens/hundreds of lines to eyeball). Now just one bucket
            // in the periodic PerfCounters flush (see PerfFlusher) - its own count/avg/max
            // already answer "how often was this slow and by how much" without per-call spam.
            using (PerfCounters.Time("Renderer/OnViewChanged", onUiThread: true))
                OnViewChangedFast(view);
        }

        /// <summary>User-reported real-device symptom: continuous panning over ALREADY-LOADED
        /// content still stuttered, even with nothing new rendering in the background - traced
        /// to OnViewChangedCore's full tile-grid walk (string/HashSet allocation, dictionary
        /// lookups, and PublishActiveLabels' own Bus.Publish -> LabelModule.RefreshLabels chain
        /// nested inside it) running on EVERY ManipulationDelta, not just when something
        /// actually needs to change.
        ///
        /// Splits the work the same way LabelModule already splits ITS OWN per-frame cost:
        /// RepositionCanvas below is the cheap O(1) part, run unconditionally on every call:
        /// OnViewChangedCore (the expensive full walk) is debounced - deferred until panning
        /// goes quiet (QuietDebounceMs), forced immediately by a zoom change or by panning
        /// far enough to exceed the overscan margin (SafetyValveIntervalMs is belt-and-
        /// suspenders only, see its own doc comment).
        ///
        /// The user's own explicit tradeoff, going in: it's fine for content that scrolls into
        /// view past the overscan margin during a fast continuous pan to stay blank/stale until
        /// the pan settles or the safety valve fires - a brief gap in newly-exposed area beats
        /// a constant frame-rate drag on the WHOLE view for the pan's entire duration. This is
        /// the same tradeoff RendererModule's OverscanFraction already makes today (panning
        /// past the loaded margin already shows nothing new until the next real recompute) -
        /// this change only widens the WINDOW during which that's true, it doesn't introduce
        /// the tradeoff itself.</summary>
        private void OnViewChangedFast(MapViewState view)
        {
            _latestView = view;
            // 0 means an old/default MapViewState the tile-scale plumbing didn't touch -
            // treat that as "no scaling", same default MapViewTransform.Current itself uses.
            _tileRenderScale = view.TileRenderScale > 0 ? view.TileRenderScale : 1.0;

            // Cheap, O(1) regardless of how many tiles are active - see RepositionCanvas's
            // doc comment. Runs on every single call, debounce or not, which is what keeps
            // panning visually smooth while the expensive walk below is deferred.
            RepositionCanvas(view);

            if (!_hasRecomputedOnce || view.Zoom != _currentZoom || _tileRenderScale != _currentTileRenderScale)
            {
                // First view ever, zoom changed, or tile render scale changed - all three
                // change SCALE, not just position, so the cheap translate above can't represent
                // any of them; recompute immediately, same as LabelModule's own zoom-change
                // branch (PHONE-TILE-SCALE-PLAN.md Design §3).
                _viewChangeTimer?.Stop();
                RunFullRecompute(view);
                return;
            }

            double mapSize = TileSize * Math.Pow(2, view.Zoom);
            double startX = Math.Round(view.CenterX * mapSize - view.ViewportWidth / 2);
            double startY = Math.Round(view.CenterY * mapSize - view.ViewportHeight / 2);
            double panned = Math.Max(Math.Abs(_lastRecomputeStartX - startX), Math.Abs(_lastRecomputeStartY - startY));
            double overscan = Math.Min(view.ViewportWidth, view.ViewportHeight) * OverscanFraction;

            if (panned > overscan)
            {
                // The PRECISE trigger - see OnViewChangedFast's own doc comment. Fires the
                // instant the loaded margin is actually exceeded, not on a timer.
                _viewChangeTimer?.Stop();
                RunFullRecompute(view);
                return;
            }

            // Still within the loaded margin - debounce the expensive recompute.
            if (_viewChangeTimer == null)
            {
                _viewChangeTimer = new DispatcherTimer();
                _viewChangeTimer.Tick += (s, e) =>
                {
                    _viewChangeTimer.Stop();
                    RunFullRecompute(_latestView);
                };
            }
            _viewChangeTimer.Stop();
            _viewChangeTimer.Interval = TimeSpan.FromMilliseconds(NextRecomputeDelayMs());
            _viewChangeTimer.Start();
        }

        /// <summary>Same shape as LabelModule's NextRebuildDelayMs - see SafetyValveIntervalMs's
        /// doc comment for why this rarely matters in practice for this module specifically.</summary>
        private double NextRecomputeDelayMs()
        {
            if (!_hasRecomputedOnce) return QuietDebounceMs;
            long elapsed = unchecked(Environment.TickCount - _lastRecomputeTickCount);
            long remaining = (long)SafetyValveIntervalMs - elapsed;
            return Math.Max(QuietDebounceMs, remaining);
        }

        private void RunFullRecompute(MapViewState view)
        {
            _lastRecomputeTickCount = Environment.TickCount;
            _hasRecomputedOnce = true;

            OnViewChangedCore(view);

            double mapSize = TileSize * Math.Pow(2, view.Zoom);
            _lastRecomputeStartX = Math.Round(view.CenterX * mapSize - view.ViewportWidth / 2);
            _lastRecomputeStartY = Math.Round(view.CenterY * mapSize - view.ViewportHeight / 2);
        }

        /// <summary>The whole tile canvas's view-relative offset, updated as ONE
        /// RenderTransform instead of walking every active Image's own Canvas.Left/Top - see
        /// DisplayTile's doc comment for the other half of this (tiles are positioned in
        /// ABSOLUTE tile-grid space once, at creation, and never touched again). O(1) instead
        /// of O(active tile count) per call, and safe to run unconditionally on every single
        /// OnViewChanged call regardless of whether OnViewChangedCore's expensive walk is
        /// being deferred - this is exactly the cheap-reposition/expensive-recompute split
        /// LabelModule already uses for its own overlays (RepositionOverlaysNow vs Rebuild).</summary>
        private void RepositionCanvas(MapViewState view)
        {
            double mapSize = TileSize * Math.Pow(2, view.Zoom);
            double centerPx = view.CenterX * mapSize;
            double centerPy = view.CenterY * mapSize;
            double startX = Math.Round(centerPx - view.ViewportWidth / 2);
            double startY = Math.Round(centerPy - view.ViewportHeight / 2);

            // Rotate first (around the view center, in the tiles' own local/absolute space),
            // then translate - see _canvasRotateTransform's doc comment for why CenterX/CenterY
            // use the unrounded centerPx/centerPy rather than startX/startY-derived values.
            _canvasRotateTransform.Angle = view.RotationDegrees;
            _canvasRotateTransform.CenterX = centerPx;
            _canvasRotateTransform.CenterY = centerPy;

            _canvasTransform.X = -startX;
            _canvasTransform.Y = -startY;
        }

        private void OnViewChangedCore(MapViewState view)
        {
            int queuedThisCall = 0;

            int z = view.Zoom;
            bool scaleChanged = _tileRenderScale != _currentTileRenderScale;
            if (z != _currentZoom || scaleChanged)
            {
                // Zoom (or scale) changed: nothing currently on screen is valid any more (a
                // fallback synthesized from the render cache below IS valid though, for a pure
                // zoom change - that's the deflicker path). Real content still in flight for
                // the OLD zoom/scale will be dropped by DisplayTile's own z-check, or the
                // RenderTileAsync completion callback's own scale-check, when it lands.
                foreach (var img in _activeTiles.Values) _canvas.Children.Remove(img);
                _activeTiles.Clear();
                _currentZoom = z;
                _zoomLoadInFlight = true; // cleared once _pending drains - see PublishActiveLabels
            }
            if (scaleChanged)
            {
                // PHONE-TILE-SCALE-PLAN.md Design §3: a cached buffer from before a scale
                // change is the WRONG PIXEL SIZE for the new scale, not just stale content -
                // unlike a zoom change, "z_x_y" cache keys don't naturally differentiate by
                // scale (that's simplicity by choice, see the plan - a scale change is a rare,
                // deliberate user action, not worth a compound cache key). Full, blunt
                // invalidation instead - the fallback-from-cache deflicker path above is
                // skipped for THIS recompute (nothing valid to borrow from), but resumes
                // normally once the first tile at the new scale lands.
                _renderCache.Clear();
                _cacheOrder.Clear();
                _knownEmpty.Clear();
                _labelCache.Clear();
                _currentTileRenderScale = _tileRenderScale;

                // NOTE: the DISK cache is deliberately NOT cleared here, unlike the in-memory
                // ones above. This branch fires on the first recompute of EVERY app launch -
                // _currentTileRenderScale starts at the 1.0 field default while the persisted
                // scale is 1.5, so "scale changed" is true before the user has changed anything
                // - and clearing here therefore wiped the whole disk cache on every single
                // launch (the "reopen the app and Settings says 5 tiles" bug). It isn't needed
                // for correctness either: DiskTileCache keys include the scale, so a file
                // written at another scale can never be served for this one. Clearing on a real
                // scale change is pure housekeeping and now lives where the change actually
                // happens - SettingsPage.TileScaleOption_Checked.
            }

            double mapSize = TileSize * Math.Pow(2, z);
            double centerPx = view.CenterX * mapSize;
            double centerPy = view.CenterY * mapSize;
            // Rounded to a whole device pixel BEFORE computing any per-tile position below.
            // x*TileSize is always an exact integer, so every tile's left/top in this frame
            // becomes (integer - integer) = integer, guaranteeing zero gap between adjacent
            // tiles. Left unrounded, startX/startY drift by a fractional pixel as _centerX/
            // _centerY accumulate small pan deltas, and two neighbouring Image elements each
            // get independently rounded by the compositor - which can leave a hairline strip
            // of the Canvas background showing between them. That's the "thin strips, not
            // full tile holes, and touching the screen fixes it instantly" symptom - not a
            // missing-tile bug, a sub-pixel seam.
            double startX = Math.Round(centerPx - view.ViewportWidth / 2);
            double startY = Math.Round(centerPy - view.ViewportHeight / 2);

            // Overscan margin: load/render this many extra pixels of tiles beyond the strict
            // viewport on every side, per user report/request. Half the viewport's SHORTER
            // edge, not a flat tile count - a fixed "N tiles" margin is a much bigger relative
            // expansion on a phone screen (where only 2-3 tiles fit at all) than on the desktop
            // TestApp's window, and tile renders are already confirmed expensive on this
            // hardware (200-800ms each, see the render-tile perf log) - a flat 2-tile ring
            // would have multiplied the active tile count roughly 5x and reintroduced the
            // render-stampede problem EnqueueRender's throttling was just added for. Scaling
            // with the viewport keeps the expansion proportional instead.
            //
            // Two independent benefits, both real: (1) a small pan no longer crosses a tile
            // boundary, so the active tile set - and therefore ActiveTileLabels - doesn't
            // change at all, meaning LabelModule's cheap translate-only fast path handles the
            // whole gesture with ZERO rebuild, not just a faster one; (2) a road/trail name
            // whose anchor sits just outside the strict viewport is now already loaded and
            // arbitrated, instead of popping in/out of existence exactly at the tile edge as
            // panning crosses it back and forth.
            double overscan = Math.Min(view.ViewportWidth, view.ViewportHeight) * OverscanFraction;

            // AABB-widening for rotation - see br4-research/PHONE-ROTATION-PLAN.md Design §3.
            // The desktop TestApp's UpdateTiles does NOT do this (confirmed by reading it) and
            // gets diamond gaps at a rotated viewport's corners as a result; PHONE-APP-PLAN.md's
            // Stage 2 acceptance criterion explicitly requires no such gap here. At
            // RotationDegrees=0 this reduces to the exact same rect as before (cos=1, sin=0),
            // so this is a strict generalization, not a behavior change when unrotated.
            double rotationRadians = view.RotationDegrees * Math.PI / 180.0;
            double absCos = Math.Abs(Math.Cos(rotationRadians));
            double absSin = Math.Abs(Math.Sin(rotationRadians));
            double bboxHalfW = (view.ViewportWidth * absCos + view.ViewportHeight * absSin) / 2;
            double bboxHalfH = (view.ViewportWidth * absSin + view.ViewportHeight * absCos) / 2;

            int startTileX = (int)Math.Floor((centerPx - bboxHalfW - overscan) / TileSize);
            int startTileY = (int)Math.Floor((centerPy - bboxHalfH - overscan) / TileSize);
            int endTileX = (int)Math.Floor((centerPx + bboxHalfW + overscan) / TileSize);
            int endTileY = (int)Math.Floor((centerPy + bboxHalfH + overscan) / TileSize);

            // PHONE-TILE-QUEUE-PLAN.md's classification rect - same conversion as above,
            // just without the overscan term, so each tile visited below can tell whether
            // it's actually on screen right now or only in the overscan margin.
            int strictStartTileX = (int)Math.Floor(startX / TileSize);
            int strictStartTileY = (int)Math.Floor(startY / TileSize);
            int strictEndTileX = (int)Math.Floor((startX + view.ViewportWidth) / TileSize);
            int strictEndTileY = (int)Math.Floor((startY + view.ViewportHeight) / TileSize);

            int maxTiles = (int)Math.Pow(2, z);
            var visible = new HashSet<string>();
            var newFallbacksNeeded = new List<Tuple<int, int, int, string>>();

            for (int x = startTileX; x <= endTileX; x++)
            {
                int wrappedX = ((x % maxTiles) + maxTiles) % maxTiles;
                for (int y = startTileY; y <= endTileY; y++)
                {
                    if (y < 0 || y >= maxTiles) continue;

                    string key = z + "_" + wrappedX + "_" + y;
                    visible.Add(key);

                    bool isStrictlyVisible = x >= strictStartTileX && x <= strictEndTileX
                        && y >= strictStartTileY && y <= strictEndTileY;

                    // No per-tile reposition branch any more - see RepositionCanvas's doc
                    // comment. An already-active tile's Canvas.Left/Top was set ONCE, in
                    // absolute tile-grid space, when DisplayTile first created it, and never
                    // needs touching again: the whole canvas carries one RenderTransform for
                    // the view-relative offset instead.
                    if (!_activeTiles.ContainsKey(key))
                    {
                        int[] cached;
                        if (_renderCache.TryGetValue(key, out cached))
                        {
                            // Cheap - a straight cache hit, no synthesis - display immediately.
                            DisplayTile(cached, key, z, wrappedX, y);
                        }
                        else
                        {
                            // BuildFallback (cross-zoom crop/upscale) is real CPU work - an
                            // O(TileSize²) array copy per tile, up to MaxDescendantSearchDepth²
                            // child tiles in the worst case. Calling it inline here for EVERY
                            // newly-visible tile was fine for a normal pan (a handful of tiles
                            // enter view per frame) but froze the UI thread for up to a second
                            // on a ZOOM CHANGE specifically, where the ENTIRE viewport's worth of
                            // tiles (plus overscan) all need a fallback synthesized in the same
                            // OnViewChangedCore call - see ProcessFallbackChunk's doc comment for
                            // the fix (defer + chunk it, same shape as ContinueDraw's chunked
                            // point-label draw).
                            newFallbacksNeeded.Add(Tuple.Create(z, wrappedX, y, key));
                        }
                    }

                    // Always queue the real render unless the EXACT tile is already cached -
                    // a displayed fallback still needs replacing with the real thing. Tiles
                    // already known to have no data at all are skipped too: without that, an
                    // empty tile is never cached (see RenderTileAsync's !hasData branch), so
                    // it would be re-rendered from scratch on every single pan frame forever,
                    // burning CPU that in-view tiles need.
                    if (!_renderCache.ContainsKey(key) && !_knownEmpty.Contains(key))
                    {
                        LinkedListNode<Tuple<int, int, int, string>> existingNode;
                        if (_queuedNodes.TryGetValue(key, out existingNode))
                        {
                            // Still merely queued (not yet dequeued into an active render) -
                            // see PHONE-TILE-QUEUE-PLAN.md's upgrade/downgrade section. Only
                            // move it if its tier actually disagrees with today's
                            // classification; re-appending an unchanged tile every call would
                            // needlessly reorder tiles that don't need reordering.
                            bool inVisibleTier = ReferenceEquals(existingNode.List, _visibleQueue);
                            if (inVisibleTier != isStrictlyVisible)
                            {
                                existingNode.List.Remove(existingNode);
                                (isStrictlyVisible ? _visibleQueue : _overscanQueue).AddLast(existingNode);
                            }
                        }
                        else if (!_pending.Contains(key))
                        {
                            // Not in _queuedNodes and not in _pending at all -> genuinely new.
                            // (If it WERE in _pending but not _queuedNodes, it's already
                            // actively rendering - nothing to enqueue or reclassify.)
                            EnqueueRender(z, wrappedX, y, key, isStrictlyVisible);
                            queuedThisCall++;
                        }
                    }
                }
            }

            // Prune queued-but-not-yet-started tiles that scrolled entirely out of the loaded
            // (overscanned) rect before their turn came - see PHONE-TILE-QUEUE-PLAN.md's
            // "Pruning" section. Safe against anything actively rendering: PumpRenderQueue
            // removes a tile from _queuedNodes at the moment it's dequeued to start, so this
            // Except() can never see (or touch) an in-flight render.
            if (_queuedNodes.Count > 0)
            {
                foreach (var staleKey in _queuedNodes.Keys.Except(visible).ToList())
                {
                    var node = _queuedNodes[staleKey];
                    node.List.Remove(node);
                    _queuedNodes.Remove(staleKey);
                    _pending.Remove(staleKey);
                }
            }

            foreach (var key in _activeTiles.Keys.Except(visible).ToList())
            {
                _canvas.Children.Remove(_activeTiles[key]);
                _activeTiles.Remove(key);
            }

            StartFallbackProcessing(newFallbacksNeeded);

            PublishActiveLabels();

            if (queuedThisCall > 0) PerfCounters.Increment("Renderer.TilesQueued", queuedThisCall);
        }

        /// <summary>Replaces the fallback work queue wholesale with THIS call's set (see
        /// _pendingFallbacks' own doc comment) and (re)starts the chunked timer if there's
        /// anything to do.</summary>
        private void StartFallbackProcessing(List<Tuple<int, int, int, string>> fallbacksNeeded)
        {
            _pendingFallbacks = fallbacksNeeded;
            _fallbackIndex = 0;

            if (_pendingFallbacks.Count == 0)
            {
                _fallbackTimer?.Stop();
                return;
            }

            if (_fallbackTimer == null)
            {
                _fallbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1) };
                _fallbackTimer.Tick += (s, e) => ProcessFallbackChunk();
            }
            _fallbackTimer.Start();
        }

        /// <summary>Runs BuildFallback+DisplayTile for a time-boxed batch of tiles per tick,
        /// then yields back to the UI thread's message loop - same chunking shape as
        /// ContinueDraw's point-label draw (a DispatcherTimer with a per-tick time budget,
        /// rather than either doing everything in one call or moving the work to a background
        /// thread - DisplayTile needs a WriteableBitmap, which must be constructed on the UI
        /// thread on this host, so backgrounding would still need to hop back for the actual
        /// display step anyway). Fixes a real, reported symptom: a zoom change queues a
        /// fallback for the WHOLE newly-visible viewport (plus overscan) in one
        /// OnViewChangedCore call, and doing all of that inline froze the UI thread for up to a
        /// second before anything - not even the loading spinner - could show.</summary>
        private void ProcessFallbackChunk()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (_fallbackIndex < _pendingFallbacks.Count && sw.ElapsedMilliseconds < FallbackBudgetMsPerTick)
            {
                var t = _pendingFallbacks[_fallbackIndex];
                _fallbackIndex++;

                int z = t.Item1, x = t.Item2, y = t.Item3;
                string key = t.Item4;

                // Skip stale entries - a real render, a fresher fallback pass, or another zoom
                // change may have already handled (or invalidated) this tile since it was
                // queued. Cheap re-checks, same safety margin DisplayTile's own z-check gives
                // its callers elsewhere.
                if (z != _currentZoom) continue;
                if (_activeTiles.ContainsKey(key)) continue;

                int[] fallback = BuildFallback(z, x, y);
                if (fallback != null) DisplayTile(fallback, key, z, x, y);
            }

            if (_fallbackIndex >= _pendingFallbacks.Count) _fallbackTimer.Stop();
        }

        /// <summary>Tells LabelModule (or any future consumer) what's on screen and where -
        /// see Core/Messages.cs's ActiveTileLabels doc comment for why this is a full replace,
        /// not incremental add/remove. Called at the end of every real tile-grid recompute
        /// (OnViewChangedCore - positions and/or the active set may have changed) and again
        /// whenever a real render lands for a tile that's still on screen (new labels became
        /// available without a view change).
        ///
        /// Left/Top published here are SCREEN-space (view-relative), computed fresh against
        /// the CURRENT live view - NOT the same thing as Canvas.GetLeft/GetTop any more. Since
        /// RepositionCanvas's doc comment: each Image's own Canvas.Left/Top is now an ABSOLUTE
        /// tile-grid position (x*TileSize), set once and never touched again, with the
        /// view-relative offset applied once for the whole canvas via _canvasTransform. So
        /// "screen position" = "absolute position" + "current canvas transform", computed here
        /// explicitly rather than read back from the DP (which is now the WRONG value for this
        /// purpose - it's the tile's fixed grid position, not where it currently appears).
        /// LabelModule needs the screen-space value: it adds a label's own (X,Y) offset
        /// directly to this Left/Top to get a screen anchor (see BuildPointPending's caller).
        /// Computing fresh from _context.View.Current here (rather than trusting whatever
        /// OnViewChangedCore's own startX/startY happened to be) is also correct for the
        /// second call site below (a background render landing outside any recompute) -
        /// "the current view, right now" is exactly what both callers need.</summary>
        private void PublishActiveLabels()
        {
            MapViewState view = _context.View.Current;
            double mapSize = TileSize * Math.Pow(2, view.Zoom);
            double startX = Math.Round(view.CenterX * mapSize - view.ViewportWidth / 2);
            double startY = Math.Round(view.CenterY * mapSize - view.ViewportHeight / 2);

            // Deliberately UNROTATED (plain translate, same as before rotation existed) - see
            // br4-research/PHONE-ROTATION-PLAN.md Design §5. LabelModule applies the rotation
            // itself, around the viewport center in this same unrotated screen space, which is
            // provably identical to the canvas's own [[Rotate around centerPx/centerPy in local
            // space], then translate] group transform (RepositionCanvas): substituting
            // local-centerPx = unrotatedScreen-viewportWidth/2 and centerPx-startX =
            // viewportWidth/2 into that composition collapses to "rotate (unrotatedScreen -
            // viewportCenter) then add viewportCenter back" - exactly LabelModule's
            // RotateAroundViewportCenter. Keeping the rotation OFF this published value (rather
            // than pre-rotating it here) means LabelModule can also rotate a label's own local
            // (X,Y) offset by the same transform before combining with tile.Left/Top - if this
            // were pre-rotated, that per-label offset would need a second, separate rotation
            // step to line up with it instead of a single combined one.
            var tiles = new Dictionary<string, TileLabelInfo>();
            foreach (var kv in _activeTiles)
            {
                List<LabelCandidate> labels;
                if (!_labelCache.TryGetValue(kv.Key, out labels)) continue; // fallback tile, no real labels yet

                tiles[kv.Key] = new TileLabelInfo
                {
                    Left = Canvas.GetLeft(kv.Value) - startX,
                    Top = Canvas.GetTop(kv.Value) - startY,
                    Labels = labels,
                };
            }

            // See ActiveTileLabels.TilesInFlight's doc comment. _pending is UI-thread-only
            // state already (this whole method runs on the UI thread), so no extra
            // synchronization is needed to read it here. _pending alone is sufficient post
            // PHONE-TILE-QUEUE-PLAN.md's two-tier queue: it's added to at the same moment a
            // tile enters either queue and removed only on real completion OR a prune (which
            // clears both the queue node and _pending together, see OnViewChangedCore's
            // pruning block) - so it can never be true while both queues are empty and
            // nothing is actively rendering.
            bool tilesInFlight = _pending.Count > 0;

            // _zoomLoadInFlight self-clears here rather than at each individual completion
            // path (RenderTileAsync's two outcomes, the fallback-chunk skip cases, pruning) -
            // this method already runs after every one of those (see its own doc comment,
            // "called... again whenever a real render lands"), so checking once here catches
            // every path for free instead of duplicating the same _pending.Count==0 check at
            // each call site.
            if (_zoomLoadInFlight && !tilesInFlight) _zoomLoadInFlight = false;

            _context.Bus.Publish(new ActiveTileLabels { Tiles = tiles, TilesInFlight = tilesInFlight, ZoomTilesLoading = _zoomLoadInFlight });
        }

        /// <summary>Queues a render instead of firing it immediately - a burst of panning can
        /// bring 10-15 new tiles into view in one OnViewChanged call, and firing all of them
        /// as concurrent Task.Run bodies at once was a real, reported bug ("the app doesn't
        /// react for 2s" while panning): each render is genuinely expensive on this hardware
        /// (200-800ms of CPU-bound rasterization, confirmed by the render-tile perf log), and
        /// a dozen of those competing for the same limited cores starves the UI thread of the
        /// CPU time it needs to process input at all - "background" only means "not blocking
        /// by contract", not "free", and a thread-pool stampede is still real contention.
        /// MaxConcurrentRenders bounds how many run at once; everything else waits in the
        /// visible/overscan queues (PHONE-TILE-QUEUE-PLAN.md) and starts as soon as a slot
        /// frees up (PumpRenderQueue, called from both of RenderTileAsync's completion paths
        /// below).</summary>
        // ---- startup tile-load timing (cache HITS only): one line per 10 tiles --------------------
        private static readonly System.Diagnostics.Stopwatch _tlClock = System.Diagnostics.Stopwatch.StartNew();
        private static int _tlCount;
        private static long _tlBody, _tlUiWait, _tlUiRun;
        private static long _tlFirstEnqueueMs = -1, _tlFirstBodyMs = -1;

        private static void RecordHitTiming(long bodyStart, long bodyEnd, long uiStart, long uiEnd)
        {
            System.Threading.Interlocked.Add(ref _tlBody, bodyEnd - bodyStart);
            System.Threading.Interlocked.Add(ref _tlUiWait, uiStart - bodyEnd);
            System.Threading.Interlocked.Add(ref _tlUiRun, uiEnd - uiStart);
            int n = System.Threading.Interlocked.Increment(ref _tlCount);
            if (n % 10 != 0) return;
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency / n;
            double readMs, decodeMs;
            DiskTileCache.GetHitTiming(out readMs, out decodeMs);
            System.Diagnostics.Debug.WriteLine("[TileLoad] " + n + " cache-hit tiles, " + (_tlClock.ElapsedMilliseconds - _tlFirstEnqueueMs) +
                " ms since first request (first render began " + (_tlFirstBodyMs - _tlFirstEnqueueMs) + " ms after it); avg per tile: background " + (_tlBody * f).ToString("F0") + " ms (file read " + (readMs / n).ToString("F0") +
                ", decode " + (decodeMs / n).ToString("F0") + "), waited for UI thread " + (_tlUiWait * f).ToString("F0") +
                " ms, UI work " + (_tlUiRun * f).ToString("F0") + " ms");
        }

        private void EnqueueRender(int z, int x, int y, string key, bool isVisible)
        {
            if (_tlFirstEnqueueMs < 0) _tlFirstEnqueueMs = _tlClock.ElapsedMilliseconds;
            _pending.Add(key);
            var node = new LinkedListNode<Tuple<int, int, int, string>>(Tuple.Create(z, x, y, key));
            (isVisible ? _visibleQueue : _overscanQueue).AddLast(node);
            _queuedNodes[key] = node;
            PumpRenderQueue();
        }

        /// <summary>Visible tier always drains first, per PHONE-TILE-QUEUE-PLAN.md - only
        /// pulls from the overscan tier once the visible tier is completely empty, so tiles
        /// the user is actually looking at a hole for never wait behind overscan-margin
        /// tiles. Also enforces MaxConcurrentOverscanRenders's lower concurrency cap once
        /// that happens (see its doc comment) - laggy panning while overscan tiles rendered
        /// in the background was a real, reported symptom of running both render threads flat
        /// out with nothing left for the UI thread on this dual-core hardware.</summary>
        private void PumpRenderQueue()
        {
            while (_activeRenderCount < MaxConcurrentRenders)
            {
                var node = _visibleQueue.First;
                if (node == null)
                {
                    // Only overscan-tier work left - throttle down to
                    // MaxConcurrentOverscanRenders instead of the full MaxConcurrentRenders,
                    // so at least one core stays free for the UI thread. As soon as a new
                    // visible tile shows up (next OnViewChangedCore/EnqueueRender call), this
                    // loop runs again and happily uses the freed-up second slot for it.
                    if (_activeRenderCount >= MaxConcurrentOverscanRenders) break;
                    node = _overscanQueue.First;
                    if (node == null) break;
                }

                node.List.Remove(node);
                _queuedNodes.Remove(node.Value.Item4);
                _activeRenderCount++;
                RenderTileAsync(node.Value.Item1, node.Value.Item2, node.Value.Item3, node.Value.Item4, _tileRenderScale);
            }
        }

        /// <summary>NoInlining, same JIT-isolation discipline as DirectXSpikeLauncher/
        /// D2DTileSpikeLauncher/D2DDeviceHost.Create's own doc comment - this is the one call
        /// site in the production render path (not a throwaway spike button) that first
        /// touches SharpDX.Direct3D11/Direct2D1 types, so a load or device-creation failure on
        /// some real device/driver combination this wasn't tested against surfaces as a
        /// catchable exception here rather than a crash. Attempted once per app session
        /// (_gpuHostInitAttempted) rather than retried per tile - a real device-creation
        /// failure is not transient, and retrying it 56 times during one initial load would
        /// just burn time re-failing the same way; falls back to the CPU sink for the rest of
        /// the session instead.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private D2DDeviceHost GetOrCreateGpuHost()
        {
            // MaxConcurrentRenders=2 background render bodies can both reach this on the very
            // first tile load before _gpuHostInitAttempted flips - lock rather than risk two
            // concurrent Device.Create calls (or a torn read of the field) racing.
            lock (_gpuHostInitLock)
            {
                if (_gpuHostInitAttempted) return _gpuHost;
                _gpuHostInitAttempted = true;
                try
                {
                    // PHONE-TILE-SCALE-PLAN.md Design §4, option (b): size the GPU device's
                    // fixed offscreen buffer ONCE, up front, for the LARGEST possible render
                    // scale (2.0x) rather than recreating the device on a scale change (a code
                    // path that doesn't exist anywhere else in this app yet). A smaller-scale
                    // tile render just uses a sub-region of this same headroom.
                    const double maxScale = 2.0;
                    int bufSize = (int)Math.Round(TileRenderer.OutputSize * maxScale) + (int)(2 * TileRenderer.Margin * maxScale);
                    _gpuHost = D2DDeviceHost.Create(bufSize);
                    PerfCounters.Increment("Gpu.HostCreated");
                }
                catch (Exception ex)
                {
                    // Swallow and fall back - see doc comment. PerfCounters is the only logging
                    // surface reachable from this background thread without a UI-thread hop.
                    PerfCounters.Increment("Gpu.HostCreateFailed");
                    System.Diagnostics.Debug.WriteLine("D2DDeviceHost.Create failed, falling back to CPU tile sink: " + ex);
                    _gpuHost = null;
                }
                return _gpuHost;
            }
        }

        /// <summary>Runs a tile render on its OWN thread instead of the shared thread pool. At startup the
        /// pool is full of blocked work (synchronous file/HTTP waits in the caches, POI and route
        /// loading), and the pool only adds a thread every ~0.5-1 s, so the first tile renders sat in the
        /// pool's queue for ~9 s (log: 10 cache-hit tiles done after 10 s although each takes ~60 ms; the
        /// 3D page's tile tasks showed the same: "waited 1986 ms for a pool thread"). RenderTileAsync is
        /// already limited to MaxConcurrentRenders at a time, so this is at most 2 extra threads.</summary>
        private void RunTileDedicated(string what, Action body, Action<Exception> onFailure)
        {
            System.Threading.Tasks.Task.Factory.StartNew(() =>
            {
                try { body(); }
                catch (Exception ex)
                {
                    _context.Log.Error("Background", what + " failed", ex);
                    if (onFailure != null) onFailure(ex);
                }
            }, System.Threading.CancellationToken.None, System.Threading.Tasks.TaskCreationOptions.LongRunning,
               System.Threading.Tasks.TaskScheduler.Default);
        }

        private void RenderTileAsync(int z, int x, int y, string key, double scale)
        {
            RunTileDedicated(
                "render tile " + key,
                () =>
                {
                    // GetOrCreateGpuHost touches SharpDX only inside its own NoInlining wrapper
                    // (see its doc comment) - safe to call from this background render body
                    // regardless of UseGpuTileSink's value or whether GPU init has already
                    // failed once this session.
                    // A DiskTileCache hit supplies this tile's pixels AND its label candidates
                    // from an earlier session, so on a FULL hit TileRenderer.Render is not called
                    // at all - which is the entire point of the cache and where ~1.5s per tile
                    // went before (see DiskTileCache's own doc comment for the breakdown; the
                    // short version is that Render was being run in full, source fetch and
                    // raster-background decode included, purely to re-derive the labels).
                    //
                    // A previous version of this used the disk pixels only as a "preview" and
                    // then rendered normally anyway - which made every tile strictly SLOWER
                    // (disk read + full render + two WriteableBitmap uploads), the regression
                    // l1020perflog11.txt shows.
                    long bodyStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (_tlFirstBodyMs < 0) _tlFirstBodyMs = _tlClock.ElapsedMilliseconds;
                    int tileSize = (int)Math.Round(BaseTileSize * scale);
                    List<LabelCandidate> diskLabels;
                    int[] diskPixels = DiskTileCache.TryLoad(z, x, y, scale, tileSize, out diskLabels, _tileStore.Style.Suffix);
                    bool fromDisk = diskPixels != null;
                    bool fullHit = fromDisk && diskLabels != null;

                    bool hasData;
                    List<LabelCandidate> labels;
                    int[] pixels;
                    long renderStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    D2DTileSink gpuSink = null; // captured so its per-tile Metrics can be logged below - see D2DTileSink.Metrics's doc comment

                    if (fullHit)
                    {
                        pixels = diskPixels;
                        labels = diskLabels;
                        // Provably safe rather than assumed: Save below is only ever called
                        // `if (hasData && !fromDisk)`, so a tile being in the cache at all means
                        // it was a tile with data. Nothing needs Render to re-derive that.
                        hasData = true;
                        PerfCounters.Increment("Tile.DiskCacheFullHit");
                    }
                    else
                    {
                        Func<PixelBuffer, ITileDrawSink> sinkFactory = null;
                        if (fromDisk)
                        {
                            // Pixels but no labels - a pre-v2 file, or one whose label blob failed
                            // to decode. Render against a NullTileDrawSink so the (cheap) feature
                            // walk still rebuilds the LabelCandidate list while the expensive
                            // Fill/Stroke work is skipped. This is the pre-v2 behaviour, kept as a
                            // graceful degradation rather than turning such a file into a hard
                            // miss; it self-corrects on the Save below... except that Save is
                            // skipped for fromDisk tiles, so these files stay pixels-only until
                            // evicted. That's acceptable - it's a one-off population of stale
                            // files, not a steady state.
                            sinkFactory = buf => new NullTileDrawSink(buf);
                        }
                        else if (UseGpuTileSink)
                        {
                            var host = GetOrCreateGpuHost();
                            if (host != null) sinkFactory = buf => gpuSink = new D2DTileSink(host, buf);
                        }

                        using (PerfCounters.Time("Tile/Render (total)", onUiThread: false))
                            pixels = TileRenderer.Render(_style, _tileStore, _imageDecoder, z, x, y, out hasData, out labels, sinkFactory, (float)scale);

                        // NullTileDrawSink.Finish returns null by design - the real pixels came
                        // off disk. Counters split the three paths so the perf log shows which one
                        // is actually being taken instead of it having to be inferred from timings.
                        if (fromDisk)
                        {
                            pixels = diskPixels;
                            PerfCounters.Increment("Tile.DiskCachePixelsOnlyHit");
                        }
                        else
                        {
                            PerfCounters.Increment("Tile.DiskCacheMiss");
                        }
                    }

                    // Per-tile GPU diagnostics - deliberately NOT gated behind a sample rate:
                    // only fires for GPU-sink tiles (UseGpuTileSink's own tile count, not every
                    // CPU tile - the flood this project already removed once, see
                    // EnqueueRender's doc comment on the old per-tile log line), and is exactly
                    // what's needed right now to see where Tile/Render's unaccounted time (the
                    // gap between it and the sum of Store/Parse/Fill/Stroke/.../Crop) is going.
                    if (gpuSink != null)
                    {
                        double totalMs = (System.Diagnostics.Stopwatch.GetTimestamp() - renderStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        _context.Log.Info("Renderer", "GPU tile " + key + " total=" + totalMs.ToString("F1") + "ms " + gpuSink.Metrics);
                    }

                    // Was an unconditional per-tile log line - one per tile per zoom ever
                    // (thanks to _renderCache/_knownEmpty) so it couldn't flood the window the
                    // way per-pan-frame logging would, but at tens/hundreds of tiles during an
                    // initial load it still buried the signal in noise. "Tile/Render (total)"
                    // above (plus TileRenderer's own Tile/Store,Parse,Raster/*,Crop sub-buckets)
                    // answers the same question - and the SUM across all tiles, not one line
                    // per tile to eyeball - in the periodic PerfCounters flush instead.
                    PerfCounters.Increment(hasData ? "Tile.Rendered" : "Tile.Empty");
                    if (labels != null && labels.Count > 0) PerfCounters.Increment("Tile.LabelsFound", labels.Count);

                    // Marshal back to the UI thread for EVERYTHING past this point - _pending/
                    // _renderCache/_activeTiles are UI-thread-only state (see the field group's
                    // doc comment). Previously onFailure removed from _pending straight from
                    // this background thread on a real error, racing with OnViewChanged's own
                    // UI-thread mutations of the same HashSet - that's the likely cause of the
                    // "tiles sometimes don't show, fixes itself on a nudge" bug: a corrupted
                    // HashSet occasionally drops or duplicates an entry, silently disabling
                    // retries for that key until something else (a nudge) touches it again.
                    long bodyEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                    bool timedHit = fullHit;
                    _context.Ui.RunOnUiThread(() =>
                    {
                      long uiStart = System.Diagnostics.Stopwatch.GetTimestamp();
                      try
                      {
                        _pending.Remove(key);
                        _activeRenderCount--;
                        PumpRenderQueue();

                        // A render started before a since-changed scale is the WRONG PIXEL SIZE
                        // for _renderCache/DisplayTile now (see OnViewChangedCore's
                        // scale-changed branch) - drop it outright, same as a stale zoom. The
                        // tile grid recompute that triggered the scale change already
                        // re-queued everything needed at the new scale.
                        if (scale != _currentTileRenderScale) return;

                        // A background-only result (no BR4 data tile found at all, not just
                        // sparse content) is deliberately NOT cached/displayed - caching it
                        // would poison future fallback lookups with an authoritative-looking
                        // blank tile, and displaying it would replace a perfectly good
                        // fallback approximation with a strictly worse blank one. This is
                        // exactly the "zoom with no data" case - leave the fallback (already
                        // shown by OnViewChanged, if one existed) in place.
                        if (!hasData)
                        {
                            _knownEmpty.Add(key);
                            return;
                        }

                        CacheTile(key, pixels, labels ?? new List<LabelCandidate>());
                        if (z == _currentZoom)
                        {
                            // PHONE-HILLSHADE-PLAN.md (separate-overlay rewrite) Stage 5 - this
                            // module is pure vector-tile rendering again; hillshade is its own
                            // module (Modules/Hillshade/HillshadeModule.cs) entirely decoupled
                            // from this render path, not a follow-up step here any more.
                            DisplayTile(pixels, key, z, x, y);
                            PublishActiveLabels(); // new labels available now, don't wait for the next pan
                        }
                      }
                      finally
                      {
                        if (timedHit) RecordHitTiming(bodyStart, bodyEnd, uiStart, System.Diagnostics.Stopwatch.GetTimestamp());
                      }
                    });

                    // Persist to disk AFTER queuing the UI-thread display above, not before -
                    // this thread is already off the UI thread either way, but ordering it last
                    // means the disk write's I/O latency never delays the tile actually showing
                    // up on screen. See DiskTileCache's own doc comment for the format/eviction.
                    // A background-only result is skipped, same reasoning as the !hasData branch
                    // above (_knownEmpty/_renderCache): don't let a blank tile permanently occupy
                    // one of the 500 disk slots. Skipped on a cache hit too, obviously - the
                    // bytes we'd write are the ones we just read.
                    if (hasData && !fromDisk) DiskTileCache.Save(z, x, y, scale, pixels, labels, _tileStore.Style.Suffix);
                },
                ex =>
                {
                    _context.Ui.RunOnUiThread(() =>
                    {
                        _pending.Remove(key);
                        _activeRenderCount--;
                        PumpRenderQueue();
                        _context.Log.Error(Id, "render tile " + key + " failed", ex);
                    });
                });
        }

        /// <summary>Positioned in ABSOLUTE tile-grid space (x*TileSize, y*TileSize), never
        /// view-relative - see RepositionCanvas's doc comment: _canvas itself now carries ONE
        /// RenderTransform for the whole view-relative offset, updated every frame independent
        /// of this method, so a tile's own Left/Top never needs to change again after being set
        /// once here. This is a STRICT improvement over the old view-relative scheme (positions
        /// recomputed from the live view at DisplayTile time, to avoid a background render
        /// landing at a since-stale position - see git history for that bug) - an absolute grid
        /// position can never go stale no matter how long the render took or how far the view
        /// has moved since, so the fix that comment used to describe is now structural rather
        /// than something DisplayTile has to actively re-derive.</summary>
        private void DisplayTile(int[] pixels, string key, int z, int x, int y)
        {
            if (z != _currentZoom) return; // stale - a zoom change since this was queued/cached

            double left = x * TileSize;
            double top = y * TileSize;

            WriteableBitmap wb;
            using (PerfCounters.Time("Tile/Upload", onUiThread: true))
            {
                wb = new WriteableBitmap(TileSize, TileSize);
                using (var stream = wb.PixelBuffer.AsStream())
                {
                    var bytes = new byte[pixels.Length * 4];
                    Buffer.BlockCopy(pixels, 0, bytes, 0, bytes.Length);
                    stream.Write(bytes, 0, bytes.Length);
                }
                wb.Invalidate();
            }

            var image = new Image { Source = wb, Width = TileSize, Height = TileSize };
            Canvas.SetLeft(image, left);
            Canvas.SetTop(image, top);

            // Replace whatever's currently shown for this slot (a fallback approximation, or
            // nothing) rather than skipping - this is how a fallback placeholder gets swapped
            // out for the real render once it lands (the deflicker behaviour).
            Image existing;
            if (_activeTiles.TryGetValue(key, out existing))
                _canvas.Children.Remove(existing);

            _canvas.Children.Add(image);
            _activeTiles[key] = image;
        }

        /// <summary>Synthesizes a same-size approximation of (z,x,y) from whatever's already in
        /// _renderCache, or null if nothing usable is cached. Tries coarser ancestors first (one
        /// cache hit gives full, gapless coverage - the "zoom out to a level with no data"
        /// case) then finer descendants (may leave gaps where a child was never cached,
        /// acceptable for a placeholder - the "zoom in past available data" case). Ported
        /// verbatim from MainWindow.xaml.cs's BuildFallback/CropAndUpscale/
        /// DownsampleBlockInto.</summary>
        private int[] BuildFallback(int z, long x, long y)
        {
            for (int d = 1; d <= MaxAncestorSearchDepth && z - d >= MinZoom; d++)
            {
                int az = z - d;
                long ax = x >> d, ay = y >> d;
                string key = az + "_" + WrapTileX(ax, az) + "_" + ay;

                int[] ancestor;
                if (_renderCache.TryGetValue(key, out ancestor))
                    return CropAndUpscale(ancestor, (int)(x - (ax << d)), (int)(y - (ay << d)), d, TileSize);
            }

            for (int d = 1; d <= MaxDescendantSearchDepth && z + d <= MaxZoom; d++)
            {
                int fz = z + d;
                int n = 1 << d;
                int blockSize = TileSize / n;
                int[] target = null;

                for (int cy = 0; cy < n; cy++)
                {
                    for (int cx = 0; cx < n; cx++)
                    {
                        long fx = (x << d) + cx, fy = (y << d) + cy;
                        string key = fz + "_" + WrapTileX(fx, fz) + "_" + fy;

                        int[] child;
                        if (!_renderCache.TryGetValue(key, out child)) continue;

                        if (target == null) target = new int[TileSize * TileSize];
                        DownsampleBlockInto(child, target, cx * blockSize, cy * blockSize, blockSize, TileSize);
                    }
                }
                if (target != null) return target;
            }

            return null;
        }

        // tileSize is passed in (not read from the instance `TileSize` property, since these
        // stay `static` - no instance state needed beyond the one value) - PHONE-TILE-SCALE-
        // PLAN.md Design §2: the fallback synthesis path needs the CURRENT scaled tile size
        // threaded through consistently, since it's all internally-consistent index math
        // against ONE shared size (a mismatch here would silently corrupt/crop the fallback).
        private static int[] CropAndUpscale(int[] ancestor, int childX, int childY, int d, int tileSize)
        {
            int n = 1 << d;
            int blockSize = tileSize / n;
            int srcOx = childX * blockSize, srcOy = childY * blockSize;

            var dst = new int[tileSize * tileSize];
            for (int py = 0; py < tileSize; py++)
            {
                int sy = srcOy + py / n;
                for (int px = 0; px < tileSize; px++)
                {
                    int sx = srcOx + px / n;
                    dst[py * tileSize + px] = ancestor[sy * tileSize + sx];
                }
            }
            return dst;
        }

        private static void DownsampleBlockInto(int[] child, int[] target, int dstOx, int dstOy, int blockSize, int tileSize)
        {
            for (int by = 0; by < blockSize; by++)
            {
                int sy = by * tileSize / blockSize;
                for (int bx = 0; bx < blockSize; bx++)
                {
                    int sx = bx * tileSize / blockSize;
                    target[(dstOy + by) * tileSize + (dstOx + bx)] = child[sy * tileSize + sx];
                }
            }
        }

        private void CacheTile(string key, int[] pixels, List<LabelCandidate> labels)
        {
            if (!_renderCache.ContainsKey(key)) _cacheOrder.Add(key);
            _renderCache[key] = pixels;
            _labelCache[key] = labels;

            while (_cacheOrder.Count > MaxCachedTiles)
            {
                string oldest = _cacheOrder[0];
                _cacheOrder.RemoveAt(0);
                _renderCache.Remove(oldest);
                _labelCache.Remove(oldest);
            }
        }

        private static long WrapTileX(long x, int zoom)
        {
            long maxTiles = 1L << zoom;
            return ((x % maxTiles) + maxTiles) % maxTiles;
        }
    }
}
