using System;
using System.Collections.Generic;
using System.Diagnostics;
using Br4Decoder;
using MapRender.Label;
using MapRender.Perf;
using MapRender.Platform;
using MapRender.Raster;
using MapRender.Style;

namespace MapRender.Render
{
    /// <summary>
    /// Phase 3a+3b of the renderer plan: polygon + line + circle + sprite (markers-with-
    /// spacing, polygon patterns) features. Phase 6a collects (but never draws into the tile
    /// bitmap) Point-geometry text labels via the `labels` out-param - see LabelCandidate's
    /// doc comment for why text is never baked into tiles. Curved/line-following text and
    /// shields are still not handled at all (Phase 6b+). Ties together the Br4 decoder,
    /// StyleReader's MapStyle, and the Phase 2 raster core into one 256x256 tile.
    /// </summary>
    /// <summary>Where one tile render spent its time (CPU side), filled by TileRenderer on the rendering thread and read by the caller right after
    /// Render returns (<see cref="TileRenderer.LastTimings"/>). Buckets are per symbolizer kind; on the GPU path a draw bucket also contains the
    /// Direct2D work and any CPU/GPU hand-over its entries force.</summary>
    public sealed class RenderTimings
    {
        public long SetupTicks, ParseTicks, GroupTicks, BackgroundTicks, FinishTicks, DecodeTicks;
        public int DecodeCount, DataTiles, Features, CachedParses;
        public readonly long[] Draw = new long[7];      // 0 labels, 1 sprite markers, 2 pattern, 3 stroke, 4 circle, 5 fill, 6 other

        private static string Ms(long ticks) { return (ticks * 1000.0 / Stopwatch.Frequency).ToString("F0"); }

        public override string ToString()
        {
            return "cpu: setup " + Ms(SetupTicks) + " parse " + Ms(ParseTicks) + " group " + Ms(GroupTicks) + " (" + DataTiles + " data tiles, " + CachedParses + " from cache, " + Features + " features)" +
                   " | background " + Ms(BackgroundTicks) + " | decode " + Ms(DecodeTicks) + " (x" + DecodeCount + ")" +
                   " | fill " + Ms(Draw[5]) + " stroke " + Ms(Draw[3]) + " circle " + Ms(Draw[4]) + " sprite " + Ms(Draw[1]) + " pattern " + Ms(Draw[2]) +
                   " labels " + Ms(Draw[0]) + " other " + Ms(Draw[6]) + " | finish " + Ms(FinishTicks);
        }
    }

    /// <summary>
    /// Decoded data tiles, kept between renders. Decoding a .br4 (Br4Tile.Load + grouping by type) was ~16% of all render time, and each display tile
    /// decodes four data tiles of which neighbouring display tiles share most. Keyed by the REFERENCE of the encoded bytes (the platform store hands out the
    /// same array while it caches it; a store that returns a new array every time just never hits) plus the zoom it was decoded for. Small LRU: the
    /// decoded features are objects, far bigger than the bytes. The cached dictionaries and lists are only ever READ by the renderer, so two render threads
    /// may use one entry at once.
    /// </summary>
    internal static class ParsedTiles
    {
        private sealed class Entry
        {
            public byte[] Bytes; public int DataZ; public Dictionary<long, List<DecodedFeature>> ByType; public int Count;
        }

        private const int MaxEntries = 12;
        private static readonly object _lock = new object();
        private static readonly LinkedList<Entry> _lru = new LinkedList<Entry>();      // first = most recently used

        public static bool TryGet(byte[] bytes, int dataZ, out Dictionary<long, List<DecodedFeature>> byType, out int count)
        {
            lock (_lock)
            {
                for (var n = _lru.First; n != null; n = n.Next)
                {
                    if (!ReferenceEquals(n.Value.Bytes, bytes) || n.Value.DataZ != dataZ) continue;
                    _lru.Remove(n);
                    _lru.AddFirst(n);
                    byType = n.Value.ByType;
                    count = n.Value.Count;
                    return true;
                }
            }
            byType = null; count = 0;
            return false;
        }

        public static void Put(byte[] bytes, int dataZ, Dictionary<long, List<DecodedFeature>> byType, int count)
        {
            lock (_lock)
            {
                for (var n = _lru.First; n != null; n = n.Next)
                    if (ReferenceEquals(n.Value.Bytes, bytes) && n.Value.DataZ == dataZ) return;      // the other thread got there first
                _lru.AddFirst(new Entry { Bytes = bytes, DataZ = dataZ, ByType = byType, Count = count });
                while (_lru.Count > MaxEntries) _lru.RemoveLast();
            }
        }
    }

    public static class TileRenderer
    {
        public const int OutputSize = 256;

        /// <summary>Timings of the last <see cref="Render(MapStyle, ITileStore, IImageDecoder, int, int, int, float)"/> that ran on THIS thread.</summary>
        [ThreadStatic] public static RenderTimings LastTimings;

        /// <summary>Half the largest real stroke-width seen in map_tourist.xml (80px) plus
        /// headroom for round-join/cap radius overshoot - see the plan's Phase 2 section.</summary>
        public const float Margin = 48f;

        private struct TileIndex
        {
            public long X, Y;
        }

        private sealed class DataTileContext
        {
            public TileTransform Transform;
            public Dictionary<long, List<DecodedFeature>> FeaturesByTypeId;
        }

        /// <summary>Renders one display tile. Returns a 256*256 premultiplied-ARGB array,
        /// ready for a platform bitmap blit (Phase 5) - never null; a zoom with no style
        /// mapping, or a data tile that fails to fetch/decode, just falls back to background
        /// colour rather than failing the whole tile. imageDecoder/tileStore's sprite fetch
        /// are only touched for MarkersSymbolizer(with Spacing)/PolygonPatternSymbolizer
        /// entries - a style/tile with none of those never needs them.</summary>
        public static int[] Render(MapStyle style, ITileStore tileStore, IImageDecoder imageDecoder, int displayZ, int displayX, int displayY, float scale = 1f)
        {
            bool hasData;
            List<LabelCandidate> labels;
            return Render(style, tileStore, imageDecoder, displayZ, displayX, displayY, out hasData, out labels, scale);
        }

        /// <summary>Same as the 6-arg overload, plus reports whether any real BR4 data tile
        /// was actually found for this display tile via <paramref name="hasData"/> - false
        /// means the returned buffer is pure background, not "sparse but real" content. A
        /// platform host with its own tile cache/fallback logic (see MapRender.TestApp's
        /// render-cache/ancestor-descendant fallback synthesis) needs this distinction: a
        /// background-only result from a genuine data-coverage gap should NOT overwrite an
        /// already-displayed fallback approximation borrowed from another zoom, the way a
        /// real (if visually sparse) render should.</summary>
        public static int[] Render(MapStyle style, ITileStore tileStore, IImageDecoder imageDecoder, int displayZ, int displayX, int displayY, out bool hasData, float scale = 1f)
        {
            List<LabelCandidate> labels;
            return Render(style, tileStore, imageDecoder, displayZ, displayX, displayY, out hasData, out labels, scale);
        }

        /// <summary>Same as the 7-arg overload, plus collects every Point-geometry
        /// TextSymbolizer match into <paramref name="labels"/> (Phase 6a's upright engine
        /// input) - text is NOT baked into the returned pixel buffer at all, see
        /// RENDERER-PLAN.md's Phase 6 section for why label placement has to be a
        /// whole-viewport, screen-space concern rather than a per-tile one. Coordinates are in
        /// this tile's own 0..OutputSize pixel space (Margin already subtracted), so a caller
        /// that already knows this tile's on-screen top-left corner can place them directly.</summary>
        public static int[] Render(MapStyle style, ITileStore tileStore, IImageDecoder imageDecoder, int displayZ, int displayX, int displayY, out bool hasData, out List<LabelCandidate> labels, float scale = 1f)
        {
            List<MarkerPlacement> markers;
            return Render(style, tileStore, imageDecoder, displayZ, displayX, displayY, out hasData, out labels, out markers, scale);
        }

        /// <summary>Same as the 8-arg (hasData/labels) overload, plus lets the caller pick the
        /// draw-sink backend - see the markers+sinkFactory overload's doc comment. Convenience
        /// for callers (RendererModule) that don't consume markers today.</summary>
        public static int[] Render(MapStyle style, ITileStore tileStore, IImageDecoder imageDecoder, int displayZ, int displayX, int displayY,
            out bool hasData, out List<LabelCandidate> labels, Func<PixelBuffer, ITileDrawSink> sinkFactory, float scale = 1f)
        {
            List<MarkerPlacement> markers;
            return Render(style, tileStore, imageDecoder, displayZ, displayX, displayY, out hasData, out labels, out markers, sinkFactory, scale);
        }

        /// <summary>Same as the 8-arg overload, plus reports every line-following sprite that
        /// WAS baked into the returned buffer (route shields, one-way/flow arrows) via
        /// <paramref name="markers"/>, so the caller's label pass can keep text from colliding
        /// with it - the real renderer runs markers and text through one shared collision
        /// scene, see MarkerPlacement's doc comment. Unlike labels these are already drawn;
        /// they are reported for collision only.</summary>
        public static int[] Render(MapStyle style, ITileStore tileStore, IImageDecoder imageDecoder, int displayZ, int displayX, int displayY,
            out bool hasData, out List<LabelCandidate> labels, out List<MarkerPlacement> markers, float scale = 1f)
        {
            labels = new List<LabelCandidate>();
            markers = new List<MarkerPlacement>();
            return RenderCore(style, tileStore, imageDecoder, displayZ, displayX, displayY, out hasData, labels, markers, null, scale);
        }

        /// <summary>Same as the 9-arg overload, plus lets the caller pick which
        /// <see cref="ITileDrawSink"/> backend paints this tile - PHONE-GPU-RENDERER-PLAN.md
        /// Stage 2. <paramref name="sinkFactory"/> receives the already-cleared, margin-sized
        /// <see cref="PixelBuffer"/> RenderCore always allocates (so raster-background/pattern/
        /// marker draws, which still write straight into that buffer regardless of backend -
        /// see ITileDrawSink's doc comment on the Buffer escape hatch - stay correct no matter
        /// which sink wraps it) and must return a ready-to-use sink. Pass null to get today's
        /// behaviour (a <see cref="PixelBufferSink"/> - CPU, unchanged).</summary>
        public static int[] Render(MapStyle style, ITileStore tileStore, IImageDecoder imageDecoder, int displayZ, int displayX, int displayY,
            out bool hasData, out List<LabelCandidate> labels, out List<MarkerPlacement> markers, Func<PixelBuffer, ITileDrawSink> sinkFactory, float scale = 1f)
        {
            labels = new List<LabelCandidate>();
            markers = new List<MarkerPlacement>();
            return RenderCore(style, tileStore, imageDecoder, displayZ, displayX, displayY, out hasData, labels, markers, sinkFactory, scale);
        }

        private static int[] RenderCore(MapStyle style, ITileStore tileStore, IImageDecoder imageDecoder, int displayZ, int displayX, int displayY,
            out bool hasData, List<LabelCandidate> labels, List<MarkerPlacement> markerPlacements, Func<PixelBuffer, ITileDrawSink> sinkFactory, float scale)
        {
            // PHONE-TILE-SCALE-PLAN.md: OutputSize/Margin stay the fixed REFERENCE constants
            // (tile addressing - z/x/y, dataGrid mapping - never changes), but every actual
            // pixel-buffer/geometry dimension below is scaled by this call's `scale`, so the
            // SAME vector content re-rasterizes into a bigger buffer at a bigger effective
            // resolution - see the plan's Design #1 for the enumerated list this mirrors.
            int outputSize = (int)Math.Round(OutputSize * scale);
            float margin = Margin * scale;
            var tm = new RenderTimings();
            LastTimings = tm;
            long tSetup = Stopwatch.GetTimestamp();

            var sprites = new Dictionary<string, SpriteImage>(); // per-call cache - see the plan's Phase 5 note on real cross-call caching being a hosting concern, not this method's
            int bufSize = outputSize + (int)(2 * margin);
            var buffer = new PixelBuffer(bufSize, bufSize) { OriginX = (int)margin, OriginY = (int)margin };
            buffer.Clear(style.BackgroundColor);
            tm.SetupTicks = Stopwatch.GetTimestamp() - tSetup;
            // Stage 1 of PHONE-GPU-RENDERER-PLAN.md: all Fill/Stroke calls below go through
            // this seam instead of ScanlineRasterizer/Stroker directly. PixelBufferSink (CPU) is
            // the default - see its doc comment - so passing sinkFactory:null is a behaviour
            // no-op. Stage 2's D2DTileSink plugs in here via sinkFactory instead.
            // The sink is made only AFTER the source data has been fetched: a GPU sink holds the device's exclusive lock from its construction to
            // Finish, and made first it held it through every network wait - the other render threads then waited for the GPU behind a download.
            ITileDrawSink sink = null;

            var mapping = style.GetMapping(displayZ);
            if (mapping == null)
            {
                hasData = false;
                sink = sinkFactory != null ? sinkFactory(buffer) : new PixelBufferSink(buffer);
                return sink.Finish(outputSize);
            }
            if (Aborting(0.0)) throw new OperationCanceledException("tile no longer wanted");

            int dataZ = mapping.DataGrid;
            var coverSet = ComputeCoverSet(displayZ, displayX, displayY, dataZ, outputSize, margin);

            var dataTiles = new List<DataTileContext>();
            foreach (var idx in coverSet)
            {
                byte[] bytes;
                using (PerfCounters.Time("Tile/Store", onUiThread: false))
                    bytes = tileStore.GetBr4Bytes(dataZ, idx.X, idx.Y);
                if (bytes == null) continue;

                // A data tile serves a 2x2 block of display tiles and is fetched by their neighbours for the margin too, so the same one is decoded
                // by many renders in a row: the decoded result is kept (see ParsedTiles).
                Dictionary<long, List<DecodedFeature>> byType;
                int featureCount;
                if (ParsedTiles.TryGet(bytes, dataZ, out byType, out featureCount))
                {
                    tm.Features += featureCount;
                    tm.CachedParses++;
                }
                else
                {
                    List<BarrelBlock> blocks;
                    long tParse = Stopwatch.GetTimestamp();
                    using (PerfCounters.Time("Tile/Parse", onUiThread: false))
                    {
                        try { blocks = Br4Tile.Load(bytes, dataZ); }
                        catch { continue; } // whole-file decode failure - skip this data tile, not the whole render
                    }
                    tm.ParseTicks += Stopwatch.GetTimestamp() - tParse;

                    long tGroup = Stopwatch.GetTimestamp();
                    byType = new Dictionary<long, List<DecodedFeature>>();
                    featureCount = 0;
                    foreach (var block in blocks)
                    {
                        foreach (var f in block.Features)
                        {
                            if (!byType.TryGetValue(f.TypeId, out var list))
                            {
                                list = new List<DecodedFeature>();
                                byType[f.TypeId] = list;
                            }
                            list.Add(f);
                            featureCount++;
                        }
                    }
                    tm.Features += featureCount;
                    tm.GroupTicks += Stopwatch.GetTimestamp() - tGroup;
                    ParsedTiles.Put(bytes, dataZ, byType, featureCount);
                }
                if (byType.Count == 0) continue;
                tm.DataTiles++;

                dataTiles.Add(new DataTileContext
                {
                    Transform = new TileTransform(displayZ, displayX, displayY, dataZ, idx.X, idx.Y, outputSize, margin),
                    FeaturesByTypeId = byType,
                });
            }

            if (Aborting(0.0)) throw new OperationCanceledException("tile no longer wanted");
            sink = sinkFactory != null ? sinkFactory(buffer) : new PixelBufferSink(buffer);

            // Paint order = mapping.Entries, literally, per BR4-FORMAT-SPEC.md section 11.3.
            // Deliberately NOT gated behind dataTiles.Count>0 - very low zooms (e.g. z2) have a
            // mapping made ENTIRELY of <rl> raster-background entries and zero <m> vector
            // entries, so a real, intentional tile there has no vector data tiles at all.
            bool rasterDrawn = false;
            int entryIndex = 0;
            int entryCount = Math.Max(1, mapping.Entries.Count);
            foreach (var entry in mapping.Entries)
            {
                if (AbortCheck != null && (entryIndex & 7) == 0 && Aborting(entryIndex / (double)entryCount))
                {
                    sink.Finish(outputSize);        // releases what the sink holds (the GPU lock)
                    throw new OperationCanceledException("tile no longer wanted");
                }
                if (entry is RasterLayerDrawEntry rlEntry)
                {
                    long tBg = Stopwatch.GetTimestamp();
                    using (PerfCounters.Time("Tile/Raster/Background", onUiThread: false))
                        if (DrawRasterLayer(rlEntry, style, tileStore, imageDecoder, displayZ, displayX, displayY, buffer, outputSize))
                            rasterDrawn = true;
                    tm.BackgroundTicks += Stopwatch.GetTimestamp() - tBg;
                    entryIndex++;
                    continue;
                }
                if (!(entry is SymbolizerDrawEntry symEntry)) { entryIndex++; continue; }
                long typeId = symEntry.TypeId;
                string bucket = SymbolizerBucket(symEntry.Symbolizer);
                long tDraw = Stopwatch.GetTimestamp();
                using (PerfCounters.Time(bucket, onUiThread: false))
                {
                    foreach (var dt in dataTiles)
                    {
                        if (!dt.FeaturesByTypeId.TryGetValue(typeId, out var feats)) continue;
                        DrawFeatures(feats, symEntry.Symbolizer, dt.Transform, sink, tileStore, imageDecoder, sprites, labels, markerPlacements, entryIndex, displayX, displayY, outputSize, margin, scale);
                    }
                }
                tm.Draw[DrawBucketIndex(symEntry.Symbolizer)] += Stopwatch.GetTimestamp() - tDraw;
                entryIndex++;
            }

            // "Real content" now means either real vector features OR a real raster
            // background image actually found and drawn - both are genuine tile content, not
            // a placeholder, and neither should be discarded by a caller's ancestor/descendant
            // fallback logic the way a pure-background-colour result should be.
            hasData = dataTiles.Count > 0 || rasterDrawn;

            long tFinish = Stopwatch.GetTimestamp();
            using (PerfCounters.Time("Tile/Crop", onUiThread: false))
            {
                int[] result = sink.Finish(outputSize);
                tm.FinishTicks = Stopwatch.GetTimestamp() - tFinish;
                return result;
            }
        }

        private static int DrawBucketIndex(Symbolizer sym)
        {
            if (sym is TextSymbolizer) return 0;
            if (sym is MarkersSymbolizer) return 1;
            if (sym is PolygonPatternSymbolizer) return 2;
            if (sym is LineSymbolizer) return 3;
            if (sym is CircleSymbolizer) return 4;
            if (sym is PolygonSymbolizer || sym is BuildingSymbolizer) return 5;
            return 6;
        }

        /// <summary>Every data tile at dataZ overlapping this display tile's pixel footprint
        /// PLUS a margin on each side (so features clipped at a data-tile edge draw correctly
        /// from both sides and seams close) - usually 1 tile, up to 4 near a data-tile
        /// corner.</summary>
        /// <summary>Asked now and then during a render on THIS thread (with how far it got, 0..1): true stops it with an
        /// <see cref="OperationCanceledException"/>. Lets the host give up a tile the view has moved far away from. Null = never.</summary>
        [ThreadStatic] public static Func<double, bool> AbortCheck;

        private static bool Aborting(double progress)
        {
            Func<double, bool> check = AbortCheck;
            return check != null && check(progress);
        }

        /// <summary>The source data tiles a render of this display tile reads (zoom <paramref name="dataZ"/>; x, y pairs into the lists) - so a host
        /// can download them ahead of the render. False when the style has no data for this zoom.</summary>
        public static bool SourceTilesFor(MapStyle style, int displayZ, int displayX, int displayY, float scale, out int dataZ, List<long> xs, List<long> ys)
        {
            dataZ = 0;
            var mapping = style.GetMapping(displayZ);
            if (mapping == null) return false;
            dataZ = mapping.DataGrid;
            int outputSize = (int)Math.Round(OutputSize * scale);
            foreach (var idx in ComputeCoverSet(displayZ, displayX, displayY, dataZ, outputSize, Margin * scale)) { xs.Add(idx.X); ys.Add(idx.Y); }
            return true;
        }

        private static List<TileIndex> ComputeCoverSet(int displayZ, int displayX, int displayY, int dataZ, int outputSize, float margin)
        {
            double scaleDown = Math.Pow(2, dataZ - displayZ); // data-tile units per display-pixel-range endpoint; <=1 typically since dataZ<=displayZ
            double xLo = (displayX + (-margin) / (double)outputSize) * scaleDown;
            double xHi = (displayX + (outputSize + margin) / (double)outputSize) * scaleDown;
            double yLo = (displayY + (-margin) / (double)outputSize) * scaleDown;
            double yHi = (displayY + (outputSize + margin) / (double)outputSize) * scaleDown;

            long xFrom = (long)Math.Floor(xLo), xTo = (long)Math.Floor(xHi);
            long yFrom = (long)Math.Floor(yLo), yTo = (long)Math.Floor(yHi);

            var result = new List<TileIndex>();
            for (long tx = xFrom; tx <= xTo; tx++)
                for (long ty = yFrom; ty <= yTo; ty++)
                    result.Add(new TileIndex { X = tx, Y = ty });
            return result;
        }

        /// <summary>Perf bucket name for one symbolizer entry - see the entry loop's
        /// PerfCounters.Time wrap. One scope per ENTRY (not per feature) - mapping.Entries is
        /// bounded (hundreds at most) so this granularity is cheap and still tells apart the
        /// tile pipeline's real cost centres (fill/stroke/sprite/pattern/text) instead of
        /// lumping the whole render into one opaque number.</summary>
        private static string SymbolizerBucket(Symbolizer sym)
        {
            if (sym is TextSymbolizer) return "Tile/Labels";
            if (sym is MarkersSymbolizer) return "Tile/Raster/Sprite";
            if (sym is PolygonPatternSymbolizer) return "Tile/Raster/Pattern";
            if (sym is LineSymbolizer) return "Tile/Raster/Stroke";
            if (sym is CircleSymbolizer) return "Tile/Raster/Circle";
            if (sym is PolygonSymbolizer || sym is BuildingSymbolizer) return "Tile/Raster/Fill";
            return "Tile/Raster/Other";
        }

        private static void DrawFeatures(List<DecodedFeature> feats, Symbolizer sym, TileTransform xform, ITileDrawSink sink,
            ITileStore tileStore, IImageDecoder imageDecoder, Dictionary<string, SpriteImage> sprites, List<LabelCandidate> labels, List<MarkerPlacement> markerPlacements,
            int drawOrderIndex, int displayX, int displayY, int outputSize, float margin, float scale)
        {
            // A data tile is usually coarser than the display tile (dataGrid = z-1: one data tile spans 2x2 display tiles) and the neighbouring data
            // tiles are fetched only for the margin, so most of their features lie entirely outside this buffer. Every draw below is skipped when its
            // transformed bounding box (plus what the stroke / shadow can add) cannot touch the buffer - the result is pixel-identical, and each
            // skipped feature saves a Direct2D geometry (several COM calls) on the GPU path or a whole rasterised path on the CPU one.
            float bufSize = outputSize + 2f * margin;
            if (sym is PolygonSymbolizer poly)
            {
                foreach (var f in feats)
                    if (f.Geometry is PolygonGeometry pg)
                        DrawPolygon(pg, poly.Fill, poly.FillOpacity, xform, sink, bufSize);
            }
            else if (sym is BuildingSymbolizer bld)
            {
                foreach (var f in feats)
                    if (f.Geometry is PolygonGeometry pg)
                        DrawBuilding(pg, bld, xform, sink, scale, bufSize);
            }
            else if (sym is LineSymbolizer line)
            {
                // Every visible line of this symbolizer in this data tile goes to the sink in ONE call, so a GPU sink can stroke them as one geometry.
                var lines = new List<List<Vec2>>();
                var offsets = new List<float>();
                foreach (var f in feats)
                    if (f.Geometry is MultiLineGeometry ml)
                        CollectLines(ml, line, line.OffsetExpr.Evaluate(f.Attributes) * scale, xform, scale, bufSize, lines, offsets);
                if (lines.Count > 0) DrawLines(lines, offsets, line, sink, scale);
            }
            else if (sym is CircleSymbolizer circle)
            {
                foreach (var f in feats)
                    if (f.Geometry is PointGeometry pt)
                        DrawCircle(pt, circle, xform, sink, scale, bufSize);
            }
            else if (sym is MarkersSymbolizer markers)
            {
                // Only the spacing-bearing (path-following) case belongs here - see the
                // Context section on why the ~11 point-anchored markers are Phase 6's, not
                // this method's, territory. Not routed through the seam - see ITileDrawSink's
                // doc comment on why line-marker placement stays a Buffer escape-hatch user.
                if (markers.Spacing == null) return;
                var sprite = GetSprite(markers.ImgSrc, tileStore, imageDecoder, sprites);
                if (sprite == null) return;
                foreach (var f in feats)
                {
                    if (!(f.Geometry is MultiLineGeometry ml)) continue;
                    float offset = markers.OffsetExpr.Evaluate(f.Attributes) * scale;
                    foreach (var line2 in ml.Lines)
                    {
                        if (line2.Count < 2) continue;
                        var pts = new List<Vec2>(line2.Count);
                        foreach (var p in line2) pts.Add(xform.Apply(p));
                        // Report each blitted sprite in GLOBAL display-tile pixel space (same
                        // convention as Line labels' Polyline: local = buffer - Margin, then
                        // + display*outputSize) so the label pass can use them as obstacles.
                        LineMarkerPlacer.PlaceAlongLine(pts, markers, offset, sprite, sink.Buffer,
                            markerPlacements,
                            displayX * outputSize - margin,
                            displayY * outputSize - margin,
                            scale);
                    }
                }
            }
            else if (sym is PolygonPatternSymbolizer pattern)
            {
                // Not routed through the seam - see ITileDrawSink's doc comment on why
                // pattern fill stays a Buffer escape-hatch user.
                var sprite = GetSprite(pattern.ImgSrc, tileStore, imageDecoder, sprites);
                if (sprite == null) return;
                foreach (var f in feats)
                {
                    if (!(f.Geometry is PolygonGeometry pg)) continue;
                    PathBuilder path = BuildPolygonPath(pg, xform, bufSize, 0f);
                    if (path == null) continue;
                    PatternFiller.Fill(path, FillRule.EvenOdd, sprite, pattern.Width * scale, pattern.Height * scale, sink.Buffer);
                }
            }
            else if (sym is TextSymbolizer text)
            {
                // Upright engine: Point-geometry features (city/POI names, house numbers).
                // Curved engine: Line-geometry features (road/river/trail names, Phase 6c).
                // Polygon-geometry text (region/mountain-range names) is not handled by either
                // branch yet - a real, honest gap, not silently mis-routed. Nothing is drawn
                // into `buffer` here at all in EITHER case: text is placed and drawn in screen
                // space by the caller (MapRender.TestApp's label pass), not baked into the
                // tile bitmap - collecting candidates is all this method does.
                foreach (var f in feats)
                {
                    string resolved = text.Template.Resolve(f.Attributes);
                    if (resolved == null) continue;

                    if (text.ShieldImgSrc != null)
                    {
                        DrawShield(f, text, resolved, xform, sink, tileStore, imageDecoder, sprites, labels, drawOrderIndex, displayX, displayY, outputSize, margin, scale);
                        continue;
                    }

                    if (f.Geometry is PointGeometry pt)
                    {
                        // ComputeCoverSet intentionally over-fetches data tiles (coarser
                        // dataZoom tiles commonly span a much bigger area than this one
                        // display tile), so a real feature's anchor can legitimately transform
                        // to somewhere far outside this tile's own footprint - the display
                        // tile that actually contains it will collect its own copy
                        // independently, the same way an out-of-bounds polygon/line already
                        // just doesn't rasterize any visible pixels after CropCenter. Skip
                        // those rather than handing the caller wildly-offscreen candidates.
                        Vec2 anchor = xform.Apply(pt.Point);
                        if (anchor.X < 0 || anchor.X > outputSize + 2 * margin ||
                            anchor.Y < 0 || anchor.Y > outputSize + 2 * margin)
                            continue;

                        labels.Add(new LabelCandidate
                        {
                            Kind = LabelGeometryKind.Point,
                            Text = resolved,
                            FaceName = text.FaceName,
                            Size = text.Size * scale,
                            Fill = text.Fill,
                            HaloFill = text.HaloFill,
                            HaloRadius = text.HaloRadius * scale,
                            WrapWidth = text.WrapWidth * scale,
                            VerticalAlignment = text.VerticalAlignment,
                            HorizontalAlignment = text.HorizontalAlignment,
                            JustifyAlignment = text.JustifyAlignment,
                            X = anchor.X - margin + text.Dx.Evaluate(f.Attributes) * scale,
                            Y = anchor.Y - margin + text.Dy.Evaluate(f.Attributes) * scale,
                            Margin = text.Margin * scale,
                            DrawOrderIndex = drawOrderIndex,
                        });
                    }
                    else if (f.Geometry is MultiLineGeometry ml)
                    {
                        foreach (var linePts in ml.Lines)
                        {
                            if (linePts.Count < 2) continue;

                            // GLOBAL display-tile pixel space (displayX*OutputSize + local),
                            // NOT this tile's own 0..OutputSize local space - a continuous,
                            // stable coordinate system across every display tile at this zoom,
                            // so a fragment from a neighboring tile can be matched/merged by
                            // endpoint proximity regardless of which tile it was decoded from.
                            // See RENDERER-PLAN.md's Phase 6d/7 implementation plan, Stage B5,
                            // and LineAssembler's doc comment for the merge step that consumes
                            // this. Point-kind X/Y (above) deliberately stays LOCAL - only line
                            // labels need cross-tile assembly.
                            var screenPoly = new List<Vec2>(linePts.Count);
                            bool anyInBounds = false;
                            double length = 0;
                            Vec2? prevLocal = null;
                            foreach (var p in linePts)
                            {
                                Vec2 sp = xform.Apply(p);
                                Vec2 local = new Vec2(sp.X - margin, sp.Y - margin);
                                screenPoly.Add(new Vec2(local.X + displayX * outputSize, local.Y + displayY * outputSize));
                                if (local.X >= -margin && local.X <= outputSize + margin &&
                                    local.Y >= -margin && local.Y <= outputSize + margin)
                                    anyInBounds = true;
                                if (prevLocal.HasValue) length += (local - prevLocal.Value).Length();
                                prevLocal = local;
                            }
                            // Same "over-fetched, entirely outside this tile" skip as the Point
                            // case above, plus a minimum-length floor - a 3px line fragment at
                            // a data-tile seam can never fit even one character legibly, no
                            // point handing it to the curved placer.
                            if (!anyInBounds || length < 20) continue;

                            labels.Add(new LabelCandidate
                            {
                                Kind = LabelGeometryKind.Line,
                                Text = resolved,
                                FaceName = text.FaceName,
                                Size = text.Size * scale,
                                Fill = text.Fill,
                                HaloFill = text.HaloFill,
                                HaloRadius = text.HaloRadius * scale,
                                Polyline = screenPoly,
                                // MaxCharAngleDelta is a DEGREES value, not a pixel length -
                                // deliberately NOT scaled (PHONE-TILE-SCALE-PLAN.md's own flag).
                                MaxCharAngleDeltaDegrees = text.MaxCharAngleDelta,
                                Spacing = text.Spacing * scale,
                                RepeatDistance = text.RepeatDistance * scale,
                                PerpendicularOffset = text.Dy.Evaluate(f.Attributes) * scale,
                                Margin = text.Margin * scale,
                                DrawOrderIndex = drawOrderIndex,
                            });
                        }
                    }
                }
            }
            // SkippedSymbolizer (shield): Phase 6b - intentionally no-op here rather than
            // throwing, an unhandled symbolizer just doesn't draw yet.
        }

        /// <summary>A shield (&lt;shieldsymbolizer&gt;: the ski-run and road numbers) is a sprite plate with a centred label on it. The plate is
        /// baked into the tile like a line marker (along a line every ShieldSpacing pixels, or at a point); the number is an ordinary upright label
        /// candidate at the same spot, so it is placed, collided and drawn by the same text engine as every other label.</summary>
        private static void DrawShield(DecodedFeature f, TextSymbolizer text, string resolved, TileTransform xform, ITileDrawSink sink,
            ITileStore tileStore, IImageDecoder imageDecoder, Dictionary<string, SpriteImage> sprites, List<LabelCandidate> labels,
            int drawOrderIndex, int displayX, int displayY, int outputSize, float margin, float scale)
        {
            SpriteImage sprite = GetSprite(text.ShieldImgSrc, tileStore, imageDecoder, sprites);
            if (sprite == null) return;

            Action<float, float> addLabel = (x, y) => labels.Add(new LabelCandidate
            {
                Kind = LabelGeometryKind.Point,
                Text = resolved,
                FaceName = text.FaceName,
                Size = text.Size * scale,
                Fill = text.Fill,
                HaloFill = text.HaloFill,
                HaloRadius = text.HaloRadius * scale,
                VerticalAlignment = "middle",
                HorizontalAlignment = "middle",
                JustifyAlignment = "center",
                X = x,
                Y = y,
                Margin = 0f,
                DrawOrderIndex = drawOrderIndex,
            });

            if (f.Geometry is PointGeometry pt)
            {
                Vec2 anchor = xform.Apply(pt.Point);
                if (anchor.X < 0 || anchor.X > outputSize + 2 * margin || anchor.Y < 0 || anchor.Y > outputSize + 2 * margin) return;
                float fit = text.ShieldWidth > 0f && sprite.Width > 0 ? text.ShieldWidth / sprite.Width : 1f;
                SpriteBlitter.Blit(sink.Buffer, sprite, anchor, fit * SpriteKeyParser.ParseScale(text.ShieldTransform) * scale, 0f);
                addLabel(anchor.X - margin, anchor.Y - margin);
            }
            else if (f.Geometry is MultiLineGeometry ml)
            {
                var plate = new MarkersSymbolizer
                {
                    ImgSrc = text.ShieldImgSrc,
                    Width = text.ShieldWidth,
                    Height = text.ShieldHeight,
                    Spacing = text.ShieldSpacing > 0f ? text.ShieldSpacing : 300f,
                    DirectionAuto = false,
                    Transform = text.ShieldTransform,
                };
                foreach (var line in ml.Lines)
                {
                    if (line.Count < 2) continue;
                    var pts = new List<Vec2>(line.Count);
                    foreach (var p in line) pts.Add(xform.Apply(p));
                    var placed = new List<MapRender.Label.MarkerPlacement>();
                    LineMarkerPlacer.PlaceAlongLine(pts, plate, 0f, sprite, sink.Buffer, placed, displayX * outputSize - margin, displayY * outputSize - margin, scale);
                    foreach (var m in placed)
                    {
                        float lx = m.Center.X - displayX * outputSize, ly = m.Center.Y - displayY * outputSize;
                        // Only inside this tile: the neighbouring tile adds its own, so a plate is not labelled twice.
                        if (lx < 0 || lx >= outputSize || ly < 0 || ly >= outputSize) continue;
                        addLabel(lx, ly);
                    }
                }
            }
        }

        /// <summary>First half of Phase 4: draws a &lt;rl&gt; raster-background reference (e.g.
        /// background-common at z2-6, background-base at z7-20 - see RasterLayer's doc
        /// comment for why "online" sources like hillshadeAndSlopeLayer/panoLayer/katastr/
        /// overlay are naturally skipped here rather than needing an explicit exclusion).
        /// Returns true if it actually drew something (a real image, not a no-op), so the
        /// caller can factor that into hasData.</summary>
        private static bool DrawRasterLayer(RasterLayerDrawEntry entry, MapStyle style, ITileStore tileStore, IImageDecoder imageDecoder, int displayZ, int displayX, int displayY, PixelBuffer buffer, int outputSize)
        {
            if (tileStore == null || imageDecoder == null) return false;
            if (!style.RasterLayers.TryGetValue(entry.Name, out var layer)) return false;
            if (!layer.SourcesByZoom.TryGetValue(displayZ, out var source)) return false; // no source at this zoom - e.g. background-common has none past z6
            if (source.Type != "resf" || source.Path == null) return false; // online source - not fetchable offline

            int levelDiff = displayZ - source.DataZoom; // >=0 in every real source seen so far
            if (levelDiff < 0) return false; // defensive - a coarser display zoom than its own data would invert the crop math below

            int n = 1 << levelDiff;
            long dataX = displayX >> levelDiff;
            long dataY = displayY >> levelDiff;
            long subX = displayX - (dataX << levelDiff);
            long subY = displayY - (dataY << levelDiff);

            byte[] bytes = tileStore.GetRasterLayerBytes(source.Path, source.DataZoom, dataX, dataY);
            if (bytes == null) return false;

            SpriteImage img;
            long tDec = Stopwatch.GetTimestamp();
            try { img = imageDecoder.Decode(bytes); }
            catch { return false; }
            NoteDecode(tDec);
            if (img == null || img.Width <= 0 || img.Height <= 0) return false;

            BlitRasterBackground(buffer, img, (int)subX, (int)subY, n, outputSize);
            return true;
        }

        /// <summary>Crops the (subX,subY) sub-block (out of an n x n grid) from a raster
        /// image that may be a different native resolution than OutputSize, and
        /// nearest-neighbor scales it to exactly fill the buffer's OutputSize x OutputSize
        /// crop region - opaque, replacing whatever was drawn there (the raster background is
        /// always the first thing a mapping draws, per real paint order). n=1 (levelDiff=0,
        /// e.g. background-common) degenerates to a plain whole-image scale-to-fit, no crop -
        /// the same formula handles both cases without a separate code path. Uses float math
        /// throughout rather than integer division specifically so an extreme n (a display
        /// zoom many levels above its raster source's own dataZoom, e.g. background-base at
        /// z20 with dataZoom 5) can't divide-by-zero or truncate a sub-block to 0 - it just
        /// samples the same handful of source pixels repeatedly, which is the geometrically
        /// correct (if extremely blurry) result for that regime anyway.</summary>
        private static void BlitRasterBackground(PixelBuffer buffer, SpriteImage img, int subX, int subY, int n, int outputSize)
        {
            double srcBlockW = (double)img.Width / n;
            double srcBlockH = (double)img.Height / n;
            int originX = buffer.OriginX, originY = buffer.OriginY;

            for (int py = 0; py < outputSize; py++)
            {
                int srcY = Clamp((int)(subY * srcBlockH + py * srcBlockH / outputSize), 0, img.Height - 1);
                for (int px = 0; px < outputSize; px++)
                {
                    int srcX = Clamp((int)(subX * srcBlockW + px * srcBlockW / outputSize), 0, img.Width - 1);
                    int p = img.Pixels[srcY * img.Width + srcX];
                    byte a = (byte)(p >> 24), r = (byte)(p >> 16), g = (byte)(p >> 8), b = (byte)p;
                    buffer.BlendPixel(originX + px, originY + py, r, g, b, a);
                }
            }
        }

        private static void NoteDecode(long startTicks)
        {
            RenderTimings tm = LastTimings;
            if (tm == null) return;
            tm.DecodeTicks += Stopwatch.GetTimestamp() - startTicks;
            tm.DecodeCount++;
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        /// <summary>Fetch+decode+cache a sprite by a symbolizer's raw imgSrc. Returns null
        /// (never throws) if the key can't be parsed, the store has no bytes for it, or
        /// imageDecoder/tileStore are null - callers already treat "no sprite" as "don't draw
        /// this entry" rather than a hard failure, matching every other missing-data path in
        /// this renderer.</summary>
        private static SpriteImage GetSprite(string imgSrc, ITileStore tileStore, IImageDecoder imageDecoder, Dictionary<string, SpriteImage> cache)
        {
            if (tileStore == null || imageDecoder == null) return null;
            string key = SpriteKeyParser.ParseKey(imgSrc);
            if (key == null) return null;
            if (cache.TryGetValue(key, out var cached)) return cached;

            SpriteImage sprite = null;
            byte[] bytes = tileStore.GetSpriteBytes(key);
            if (bytes != null)
            {
                long tDec = Stopwatch.GetTimestamp();
                try { sprite = imageDecoder.Decode(bytes); }
                catch { sprite = null; }
                NoteDecode(tDec);
            }
            cache[key] = sprite;
            return sprite;
        }

        private static void DrawPolygon(PolygonGeometry pg, uint fill, float opacity, TileTransform xform, ITileDrawSink sink, float bufSize)
        {
            PathBuilder path = BuildPolygonPath(pg, xform, bufSize, 0f);
            if (path == null) return;
            // Even-odd, not non-zero: ring winding convention (CW exterior/CCW hole, or the
            // reverse) was never confirmed - BR4-FORMAT-SPEC.md section 6.9/10. Even-odd gets
            // holes right regardless of which convention the real encoder used.
            sink.FillPath(path, FillRule.EvenOdd, fill, opacity);
        }

        /// <summary>Shadow copy offset underneath the fill, per BuildingSymbolizer's
        /// shadow-angle/shadow-length. UNVERIFIED assumption, flagged rather than silently
        /// guessed: shadow-angle is treated as a compass bearing (0=north, clockwise) - the
        /// real convention was never confirmed against an actual render, and this symbolizer
        /// is rare enough (3 of 11698 total) that it wasn't worth blocking on. Revisit once
        /// there's a real screenshot to compare against.</summary>
        private static void DrawBuilding(PolygonGeometry pg, BuildingSymbolizer sym, TileTransform xform, ITileDrawSink sink, float scale, float bufSize)
        {
            double angleRad = sym.ShadowAngleDegrees * Math.PI / 180.0;
            float shadowLength = sym.ShadowLength * scale;
            var shadowOffset = new Vec2((float)Math.Sin(angleRad) * shadowLength, -(float)Math.Cos(angleRad) * shadowLength);

            // The fill and its shadow are the same outline shifted by shadowLength, so one bounding box (padded by that) decides both.
            PathBuilder path = BuildPolygonPath(pg, xform, bufSize, shadowLength + 1f);
            if (path == null) return;

            var shadowPath = new PathBuilder();
            foreach (var contour in path.Contours)
            {
                var shifted = new List<Vec2>(contour.Count);
                foreach (var p in contour) shifted.Add(p + shadowOffset);
                shadowPath.AddContour(shifted);
            }
            sink.FillPath(shadowPath, FillRule.EvenOdd, 0xFF000000u, sym.FillOpacity * 0.5f);
            sink.FillPath(path, FillRule.EvenOdd, sym.Fill, sym.FillOpacity);
        }

        /// <summary>One StrokePolyline call per line, dash array (if any) passed straight
        /// through - see ITileDrawSink's doc comment for why dashing moved behind the sink
        /// instead of happening here (a GPU sink dashes natively, one geometry per line rather
        /// than one per dash segment).</summary>
        private static void DrawLines(List<List<Vec2>> lines, List<float> offsets, LineSymbolizer sym, ITileDrawSink sink, float scale)
        {
            // sym is shared/cached across every tile render at every zoom - never mutated here;
            // scale is applied to fresh local copies only (PHONE-TILE-SCALE-PLAN.md Design #1).
            float[] dashArray = sym.DashArray;
            if (scale != 1f && dashArray != null)
            {
                var scaledDash = new float[dashArray.Length];
                for (int i = 0; i < dashArray.Length; i++) scaledDash[i] = dashArray[i] * scale;
                dashArray = scaledDash;
            }
            sink.StrokePolylines(lines, offsets, sym.StrokeWidth * scale, sym.RoundCap, sym.RoundJoin, sym.Stroke, sym.StrokeOpacity, dashArray);
        }

        /// <summary>Transforms one feature's lines into buffer pixels and appends those that can reach the buffer (with their sideways offset).</summary>
        private static void CollectLines(MultiLineGeometry ml, LineSymbolizer sym, float offset, TileTransform xform, float scale, float bufSize,
            List<List<Vec2>> outLines, List<float> outOffsets)
        {
            // Room a stroke can reach beyond its centre line: half the width (x2 for miter spikes and caps), the sideways offset, a pixel of AA.
            float pad = sym.StrokeWidth * scale * 2f + Math.Abs(offset) + 2f;
            foreach (var line in ml.Lines)
            {
                if (line.Count < 2) continue;
                var pts = new List<Vec2>(line.Count);
                float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                foreach (var p in line)
                {
                    Vec2 v = xform.Apply(p);
                    pts.Add(v);
                    if (v.X < minX) minX = v.X;
                    if (v.X > maxX) maxX = v.X;
                    if (v.Y < minY) minY = v.Y;
                    if (v.Y > maxY) maxY = v.Y;
                }
                if (OutsideBuffer(minX, minY, maxX, maxY, bufSize, pad)) continue;
                outLines.Add(pts);
                outOffsets.Add(offset);
            }
        }

        /// <summary>Outline drawn as a slightly-larger disc underneath the main one (an
        /// annulus via two fills) rather than a true closed-loop stroke - CircleSymbolizer is
        /// used only 103 times and building a closed-loop-aware Stroker path just for this
        /// wasn't worth it yet; revisit if a real render shows this looking wrong.</summary>
        private static void DrawCircle(PointGeometry pt, CircleSymbolizer sym, TileTransform xform, ITileDrawSink sink, float scale, float bufSize)
        {
            Vec2 center = xform.Apply(pt.Point);
            float radius = sym.Radius * scale;
            float reach = radius + sym.OutlineWidth * scale + 1f;
            if (OutsideBuffer(center.X, center.Y, center.X, center.Y, bufSize, reach)) return;
            if (sym.OutlineColor.HasValue && sym.OutlineWidth > 0f)
            {
                var outline = new PathBuilder();
                outline.AddCircle(center, radius + sym.OutlineWidth * scale);
                sink.FillPath(outline, FillRule.NonZero, sym.OutlineColor.Value, 1f);
            }
            var fill = new PathBuilder();
            fill.AddCircle(center, radius);
            sink.FillPath(fill, FillRule.NonZero, sym.Color, 1f);
        }

        /// <summary>True when a box cannot touch the [0, bufSize) buffer even after growing by <paramref name="pad"/>. NaN coordinates compare false, so a
        /// degenerate feature is drawn as before rather than silently dropped.</summary>
        private static bool OutsideBuffer(float minX, float minY, float maxX, float maxY, float bufSize, float pad)
        {
            return maxX < -pad || maxY < -pad || minX > bufSize + pad || minY > bufSize + pad;
        }

        /// <summary>All rings of a polygon as one path in buffer pixels, or null when the polygon lies entirely outside the buffer (its holes can only
        /// remove area from it, so a polygon whose outline is outside draws nothing inside).</summary>
        private static PathBuilder BuildPolygonPath(PolygonGeometry pg, TileTransform xform, float bufSize, float pad)
        {
            var path = new PathBuilder();
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (var ring in pg.Rings)
            {
                var contour = new List<Vec2>(ring.Count);
                foreach (var p in ring)
                {
                    Vec2 v = xform.Apply(p);
                    contour.Add(v);
                    if (v.X < minX) minX = v.X;
                    if (v.X > maxX) maxX = v.X;
                    if (v.Y < minY) minY = v.Y;
                    if (v.Y > maxY) maxY = v.Y;
                }
                path.AddContour(contour);
            }
            if (path.Contours.Count > 0 && OutsideBuffer(minX, minY, maxX, maxY, bufSize, pad)) return null;
            return path;
        }

        private static void AddRingContour(PathBuilder path, List<LocalPoint> ring, TileTransform xform)
        {
            var contour = new List<Vec2>(ring.Count);
            foreach (var p in ring) contour.Add(xform.Apply(p));
            path.AddContour(contour);
        }
    }
}
