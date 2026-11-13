using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Br4Decoder;
using MapRender.D3D;
using MapRender.Label;
using MapRender.Platform;
using MapRender.Render;
using MapRender.Style;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;
using Vec2 = MapRender.Raster.Vec2; // avoids MapRender.Raster.FillRule colliding with System.Windows.Media.FillRule

namespace MapRender.TestApp
{
    /// <summary>
    /// Phase 3c: virtualized tile-grid viewer, ported from HikeMapy.TileMapControl's
    /// UpdateTiles/LoadTile/DisplayTile pattern (see TileMapControl.xaml.cs:265-410) with two
    /// swaps - TileRenderer.Render(...) as the tile source instead of an HTTP raster fetch,
    /// and mouse-drag pan / mouse-wheel zoom instead of touch manipulation. Kept a close port
    /// deliberately (per the Phase 3c plan) so this same viewport/load/evict logic can be
    /// ported again to the real Phase 5 WP8.1 host with minimal changes.
    ///
    /// Layer structure (see MainWindow.xaml's comment too): MapCanvas holds the rendered
    /// raster tiles - this is the layer a future whole-map RotateTransform would apply to.
    /// PinCanvas sits above it, always screen-upright, reserved for Phase 6's upright labels
    /// and Phase 7's POI pins so they never need to counter-rotate.
    ///
    /// Cross-zoom render cache and fallback synthesis: every rendered tile's pixels are kept
    /// in _renderCache (keyed by zoom_x_y, independent of what's currently on screen) until
    /// evicted by the FIFO cap. Whenever a tile slot needs to be filled and the exact zoom/x/y
    /// isn't cached yet, BuildFallback synthesizes a same-size (256x256) approximation from a
    /// cached ANCESTOR (coarser zoom, crop+nearest-upscale) or cached DESCENDANTS (finer zoom,
    /// nearest-downsample+composite) before the real render finishes - this is what makes
    /// zooming instant/flicker-free (old-zoom content approximates the new zoom immediately,
    /// then gets replaced tile-by-tile as real renders land) and is exactly the same mechanism
    /// the user wants reused on the phone for offline/no-signal degradation: reuse whatever
    /// zoom IS cached/downloaded rather than showing blank. Always synthesizes into exactly
    /// one 256x256 buffer (never holds an oversized intermediate) - reusing many fine-zoom
    /// descendants to approximate one coarse tile downsamples directly into that single
    /// buffer, per the user's explicit memory-usage note.
    /// </summary>
    public partial class MainWindow : Window
    {
        internal const int TileSize = 256;

        // Halo copies per glyph. Real, measured cost driver (RENDERER-PLAN.md's Phase 6c perf
        // investigation): 50,722 actual DrawText calls for only 6,223 glyphs in one real
        // rebuild - an ~8x multiplier, exactly matching the original 8-offset-copy halo
        // technique. Halved to 4 (cardinal directions only, N/E/S/W) - a real, deliberate
        // fidelity-vs-cost tradeoff (a slightly coarser halo, most visible on diagonal glyph
        // edges), not just a cosmetic knob - the WP8.1/Lumia target is real hardware, much
        // weaker than this desktop dev machine, so cost reduction here matters beyond just
        // this viewer's own smoothness.
        private const int HaloOffsetCount = 4;
        private const int MinZoom = 1;
        private const int MaxZoom = 20;

        // FIFO cap on _renderCache - not true LRU, good enough for a desktop dev/QA tool.
        // 400 tiles * 256*256*4 bytes =~ 100MB.
        private const int MaxCachedTiles = 400;

        private const int MaxAncestorSearchDepth = 8;   // 2^8 = 256x zoomed-out crop, coarsest useful fallback
        private const int MaxDescendantSearchDepth = 3; // 2^3 x 2^3 = 64 child lookups, bounded cost

        private readonly Dictionary<string, Image> _activeTiles = new Dictionary<string, Image>();
        private readonly HashSet<string> _fallbackKeys = new HashSet<string>(); // subset of _activeTiles.Keys currently showing a synthesized approximation, not the real render
        private readonly HashSet<string> _pendingTiles = new HashSet<string>();

        private readonly Dictionary<string, int[]> _renderCache = new Dictionary<string, int[]>();
        private readonly List<string> _cacheOrder = new List<string>(); // insertion order, for FIFO eviction

        private Canvas _pinCanvas;
        private Image _labelOverlayImage;

        // The view state _labelOverlayImage's CONTENT was actually rendered for - used to
        // cheaply reposition (translate) the existing overlay during an active pan, instead of
        // leaving it frozen at its old screen position until the debounced rebuild lands (a
        // real, immediately-reported regression from adding the debounce - RENDERER-PLAN.md's
        // Phase 6c perf section). Only valid for a pure center (pan) change - see
        // RepositionLabelOverlay's doc comment for why rotation/zoom changes can't be
        // represented this way and are deliberately left alone (frozen until the real rebuild,
        // same as before - rotation is a rare discrete button click here, not a continuous
        // drag, so a brief lag there is a much smaller problem than the pan case).
        private double _labelOverlayCenterX, _labelOverlayCenterY, _labelOverlayRotationDegrees;
        private int _labelOverlayZoom = -1;

        private MapStyle _style;
        private ITileStore _tileStore;
        private FileTileStore _fileTileStore; // same instance as _tileStore, concrete type - needed for GetElevationTileBytes (not part of ITileStore)
        private IImageDecoder _imageDecoder;

        // Phase 4b: real-time GPU hillshade/slope-color. Created once at startup (WARP
        // fallback, same as Br4Decoder.exe hillshadetest); null if no D3D11 device could be
        // created at all, in which case tiles just render without shading - graceful
        // degradation of one optional layer, not a hard dependency.
        private Device _d3dDevice;
        private DeviceContext _d3dContext;
        private HillshadeRenderer _hillshadeRenderer;
        private string _d3dInitError;

        // Whole-map rotation. Applied only to MapCanvas (see MainWindow.xaml's layer-structure
        // comment) - PinCanvas stays upright.
        private double _rotationDegrees;

        // Light mode (RENDERER-PLAN.md Phase 4b). Fixed = world-relative (mapy.cz's default):
        // sun direction never changes, so rotating an already-shaded tile is geometrically
        // correct without any reshade - the whole tile grid just spins as one image, cheap.
        // ScreenRelative: the sun direction is rotated opposite the current heading so it
        // always appears to come from the same place ON SCREEN (e.g. always upper-right)
        // regardless of map heading - this REQUIRES a reshade on every rotation change, since
        // the shading baked into each tile's pixels depends on heading now. Reshading only the
        // currently-active tiles (not a full cache invalidation) keeps this cheap; button-
        // stepped rotation (no continuous drag-to-rotate gesture exists in this UI) naturally
        // throttles how often it fires, so no separate ~5fps timer is needed here.
        private bool _screenRelativeLight;

        // Raw (pre-hillshade) CPU vector-render pixels for whatever's currently in
        // _activeTiles - kept only so ReshadeActiveTiles can re-run GPU shading with a new sun
        // direction without re-rendering vector geometry from scratch. NOT part of
        // _renderCache (that holds the final, already-shaded pixels every other code path
        // expects) - evicted in lockstep with _activeTiles everywhere that dictionary is
        // cleared/pruned.
        private readonly Dictionary<string, int[]> _activeRawVectorPixels = new Dictionary<string, int[]>();

        // Phase 6a: upright text labels. Collected alongside a tile's pixels (TileRenderer's
        // labels out-param) and kept per-tile like _activeRawVectorPixels - evicted in
        // lockstep with _activeTiles. NOT drawn into the tile bitmap at all (see
        // LabelCandidate's doc comment) - RefreshLabels (called from UpdateTiles) redraws
        // every visible tile's labels into _pinCanvas as real TextBlock elements each time,
        // positioned in SCREEN space so they can stay upright under rotation (PinCanvas itself
        // is never rotated - see the layer-structure doc comment above).
        private readonly Dictionary<string, List<LabelCandidate>> _activeLabels = new Dictionary<string, List<LabelCandidate>>();

        /// <summary>Line-following sprites already baked into each active tile's bitmap (route
        /// shields, one-way/flow arrows). Mirrors _activeLabels exactly - same keys, same
        /// lifecycle - and feeds the label pass unconditional collision obstacles so text
        /// yields to an icon it would otherwise overlap. See MarkerPlacement.</summary>
        private readonly Dictionary<string, List<MarkerPlacement>> _activeMarkers = new Dictionary<string, List<MarkerPlacement>>();
        private WpfFontStore _fontStore;

        // Multiplier on the real style's CenterOpacity/MaxOpacity (has_N presets) before they
        // reach the shader. The real per-zoom values, applied exactly as confirmed from the
        // wasm, render visibly stronger here than on the real map - most likely because the
        // real pipeline's CPU-baked normal map (see HillshadeShaderSource's doc comment) picks
        // up some smoothing/AA this project's direct elevation->normal path doesn't reproduce
        // exactly, not a wrong style-constant reading. Rather than guess at a "correct" fixed
        // value, this is a live-adjustable slider (OpacitySlider) - default 0.4 landed in the
        // middle of the requested "half to quarter" range.
        private double _hillshadeOpacityScale = 0.4;

        // How strongly hillshade fades toward transparent in near-flat areas, to hide
        // DEM-quantization "stepping" that reads as fake relief on genuinely flat ground - see
        // HillshadeConstants.FlatDampStrength's doc comment. Live-adjustable (FlatDampSlider)
        // for the same reason opacity is: no principled "correct" value, dial in by eye.
        private double _flatDampStrength = 0.7;

        // Low threshold (meters) of the "noise floor" range hillshade damping compares the raw
        // Sobel gradient magnitude against - see HillshadeConstants.NoiseFloorRange's doc
        // comment. High = Low*6 (a fixed ratio, not independently exposed - one slider is
        // enough to shift the whole window up/down for a given area's terrain roughness).
        // MUST be per-area tunable, not a fixed constant: measured via `Br4Decoder.exe
        // gradstats` that real median gradient magnitude varies ~20x between a gently-rolling
        // suburban tile (~1.7m) and a real alpine one (~42m).
        private double _noiseFloorLow = 1.0;

        // Map center, as fractional world coordinates in [0,1) - same convention as
        // TileMapControl.CenterOnGps: x = (lon+180)/360, y = Web Mercator vertical fraction.
        private double _centerX;
        private double _centerY;
        private int _zoom = 17;

        private bool _dragging;
        private Point _dragStartMouse;
        private double _dragStartCenterX;
        private double _dragStartCenterY;

        public MainWindow()
        {
            InitializeComponent();

            try { System.IO.File.WriteAllText(_perfLogPath, "=== session start " + DateTime.Now + " ===" + Environment.NewLine); }
            catch { }

            _pinCanvas = new Canvas { IsHitTestVisible = false };
            Panel.SetZIndex(_pinCanvas, 10);
            Viewport.Children.Add(_pinCanvas);

            // One single Image, created once and never recreated - see RefreshLabelsCore's
            // doc comment for why this replaced thousands of individual TextBlock elements.
            _labelOverlayImage = new Image { IsHitTestVisible = false, Stretch = Stretch.None };
            Canvas.SetLeft(_labelOverlayImage, 0);
            Canvas.SetTop(_labelOverlayImage, 0);
            _pinCanvas.Children.Add(_labelOverlayImage);

            LoadStyleAndStore();
            InitHillshadeDevice();

            // Requested start location: lon 18.0940104, lat 49.8979794.
            CenterOnGps(49.8979794, 18.0940104, 17);

            ApplyCommandLineSwitches();

            SizeChanged += (s, e) => UpdateTiles();
            Loaded += (s, e) => UpdateTiles();
            Closed += (s, e) =>
            {
                _hillshadeRenderer?.Dispose();
                _d3dContext?.Dispose();
                _d3dDevice?.Dispose();
            };
        }

        private void LoadStyleAndStore()
        {
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string stylePath = Path.Combine(repoRoot, "wasm_styles_17_108_map_map_tourist.xml");

            using (var fs = File.OpenRead(stylePath))
                _style = StyleReader.Load(fs);

            _fileTileStore = new FileTileStore(FileTileStore.DefaultRoots());
            _tileStore = _fileTileStore;
            _imageDecoder = new WpfImageDecoder();
            _fontStore = new WpfFontStore(FileTileStore.DefaultRoots());
        }

        /// <summary>Same device-creation pattern as Br4Decoder.exe's hillshadetest harness -
        /// hardware first, WARP (software) fallback, feature level pinned to 9_3 (the real
        /// WP8.1 baseline) so this desktop viewer stays a trustworthy reference for what the
        /// phone will actually run.</summary>
        private void InitHillshadeDevice()
        {
            try
            {
                _d3dDevice = new Device(DriverType.Hardware, DeviceCreationFlags.None, FeatureLevel.Level_9_3);
            }
            catch (Exception hwEx)
            {
                try
                {
                    _d3dDevice = new Device(DriverType.Warp, DeviceCreationFlags.None, FeatureLevel.Level_9_3);
                }
                catch (Exception warpEx)
                {
                    _d3dDevice = null;
                    _d3dInitError = "no D3D11 device (hw: " + hwEx.Message + "; warp: " + warpEx.Message + ")";
                }
            }

            if (_d3dDevice != null)
            {
                _d3dContext = _d3dDevice.ImmediateContext;
                _hillshadeRenderer = new HillshadeRenderer(_d3dDevice, _d3dContext);
            }
        }

        public void CenterOnGps(double latitude, double longitude, int zoom)
        {
            _centerX = (longitude + 180.0) / 360.0;
            double sinLat = Math.Sin(latitude * Math.PI / 180.0);
            _centerY = 0.5 - Math.Log((1.0 + sinLat) / (1.0 - sinLat)) / (4.0 * Math.PI);
            _zoom = Clamp(zoom, MinZoom, MaxZoom);
            UpdateTiles();
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        private static long WrapTileX(long x, int zoom)
        {
            long maxTiles = 1L << zoom;
            return ((x % maxTiles) + maxTiles) % maxTiles;
        }

        private void UpdateTiles()
        {
            var updateSw = System.Diagnostics.Stopwatch.StartNew();
            if (_style == null || Viewport.ActualWidth == 0 || Viewport.ActualHeight == 0) return;

            int z = _zoom;
            double mapSize = TileSize * Math.Pow(2, z);

            double viewWidth = Viewport.ActualWidth;
            double viewHeight = Viewport.ActualHeight;
            double centerPx = _centerX * mapSize;
            double centerPy = _centerY * mapSize;
            double startX = centerPx - viewWidth / 2;
            double startY = centerPy - viewHeight / 2;

            int startTileX = (int)Math.Floor(startX / TileSize);
            int startTileY = (int)Math.Floor(startY / TileSize);
            int endTileX = (int)Math.Floor((startX + viewWidth) / TileSize);
            int endTileY = (int)Math.Floor((startY + viewHeight) / TileSize);

            int maxTiles = (int)Math.Pow(2, z);
            var visibleTileKeys = new List<string>();
            int fallbackCount = 0;

            for (int x = startTileX; x <= endTileX; x++)
            {
                int wrappedX = ((x % maxTiles) + maxTiles) % maxTiles;
                for (int y = startTileY; y <= endTileY; y++)
                {
                    if (y < 0 || y >= maxTiles) continue;

                    string tileKey = z + "_" + wrappedX + "_" + y;
                    visibleTileKeys.Add(tileKey);

                    double left = x * TileSize - startX;
                    double top = y * TileSize - startY;

                    if (_activeTiles.ContainsKey(tileKey))
                    {
                        Canvas.SetLeft(_activeTiles[tileKey], left);
                        Canvas.SetTop(_activeTiles[tileKey], top);
                    }
                    else
                    {
                        int[] cached;
                        if (_renderCache.TryGetValue(tileKey, out cached))
                        {
                            DisplayTile(cached, tileKey, z, wrappedX, y, isFallback: false);
                            // Restore labels alongside pixels - LoadTile is skipped below since
                            // the exact tile is already cached, so this is the only remaining
                            // place _activeLabels gets repopulated for a cache-hit tile. See
                            // _labelCache's doc comment for the bug this fixes.
                            List<LabelCandidate> cachedLabels;
                            _activeLabels[tileKey] = _labelCache.TryGetValue(tileKey, out cachedLabels)
                                ? cachedLabels : new List<LabelCandidate>();
                            List<MarkerPlacement> cachedMarkers;
                            _activeMarkers[tileKey] = _markerCache.TryGetValue(tileKey, out cachedMarkers)
                                ? cachedMarkers : new List<MarkerPlacement>();
                        }
                        else
                        {
                            int[] fallback = BuildFallback(z, wrappedX, y);
                            if (fallback != null) DisplayTile(fallback, tileKey, z, wrappedX, y, isFallback: true);
                        }
                    }

                    // Only kick off a real render if we don't already have the exact tile
                    // cached - a fallback approximation (or nothing at all) still needs the
                    // real render queued.
                    if (!_renderCache.ContainsKey(tileKey) && !_pendingTiles.Contains(tileKey))
                        LoadTile(z, wrappedX, y, tileKey);
                }
            }

            // Evict anything that scrolled out of view (or belonged to a since-changed zoom -
            // ChangeZoom clears _activeTiles itself before calling this, so in practice this
            // only ever prunes pan-scrolled-away tiles).
            var keysToRemove = _activeTiles.Keys.Except(visibleTileKeys).ToList();
            foreach (var key in keysToRemove)
            {
                MapCanvas.Children.Remove(_activeTiles[key]);
                _activeTiles[key].Source = null;
                _activeTiles.Remove(key);
                _fallbackKeys.Remove(key);
                _activeRawVectorPixels.Remove(key);
                _activeLabels.Remove(key);
                _activeMarkers.Remove(key);
            }

            RefreshLabels();
            RepositionLabelOverlayForPan();

            fallbackCount = _fallbackKeys.Count;
            string d3dStatus = _hillshadeRenderer != null ? "gpu=ok" : "gpu=" + (_d3dInitError ?? "unavailable");
            bool shadingActive = HillshadeCheckBox.IsChecked == true || SlopeCheckBox.IsChecked == true;
            string lightStatus = _screenRelativeLight
                ? (shadingActive ? "light=screen-rel" : "light=screen-rel(NO EFFECT - enable Hillshade/Slope color)")
                : "light=fixed";
            StatusText.Text = string.Format("z{0}  center=({1:F6},{2:F6})  rot={3:F0}°  tiles active={4} (fallback={5})  cached={6}  {7}  {8}",
                z, _centerX, _centerY, _rotationDegrees, _activeTiles.Count, fallbackCount, _renderCache.Count, d3dStatus, lightStatus);

            updateSw.Stop();
            // Only file-logged past a real per-frame-relevant threshold (UpdateTiles fires on
            // every MouseMove during a drag - logging every single call would flood the file
            // with near-zero noise entries and make the genuinely slow ones hard to find).
            // Always shown live regardless, via UpdateTimeText, since a user watching the
            // window while panning can see it update in real time without needing the file.
            if (UpdateTimeText != null) UpdateTimeText.Text = "UpdateTiles=" + updateSw.ElapsedMilliseconds + "ms";
            if (updateSw.ElapsedMilliseconds > 16)
                LogPerf("UpdateTiles: " + updateSw.ElapsedMilliseconds + "ms (tiles active=" + _activeTiles.Count + ")");
        }

        /// <summary>Synthesizes a same-size approximation of (z,x,y) from whatever's already
        /// in _renderCache, or null if nothing usable is cached. Tries coarser ancestors first
        /// (one cache hit gives full, gapless coverage) then finer descendants (may leave gaps
        /// where a child was never cached - left as background there, acceptable for a
        /// placeholder). Never allocates more than one 256x256 buffer.</summary>
        private int[] BuildFallback(int z, long x, long y)
        {
            for (int d = 1; d <= MaxAncestorSearchDepth && z - d >= MinZoom; d++)
            {
                int az = z - d;
                long ax = x >> d, ay = y >> d;
                string key = az + "_" + WrapTileX(ax, az) + "_" + ay;

                int[] ancestor;
                if (_renderCache.TryGetValue(key, out ancestor))
                    return CropAndUpscale(ancestor, (int)(x - (ax << d)), (int)(y - (ay << d)), d);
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
                        DownsampleBlockInto(child, target, cx * blockSize, cy * blockSize, blockSize);
                    }
                }
                if (target != null) return target;
            }

            return null;
        }

        /// <summary>Crops the (childX,childY) sub-block (out of a 2^d x 2^d grid) from a
        /// coarser cached tile and nearest-neighbor-upscales it back to TileSize x TileSize -
        /// exactly the "enlarge the old tile" zoom-in placeholder behaviour.</summary>
        private static int[] CropAndUpscale(int[] ancestor, int childX, int childY, int d)
        {
            int n = 1 << d;
            int blockSize = TileSize / n;
            int srcOx = childX * blockSize, srcOy = childY * blockSize;

            var dst = new int[TileSize * TileSize];
            for (int py = 0; py < TileSize; py++)
            {
                int sy = srcOy + py / n;
                for (int px = 0; px < TileSize; px++)
                {
                    int sx = srcOx + px / n;
                    dst[py * TileSize + px] = ancestor[sy * TileSize + sx];
                }
            }
            return dst;
        }

        /// <summary>Nearest-neighbor-downsamples a full-size cached child tile into a
        /// blockSize x blockSize sub-rect of target - the "shrink the new tile" zoom-out
        /// placeholder behaviour, and the memory-conscious path when approximating a coarse
        /// zoom from many cached finer-zoom tiles (each child is reduced immediately, never
        /// held at full resolution alongside the others).</summary>
        private static void DownsampleBlockInto(int[] child, int[] target, int dstOx, int dstOy, int blockSize)
        {
            for (int by = 0; by < blockSize; by++)
            {
                int sy = by * TileSize / blockSize;
                for (int bx = 0; bx < blockSize; bx++)
                {
                    int sx = bx * TileSize / blockSize;
                    target[(dstOy + by) * TileSize + (dstOx + bx)] = child[sy * TileSize + sx];
                }
            }
        }

        private void CacheTile(string tileKey, int[] pixels)
        {
            if (!_renderCache.ContainsKey(tileKey)) _cacheOrder.Add(tileKey);
            _renderCache[tileKey] = pixels;

            while (_cacheOrder.Count > MaxCachedTiles)
            {
                string oldest = _cacheOrder[0];
                _cacheOrder.RemoveAt(0);
                _renderCache.Remove(oldest);
                _labelCache.Remove(oldest); // evicted in lockstep with _renderCache, see _labelCache's doc comment
            }
        }

        /// <summary>Permanent-ish label cache, parallel to _renderCache (same tileKey, same
        /// eviction, driven from CacheTile above) - NOT the same thing as _activeLabels, which
        /// only holds labels for tiles currently on screen and gets emptied whenever a tile
        /// scrolls out of view (UpdateTiles' eviction diff). Real bug this fixes: when panning
        /// back to a tile whose PIXELS are still in _renderCache, UpdateTiles's cache-hit path
        /// calls DisplayTile directly and skips LoadTile entirely (see the "already have the
        /// exact tile cached" comment there) - but LoadTile was the ONLY place that repopulated
        /// _activeLabels. So labels for a tile got evicted on pan-away (pixels didn't) and were
        /// never restored on pan-back, since the code path that restores pixels from cache never
        /// touched labels at all. After enough panning at one zoom, every visible tile ends up a
        /// pixel-cache hit and _activeLabels ends up permanently empty for the whole viewport -
        /// exactly the "text stops rendering, total=1ms, 0 candidates" symptom. Fix: cache
        /// labels the same way pixels are cached, and restore _activeLabels from THIS cache on
        /// the same cache-hit path that restores pixels from _renderCache.</summary>
        private readonly Dictionary<string, List<LabelCandidate>> _labelCache = new Dictionary<string, List<LabelCandidate>>();

        /// <summary>Marker counterpart of _labelCache - cached for exactly the same reason (a
        /// pixel-cache hit skips LoadTile entirely, so without this the tile's markers would be
        /// lost and text would stop yielding to icons on any re-shown tile).</summary>
        private readonly Dictionary<string, List<MarkerPlacement>> _markerCache = new Dictionary<string, List<MarkerPlacement>>();

        /// <summary>Renders one tile off the UI thread (TileRenderer.Render is a synchronous,
        /// CPU-bound raster call - same reasoning TileMapControl.LoadTile had for its await,
        /// just CPU work here instead of network I/O) and marshals the result back via
        /// Dispatcher, matching TileMapControl's LoadTile/DisplayTile split.</summary>
        private void LoadTile(int z, int x, int y, string tileKey)
        {
            _pendingTiles.Add(tileKey);

            Task.Run(() =>
            {
                int[] pixels = null;
                bool hasData = false;
                List<LabelCandidate> labels = null;
                List<MarkerPlacement> markers = null;
                try
                {
                    pixels = TileRenderer.Render(_style, _tileStore, _imageDecoder, z, x, y, out hasData, out labels, out markers);
                }
                catch
                {
                    // Missing/corrupt data tile - TileRenderer itself already treats a missing
                    // data tile as background-only; this catch is a last-resort guard so one
                    // bad tile never crashes the viewer during interactive panning.
                }

                Dispatcher.BeginInvoke((Action)(() =>
                {
                    _pendingTiles.Remove(tileKey);
                    if (pixels == null) return;

                    // A background-only result (hasData=false - no BR4 data tile found at all,
                    // not just "sparse content") is NOT cached and NOT displayed: caching it
                    // would poison future ancestor/descendant fallback lookups with an
                    // authoritative-looking blank tile, and displaying it would clobber a
                    // perfectly good fallback approximation already on screen with a strictly
                    // worse blank one. Leave whatever's already showing (fallback, or nothing)
                    // alone - this is exactly the real-world "no data at this zoom" case the
                    // fallback mechanism exists for.
                    if (!hasData) return;

                    // Phase 4b: bake hillshade/slope-color into the tile's pixels right here,
                    // on the UI thread (this Dispatcher continuation), before caching -
                    // deliberately NOT on the background Task.Run thread, since SharpDX's
                    // immediate DeviceContext is not safe to drive from multiple threads and
                    // several LoadTile calls can be in flight concurrently while panning. The
                    // GPU work itself is proven cheap (hillshadetest: no re-rasterization,
                    // only a small constant-buffer upload plus one draw+readback per tile), so
                    // doing it synchronously here doesn't visibly stall the UI.
                    int[] finalPixels = ApplyHillshadeIfEnabled(pixels, z, x, y);

                    // Cache unconditionally (real content only, per above), even if the zoom
                    // has since changed and this result won't be displayed right now - it's
                    // still valid fallback material for whenever this zoom/x/y is visible again.
                    CacheTile(tileKey, finalPixels);
                    // Cache labels alongside pixels, unconditionally, same as CacheTile above -
                    // see _labelCache's doc comment for why this can't just live inside the
                    // z==_zoom branch below the way _activeLabels does.
                    _labelCache[tileKey] = labels ?? new List<LabelCandidate>();
                    _markerCache[tileKey] = markers ?? new List<MarkerPlacement>();
                    if (z == _zoom)
                    {
                        // Keep the raw pre-shade pixels around too, only for what's actually
                        // active at this zoom - ReshadeActiveTiles' reshade-on-rotate path
                        // needs them (see _activeRawVectorPixels' doc comment).
                        _activeRawVectorPixels[tileKey] = pixels;
                        _activeLabels[tileKey] = _labelCache[tileKey];
                        _activeMarkers[tileKey] = _markerCache[tileKey];
                        DisplayTile(finalPixels, tileKey, z, x, y, isFallback: false);
                        RefreshLabels();
                    }
                }));
            });
        }

        private void DisplayTile(int[] pixels, string tileKey, int z, int x, int y, bool isFallback)
        {
            if (z != _zoom) return; // stale - a zoom change since this was queued

            var wb = new WriteableBitmap(TileSize, TileSize, 96, 96, PixelFormats.Bgra32, null);
            wb.WritePixels(new Int32Rect(0, 0, TileSize, TileSize), pixels, TileSize * 4, 0);

            var img = new Image { Width = TileSize, Height = TileSize, Stretch = Stretch.None, Source = wb };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);

            double mapSize = TileSize * Math.Pow(2, z);
            double centerPx = _centerX * mapSize;
            double centerPy = _centerY * mapSize;
            double startX = centerPx - Viewport.ActualWidth / 2;
            double startY = centerPy - Viewport.ActualHeight / 2;

            Canvas.SetLeft(img, x * TileSize - startX);
            Canvas.SetTop(img, y * TileSize - startY);
            Canvas.SetZIndex(img, 0);

            // Replace whatever's currently shown for this slot (a fallback approximation, or
            // nothing) rather than skipping - this is how a fallback placeholder gets swapped
            // out for the real render once it lands.
            Image existing;
            if (_activeTiles.TryGetValue(tileKey, out existing))
            {
                MapCanvas.Children.Remove(existing);
                existing.Source = null;
            }

            MapCanvas.Children.Add(img);
            _activeTiles[tileKey] = img;

            if (isFallback) _fallbackKeys.Add(tileKey);
            else _fallbackKeys.Remove(tileKey);
        }

        /// <summary>Bakes hillshade/slope-color onto vectorPixels via the real GPU pipeline if
        /// both a D3D device and local elevation data are available for this tile; otherwise
        /// returns vectorPixels unchanged - every failure path here is a graceful "no shading
        /// this tile" degradation, never a crash (missing elevation data is the expected,
        /// common case: this corpus only has scattered real terrain-v1 PNGs, not full
        /// coverage).</summary>
        private int[] ApplyHillshadeIfEnabled(int[] vectorPixels, int z, long x, long y)
        {
            bool wantHillshade = HillshadeCheckBox.IsChecked == true;
            bool wantSlope = SlopeCheckBox.IsChecked == true;
            if (!wantHillshade && !wantSlope) return vectorPixels;
            if (_hillshadeRenderer == null) return vectorPixels;

            RasterLayer hsLayer;
            if (!_style.RasterLayers.TryGetValue("hillshadeAndSlopeLayer", out hsLayer)) return vectorPixels;

            RasterLayerSource source;
            if (!hsLayer.SourcesByZoom.TryGetValue(z, out source)) return vectorPixels; // no source below z7

            int shift = z - source.TileZoom;
            if (shift < 0) return vectorPixels; // shouldn't happen for real data - guard anyway
            long ex = x >> shift, ey = y >> shift;

            byte[] elevBytes = _fileTileStore.GetElevationTileBytes(source.TileZoom, ex, ey);
            if (elevBytes == null) return vectorPixels; // no local elevation tile for this area

            var elevation = _imageDecoder.Decode(elevBytes);
            if (elevation == null) return vectorPixels;

            HillshadeProcessorConfig proc = null;
            if (source.RasterProcessor != null) _style.HillshadeProcessors.TryGetValue(source.RasterProcessor, out proc);

            var constants = HillshadeConstants.Default(elevation.Width, elevation.Height);
            constants.SunDirection = GetEffectiveSunDirection();
            if (proc != null)
            {
                constants.Precision = proc.Precision;
                constants.ShadeZFactor = proc.ShadeZFactor;
                constants.CenterOpacity = proc.CenterOpacity;
                constants.MaxOpacity = proc.MaxOpacity;
                constants.SlopeZFactor = proc.SlopeZFactor;
            }
            constants.CenterOpacity *= (float)_hillshadeOpacityScale;
            constants.MaxOpacity *= (float)_hillshadeOpacityScale;
            constants.FlatDampStrength = (float)_flatDampStrength;
            constants.NoiseFloorRange = new SharpDX.Vector2((float)_noiseFloorLow, (float)(_noiseFloorLow * 6.0));

            double lat = TileYToLatitude(ey, source.TileZoom);
            double stdMetersPerPixel = MetersPerPixel(source.TileZoom, lat);
            double coreWidth = Math.Max(1, elevation.Width - 2 * source.Overlap); // exclude the seam-blending overlap border
            constants.CellSizeMeters = (float)(stdMetersPerPixel * TileSize / coreWidth);

            // One elevation tile's core (excluding its Overlap border) covers a 2^shift x
            // 2^shift grid of display tiles at this zoom - this tile is just one cell of
            // that grid, so the shader must sample only ITS slice of the elevation texture,
            // not the whole thing (see ElevUvOffset/ElevUvScale's doc comment - this is the
            // fix for the real bug where every tile in the grid was sampling the full
            // texture, producing repeated/mismatched terrain with hard seams at grid edges).
            int n = 1 << shift;
            long subX = x - (ex << shift), subY = y - (ey << shift);
            double coreU0 = source.Overlap / (double)elevation.Width;
            double coreV0 = source.Overlap / (double)elevation.Height;
            double coreSpanU = Math.Max(0.0, elevation.Width - 2.0 * source.Overlap) / elevation.Width;
            double coreSpanV = Math.Max(0.0, elevation.Height - 2.0 * source.Overlap) / elevation.Height;
            constants.ElevUvOffset = new SharpDX.Vector2(
                (float)(coreU0 + subX * coreSpanU / n),
                (float)(coreV0 + subY * coreSpanV / n));
            constants.ElevUvScale = new SharpDX.Vector2((float)(coreSpanU / n), (float)(coreSpanV / n));

            constants.SlopeEnabled = (wantSlope && (proc == null || proc.SlopeConfigured)) ? 1f : 0f;
            if (!wantHillshade)
            {
                // Hillshade off but slope-color on: zero hillshade's own opacity range so only
                // the slope overlay shows, without touching the slope-color mechanism itself.
                constants.CenterOpacity = 0f;
                constants.MaxOpacity = 0f;
            }

            try
            {
                _hillshadeRenderer.LoadTile(
                    elevation.Width, elevation.Height, PixelConversion.ToRgbaBytes(elevation),
                    TileSize, TileSize, PixelConversion.ToRgbaBytes(vectorPixels, TileSize, TileSize));
                _hillshadeRenderer.Constants = constants;
                return RenderHillshadeToPixels(TileSize, TileSize);
            }
            catch
            {
                // GPU hiccup (device lost, out of memory, etc.) - degrade to the plain CPU
                // tile rather than crash the viewer mid-pan.
                return vectorPixels;
            }
        }

        /// <summary>Same offscreen render-target -> CopyResource -> staging-texture readback
        /// as Br4Decoder.exe's hillshadetest harness, returning pixels in this codebase's
        /// straight-ARGB packed-int convention (0xAARRGGBB) - the same format TileRenderer.Render
        /// already produces, so the result is a drop-in replacement for the plain CPU tile.</summary>
        private int[] RenderHillshadeToPixels(int width, int height)
        {
            var rtDesc = new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget,
                CpuAccessFlags = CpuAccessFlags.None,
                OptionFlags = ResourceOptionFlags.None,
            };
            var stagingDesc = rtDesc;
            stagingDesc.Usage = ResourceUsage.Staging;
            stagingDesc.BindFlags = BindFlags.None;
            stagingDesc.CpuAccessFlags = CpuAccessFlags.Read;

            using (var renderTarget = new Texture2D(_d3dDevice, rtDesc))
            using (var rtv = new RenderTargetView(_d3dDevice, renderTarget))
            using (var staging = new Texture2D(_d3dDevice, stagingDesc))
            {
                _hillshadeRenderer.Render(rtv, width, height);
                _d3dContext.CopyResource(renderTarget, staging);

                var box = _d3dContext.MapSubresource(staging, 0, MapMode.Read, MapFlags.None);
                try
                {
                    var result = new int[width * height];
                    for (int y = 0; y < height; y++)
                    {
                        for (int x = 0; x < width; x++)
                        {
                            int p = Marshal.ReadInt32(box.DataPointer, y * box.RowPitch + x * 4);
                            byte r = (byte)p, g = (byte)(p >> 8), b = (byte)(p >> 16), a = (byte)(p >> 24);
                            result[y * width + x] = (a << 24) | (r << 16) | (g << 8) | b;
                        }
                    }
                    return result;
                }
                finally
                {
                    _d3dContext.UnmapSubresource(staging, 0);
                }
            }
        }

        private static double TileYToLatitude(long tileY, int zoom)
        {
            double n = Math.PI - 2.0 * Math.PI * tileY / Math.Pow(2, zoom);
            return 180.0 / Math.PI * Math.Atan(0.5 * (Math.Exp(n) - Math.Exp(-n)));
        }

        /// <summary>Standard Web Mercator ground resolution formula. An approximation (real
        /// per-pixel resolution varies slightly across the latitude a tile spans) - adequate
        /// for a shading zFactor input, replacing HillshadeConstants.Default's placeholder
        /// CellSizeMeters=20 with the real per-tile value.</summary>
        private static double MetersPerPixel(int zoom, double latitudeDeg) =>
            156543.03392 * Math.Cos(latitudeDeg * Math.PI / 180.0) / Math.Pow(2, zoom);

        private void HillshadeToggle_Changed(object sender, RoutedEventArgs e)
        {
            // Cached/displayed pixels have shading baked in - a toggle change invalidates all
            // of them (not just what's on screen), so BuildFallback doesn't keep synthesizing
            // from stale-shaded ancestors/descendants either.
            _renderCache.Clear();
            _cacheOrder.Clear();
            foreach (var img in _activeTiles.Values)
            {
                MapCanvas.Children.Remove(img);
                img.Source = null;
            }
            _activeTiles.Clear();
            _fallbackKeys.Clear();
            _pendingTiles.Clear();
            _activeRawVectorPixels.Clear();

            UpdateTiles();
        }

        /// <summary>Light-mode toggle (Fixed vs ScreenRelative - see _screenRelativeLight's
        /// doc comment). Unlike the Hillshade/Slope checkboxes, this doesn't need a full
        /// cache/tile teardown - the raw vector geometry is unaffected by a light-mode change,
        /// only the shading, so a reshade of what's currently active is enough.</summary>
        private void LightModeToggle_Changed(object sender, RoutedEventArgs e)
        {
            _screenRelativeLight = ScreenRelativeLightCheckBox.IsChecked == true;
            ReshadeActiveTiles();
            UpdateTiles(); // refresh StatusText's light= indicator
        }

        /// <summary>Rotates a screen-space 2D vector into MapCanvas's local (unrotated) space -
        /// the exact inverse of the visual rotation MapRotateTransform applies (WPF's
        /// RotateTransform.Angle is clockwise in screen/Y-down space, and mapDegrees here is
        /// that same angle). Used for both the mouse-drag fix (a screen-space drag delta must
        /// become a map-space pan) and screen-relative sun direction (the world-space sun
        /// vector that, after the canvas's own +mapDegrees rotation is applied, will appear at
        /// a fixed orientation on screen).</summary>
        private static (double x, double y) RotateScreenToMap(double dx, double dy, double mapDegrees)
        {
            double rad = -mapDegrees * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            return (dx * cos - dy * sin, dx * sin + dy * cos);
        }

        /// <summary>Fixed mode: the real, unrotated default sun direction (BR4-FORMAT-SPEC.md
        /// 11.4a) - shading is baked once and never depends on current heading. ScreenRelative
        /// mode: the world-space direction that will appear as DefaultSunDirection ON SCREEN
        /// once MapRotateTransform's rotation is applied - see RotateScreenToMap's doc comment
        /// for why the same helper serves both this and the drag-direction fix.</summary>
        private SharpDX.Vector3 GetEffectiveSunDirection()
        {
            var s = HillshadeConstants.DefaultSunDirection;
            if (!_screenRelativeLight) return s;

            var (x, y) = RotateScreenToMap(s.X, s.Y, _rotationDegrees);
            return new SharpDX.Vector3((float)x, (float)y, s.Z);
        }

        /// <summary>Re-runs GPU shading for every currently-active tile with the current
        /// (possibly rotation-dependent) sun direction, updating both the live on-screen
        /// bitmap in place and _renderCache, without re-rendering any vector geometry - reuses
        /// _activeRawVectorPixels. The whole reason ScreenRelative light mode needs this at
        /// all: Fixed mode never calls it (rotating an already-shaded tile is correct as-is).
        /// A no-op if hillshade/slope are both off or no D3D device exists.</summary>
        private void ReshadeActiveTiles()
        {
            if (_hillshadeRenderer == null) return;
            if (HillshadeCheckBox.IsChecked != true && SlopeCheckBox.IsChecked != true) return;

            foreach (var kv in _activeRawVectorPixels.ToList())
            {
                string tileKey = kv.Key;
                string[] parts = tileKey.Split('_');
                int tz = int.Parse(parts[0]);
                long tx = long.Parse(parts[1]);
                long ty = long.Parse(parts[2]);
                if (tz != _zoom) continue; // stale entry - shouldn't happen given eviction, guard anyway

                int[] shaded = ApplyHillshadeIfEnabled(kv.Value, tz, tx, ty);

                Image img;
                var wb = (_activeTiles.TryGetValue(tileKey, out img) ? img.Source : null) as WriteableBitmap;
                if (wb != null) wb.WritePixels(new Int32Rect(0, 0, TileSize, TileSize), shaded, TileSize * 4, 0);

                CacheTile(tileKey, shaded); // keep _renderCache consistent with what's actually shown
            }
        }

        /// <summary>Live opacity dial-in - reuses ReshadeActiveTiles (built for rotation)
        /// rather than a full HillshadeToggle_Changed-style cache wipe, since a slider fires
        /// continuously while dragging and a full tile-geometry reload per tick would be both
        /// wasteful and janky. Off-screen/cached-but-not-active tiles keep their old opacity
        /// until next visited - same accepted tradeoff ReshadeActiveTiles already has for
        /// light-mode changes.</summary>
        private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            _hillshadeOpacityScale = e.NewValue / 100.0;
            if (OpacityLabel != null) OpacityLabel.Text = e.NewValue.ToString("F0") + "%";
            ReshadeActiveTiles();
            UpdateTiles();
        }

        /// <summary>Same live-reshade pattern as OpacitySlider_ValueChanged.</summary>
        private void FlatDampSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            _flatDampStrength = e.NewValue / 100.0;
            if (FlatDampLabel != null) FlatDampLabel.Text = e.NewValue.ToString("F0") + "%";
            ReshadeActiveTiles();
            UpdateTiles();
        }

        /// <summary>Same live-reshade pattern as OpacitySlider_ValueChanged. See
        /// _noiseFloorLow's doc comment for why this needs to be per-area tunable at all.</summary>
        private void NoiseFloorSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            _noiseFloorLow = e.NewValue;
            if (NoiseFloorLabel != null) NoiseFloorLabel.Text = e.NewValue.ToString("F1") + "m";
            ReshadeActiveTiles();
            UpdateTiles();
        }

        /// <summary>Debounced entry point - was a real bug, not a style choice: the label pass
        /// used to run synchronously, in full, on every single tile load. With the curved
        /// engine's real per-character work (measurement + up to 8 halo copies per glyph),
        /// that's O(tiles^2) worth of increasingly expensive synchronous UI-thread work as
        /// more tiles stream in - directly reported by the user as an unusable freeze
        /// (spinning cursor, canvas never painting) that `Process.Responding` polling didn't
        /// reliably catch (busy/idle in short enough bursts to read True between checks,
        /// while still being effectively unusable overall). This was already the plan's own
        /// documented design (RENDERER-PLAN.md Phase 6's "Performance" section: "debounced,
        /// not per-frame... during active gestures just translate/leave the existing overlay")
        /// - it just wasn't actually built that way. Every call site that used to call
        /// RefreshLabels directly now goes through this (re)starts-a-short-timer wrapper
        /// instead, so a burst of tile loads collapses into one real rebuild ~150ms after
        /// the burst quiets down, not one rebuild per tile.</summary>
        private void RefreshLabels()
        {
            if (_labelRefreshTimer == null)
            {
                _labelRefreshTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(150),
                };
                _labelRefreshTimer.Tick += (s, e) =>
                {
                    _labelRefreshTimer.Stop();
                    RefreshLabelsCore();
                };
            }
            _labelRefreshTimer.Stop();
            _labelRefreshTimer.Start();
        }

        private System.Windows.Threading.DispatcherTimer _labelRefreshTimer;

        /// <summary>The actual label rebuild - see RefreshLabels' doc comment for why this is
        /// no longer called directly. Redraws every currently-active tile's labels into
        /// _pinCanvas as real TextBlock elements, positioned in SCREEN space. Simple rebuild-
        /// every-call approach (clear + recreate), not element pooling - fine for a desktop
        /// dev tool at the tile counts this viewer shows; pooling is a real future perf
        /// optimization once this needs to handle a phone-sized screen's worth of continuous
        /// panning. No collision detection at all yet (Phase 6d) - overlapping labels are
        /// expected and left as-is, not filtered.</summary>
        /// <summary>The actual label rebuild - see RefreshLabels' doc comment for why this is
        /// no longer called directly. **Architecture note, a real fix not a tuning tweak**:
        /// this used to create one real `TextBlock` `FrameworkElement` per glyph (plus up to 8
        /// more per glyph for halo copies) and add them all to `_pinCanvas.Children` - measured
        /// at 44,933 elements / 3.4 SECONDS for one real rebuild (see perf.log), and left
        /// panning sluggish afterward too, since WPF's layout/hit-testing system has to walk
        /// every element in the visual tree on every subsequent interaction, not just during
        /// the rebuild itself. `TextBlock`/`FrameworkElement` is fundamentally too heavy to
        /// create at this volume - this now draws everything into ONE `DrawingVisual` via
        /// `DrawingContext.DrawText` (no per-glyph UIElement, no layout-system participation
        /// at all) and composites it into a single `RenderTargetBitmap` shown by one `Image`
        /// (`_labelOverlayImage`, created once, never recreated) - the standard WPF technique
        /// for large text/graphics volumes. Still no element pooling needed: there was only
        /// ever one Image to begin with now.</summary>
        private void RefreshLabelsCore()
        {
            var totalSw = System.Diagnostics.Stopwatch.StartNew();
            _drawTextCallCount = 0;
            if (_style == null || Viewport.ActualWidth == 0 || Viewport.ActualHeight == 0) return;

            double mapSize = TileSize * Math.Pow(2, _zoom);
            double centerPx = _centerX * mapSize;
            double centerPy = _centerY * mapSize;
            double startX = centerPx - Viewport.ActualWidth / 2;
            double startY = centerPy - Viewport.ActualHeight / 2;
            double viewCenterX = Viewport.ActualWidth / 2;
            double viewCenterY = Viewport.ActualHeight / 2;

            // Perf instrumentation - added after two real, hard-to-diagnose-from-outside user
            // reports (a startup freeze, then "renders tiles fine but text takes very long and
            // panning still isn't smooth afterward") that PowerShell-driven screenshot/
            // Process.Responding probing couldn't reliably characterize. Logs to a file next
            // to the exe (LogPerf) AND the status bar's second line, every single rebuild - so
            // real timing/volume data is available without needing to reproduce the issue
            // under an attached debugger.
            var pointSw = new System.Diagnostics.Stopwatch();
            var curvedSw = new System.Diagnostics.Stopwatch();
            int pointCount = 0, lineCount = 0, tileCount = 0, curvedInstanceCount = 0, glyphCount = 0;
            int pointRejected = 0, lineRejected = 0, poiRejected = 0, poiDrawn = 0, poiWouldCollide = 0, poiNudged = 0;

            // Phase 6d, Stage A/B (RENDERER-PLAN.md's "Phase 6d/7 implementation plan"):
            // reset the generic collision index once per rebuild. Candidates are collected
            // first, sorted by collision priority, and only then placed and drawn - see the
            // sorted-pass comment below for why the previous "place inline while walking the
            // tile dictionary" order was the direct cause of labels flickering while panning.
            _collisionIndex.Reset((int)Viewport.ActualWidth, (int)Viewport.ActualHeight);
            _markerIndex.Reset((int)Viewport.ActualWidth, (int)Viewport.ActualHeight);

            // Phase 6d, Stage B5: assemble EVERY Line-kind candidate across the whole active
            // tile set into continuous chains, keeping each chain's part boundaries intact
            // (LabelCandidate.PartVertexStarts) - this project's CMultipartLine equivalent.
            // Both label modes need the merged chain, for different reasons: the single-anchor
            // mode centers on the whole road's length, and the repeating mode lays each
            // instance's TEXT along the whole chain (freely crossing part boundaries) even
            // though its ANCHORS come from individual parts. Point-kind labels never needed
            // any of this (never split by a tile boundary the way a line can be), so they're
            // still collected per-tile below.
            var allLineLabels = new List<LabelCandidate>();
            foreach (var kv in _activeTiles)
            {
                List<LabelCandidate> labelsForAssembly;
                if (!_activeLabels.TryGetValue(kv.Key, out labelsForAssembly)) continue;
                string[] p2 = kv.Key.Split('_');
                if (int.Parse(p2[0]) != _zoom) continue;
                foreach (var l in labelsForAssembly)
                    if (l.Kind == LabelGeometryKind.Line) allLineLabels.Add(l);
            }
            var assembledLines = LineAssembler.Assemble(allLineLabels);

            // Phase 6d collision pass, restructured 2026-08-28 (real user report: house numbers
            // and trail names "appear in and out constantly" while panning). The real engine
            // does NOT resolve collisions in whatever order objects happen to be visited: it
            // SORTS every collision object by (staticOrder, dynamicOrder, pointer) and resolves
            // in that order - an explicit introsort over CCollisionObject::CollisionOrderComparator
            // (func3237 in the .dcmp: compares field 8, then field 16, then the addresses).
            // This code used to call TryPlace inline while walking _activeTiles, and to derive
            // each candidate's `minor` order from a per-rebuild sequence counter incremented in
            // that same walk. Both were unstable: a Dictionary's enumeration order changes as
            // entries are added and removed, so the SAME on-screen label set could be resolved
            // in a different order - and with a different priority - on consecutive rebuilds,
            // handing the win to a different candidate each time. That is exactly the reported
            // flicker. Now: collect every candidate first (with a STABLE, content-derived
            // priority - see StableLabelHash), sort, then place and draw in that order.
            var pending = new List<PendingLabel>();
            int markerObstacles = 0;

            // ANTI-FLICKER #1 - resolve collisions in a PAN-INVARIANT frame (WASM-LABEL-PIPELINE.md
            // §10 item 3). Everything below is computed in "collision space": the global map
            // pixel position rotated by the current rotation about a FIXED origin, with no view
            // translation at all. Collision outcomes are then completely independent of where
            // the view happens to be - which is the real engine's own behaviour, since it only
            // ever re-resolves when its scene config hash changes, never because the map moved.
            // Previously these quads were built in live screen space, so every pan nudged every
            // box by a sub-pixel amount and any borderline SAT pair could flip from one rebuild
            // to the next. That is the specific mechanism behind house numbers "appearing in and
            // out constantly": dense, uniform, and full of borderline pairs.
            //
            // Screen space is recovered at DRAW time by adding a single constant offset:
            //   screen  = R(global - viewCentreGlobal) + viewportCentre
            //   collide = R(global)
            //   => screen = collide + K,  K = viewportCentre - R(viewCentreGlobal)
            // Because R is a pure rotation of the offset vector, K is the same for every label
            // in a frame, so adding it cannot change any relative geometry.
            double viewCentreGlobalX = startX + viewCenterX, viewCentreGlobalY = startY + viewCenterY;
            var (rcx, rcy) = RotateMapToScreen(viewCentreGlobalX, viewCentreGlobalY, _rotationDegrees);
            double kx = viewCenterX - rcx, ky = viewCenterY - rcy;
            _collisionToScreenX = kx;
            _collisionToScreenY = ky;

            // Line-following sprites (bike/hiking route shields, one-way and flow arrows) are
            // already painted into the tile bitmaps by the time this runs, so they cannot be
            // dropped - they go in as UNCONDITIONAL obstacles, before any text is arbitrated,
            // and text yields to them. This is why a bike route's name no longer draws across
            // the bike icon on its own route. The real renderer likewise runs markers and text
            // through one shared collision scene - CCollisionObjectOnLine::GetLineParts is
            // instantiated for both CMarkerOnLine (func6144) and CTextOnLine (func6217).
            // Collected in the same pan-invariant collision space as everything else: the
            // marker's stored global centre rotated about the fixed origin, and its box turned
            // by the sprite's own angle plus the map rotation, since the tile bitmap the sprite
            // lives in is itself rotated on screen.
            double mapRotationRadians = _rotationDegrees * Math.PI / 180.0;
            ulong markerFold = 0;
            foreach (var kv in _activeMarkers)
            {
                string[] mparts = kv.Key.Split('_');
                if (int.Parse(mparts[0]) != _zoom) continue;
                foreach (var m in kv.Value)
                {
                    var (mcx, mcy) = RotateMapToScreen(m.Center.X, m.Center.Y, _rotationDegrees);
                    var quad = RotatedQuad(mcx, mcy, m.HalfWidth, m.HalfHeight, m.AngleRadians + mapRotationRadians);
                    var obstacle = new Collidable
                    {
                        Boxes = new[] { quad },
                        Margin = CollisionIndex.DefaultMargin,
                        StaticOrder = 0, // highest priority; never tested, never rejected
                        Layer = 0,
                        // TEXT ONLY - deliberately not CollideTextAndPoi. These obstacles exist
                        // so a route's name doesn't print across that route's own bike/hike
                        // icons. A POI pin is a different matter: mapy.cz draws pins straight
                        // over route shields and flow arrows. Not load-bearing for the "most POI
                        // icons missing" bug - that was incumbency, see ForcePoiRearbitration -
                        // but with hundreds of these sprites on a busy screen (measured: 696)
                        // it would have become one as soon as the view got denser.
                        CanCollideWith = 1 << LayerText,
                        RepeatTextHash = 0, // never participates in repeat-distance suppression
                        MinRepeatDistance = 0,
                    };
                    _collisionIndex.AddObstacle(obstacle);
                    // Second, MARKER-ONLY index. The curved engine queries this one while it is
                    // still choosing where to put each instance, so a route name that would land
                    // on one of its own route icons slides along the line to clear it instead of
                    // being dropped later. Kept separate from the main index deliberately: the
                    // decision has to depend ONLY on the icons, never on which other labels
                    // happen to have been placed first, or it would stop being deterministic and
                    // pan-invariant - and the reuse short-circuit would then redraw a placement
                    // that no longer matches what arbitration originally chose.
                    _markerIndex.AddObstacle(obstacle);
                    markerObstacles++;
                    // Fold into the config hash so a changed marker set correctly invalidates
                    // the reuse short-circuit (commutatively, same reason as the label fold).
                    markerFold ^= Fnv1a64.Mix(
                        Fnv1a64.Mix(Fnv1a64.Hash("marker"), unchecked((ulong)(long)Math.Round(m.Center.X * 4.0))),
                        unchecked((ulong)(long)Math.Round(m.Center.Y * 4.0)));
                }
            }

            // Phase 7 - POI icons. Collected into the SAME pending list as text so they go
            // through one arbitration, one sort, one config hash and one incumbency check; the
            // only thing that makes them different is their collision band and layer bit. This
            // is the payoff for Collidable having been written generically in Stage A rather
            // than as "a label".
            int poiCount = 0, poiPending = 0;
            if (_poiEnabled)
            {
                poiPending = CollectPoiIcons(startX, startY, pending, out poiCount);
            }

            foreach (var kv in _activeTiles)
            {
                string tileKey = kv.Key;
                List<LabelCandidate> labels;
                if (!_activeLabels.TryGetValue(tileKey, out labels) || labels.Count == 0) continue;
                tileCount++;

                string[] parts = tileKey.Split('_');
                int tz = int.Parse(parts[0]);
                long tx = long.Parse(parts[1]);
                long ty = long.Parse(parts[2]);
                if (tz != _zoom) continue; // stale entry - shouldn't happen given eviction, guard anyway

                foreach (var label in labels)
                {
                    if (label.Kind == LabelGeometryKind.Line) continue; // handled from assembledLines instead

                    pointCount++;
                    pointSw.Start();

                    // Global map pixel position. The label overlay image is deliberately never
                    // rotated (see the layer-structure doc comment) - each label's glyphs must
                    // stay upright - but its POSITION still has to follow the rotated map
                    // content underneath it, so the position (and only the position) is rotated.
                    double globalX = tx * TileSize + label.X;
                    double globalY = ty * TileSize + label.Y;
                    var (cxp, cyp) = RotateMapToScreen(globalX, globalY, _rotationDegrees);

                    // Identity is the label's GLOBAL map position, not its screen position -
                    // global position doesn't move when the view pans, so this candidate keeps
                    // the same priority (and therefore the same win/lose outcome) rebuild after
                    // rebuild.
                    ulong id = StableLabelHash(label.Text, globalX, globalY);
                    var p = CollectPointLabel(label, cxp, cyp, id);
                    if (p != null) pending.Add(p);
                    pointSw.Stop();
                }
            }

            // Line-kind: assembled chains, already in GLOBAL pixel space - CollectCurvedLabel
            // works entirely in the same pan-invariant collision space (no per-tile offset; a
            // merged chain may no longer belong to any single tile).
            foreach (var label in assembledLines)
            {
                lineCount++;
                curvedSw.Start();
                CollectCurvedLabel(label, pending);
                curvedSw.Stop();
            }

            // The real engine's sort: ascending static order, lowest placed first and wins.
            // TieBreak (the candidate's full 64-bit stable hash) stands in for the real
            // comparator's pointer-address final tiebreak - an address is stable within one
            // real run but meaningless here, whereas the hash is stable ACROSS rebuilds, which
            // is the property that actually matters for flicker.
            //
            // ANTI-FLICKER #3 - INCUMBENCY. Candidates that won last pass sort ahead of
            // newcomers regardless of static order. This is the local equivalent of the real
            // engine's scene transition (WASM-LABEL-PIPELINE.md §6): it diffs old and new scenes
            // by pointer and never re-arbitrates an object present in both, so a label already
            // on screen cannot be evicted merely because a newly loaded tile contributed a
            // higher-priority neighbour. Without this, every tile load/evict can re-shuffle
            // winners across the whole view. Incumbency self-clears on zoom change, since ids
            // are derived from zoom-dependent global pixel coordinates.
            foreach (var p in pending) p.WasAccepted = _prevAcceptedIds.Contains(p.TieBreak);
            pending.Sort((a, b) =>
            {
                if (a.WasAccepted != b.WasAccepted) return a.WasAccepted ? -1 : 1;
                int c = a.Collidable.StaticOrder.CompareTo(b.Collidable.StaticOrder);
                return c != 0 ? c : a.TieBreak.CompareTo(b.TieBreak);
            });

            // ANTI-FLICKER #2 - CONFIG HASH SHORT-CIRCUIT (WASM-LABEL-PIPELINE.md §5). The real
            // engine hashes the sorted scene configuration and, when the hash is unchanged,
            // DISCARDS the freshly computed scene and leaves the displayed one completely
            // untouched. That is its single strongest guarantee: identical inputs cannot produce
            // a different picture, because nothing is re-decided at all. Same idea here - fold
            // zoom, rotation and every candidate's (identity, static order) in sorted order into
            // one FNV-1a-64 value; if it matches the previous pass, skip arbitration entirely and
            // simply redraw exactly the set that was accepted last time.
            // The per-candidate contributions are combined COMMUTATIVELY (xor-fold), not folded
            // in list order. The list order depends on incumbency, which by definition differs
            // between the first pass and the second - so an order-sensitive hash could never
            // match two identical frames, and the short-circuit would never fire. Verified
            // against a real pan log: two consecutive rebuilds with byte-identical outcomes
            // (715cand/-543collide/106placed both times) still reported different hashes until
            // this was made order-independent.
            ulong configHash = Fnv1a64.Hash("labels");
            configHash = Fnv1a64.Mix(configHash, (ulong)(long)_zoom);
            configHash = Fnv1a64.Mix(configHash, unchecked((ulong)(long)Math.Round(_rotationDegrees * 64.0)));
            configHash = Fnv1a64.Mix(configHash, (ulong)(long)pending.Count);
            configHash = Fnv1a64.Mix(configHash, (ulong)(long)markerObstacles);
            configHash = Fnv1a64.Mix(configHash, markerFold);
            ulong memberFold = 0;
            foreach (var p in pending)
                memberFold ^= Fnv1a64.Mix(p.TieBreak, p.Collidable.StaticOrder);
            configHash = Fnv1a64.Mix(configHash, memberFold);
            bool reuse = _hasPrevAccepted && configHash == _prevConfigHash;

            // Identities are NOT unique across candidates: adjacent tiles routinely emit the
            // same label at the same global position, so several pending entries can share one
            // TieBreak. Arbitration keeps only one of them (the duplicates collide with the
            // winner), so the reuse path has to honour each accepted identity AT MOST ONCE too -
            // otherwise every duplicate passes the "was accepted last time" test and the frame
            // draws several copies of everything. Caught by a real pan test: a reused pass
            // rendered 325 curved instances / 3016 glyphs where arbitration had produced 106 /
            // 962, i.e. it flashed roughly three times the labels.
            var accepted = new HashSet<ulong>();

            // POI icons that won arbitration, held back so they can be painted after all text.
            var acceptedPoi = new List<PendingLabel>();

            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                foreach (var p in pending)
                {
                    bool isLine = p.Glyphs != null;
                    bool isPoi = p.Sprite != null;
                    bool ok;
                    if (isPoi && _poiIgnoreCollisions)
                    {
                        // Still de-duplicate by identity (accepted.Add) - two candidates sharing
                        // one identity are the same POI, and drawing both stacks them.
                        ok = accepted.Add(p.TieBreak);
                        if (ok)
                        {
                            if (_collisionIndex.Overlaps(p.Collidable)) poiWouldCollide++;
                            _collisionIndex.AddObstacle(p.Collidable);
                        }
                    }
                    else if (isPoi && !reuse) ok = TryPlacePoiWithNudge(p, ref poiNudged);
                    else ok = reuse
                        ? _prevAcceptedIds.Contains(p.TieBreak) && accepted.Add(p.TieBreak)
                        : _collisionIndex.TryPlace(p.Collidable);
                    if (!ok)
                    {
                        if (isPoi) poiRejected++;
                        else if (isLine) lineRejected++;
                        else pointRejected++;
                        continue;
                    }
                    if (!reuse) accepted.Add(p.TieBreak);
                    if (isPoi)
                    {
                        // Deferred, not drawn here - POI icons paint ON TOP of text, so they all
                        // have to come after every label. Z-order deliberately does NOT ride on
                        // the arbitration sort: that sort's first key is incumbency, which
                        // interleaves the two kinds differently from frame to frame, so using it
                        // for depth would make icons flip in front of and behind labels as you
                        // pan. Collecting them and painting last makes the order unconditional.
                        acceptedPoi.Add(p);
                        poiDrawn++;
                    }
                    else if (isLine)
                    {
                        DrawCurvedPending(dc, p);
                        curvedInstanceCount++;
                        glyphCount += p.Glyphs.Count;
                    }
                    else DrawPointPending(dc, p);
                }

                foreach (var p in acceptedPoi)
                    dc.DrawImage(p.Sprite, new Rect(
                        p.SpriteRect.X + _collisionToScreenX, p.SpriteRect.Y + _collisionToScreenY,
                        p.SpriteRect.Width, p.SpriteRect.Height));
            }

            // Hit targets are recorded in the SAME collision space the icons were placed in, not
            // in screen pixels. Screen position is recovered at click time from the live view, so
            // a pan that only translates the cached overlay (RepositionLabelOverlayForPan, no
            // rebuild) can't leave the hit boxes behind where the icons used to be.
            //
            // EVERY POI candidate is recorded, not just the ones that were drawn. Where a cluster
            // is too tight to draw in full, the icons the collision pass dropped are still real
            // POIs at that spot and are often the ones being aimed at - a POI that cannot be
            // reached because something was painted over it is simply lost. A drawn candidate is
            // anchored where it was painted (so a nudged icon is clickable where the user sees
            // it); a suppressed one at the position it would have had.
            var drawnPoi = new HashSet<PendingLabel>(acceptedPoi);
            _poiHitTargets.Clear();
            foreach (var p in pending)
            {
                if (p.Sprite == null || p.Poi == null) continue;
                bool drawn = drawnPoi.Contains(p);
                _poiHitTargets.Add(new PoiHitRecord
                {
                    CollisionX = drawn ? p.SpriteRect.X + p.SpriteRect.Width / 2.0 : p.SpriteBaseCenter.X,
                    CollisionY = drawn ? p.SpriteRect.Y + p.SpriteRect.Height / 2.0 : p.SpriteBaseCenter.Y,
                    HalfSize = PoiIconSizePx / 2.0,
                    Poi = p.Poi,
                    Icon = p.Sprite,
                    Drawn = drawn,
                });
            }

            _prevAcceptedIds = accepted;
            _prevConfigHash = configHash;
            _hasPrevAccepted = true;
            if (reuse) _reusedPasses++;

            int pixelWidth = Math.Max(1, (int)Viewport.ActualWidth);
            int pixelHeight = Math.Max(1, (int)Viewport.ActualHeight);
            var renderSw = System.Diagnostics.Stopwatch.StartNew();
            var rtb = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            _labelOverlayImage.Source = rtb;
            renderSw.Stop();
            DumpLabelOverlayIfRequested(rtb);

            // This freshly-rendered content is correct for the CURRENT view exactly - reset
            // position to (0,0) and record what it was rendered for, so
            // RepositionLabelOverlayForPan can cheaply translate it during the next pan
            // instead of leaving it frozen here until the next debounced rebuild.
            Canvas.SetLeft(_labelOverlayImage, 0);
            Canvas.SetTop(_labelOverlayImage, 0);
            _labelOverlayCenterX = _centerX;
            _labelOverlayCenterY = _centerY;
            _labelOverlayRotationDegrees = _rotationDegrees;
            _labelOverlayZoom = _zoom;

            totalSw.Stop();
            LogPerf(string.Format(
                "labels rebuild: total={0}ms  point={1}ms/{2}cand(-{11}collide)  curved={3}ms/{4}cand({5}placed,-{12}collide)  glyphs={6}  drawTextCalls={7}  bitmapRender={8}ms  tiles={9}  charCache={10}  markers={15}  poi={16}/{17}({18}drawn,-{19}collide)  arbitration={13} (reused {14}x)",
                totalSw.ElapsedMilliseconds, pointSw.ElapsedMilliseconds, pointCount,
                curvedSw.ElapsedMilliseconds, lineCount, curvedInstanceCount, glyphCount, _drawTextCallCount,
                renderSw.ElapsedMilliseconds, tileCount, _charWidthCache.Count, pointRejected, lineRejected,
                reuse ? "REUSED" : "resolved", _reusedPasses, markerObstacles,
                poiPending, poiCount, poiDrawn, poiRejected)
                + (_poiIgnoreCollisions ? "  [POI COLLISIONS IGNORED - " + poiWouldCollide + " would have been dropped]" : "")
                + (poiNudged > 0 ? "  [" + poiNudged + " POI nudged clear]" : "")
                // Always log the POI subsystems' own state when the layer is on. Without it, "no
                // icons" is indistinguishable between: no markers fetched, catalog never loaded,
                // catalog loaded but no typeId matched, icons still downloading, icons permanently
                // failed, and icons drawn but invisible. Each needs a different fix.
                + (_poiEnabled && _poiIconStore != null ? "  {" + _poiIconStore.StatusText + "}" : "")
                + (_poiEnabled && _poiSource != null ? "  {" + _poiSource.StatusText + "}" : ""));
        }

        /// <summary>
        /// QA hook, added because "the perf log says 18 icons were drawn" turned out not to be
        /// evidence that anything is VISIBLE - the log counts DrawImage calls, not pixels.
        ///
        ///     MapRender.TestApp.exe --poi --dump-labels &lt;path.png&gt;
        ///
        /// starts with the POI layer already on and writes the label/icon overlay - the exact
        /// RenderTargetBitmap that goes on screen, transparent background and all - to a PNG
        /// after every rebuild. That is the renderer's own output, so it can be inspected without
        /// screen-scraping the desktop.
        /// </summary>
        private void DumpLabelOverlayIfRequested(RenderTargetBitmap rtb)
        {
            if (_labelDumpPath == null) return;
            try
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using (var fs = new System.IO.FileStream(_labelDumpPath, System.IO.FileMode.Create))
                    encoder.Save(fs);
            }
            catch (Exception ex)
            {
                LogPerf("label dump failed: " + ex.Message);
            }
        }

        private string _labelDumpPath;

        /// <summary>Reads the two QA switches described on DumpLabelOverlayIfRequested. Called
        /// from the constructor, before the first render.</summary>
        private void ApplyCommandLineSwitches()
        {
            string[] argv = Environment.GetCommandLineArgs();
            for (int i = 1; i < argv.Length; i++)
            {
                if (argv[i] == "--poi") { PoiCheckBox.IsChecked = true; }
                else if (argv[i] == "--poi-all") { PoiCheckBox.IsChecked = true; PoiNoCollideCheckBox.IsChecked = true; }
                else if (argv[i] == "--dump-labels" && i + 1 < argv.Length) { _labelDumpPath = argv[++i]; }
            }
        }

        // ---- Phase 7: POI icons ----
        // Off until the checkbox is ticked, because the very first tick has to fetch the icon
        // catalog and every icon PNG over the network.
        private bool _poiEnabled;

        /// <summary>Diagnostic (checkbox / --poi-all): accept every POI icon regardless of
        /// overlap. Each is still added to the index as an unconditional obstacle, so text keeps
        /// yielding to icons and only icon-vs-icon suppression is disabled. The perf line then
        /// reports how many would have been dropped, which separates "lost a collision" from
        /// "never arrived" - two failures that look identical on screen.</summary>
        private bool _poiIgnoreCollisions;

        private PoiIconStore _poiIconStore;
        private PoiAggSource _poiSource;

        /// <summary>SpriteImage (platform-neutral ARGB) -> WPF BitmapSource, done once per icon.
        /// Kept here rather than in PoiIconStore so the store itself stays portable to WP8.1.</summary>
        private readonly Dictionary<long, ImageSource> _poiSpriteCache = new Dictionary<long, ImageSource>();

        /// <summary>poi_multiset.xml's pointsymbolizer: width="20" height="20" keepSize="true" -
        /// a constant SCREEN size, not a map-scaled one, so this is a literal pixel figure at
        /// every zoom. The art itself is fetched at ?scale=2 (40x40) and drawn down into it.</summary>
        private const double PoiIconSizePx = 20.0;

        /// <summary>Spacing between the slots of a same-mark group, in pixels. CHelixPositions'
        /// first spiral is built with 20.0f, but a full icon width per slot pushed pins visibly
        /// further apart than mapy.cz does, so this is half an icon narrower. Note the 20.0f -&gt;
        /// pixels path was never traced (see SameMarkSpiral) - the constructor argument is not
        /// necessarily the step in screen pixels, so this is a calibration, not a contradiction
        /// of the disassembly.</summary>
        private const double PoiSameMarkStepPx = PoiIconSizePx - PoiIconSizePx / 2.0;

        /// <summary>
        /// Footprint a POI icon claims in the collision index, as opposed to the 20px it is DRAWN
        /// at. Half an icon narrower, for two reasons that turn out to be the same reason:
        ///
        /// a slot exactly one icon width away leaves two 20px boxes precisely edge to edge, which
        /// SAT counts as touching - so the same-mark spiral's tidy adjacent slot was rejected and
        /// the pin fell through to the collision search, landing a further step out. The measured
        /// separation was one icon plus a search step, not the intended one icon.
        ///
        /// And the drawn art is not solid to its edges: the catalog serves 40x40 at ?scale=2 for a
        /// nominal 20x20, with transparent padding, so a footprint smaller than the sprite is what
        /// makes neighbouring pins sit together the way they do on the real map.
        /// </summary>
        private const double PoiCollisionSizePx = PoiIconSizePx - PoiIconSizePx / 2.0;

        /// <summary>
        /// Port of CSameMarkPoiGroup's grouping + GetPoiOrder (func6454): bucket POIs by the
        /// position they share, then give each a stable index within its bucket.
        ///
        /// Order must NOT depend on the order the markers arrived in, or a pair would swap places
        /// between rebuilds and flicker - the same failure the label engine already fixed once
        /// (see StableLabelHash). The real engine keys the order on the POI id; so does this.
        /// Positions are bucketed at quarter-pixel resolution: "same mark" in the data means
        /// identical coordinates, and the quantisation only absorbs float noise from the
        /// projection.
        /// </summary>
        private static Dictionary<MapRender.Poi.PoiPlacement, int> AssignSameMarkOrder(List<MapRender.Poi.PoiPlacement> pois)
        {
            var buckets = new Dictionary<long, List<MapRender.Poi.PoiPlacement>>();
            foreach (var p in pois)
            {
                long key = unchecked((long)Fnv1a64.Mix(
                    Fnv1a64.Mix(Fnv1a64.Hash("mark"), unchecked((ulong)(long)Math.Round(p.GlobalX * 4.0))),
                    unchecked((ulong)(long)Math.Round(p.GlobalY * 4.0))));
                List<MapRender.Poi.PoiPlacement> bucket;
                if (!buckets.TryGetValue(key, out bucket)) { bucket = new List<MapRender.Poi.PoiPlacement>(); buckets[key] = bucket; }
                bucket.Add(p);
            }

            var result = new Dictionary<MapRender.Poi.PoiPlacement, int>();
            foreach (var bucket in buckets.Values)
            {
                if (bucket.Count > 1)
                    bucket.Sort((a, b) => a.Id != b.Id ? a.Id.CompareTo(b.Id) : a.TypeId.CompareTo(b.TypeId));
                for (int i = 0; i < bucket.Count; i++) result[bucket[i]] = i;
            }
            return result;
        }

        private void PoiToggle_Changed(object sender, RoutedEventArgs e)
        {
            _poiEnabled = PoiCheckBox.IsChecked == true;
            _poiIgnoreCollisions = PoiNoCollideCheckBox.IsChecked == true;
            if (_poiEnabled)
            {
                EnsurePoiServices();
                _poiIconStore.EnsureCatalog();
            }
            ForcePoiRearbitration();
            RefreshLabels();
        }

        /// <summary>
        /// Discards BOTH anti-flicker short-circuits so the next rebuild really re-arbitrates
        /// from scratch. Clearing _hasPrevAccepted alone is not enough, and that was the actual
        /// reason most POI icons never appeared:
        ///
        /// the sort's first key is incumbency (WasAccepted), which outranks the priority band -
        /// that is the whole point of it, since a label already on screen must not be evicted by
        /// a newly loaded neighbour. But it is computed from _prevAcceptedIds, which _hasPrevAccepted
        /// does not touch. So on the pass where POI icons first appear, every text label that won
        /// the previous pass sorted ahead of every icon, and the icons - brand new, incumbent in
        /// nothing - were arbitrated last against a screen already full of text. Measured 6 of 18
        /// surviving; the pins that did get through were the ones that happened to land in gaps.
        /// The same applies each time an icon finishes downloading.
        ///
        /// Wiping the incumbent set puts text and icons into one clean arbitration where the
        /// bands decide, which is what OrderLayerPoiIcon/OrderLayerText are for. From the next
        /// rebuild on, both kinds are present from the start and incumbency works normally again.
        /// </summary>
        private void ForcePoiRearbitration()
        {
            _hasPrevAccepted = false;
            _prevAcceptedIds = new HashSet<ulong>();
        }

        private void EnsurePoiServices()
        {
            if (_poiIconStore == null)
            {
                _poiIconStore = new PoiIconStore(_imageDecoder);
                _poiIconStore.IconsChanged += () => Dispatcher.BeginInvoke((Action)(() =>
                {
                    // A newly downloaded icon is a brand-new candidate on a screen full of
                    // incumbents, so it would lose every collision it entered - see
                    // ForcePoiRearbitration.
                    ForcePoiRearbitration();
                    RefreshLabels();
                }));
            }
            if (_poiSource == null)
            {
                _poiSource = new PoiAggSource();
                _poiSource.PoisChanged += () => Dispatcher.BeginInvoke((Action)(() =>
                {
                    ForcePoiRearbitration();
                    RefreshLabels();
                }));
            }
        }

        /// <summary>
        /// Builds a PendingLabel per visible POI whose icon is already decoded. Returns the number
        /// of candidates added; <paramref name="totalVisible"/> reports how many POIs were in view
        /// at all, so the perf line shows how much is still waiting on the network.
        ///
        /// Everything is computed in the same pan-invariant collision space as text (see
        /// ANTI-FLICKER #1): the POI's GLOBAL pixel position rotated about the fixed origin. The
        /// icon quad itself is axis-aligned even under map rotation, because the icon is drawn
        /// upright on the un-rotated overlay exactly like the labels are.
        /// </summary>
        private int CollectPoiIcons(double startX, double startY, List<PendingLabel> pending, out int totalVisible)
        {
            totalVisible = 0;
            EnsurePoiServices();
            if (!_poiIconStore.CatalogReady)
            {
                _poiIconStore.EnsureCatalog();
                return 0;
            }

            // Pad the global-pixel query box: enough for the worst-case rotation of the viewport
            // rectangle (its half-diagonal) plus an icon's half-width, so an icon whose centre is
            // just off-screen but whose art overlaps the edge still participates in collision.
            double w = Viewport.ActualWidth, h = Viewport.ActualHeight;
            double pad = Math.Sqrt(w * w + h * h) / 2.0 - Math.Min(w, h) / 2.0 + PoiIconSizePx;
            double centerLon, centerLat;
            CenterLonLat(out centerLon, out centerLat);
            var visible = _poiSource.GetVisible(_zoom, centerLon, centerLat, w, h,
                startX - pad, startY - pad, startX + w + pad, startY + h + pad);
            totalVisible = visible.Count;
            var groupOrder = AssignSameMarkOrder(visible);

            int added = 0;
            foreach (var poi in visible)
            {
                MapRender.Raster.SpriteImage sprite;
                if (!_poiIconStore.TryGetIcon(poi.TypeId, out sprite) || sprite == null) continue;

                ImageSource source = GetPoiImageSource(poi.TypeId, sprite);
                if (source == null) continue;

                var (cx, cy) = RotateMapToScreen(poi.GlobalX, poi.GlobalY, _rotationDegrees);

                // Same-mark spread. POIs sharing one position are NOT dropped - the real engine
                // gives each a slot on a square spiral around the mark (SameMarkSpiral), which is
                // why mapy.cz shows a library and an information centre, or a pub and a hotel,
                // side by side at identical coordinates. Applied AFTER the rotation, in screen
                // space, so the icons stay in a readable left-to-right row whatever the map
                // rotation - they are drawn upright on the un-rotated overlay for the same reason.
                int order;
                if (groupOrder.TryGetValue(poi, out order) && order > 0)
                {
                    float ox, oy;
                    MapRender.Poi.SameMarkSpiral.GetOffset(order, out ox, out oy);
                    cx += ox * PoiSameMarkStepPx;
                    cy += oy * PoiSameMarkStepPx;
                }

                double baseCx = cx, baseCy = cy;

                // Identity from the POI's own database id, not its text: the real engine keys a
                // POI's collision order off the stable poiId too (CSameMarkPoiGroup::GetPoiOrder).
                ulong id = Fnv1a64.Mix(Fnv1a64.Mix(Fnv1a64.Hash("poi"), unchecked((ulong)poi.Id)), (ulong)poi.TypeId);

                // Reuse the nudge this POI was given last pass, if any. Two reasons: a reused
                // (short-circuited) pass redraws without re-running the search, so it must land
                // where arbitration actually put it; and a pin that has already found a free spot
                // should stay there rather than re-deriving it against a slightly different
                // neighbour set every rebuild.
                Vector cachedNudge;
                if (_poiNudge.TryGetValue(id, out cachedNudge)) { cx += cachedNudge.X; cy += cachedNudge.Y; }

                double left = cx - PoiIconSizePx / 2.0;
                double top = cy - PoiIconSizePx / 2.0;

                pending.Add(new PendingLabel
                {
                    Sprite = source,
                    SpriteRect = new Rect(left, top, PoiIconSizePx, PoiIconSizePx),
                    SpriteBaseCenter = new Point(baseCx, baseCy),
                    Poi = poi,
                    TieBreak = id,
                    Collidable = new Collidable
                    {
                        Boxes = new[] { PoiCollisionQuad(cx, cy) },
                        // No margin: DefaultMargin exists because a textsymbolizer's `margin`
                        // attribute defaults to it, and poi_multiset.xml's pointsymbolizer has no
                        // margin attribute at all. Adding one would turn a 20px icon into a 24px
                        // exclusion zone - 44% more area - for no reason in the style file.
                        // Measured crowding at grid 15 is 31 of 130 POIs within 24px of a
                        // neighbour, so this is a real if secondary effect.
                        Margin = 0f,
                        StaticOrder = CollisionIndex.PackStaticOrder(OrderLayerPoiIcon, 0, (uint)(id & 0x7FFFFFFFUL)),
                        Layer = LayerPoiIcon,
                        // Icons suppress and nudge around OTHER ICONS only. They print over text
                        // and text prints over them - see the layer comment.
                        CanCollideWith = CollidePoiOnly,
                        RepeatTextHash = 0,
                        MinRepeatDistance = 0,
                    },
                });
                added++;
            }
            return added;
        }

        /// <summary>One drawn icon, kept after the rebuild so a click can be resolved back to its
        /// POI. Stored in collision space - see where it is filled in.</summary>
        private struct PoiHitRecord
        {
            public double CollisionX, CollisionY, HalfSize;
            public MapRender.Poi.PoiPlacement Poi;
            public ImageSource Icon;
            public bool Drawn;
        }

        private readonly List<PoiHitRecord> _poiHitTargets = new List<PoiHitRecord>();

        /// <summary>Extra reach around an icon's box when clicking - half an icon on each side, so
        /// a 20px icon answers to a 40px square. Not zero even for a mouse: icons in a cluster sit
        /// about 10px apart, so without slop the suppressed members of a cluster would need
        /// pixel-exact aim at a spot with nothing drawn on it. The phone host wants a real
        /// fingertip's worth instead - see the Phase 7b tap plan in RENDERER-PLAN.md.</summary>
        private const double PoiClickSlopPx = PoiIconSizePx / 2.0;

        /// <summary>
        /// Current collision-&gt;screen offset, recomputed from the live view rather than read from
        /// the last rebuild. Identical math to RefreshLabelsCore's ANTI-FLICKER #1 setup; kept in
        /// step with it so hit testing stays aligned with the drawn overlay between rebuilds.
        /// </summary>
        private void CurrentCollisionToScreen(out double kx, out double ky)
        {
            double mapSize = TileSize * Math.Pow(2, _zoom);
            double viewCenterX = Viewport.ActualWidth / 2, viewCenterY = Viewport.ActualHeight / 2;
            double viewCentreGlobalX = _centerX * mapSize;
            double viewCentreGlobalY = _centerY * mapSize;
            var (rcx, rcy) = RotateMapToScreen(viewCentreGlobalX, viewCentreGlobalY, _rotationDegrees);
            kx = viewCenterX - rcx;
            ky = viewCenterY - rcy;
        }

        /// <summary>The collision box for an icon centred at (cx, cy) - PoiCollisionSizePx, not
        /// the drawn size. Centred on the icon, so it shrinks symmetrically.</summary>
        private static CollisionQuad PoiCollisionQuad(double cx, double cy)
        {
            return CollisionQuad.AxisAligned(
                (float)(cx - PoiCollisionSizePx / 2.0), (float)(cy - PoiCollisionSizePx / 2.0),
                (float)PoiCollisionSizePx, (float)PoiCollisionSizePx);
        }

        /// <summary>The nudge each accepted POI ended up with last pass, keyed by its identity -
        /// see the reuse comment in CollectPoiIcons.</summary>
        private Dictionary<ulong, Vector> _poiNudge = new Dictionary<ulong, Vector>();

        /// <summary>Step of the collision-search spiral, in pixels. CHelixPositions' second
        /// spiral is built with 10.0f, half the same-mark step - a finer search, since this one is
        /// looking for any free gap rather than laying out a tidy row.</summary>
        private const double PoiNudgeStepPx = 10.0;

        /// <summary>How many spiral slots to try before giving up on a POI. The real table holds
        /// 361; that many SAT queries per contested icon is not worth it here, and the nearest-
        /// first ordering means anything beyond the first couple of rings has been pushed far
        /// enough from its true position to be misleading anyway.</summary>
        private const int PoiMaxNudgeSlots = 25;

        /// <summary>
        /// Places one POI icon, sliding it to a nearby free slot rather than dropping it when the
        /// first choice is taken - the behaviour mapy.cz visibly has, and the reason a library and
        /// an information centre both appear at one address.
        ///
        /// The real engine does this with CHelixPositions' SECOND spiral (the 10.0f one): it walks
        /// the nearest-first slots adding `pixelSize * slot` to the mark until the collision scene
        /// accepts one. Its search also has a directional preference - a dot product against a
        /// per-POI unit vector must exceed 0.77, from a third normalized table - which is NOT
        /// reproduced here, because the source of that per-POI direction was not traced.
        /// Consequence: which side a contested pin moves to may differ from the real map, though
        /// how far it moves should not.
        /// </summary>
        private bool TryPlacePoiWithNudge(PendingLabel p, ref int nudgedCount)
        {
            if (_collisionIndex.TryPlace(p.Collidable))
            {
                // Landed where it was collected - which already includes last pass's nudge, so
                // keep that entry rather than clearing it.
                return true;
            }

            int slots = Math.Min(PoiMaxNudgeSlots, MapRender.Poi.SameMarkSpiral.SlotCount);
            for (int slot = 1; slot < slots; slot++)
            {
                float ox, oy;
                MapRender.Poi.SameMarkSpiral.GetOffset(slot, out ox, out oy);
                double cx = p.SpriteBaseCenter.X + ox * PoiNudgeStepPx;
                double cy = p.SpriteBaseCenter.Y + oy * PoiNudgeStepPx;
                double left = cx - PoiIconSizePx / 2.0;
                double top = cy - PoiIconSizePx / 2.0;

                p.Collidable.Boxes = new[] { PoiCollisionQuad(cx, cy) };
                if (!_collisionIndex.TryPlace(p.Collidable)) continue;

                p.SpriteRect = new Rect(left, top, PoiIconSizePx, PoiIconSizePx);
                _poiNudge[p.TieBreak] = new Vector(cx - p.SpriteBaseCenter.X, cy - p.SpriteBaseCenter.Y);
                nudgedCount++;
                return true;
            }

            // Nothing free anywhere near - drop it, and forget any stale nudge so it starts from
            // its true position next time the area thins out.
            _poiNudge.Remove(p.TieBreak);
            return false;
        }

        /// <summary>The view centre in WGS84 - what /poiagg's lookupbox wants. Inverse of the
        /// fractional-world-coordinate form CenterOnGps stores in _centerX/_centerY.</summary>
        private void CenterLonLat(out double lon, out double lat)
        {
            lon = _centerX * 360.0 - 180.0;
            double y = 0.5 - _centerY;
            lat = 90.0 - 360.0 * Math.Atan(Math.Exp(-y * 2.0 * Math.PI)) / Math.PI;
        }

        private ImageSource GetPoiImageSource(long typeId, MapRender.Raster.SpriteImage sprite)
        {
            ImageSource cached;
            if (_poiSpriteCache.TryGetValue(typeId, out cached)) return cached;

            // SpriteImage is 0xAARRGGBB straight-alpha ints; on little-endian that is byte order
            // B,G,R,A in memory, i.e. exactly PixelFormats.Bgra32 (Bgra32 is straight alpha,
            // Pbgra32 is premultiplied - using the wrong one darkens every antialiased edge).
            var bmp = BitmapSource.Create(sprite.Width, sprite.Height, 96, 96,
                PixelFormats.Bgra32, null, sprite.Pixels, sprite.Width * 4);
            bmp.Freeze();
            _poiSpriteCache[typeId] = bmp;
            return bmp;
        }

        // ---- Collision layers (Collidable.Layer / CanCollideWith) ----
        // Layer is a bit INDEX, CanCollideWith a bitmask of indices, and the gate is symmetric:
        // both sides must name the other's layer before a SAT test happens at all.
        //
        // TEXT AND POI ICONS DO NOT COLLIDE - each kind only suppresses its own. That is what the
        // real map does, with direct visual proof: on mapy.cz the skatepark icon is drawn straight
        // through the middle of the word "skatepark", and "Dohnalkuv park" prints under its own
        // park icons. An earlier version here widened text's mask to include the icon layer, and
        // the result was exactly those two labels vanishing - the icons won, the names were
        // dropped. Overlap is the correct outcome, not a compromise.
        private const int LayerText = 0;
        private const int LayerPoiIcon = 1;
        private const int CollideTextOnly = 1 << LayerText;
        private const int CollidePoiOnly = 1 << LayerPoiIcon;

        // ---- Collision priority bands (the top 2 bits of PackStaticOrder) ----
        // Lower sorts first, and first-placed wins. Since the two layers never test against each
        // other, neither band can evict the other - this now only fixes the order the pass runs
        // in. Kept because it is deterministic and reads clearly; shifting every text candidate
        // from band 0 to band 1 cannot change the relative order among labels themselves.
        private const int OrderLayerPoiIcon = 0;
        private const int OrderLayerText = 1;

        private readonly CollisionIndex _collisionIndex = new CollisionIndex();

        /// <summary>Contains ONLY the line-following sprites already baked into the tiles. The
        /// curved engine consults it while positioning each instance so a route name can step
        /// along its line to clear its own icons - see the marker pass in RefreshLabelsCore.</summary>
        private readonly CollisionIndex _markerIndex = new CollisionIndex();

        /// <summary>Constant offset from the pan-invariant collision space every candidate is
        /// built in, to the actual screen. Recomputed once per rebuild; applied at draw time
        /// only. See RefreshLabelsCore's "ANTI-FLICKER #1" comment for the derivation.</summary>
        private double _collisionToScreenX, _collisionToScreenY;

        /// <summary>The set of candidate identities accepted by the previous rebuild, the
        /// previous pass's config hash, and whether either is valid yet - the state behind the
        /// config-hash short-circuit (ANTI-FLICKER #2) and incumbency (ANTI-FLICKER #3).</summary>
        private HashSet<ulong> _prevAcceptedIds = new HashSet<ulong>();
        private ulong _prevConfigHash;
        private bool _hasPrevAccepted;
        private int _reusedPasses; // diagnostic - how many rebuilds skipped arbitration entirely

        /// <summary>One fully-prepared, not-yet-arbitrated label - everything needed to test it
        /// for collision AND to draw it, computed once. Phase 6d's collision pass builds all of
        /// these first, sorts them by StaticOrder (the real engine's own introsort over
        /// CollisionOrderComparator), then places and draws in that order; see
        /// RefreshLabelsCore. Exactly one of Text (Point kind) / Glyphs (Line kind) is set.</summary>
        private sealed class PendingLabel
        {
            public Collidable Collidable;
            /// <summary>Full 64-bit stable identity hash - the sort's final tiebreak, the
            /// source of the 31-bit `minor` inside Collidable.StaticOrder, and the key used to
            /// recognise this same label again on the next rebuild (incumbency / reuse).</summary>
            public ulong TieBreak;
            /// <summary>True if a candidate with this identity won arbitration last rebuild -
            /// sorts ahead of newcomers so an on-screen label isn't evicted by a late arrival.</summary>
            public bool WasAccepted;
            public LabelCandidate Label;

            // Point kind: the laid-out text and where its top-left goes, in COLLISION space
            // (add _collisionToScreenX/Y to draw).
            public FormattedText Text;
            public Point Origin;

            // Line kind: each glyph's cached outline plus the matrix that places it. The
            // GeometryGroup is deliberately NOT built here - only accepted instances pay for
            // that, and roughly half of all curved instances get rejected.
            public List<(Geometry geom, Matrix m)> Glyphs;

            // POI kind (Phase 7): a ready-to-blit icon and the rect it goes in, in COLLISION
            // space like Origin. Set instead of Text/Glyphs; Label stays null, since a POI is
            // not a LabelCandidate at all.
            public ImageSource Sprite;
            public Rect SpriteRect;
            /// <summary>POI kind: the icon centre BEFORE any collision nudge, in collision space.
            /// The nudge search always restarts from here so repeated passes can't compound.</summary>
            public Point SpriteBaseCenter;
            /// <summary>POI kind: the marker this icon stands for, for hit testing.</summary>
            public MapRender.Poi.PoiPlacement Poi;
        }

        /// <summary>A label's STABLE identity: its text plus its position in GLOBAL map pixel
        /// space (not screen space - global position doesn't move when the view pans, so the
        /// same real-world label hashes identically rebuild after rebuild, however the view has
        /// moved and whatever order the tiles were enumerated in).
        ///
        /// This replaces a per-rebuild sequence counter as the source of collision priority's
        /// `minor` field. The real engine's own minor is likewise content-derived, not
        /// visit-ordered - e.g. CPointPoiRenderObject::UpdateDynamicCollisionOrder feeds it
        /// CSameMarkPoiGroup::GetPoiOrder(poiId, ...), keyed off the POI's stable id. A
        /// sequence counter made the arbitration outcome depend on Dictionary enumeration
        /// order, which is what made labels flicker in and out while panning.
        ///
        /// Quantized to quarter-pixels: coarse enough to absorb float noise through the
        /// transform pipeline, fine enough that two genuinely distinct nearby labels don't
        /// collapse onto one identity.</summary>
        private static ulong StableLabelHash(string text, double globalX, double globalY)
        {
            ulong h = Fnv1a64.Hash(text ?? string.Empty);
            h = Fnv1a64.Mix(h, unchecked((ulong)(long)Math.Round(globalX * 4.0)));
            h = Fnv1a64.Mix(h, unchecked((ulong)(long)Math.Round(globalY * 4.0)));
            return h;
        }

        /// <summary>Phase 6d, Stage B1/B2 - lays the text out ONCE and builds both the exact
        /// axis-aligned quad the collision pass will test and the FormattedText the draw pass
        /// will use (it used to build the same FormattedText twice, once for each). No
        /// label-position-tolerance retry (letting a rejected label slide and try again) -
        /// RENDERER-PLAN.md's Phase 6d §6d.6 item 5 confirmed that attribute never appears on
        /// a real textsymbolizer, so "collide -&gt; drop" is the correct behavior for text.</summary>
        private PendingLabel CollectPointLabel(LabelCandidate label, double screenX, double screenY, ulong id)
        {
            var family = _fontStore.Resolve(label.FaceName);
            FormattedText ft = MakeFormattedText(label, family, ColorBrush(label.Fill));
            double left = HorizontalAnchorOffset(label.HorizontalAlignment, ft.WidthIncludingTrailingWhitespace);
            double top = VerticalAnchorOffset(label.VerticalAlignment, ft.Height);

            var quad = CollisionQuad.AxisAligned(
                (float)(screenX + left), (float)(screenY + top),
                (float)ft.WidthIncludingTrailingWhitespace, (float)ft.Height);

            return new PendingLabel
            {
                Label = label,
                Text = ft,
                Origin = new Point(screenX + left, screenY + top),
                TieBreak = id,
                Collidable = new Collidable
                {
                    Boxes = new[] { quad },
                    Margin = label.Margin > 0 ? label.Margin : CollisionIndex.DefaultMargin,
                    StaticOrder = CollisionIndex.PackStaticOrder(OrderLayerText, (uint)label.DrawOrderIndex, (uint)(id & 0x7FFFFFFFUL)),
                    Layer = 0,
                    CanCollideWith = CollideTextOnly,
                    RepeatTextHash = Fnv1a64.Hash(label.Text),
                    MinRepeatDistance = 0, // repeat-suppression (Stage B4) only applies to Line-kind candidates for now
                },
            };
        }

        private readonly string _perfLogPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "perf.log");

        /// <summary>Writes to both the status bar's PerfText line (so it's visible live,
        /// without needing to go find a file) and a plain-text log file next to the exe (so a
        /// whole session's history can be reviewed afterward, not just the latest value) -
        /// added specifically so real timing/volume numbers are available without needing
        /// PowerShell-driven screenshot probing to characterize a reported slowdown.</summary>
        private void LogPerf(string message)
        {
            if (PerfText != null) PerfText.Text = message;
            try
            {
                System.IO.File.AppendAllText(_perfLogPath,
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine);
            }
            catch
            {
                // Best-effort - a locked/unwritable log file should never crash label
                // rendering, this is purely diagnostic.
            }
        }

        /// <summary>Phase 6b: one upright label, with real halo, wrapping (FormattedText's
        /// own MaxTextWidth), and real vertical/horizontal alignment (top/bottom/left/right,
        /// not just the old always-centered placement). Draws directly into `dc` - no
        /// TextBlock/FrameworkElement at all, see RefreshLabelsCore's doc comment for why.
        ///
        /// Halo is a real vector outline (FormattedText.BuildGeometry + a stroked Pen), not
        /// the old N-offset-copy trick - one geometry built once, stroked and filled in two
        /// DrawGeometry calls total regardless of HaloOffsetCount. Stroke-then-fill (not a
        /// single fill+pen DrawGeometry call) deliberately, so the pen's inward half (a
        /// stroke centered on the glyph outline bleeds HaloRadius px both ways) never eats
        /// into the fill color near thin strokes/serifs - fill is always painted last, fully
        /// opaque, same as the old copy-behind-then-fill-on-top approach's guarantee.</summary>
        private void DrawPointPending(DrawingContext dc, PendingLabel pending)
        {
            LabelCandidate label = pending.Label;
            var brush = ColorBrush(label.Fill);

            FormattedText fillText = pending.Text;
            // Collision space -> screen: one constant offset, identical for every label this
            // frame (see RefreshLabelsCore's ANTI-FLICKER #1).
            var origin = new Point(pending.Origin.X + _collisionToScreenX, pending.Origin.Y + _collisionToScreenY);

            if (label.HaloFill.HasValue && label.HaloRadius > 0)
            {
                var haloBrush = ColorBrush(label.HaloFill.Value);
                var haloPen = new Pen(haloBrush, label.HaloRadius * 2)
                {
                    LineJoin = PenLineJoin.Round,
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                haloPen.Freeze();

                Geometry textGeometry = fillText.BuildGeometry(origin);
                textGeometry.Freeze();

                dc.DrawGeometry(null, haloPen, textGeometry);
                _drawTextCallCount++;
                dc.DrawGeometry(brush, null, textGeometry);
                _drawTextCallCount++;
                return;
            }

            dc.DrawText(fillText, origin);
            _drawTextCallCount++;
        }

        private FormattedText MakeFormattedText(LabelCandidate label, FontFamily family, Brush brush)
        {
            var typeface = GetTypeface(label.FaceName, family);
            // Wrapping is done by WrapText, NOT by FormattedText.MaxTextWidth. WPF's own
            // wrapping is a greedy "break wherever the line overflows" that also breaks inside
            // words and can ellipsize; the real renderer's rule is different and produces
            // visibly different results (see WrapText). Setting MaxTextWidth as well would
            // re-apply WPF's rule on top of the correct one, so it is deliberately not set.
            string wrapped = WrapText(label, family);
            var ft = new FormattedText(wrapped, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, label.Size, brush, 1.0);

            // TextAlignment only means anything relative to a layout box, and that box is
            // MaxTextWidth. Setting alignment while leaving MaxTextWidth at its default (0)
            // makes WPF centre every line about the ORIGIN, which then compounds with this
            // renderer's own horizontal anchor offset - the text ends up centred twice and sits
            // half a width too far left. That is a real regression this exact code caused
            // ("skatepark", "ZUŠ", "smuteční síň", "Nanebevzetí Panny Marie" - all wrap-width 50
            // - reported as "the left corner should be where the center currently is").
            //
            // So: give it a real box, sized to the text's own natural width, and only when the
            // text actually has more than one line to align. Single-line text needs no
            // alignment at all, and the block's left edge then stays exactly at the origin.
            if (wrapped.IndexOf('\n') >= 0)
            {
                // +1 guards against a float-rounding re-wrap when the box is set to exactly the
                // measured width; every line already fits by construction.
                ft.MaxTextWidth = ft.WidthIncludingTrailingWhitespace + 1.0;
                ft.TextAlignment = JustifyToTextAlignment(label.JustifyAlignment);
            }
            return ft;
        }

        /// <summary>
        /// The real renderer's line-breaking rule, ported from
        /// MapControl::Text::CComplexText::LayoutLines (func5439 in the .dcmp).
        ///
        /// It is NOT "break whenever the line would exceed wrap-width", which is what WPF's
        /// FormattedText.MaxTextWidth does and what this used to rely on. The real loop only
        /// breaks when it reaches a WRAP CHARACTER (a space) at a point where the width
        /// accumulated since the start of the line ALREADY exceeds wrap-width - and it then
        /// breaks at the PREVIOUS space, not the current position. Consequences, all three of
        /// which were reported as mismatches against mapy.cz:
        ///
        /// - "zdravotní středisko" (wrap-width 80) stays on ONE line. At its only space the
        ///   accumulated width is just "zdravotní" (~50px), which is under 80, so no break is
        ///   taken; the rest of the string then has no further space to break at. WPF instead
        ///   broke it into two lines the moment the total passed 80.
        /// - "smuteční síň" likewise stays on one line, for the same reason.
        /// - "Nanebevzetí Panny Marie" becomes "Nanebevzetí" / "Panny Marie": the space after
        ///   "Panny" is the first one reached with the width already over wrap-width, and the
        ///   break is taken at the PREVIOUS space, so the first line ends after "Nanebevzetí".
        ///   WPF produced three lines and ellipsized the first ("Nanebev...").
        ///
        /// A word longer than wrap-width is never broken - there is simply no break character
        /// inside it - which is why the real renderer never ellipsizes here either.
        /// '\n' is a hard break. Character advances come from the same cached MeasureChar the
        /// curved engine uses, so wrapping and placement agree on widths.
        /// </summary>
        private string WrapText(LabelCandidate label, FontFamily family)
        {
            string text = label.Text;
            if (label.WrapWidth <= 0 || string.IsNullOrEmpty(text) || text.IndexOf(' ') < 0)
                return text;

            const char WrapChar = ' ';
            float wrapWidth = label.WrapWidth;

            var sb = new System.Text.StringBuilder(text.Length + 4);
            int lineStart = 0;      // 'f' - first index of the line being built
            int lastBreakEnd = 0;   // 'g' - index just AFTER the most recent wrap character
            double widthFromLineStart = 0;  // 'i'
            double widthFromLastBreak = 0;  // 'h'

            void Emit(int from, int toExclusive)
            {
                if (sb.Length > 0) sb.Append('\n');
                if (toExclusive > from) sb.Append(text, from, toExclusive - from);
            }

            int e = 0;
            while (e < text.Length)
            {
                char ch = text[e];

                if (ch == '\n')
                {
                    Emit(lineStart, e);
                    e++;
                    lineStart = lastBreakEnd = e;
                    widthFromLineStart = widthFromLastBreak = 0;
                    continue;
                }

                if (ch == WrapChar && widthFromLineStart > wrapWidth)
                {
                    if (lineStart == lastBreakEnd)
                    {
                        // No earlier break opportunity on this line (a single long word) - the
                        // real code's `f == g` case breaks here instead of looping forever.
                        Emit(lineStart, e);
                        e++;
                        lineStart = lastBreakEnd = e;
                        widthFromLineStart = widthFromLastBreak = 0;
                        continue;
                    }
                    Emit(lineStart, lastBreakEnd - 1); // exclude the wrap character itself
                    lineStart = lastBreakEnd;
                    widthFromLineStart = widthFromLastBreak;
                    continue; // re-examine this same character against the new line
                }

                double advance = MeasureChar(ch, label.FaceName, family, label.Size);
                widthFromLineStart += advance;
                widthFromLastBreak += advance;
                e++;
                if (ch == WrapChar)
                {
                    lastBreakEnd = e;
                    widthFromLastBreak = 0;
                }
            }

            Emit(lineStart, text.Length);
            return sb.ToString();
        }

        /// <summary>
        /// Offset from the anchor point to the text's LEFT edge.
        ///
        /// These names describe where the text SITS RELATIVE TO THE POINT, not which edge of
        /// the text is pinned - the Mapnik-lineage convention the real style files use.
        /// "left" means the text is placed to the left of the point, so its RIGHT edge lands on
        /// the point (offset -width); "right" places it to the right, so its LEFT edge lands on
        /// the point (offset 0).
        ///
        /// This was inverted here, which drew every "right"-aligned label a full text width too
        /// far left and every "left"-aligned one a full width too far right - the reported
        /// "Háj ve Slezsku-žst.: the left corner should be where the right corner currently is".
        /// "middle" is symmetric and was unaffected.
        /// </summary>
        private static double HorizontalAnchorOffset(string horizontalAlignment, double width)
        {
            if (horizontalAlignment == "left") return -width;  // text sits left of the point
            if (horizontalAlignment == "right") return 0;      // text sits right of the point
            return -width / 2; // middle/adjust/auto/null - centred on the point
        }

        /// <summary>
        /// Offset from the anchor point to the text's TOP edge. Same convention as
        /// HorizontalAnchorOffset and it was inverted the same way: "top" places the text ABOVE
        /// the point (its bottom edge on the point, offset -height), "bottom" places it BELOW
        /// (its top edge on the point, offset 0).
        ///
        /// Confirmed against real data rather than assumed: "Dohnálkův park" resolves to
        /// vertical-alignment="bottom" (Br4Decoder.exe labeltest), and was reported as drawn
        /// too high by roughly one text height - exactly what returning -height instead of 0
        /// produces. 275 of the 2450 real textsymbolizers use "bottom", so this was not a rare
        /// path.
        /// </summary>
        private static double VerticalAnchorOffset(string verticalAlignment, double height)
        {
            if (verticalAlignment == "top") return -height;   // text sits above the point
            if (verticalAlignment == "bottom") return 0;      // text sits below the point
            return -height / 2; // middle/auto/null - centred on the point
        }

        private static TextAlignment JustifyToTextAlignment(string justifyAlignment)
        {
            if (justifyAlignment == "left") return TextAlignment.Left;
            if (justifyAlignment == "right") return TextAlignment.Right;
            return TextAlignment.Center;
        }

        private static SolidColorBrush ColorBrush(uint argb) => new SolidColorBrush(Color.FromArgb(
            (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));

        /// <summary>Phase 6c: the curved/line-following engine, restructured for Phase 6d's
        /// sorted collision pass - this now COLLECTS every repeat instance of one assembled
        /// line (appending a PendingLabel per instance) instead of drawing them immediately;
        /// RefreshLabelsCore sorts everything by collision priority and only then draws.
        ///
        /// Anchor placement follows the real engine exactly (verified against the .dcmp, see
        /// ComputeAnchorArcs). Everything is computed in the pan-invariant COLLISION space -
        /// the chain's global map pixel coordinates rotated about a fixed origin, with no view
        /// translation - so neither the collision outcome nor the identity hash depends on
        /// where the view currently is; RefreshLabelsCore's constant collision->screen offset
        /// is applied only at draw time. See its ANTI-FLICKER #1 comment.</summary>
        private void CollectCurvedLabel(LabelCandidate label, List<PendingLabel> outPending)
        {
            if (label.Polyline == null || label.Polyline.Count < 2) return;

            // label.Polyline is GLOBAL display-tile pixel space (Stage B5 - see
            // LabelCandidate.Polyline's doc comment), assembled from several tiles' fragments
            // by LineAssembler, so there is no per-tile offset to apply at all (a merged chain
            // may no longer belong to any single tile). Rotating it about the fixed origin is
            // the whole conversion into collision space.
            var pts = new List<Point>(label.Polyline.Count);
            foreach (var p in label.Polyline)
            {
                var (cx, cy) = RotateMapToScreen(p.X, p.Y, _rotationDegrees);
                pts.Add(new Point(cx, cy));
            }

            // Reading-direction flip is decided per INSTANCE, on that instance's own local
            // sub-arc, inside BuildCurvedInstance - not once for the whole chain. Deciding it
            // from the whole chain's overall chord was a real reported bug (a street name and
            // the river "Hrabynka" rendering upside down): a long winding assembled chain can
            // have one instance's own placement window pointing opposite to the chain's
            // overall chord while that chord still points rightward.

            var cum = new double[pts.Count];
            for (int i = 1; i < pts.Count; i++)
                cum[i] = cum[i - 1] + Distance(pts[i - 1], pts[i]);
            double totalLength = cum[cum.Length - 1];

            var family = _fontStore.Resolve(label.FaceName);
            double textLength = MeasureText(label.Text, label.FaceName, family, label.Size);

            // Hard guard against a runaway/effectively-infinite loop below - a real freeze was
            // seen on a fresh launch (frozen before any tile even painted, i.e. inside the
            // very first tile's label pass) that this project's own screenshot-based testing
            // didn't reproduce, so the exact real-data trigger wasn't isolated - NaN/Infinity
            // propagating from a degenerate polyline (duplicate/coincident points, an extreme
            // coordinate from a bad transform) is the most likely cause. Reject non-finite/
            // non-positive lengths outright rather than trust the geometry is always
            // well-formed. Note the fit test is against the WHOLE assembled chain, not any one
            // part - see ComputeAnchorArcs for why that distinction matters.
            if (!IsFinitePositive(totalLength) || !IsFinitePositive(textLength) || textLength > totalLength)
                return;

            foreach (double anchorArc in ComputeAnchorArcs(label, cum, totalLength, textLength, _zoom))
            {
                double startArc = anchorArc - textLength / 2.0;
                // Clamp fully on-chain - an anchor near either end can otherwise place the
                // string partly off the chain's start/end. Clamping against the whole chain
                // (not the anchor's own part) is the point: the text is free to run past a
                // part boundary into its neighbours.
                if (startArc < 0) startArc = 0;
                if (startArc + textLength > totalLength) startArc = totalLength - textLength;
                if (startArc < 0) continue;

                // Phase 6d, Stage B3: each repeat instance is its own Collidable with its own
                // priority - a crowded area can drop some instances of a road name while
                // keeping others, rather than an all-or-nothing decision for the whole line.
                // Identity is the anchor's position in collision space, which is invariant under
                // panning AND under other parts loading/evicting: an anchor sits at a fixed
                // offset inside a fixed part, so prepending a part shifts both the chain's arc
                // origin and this anchor's arc coordinate by exactly the same amount, leaving
                // the position it resolves to unchanged.
                var (anchorPt, _) = PointAtArcLength(pts, cum, anchorArc);
                ulong id = StableLabelHash(label.Text, anchorPt.X, anchorPt.Y);

                PendingLabel pending = BuildCurvedInstance(label, pts, cum, startArc, textLength, family, id);

                // Slide along the line to clear the route's own icons rather than losing the
                // name to them. Markers are unconditional obstacles (they are already painted
                // into the tile bitmap), so before this a bike route's name simply vanished
                // wherever its own repeating bike icon sat on top of it. Shifting is tried in
                // whole-character steps, rightward (further along the line) first - which reads
                // as the name nudging a few characters along - then leftward, before giving up
                // and letting the instance take its chances in normal arbitration.
                //
                // Tested against the MARKER-ONLY index on purpose: the chosen offset then
                // depends solely on icon positions, so it is identical on every rebuild and
                // survives the reuse short-circuit intact. Testing against the main index here
                // would make the offset depend on which labels happened to be placed first,
                // which is exactly the instability the anti-flicker work removed.
                // Coarse test gates the precise one: the coarse box strictly contains the glyph
                // boxes, so "coarse clear" proves "precise clear" and the common case (no icon
                // anywhere near this instance) costs one box query instead of one per glyph.
                if (pending != null
                    && _markerIndex.Overlaps(CoarseInstanceCollidable(label, pts, cum, startArc, textLength))
                    && _markerIndex.Overlaps(pending.Collidable))
                {
                    pending = SlideClearOfMarkers(label, pts, cum, startArc, textLength, totalLength, family, id) ?? pending;
                }

                if (pending != null) outPending.Add(pending);
            }
        }

        /// <summary>How many whole-character steps a curved instance may slide along its line
        /// trying to clear a marker before giving up. Six is enough to step past a route icon
        /// (icons are a few characters wide) without letting a name wander far from the anchor
        /// the real repeat algorithm chose for it.</summary>
        private const int MaxMarkerAvoidSteps = 6;

        /// <summary>Tries to reposition one curved instance so it no longer overlaps any
        /// line-following sprite, by stepping along the line in whole-character increments -
        /// rightward (further along the line) first, so the visible effect is the name nudging
        /// a few characters along, then leftward. Returns null if nothing within
        /// MaxMarkerAvoidSteps clears the icons, in which case the caller keeps the original
        /// placement and lets normal arbitration decide its fate.
        ///
        /// Only the marker index is consulted, never the main one - see the call site for why
        /// that matters to determinism and to the reuse short-circuit.</summary>
        private PendingLabel SlideClearOfMarkers(LabelCandidate label, List<Point> pts, double[] cum,
            double startArc, double textLength, double totalLength, FontFamily family, ulong id)
        {
            double charStep = textLength / Math.Max(1, label.Text.Length);
            if (!IsFinitePositive(charStep)) return null;

            for (int stepIndex = 1; stepIndex <= MaxMarkerAvoidSteps; stepIndex++)
            {
                for (int dir = 0; dir < 2; dir++)
                {
                    double shifted = startArc + (dir == 0 ? stepIndex : -stepIndex) * charStep;
                    if (shifted < 0 || shifted + textLength > totalLength) continue;

                    // Coarse reject FIRST. Building an instance means laying out and
                    // transforming every glyph, which is far too expensive to do a dozen times
                    // per label just to discover most offsets are still blocked - doing exactly
                    // that pushed the curved pass from ~90ms to ~400ms. A single quad spanning
                    // the candidate text window is enough to discard the blocked offsets, and
                    // the survivor is still verified precisely below, so the cheap test can only
                    // cost an occasional missed opportunity, never a wrong placement.
                    if (_markerIndex.Overlaps(CoarseInstanceCollidable(label, pts, cum, shifted, textLength)))
                        continue;

                    PendingLabel alt = BuildCurvedInstance(label, pts, cum, shifted, textLength, family, id);
                    if (alt != null && !_markerIndex.Overlaps(alt.Collidable)) return alt;
                }
            }
            return null;
        }

        /// <summary>A single cheap box covering roughly where one curved instance's text would
        /// sit: the chord from its start to its end arc, displaced by the symbolizer's
        /// perpendicular offset and given the text's own height. Deliberately approximate and
        /// deliberately generous - it exists only to reject hopeless offsets before paying for
        /// real glyph layout, never to decide a final placement.</summary>
        private Collidable CoarseInstanceCollidable(LabelCandidate label, List<Point> pts, double[] cum, double startArc, double textLength)
        {
            var (a, _) = PointAtArcLength(pts, cum, startArc);
            var (b, _) = PointAtArcLength(pts, cum, startArc + textLength);

            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            double angle = len > 1e-6 ? Math.Atan2(dy, dx) : 0.0;

            double midX = (a.X + b.X) / 2.0, midY = (a.Y + b.Y) / 2.0;
            if (label.PerpendicularOffset != 0 && len > 1e-6)
            {
                // Perpendicular to the chord, same sign convention the glyph placement uses.
                midX += -dy / len * label.PerpendicularOffset;
                midY += dx / len * label.PerpendicularOffset;
            }

            var quad = RotatedQuad(midX, midY, Math.Max(len, textLength) / 2.0, label.Size * 0.7, angle);
            return new Collidable
            {
                Boxes = new[] { quad },
                Margin = label.Margin > 0 ? label.Margin : CollisionIndex.DefaultMargin,
                Layer = 0,
                CanCollideWith = CollideTextOnly,
            };
        }

        /// <summary>The real repeat-anchor algorithm, reverse-engineered from the actual wasm
        /// renderer and verified against its disassembly - this is the piece that decides WHERE
        /// along a line its name(s) get placed.
        ///
        /// Two distinct modes, exactly as in the real engine
        /// (MapControl::Anchors::CAnchorGeometryUpdater::GenerateMissingAnchors, func5545 in
        /// "wasm decomp files/release-sym-v1.13.11-lib-maps-mt.dcmp"):
        ///
        /// - No repeat configured (repeat-distance below 1 - the real code's own
        ///   SetAnchorRepeatCfg treats `c &lt; 1.0f` as "no repeat" and raises its field-116
        ///   flag): ONE anchor, dead centre of the WHOLE multipart line -
        ///   GetPosAtDistance(line, totalLength * 0.5f).
        ///
        /// - Repeat configured: anchors are generated PER LINE PART, each from that part's own
        ///   length - the real loop walks the multipart line's parts and calls
        ///   GenerateRepeatAnchors(step, GetLinePartLength(line, partIndex)) for each one. It
        ///   never divides the whole merged line's length. That is what makes anchor positions
        ///   stable while panning, and it is why this renderer keeps part boundaries through
        ///   assembly (LabelCandidate.PartVertexStarts): a part's length is fixed when its tile
        ///   is decoded and does not change when some other tile loads or evicts, whereas
        ///   anything derived from the whole current chain's length shifts on every rebuild -
        ///   the direct cause of the reported "street names jitter while panning".
        ///
        /// Within one part, GenerateRepeatAnchors itself is:
        ///   if (partLength &lt; step * 0.5)  -&gt; no anchors at all
        ///   count = round(partLength / step)
        ///   count == 1 -&gt; one anchor at partLength * 0.5 (centred in the part)
        ///   else       -&gt; count anchors at (partLength / count) * (i + 0.5)
        /// i.e. each anchor is the CENTRE of its own equal share, not a left-packed start.
        ///
        /// Returned values are arc lengths along the WHOLE chain (part start + local offset) -
        /// the text is laid out along the whole chain and may cross part boundaries freely,
        /// matching CMultipartLine's own segment walk, which is global across the chain rather
        /// than part-local. Confining the text to one part instead is what briefly made long
        /// trail/cycle-route names vanish: their name is longer than one tile's clipped
        /// fragment, so every instance got rejected as "doesn't fit".</summary>
        /// <summary>
        /// Stage B6 - the repeat step, from the real engine's own formula
        /// (CAnchorGeometryUpdater::SetAnchorRepeatCfg, field 132 in the .dcmp):
        /// <code>
        ///   stepWorld = (textWidth + repeatDistance) * ZoomToMercatorsPerPixel(referenceZoom)
        ///   referenceZoom = min(20, roundUpToMultipleOf4(zoom))
        /// </code>
        /// Because mercators-per-pixel halves with each zoom level, converting that world
        /// distance back into pixels at the zoom actually being drawn collapses to a power of
        /// two:
        /// <code>
        ///   stepPixels = (textWidth + repeatDistance) * 2^(zoom - referenceZoom)
        /// </code>
        /// which also explains the design: line length in pixels scales with 2^zoom too, so the
        /// NUMBER of repeats along a given road is zoom-invariant.
        ///
        /// <para><b>ZoomOffset is an empirical calibration, not a derived value.</b> Applying
        /// the formula with this project's own display zoom taken literally gives a far denser
        /// result than mapy.cz shows (at display zoom 17 the reference zoom is 20, so the factor
        /// is 1/8 and the step collapses to ~44px). That means this renderer's display zoom
        /// numbering does not line up with the zoom the real engine feeds this formula - a
        /// mismatch that was never resolved from the disassembly alone. ZoomOffset absorbs it,
        /// and is the single value to change when comparing side by side against real mapy.cz
        /// screenshots: larger = sparser labels, smaller = denser. Each +1 doubles the spacing.
        /// The current value was chosen to bring route names back to roughly mapy.cz's density
        /// after per-part anchoring made them noticeably sparser than the previous
        /// Spacing-based step.</para>
        /// </summary>
        private const int AnchorZoomOffset = 2;

        private static double RepeatStepPixels(LabelCandidate label, double textLength, int zoom)
        {
            int effectiveZoom = zoom + AnchorZoomOffset;
            int referenceZoom = effectiveZoom >= 20 ? 20 : (effectiveZoom + 3) / 4 * 4; // round UP to a multiple of 4
            double step = (textLength + label.RepeatDistance) * Math.Pow(2.0, effectiveZoom - referenceZoom);

            // Never let the step fall below the text itself, or instances would overlap their
            // own neighbours before collision ever got a say.
            return Math.Max(step, textLength);
        }

        private static List<double> ComputeAnchorArcs(LabelCandidate label, double[] cum, double totalLength, double textLength, int zoom)
        {
            var anchors = new List<double>();

            // Single-anchor mode - centred on the whole line, exactly as the real single-anchor
            // path does. 251 of 2450 real textsymbolizers carry no repeat-distance at all.
            if (label.RepeatDistance <= 0)
            {
                anchors.Add(totalLength * 0.5);
                return anchors;
            }

            // Step now comes from the real engine's own formula - see RepeatStepPixels.
            double step = RepeatStepPixels(label, textLength, zoom);
            if (!IsFinitePositive(step)) return anchors;

            int[] partStarts = label.PartVertexStarts;
            bool hasParts = partStarts != null && partStarts.Length > 0;
            int partCount = hasParts ? partStarts.Length : 1;

            for (int p = 0; p < partCount; p++)
            {
                int firstVertex = hasParts ? partStarts[p] : 0;
                int lastVertex = (hasParts && p + 1 < partStarts.Length) ? partStarts[p + 1] : cum.Length - 1;
                if (firstVertex < 0 || lastVertex >= cum.Length || lastVertex <= firstVertex) continue;

                double partStartArc = cum[firstVertex];
                double partLength = cum[lastVertex] - partStartArc;
                if (!IsFinitePositive(partLength)) continue;

                // The real engine's own precondition - a part shorter than half a step gets no
                // anchors at all, not even one.
                if (partLength < step * 0.5) continue;

                int count = (int)Math.Round(partLength / step, MidpointRounding.AwayFromZero);
                if (count < 1) continue;

                // Independent safety cap, so this stays bounded by a hard iteration count no
                // matter what a malformed/extreme part produces.
                const int maxInstancesPerPart = 8;
                if (count > maxInstancesPerPart) count = maxInstancesPerPart;

                for (int i = 0; i < count; i++)
                    anchors.Add(partStartArc + (count == 1 ? partLength * 0.5 : (partLength / count) * (i + 0.5)));
            }

            // If the whole chain ends up with exactly ONE instance, centre it on the CHAIN
            // rather than on whichever part happened to produce it.
            //
            // Reported mismatch: short straight streets carrying a single name (V Rybníkách,
            // Kostelní, Nad Školou) had it visibly off-centre, while others looked right. The
            // difference is whether the street is split across a tile boundary. Anchors are
            // generated per part, so a street made of a 150px part and a 100px part gets its
            // one anchor centred in the 150px part - i.e. centred on a fraction of the street.
            // A street lying inside a single tile is one part, so it looked correct. Per-part
            // anchoring is what keeps positions stable while panning (see this method's main
            // doc comment) and is kept for the repeating case, but for a lone label there is no
            // stability argument to make - and centring on the street is what mapy.cz shows.
            if (anchors.Count == 1)
            {
                anchors[0] = totalLength * 0.5;
            }

            return anchors;
        }

        private static bool IsFinitePositive(double v) => !double.IsNaN(v) && !double.IsInfinity(v) && v > 0;

        /// <summary>Builds one curved instance ready for arbitration - every glyph's placement
        /// transform plus the matching collision boxes - or returns null if the instance is
        /// rejected outright for bending too sharply (max-char-angle-delta) or having nothing
        /// drawable. Does NOT test collision or draw: RefreshLabelsCore's sorted pass does both,
        /// and DrawCurvedPending renders whatever survives.
        ///
        /// Rewritten from one PushTransform(RotateTransform)+DrawText call PER GLYPH to: build
        /// each glyph's outline geometry ONCE ever (cached, see GetOrCreateCharGeometry) at a
        /// fixed local origin, then per placement just apply a cheap Matrix (rotate around that
        /// local origin, then translate onto the path point - see GetOrCreateCharGeometry's doc
        /// comment for why this is equivalent to the old per-glyph RotateTransform pivot), and
        /// combine every glyph of the whole instance into one frozen GeometryGroup drawn with
        /// TWO DrawGeometry calls total (stroke-only for the halo, then fill-only on top - see
        /// below for why not one combined fill+pen call). The old per-glyph approach's real cost
        /// wasn't the draw call count so much as `new FormattedText(...)` re-running text
        /// layout/shaping from scratch for every glyph of every instance of every rebuild -
        /// caching the built geometry once eliminates that entirely; reusing it via a Matrix
        /// transform is essentially free by comparison.</summary>
        private PendingLabel BuildCurvedInstance(LabelCandidate label, List<Point> pts, double[] cum, double startArc, double textLength, FontFamily family, ulong id)
        {
            // Reading-direction flip - LOCAL to this instance's own sub-arc (startArc ..
            // startArc+textLength), not the whole line's overall chord (see CollectCurvedLabel's
            // doc comment for the real bug this fixes: a winding assembled chain can point
            // opposite to its own overall chord for one particular instance's placement
            // window even while the whole chain's chord still points rightward). If this
            // instance's own local chord points left, walk it from the other end instead -
            // same "always come out right-side up" rule as before, just decided per-instance.
            var (localStartPt, _) = PointAtArcLength(pts, cum, startArc);
            var (localEndPt, _) = PointAtArcLength(pts, cum, startArc + textLength);
            bool reversed = localEndPt.X < localStartPt.X;

            double arc = reversed ? startArc + textLength : startArc;
            double step = reversed ? -1.0 : 1.0;

            double? prevAngle = null;
            var placements = new List<(char ch, Point pos, double angle)>();

            foreach (char ch in label.Text)
            {
                var (pt, rawAngle) = PointAtArcLength(pts, cum, arc);
                // Walking backward along the arc means the glyph's reading-forward direction
                // is the OPPOSITE of the path's local forward tangent - flip 180 degrees so
                // the character still faces the way it's actually being read, not the way
                // arc-length happens to increase.
                double angle = reversed ? NormalizeAngleDelta(rawAngle + 180) : rawAngle;
                if (prevAngle.HasValue)
                {
                    double delta = Math.Abs(NormalizeAngleDelta(angle - prevAngle.Value));
                    if (delta > label.MaxCharAngleDeltaDegrees) return null; // too sharp a bend - reject this whole instance
                }
                prevAngle = angle;

                placements.Add((ch, pt, angle));
                arc += step * MeasureChar(ch, label.FaceName, family, label.Size);
            }

            // Phase 6d, Stage B3 (RENDERER-PLAN.md): compute every glyph's transform AND its
            // collision box BEFORE drawing anything - one box per glyph, matching the real
            // engine's own multi-AddBox design on CCollisionInfo. If the whole instance
            // collides, NOTHING is drawn for it - no partial label.
            var glyphs = new List<(Geometry geom, Matrix m)>();
            var boxes = new List<CollisionQuad>();
            foreach (var pl in placements)
            {
                Geometry charGeom = GetOrCreateCharGeometry(label.FaceName, family, label.Size, pl.ch);
                if (charGeom.IsEmpty()) continue; // e.g. a space - nothing to place

                var m = Matrix.Identity;
                // The symbolizer's own dy (PerpendicularOffset - see its doc comment), applied
                // in the glyph's own LOCAL pre-rotation frame, same axis the cached geometry's
                // baked-in -height/2 vertical-centering offset already uses - so it composes
                // with that centering rather than fighting it, and ends up perpendicular to the
                // path's tangent once rotated below (not a plain screen-Y shift, which would be
                // wrong for anything but a horizontal path). This is what pulls a route/trail
                // name off the line it follows instead of drawing centered on top of it.
                if (label.PerpendicularOffset != 0) m.Translate(0, label.PerpendicularOffset);
                m.Rotate(pl.angle);              // around the glyph's own local origin (0,0)
                m.Translate(pl.pos.X, pl.pos.Y);  // then onto its point on the path
                glyphs.Add((charGeom, m));
                boxes.Add(QuadFromGeometryBounds(charGeom.Bounds, m));
            }
            if (glyphs.Count == 0) return null;

            var collidable = new Collidable
            {
                Boxes = boxes.ToArray(),
                Margin = label.Margin > 0 ? label.Margin : CollisionIndex.DefaultMargin,
                StaticOrder = CollisionIndex.PackStaticOrder(OrderLayerText, (uint)label.DrawOrderIndex, (uint)(id & 0x7FFFFFFFUL)),
                Layer = 0,
                CanCollideWith = CollideTextOnly,
                // Stage B4 - repeat-distance suppression, independent of and checked before
                // the SAT pass (matches the real CCollisionScene keeping IsRepeatDistanceCollision
                // as a distinct query from IsCollision). label.RepeatDistance here is still the
                // raw XML pixel value, not a resolved step (see LabelCandidate.RepeatDistance's
                // doc comment on the unresolved unit conversion) - used ONLY as a suppression
                // radius here, which is a much less unit-sensitive use than a placement step.
                RepeatTextHash = Fnv1a64.Hash(label.Text),
                MinRepeatDistance = label.RepeatDistance,
            };

            return new PendingLabel { Label = label, Glyphs = glyphs, Collidable = collidable, TieBreak = id };
        }

        /// <summary>Draws one curved instance that has already won arbitration. The
        /// GeometryGroup is built HERE rather than in BuildCurvedInstance so that rejected
        /// instances - routinely about half of them in a dense view - never pay for it.</summary>
        private void DrawCurvedPending(DrawingContext dc, PendingLabel pending)
        {
            LabelCandidate label = pending.Label;
            var brush = ColorBrush(label.Fill);

            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            // Nonzero, not the GeometryGroup default (EvenOdd) - EvenOdd XORs overlapping
            // children, so any two glyphs whose shapes touch (tight kerning, an accent, the
            // baked-in vertical-center offset below) would punch an accidental hole where they
            // overlap. Nonzero just unions them, which is what a run of independent letters
            // actually wants.
            foreach (var g in pending.Glyphs)
            {
                // Each glyph matrix maps its cached local outline into COLLISION space; append
                // the frame's constant collision->screen translation to actually draw it (see
                // RefreshLabelsCore's ANTI-FLICKER #1). Matrix.Translate post-multiplies, which
                // is exactly the "then move it onto the screen" step wanted here.
                var m = g.m;
                m.Translate(_collisionToScreenX, _collisionToScreenY);
                group.Children.Add(new GeometryGroup { Transform = new MatrixTransform(m), Children = { g.geom } });
            }
            group.Freeze();

            if (label.HaloFill.HasValue && label.HaloRadius > 0)
            {
                var haloPen = new Pen(ColorBrush(label.HaloFill.Value), label.HaloRadius * 2)
                {
                    LineJoin = PenLineJoin.Round,
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                haloPen.Freeze();
                // Stroke-only, then fill-only on top (not one dc.DrawGeometry(brush, pen,
                // group) call) - a pen stroke is centered ON the outline, so half its width
                // bleeds inward over the fill near every glyph edge if fill and stroke paint
                // together. Drawing fill last, fully opaque, guarantees it's never eaten into -
                // same guarantee the old copy-behind-then-fill-on-top halo trick gave, just
                // with 2 calls per instance instead of up to HaloOffsetCount+1 per glyph.
                dc.DrawGeometry(null, haloPen, group);
                _drawTextCallCount++;
            }
            dc.DrawGeometry(brush, null, group);
            _drawTextCallCount++;
        }

        private int _drawTextCallCount; // diagnostic - reset/logged per rebuild in RefreshLabelsCore

        /// <summary>Phase 6d, Stage B3 - the collision quad for one glyph: its cached
        /// geometry's LOCAL bounds (Geometry.Bounds - the same bounding box WPF itself uses),
        /// transformed by the exact same Matrix `m` used to actually draw it. Corners in
        /// proper cyclic order (top-left, top-right, bottom-right, bottom-left), not diagonal
        /// pairs - matches CollisionQuad's own convention.</summary>
        /// <summary>An oriented box of half-extents (hw,hh) centred at (cx,cy) and turned by
        /// `angle` radians clockwise in screen space - the same convention SpriteBlitter.Blit
        /// uses to paint the sprite, so the collision box matches the pixels. Corners in cyclic
        /// order, matching CollisionQuad's contract.</summary>
        private static CollisionQuad RotatedQuad(double cx, double cy, double hw, double hh, double angle)
        {
            double cos = Math.Cos(angle), sin = Math.Sin(angle);
            Vec2 Corner(double ox, double oy) => new Vec2(
                (float)(cx + ox * cos - oy * sin),
                (float)(cy + ox * sin + oy * cos));
            return new CollisionQuad(Corner(-hw, -hh), Corner(hw, -hh), Corner(hw, hh), Corner(-hw, hh));
        }

        private static CollisionQuad QuadFromGeometryBounds(Rect bounds, Matrix m)
        {
            Point p0 = m.Transform(new Point(bounds.Left, bounds.Top));
            Point p1 = m.Transform(new Point(bounds.Right, bounds.Top));
            Point p2 = m.Transform(new Point(bounds.Right, bounds.Bottom));
            Point p3 = m.Transform(new Point(bounds.Left, bounds.Bottom));
            return new CollisionQuad(
                new Vec2((float)p0.X, (float)p0.Y), new Vec2((float)p1.X, (float)p1.Y),
                new Vec2((float)p2.X, (float)p2.Y), new Vec2((float)p3.X, (float)p3.Y));
        }

        /// <summary>Builds and caches one character's outline geometry, anchored so its
        /// vertical center sits at local (0,0) - i.e. built at (0, -height/2), the same offset
        /// the old per-glyph DrawText call used, just baked into the geometry itself instead of
        /// applied as a draw-time offset. That means rotating this geometry around its own
        /// local origin (0,0) and then translating onto a path point (pl.pos) is mathematically
        /// identical to the old approach's PushTransform(RotateTransform(angle, pl.pos.X,
        /// pl.pos.Y)) + DrawText(ft, (pl.pos.X, pl.pos.Y - height/2)): both reduce to
        /// pl.pos + Rotate((0, -height/2), angle). Cached per (face, size, char) - built once
        /// ever for a given glyph, reused via cheap Matrix transforms afterward, which is the
        /// actual fix for the old approach's real cost (FormattedText re-running text
        /// layout/shaping from scratch per glyph per frame - see PlaceCurvedInstance's doc
        /// comment).</summary>
        private readonly Dictionary<(string face, float size, char ch), Geometry> _glyphGeometryCache =
            new Dictionary<(string, float, char), Geometry>();

        private Geometry GetOrCreateCharGeometry(string faceName, FontFamily family, float size, char ch)
        {
            var key = (faceName, size, ch);
            Geometry geom;
            if (_glyphGeometryCache.TryGetValue(key, out geom)) return geom;

            var typeface = GetTypeface(faceName, family);
            var ft = new FormattedText(ch.ToString(), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, size, Brushes.Black, 1.0); // brush is irrelevant - geometry carries no color
            geom = ft.BuildGeometry(new Point(0, -ft.Height / 2));
            geom.Freeze();
            _glyphGeometryCache[key] = geom;
            return geom;
        }

        /// <summary>`Typeface` only depends on the font family/style/weight/stretch, never on
        /// size - real measured cost stayed high (4822ms for one rebuild, only 6223 real
        /// glyphs, ~0.8ms/glyph - far too slow for plain FormattedText) even after removing
        /// TextBlock entirely. Root cause: `new Typeface(...)` was being called PER GLYPH PER
        /// HALO COPY (up to 9x per character) against a real file-backed custom FontFamily,
        /// which does real font-resolution work each time (loading/matching against the actual
        /// .ttf, not a cheap struct copy) - a well-known WPF cost for custom-loaded fonts
        /// specifically (a system font is usually already resolved/cached internally by WPF's
        /// font cache; a `file:///`-loaded one often isn't). Caching by face name cuts this to
        /// once per distinct face, not once per glyph.</summary>
        private readonly Dictionary<string, Typeface> _typefaceCache = new Dictionary<string, Typeface>();

        private Typeface GetTypeface(string faceName, FontFamily family)
        {
            Typeface tf;
            if (_typefaceCache.TryGetValue(faceName, out tf)) return tf;
            tf = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            _typefaceCache[faceName] = tf;
            return tf;
        }

        /// <summary>FormattedText, not a throwaway TextBlock + full layout Measure() - the
        /// curved engine calls this once PER CHARACTER, for every character of every instance
        /// of every line-geometry label, every single time RefreshLabels rebuilds (i.e. after
        /// every tile load). FormattedText measures without touching the visual tree at all,
        /// and _charWidthCache below memoizes the truly-repeated case (the same digit/letter at
        /// the same face+size, which is most characters in practice) so even FormattedText
        /// construction only happens once per distinct glyph.</summary>
        private double MeasureText(string text, string faceName, FontFamily family, float size)
        {
            var typeface = GetTypeface(faceName, family);
            var ft = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, size, Brushes.Black, 1.0);
            return ft.WidthIncludingTrailingWhitespace;
        }

        private readonly Dictionary<(string face, float size, char ch), double> _charWidthCache =
            new Dictionary<(string, float, char), double>();

        private double MeasureChar(char ch, string faceName, FontFamily family, float size)
        {
            var key = (faceName, size, ch);
            double w;
            if (_charWidthCache.TryGetValue(key, out w)) return w;
            w = MeasureText(ch.ToString(), faceName, family, size);
            _charWidthCache[key] = w;
            return w;
        }

        private static double Distance(Point a, Point b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        /// <summary>Walks the polyline (with precomputed cumulative arc lengths `cum`) to the
        /// point at arc-length `s`, plus the local tangent angle (degrees) at that point.
        /// Clamps to the polyline's ends rather than extrapolating past them.</summary>
        private static (Point point, double angleDeg) PointAtArcLength(List<Point> pts, double[] cum, double s)
        {
            int n = pts.Count;
            if (s <= 0) return (pts[0], AngleDeg(pts[0], pts[1]));
            if (s >= cum[n - 1]) return (pts[n - 1], AngleDeg(pts[n - 2], pts[n - 1]));

            int i = 1;
            while (i < n && cum[i] < s) i++;
            double segStart = cum[i - 1], segEnd = cum[i];
            double t = segEnd > segStart ? (s - segStart) / (segEnd - segStart) : 0;
            Point a = pts[i - 1], b = pts[i];
            var p = new Point(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
            return (p, AngleDeg(a, b));
        }

        private static double AngleDeg(Point a, Point b) => Math.Atan2(b.Y - a.Y, b.X - a.X) * 180.0 / Math.PI;

        private static double NormalizeAngleDelta(double deltaDeg)
        {
            while (deltaDeg > 180) deltaDeg -= 360;
            while (deltaDeg < -180) deltaDeg += 360;
            return deltaDeg;
        }

        /// <summary>The forward counterpart of RotateScreenToMap - rotates a MapCanvas-local
        /// (unrotated) vector INTO screen space by mapDegrees, i.e. the same transform
        /// MapRotateTransform itself visually applies to MapCanvas's contents. Used to keep
        /// each upright label's POSITION in sync with its rotated map content, while the label
        /// itself (drawn on the never-rotated PinCanvas) stays upright.</summary>
        private static (double x, double y) RotateMapToScreen(double x, double y, double mapDegrees) =>
            RotateScreenToMap(x, y, -mapDegrees);

        /// <summary>Cheaply keeps the (possibly stale) label overlay image visually tracking
        /// the map during an active pan, instead of leaving it frozen at its last-rendered
        /// screen position for the whole gesture (a real, immediately-reported regression from
        /// debouncing the real rebuild - RENDERER-PLAN.md's Phase 6c perf section). A pure
        /// translation is only a CORRECT representation of "how the overlay should move" for a
        /// plain center (pan) change - deliberately a no-op if zoom or rotation differ from
        /// what the overlay's current content was actually rendered for: unlike a uniform pan
        /// shift, a rotation change moves every label along its own arc around the viewport
        /// center (not a shared straight-line delta), which a single Canvas translate cannot
        /// represent - and even if it could, translating would move the glyphs' positions
        /// without re-rotating them to stay upright, the opposite of what labels need. Left
        /// frozen in that case instead (same behavior as before this fix, acceptable since
        /// rotation here is only ever a discrete, infrequent button click, not a continuous
        /// drag - the debounced rebuild lands ~150ms later regardless).</summary>
        private void RepositionLabelOverlayForPan()
        {
            if (_labelOverlayImage == null || _zoom != _labelOverlayZoom) return;
            if (_rotationDegrees != _labelOverlayRotationDegrees) return;

            double mapSize = TileSize * Math.Pow(2, _zoom);
            double dxMap = (_centerX - _labelOverlayCenterX) * mapSize;
            double dyMap = (_centerY - _labelOverlayCenterY) * mapSize;
            // Content shifts opposite to how the view center moves (matches DisplayTile's own
            // startX/startY convention) - negate before rotating into screen space.
            var (dxScreen, dyScreen) = RotateMapToScreen(-dxMap, -dyMap, _rotationDegrees);
            Canvas.SetLeft(_labelOverlayImage, dxScreen);
            Canvas.SetTop(_labelOverlayImage, dyScreen);
        }

        private void RotateLeftButton_Click(object sender, RoutedEventArgs e) => SetRotation(_rotationDegrees - 15);
        private void RotateRightButton_Click(object sender, RoutedEventArgs e) => SetRotation(_rotationDegrees + 15);
        private void RotateResetButton_Click(object sender, RoutedEventArgs e) => SetRotation(0);

        /// <summary>Rotates MapCanvas only (PinCanvas stays upright - see the layer-structure
        /// comment). In Fixed light mode no reshade is needed: an already-shaded tile rotates
        /// correctly as a plain image, the same way the real mapy.cz app's default lighting
        /// mode works. In ScreenRelative mode the sun direction depends on heading, so every
        /// active tile needs reshading here - see ReshadeActiveTiles/GetEffectiveSunDirection.</summary>
        private void SetRotation(double degrees)
        {
            _rotationDegrees = ((degrees % 360) + 360) % 360;
            MapRotateTransform.Angle = _rotationDegrees;
            if (_screenRelativeLight) ReshadeActiveTiles();
            UpdateTiles(); // cheap - just refreshes StatusText and re-checks visible tile keys
        }

        private void Viewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _dragging = true;
            _dragStartMouse = e.GetPosition(Viewport);
            _dragStartCenterX = _centerX;
            _dragStartCenterY = _centerY;
            Viewport.CaptureMouse();
        }

        private void Viewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            bool wasDragging = _dragging;
            _dragging = false;
            Viewport.ReleaseMouseCapture();

            // A click is a press and release in the same place. Panning uses the same button, so
            // without this every pan that happens to end over an icon would open its popup.
            Point pos = e.GetPosition(Viewport);
            if (wasDragging &&
                Math.Abs(pos.X - _dragStartMouse.X) <= ClickSlopPx &&
                Math.Abs(pos.Y - _dragStartMouse.Y) <= ClickSlopPx)
            {
                HandleViewportClick(pos);
            }
        }

        /// <summary>How far the mouse may move between press and release and still count as a
        /// click rather than a pan.</summary>
        private const double ClickSlopPx = 3.0;

        private void HandleViewportClick(Point pos)
        {
            if (!_poiEnabled || _poiHitTargets.Count == 0) { HidePoiPopup(); return; }

            double kx, ky;
            CurrentCollisionToScreen(out kx, out ky);

            var targets = new List<MapRender.Poi.PoiHitTarget>(_poiHitTargets.Count);
            foreach (var r in _poiHitTargets)
                targets.Add(new MapRender.Poi.PoiHitTarget
                {
                    ScreenX = r.CollisionX + kx,
                    ScreenY = r.CollisionY + ky,
                    HalfSize = r.HalfSize,
                    Poi = r.Poi,
                    Icon = r.Icon,
                    Drawn = r.Drawn,
                });

            var hits = MapRender.Poi.PoiHitTester.HitTest(targets, pos.X, pos.Y, PoiClickSlopPx);
            // Logged every click: "nothing happened when I clicked" is otherwise impossible to
            // tell apart from "the hit test found nothing there".
            LogPerf(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "poi click at ({0:F0},{1:F0}): {2} hit(s) of {3} target(s), slop {4}",
                pos.X, pos.Y, hits.Count, targets.Count, PoiClickSlopPx));
            if (hits.Count == 0) { HidePoiPopup(); return; }
            ShowPoiPopup(pos, hits);
        }

        /// <summary>
        /// Reports what was clicked. Lists EVERY hit, not just the nearest, even though the
        /// desktop mouse could reasonably just take the top one - two icons nudged apart by a few
        /// pixels are a single target to a fingertip, and the phone host has to offer a choice
        /// there. Showing the same list here means that case is exercised on every desktop run
        /// instead of first appearing on the phone.
        /// </summary>
        private void ShowPoiPopup(Point at, List<MapRender.Poi.PoiHitTarget> hits)
        {
            var panel = new StackPanel();
            var separator = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF));

            for (int i = 0; i < hits.Count; i++)
            {
                if (i > 0)
                    panel.Children.Add(new Border
                    {
                        Height = 1,
                        Background = separator,
                        Margin = new Thickness(0, 5, 0, 5),
                    });

                var h = hits[i];
                var poi = h.Poi;

                // Icon on the left, text on the right - a two-column Grid rather than a
                // horizontal StackPanel so every name starts at the same x whatever its icon.
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var icon = new Image
                {
                    Source = h.Icon as ImageSource,
                    Width = PoiIconSizePx,
                    Height = PoiIconSizePx,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0),
                    // A POI the collision pass dropped is listed too, dimmed - it is reachable
                    // but not currently on the map, and conflating the two would be misleading.
                    Opacity = h.Drawn ? 1.0 : 0.45,
                };
                Grid.SetColumn(icon, 0);
                row.Children.Add(icon);

                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrEmpty(poi.Title) ? "(unnamed)" : poi.Title,
                    Foreground = Brushes.White,
                    FontSize = 12,
                    TextWrapping = TextWrapping.NoWrap,
                });
                text.Children.Add(new TextBlock
                {
                    Text = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0:F6}, {1:F6}   type {2}{3}", poi.Lat, poi.Lon, poi.TypeId,
                        h.Drawn ? "" : "   (hidden)"),
                    Foreground = Brushes.LightGray,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10,
                });
                Grid.SetColumn(text, 1);
                row.Children.Add(text);

                panel.Children.Add(row);
            }

            PoiPopupContent.Child = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x20, 0x20, 0x20)),
                BorderBrush = Brushes.Gray,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Child = panel,
            };
            PoiPopup.HorizontalOffset = at.X + 12;
            PoiPopup.VerticalOffset = at.Y + 12;
            PoiPopup.IsOpen = true;
        }

        private void HidePoiPopup()
        {
            if (PoiPopup != null) PoiPopup.IsOpen = false;
        }

        private void Viewport_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;

            Point pos = e.GetPosition(Viewport);
            double dx = pos.X - _dragStartMouse.X;
            double dy = pos.Y - _dragStartMouse.Y;

            // Mouse movement is a SCREEN-space delta, but the map center/tile positions are
            // MapCanvas-local (unrotated) coordinates - once the canvas is rotated, a raw
            // screen delta no longer corresponds 1:1 to "how the map should pan", which is
            // exactly what made a 180deg-rotated view drag backwards. RotateScreenToMap
            // converts it into the same local space MapRotateTransform is rotating away from.
            var (mapDx, mapDy) = RotateScreenToMap(dx, dy, _rotationDegrees);

            double mapSize = TileSize * Math.Pow(2, _zoom);
            _centerX = _dragStartCenterX - mapDx / mapSize;
            _centerY = _dragStartCenterY - mapDy / mapSize;

            UpdateTiles();
        }

        private void Viewport_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            ChangeZoom(e.Delta > 0 ? 1 : -1);
        }

        private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ChangeZoom(1);
        private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ChangeZoom(-1);

        private void ChangeZoom(int delta)
        {
            int newZoom = Clamp(_zoom + delta, MinZoom, MaxZoom);
            if (newZoom == _zoom) return;
            _zoom = newZoom;

            // _renderCache is deliberately NOT cleared here - it's what lets UpdateTiles
            // immediately synthesize an ancestor/descendant approximation for every
            // newly-visible tile below, instead of a blank/black screen while real renders
            // for the new zoom are still in flight.
            foreach (var img in _activeTiles.Values)
            {
                MapCanvas.Children.Remove(img);
                img.Source = null;
            }
            _activeTiles.Clear();
            _fallbackKeys.Clear();
            _pendingTiles.Clear();
            _activeLabels.Clear();

            UpdateTiles();
        }
    }
}
