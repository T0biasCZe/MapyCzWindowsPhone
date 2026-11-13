using System;
using System.Collections.Generic;
using Br4Decoder; // Fnv1a64 - see its own doc comment for the odd namespace
using Windows.ApplicationModel;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using MapRender.Label;
using MapRender.Perf;
using MapRender.Raster;
using MapRender.Text;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Labels
{
    /// <summary>
    /// Stage 3 - see PHONE-APP-PLAN.md's staging table ("Labels - point labels then curved").
    /// Both engines now: upright Point-kind labels (house numbers, place names) and
    /// line-following Line-kind labels (trail/road names).
    ///
    /// Point labels: one real XAML TextBlock per accepted label (plus HaloCopies offset copies
    /// for the halo) - unchanged since Stage 3's first cut. WinRT XAML on wpa81 has neither
    /// FormattedText nor GlyphRun->Geometry (confirmed in Phase P's S2 spike), so the desktop
    /// TestApp's vector-outline approach has no equivalent here; TextBlock is still the right
    /// primitive at this volume (a few hundred elements, not thousands).
    ///
    /// Curved labels: REAL glyph rasterization (PHONE-TEXT-RASTER-PLAN.md, DirectWrite via
    /// <see cref="DirectWriteGlyphRasterizer"/>) into one bitmap surface (<see cref="LabelSurface"/>),
    /// not XAML at all. This replaced an earlier "one TextBlock PER GLYPH, rotated via
    /// RenderTransform" design - measured on-device at ~4700 elements/800ms rebuilds and ~4fps
    /// panning purely from XAML's own compositing cost of that many live elements (see the
    /// subplan's "Why" section for the full numbers) - fundamentally the wrong primitive at this
    /// volume, not a tuning problem. Rasterization runs entirely off the UI thread
    /// (<see cref="LabelSurface.Rebuild"/>); the UI thread's only cost per curved rebuild is one
    /// pixel upload. Halo is still the classic N-offset-copies technique (AppendGlyphCommands),
    /// now cheap because each copy is a memory blit of a cached alpha mask, not a fresh XAML
    /// element with layout.
    ///
    /// Placement math shape (arc walking, reading-direction flip, max-char-angle-delta
    /// rejection, collision boxes) is UNCHANGED from the TextBlock-era design - BUT curved
    /// labels' per-character ADVANCE measurement (MeasureAdvanceForCurved/MeasureCharForCurved)
    /// now goes through the REAL rasterizer (_atlas.MeasureAdvance -> DirectWrite reading the
    /// actual bundled TTF), not a Segoe UI TextBlock. This was a real, reported bug when it
    /// still used the TextBlock-based measurement: the real dominant style face ("Liberation
    /// Sans Narrow Bold") is visibly narrower per character than Segoe UI, so arc positions
    /// computed from the wrong font's widths drifted out of sync with the glyphs actually being
    /// drawn - characters overlapping or gapped, worse the longer the string. Point labels are
    /// unaffected (still measured AND drawn with Segoe UI/TextBlock, self-consistent).
    ///
    /// Per-glyph mask placement also compensates for real font BEARING (LabelSurface.
    /// ComputeGlyphMaskCenter) rather than centering the rasterized mask's raw ink pixels at
    /// the arc-walked point - also a real reported bug (accented glyphs vertically offset from
    /// plain ones, narrow glyphs like "í"/"t" drifting relative to their true pen position).
    ///
    /// Simplifications vs. the desktop engine, deliberate and scoped to what this phone app
    /// actually has built so far, not oversights:
    /// - No map rotation (Stage 2 not built yet) - so none of RefreshLabelsCore's "pan-
    ///   invariant collision space" rotation math applies; positions are computed directly in
    ///   live screen space, same as this module's existing point-label code already did.
    /// - No POI/markers (Stage 4 not built yet) - so no marker obstacles and no
    ///   SlideClearOfMarkers avoidance step; a route's name has nothing to dodge yet.
    /// - No real per-glyph font metrics feeding PLACEMENT - a curved glyph's collision box
    ///   height is still measured once per label (a representative 2-character TextBlock probe),
    ///   not derived from the rasterizer's own font metrics - see the placement-math note above.
    ///
    /// Gets its data from RendererModule via IModuleBus (ActiveTileLabels), not by re-invoking
    /// TileRenderer itself - see that message's doc comment for why.
    /// </summary>
    public sealed class LabelModule : IMapModule, IMapOverlay
    {
        /// <summary>N offset copies behind the real glyph, evenly spaced around a circle -
        /// approximates a stroke outline without needing per-glyph outline geometry, same
        /// technique LabelCandidate.HaloFill's doc comment names as the fallback for an engine
        /// with no BuildGeometry equivalent. Every copy is its own TextBlock (see the class doc
        /// comment - this is the direct multiplier behind the reported "elems" counts in the
        /// perf log, e.g. 679 curved instances at ~8 chars each times HaloCopies+1 approaches
        /// 50000 potential TextBlocks before collision culls most of them). Halved from an
        /// initial 8 to 4 - visibly rougher halo edges on close inspection, real cost cut in
        /// half; worth trying lower still (or dropping the halo for curved text specifically,
        /// since a route name's instance count is what actually explodes this number) if the
        /// chunked-draw wall-clock in the perf log is still too high after BeginIncrementalDraw.</summary>
        private const int HaloCopies = 4;

        /// <summary>Ported from MainWindow.xaml.cs's AnchorZoomOffset - part of the real
        /// engine's repeat-anchor step formula (see RepeatStepPixels), not a made-up constant.</summary>
        private const int AnchorZoomOffset = 2;

        public string Id => "Labels";
        public MapLayerBand Band => MapLayerBand.PointLabels;

        private Canvas _canvas;
        private IModuleContext _context;
        private readonly CollisionIndex _collisionIndex = new CollisionIndex();

        /// <summary>Real glyph rasterization for curved labels - see PHONE-TEXT-RASTER-PLAN.md.
        /// _atlas lives for the whole module lifetime (not per-rebuild), so a repeat road/trail
        /// name - very common, the same street crosses many tiles - hits the cache instead of
        /// re-rasterizing on every rebuild that reuses it. _rasterizer's only job is filling
        /// atlas misses; nothing else touches it directly.</summary>
        private DirectWriteGlyphRasterizer _rasterizer;

        // Shared for the whole app session, never disposed - same reasoning, and same crash, as
        // RendererModule's static _gpuHost (see the long comment on that field). This one owns a
        // DirectWrite Factory plus a FontFace per bundled file; a new LabelModule was built on
        // every MapPage navigation and the old rasterizer was never disposed, so its SharpDX
        // wrappers were left to per-object finalizers - releasing the Factory before the
        // FontFaces created from it, which is an access violation waiting to happen on the way
        // into Settings.
        //
        // The log callback is re-pointed on each Initialize rather than captured once, so
        // substitution messages keep reaching the CURRENT page's logger instead of one belonging
        // to a navigation that is long gone.
        private static DirectWriteGlyphRasterizer _sharedRasterizer;
        private static Action<string> _sharedRasterizerLog;
        private static readonly object _sharedRasterizerLock = new object();

        private static DirectWriteGlyphRasterizer GetOrCreateRasterizer(string fontsRoot, Action<string> log)
        {
            lock (_sharedRasterizerLock)
            {
                _sharedRasterizerLog = log;
                if (_sharedRasterizer == null)
                    _sharedRasterizer = new DirectWriteGlyphRasterizer(fontsRoot, msg =>
                    {
                        var current = _sharedRasterizerLog;
                        if (current != null) current(msg);
                    });
                return _sharedRasterizer;
            }
        }
        private GlyphAtlas _atlas;

        /// <summary>The one bitmap surface curved labels draw into - see LabelSurface's own doc
        /// comment. Its Visual is added to _canvas once (CreateLayerVisual) and stays the
        /// bottom-most child forever; only its Source (and RenderTransform, see
        /// RepositionOverlaysNow) change on rebuild.</summary>
        private LabelSurface _labelSurface;

        /// <summary>Point labels' own sub-canvas - a SEPARATE child of _canvas from
        /// _labelSurface.Visual, each repositioned INDEPENDENTLY via its own RenderTransform.
        /// See RepositionOverlaysNow's doc comment for why one shared canvas-wide transform (the
        /// original design) isn't correct once the two engines can finish a rebuild at
        /// different times.</summary>
        private Canvas _pointLabelsCanvas;

        /// <summary>Persistent RenderTransform pieces for _pointLabelsCanvas/_labelSurface.Visual
        /// respectively - created ONCE (CreateLayerVisual) and mutated in place every
        /// RepositionOverlaysNow call, the same "zero per-frame allocation" discipline
        /// RendererModule's own _canvasTransform/_canvasRotateTransform already use (see their
        /// doc comments). RepositionOverlaysNow originally allocated a fresh TransformGroup +
        /// RotateTransform + TranslateTransform on EVERY call when the Stage 6 rigid-rotate term
        /// was added - invisible when driven by the low-frequency debug buttons (a human can
        /// only click so fast) but a real, reported per-frame cost once driven by an actual
        /// continuous two-finger touch gesture (much higher event rate, two simultaneous touch
        /// points) - the map's own tile canvas has no equivalent lag because it was already
        /// allocation-free; this brings the label overlays' cheap per-frame path up to the same
        /// standard.</summary>
        private RotateTransform _pointRotateTransform;
        private TranslateTransform _pointTranslateTransform;
        private RotateTransform _surfaceRotateTransform;
        private TranslateTransform _surfaceTranslateTransform;

        /// <summary>The (startX,startY) origin the content CURRENTLY shown in _pointLabelsCanvas
        /// was actually built for - distinct from _builtStartX/_builtStartY, which is the
        /// origin of whichever rebuild is most recently TARGETED (may still be in flight). See
        /// RepositionOverlaysNow.</summary>
        private double _pointDisplayedStartX, _pointDisplayedStartY;

        /// <summary>Rotation the point-label canvas's CURRENTLY DISPLAYED content was built
        /// for - see RepositionOverlaysNow's doc comment (the rigid-body-rotate-the-stale-
        /// content term). Tracked separately from LabelSurface's own equivalent and from the
        /// single shared _builtRotationDegrees (which reflects the LATEST Rebuild() call, not
        /// necessarily what THIS overlay's own async completion has actually landed yet - same
        /// reason DisplayedWorldOriginX/Y and _pointDisplayedStartX/Y are already tracked
        /// per-overlay instead of sharing _builtStartX/Y).</summary>
        private double _pointDisplayedRotationDegrees;
        private bool _pointHasContent;

        /// <summary>Set right before each BeginIncrementalDraw call, read back by ContinueDraw's
        /// completion step once the off-tree swap actually happens - carries a rebuild's own
        /// origin across the (possibly multi-tick) chunked draw without needing a generation
        /// counter, since only one draw sequence is ever in flight (a new rebuild replaces the
        /// queue outright - see BeginIncrementalDraw's own doc comment).</summary>
        private double _pendingDrawStartX, _pendingDrawStartY;
        private double _pendingDrawRotationDegrees;

        /// <summary>Measured-size cache for whole (wrapped) point-label strings, keyed by
        /// (text, size, face) - the desktop TestApp's real measured cost turned out to be
        /// re-running text shaping, not draw calls (MainWindow.xaml.cs:2520); this is the same
        /// fix, off-tree TextBlock.Measure instead of FormattedText construction.</summary>
        private readonly Dictionary<string, Size> _measureCache = new Dictionary<string, Size>();

        /// <summary>Single-character advance widths (Segoe UI, via MakeTextBlock), keyed by
        /// "face|size|char" - used by point-label word-wrapping (WrapText), curved labels'
        /// collision-box-height probe (MeasureLineHeight), and as MeasureCharForCurved's
        /// fallback for a glyph the real rasterizer can't resolve. NOT used for curved labels'
        /// own arc-walk advance any more - see _curvedCharWidthCache below.</summary>
        private readonly Dictionary<string, double> _charWidthCache = new Dictionary<string, double>();

        /// <summary>One representative-glyph-height measurement per (face, size) - curved
        /// labels' collision-box half-height, since there's no real per-glyph font metric
        /// available without outline geometry (see the class doc comment).</summary>
        private readonly Dictionary<string, double> _lineHeightCache = new Dictionary<string, double>();

        /// <summary>Curved-label-only counterparts of _charWidthCache, sourced
        /// from the REAL rasterizer (_atlas.MeasureAdvance) instead of a Segoe-UI TextBlock -
        /// see MeasureCharForCurved/MeasureAdvanceForCurved's doc comment for why curved labels
        /// need their own measurement path. Point labels keep using the TextBlock-based caches
        /// above unchanged (self-consistent with how they're actually drawn).</summary>
        private readonly Dictionary<string, double> _curvedCharWidthCache = new Dictionary<string, double>();
        private readonly Dictionary<string, double> _curvedPairAdvanceCache = new Dictionary<string, double>();

        /// <summary>Debounces the real rebuild - see RefreshLabels' doc comment. 150ms matches
        /// the desktop TestApp's own debounce interval for the same problem (RENDERER-PLAN.md's
        /// Phase 6c perf section).</summary>
        private const long QuietDebounceMs = 150;

        /// <summary>Fix #1 from PHONE-LABEL-PERF-PLAN.md, v2. A first version of this fix used
        /// a flat 750ms MINIMUM INTERVAL between rebuilds regardless of tile-loading state -
        /// measured on a real device to save almost nothing (~39 rebuilds vs. a ~40 baseline,
        /// same total Arbitrate+Collect time). The reason: natural tile-completion spacing
        /// during a bulk load (only MaxConcurrentRenders=2, ~1-2s/tile) was already close to
        /// or above 750ms most of the time, so the floor rarely engaged - and even when it did,
        /// rebuilding less often just meant each remaining rebuild hit a LARGER accumulated
        /// candidate set (it keeps growing for the whole load), so total work stayed roughly
        /// conserved. Frequency alone can't win against a cost model where every rebuild
        /// re-arbitrates the ENTIRE candidate set from scratch.
        ///
        /// v2 instead defers the real rebuild until RendererModule reports its tile queue has
        /// gone IDLE for the current view (ActiveTileLabels.TilesInFlight == false) - so each
        /// label candidate gets arbitrated ONCE against its final position in the candidate
        /// set, not re-arbitrated ~10-20 times on average as that set grows from a handful of
        /// tiles to the full overscanned view. SafetyValveIntervalMs is the fallback for a
        /// long load: rather than showing zero labels for the whole thing, still force an
        /// interim rebuild if the queue has been continuously busy this long since the last
        /// one - rare (a handful of times for a ~55s load), not the common case.</summary>
        private const long SafetyValveIntervalMs = 5000;

        /// <summary>Environment.TickCount at the start of the most recent real Rebuild() call -
        /// see MinRebuildIntervalMs. int, not long: Environment.TickCount is itself an int that
        /// wraps every ~24.9 days; unchecked subtraction in NextRebuildDelayMs handles that
        /// wraparound correctly (two's-complement arithmetic), same idiom as everywhere else in
        /// .NET that diffs two TickCount samples.</summary>
        private int _lastRebuildTickCount;
        private bool _hasRebuiltOnce;

        private DispatcherTimer _rebuildTimer;
        private ActiveTileLabels _latestMessage;
        private bool _hasBuilt;
        private double _builtStartX, _builtStartY;
        private int _builtZoom = int.MinValue;

        /// <summary>Rotation the currently-built content was laid out for - see
        /// br4-research/PHONE-ROTATION-PLAN.md Design §5. RefreshLabels' pure-pan translate
        /// shortcut is only exact at a FIXED rotation (a translate can't represent a rotation
        /// change, same reason _builtZoom already forces a real rebuild on a zoom change), so a
        /// rotation change forces a real Rebuild() too rather than taking that shortcut.</summary>
        private double _builtRotationDegrees;

        /// <summary>Identity of the candidate set the current on-screen labels were built
        /// from - see RefreshLabels for why this exists and what it saves. Deliberately hashes
        /// only the TILE KEYS (plus zoom), not label contents: a tile's labels are fixed at
        /// decode time and cached (RendererModule's _labelCache), so the same key always means
        /// the same labels, and hashing 30 short strings is far cheaper than walking ~600
        /// candidates. Tile positions are NOT part of the hash on purpose - a moved tile is
        /// exactly the case the translate transform already handles exactly.</summary>
        private ulong _builtSignature;

        /// <summary>ANTI-FLICKER #2/#3, ported from MainWindow.xaml.cs's RefreshLabelsCore (see
        /// WASM-LABEL-PIPELINE.md §11) - the piece _builtSignature/ComputeSignature does NOT
        /// cover. _builtSignature only gates whether RefreshLabels bothers calling Rebuild() at
        /// all (hashes tile KEYS only, cheap, checked on every pan tick); this pair governs what
        /// Rebuild() does once it's actually running, and is the fix for a DIFFERENT problem:
        /// tile-set churn is constant while panning (new tiles stream in at the overscan edge
        /// well before the user stops), so Rebuild() runs far more often than "the view stopped
        /// moving" would suggest, and each run independently re-arbitrated collision from
        /// scratch in LIVE screen space - a borderline candidate's SAT result, or which of two
        /// same-priority candidates wins a tie, could come out differently between two
        /// consecutive rebuilds even though nothing meaningfully changed, which reads as curved
        /// labels visibly jumping/swapping while panning. _prevConfigHash lets a rebuild whose
        /// candidate set is BYTE-IDENTICAL to the last one (by identity+StaticOrder, not tile
        /// keys) skip arbitration entirely and reuse the exact same accepted set; when the set
        /// does differ, _prevAcceptedIds gives already-displayed candidates priority (incumbency)
        /// so a label already on screen isn't evicted just because a newly-loaded tile
        /// contributed a nominally-higher-priority neighbour. See RunArbitration.</summary>
        private ulong _prevConfigHash;
        private HashSet<ulong> _prevAcceptedIds;
        private bool _hasPrevAccepted;

        /// <summary>Order-independent fold of every candidate's (Id, StaticOrder) plus zoom and
        /// count - see _prevConfigHash's doc comment. Deliberately NOT the same hash as
        /// ComputeSignature (that one only needs to answer "might the tile set have changed
        /// enough to bother rebuilding", this one needs to answer "is the FULL candidate set,
        /// including every computed position/priority, identical to last time").</summary>
        private static ulong ComputeConfigHash(List<Pending> pending, int zoom)
        {
            ulong h = Fnv1a64.Hash("labelconfig-v1");
            h = Fnv1a64.Mix(h, unchecked((ulong)zoom));
            h = Fnv1a64.Mix(h, unchecked((ulong)pending.Count));
            ulong fold = 0;
            foreach (var p in pending)
                fold ^= Fnv1a64.Mix(p.Id, p.Collidable.StaticOrder);
            return Fnv1a64.Mix(h, fold);
        }

        private static ulong ComputeSignature(ActiveTileLabels message, int zoom)
        {
            // Order-independent fold (XOR of per-key hashes) - message.Tiles is a Dictionary,
            // whose enumeration order isn't stable as tiles load/evict, and an order-sensitive
            // hash would report "changed" on a reordering that changed nothing. Same class of
            // enumeration-order trap as the label tie-break bug documented in Rebuild's sort
            // comment.
            ulong h = Fnv1a64.Hash("labels-v1");
            h = Fnv1a64.Mix(h, unchecked((ulong)zoom));
            ulong keyFold = 0;
            foreach (var key in message.Tiles.Keys)
                keyFold ^= Fnv1a64.Hash(key);
            return Fnv1a64.Mix(h, keyFold);
        }

        public object CreateLayerVisual()
        {
            _labelSurface = new LabelSurface();

            _pointLabelsCanvas = new Canvas
            {
                IsHitTestVisible = false,

                // Rasterize point labels to a single cached surface, so panning composites ONE
                // texture instead of walking hundreds of TextBlocks (each with its own brush)
                // every frame. Scoped to point labels only now - curved labels live in
                // _labelSurface.Visual, a plain Image with its own independent RenderTransform,
                // which needs no BitmapCache of its own (translating one Image is already cheap).
                //
                // This addresses a specific measured symptom, from BEFORE curved labels moved
                // to LabelSurface (see the class doc comment): panning over already-rendered
                // area ran at ~4fps even though the perf log stayed silent - i.e. OnViewChanged
                // was under its 8ms log threshold and no rebuild/render was happening at all.
                // Fast app code plus a slow frame rate means the cost is in XAML's own per-frame
                // compositing of the visual tree, not in anything this module computes, and the
                // tree at that point held ~4700 elements (mostly per-glyph curved-label
                // TextBlocks, now gone). A translate of a bitmap-cached layer is a texture blit;
                // a translate of thousands of live elements is not.
                //
                // Safe here specifically because this layer is STATIC between rebuilds - it is
                // only ever translated (see RepositionOverlaysNow), never re-laid-out per frame,
                // which is exactly the access pattern BitmapCache is for. Content changes (a
                // real rebuild) re-rasterize once, and the off-tree buffer swap in ContinueDraw
                // means that happens a single time per rebuild rather than per chunk.
                CacheMode = new BitmapCache(),
            };

            // Two independent children, NOT one shared-transform container - see
            // RepositionOverlaysNow's doc comment for why. _labelSurface.Visual first (bottom),
            // so curved labels' bitmap sits under point labels' TextBlocks, the correct z-order.
            _canvas = new Canvas { IsHitTestVisible = false };
            _canvas.Children.Add(_labelSurface.Visual);
            _canvas.Children.Add(_pointLabelsCanvas);

            // Persistent transform objects - see their own doc comment. Built and assigned ONCE
            // here; RepositionOverlaysNow only ever mutates their properties afterward.
            _pointRotateTransform = new RotateTransform();
            _pointTranslateTransform = new TranslateTransform();
            var pointGroup = new TransformGroup();
            pointGroup.Children.Add(_pointRotateTransform);
            pointGroup.Children.Add(_pointTranslateTransform);
            _pointLabelsCanvas.RenderTransform = pointGroup;

            _surfaceRotateTransform = new RotateTransform();
            _surfaceTranslateTransform = new TranslateTransform();
            var surfaceGroup = new TransformGroup();
            surfaceGroup.Children.Add(_surfaceRotateTransform);
            surfaceGroup.Children.Add(_surfaceTranslateTransform);
            _labelSurface.Visual.RenderTransform = surfaceGroup;

            return _canvas;
        }

        public void Initialize(IModuleContext context)
        {
            _context = context;
            _rebuildTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(QuietDebounceMs) };
            _rebuildTimer.Tick += (s, e) =>
            {
                _rebuildTimer.Stop();
                if (_latestMessage != null) Rebuild(_latestMessage);
            };
            context.Bus.Subscribe<ActiveTileLabels>(RefreshLabels);

            // Same construct-directly-in-Initialize pattern RendererModule already uses for
            // RTTileStore/RTImageDecoder - a module owning its platform-specific dependencies
            // rather than having them injected, per PHONE-APP-PLAN.md's module contract.
            string fontsRoot = Package.Current.InstalledLocation.Path + "\\Assets\\Fonts\\";
            _rasterizer = GetOrCreateRasterizer(fontsRoot, msg => context.Log.Info(Id, msg));

            // PHONE-LABEL-THREADING-PLAN.md's Stage 1 - must happen HERE, synchronously, on
            // the UI thread, before either LabelSurface.Rebuild's background rasterization pass
            // or a real Rebuild()'s UI-thread MeasureAdvance calls can run and race each other
            // inside DirectWriteGlyphRasterizer.ResolveFace - see PreloadFaces' own doc comment.
            _rasterizer.PreloadFaces();

            _atlas = new GlyphAtlas(_rasterizer);
        }

        /// <summary>Decoupled from RendererModule's ActiveTileLabels message - see
        /// RendererModule's own OnViewChangedFast doc comment. That message (and the real
        /// rebuild decision RefreshLabels makes from it) is now debounced/deferred while
        /// panning, but the cheap translate-only reposition below has no reason to wait on
        /// that: it's O(1), and ModuleHost already calls this on every single view change
        /// independent of anything RendererModule does. Previously this method did nothing at
        /// all, relying entirely on RefreshLabels (itself only invoked via that message) to
        /// call RepositionOverlaysNow - which meant, before this change, that debouncing
        /// RendererModule's message would ALSO have throttled label repositioning down to the
        /// same reduced rate, even though nothing about RepositionOverlaysNow is expensive
        /// enough to need that. Each module now handles its own cheap per-frame work directly
        /// from the view-state callback it already receives, matching RendererModule's own
        /// RepositionCanvas/OnViewChangedCore split.</summary>
        public void OnViewChanged(MapViewState view)
        {
            RepositionOverlaysNow();
        }

        /// <summary>Real rebuild is debounced, not run on every single ActiveTileLabels publish
        /// - which fires on every ManipulationDelta while actively panning. The first cut of
        /// this module rebuilt every glyph's TextBlock (base fill + up to HaloCopies halo
        /// copies EACH) synchronously on every one of those events, which is real, reported
        /// slowness, not a perception issue: dozens of curved-label instances at HaloCopies=8
        /// is hundreds of fresh TextBlock constructions plus layout passes per pan frame. The
        /// desktop TestApp hit the exact same problem and fixed it the same way (see
        /// MainWindow.xaml.cs's RepositionLabelOverlayForPan comment, "a real, immediately-
        /// reported regression from debouncing the real rebuild"): while panning, just
        /// translate the whole already-built overlay by how far the view has moved since the
        /// last real build (correct for a pure pan, at the same zoom); only run the expensive
        /// collision+draw pass once the view has been still for _rebuildTimer's interval.</summary>
        private void RefreshLabels(ActiveTileLabels message)
        {
            _latestMessage = message;

            MapViewState view = _context.View.Current;
            if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;

            // PHONE-TILE-SCALE-PLAN.md Design §2 - RendererModule's own tile grid now positions
            // against TileSize*view.TileRenderScale, not bare TileSize; this has to match
            // exactly or a label's tile-relative (X,Y) offset (see TileRenderer's Label-
            // Candidate.X/Y, already scaled at the source) would land on the wrong screen
            // position relative to its own tile.
            double mapSize = MapViewTransform.TileSize * (view.TileRenderScale > 0 ? view.TileRenderScale : 1.0) * Math.Pow(2, view.Zoom);
            double startX = Math.Round(view.CenterX * mapSize - view.ViewportWidth / 2);
            double startY = Math.Round(view.CenterY * mapSize - view.ViewportHeight / 2);

            if (_hasBuilt && view.Zoom == _builtZoom && view.RotationDegrees == _builtRotationDegrees)
            {
                // Pure pan since the last real build - cheap translate keeps the overlay
                // tracking the map instead of leaving it frozen for the whole gesture. NOT
                // valid across a zoom change (a translate cannot represent rescaling), which
                // is why zoom is checked above rather than translating unconditionally.
                //
                // Worth being precise about what this transform is: at a FIXED rotation (the
                // check above forces a real rebuild the instant RotationDegrees changes, exactly
                // like the existing zoom check - see _builtRotationDegrees' doc comment), it is
                // EXACT, not an approximation. Every label's
                // screen position is (tileX * TileSize - startX + label.X), i.e. linear in
                // startX/startY with slope -1, so translating by (displayedOrigin - startX)
                // reproduces the exact position a full rebuild would compute. Collision
                // outcomes are unaffected too, since a uniform translation preserves all
                // relative geometry (and CollisionIndex.Reset's viewport args are unused).
                RepositionOverlaysNow();

                // ...which means: if the candidate set itself is unchanged, a rebuild would be
                // pure waste - it would recompute an identical result and then redraw thousands
                // of TextBlocks to put every label back exactly where the translate already put
                // it. That was the reported "shift the screen a little and it redraws": the
                // overscan margin was working (the perf log showed 591cand/307frag/57chain/
                // 996inst IDENTICAL across consecutive rebuilds), but the debounce timer fired
                // a full rebuild regardless, because "the view moved" was being treated as
                // "the labels need rebuilding". Those are different questions - ask the right
                // one, and small pans inside the overscan margin now cost nothing at all.
                // Bounded by how far the drawn content actually extends: labels were only built
                // out to DrawMarginFraction beyond the viewport (see IntersectsViewport), so
                // panning further than that would slide genuinely-undrawn blank space into
                // view. Within it, the already-drawn overlay covers the screen exactly.
                double panned = Math.Max(Math.Abs(_builtStartX - startX), Math.Abs(_builtStartY - startY));
                double panBudget = Math.Min(view.ViewportWidth, view.ViewportHeight) * DrawMarginFraction;

                ulong signature = ComputeSignature(message, view.Zoom);
                if (signature == _builtSignature && panned <= panBudget)
                {
                    _rebuildTimer.Stop();
                    return;
                }

                // A real rebuild is needed - but see NextRebuildDelayMs/SafetyValveIntervalMs's
                // doc comment: while tiles are still streaming in for this view, defer the
                // expensive rebuild rather than repeating it on every one of these publishes
                // (with an ever-growing candidate set each time). Recomputing the delay on
                // every restart here (rather than only once) is deliberate - each restart still
                // converges on firing at the SAME safety-valve-relative instant while tiles
                // remain in flight, since the delay shrinks by exactly the elapsed time between
                // restarts; once tiles settle (TilesInFlight false) it collapses back to the
                // plain 150ms quiet-debounce.
                _rebuildTimer.Stop();
                _rebuildTimer.Interval = TimeSpan.FromMilliseconds(NextRebuildDelayMs(message.TilesInFlight));
                _rebuildTimer.Start();
                return;
            }

            // First build ever, or zoom changed - the translate approximation doesn't apply
            // (nothing built yet, or it would be showing content at the wrong scale/position).
            // Rebuild immediately rather than showing nothing, or the wrong thing, until the
            // debounce timer happens to fire.
            _rebuildTimer.Stop();
            Rebuild(message);
        }

        /// <summary>How long the debounce timer should wait before its next tick actually calls
        /// Rebuild() - see SafetyValveIntervalMs's doc comment (PHONE-LABEL-PERF-PLAN.md fix
        /// #1, v2). If tiles have settled (tilesInFlight false) this is just the flat
        /// quiet-debounce (150ms) - nothing more is expected to change soon, so rebuild
        /// promptly. While tiles are still streaming in, this instead returns whichever is
        /// LONGER: the quiet-debounce, or however much more time is needed to reach
        /// SafetyValveIntervalMs since the last real Rebuild() - i.e. defer until the queue
        /// goes idle, with a periodic forced rebuild as a fallback so a long load doesn't stay
        /// completely unlabeled the whole time.
        ///
        /// Called fresh on every RefreshLabels restart of the timer (not just once), which is
        /// what makes the safety valve actually hold under continuous republishing: each
        /// restart recomputes "elapsed since last rebuild" from scratch, so the returned delay
        /// shrinks by exactly the time that passed since the previous restart, and the timer
        /// keeps converging on firing at the same fixed instant (SafetyValveIntervalMs after
        /// the last rebuild) no matter how many times it gets restarted in between - rather
        /// than pushing that instant further out the way a plain debounce restart would.</summary>
        private double NextRebuildDelayMs(bool tilesInFlight)
        {
            if (!tilesInFlight || !_hasRebuiltOnce) return QuietDebounceMs;
            long elapsed = unchecked(Environment.TickCount - _lastRebuildTickCount);
            long remaining = SafetyValveIntervalMs - elapsed;
            return Math.Max(QuietDebounceMs, remaining);
        }

        /// <summary>Repositions the point-label canvas and the curved-label bitmap
        /// INDEPENDENTLY, each via its own RenderTransform computed fresh from the CURRENT view
        /// against whatever origin its own currently-displayed content was actually built for -
        /// the same "recompute live, don't trust a value captured earlier" fix
        /// RendererModule.DisplayTile already uses for tiles (see its own doc comment).
        ///
        /// Why two independent transforms instead of one shared canvas-wide transform (the
        /// original design, before curved labels moved off the UI thread): point labels and
        /// curved labels now finish a rebuild at DIFFERENT times - point labels: a handful of
        /// DispatcherTimer ticks on the UI thread; curved labels: an async background
        /// rasterization pass that can take much longer (see PHONE-TEXT-RASTER-PLAN.md's
        /// Stage 3). A single shared transform, reset to null the instant Rebuild() started
        /// (baking BOTH engines' positions "against the NEW rebuild's origin" immediately), was
        /// wrong for whichever engine's content hadn't actually been replaced yet: the OLD
        /// content, still sitting at Left/Top values relative to the OLD origin, would suddenly
        /// display with no compensating offset the instant that shared transform reset - a real,
        /// guaranteed jump on every single rebuild, whose visible size grows with how much
        /// panning happened while replacement content was still in flight. Reported as "text is
        /// jumping around when panning" once curved labels' background rasterization made that
        /// window long enough to actually see.
        ///
        /// Called after every pure-pan RefreshLabels tick, and once each engine's own new content
        /// actually lands (ContinueDraw's off-tree swap; LabelSurface.Rebuild's onComplete) - in
        /// the latter two cases specifically so a rebuild that finishes DURING further panning
        /// snaps its new content to the CURRENT view immediately, not to whatever view existed
        /// when the rebuild started.</summary>
        private void RepositionOverlaysNow()
        {
            MapViewState view = _context.View.Current;
            if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;

            // PHONE-TILE-SCALE-PLAN.md Design §2 - RendererModule's own tile grid now positions
            // against TileSize*view.TileRenderScale, not bare TileSize; this has to match
            // exactly or a label's tile-relative (X,Y) offset (see TileRenderer's Label-
            // Candidate.X/Y, already scaled at the source) would land on the wrong screen
            // position relative to its own tile.
            double mapSize = MapViewTransform.TileSize * (view.TileRenderScale > 0 ? view.TileRenderScale : 1.0) * Math.Pow(2, view.Zoom);
            double startX = Math.Round(view.CenterX * mapSize - view.ViewportWidth / 2);
            double startY = Math.Round(view.CenterY * mapSize - view.ViewportHeight / 2);

            // Both overlays' own content (TextBlock Left/Top; the LabelSurface bitmap's pixels)
            // was already laid out in ROTATED screen space at build time (BuildPointPending/
            // BuildCurvedInstance both apply RotateAroundViewportCenter - see Design §5) - a
            // PLAIN unrotated delta here (the pre-rotation formula) would silently un-rotate that
            // baked-in rotation with every pan tick, which is exactly the "text drifts the wrong
            // way while rotated and panning" bug this replaced.
            //
            // RotateAroundViewportCenter(P, θ) = C + R(θ)(P - C) - affine, not just linear - so
            // for a pure pan (θ fixed, only startX/Y changing) the correct update is NOT simply
            // re-deriving screen position from a naive translated Δ: substituting P' = P - Δ
            // (Δ = how far the map-space origin moved since build) gives
            // RotateAroundViewportCenter(P - Δ, θ) = RotateAroundViewportCenter(P, θ) - R(θ)Δ.
            // I.e. the correct incremental translate on top of already-rotated baked content is
            // "-R(θ)·Δ", the pan delta ROTATED BY the CURRENT (not the built) rotation, not Δ
            // itself. At θ=0 this reduces to -Δ = the exact pre-rotation formula
            // (RotateAroundViewportCenter is a no-op there).
            //
            // ON TOP of that (new below): if ROTATION ITSELF also changed since this content was
            // built (_pointDisplayedRotationDegrees/_labelSurface.DisplayedRotationDegrees !=
            // view.RotationDegrees - normal for the whole window between a rotate gesture/button
            // press and the debounced rebuild landing), the pan-delta formula above is not
            // enough by itself: it was derived assuming a FIXED θ. The stale content also needs
            // to visibly ROTATE, as a rigid body, to keep following the (already-rotating) tile
            // canvas - this is the "rotate with the map, snap upright after" approximation
            // (br4-research/PHONE-ROTATION-PLAN.md's Design decision #2). Re-deriving
            // screenTrue(now) from screenBuilt (both expressed via RotateAroundViewportCenter,
            // pivoting on the SAME viewport center VC in both cases - substitute and simplify)
            // gives: screenTrue = VC + R(Δθ)·(screenBuilt - VC) - R(θ_now)·Δstart, where
            // Δθ = θ_now - θ_built. I.e. rotate the OLD content by Δθ AROUND THE VIEWPORT
            // CENTER, THEN apply the SAME pan-delta translate as before. At Δθ=0 (rotation
            // unchanged since build - the common case) this is exactly the formula above.
            double viewCenterX = view.ViewportWidth / 2.0;
            double viewCenterY = view.ViewportHeight / 2.0;
            double rotatedDeltaX, rotatedDeltaY;

            if (_pointHasContent)
            {
                RotateVector(startX - _pointDisplayedStartX, startY - _pointDisplayedStartY, view.RotationDegrees, out rotatedDeltaX, out rotatedDeltaY);
                _pointRotateTransform.Angle = view.RotationDegrees - _pointDisplayedRotationDegrees;
                _pointRotateTransform.CenterX = viewCenterX;
                _pointRotateTransform.CenterY = viewCenterY;
                _pointTranslateTransform.X = -rotatedDeltaX;
                _pointTranslateTransform.Y = -rotatedDeltaY;
            }

            if (_labelSurface.HasContent)
            {
                // NOT the same shape as the point-label branch above - see
                // LabelSurface.DisplayedBufferOriginX/Y's doc comment for why. The bitmap's
                // pixel content already has DrawMargin baked in as a CONSTANT (unrotated-AT-
                // BUILD-TIME) shift from screen space; only the ACTUAL PAN DELTA since build
                // (recovered here by backing that constant out of DisplayedWorldOriginX/Y first)
                // gets rotated by θ_now. Rotating the raw DisplayedWorldOriginX/Y difference
                // directly (as the point-label branch does, correctly, since it has no such
                // margin) was a real, shipped bug - see DisplayedBufferOriginX/Y's doc comment.
                //
                // The DrawMargin constant itself, however, DOES need rotating by Δθ (not θ_now)
                // once the rigid-body-rotate term above is folded in - it's part of the same
                // rigid content the RotateTransform below is turning, so it has to turn with it
                // (re-deriving via the SAME screenTrue substitution as above, but starting from
                // the RAW zero-transform pixel position - which differs from screenBuilt by
                // exactly this margin - shows the margin's own contribution to the translate is
                // "-R(Δθ)·margin", not "-margin" once Δθ != 0).
                double marginX = -_labelSurface.DisplayedBufferOriginX;
                double marginY = -_labelSurface.DisplayedBufferOriginY;
                double deltaThetaLs = view.RotationDegrees - _labelSurface.DisplayedRotationDegrees;
                double rotatedMarginX, rotatedMarginY;
                RotateVector(marginX, marginY, deltaThetaLs, out rotatedMarginX, out rotatedMarginY);

                double deltaX = startX - _labelSurface.DisplayedWorldOriginX + _labelSurface.DisplayedBufferOriginX;
                double deltaY = startY - _labelSurface.DisplayedWorldOriginY + _labelSurface.DisplayedBufferOriginY;
                RotateVector(deltaX, deltaY, view.RotationDegrees, out rotatedDeltaX, out rotatedDeltaY);

                _surfaceRotateTransform.Angle = deltaThetaLs;
                _surfaceRotateTransform.CenterX = viewCenterX;
                _surfaceRotateTransform.CenterY = viewCenterY;
                _surfaceTranslateTransform.X = -rotatedMarginX - rotatedDeltaX;
                _surfaceTranslateTransform.Y = -rotatedMarginY - rotatedDeltaY;
            }
        }

        /// <summary>Pure rotation of a VECTOR (no center-of-rotation term) - same rotation
        /// matrix/sign convention as RotateAroundViewportCenter (positive degrees = clockwise on
        /// screen, matching XAML's RotateTransform), factored out separately because rotating a
        /// delta is a plain linear map while rotating a POINT around the viewport center is
        /// affine (offset by a constant) - conflating the two was almost a bug in
        /// RepositionOverlaysNow above.</summary>
        private static void RotateVector(double dx, double dy, double rotationDegrees, out double rotatedX, out double rotatedY)
        {
            if (rotationDegrees == 0)
            {
                rotatedX = dx;
                rotatedY = dy;
                return;
            }

            double theta = rotationDegrees * Math.PI / 180.0;
            double cos = Math.Cos(theta), sin = Math.Sin(theta);
            rotatedX = dx * cos - dy * sin;
            rotatedY = dx * sin + dy * cos;
        }

        /// <summary>Carries state from PrepareOnUi to ResolveCore - see the class doc comment's
        /// PHONE-LABEL-THREADING-PLAN.md reference. Everything in here is either immutable
        /// input data or the outcome of UI-thread-bound work (XAML TextBlock measurement)
        /// that ResolveCore consumes but never repeats.</summary>
        private sealed class RebuildInput
        {
            public ActiveTileLabels Message;
            public int Zoom;
            public double ViewportWidth, ViewportHeight;
            public double StartX, StartY;
            public double RotationDegrees;
            public ulong Signature;

            /// <summary>Point-kind Pending objects only when this leaves PrepareOnUi - ResolveCore
            /// appends curved-kind entries to this SAME list (CollectCurvedLabel's existing
            /// contract), so it ends up holding the full candidate set by the time arbitration
            /// runs. Kept as one list end-to-end (not split/rejoined) to avoid an extra copy of
            /// what can be several hundred entries.</summary>
            public List<Pending> PointPending;
            public List<LabelCandidate> AssembledChains;
        }

        /// <summary>Carries ResolveCore's result to CommitOnUi - see RebuildInput's doc comment.</summary>
        private sealed class RebuildOutput
        {
            public double StartX, StartY;
            public double RotationDegrees;
            public int Zoom;
            public ulong Signature;
            public List<Pending> VisiblePoints;
            public List<GlyphBlitCommand> GlyphCommands;
            public double DrawMargin;
            public int SurfaceWidth, SurfaceHeight;
        }

        /// <summary>Stage 4 (PHONE-LABEL-THREADING-PLAN.md) - true once a background
        /// ResolveCore pass has been started and hasn't committed (or been superseded) yet.
        /// The single piece of discipline the whole backgrounded design rests on: ResolveCore
        /// touches _collisionIndex/_prevAcceptedIds/_prevConfigHash/_hasPrevAccepted/
        /// _curvedRejectedThisRebuild with no locking at all, which is only safe because
        /// exactly one ResolveCore call is ever running at a time. NEVER start a second one
        /// while this is true - see Rebuild's own body for the only two places that may set
        /// it true (there must stay exactly two: here, and nowhere else).</summary>
        private bool _resolveInFlight;

        /// <summary>Sets _resolveInFlight and tells anyone that cares (SpinnerModule) - only
        /// publishes on an actual change, since StartResolveInBackground's completion callback
        /// can immediately flip it true again (a pending rebuild queued mid-flight) and a
        /// redundant false-then-true publish would just flicker the spinner for no reason.</summary>
        private void SetResolveInFlight(bool value)
        {
            if (_resolveInFlight == value) return;
            _resolveInFlight = value;
            _context.Bus.Publish(new LabelRebuildStateChanged { InFlight = value });
        }

        /// <summary>Bumped every time a background resolve pass is STARTED (not merely
        /// requested) - the pass's completion callback discards its own result instead of
        /// calling CommitOnUi if this has moved on since. Belt-and-suspenders alongside
        /// _resolveInFlight's single-in-flight gate (which already prevents two passes from
        /// running concurrently in the first place) - mirrors LabelSurface._generation's same
        /// role for the same reason: cheap insurance against this discipline ever being
        /// violated by a future change, not the primary correctness mechanism.</summary>
        private int _resolveGeneration;

        /// <summary>Set when Rebuild() is asked to start a new pass while one is already
        /// in flight - remembers only the LATEST such request (previous ones are moot, since
        /// PrepareOnUi always reads _context.View.Current fresh regardless of which message
        /// triggered it; only message.Tiles itself differs between requests). Consumed by the
        /// in-flight pass's own completion callback, which re-enters Rebuild with it once
        /// clear - see StartResolveInBackground.</summary>
        private ActiveTileLabels _pendingRebuildMessage;

        private void Rebuild(ActiveTileLabels message)
        {
            // Single-in-flight gate MUST come before PrepareOnUi, not after - see
            // _resolveInFlight's doc comment. PrepareOnUi's Stage 3 pre-warm pass (and
            // BuildPointPending before it) read/write the SAME unlocked measurement caches
            // (_measureCache, _charWidthCache, _lineHeightCache, _curvedCharWidthCache,
            // _curvedPairAdvanceCache) that an in-flight ResolveCore's background thread may be
            // reading right now (BuildCurvedInstance's own MeasureAdvanceForCurved pass over
            // the same chars). Running PrepareOnUi unconditionally and only checking
            // _resolveInFlight afterwards - the bug this comment replaces - let two threads
            // hit those dictionaries concurrently every time a pan tick's RefreshLabels call
            // landed while a previous resolve was still running, which on a real device
            // surfaced as point labels (house numbers) intermittently vanishing/reappearing
            // while panning: a corrupted or torn Dictionary read handing back a wrong measured
            // size, producing a wrong collision quad, changing that candidate's arbitration
            // outcome from one rebuild to the next for no content reason. Checking the gate
            // FIRST means PrepareOnUi genuinely never runs while ResolveCore does - the
            // discarded request just waits for the in-flight pass's completion callback to
            // re-enter Rebuild with it, same as before, just without ever touching the caches
            // in the meantime.
            if (_resolveInFlight)
            {
                _pendingRebuildMessage = message;
                return;
            }

            RebuildInput input = PrepareOnUi(message);
            if (input == null) return;

            StartResolveInBackground(input);
        }

        /// <summary>Stage 4's actual thread hop - same shape LabelSurface.Rebuild already uses
        /// (background.Run + marshal back via _context.Ui), applied to the OTHER half of a
        /// rebuild. See ResolveCore's own doc comment for why this is safe to background at
        /// all (Stage 1's glyph/font locking + Stage 3's pre-warm).</summary>
        private void StartResolveInBackground(RebuildInput input)
        {
            SetResolveInFlight(true);
            int generation = ++_resolveGeneration;

            _context.Background.Run("LabelModule.ResolveCore", () =>
            {
                RebuildOutput output = ResolveCore(input);

                _context.Ui.RunOnUiThread(() =>
                {
                    SetResolveInFlight(false);

                    if (generation == _resolveGeneration)
                    {
                        CommitOnUi(output);
                    }
                    // else: superseded - see _resolveGeneration's doc comment. Should be
                    // unreachable given _resolveInFlight's gate above, but if it ever isn't,
                    // discarding here (rather than committing stale content over newer content)
                    // is the safe failure mode.

                    if (_pendingRebuildMessage != null)
                    {
                        ActiveTileLabels next = _pendingRebuildMessage;
                        _pendingRebuildMessage = null;
                        Rebuild(next);
                    }
                });
            },
            ex =>
            {
                _context.Ui.RunOnUiThread(() =>
                {
                    SetResolveInFlight(false);
                    _context.Log.Error(Id, "label rebuild failed", ex);

                    if (_pendingRebuildMessage != null)
                    {
                        ActiveTileLabels next = _pendingRebuildMessage;
                        _pendingRebuildMessage = null;
                        Rebuild(next);
                    }
                });
            });
        }

        /// <summary>PHONE-LABEL-THREADING-PLAN.md's UI-bound phase - everything here either
        /// touches XAML (TextBlock.Measure, via BuildPointPending -> Measure/MeasureChar) or is
        /// too cheap to be worth moving. ResolveCore below must not call anything that reaches
        /// a TextBlock - see PreloadFaces/the Stage 3 pre-warm note for the DirectWrite-side
        /// equivalent of this same rule.</summary>
        private RebuildInput PrepareOnUi(ActiveTileLabels message)
        {
            MapViewState view = _context.View.Current;
            if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return null;

            // Perf instrumentation - see MapRender.Perf.PerfCounters. Was a hand-rolled set of
            // Stopwatches feeding one big per-rebuild log line; replaced because (a) sortSw and
            // drawSw were both STARTED on the same line, so drawSw's reported time silently
            // included sortSw's - exactly the kind of mistake a shared, deliberately-simple
            // timing helper is meant to prevent, and (b) with dozens of rebuilds during a real
            // load (tile-set churn - see Rebuild's ANTI-FLICKER #2 note), one line each was
            // more noise than signal; PerfFlusher now prints one aggregated table periodically
            // instead.
            PerfCounters.Increment("Labels.Rebuild");
            PerfCounters.Increment("Labels.Rebuild.TilesSeen", message.Tiles.Count);
            _curvedRejectedThisRebuild = 0;

            // Stamp the floor's reference point at the START of a real rebuild, not the end -
            // see MinRebuildIntervalMs's doc comment. Using the start means the floor measures
            // "time between rebuilds starting" (i.e. actual UI-thread rebuild throughput),
            // which is the quantity that was actually saturating the UI thread; using the end
            // would let a slow rebuild's own duration eat into the next floor window for free.
            _lastRebuildTickCount = Environment.TickCount;
            _hasRebuiltOnce = true;

            // PHONE-TILE-SCALE-PLAN.md Design §2 - RendererModule's own tile grid now positions
            // against TileSize*view.TileRenderScale, not bare TileSize; this has to match
            // exactly or a label's tile-relative (X,Y) offset (see TileRenderer's Label-
            // Candidate.X/Y, already scaled at the source) would land on the wrong screen
            // position relative to its own tile.
            double mapSize = MapViewTransform.TileSize * (view.TileRenderScale > 0 ? view.TileRenderScale : 1.0) * Math.Pow(2, view.Zoom);
            double startX = Math.Round(view.CenterX * mapSize - view.ViewportWidth / 2);
            double startY = Math.Round(view.CenterY * mapSize - view.ViewportHeight / 2);
            ulong signature = ComputeSignature(message, view.Zoom);

            var pending = new List<Pending>();

            using (PerfCounters.Time("Labels/Point/Build", onUiThread: true))
            {
                foreach (var tile in message.Tiles.Values)
                    foreach (var label in tile.Labels)
                    {
                        if (label.Kind != LabelGeometryKind.Point || string.IsNullOrEmpty(label.Text)) continue;
                        PerfCounters.Increment("Labels.Point.Candidates");
                        Pending p = BuildPointPending(label, tile.Left + label.X, tile.Top + label.Y, startX, startY,
                            view.ViewportWidth, view.ViewportHeight, view.RotationDegrees);
                        if (p != null) pending.Add(p); else PerfCounters.Increment("Labels.Point.Rejected");
                    }
            }

            // Merge Line-kind fragments across the whole active tile set BEFORE placing -
            // LineAssembler is already portable (MapRender.Shared, no platform dependency),
            // ported for the desktop specifically to fix "a road name repeats once per tile it
            // crosses" - the same fix applies here unchanged, so it's reused as-is rather than
            // reimplemented. Assembly itself is pure/portable and could run in ResolveCore
            // instead, but at ~12ms it isn't worth a second traversal of message.Tiles just to
            // move it there - kept here where the tile-walk it needs is already happening.
            var lineLabels = new List<LabelCandidate>();
            foreach (var tile in message.Tiles.Values)
                foreach (var label in tile.Labels)
                    if (label.Kind == LabelGeometryKind.Line && label.Polyline != null && label.Polyline.Count >= 2)
                    {
                        PerfCounters.Increment("Labels.Curved.Fragments");
                        lineLabels.Add(label);
                    }

            List<LabelCandidate> assembledChains;
            using (PerfCounters.Time("Labels/Curved/Assemble", onUiThread: true))
                assembledChains = LineAssembler.Assemble(lineLabels);
            PerfCounters.Increment("Labels.Curved.Chains", assembledChains.Count);

            // Stage 3 pre-warm (PHONE-LABEL-THREADING-PLAN.md) - ResolveCore's curved-label
            // walk (CollectCurvedLabel -> MeasureTextWidth; BuildCurvedInstance ->
            // MeasureLineHeight + a second MeasureAdvanceForCurved pass over the same chars)
            // needs _lineHeightCache/_curvedCharWidthCache/_curvedPairAdvanceCache (and,
            // through MeasureCharForCurved's TextBlock fallback for a glyph the real
            // rasterizer can't resolve, _charWidthCache too) fully populated before it can run
            // without touching a TextBlock. These are the EXACT SAME calls, over the exact same
            // per-chain char sequence, that ResolveCore will make later - so making them here
            // first just means ResolveCore's own calls are pure cache hits. See
            // _insideResolveCore's doc comment for the assertion that proves this.
            using (PerfCounters.Time("Labels/Curved/Prewarm", onUiThread: true))
            {
                foreach (var assembled in assembledChains)
                {
                    MeasureLineHeight(assembled);
                    MeasureTextWidth(assembled);
                }
            }

            return new RebuildInput
            {
                Message = message,
                Zoom = view.Zoom,
                ViewportWidth = view.ViewportWidth,
                ViewportHeight = view.ViewportHeight,
                StartX = startX,
                StartY = startY,
                RotationDegrees = view.RotationDegrees,
                Signature = signature,
                PointPending = pending,
                AssembledChains = assembledChains,
            };
        }

        /// <summary>PHONE-LABEL-THREADING-PLAN.md's pure phase - curved-label collection,
        /// collision arbitration, and draw-time culling. Deliberately touches no XAML type and
        /// (post Stage 3) no un-pre-warmed measurement cache, so it is safe to run on a
        /// background thread once Stage 4 wraps this call - see the plan doc for why it's still
        /// called synchronously, inline, for now.</summary>
        private RebuildOutput ResolveCore(RebuildInput input)
        {
            // See _insideResolveCore's doc comment - debug-only proof that Stage 3's pre-warm
            // pass actually covers everything this method needs, before Stage 4 trusts it
            // enough to move this call to a background thread.
            _insideResolveCore = true;
            try
            {
                return ResolveCoreImpl(input);
            }
            finally
            {
                _insideResolveCore = false;
            }
        }

        /// <summary>Set for the duration of ResolveCore - Measure/MeasureChar (the two methods
        /// that touch a real XAML TextBlock) assert this is false, which would fire the instant
        /// Stage 3's pre-warm pass in PrepareOnUi missed a case ResolveCore's curved-label walk
        /// actually needs. Debug-only (Debug.Assert no-ops in Release) - this is a development
        /// checkpoint proving the split is safe before Stage 4 backgrounds ResolveCore, not a
        /// runtime guard that needs to survive into production.</summary>
        private bool _insideResolveCore;

        private RebuildOutput ResolveCoreImpl(RebuildInput input)
        {
            List<Pending> pending = input.PointPending;

            _collisionIndex.Reset((int)input.ViewportWidth, (int)input.ViewportHeight);

            int beforeCurved = pending.Count;
            using (PerfCounters.Time("Labels/Curved/Collect", onUiThread: false))
            {
                foreach (var assembled in input.AssembledChains)
                    CollectCurvedLabel(assembled, input.StartX, input.StartY, input.ViewportWidth, input.ViewportHeight,
                        input.RotationDegrees, input.Zoom, pending);
            }
            int curvedInstanceCount = pending.Count - beforeCurved;
            PerfCounters.Increment("Labels.Curved.Instances", curvedInstanceCount);
            PerfCounters.Increment("Labels.Curved.Rejected", _curvedRejectedThisRebuild);
            int glyphCount = 0;
            foreach (var p in pending)
                if (p.IsCurved) glyphCount += p.Glyphs.Count;
            PerfCounters.Increment("Labels.Curved.GlyphsCand", glyphCount);

            // ANTI-FLICKER #2 - config-hash short-circuit (see _prevConfigHash's doc comment,
            // ported from MainWindow.xaml.cs / WASM-LABEL-PIPELINE.md §11). Computed on the RAW
            // candidate set, before any sort - order doesn't matter, ComputeConfigHash folds
            // commutatively.
            ulong configHash;
            using (PerfCounters.Time("Labels/ConfigHash", onUiThread: false))
                configHash = ComputeConfigHash(pending, input.Zoom);
            bool reused = _hasPrevAccepted && configHash == _prevConfigHash;
            PerfCounters.Increment(reused ? "Labels.Rebuild.Reused" : "Labels.Rebuild.Resolved");

            List<Pending> accepted;
            if (reused)
            {
                // Byte-identical candidate set to the last pass (by identity+StaticOrder) - skip
                // arbitration entirely and reuse exactly which candidates won last time, matching
                // them up with THIS pass's freshly-built Pending objects (positions/quads must
                // still reflect the current view - only the ACCEPT/REJECT decision is reused, not
                // the objects themselves). Each id honoured at most once: adjacent tiles routinely
                // emit the same label at the same global position, so several pending entries can
                // share one identity - the desktop port hit a real bug here once (a naive "accept
                // every entry whose id is in the previous accepted set" pass rendered ~3x the
                // labels, see WASM-LABEL-PIPELINE.md §11) - fixed the same way here from the start.
                using (PerfCounters.Time("Labels/Reuse", onUiThread: false))
                {
                    accepted = new List<Pending>();
                    var seenIds = new HashSet<ulong>();
                    foreach (var p in pending)
                        if (_prevAcceptedIds.Contains(p.Id) && seenIds.Add(p.Id)) accepted.Add(p);
                }
            }
            else
            {
                // ANTI-FLICKER #3 - incumbency. Candidates that won the LAST pass sort ahead of
                // newcomers regardless of StaticOrder, so a label already on screen is not evicted
                // merely because a newly-loaded tile contributed a nominally higher-priority
                // neighbour - the local stand-in for the real engine's "objects present in both
                // scenes are never re-arbitrated" (WASM-LABEL-PIPELINE.md §11). Falls back to
                // plain StaticOrder among newcomers, and among two incumbents (same tie-break
                // CollisionIndex.TryPlace itself uses lowest-priority-value-first, per its own
                // doc comment). The tie-break packed into StaticOrder's low bits is
                // StableLabelHash (content-derived), NOT an enumeration-order-based counter -
                // message.Tiles is a Dictionary, whose enumeration order is not guaranteed stable
                // as tiles load/evict - fixed the same way here from the start rather than
                // reproducing that bug first.
                using (PerfCounters.Time("Labels/Sort", onUiThread: false))
                {
                    pending.Sort((a, b) =>
                    {
                        bool aIncumbent = _hasPrevAccepted && _prevAcceptedIds.Contains(a.Id);
                        bool bIncumbent = _hasPrevAccepted && _prevAcceptedIds.Contains(b.Id);
                        if (aIncumbent != bIncumbent) return aIncumbent ? -1 : 1;
                        return a.Collidable.StaticOrder.CompareTo(b.Collidable.StaticOrder);
                    });
                }

                // Collision arbitration - NOT drawing yet. Deliberately runs over the WHOLE
                // overscanned candidate set, including labels far off screen - collision outcomes
                // must not depend on where the viewport happens to be, or a label could win
                // against an off-screen rival at one pan position and lose at another, which is
                // flicker. Only DRAWING is culled (below).
                using (PerfCounters.Time("Labels/Arbitrate", onUiThread: false))
                {
                    accepted = new List<Pending>();
                    foreach (var p in pending)
                        if (_collisionIndex.TryPlace(p.Collidable)) accepted.Add(p);
                }

                _prevAcceptedIds = new HashSet<ulong>();
                foreach (var p in accepted) _prevAcceptedIds.Add(p.Id);
                _prevConfigHash = configHash;
                _hasPrevAccepted = true;
            }

            // Draw-time viewport culling. The perf log showed placed=270 producing elems=4657
            // back when curved labels were also TextBlocks - the tile overscan loads ~3x the
            // viewport, so a large majority were being built for labels entirely off screen.
            // Cull to viewport + DrawMarginFraction, keeping a margin (not culling to the exact
            // viewport) precisely because RefreshLabels' skip-rebuild path lets the view pan
            // without rebuilding: everything within that margin must already be drawn, or
            // panning would slide blank space into view. The margin is therefore also exactly
            // the pan budget that path is allowed to use, AND exactly the overscan LabelSurface
            // is sized to below - both need the identical rect for the same reason.
            double drawMargin = Math.Min(input.ViewportWidth, input.ViewportHeight) * DrawMarginFraction;
            MapViewState viewForCull = new MapViewState { ViewportWidth = input.ViewportWidth, ViewportHeight = input.ViewportHeight };

            // Split by kind here, post-cull: point labels still go through the chunked XAML
            // TextBlock path (BeginIncrementalDraw); curved labels become blit commands against
            // LabelSurface instead - see the class doc comment for why only curved text moved.
            var visiblePoints = new List<Pending>(accepted.Count);
            var glyphCommands = new List<GlyphBlitCommand>();
            int culledCount = 0, curvedVisibleCount = 0;
            using (PerfCounters.Time("Labels/CullAndEmit", onUiThread: false))
            {
                foreach (var p in accepted)
                {
                    if (!IntersectsViewport(p, viewForCull, drawMargin)) { culledCount++; continue; }
                    if (p.IsCurved) { AppendGlyphCommands(p, glyphCommands); curvedVisibleCount++; }
                    else visiblePoints.Add(p);
                }
            }
            PerfCounters.Increment("Labels.Culled", culledCount);
            PerfCounters.Increment("Labels.Visible.Point", visiblePoints.Count);
            PerfCounters.Increment("Labels.Visible.CurvedInst", curvedVisibleCount);
            PerfCounters.Increment("Labels.Visible.GlyphCmds", glyphCommands.Count);

            return new RebuildOutput
            {
                StartX = input.StartX,
                StartY = input.StartY,
                RotationDegrees = input.RotationDegrees,
                Zoom = input.Zoom,
                Signature = input.Signature,
                VisiblePoints = visiblePoints,
                GlyphCommands = glyphCommands,
                DrawMargin = drawMargin,
                SurfaceWidth = (int)Math.Ceiling(input.ViewportWidth + 2 * drawMargin),
                SurfaceHeight = (int)Math.Ceiling(input.ViewportHeight + 2 * drawMargin),
            };
        }

        /// <summary>PHONE-LABEL-THREADING-PLAN.md's UI-bound completion phase - commits the
        /// rebuild's own "what was this built for" state (moved here from the top of the old
        /// monolithic Rebuild(), see RebuildInput's doc comment: harmless while ResolveCore
        /// runs synchronously inline, and exactly what Stage 4's async handoff needs, since a
        /// superseded/failed background pass must never claim _builtSignature for a build that
        /// never actually landed), kicks off LabelSurface's own (already-backgrounded)
        /// rasterization, and starts the chunked point-label draw.</summary>
        private void CommitOnUi(RebuildOutput output)
        {
            // NOTE: _canvas itself is never transformed any more - _pointLabelsCanvas and
            // _labelSurface.Visual each carry their own independent RenderTransform instead,
            // updated only once their OWN new content actually lands. See
            // RepositionOverlaysNow's doc comment for why this replaced a single shared
            // transform reset here.
            _builtStartX = output.StartX;
            _builtStartY = output.StartY;
            _builtRotationDegrees = output.RotationDegrees;
            _builtZoom = output.Zoom;
            _builtSignature = output.Signature;
            _hasBuilt = true;

            // Sized to exactly the same overscanned rect DrawMarginFraction/drawMargin already
            // define - see IntersectsViewport's culling above, which is what guarantees every
            // command in glyphCommands actually falls inside this rect. worldOrigin is the
            // ABSOLUTE map-pixel position of the buffer's pixel(0,0) - see LabelSurface.Rebuild's
            // doc comment for why that's separate from the canvas-local bufferOrigin.
            _labelSurface.Rebuild(output.SurfaceWidth, output.SurfaceHeight, -output.DrawMargin, -output.DrawMargin,
                output.StartX - output.DrawMargin, output.StartY - output.DrawMargin, output.RotationDegrees, output.GlyphCommands, _atlas,
                _context.Background, _context.Ui, _context.Log, Id,
                (rasterMs, blitCount) =>
                {
                    // Snap the just-landed bitmap to wherever the view actually is RIGHT NOW,
                    // not wherever it was when Rebuild() started - see RepositionOverlaysNow.
                    RepositionOverlaysNow();
                    PerfCounters.Increment("Labels.CurvedRaster.Blits", blitCount);
                });

            BeginIncrementalDraw(output.VisiblePoints, output.StartX, output.StartY, output.RotationDegrees);
        }

        /// <summary>Fraction of the viewport's shorter edge that labels are drawn beyond the
        /// visible rect. Doubles as the pan budget RefreshLabels' skip-rebuild path may spend
        /// before a rebuild becomes mandatory - the two must stay tied, since panning further
        /// than what was drawn would slide undrawn (blank) area into view.
        ///
        /// MUST match RendererModule.OverscanFraction, and matching it is the whole point.
        /// This was briefly set to half that value, which quietly defeated the overscan: tiles
        /// stayed loaded out to 0.5, but labels were only drawn to 0.25, so the pan budget
        /// derived from it forced a rebuild at half the distance the loaded tiles actually
        /// supported - i.e. paying the overscan's memory/render cost while throwing away half
        /// its benefit. Kept equal so the ONLY thing that triggers a label rebuild is the tile
        /// set genuinely changing (the signature check), which is exactly what the overscan
        /// exists to make rare.
        ///
        /// Culling still pays for itself at this larger margin: the tile grid snaps outward to
        /// 256px boundaries, so real coverage can extend up to a further ~255px past the
        /// overscan rect on every side - that outer sliver is loaded, and its labels arbitrated
        /// (correctly - see the arbitration comment), but never visible within the pan budget,
        /// so building TextBlocks for it is pure waste.</summary>
        private const double DrawMarginFraction = 0.5;

        /// <summary>Screen-space bounds test against the viewport expanded by `margin`. Bounds
        /// come from the candidate's own collision boxes - already in the same screen space,
        /// already computed, and correct for both kinds (one axis-aligned box for a point
        /// label, one rotated box per glyph for a curved one).</summary>
        private static bool IntersectsViewport(Pending p, MapViewState view, double margin)
        {
            CollisionQuad[] boxes = p.Collidable.Boxes;
            if (boxes == null || boxes.Length == 0) return true; // nothing to test - don't cull

            double left = -margin, top = -margin;
            double right = view.ViewportWidth + margin, bottom = view.ViewportHeight + margin;

            foreach (var q in boxes)
            {
                double minX = Math.Min(Math.Min(q.C0.X, q.C1.X), Math.Min(q.C2.X, q.C3.X));
                if (minX > right) continue;
                double maxX = Math.Max(Math.Max(q.C0.X, q.C1.X), Math.Max(q.C2.X, q.C3.X));
                if (maxX < left) continue;
                double minY = Math.Min(Math.Min(q.C0.Y, q.C1.Y), Math.Min(q.C2.Y, q.C3.Y));
                if (minY > bottom) continue;
                double maxY = Math.Max(Math.Max(q.C0.Y, q.C1.Y), Math.Max(q.C2.Y, q.C3.Y));
                if (maxY < top) continue;
                return true; // any box overlapping is enough - a partially-visible label still draws
            }
            return false;
        }

        /// <summary>Budget per draw tick - see BeginIncrementalDraw's doc comment. Half a
        /// 16ms frame, leaving the other half for XAML's own layout/input processing that
        /// tick so panning stays responsive WHILE labels are still being drawn in, not just
        /// between rebuilds.</summary>
        private const long DrawBudgetMsPerTick = 8;

        private DispatcherTimer _drawTimer;
        private List<Pending> _drawQueue;
        private int _drawIndex;
        private System.Diagnostics.Stopwatch _drawWallClock;

        /// <summary>Spreads Draw(p) - real TextBlock construction, the confirmed-expensive
        /// part (draw=300-400ms/thousands of elems in the reported logs) - across as many
        /// ticks as it takes, each capped at DrawBudgetMsPerTick, instead of one blocking
        /// foreach that held the UI thread for the whole rebuild. This is what actually
        /// answers "don't block panning": arbitration above already decided WHAT will be
        /// drawn and WHERE (cheap, stays synchronous), so a pan gesture that arrives while
        /// labels are still being filled in sees instantly-repositioned tiles and a partially-
        /// filled label layer, never a frozen UI thread.
        ///
        /// The canvas is cleared once, up front, then filled in over the following ticks -
        /// labels visibly populate over ~100-300ms rather than popping in all at once. A version
        /// that built into an off-canvas list and swapped it in only once fully ready was
        /// considered and rejected: the expensive part is TextBlock CONSTRUCTION, not adding an
        /// already-built element to a live Canvas, so deferring the swap would only trade a
        /// visible "labels fade in" for a hidden delay before anything shows the new view's
        /// labels at all - worse, not better.
        ///
        /// Re-entrant-safe: a new rebuild arriving while a previous incremental draw is still
        /// running (e.g. two debounced rebuilds close together) stops the timer and replaces
        /// the queue outright - there is only ever one in-flight draw sequence.
        ///
        /// REVISED after real device feedback: an earlier version of this method cleared
        /// _canvas.Children up front, before the chunked construction below even started - the
        /// reasoning at the time was "construction is the expensive part, not the Add call, so
        /// clearing early costs nothing extra." That was true about the COST, but wrong about
        /// the user-visible EFFECT: it meant every previously-drawn label was gone from the
        /// very first tick, and stayed gone for the full ~100-300ms it took to fill back in -
        /// exactly the reported "text disappears and reappears slowly, it flickers" bug. Fixed
        /// by building into an OFF-TREE buffer (_drawBuffer, see Draw/DrawPoint)
        /// that never touches the live Canvas until fully populated, then swapping it in as one
        /// batch. The old content now stays fully visible, unchanged, for the whole incremental
        /// build - the only visible transition is old labels -> new labels in one step, not
        /// old labels -> nothing -> new labels trickling in.</summary>
        private void BeginIncrementalDraw(List<Pending> accepted, double startX, double startY, double rotationDegrees)
        {
            if (_drawTimer == null)
            {
                _drawTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1) };
                _drawTimer.Tick += (s, e) => { _drawTimer.Stop(); ContinueDraw(); };
            }
            _drawTimer.Stop();

            _drawQueue = accepted;
            _drawIndex = 0;
            _drawBuffer = new List<UIElement>();
            _textBlockCount = 0;
            _pendingDrawStartX = startX;
            _pendingDrawStartY = startY;
            _pendingDrawRotationDegrees = rotationDegrees;
            _drawWallClock = System.Diagnostics.Stopwatch.StartNew();
            ContinueDraw();
        }

        private void ContinueDraw()
        {
            var tickSw = System.Diagnostics.Stopwatch.StartNew();
            using (PerfCounters.Time("Labels/PointDraw", onUiThread: true))
            {
                while (_drawIndex < _drawQueue.Count && tickSw.ElapsedMilliseconds < DrawBudgetMsPerTick)
                {
                    Draw(_drawQueue[_drawIndex]);
                    _drawIndex++;
                }
            }

            if (_drawIndex < _drawQueue.Count)
            {
                _drawTimer.Start(); // more to do - yield back to the UI thread's message loop first
                return;
            }

            // Fully built, off-tree - swap in as one batch. Old content (if any) was left
            // untouched in _pointLabelsCanvas.Children this whole time; this Clear+refill is the
            // ONE visible transition, not a gradual empty-then-refill. _labelSurface.Visual is a
            // separate sibling of _pointLabelsCanvas now (see CreateLayerVisual), so this Clear
            // never touches it.
            _pointLabelsCanvas.Children.Clear();
            foreach (var el in _drawBuffer) _pointLabelsCanvas.Children.Add(el);

            // This content is now correctly positioned relative to _pendingDrawStartX/Y - record
            // that as what's ACTUALLY displayed, then snap to the CURRENT view immediately
            // (which may have moved further during this chunked draw) rather than waiting for
            // the next pan event. See RepositionOverlaysNow's doc comment.
            _pointDisplayedStartX = _pendingDrawStartX;
            _pointDisplayedStartY = _pendingDrawStartY;
            _pointDisplayedRotationDegrees = _pendingDrawRotationDegrees;
            _pointHasContent = true;
            RepositionOverlaysNow();

            // _drawWallClock (not recorded as a PerfCounters bucket) spans possibly several
            // DispatcherTimer ticks with idle UI-thread time between them - NOT the same thing
            // as "Labels/PointDraw"'s busy-time total above, which only counts time actually
            // spent inside Draw(). Placed/Elems below are what's actually useful from this
            // event: how much got built, feeding "Tile.LabelsFound"-style ratios elsewhere.
            _drawWallClock.Stop();
            PerfCounters.Increment("Labels.PointDraw.Placed", _drawQueue.Count);
            PerfCounters.Increment("Labels.PointDraw.Elems", _textBlockCount);
        }

        private List<UIElement> _drawBuffer;

        /// <summary>Reset at the top of every Rebuild, incremented by BuildCurvedInstance on
        /// its max-char-angle-delta rejection path - a plain field rather than a return value
        /// because that rejection already communicates via `return null`, and threading a
        /// second out-count through every caller for a diagnostic-only number wasn't worth it.</summary>
        private int _curvedRejectedThisRebuild;

        /// <summary>Total TextBlock elements actually added to the canvas this rebuild -
        /// counts every halo copy separately, since those are exactly what multiplies glyph
        /// cost by (HaloCopies+1). Reset at the top of every Rebuild.</summary>
        private int _textBlockCount;

        private sealed class Pending
        {
            public bool IsCurved;
            public LabelCandidate Label;
            public Collidable Collidable;

            /// <summary>Same StableLabelHash value already folded into Collidable.StaticOrder's
            /// low bits, kept here directly too - see ComputeConfigHash/RunArbitration's doc
            /// comment (ANTI-FLICKER #2/#3, ported from MainWindow.xaml.cs) for why arbitration
            /// needs to look candidates up BY IDENTITY across rebuilds, not just tie-break on it.</summary>
            public ulong Id;

            // Point kind:
            public string WrappedText;
            public double Left, Top; // top-left corner of the measured box, screen space

            // Curved kind:
            public List<GlyphPlacement> Glyphs;
        }

        private struct GlyphPlacement
        {
            public char Ch;
            public double CenterX, CenterY;
            public double AngleDegrees;

            /// <summary>The arc-walk's own advance width for this glyph (from
            /// MeasureAdvanceForCurved) - carried through so LabelSurface can align the
            /// rasterized mask's bearing against this SAME pen-advance box, not re-derive it.
            /// See LabelSurface.ComputeGlyphMaskCenter's doc comment.</summary>
            public float Advance;
        }

        /// <summary>A point in GLOBAL display-tile pixel space, in DOUBLE precision - the curved
        /// engine's whole arc walk runs in this type rather than Vec2.
        ///
        /// Vec2 is float32, and that is genuinely not enough here: global display-tile pixel
        /// coordinates at z17 are ~33.5 million (256 * 2^17), and float32's ulp at that
        /// magnitude is 2.0 - i.e. every coordinate snaps to a 2-pixel grid. The original port
        /// converted straight to screen space with `new Vec2(v.X - (float)startX, ...)`, a
        /// float32 subtraction of two nearly-equal ~33.5M values: `(float)startX` snapped to
        /// even integers, so as the view panned smoothly the whole label jumped in 2px steps,
        /// while tiles (positioned in double by RendererModule) moved smoothly. That is exactly
        /// the reported "text jumps around when panning", visible even on a fully-loaded street
        /// with no tile-set change at all, because it has nothing to do with tile churn.
        ///
        /// Doing the subtraction in double and casting the SMALL screen-space result to float
        /// is exact, so this type carries the walk and the cast happens once, at emit time.</summary>
        private struct DPoint
        {
            public double X, Y;
            public DPoint(double x, double y) { X = x; Y = y; }
        }

        /// <summary>Plain struct instead of a ValueTuple return - the wpa81 sandboxed
        /// reference-assembly profile has no System.ValueTuple (same class of gap as the
        /// missing System.Console/RegexOptions.Compiled found during the S6/S7 spike, see
        /// PHONE-APP-PLAN.md's portability-constraints note).</summary>
        private struct ArcPoint
        {
            public DPoint Point;
            public double AngleDeg;
            public ArcPoint(DPoint point, double angleDeg) { Point = point; AngleDeg = angleDeg; }
        }

        // ----------------------------------------------------------------------------
        // Point-kind (upright) labels
        // ----------------------------------------------------------------------------

        private Pending BuildPointPending(LabelCandidate label, double anchorX, double anchorY, double startX, double startY,
            double viewportWidth, double viewportHeight, double rotationDegrees)
        {
            string wrapped = WrapText(label);
            Size size = Measure(label, wrapped);
            if (size.Width <= 0 || size.Height <= 0) return null;

            // Rotate the (unrotated-screen) anchor around the viewport center BEFORE applying
            // the alignment offset below - see br4-research/PHONE-ROTATION-PLAN.md Design §5.
            // Point labels always stay upright/axis-aligned on screen regardless of heading
            // (only their POSITION needs the rotation term, never their box orientation), so
            // the offset itself is deliberately still applied in plain axis-aligned space,
            // AFTER rotating just the anchor point.
            double rotatedAnchorX, rotatedAnchorY;
            RotateAroundViewportCenter(anchorX, anchorY, viewportWidth, viewportHeight, rotationDegrees,
                out rotatedAnchorX, out rotatedAnchorY);

            // Ported verbatim from MainWindow.xaml.cs's HorizontalAnchorOffset/
            // VerticalAnchorOffset - confirmed against real data there (see that method's doc
            // comment), not re-derived from scratch here.
            double left = rotatedAnchorX + HorizontalAnchorOffset(label.HorizontalAlignment, size.Width);
            double top = rotatedAnchorY + VerticalAnchorOffset(label.VerticalAlignment, size.Height);

            var quad = CollisionQuad.AxisAligned((float)left, (float)top, (float)size.Width, (float)size.Height);

            // Identity from the GLOBAL anchor (anchorX/Y are screen-space, so add the view
            // origin back) - pan-invariant, for the same reason the curved engine's is; see
            // CollectCurvedLabel's identity comment. Point labels never had the float32
            // precision problem (their whole anchor chain is already double), but a
            // screen-derived identity would still have broken the config-hash/incumbency reuse
            // for every point label on every pan.
            ulong id = StableLabelHash(label.Text, anchorX + startX, anchorY + startY);
            var collidable = new Collidable
            {
                Boxes = new[] { quad },
                Margin = label.Margin > 0 ? label.Margin : CollisionIndex.DefaultMargin,
                StaticOrder = CollisionIndex.PackStaticOrder(0, (uint)Math.Max(0, label.DrawOrderIndex), (uint)(id & 0x7FFFFFFFUL)),
                Layer = 0,
                CanCollideWith = ~0,
                RepeatTextHash = 0, // Point labels aren't repeat-instanced - that's the curved engine's concern
            };

            return new Pending { IsCurved = false, Label = label, WrappedText = wrapped, Left = left, Top = top, Collidable = collidable, Id = id };
        }

        /// <summary>Rotates a point given in UNROTATED screen space (i.e. relative to
        /// startX/startY, same convention ActiveTileLabels.Tiles' Left/Top and this whole
        /// module's startX/startY already use) around the viewport's own center by the current
        /// map heading - see br4-research/PHONE-ROTATION-PLAN.md Design §5.
        ///
        /// Provably identical to RendererModule's tile canvas transform (rotate around
        /// centerPx/centerPy in ABSOLUTE local space, then translate by -startX/-startY) even
        /// though this operates in screen space instead: substituting local-centerPx =
        /// unrotatedScreenX-viewportWidth/2 and centerPx-startX = viewportWidth/2 into that
        /// composition collapses to exactly this formula. See RendererModule.PublishActiveLabels'
        /// own doc comment for the other half of this equivalence. Matches XAML's RotateTransform
        /// convention: positive rotationDegrees = clockwise on screen.</summary>
        private static void RotateAroundViewportCenter(double x, double y, double viewportWidth, double viewportHeight,
            double rotationDegrees, out double rotatedX, out double rotatedY)
        {
            if (rotationDegrees == 0)
            {
                rotatedX = x;
                rotatedY = y;
                return;
            }

            double cx = viewportWidth / 2.0;
            double cy = viewportHeight / 2.0;
            double theta = rotationDegrees * Math.PI / 180.0;
            double cos = Math.Cos(theta), sin = Math.Sin(theta);
            double dx = x - cx, dy = y - cy;
            rotatedX = cx + dx * cos - dy * sin;
            rotatedY = cy + dx * sin + dy * cos;
        }

        private static double HorizontalAnchorOffset(string horizontalAlignment, double width)
        {
            if (horizontalAlignment == "left") return -width;
            if (horizontalAlignment == "right") return 0;
            return -width / 2;
        }

        private static double VerticalAnchorOffset(string verticalAlignment, double height)
        {
            if (verticalAlignment == "top") return -height;
            if (verticalAlignment == "bottom") return 0;
            return -height / 2;
        }

        /// <summary>The real renderer's line-breaking rule, ported verbatim from
        /// MainWindow.xaml.cs's WrapText. Deliberately NOT WinRT's own TextWrapping.Wrap,
        /// which breaks as soon as a line overflows, including inside a word. The real rule
        /// only breaks AT a space, and only once the width accumulated since the line's start
        /// already exceeds wrap-width - breaking at the PREVIOUS space, not the current
        /// position. A word longer than wrap-width is never broken.</summary>
        private string WrapText(LabelCandidate label)
        {
            string text = label.Text;
            if (label.WrapWidth <= 0 || string.IsNullOrEmpty(text) || text.IndexOf(' ') < 0)
                return text;

            const char WrapChar = ' ';
            float wrapWidth = label.WrapWidth;

            var sb = new System.Text.StringBuilder(text.Length + 4);
            int lineStart = 0;
            int lastBreakEnd = 0;
            double widthFromLineStart = 0;
            double widthFromLastBreak = 0;

            Action<int, int> emit = (from, toExclusive) =>
            {
                if (sb.Length > 0) sb.Append('\n');
                if (toExclusive > from) sb.Append(text, from, toExclusive - from);
            };

            int e = 0;
            while (e < text.Length)
            {
                char ch = text[e];

                if (ch == '\n')
                {
                    emit(lineStart, e);
                    e++;
                    lineStart = lastBreakEnd = e;
                    widthFromLineStart = widthFromLastBreak = 0;
                    continue;
                }

                if (ch == WrapChar && widthFromLineStart > wrapWidth)
                {
                    if (lineStart == lastBreakEnd)
                    {
                        emit(lineStart, e);
                        e++;
                        lineStart = lastBreakEnd = e;
                        widthFromLineStart = widthFromLastBreak = 0;
                        continue;
                    }
                    emit(lineStart, lastBreakEnd - 1);
                    lineStart = lastBreakEnd;
                    widthFromLineStart = widthFromLastBreak;
                    continue;
                }

                double advance = MeasureChar(ch, label);
                widthFromLineStart += advance;
                widthFromLastBreak += advance;
                e++;
                if (ch == WrapChar)
                {
                    lastBreakEnd = e;
                    widthFromLastBreak = 0;
                }
            }

            emit(lineStart, text.Length);
            return sb.ToString();
        }

        /// <summary>Measures the ALREADY-WRAPPED text with TextWrapping.NoWrap - WrapText above
        /// has already decided every line break.</summary>
        private Size Measure(LabelCandidate label, string wrapped)
        {
            string cacheKey = wrapped + "|" + label.Size + "|" + (label.FaceName ?? "");
            Size cached;
            if (_measureCache.TryGetValue(cacheKey, out cached)) return cached;

            System.Diagnostics.Debug.Assert(!_insideResolveCore,
                "Measure() cache miss reached from ResolveCore - PHONE-LABEL-THREADING-PLAN.md's " +
                "Stage 3 pre-warm didn't cover this case (point labels are measured in PrepareOnUi, " +
                "not ResolveCore, so this should never fire)");

            Size size;
            using (PerfCounters.Time("Labels/TextBlockMeasure", onUiThread: true))
            {
                TextBlock probe = MakeTextBlock(label, wrapped);
                probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                size = new Size(probe.DesiredSize.Width, probe.DesiredSize.Height);
            }
            PerfCounters.Increment("Labels.TextBlockMeasure.Miss");
            _measureCache[cacheKey] = size;
            return size;
        }

        // ----------------------------------------------------------------------------
        // Line-kind (curved/along-path) labels - trail and road names
        // ----------------------------------------------------------------------------

        /// <summary>Ported from MainWindow.xaml.cs's CollectCurvedLabel, with the rotation/
        /// marker-avoidance pieces dropped - see the class doc comment for why those don't
        /// apply here yet.</summary>
        private void CollectCurvedLabel(LabelCandidate label, double startX, double startY, double viewportWidth,
            double viewportHeight, double rotationDegrees, int zoom, List<Pending> outPending)
        {
            if (label.Polyline == null || label.Polyline.Count < 2) return;

            // Kept in GLOBAL space (no view translation applied), in double - see DPoint's doc
            // comment for the float32 precision bug this replaced, and WASM-LABEL-PIPELINE.md
            // §11's ANTI-FLICKER #1 for why the real engine also resolves in a pan-invariant
            // frame and only adds the view translation at draw time. The whole arc walk below
            // (lengths, anchors, per-character positions, identity) is therefore pan-invariant;
            // BuildCurvedInstance subtracts startX/startY exactly once, at emit time.
            var pts = new List<DPoint>(label.Polyline.Count);
            foreach (var v in label.Polyline)
                pts.Add(new DPoint(v.X, v.Y));

            var cum = new double[pts.Count];
            for (int i = 1; i < pts.Count; i++)
                cum[i] = cum[i - 1] + Distance(pts[i - 1], pts[i]);
            double totalLength = cum[cum.Length - 1];

            double textLength = MeasureTextWidth(label);

            // Hard guard against a degenerate polyline - see MainWindow.xaml.cs's
            // CollectCurvedLabel for the real freeze this guards against.
            if (!IsFinitePositive(totalLength) || !IsFinitePositive(textLength) || textLength > totalLength)
                return;

            foreach (double anchorArc in ComputeAnchorArcs(label, cum, totalLength, textLength, zoom))
            {
                double startArc = anchorArc - textLength / 2.0;
                if (startArc < 0) startArc = 0;
                if (startArc + textLength > totalLength) startArc = totalLength - textLength;
                if (startArc < 0) continue;

                ArcPoint anchorAt = PointAtArcLength(pts, cum, anchorArc);

                // Identity from the GLOBAL anchor position, never the screen one. This is what
                // makes ANTI-FLICKER #2/#3 (config-hash reuse, incumbency - see
                // _prevConfigHash's doc comment) able to fire at all: a screen-derived identity
                // changes on literally every pan, so no two consecutive rebuilds could ever
                // match, every rebuild re-arbitrated from scratch, and StaticOrder's identity
                // tie-break reshuffled the arbitration order each time - producing different
                // winners from an unchanged candidate set. Matches the desktop engine, which
                // hashes collision-space (pan-invariant) coordinates for exactly this reason.
                ulong id = StableLabelHash(label.Text, anchorAt.Point.X, anchorAt.Point.Y);

                Pending pending = BuildCurvedInstance(label, pts, cum, startArc, textLength, id, startX, startY,
                    viewportWidth, viewportHeight, rotationDegrees);
                if (pending != null) outPending.Add(pending);
            }
        }

        /// <summary>Ported verbatim from MainWindow.xaml.cs's RepeatStepPixels - the real
        /// engine's own repeat-anchor step formula (SetAnchorRepeatCfg per the .wat
        /// disassembly), not a guessed constant.</summary>
        private static double RepeatStepPixels(LabelCandidate label, double textLength, int zoom)
        {
            int effectiveZoom = zoom + AnchorZoomOffset;
            int referenceZoom = effectiveZoom >= 20 ? 20 : (effectiveZoom + 3) / 4 * 4;
            double step = (textLength + label.RepeatDistance) * Math.Pow(2.0, effectiveZoom - referenceZoom);
            return Math.Max(step, textLength);
        }

        /// <summary>Ported verbatim from MainWindow.xaml.cs's ComputeAnchorArcs - see that
        /// method's doc comment for the full derivation and the real-data mismatches it fixed
        /// (per-part anchoring for pan stability, whole-chain centering for a lone instance).</summary>
        private static List<double> ComputeAnchorArcs(LabelCandidate label, double[] cum, double totalLength, double textLength, int zoom)
        {
            var anchors = new List<double>();

            if (label.RepeatDistance <= 0)
            {
                anchors.Add(totalLength * 0.5);
                return anchors;
            }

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
                if (partLength < step * 0.5) continue;

                int count = (int)Math.Round(partLength / step, MidpointRounding.AwayFromZero);
                if (count < 1) continue;

                const int maxInstancesPerPart = 8;
                if (count > maxInstancesPerPart) count = maxInstancesPerPart;

                for (int i = 0; i < count; i++)
                    anchors.Add(partStartArc + (count == 1 ? partLength * 0.5 : (partLength / count) * (i + 0.5)));
            }

            if (anchors.Count == 1)
                anchors[0] = totalLength * 0.5;

            return anchors;
        }

        /// <summary>Ported from MainWindow.xaml.cs's BuildCurvedInstance. Differs in HOW each
        /// glyph is realized (a rotated TextBlock instead of a transformed cached outline
        /// geometry - see the class doc comment) but the placement math itself - arc walking,
        /// reading-direction flip, max-char-angle-delta rejection, perpendicular offset - is
        /// unchanged.</summary>
        private Pending BuildCurvedInstance(LabelCandidate label, List<DPoint> pts, double[] cum, double startArc, double textLength, ulong id, double startX, double startY,
            double viewportWidth, double viewportHeight, double rotationDegrees)
        {
            ArcPoint localStart = PointAtArcLength(pts, cum, startArc);
            ArcPoint localEnd = PointAtArcLength(pts, cum, startArc + textLength);

            // Reading-direction flip must compare ROTATED screen-space X, not raw global-space
            // X - see br4-research/PHONE-ROTATION-PLAN.md Design §5. Global-space X-ordering
            // survives a translation (which is all this comparison used to need to survive) but
            // not a rotation: at RotationDegrees=0 this reduces to exactly the old comparison
            // (RotateAroundViewportCenter is a no-op), so this is a strict generalization.
            double startRotX, startRotY, endRotX, endRotY;
            RotateAroundViewportCenter(localStart.Point.X - startX, localStart.Point.Y - startY,
                viewportWidth, viewportHeight, rotationDegrees, out startRotX, out startRotY);
            RotateAroundViewportCenter(localEnd.Point.X - startX, localEnd.Point.Y - startY,
                viewportWidth, viewportHeight, rotationDegrees, out endRotX, out endRotY);
            bool reversed = endRotX < startRotX;

            double arc = reversed ? startArc + textLength : startArc;
            double step = reversed ? -1.0 : 1.0;
            double halfHeight = MeasureLineHeight(label) / 2.0;

            double? prevAngle = null;
            char? prevChar = null; // for MeasureAdvance's kerning-pair lookup, see its doc comment
            var glyphs = new List<GlyphPlacement>();
            var boxes = new List<CollisionQuad>();

            foreach (char ch in label.Text)
            {
                ArcPoint at = PointAtArcLength(pts, cum, arc);
                // The path tangent (at.AngleDeg) is measured in unrotated map/screen space -
                // add the current map heading so the glyph's actual ON-SCREEN angle (used both
                // for drawing and for the perpendicular-offset math below) reflects how the
                // whole path now appears rotated, same as RendererModule's tile canvas.
                double angle = NormalizeAngleDelta((reversed ? at.AngleDeg + 180 : at.AngleDeg) + rotationDegrees);
                if (prevAngle.HasValue)
                {
                    double delta = Math.Abs(NormalizeAngleDelta(angle - prevAngle.Value));
                    if (delta > label.MaxCharAngleDeltaDegrees) { _curvedRejectedThisRebuild++; return null; } // too sharp a bend - reject the whole instance
                }
                prevAngle = angle;

                double charWidth = MeasureAdvanceForCurved(prevChar, ch, label);
                prevChar = ch;
                if (ch != ' ')
                {
                    double angleRad = angle * Math.PI / 180.0;
                    // Global -> unrotated screen, in double, ONCE per glyph - the subtraction is
                    // of two large nearly-equal values but both are double here, so the small
                    // result is exact (see DPoint's doc comment for what doing this in float32
                    // cost) - then rotated around the viewport center to get the actual on-screen
                    // position, same as the anchor-flip check above.
                    double unrotatedCx = at.Point.X - startX, unrotatedCy = at.Point.Y - startY;
                    double cx, cy;
                    RotateAroundViewportCenter(unrotatedCx, unrotatedCy, viewportWidth, viewportHeight, rotationDegrees, out cx, out cy);
                    if (label.PerpendicularOffset != 0)
                    {
                        // Perpendicular to the path's local tangent - rotating a purely-local
                        // (0, PerpendicularOffset) offset by this glyph's own angle, same
                        // convention MainWindow.xaml.cs's Matrix composition produces (see
                        // BuildCurvedInstance's doc comment there).
                        cx += -Math.Sin(angleRad) * label.PerpendicularOffset;
                        cy += Math.Cos(angleRad) * label.PerpendicularOffset;
                    }

                    glyphs.Add(new GlyphPlacement
                    {
                        Ch = ch, CenterX = cx, CenterY = cy, AngleDegrees = angle, Advance = (float)charWidth,
                    });
                    boxes.Add(RotatedQuad(cx, cy, charWidth / 2.0, halfHeight, angleRad));
                }
                arc += step * charWidth;
            }
            if (glyphs.Count == 0) return null;

            var collidable = new Collidable
            {
                Boxes = boxes.ToArray(),
                Margin = label.Margin > 0 ? label.Margin : CollisionIndex.DefaultMargin,
                StaticOrder = CollisionIndex.PackStaticOrder(0, (uint)Math.Max(0, label.DrawOrderIndex), (uint)(id & 0x7FFFFFFFUL)),
                Layer = 0,
                CanCollideWith = ~0,
                RepeatTextHash = Fnv1a64.Hash(label.Text),
                MinRepeatDistance = label.RepeatDistance,
            };

            return new Pending { IsCurved = true, Label = label, Glyphs = glyphs, Collidable = collidable, Id = id };
        }

        /// <summary>Ported verbatim from MainWindow.xaml.cs's PointAtArcLength (Vec2 instead of
        /// WPF's Point - no other change). Walks the polyline to the point at arc-length s,
        /// plus the local tangent angle (degrees) at that point. Clamps to the polyline's ends
        /// rather than extrapolating past them.</summary>
        private static ArcPoint PointAtArcLength(List<DPoint> pts, double[] cum, double s)
        {
            int n = pts.Count;
            if (s <= 0) return new ArcPoint(pts[0], AngleDeg(pts[0], pts[1]));
            if (s >= cum[n - 1]) return new ArcPoint(pts[n - 1], AngleDeg(pts[n - 2], pts[n - 1]));

            int i = 1;
            while (i < n && cum[i] < s) i++;
            double segStart = cum[i - 1], segEnd = cum[i];
            double t = segEnd > segStart ? (s - segStart) / (segEnd - segStart) : 0;
            DPoint a = pts[i - 1], b = pts[i];
            var p = new DPoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
            return new ArcPoint(p, AngleDeg(a, b));
        }

        private static double AngleDeg(DPoint a, DPoint b) => Math.Atan2(b.Y - a.Y, b.X - a.X) * 180.0 / Math.PI;

        private static double Distance(DPoint a, DPoint b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static double NormalizeAngleDelta(double deltaDeg)
        {
            while (deltaDeg > 180) deltaDeg -= 360;
            while (deltaDeg < -180) deltaDeg += 360;
            return deltaDeg;
        }

        private static bool IsFinitePositive(double v) => !double.IsNaN(v) && !double.IsInfinity(v) && v > 0;

        /// <summary>Same convention MainWindow.xaml.cs's StableLabelHash uses - a content-
        /// derived identity (text + quarter-pixel-quantized position), not an enumeration-order
        /// counter. See RefreshLabels' sort comment for why that distinction matters.</summary>
        private static ulong StableLabelHash(string text, double x, double y)
        {
            ulong h = Fnv1a64.Hash(text ?? string.Empty);
            h = Fnv1a64.Mix(h, unchecked((ulong)(long)Math.Round(x * 4.0)));
            h = Fnv1a64.Mix(h, unchecked((ulong)(long)Math.Round(y * 4.0)));
            return h;
        }

        /// <summary>An oriented box of half-extents (hw,hh) centred at (cx,cy) and turned by
        /// `angle` radians in screen space - ported from MainWindow.xaml.cs's RotatedQuad
        /// (originally built for marker sprites; reused here for curved-glyph boxes, same
        /// convention).</summary>
        private static CollisionQuad RotatedQuad(double cx, double cy, double hw, double hh, double angle)
        {
            double cos = Math.Cos(angle), sin = Math.Sin(angle);
            Func<double, double, Vec2> corner = (ox, oy) => new Vec2(
                (float)(cx + ox * cos - oy * sin),
                (float)(cy + ox * sin + oy * cos));
            return new CollisionQuad(corner(-hw, -hh), corner(hw, -hh), corner(hw, hh), corner(-hw, hh));
        }

        private double MeasureChar(char ch, LabelCandidate label)
        {
            string key = (label.FaceName ?? "") + "|" + label.Size + "|" + ch;
            double cached;
            if (_charWidthCache.TryGetValue(key, out cached)) return cached;

            System.Diagnostics.Debug.Assert(!_insideResolveCore,
                "MeasureChar() cache miss reached from ResolveCore - PHONE-LABEL-THREADING-PLAN.md's " +
                "Stage 3 pre-warm (MeasureTextWidth per assembled chain) should have already populated " +
                "this for every char a curved label's MeasureCharForCurved fallback could need");

            double width;
            using (PerfCounters.Time("Labels/TextBlockMeasure", onUiThread: true))
            {
                var tb = MakeTextBlock(label, ch.ToString());
                tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                width = tb.DesiredSize.Width;
            }
            PerfCounters.Increment("Labels.TextBlockMeasure.Miss");
            _charWidthCache[key] = width;
            return width;
        }

        private double MeasureTextWidth(LabelCandidate label)
        {
            double total = 0;
            char? prev = null;
            foreach (char ch in label.Text)
            {
                total += MeasureAdvanceForCurved(prev, ch, label);
                prev = ch;
            }
            return total;
        }

        /// <summary>Curved-label-only counterpart of MeasureChar, sourced from the REAL
        /// rasterizer (_atlas.MeasureAdvance, i.e. DirectWrite reading the actual bundled TTF)
        /// instead of a Segoe UI TextBlock. Point labels can safely use Segoe-UI-measured widths
        /// because they're ALSO DRAWN with Segoe UI (MakeTextBlock) - self-consistent. Curved
        /// labels are drawn with the REAL bundled font (LabelSurface/DirectWriteGlyphRasterizer),
        /// so measuring them with a different, often substantially different-width font (e.g.
        /// the real dominant face, "Liberation Sans Narrow Bold", is a condensed font - visibly
        /// narrower than Segoe UI per character) was a real, reported bug: characters drift out
        /// of sync with their measured arc positions over the length of a string, producing
        /// exactly the reported overlap/gap pattern ("o too close to t... í too far... too close
        /// to the second n").</summary>
        private double MeasureCharForCurved(char ch, LabelCandidate label)
        {
            if (char.IsWhiteSpace(ch)) return MeasureChar(ch, label); // no glyph ever drawn for a space - the old estimate is fine for pen-advance purposes only

            string key = (label.FaceName ?? "") + "|" + label.Size + "|" + ch;
            double cached;
            if (_curvedCharWidthCache.TryGetValue(key, out cached)) return cached;

            float w;
            using (PerfCounters.Time("Labels/Curved/MeasureAdvance", onUiThread: true))
                w = _atlas.MeasureAdvance(label.FaceName, label.Size, '\0', ch);
            double width = w > 0 ? w : MeasureChar(ch, label); // fall back to the old estimate rather than collapsing to zero width
            _curvedCharWidthCache[key] = width;
            return width;
        }

        /// <summary>Curved-label-only counterpart of MeasureAdvance - see MeasureCharForCurved's
        /// doc comment for why curved labels need their own measurement source.</summary>
        private double MeasureAdvanceForCurved(char? prevChar, char ch, LabelCandidate label)
        {
            if (!prevChar.HasValue) return MeasureCharForCurved(ch, label);
            if (char.IsWhiteSpace(ch)) return MeasureChar(ch, label);

            string key = (label.FaceName ?? "") + "|" + label.Size + "|" + prevChar.Value + "|" + ch;
            double cached;
            if (_curvedPairAdvanceCache.TryGetValue(key, out cached)) return cached;

            float w;
            using (PerfCounters.Time("Labels/Curved/MeasureAdvance", onUiThread: true))
                w = _atlas.MeasureAdvance(label.FaceName, label.Size, prevChar.Value, ch);
            double advance = w > 0 ? w : MeasureCharForCurved(ch, label);
            _curvedPairAdvanceCache[key] = advance;
            return advance;
        }

        private double MeasureLineHeight(LabelCandidate label)
        {
            string key = (label.FaceName ?? "") + "|" + label.Size;
            double cached;
            if (_lineHeightCache.TryGetValue(key, out cached)) return cached;

            double h;
            using (PerfCounters.Time("Labels/TextBlockMeasure", onUiThread: true))
            {
                var tb = MakeTextBlock(label, "Mg"); // representative probe - ascender + descender
                tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                h = tb.DesiredSize.Height;
            }
            PerfCounters.Increment("Labels.TextBlockMeasure.Miss");
            _lineHeightCache[key] = h;
            return h;
        }

        // ----------------------------------------------------------------------------
        // Drawing
        // ----------------------------------------------------------------------------

        /// <summary>Point labels only now - curved labels never enter the chunked draw queue at
        /// all, see Rebuild's split into visiblePoints/glyphCommands. Kept as its own method
        /// (rather than inlining into ContinueDraw) purely to match the existing call shape with
        /// a minimal diff.</summary>
        private void Draw(Pending p)
        {
            DrawPoint(p);
        }

        private void DrawPoint(Pending p)
        {
            LabelCandidate label = p.Label;

            if (label.HaloFill.HasValue && label.HaloRadius > 0)
            {
                Color haloColor = ToColor(label.HaloFill.Value);
                for (int i = 0; i < HaloCopies; i++)
                {
                    double angle = i * (2 * Math.PI / HaloCopies);
                    double dx = Math.Cos(angle) * label.HaloRadius;
                    double dy = Math.Sin(angle) * label.HaloRadius;

                    TextBlock copy = MakeTextBlock(label, p.WrappedText);
                    copy.Foreground = new SolidColorBrush(haloColor);
                    Canvas.SetLeft(copy, p.Left + dx);
                    Canvas.SetTop(copy, p.Top + dy);
                    _drawBuffer.Add(copy);
                    _textBlockCount++;
                }
            }

            TextBlock main = MakeTextBlock(label, p.WrappedText);
            main.Foreground = new SolidColorBrush(ToColor(label.Fill));
            Canvas.SetLeft(main, p.Left);
            Canvas.SetTop(main, p.Top);
            _drawBuffer.Add(main);
            _textBlockCount++;
        }

        /// <summary>Turns one curved Pending's glyphs into blit commands against LabelSurface -
        /// the replacement for the old DrawCurved/AddGlyphTextBlock pair. Same N-offset-copies
        /// halo technique as before (LabelCandidate.HaloFill's documented fallback), now just
        /// emitting data instead of constructing+rotating a TextBlock per copy - the actual
        /// rasterization (including turning each command into pixels) happens later, off the UI
        /// thread, in LabelSurface.Rebuild.</summary>
        private void AppendGlyphCommands(Pending p, List<GlyphBlitCommand> commands)
        {
            LabelCandidate label = p.Label;
            bool hasHalo = label.HaloFill.HasValue && label.HaloRadius > 0;
            uint haloColor = hasHalo ? label.HaloFill.Value : 0;
            uint fillColor = label.Fill;
            string faceName = label.FaceName;
            float size = label.Size;

            foreach (var g in p.Glyphs)
            {
                float angleRad = (float)(g.AngleDegrees * Math.PI / 180.0);

                if (hasHalo)
                {
                    for (int i = 0; i < HaloCopies; i++)
                    {
                        double a = i * (2 * Math.PI / HaloCopies);
                        double dx = Math.Cos(a) * label.HaloRadius;
                        double dy = Math.Sin(a) * label.HaloRadius;
                        commands.Add(new GlyphBlitCommand
                        {
                            FaceName = faceName, Size = size, Ch = g.Ch,
                            CenterX = g.CenterX + dx, CenterY = g.CenterY + dy, AdvanceWidth = g.Advance,
                            RotationRadians = angleRad, ColorArgb = haloColor,
                        });
                    }
                }

                commands.Add(new GlyphBlitCommand
                {
                    FaceName = faceName, Size = size, Ch = g.Ch,
                    CenterX = g.CenterX, CenterY = g.CenterY, AdvanceWidth = g.Advance,
                    RotationRadians = angleRad, ColorArgb = fillColor,
                });
            }
        }

        /// <summary>No custom-face resolution yet - Segoe UI only, with a bold-if-the-face-
        /// name-says-so heuristic. The two fonts bundled so far (Assets/Fonts/) are Phase P
        /// spike test fonts, not the real map style's actual faces; wiring FaceName up to real
        /// bundled fonts is follow-up work once this pass's placement/collision/halo pipeline
        /// is confirmed correct, not blocking it.</summary>
        private static TextBlock MakeTextBlock(LabelCandidate label, string text)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = Math.Max(1, label.Size),
                TextWrapping = TextWrapping.NoWrap,
            };
            if (!string.IsNullOrEmpty(label.FaceName) && label.FaceName.IndexOf("Bold", StringComparison.OrdinalIgnoreCase) >= 0)
                tb.FontWeight = Windows.UI.Text.FontWeights.Bold;
            return tb;
        }

        private static Color ToColor(uint argb)
        {
            return Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        }
    }
}
