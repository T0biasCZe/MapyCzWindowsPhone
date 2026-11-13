using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MapRender.Platform;
using MapRender.Raster;
using MapRender.Render;
using MapRender.Style;
using MapRender.D3D;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace Br4Decoder
{
    /// <summary>
    /// Test/demo harness: walks every real .br4 sample it can find (testbr4files\
    /// and hajveslezsku\*\har_extracted\), decodes each with Br4Tile, and prints a
    /// summary - feature/typeId counts, coordinate sanity ranges, and any errors.
    /// Also dumps every distinct typeId seen to typeids_seen.txt, for the still-open
    /// cross-check against map_tourist.xml's &lt;m type="..."/&gt; entries.
    /// </summary>
    internal static class Program
    {
        private static readonly Regex ZoomXyRegex = new Regex(@"(\d+)-(-?\d+)-(-?\d+)\.br4$", RegexOptions.IgnoreCase);

        private static void Main(string[] args)
        {
            // The verbose "debugblock" tracing in MapRender.Shared/Br4/*.cs went through
            // Console.WriteLine directly until it was switched to Debug.WriteLine so the same
            // code compiles for the WinRT/wpa81 spike host too (System.Console doesn't exist
            // there - see PHONE-APP-PLAN.md's S8.4/portability notes). Debug.WriteLine is
            // silent on a console app unless something is listening, so wire the console back
            // up here to keep "debugblock" actually visible from the command line.
            System.Diagnostics.Debug.Listeners.Add(new System.Diagnostics.ConsoleTraceListener());

            if (args.Length >= 1 && args[0] == "debug")
            {
                DebugOne(args[1], int.Parse(args[2]));
                return;
            }
            if (args.Length >= 1 && args[0] == "debugblock")
            {
                Trace.VerboseTypeIndex = long.Parse(args[3]);
                DebugOne(args[1], int.Parse(args[2]));
                return;
            }
            if (args.Length >= 1 && args[0] == "style")
            {
                StyleSummary(args.Length >= 2 ? args[1] : null);
                return;
            }
            if (args.Length >= 1 && args[0] == "rastertest")
            {
                RasterTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "rendertile")
            {
                RenderTileTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "spritetest")
            {
                SpriteTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "rendercheck")
            {
                RenderCheck(int.Parse(args[1]), long.Parse(args[2]), long.Parse(args[3]));
                return;
            }
            if (args.Length >= 1 && args[0] == "labeltest")
            {
                LabelTest(int.Parse(args[1]), long.Parse(args[2]), long.Parse(args[3]));
                return;
            }
            if (args.Length >= 1 && args[0] == "labelcodectest")
            {
                LabelCodecTest(int.Parse(args[1]), long.Parse(args[2]), long.Parse(args[3]));
                return;
            }
            if (args.Length >= 1 && args[0] == "routecodectest")
            {
                RouteCodecTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "routereqtest")
            {
                RouteReqTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "routeranktest")
            {
                RouteRankTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "routeparsetest")
            {
                RouteParseTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "poilinetest")
            {
                PoiLineTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "routeprogresstest")
            {
                RouteProgressTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "backpacktest")
            {
                BackpackTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "gpssmoothtest")
            {
                GpsSmoothTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "stopsdump")
            {
                StopsDump();
                return;
            }
            if (args.Length >= 1 && args[0] == "hillshadetest")
            {
                HillshadeTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "hillshadecroptest")
            {
                HillshadeCropTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "flattest")
            {
                string path = args.Length >= 2 ? args[1] : null;
                float lo = args.Length >= 3 ? float.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 0.3f;
                float hi = args.Length >= 4 ? float.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 2.5f;
                FlatDampTest(path, lo, hi);
                return;
            }
            if (args.Length >= 1 && args[0] == "gradstats")
            {
                GradientStats(args.Length >= 2 ? args[1] : null);
                return;
            }
            if (args.Length >= 1 && args[0] == "poidump")
            {
                PoiDump(args[1], int.Parse(args[2]));
                return;
            }
            if (args.Length >= 1 && args[0] == "frpcdump")
            {
                FrpcDump(args[1]);
                return;
            }
            if (args.Length >= 1 && args[0] == "frpcjson")
            {
                FrpcJson(args[1], args.Length >= 3 ? args[2] : null);
                return;
            }
            if (args.Length >= 1 && args[0] == "phototest")
            {
                PhotoBatchTest(args[1], args[2]);
                return;
            }
            if (args.Length >= 1 && args[0] == "poitest")
            {
                PoiTest(args.Length >= 2 ? int.Parse(args[1]) : 17, args.Length >= 3 && args[2] == "online");
                return;
            }
            if (args.Length >= 1 && args[0] == "poilist")
            {
                PoiList(double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture),
                        double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture),
                        int.Parse(args[3]),
                        double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture),
                        double.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture),
                        args.Length >= 7 ? (long?)long.Parse(args[6]) : null);
                return;
            }
            if (args.Length >= 1 && args[0] == "poiagg")
            {
                PoiAggTest(double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture),
                           double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture),
                           int.Parse(args[3]),
                           args.Length >= 5 ? double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : 1520,
                           args.Length >= 6 ? double.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture) : 716);
                return;
            }
            if (args.Length >= 1 && args[0] == "collisiontest")
            {
                CollisionTest();
                return;
            }
            if (args.Length >= 1 && args[0] == "linestitchtest")
            {
                LineStitchTest(int.Parse(args[1]), long.Parse(args[2]), long.Parse(args[3]), long.Parse(args[4]), long.Parse(args[5]));
                return;
            }

            var roots = args.Length > 0
                ? args.ToList()
                : DefaultRoots();

            var files = new List<string>();
            foreach (var root in roots)
            {
                if (!Directory.Exists(root))
                {
                    Console.WriteLine($"(skip, not found: {root})");
                    continue;
                }
                files.AddRange(Directory.GetFiles(root, "*.br4", SearchOption.AllDirectories));
            }
            files = files.Distinct().OrderBy(f => f).ToList();

            Console.WriteLine($"Found {files.Count} .br4 files under {roots.Count} root(s).");
            Console.WriteLine();

            int filesOk = 0, filesFailedOuter = 0, emptyTiles = 0;
            int blocksOk = 0, blocksLeafFailed = 0;
            long totalFeatures = 0;
            var typeIdCounts = new Dictionary<long, long>();
            var geomKindByTypeId = new Dictionary<long, long>();
            var outerFailures = new List<(string file, string message)>();
            var leafFailuresByReason = new Dictionary<string, int>();
            double worstFraction = 0;
            string worstFractionFile = null;

            foreach (var path in files)
            {
                var m = ZoomXyRegex.Match(path);
                if (!m.Success)
                {
                    Console.WriteLine($"  ? {Path.GetFileName(path)} - filename doesn't match {{zoom}}-{{x}}-{{y}}.br4, skipped");
                    continue;
                }
                int zoom = int.Parse(m.Groups[1].Value);

                byte[] bytes;
                try { bytes = File.ReadAllBytes(path); }
                catch (Exception ex) { outerFailures.Add((path, "read failed: " + ex.Message)); filesFailedOuter++; continue; }

                List<BarrelBlock> blocks;
                try
                {
                    blocks = Br4Tile.Load(bytes, zoom);
                }
                catch (Exception ex)
                {
                    outerFailures.Add((path, ex.GetType().Name + ": " + ex.Message));
                    filesFailedOuter++;
                    continue;
                }

                if (blocks.Count == 0) { emptyTiles++; continue; }
                filesOk++;

                double tileSize = Utils.CGeoMath.TileSizeInMercatorsAtZoom(zoom);
                foreach (var block in blocks)
                {
                    if (block.LeafReadError != null)
                    {
                        blocksLeafFailed++;
                        string reason = block.LeafReadError.Message;
                        // Collapse "data block type index N out of range (have M item types)"
                        // style messages (N/M vary per file) into one bucket for the summary.
                        reason = Regex.Replace(reason, @"\d+", "N");
                        leafFailuresByReason.TryGetValue(reason, out int rc);
                        leafFailuresByReason[reason] = rc + 1;
                        continue;
                    }
                    blocksOk++;
                    foreach (var dbErr in block.DataBlockErrors)
                    {
                        string reason = Regex.Replace(dbErr.Error.Message, @"\d+", "N");
                        leafFailuresByReason.TryGetValue(reason, out int rc);
                        leafFailuresByReason[reason] = rc + 1;
                    }
                    totalFeatures += block.Features.Count;
                    foreach (var f in block.Features)
                    {
                        typeIdCounts.TryGetValue(f.TypeId, out long c);
                        typeIdCounts[f.TypeId] = c + 1;

                        long geomKind = f.Geometry is PointGeometry ? 0 : f.Geometry is PolygonGeometry ? 1 : f.Geometry is MultiLineGeometry ? 2 : -1;
                        geomKindByTypeId[f.TypeId] = geomKind;

                        // Sanity check: every coordinate should land within roughly
                        // [0, tileSize] of the tile's own origin (CTileMath's scale
                        // maps [0, 2^bitsPerCoord] -> [0, tileSize] with no offset).
                        // A small overshoot is expected right at tile edges; a wild
                        // one means something's decoded wrong.
                        foreach (var pt in AllPoints(f.Geometry))
                        {
                            double frac = System.Math.Max(System.Math.Abs(pt.X), System.Math.Abs(pt.Y)) / tileSize;
                            if (frac > worstFraction)
                            {
                                worstFraction = frac;
                                worstFractionFile = $"{Path.GetFileName(path)} typeId={f.TypeId} pt=({pt.X:F1},{pt.Y:F1}) tileSize={tileSize:F1}";
                            }
                        }
                    }
                }
            }

            Console.WriteLine($"Files: header/schema OK = {filesOk}   empty-tile sentinels = {emptyTiles}   failed before any block parsed = {filesFailedOuter}");
            Console.WriteLine($"Blocks: fully decoded = {blocksOk}   leaf-data failed (see below) = {blocksLeafFailed}");
            Console.WriteLine($"Total features decoded: {totalFeatures}");
            Console.WriteLine($"Distinct typeIds seen: {typeIdCounts.Count}");
            Console.WriteLine($"Worst coord/tileSize fraction seen: {worstFraction:F3} (in {worstFractionFile}) - should be close to/under 1.0");
            Console.WriteLine();

            if (outerFailures.Count > 0)
            {
                Console.WriteLine($"--- File-level failures (showing up to 20 of {outerFailures.Count}) ---");
                foreach (var (file, msg) in outerFailures.Take(20))
                    Console.WriteLine($"  {Path.GetFileName(file)}: {msg}");
                Console.WriteLine();
            }

            if (leafFailuresByReason.Count > 0)
            {
                Console.WriteLine("--- Block-level (leaf-data) failure reasons ---");
                foreach (var kv in leafFailuresByReason.OrderByDescending(kv => kv.Value))
                    Console.WriteLine($"  {kv.Value,5}x  {kv.Key}");
                Console.WriteLine();
            }

            Console.WriteLine("--- Top 20 typeIds by feature count ---");
            foreach (var kv in typeIdCounts.OrderByDescending(kv => kv.Value).Take(20))
            {
                string kind = geomKindByTypeId.TryGetValue(kv.Key, out long gk) ? GeomKindName(gk) : "?";
                Console.WriteLine($"  typeId {kv.Key,6}  ({kind,-7})  {kv.Value} features");
            }

            string outPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "typeids_seen.txt");
            File.WriteAllLines(outPath, typeIdCounts.OrderBy(kv => kv.Key)
                .Select(kv => $"{kv.Key}\t{GeomKindName(geomKindByTypeId[kv.Key])}\t{kv.Value}"));
            Console.WriteLine();
            Console.WriteLine($"Full typeId list written to {outPath}");
        }

        private static void DebugOne(string path, int zoom)
        {
            var raw = File.ReadAllBytes(path);
            var outer = OuterContainer.Split(raw);
            Console.WriteLine($"outer kind={outer.Kind} blocks={outer.Blocks.Length}");

            for (int bi = 0; bi < outer.Blocks.Length; bi++)
            {
                Console.WriteLine($"=== block {bi}, {outer.Blocks[bi].Length} bytes ===");
                var bs = new BitStream(outer.Blocks[bi]);
                ulong innerVersion = bs.ReadVarUInt();
                ulong bodyLength = bs.ReadVarUInt();
                long barrelBodyEndOffset = bs.BitPosition + (long)bodyLength * 8; // bits, see Br4Tile.LoadBlock
                Console.WriteLine($"innerVersion={innerVersion} bodyLength={bodyLength} barrelBodyEndOffset={barrelBodyEndOffset}");

                DataQTreeHead tree = null;
                List<AttributeDeclaration> schema = null;
                TagDirectory.Read(bs, bodyLength, (tagId, wireType, value, s) =>
                {
                    Console.WriteLine($"  headTag {tagId} wire={wireType} value={value} @bit={s.BitPosition}");
                    if (tagId == 1)
                    {
                        tree = new DataQTreeHead();
                        TagDirectory.Read(s, value, (qtag, qwire, qval, s2) =>
                        {
                            Console.WriteLine($"    treeTag {qtag} wire={qwire} value={qval} @bit={s2.BitPosition}");
                            switch (qtag)
                            {
                                case 1: tree.FineZoom = (long)qval; break;
                                case 2: tree.Field4Unknown = (long)qval; break;
                                case 3:
                                    {
                                        ulong bc = s2.ReadVarUInt();
                                        Console.WriteLine($"      bboxCount={bc}");
                                        for (ulong bi2 = 0; bi2 < bc; bi2++)
                                        {
                                            long minX = (long)s2.ReadVarUInt(), minY = (long)s2.ReadVarUInt();
                                            long w = (long)s2.ReadVarUInt(), h2 = (long)s2.ReadVarUInt();
                                            tree.BBoxes.Add(new BBox { MinX = minX, MinY = minY, MaxX = minX + w, MaxY = minY + h2 });
                                        }
                                        break;
                                    }
                                case 4:
                                    {
                                        long ic = s2.DecodeFibonacciZeroable();
                                        Console.WriteLine($"      itemTypeCount={ic}");
                                        long runningTypeId = 0;
                                        for (long ii = 0; ii < ic; ii++)
                                        {
                                            runningTypeId += s2.DecodeFibonacci();
                                            long gk = s2.DecodeFibonacciZeroable();
                                            tree.ItemTypes.Add(new ItemTypeDef { TypeId = runningTypeId, GeomKind = gk });
                                        }
                                        break;
                                    }
                                case 5: tree.SelfZoom = (long)qval; break;
                                case 6: tree.SelfX = (long)qval; break;
                                case 7: tree.SelfY = (long)qval; break;
                                case 8: tree.BulkDataOffset = barrelBodyEndOffset + (long)qval; break;
                            }
                        });
                    }
                    else if (tagId == 2) schema = AttributeDecoder.LoadDeclarations(s);
                });

                if (tree == null) { Console.WriteLine("  (no tree)"); continue; }
                Console.WriteLine($"  tree.FineZoom={tree.FineZoom} SelfZoom={tree.SelfZoom} SelfX={tree.SelfX} SelfY={tree.SelfY} Field4={tree.Field4Unknown} BulkDataOffset={tree.BulkDataOffset} BBoxes={tree.BBoxes.Count} ItemTypes={tree.ItemTypes.Count}");
                for (int i = 0; i < tree.ItemTypes.Count; i++)
                    Console.WriteLine($"    itemType[{i}] typeId={tree.ItemTypes[i].TypeId} geomKind={tree.ItemTypes[i].GeomKind}");
                Console.WriteLine($"  schema decls: {schema?.Count}");
                Console.WriteLine($"  position after header tag-dir: bit={bs.BitPosition} byte={bs.BitPosition >> 3} (expect == barrelBodyEndOffset={barrelBodyEndOffset})");

                bs.Seek(tree.BulkDataOffset);
                uint isLeaf = bs.GetBits(1);
                uint depth = bs.GetBits(5);
                bs.AlignByte();
                Console.WriteLine($"  isLeaf={isLeaf} depth={depth} @byte={bs.BitPosition >> 3}");
                if (isLeaf == 0) { Console.WriteLine("  (not a leaf - not implemented)"); continue; }
                ulong countryCodeCount = bs.ReadVarUInt();
                Console.WriteLine($"  countryCodeCount={countryCodeCount} @byte={bs.BitPosition >> 3}");
                for (ulong i = 0; i < countryCodeCount; i++) bs.GetBits(32);

                var metas = DataQTree.ReadDataBlocksMeta(bs);
                Console.WriteLine($"  blockMetas={metas.Count} @byte={bs.BitPosition >> 3} (before align)");
                bs.AlignByte();
                long runningByteOffset = bs.BitPosition >> 3;
                Console.WriteLine($"  leafOffsetBase={runningByteOffset}");
                for (int i = 0; i < metas.Count && i < 15; i++)
                    Console.WriteLine($"    meta[{i}] typeIndex={metas[i].TypeIndex} length={metas[i].Length}");

                var tileMath = new TileMath(zoom, (int)tree.FineZoom);
                Console.WriteLine($"  bitsPerCoord={tileMath.BitsPerCoord} scale={tileMath.Scale}");

                foreach (var meta in metas)
                {
                    bs.Seek(runningByteOffset * 8);
                    try
                    {
                        var result = DataBlockReader.ReadDataBlock(bs, tileMath, meta, tree.ItemTypes, schema ?? new List<AttributeDeclaration>());
                        var feats = result.Features;
                        string status = result.ItemError != null
                            ? $"{feats.Count} features, then FAILED at item {result.FailedItemIndex}: {result.ItemError.Message}"
                            : $"{feats.Count} features";
                        Console.WriteLine($"    block typeIndex={meta.TypeIndex} length={meta.Length} startByte={runningByteOffset} -> {status}, endByte={bs.BitPosition >> 3}");
                        foreach (var feat in feats)
                        {
                            if (feat.Attributes == null || feat.Attributes.Count == 0) continue;
                            foreach (var kv in feat.Attributes)
                            {
                                if (kv.Value is string s3 && s3.Length > 0)
                                {
                                    string coord = feat.Geometry is PointGeometry pgpt ? $" @({pgpt.Point.X:F1},{pgpt.Point.Y:F1})" : "";
                                    Console.WriteLine($"      typeId={feat.TypeId} geom={feat.Geometry.GetType().Name} attrHash={kv.Key} STRING=\"{s3}\"{coord}");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"    block typeIndex={meta.TypeIndex} length={meta.Length} startByte={runningByteOffset} -> FAILED: {ex.Message}");
                    }
                    runningByteOffset += meta.Length;
                }
            }
        }

        private static IEnumerable<LocalPoint> AllPoints(object geometry)
        {
            if (geometry is PointGeometry p) yield return p.Point;
            else if (geometry is MultiLineGeometry ml)
                foreach (var line in ml.Lines)
                    foreach (var pt in line)
                        yield return pt;
            else if (geometry is PolygonGeometry pg)
                foreach (var ring in pg.Rings)
                    foreach (var pt in ring)
                        yield return pt;
        }

        private static string GeomKindName(long gk) => gk == 0 ? "point" : gk == 1 ? "polygon" : gk == 2 ? "line" : "?";

        /// <summary>Phase 1 verification harness: loads map_tourist.xml via StyleReader and
        /// prints a summary, then cross-checks it against typeids_seen.txt (from a prior
        /// no-args run) the same way the Python analysis during planning did - proving the
        /// real C# StyleReader resolves real decoded typeIds to real symbolizers, not just
        /// the one-off Python script.</summary>
        private static void StyleSummary(string path)
        {
            if (path == null)
            {
                string binDir = AppDomain.CurrentDomain.BaseDirectory;
                string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
                path = Path.Combine(repoRoot, "wasm_styles_17_108_map_map_tourist.xml");
            }
            if (!File.Exists(path)) { Console.WriteLine($"style file not found: {path}"); return; }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            MapStyle style;
            using (var fs = File.OpenRead(path)) style = StyleReader.Load(fs);
            sw.Stop();

            Console.WriteLine($"Loaded {path}");
            Console.WriteLine($"  parse time: {sw.ElapsedMilliseconds} ms");
            Console.WriteLine($"  minZoom={style.MinZoom} maxZoom={style.MaxZoom} backgroundColor=0x{style.BackgroundColor:X8}");
            Console.WriteLine($"  symbolizers: {style.Symbolizers.Count}");
            var byKind = style.Symbolizers.Values.GroupBy(s => s.GetType().Name).OrderByDescending(g => g.Count());
            foreach (var g in byKind) Console.WriteLine($"    {g.Count(),6}  {g.Key}");

            Console.WriteLine($"  fontSets: {style.FontSets.Count}");
            foreach (var kv in style.FontSets.OrderBy(kv => kv.Key)) Console.WriteLine($"    {kv.Key,-16} -> {kv.Value}");
            Console.WriteLine("  sample textsymbolizers (first 5, real feature-independent evaluation with an empty attribute set):");
            int shown = 0;
            foreach (var sym in style.Symbolizers.Values.OfType<MapRender.Style.TextSymbolizer>())
            {
                if (shown++ >= 5) break;
                string resolved = sym.Template.Resolve(new Dictionary<uint, object>()) ?? "(no literal text - attribute-only, needs a real feature)";
                Console.WriteLine($"    face={sym.FaceName,-28} size={sym.Size,-4} valign={sym.VerticalAlignment,-8} halign={sym.HorizontalAlignment,-8} template=\"{resolved}\"");
            }
            Console.WriteLine($"  rasterLayers: {style.RasterLayers.Count} ({string.Join(", ", style.RasterLayers.Keys)})");
            Console.WriteLine($"  hillshadeProcessors: {style.HillshadeProcessors.Count}");
            foreach (var kv in style.HillshadeProcessors.OrderBy(kv => kv.Key))
            {
                var p = kv.Value;
                Console.WriteLine($"    {p.Name,-8} shadeZFactor={p.ShadeZFactor,-6} centerOpacity={p.CenterOpacity,-6} maxOpacity={p.MaxOpacity,-6} slopeConfigured={p.SlopeConfigured,-5} slopeZFactor={p.SlopeZFactor}");
            }
            if (style.RasterLayers.TryGetValue("hillshadeAndSlopeLayer", out var hsLayer))
            {
                Console.WriteLine("  hillshadeAndSlopeLayer sources:");
                foreach (var kv in hsLayer.SourcesByZoom.OrderBy(kv => kv.Key))
                {
                    var s = kv.Value;
                    Console.WriteLine($"    z{kv.Key,-3} dataZoom={s.DataZoom,-3} tileZoom={s.TileZoom,-3} overlap={s.Overlap} processor={s.RasterProcessor} type={s.Type}");
                }
            }
            Console.WriteLine($"  mappings (zoom levels): {style.MappingsByZoom.Count}");
            foreach (var kv in style.MappingsByZoom.OrderBy(kv => kv.Key))
            {
                var m = kv.Value;
                int rlCount = m.Entries.Count(e => e is RasterLayerDrawEntry);
                int symCount = m.Entries.Count - rlCount;
                Console.WriteLine($"    zoom {kv.Key,2}  dataGrid={m.DataGrid,2}  entries={m.Entries.Count,5}  (rl={rlCount}, m={symCount})  distinctTypeIds={m.EntryIndicesByTypeId.Count}");
            }

            string typeIdsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "typeids_seen.txt");
            if (!File.Exists(typeIdsPath))
            {
                Console.WriteLine();
                Console.WriteLine($"(no {typeIdsPath} found - run Br4Decoder.exe with no args first to cross-check against real decoded typeIds)");
                return;
            }

            // Union of every zoom's typeIds, matching the methodology used during planning
            // (a typeId decoded at zoom 12 may only appear in the zoom-12 mapping, not the
            // zoom-19 one - checking a single zoom would under-count real matches).
            var allMappedTypeIds = new HashSet<int>();
            foreach (var m in style.MappingsByZoom.Values)
                foreach (var typeId in m.EntryIndicesByTypeId.Keys)
                    allMappedTypeIds.Add(typeId);

            int seen = 0, matched = 0;
            foreach (var line in File.ReadAllLines(typeIdsPath))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3 || !int.TryParse(parts[0], out int typeId)) continue;
                seen++;
                if (allMappedTypeIds.Contains(typeId)) matched++;
            }
            Console.WriteLine();
            Console.WriteLine($"Cross-check against {typeIdsPath} (union of all {style.MappingsByZoom.Count} zoom mappings): {matched}/{seen} typeIds matched ({(seen > 0 ? 100.0 * matched / seen : 0):F1}%)");
        }

        /// <summary>Phase 2 verification harness: numeric self-checks against known analytic
        /// answers (not eyeballing a picture) for the fill/stroke/dash core, plus a PNG
        /// dumped alongside for a visual sanity check of the same shapes. Two buffers per
        /// shape: a transparent one whose final alpha channel directly IS the coverage
        /// fraction (used for the numeric checks - see the per-test comments for why), and an
        /// opaque white one composited the same way real tiles will be (used only for the PNG).</summary>
        private static void RasterTest()
        {
            const int size = 160;
            bool allPassed = true;

            var visual = new PixelBuffer(size, size);
            visual.Clear(0xFFFFFFFFu);

            // --- Test 1: fill area matches the analytic triangle area -----------------------
            // Right triangle, legs 60 and 80 along the axes -> area = 0.5*60*80 = 2400.
            {
                var coverageBuf = new PixelBuffer(size, size); // left fully transparent (0x00000000)
                var path = new PathBuilder();
                path.AddContour(new List<Vec2> { new Vec2(10, 10), new Vec2(70, 10), new Vec2(10, 90) });
                ScanlineRasterizer.Fill(path, FillRule.NonZero, 0xFF202020u, 1f, coverageBuf);
                ScanlineRasterizer.Fill(path, FillRule.NonZero, 0xFF202020u, 1f, visual);

                float measured = SumAlphaCoverage(coverageBuf);
                const float expected = 0.5f * 60f * 80f;
                bool pass = Math.Abs(measured - expected) / expected < 0.01f; // within 1%
                allPassed &= pass;
                Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] fill area: measured={measured:F1} expected={expected:F1}");
            }

            // --- Test 2: stroked line width matches the requested width ---------------------
            // Horizontal line, sample the covered height of a vertical cross-section at its
            // midpoint - for a horizontal stroke this is exactly the stroke width.
            {
                var coverageBuf = new PixelBuffer(size, size);
                var path = new PathBuilder();
                var line = new List<Vec2> { new Vec2(20, 130), new Vec2(140, 130) };
                const float strokeWidth = 12f;
                Stroker.Stroke(line, strokeWidth, roundCap: false, roundJoin: true, offset: 0f, path);
                ScanlineRasterizer.Fill(path, FillRule.NonZero, 0xFF802020u, 1f, coverageBuf);
                ScanlineRasterizer.Fill(path, FillRule.NonZero, 0xFF802020u, 1f, visual);

                float measured = SumColumnAlphaCoverage(coverageBuf, x: 80);
                bool pass = Math.Abs(measured - strokeWidth) < 0.5f;
                allPassed &= pass;
                Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] stroke width: measured={measured:F2} expected={strokeWidth:F2}");
            }

            // --- Test 3: dashed total "on" length matches the analytic answer ---------------
            // Pattern [10,5] (cycle 15) over a 100px straight line: 6 full cycles (90px, 60px
            // on) + a 10px remainder that exactly fills the 7th "on" run -> 70px on total.
            {
                var line = new List<Vec2> { new Vec2(20, 20), new Vec2(120, 20) }; // length 100
                var dashes = Dasher.Dash(line, new[] { 10f, 5f });
                float totalOnLength = 0f;
                foreach (var d in dashes)
                    for (int i = 0; i < d.Count - 1; i++)
                        totalOnLength += (d[i + 1] - d[i]).Length();

                const float expected = 70f;
                bool pass = Math.Abs(totalOnLength - expected) < 0.1f;
                allPassed &= pass;
                Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] dash total-on length: measured={totalOnLength:F2} expected={expected:F2} ({dashes.Count} runs)");

                var path = new PathBuilder();
                foreach (var d in dashes) Stroker.Stroke(d, 6f, roundCap: true, roundJoin: true, offset: 0f, path);
                ScanlineRasterizer.Fill(path, FillRule.NonZero, 0xFF206020u, 1f, visual);
            }

            // --- Test 4: caps/joins visual-only demo (a zig-zag with round + miter joins) ---
            {
                var pathRound = new PathBuilder();
                var zigzag = new List<Vec2> { new Vec2(20, 150), new Vec2(45, 150), new Vec2(60, 100), new Vec2(75, 150), new Vec2(140, 150) };
                Stroker.Stroke(zigzag, 10f, roundCap: true, roundJoin: true, offset: 0f, pathRound);
                ScanlineRasterizer.Fill(pathRound, FillRule.NonZero, 0xFF2020A0u, 0.6f, visual);
            }

            string outPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rastertest.png");
            ExportPng(visual, outPath);
            Console.WriteLine();
            Console.WriteLine($"Visual reference written to {outPath}");
            Console.WriteLine();
            Console.WriteLine(allPassed ? "ALL RASTER TESTS PASSED" : "SOME RASTER TESTS FAILED");
        }

        /// <summary>Sum of (alpha/255) over every pixel - valid as a coverage/area measure
        /// only when buf started fully transparent (Clear(0x00000000)) and every draw call
        /// used full base alpha/opacity, so alpha directly encodes accumulated coverage with
        /// no compositing-over-opaque-background distortion.</summary>
        private static float SumAlphaCoverage(PixelBuffer buf)
        {
            float sum = 0f;
            foreach (int px in buf.Pixels) sum += ((px >> 24) & 0xFF) / 255f;
            return sum;
        }

        private static float SumColumnAlphaCoverage(PixelBuffer buf, int x)
        {
            float sum = 0f;
            for (int y = 0; y < buf.Height; y++) sum += ((buf.Pixels[y * buf.Width + x] >> 24) & 0xFF) / 255f;
            return sum;
        }

        /// <summary>buf is assumed fully opaque (composited over an opaque Clear colour, as
        /// every RasterTest visual-buffer draw call does) - straight RGB extraction, no
        /// un-premultiply needed since alpha is always 255 there.</summary>
        private static void ExportPng(PixelBuffer buf, string path)
        {
            using (var bmp = new System.Drawing.Bitmap(buf.Width, buf.Height))
            {
                for (int y = 0; y < buf.Height; y++)
                    for (int x = 0; x < buf.Width; x++)
                    {
                        int px = buf.Pixels[y * buf.Width + x];
                        bmp.SetPixel(x, y, System.Drawing.Color.FromArgb(255, (px >> 16) & 0xFF, (px >> 8) & 0xFF, px & 0xFF));
                    }
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        /// <summary>Ad-hoc single-tile check: renders exactly one display tile (any z/x/y) and
        /// reports hasData plus non-background pixel count, for investigating a specific
        /// zoom/location without hardcoding a new command per bug report.</summary>
        /// <summary>Phase 6a end-to-end check: renders one real tile and prints every
        /// collected LabelCandidate - confirms label-text resolution against REAL decoded
        /// feature attributes (not the empty-dict smoke test `style` already does), not just
        /// that the style file parses.</summary>
        /// <summary>Generic FRPC response dumper - decodes a captured file (raw binary OR
        /// base64 text, auto-detected by the "CA 11" magic not being the first two bytes) via
        /// the shared MapRender.Frpc.FrpcReader and prints the full struct/array tree with
        /// indentation. Written for /api/search's captured response (base64-in-a-text-file, per
        /// the browser network tab's own "copy response" convention) but works for any FRPC
        /// capture - /poiagg's own responses included - without a bespoke parser per endpoint.
        /// Long arrays/byte blobs are truncated (LEN own line, first few elements/bytes) since a
        /// real search response is tens of thousands of lines of struct otherwise.</summary>
        private static void FrpcDump(string path)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            byte[] bytes = DecodeFrpcFile(path);

            MapRender.Frpc.FrpcMessage message = MapRender.Frpc.FrpcReader.Decode(bytes);
            Console.WriteLine("type=" + message.Type);
            if (message.Type == MapRender.Frpc.FrpcMessageType.Call)
            {
                Console.WriteLine("method=" + message.Method);
                for (int i = 0; i < message.Args.Count; i++)
                {
                    Console.WriteLine("arg[" + i + "]:");
                    DumpFrpcValue(message.Args[i], 1);
                }
            }
            else
            {
                DumpFrpcValue(message.Value, 0);
            }
        }

        /// <summary>Same decode as FrpcDump, but writes real JSON (no truncation - untruncated is
        /// the whole point here, unlike FrpcDump's own display-only truncation) either to stdout
        /// or, if `outPath` is given, to a file. Response-shaped input (the common case) writes
        /// its top-level struct/array directly; a Call writes {"method":..., "args":[...]}.</summary>
        private static void FrpcJson(string path, string outPath)
        {
            byte[] bytes = DecodeFrpcFile(path);
            MapRender.Frpc.FrpcMessage message = MapRender.Frpc.FrpcReader.Decode(bytes);

            var sb = new System.Text.StringBuilder();
            if (message.Type == MapRender.Frpc.FrpcMessageType.Call)
            {
                sb.Append("{\"method\":");
                WriteJsonString(sb, message.Method);
                sb.Append(",\"args\":[");
                for (int i = 0; i < message.Args.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteJsonValue(sb, message.Args[i]);
                }
                sb.Append("]}");
            }
            else
            {
                WriteJsonValue(sb, message.Value);
            }

            string json = sb.ToString();
            if (!string.IsNullOrEmpty(outPath))
            {
                File.WriteAllText(outPath, json, System.Text.Encoding.UTF8);
                Console.WriteLine("wrote " + json.Length + " chars to " + outPath);
            }
            else
            {
                Console.OutputEncoding = System.Text.Encoding.UTF8;
                Console.WriteLine(json);
            }
        }

        /// <summary>Verification harness for PoiPhotoBatchProtocol (PHONE-SEARCH-PHOTOS-PLAN.md
        /// step 1): rebuilds the batch request from the real captured request's own decoded ids/
        /// query and diffs it byte-for-byte against the capture, then parses the real captured
        /// response and prints the resolved thumbnail for every known (source,id) pair.</summary>
        private static void PhotoBatchTest(string reqPath, string respPath)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            byte[] reqBytes = File.ReadAllBytes(reqPath);
            MapRender.Frpc.FrpcMessage reqMsg = MapRender.Frpc.FrpcReader.Decode(reqBytes);
            Console.WriteLine("captured request: method=" + reqMsg.Method + ", argCount=" + reqMsg.Args.Count);

            var idsArg = reqMsg.Args[0] as IDictionary<string, object>;
            var optionsArg = reqMsg.Args[1] as IDictionary<string, object>;
            string query = optionsArg != null && optionsArg.ContainsKey("query") ? optionsArg["query"] as string : null;

            var items = new List<MapRender.Poi.PoiPhotoRequestItem>();
            if (idsArg != null)
            {
                foreach (KeyValuePair<string, object> kv in idsArg)
                {
                    var list = kv.Value as List<object>;
                    if (list == null) continue;
                    foreach (object idObj in list)
                        items.Add(new MapRender.Poi.PoiPhotoRequestItem(kv.Key, Convert.ToInt64(idObj)));
                }
            }
            Console.WriteLine("re-extracted " + items.Count + " ids across " + (idsArg != null ? idsArg.Count : 0) + " sources, query=\"" + query + "\"");

            byte[] rebuilt = MapRender.Poi.PoiPhotoBatchProtocol.BuildBatchRequest(items, query);
            bool identical = rebuilt.Length == reqBytes.Length;
            if (identical)
            {
                for (int i = 0; i < rebuilt.Length; i++)
                {
                    if (rebuilt[i] != reqBytes[i]) { identical = false; break; }
                }
            }
            Console.WriteLine("rebuilt request: " + rebuilt.Length + " bytes (captured: " + reqBytes.Length + " bytes) - byte-identical=" + identical);
            if (!identical)
            {
                Console.WriteLine("rebuilt hex : " + BitConverter.ToString(rebuilt).Replace("-", " "));
                Console.WriteLine("captured hex: " + BitConverter.ToString(reqBytes).Replace("-", " "));
            }

            byte[] respBytes = DecodeFrpcFile(respPath);
            Dictionary<string, MapRender.Poi.PoiPhoto> photos = MapRender.Poi.PoiPhotoBatchProtocol.ParseBatchResponse(respBytes);
            Console.WriteLine();
            Console.WriteLine("parsed response: " + photos.Count + " poi entries");

            foreach (var item in items)
            {
                string key = MapRender.Poi.PoiPhotoBatchProtocol.Key(item.Source, item.Id);
                MapRender.Poi.PoiPhoto photo;
                if (!photos.TryGetValue(key, out photo))
                {
                    Console.WriteLine(key + " -> NOT FOUND in response");
                    continue;
                }
                if (string.IsNullOrEmpty(photo.ThumbnailUrlTemplate))
                {
                    Console.WriteLine(key + " -> no media (expected for some entries)");
                }
                else
                {
                    int rotationDegrees;
                    string resolved = MapRender.Poi.PoiPhotoBatchProtocol.ResolveThumbnailUrl(photo.ThumbnailUrlTemplate, 96, 96, out rotationDegrees);
                    Console.WriteLine(key + " -> " + photo.ThumbnailUrlTemplate);
                    Console.WriteLine("    resolved(96x96) -> " + resolved + "  (client-side rotate=" + rotationDegrees + ")");
                }
            }
        }

        private static void WriteJsonValue(System.Text.StringBuilder sb, object value)
        {
            if (value == null) { sb.Append("null"); return; }

            var dict = value as IDictionary<string, object>;
            if (dict != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (var kv in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteJsonString(sb, kv.Key);
                    sb.Append(':');
                    WriteJsonValue(sb, kv.Value);
                }
                sb.Append('}');
                return;
            }

            var list = value as System.Collections.IEnumerable;
            if (list != null && !(value is string) && !(value is byte[]))
            {
                sb.Append('[');
                bool first = true;
                foreach (object item in list)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteJsonValue(sb, item);
                }
                sb.Append(']');
                return;
            }

            if (value is bool) { sb.Append((bool)value ? "true" : "false"); return; }
            if (value is string) { WriteJsonString(sb, (string)value); return; }
            if (value is byte[])
            {
                // Binary values (none expected in a search response, but FRPC allows them
                // anywhere) - base64, same convention the wire capture itself used.
                WriteJsonString(sb, Convert.ToBase64String((byte[])value));
                return;
            }
            if (value is DateTime)
            {
                WriteJsonString(sb, ((DateTime)value).ToString("o", System.Globalization.CultureInfo.InvariantCulture));
                return;
            }
            // Numeric (long/double/etc) - InvariantCulture so "," never sneaks in as a decimal
            // separator (this machine's own locale bit us once already on this exact class of
            // bug - see FrpcDump's own display path, which is locale-dependent on purpose since
            // it is display-only; this path must not be).
            sb.Append(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
        }

        private static void WriteJsonString(System.Text.StringBuilder sb, string s)
        {
            sb.Append('"');
            if (s != null)
            {
                foreach (char c in s)
                {
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                            else sb.Append(c);
                            break;
                    }
                }
            }
            sb.Append('"');
        }

        /// <summary>Same auto-detection FrpcDump uses (raw/mojibake/base64), factored out so
        /// frpcjson can share it without duplicating the corruption-repair logic.</summary>
        private static byte[] DecodeFrpcFile(string path)
        {
            byte[] raw = File.ReadAllBytes(path);

            byte[] bytes;
            if (raw.Length >= 2 && raw[0] == 0xCA && raw[1] == 0x11)
            {
                bytes = raw; // already raw FRPC binary
            }
            else if (LooksLikeMojibake(raw))
            {
                // Real capture (mcd-request.txt): raw FRPC binary that got interpreted as
                // Latin-1 text and re-saved as UTF-8 somewhere along the way (a dev-tools "copy
                // request payload" that assumes text, most likely) - magic byte 0xCA (Latin-1
                // 'Ê') round-trips to the two UTF-8 bytes C3 8A, and every other byte 0x80-0xFF
                // similarly expands to two bytes. Reversing it is exact: decode as UTF-8 to get
                // the codepoints back, then re-encode as Latin-1, since every codepoint involved
                // is <=0xFF by construction.
                string text = System.Text.Encoding.UTF8.GetString(raw);
                bytes = System.Text.Encoding.GetEncoding("ISO-8859-1").GetBytes(text);
                bytes = UndoLoneCrExpansion(bytes);
            }
            else
            {
                // Base64 text (a browser's "copy response" for a binary body, or curl -o with
                // the response piped through `base64`) - strip whitespace/newlines then decode.
                string text = System.Text.Encoding.UTF8.GetString(raw).Trim();
                text = Regex.Replace(text, @"\s+", "");

                // Trailing-garbage guard: a real capture (br4-research/searchdata/mcd-response.txt)
                // had exactly one stray character glued on after the "=" padding - a copy-paste
                // artifact, not corruption of the actual payload. Base64 padding only appears at
                // the very end of a valid string, so anything after the last run of "="s is, by
                // definition, not part of it - cut there rather than failing the whole dump over
                // one extra byte tacked onto an otherwise-good capture.
                int paddingEnd = text.LastIndexOf('=');
                if (paddingEnd >= 0)
                {
                    int cut = paddingEnd + 1;
                    while (cut < text.Length && text[cut] == '=') cut++;
                    if (cut < text.Length) text = text.Substring(0, cut);
                }

                bytes = Convert.FromBase64String(text);
            }

            return bytes;
        }

        /// <summary>True if the first two bytes look like the FRPC magic mojibake'd through a
        /// stray UTF-8 round-trip - 0xCA 0x11 as Latin-1 ('Ê', 'ı'... specifically 0x11 stays a
        /// single byte, only bytes &gt;=0x80 expand) becomes the UTF-8 sequence C3 8A 11.</summary>
        private static bool LooksLikeMojibake(byte[] raw)
        {
            return raw.Length >= 3 && raw[0] == 0xC3 && raw[1] == 0x8A && raw[2] == 0x11;
        }

        /// <summary>Second corruption layer found stacked on top of the mojibake in
        /// mcd-request.txt: "universal newlines" text-mode handling somewhere in the
        /// capture/save pipeline normalized BOTH standalone 0x0D and standalone 0x0A bytes to
        /// the two-byte sequence 0x0D 0x0A - i.e. every literal CR got an LF appended, AND every
        /// literal LF got a CR prepended. Both directions land on an identical "0D 0A" pair in
        /// the corrupted file, so which byte is the injected one is NOT decidable from local
        /// context alone - not even with a lookahead: one of the 4 occurrences in this capture is
        /// a struct's field COUNT byte (0x0A=10 real field count, not the 0x0D=13 a name-length
        /// heuristic would guess, since the bytes right after a count are a fresh keyLen+key, not
        /// name text). With only 4 occurrences, brute force beats a cleverer heuristic: try all
        /// 2^4 keep-first/keep-second combinations and keep whichever one is the unique candidate
        /// that both parses as valid FRPC AND consumes the buffer exactly to the end - a
        /// wrong choice reliably either throws (misreads a length into garbage) or leaves/needs
        /// bytes past EOF, so "decodes clean and exact" is a strong correctness signal here.</summary>
        private static byte[] UndoLoneCrExpansion(byte[] data)
        {
            var pairPositions = new List<int>();
            for (int i = 0; i < data.Length - 1; i++)
            {
                if (data[i] == 0x0D && data[i + 1] == 0x0A) pairPositions.Add(i);
            }
            if (pairPositions.Count == 0) return data;
            if (pairPositions.Count > 20)
                throw new InvalidOperationException("Too many 0D0A pairs (" + pairPositions.Count + ") for brute-force CR/LF disambiguation");

            int combos = 1 << pairPositions.Count;
            byte[] best = null;
            int bestCombo = -1;
            for (int combo = 0; combo < combos; combo++)
            {
                var candidate = new List<byte>(data.Length);
                var skip = new HashSet<int>();
                for (int p = 0; p < pairPositions.Count; p++)
                {
                    int pos = pairPositions[p];
                    bool keepSecond = (combo & (1 << p)) != 0;
                    skip.Add(keepSecond ? pos : pos + 1); // drop the byte we're NOT keeping
                }
                for (int i = 0; i < data.Length; i++)
                {
                    if (skip.Contains(i)) continue;
                    candidate.Add(data[i]);
                }
                byte[] candidateBytes = candidate.ToArray();
                if (TryDecodeExact(candidateBytes))
                {
                    if (best != null)
                        throw new InvalidOperationException("Ambiguous CR/LF repair: more than one combo decodes cleanly");
                    best = candidateBytes;
                    bestCombo = combo;
                }
            }
            if (best == null)
                throw new InvalidOperationException("No CR/LF repair combo decoded cleanly - corruption isn't fully understood yet");
            Console.WriteLine("[frpcdump] CR/LF repair: combo " + Convert.ToString(bestCombo, 2).PadLeft(pairPositions.Count, '0') + " (bit=1 means keep the trailing 0x0A) across " + pairPositions.Count + " ambiguous pairs");
            return best;
        }

        /// <summary>True if `bytes` decodes as a complete FRPC message using every byte with none
        /// left over and no parse exception - the correctness signal <see cref="UndoLoneCrExpansion"/>
        /// brute-forces against.</summary>
        private static bool TryDecodeExact(byte[] bytes)
        {
            try
            {
                var reader = new MapRender.Frpc.FrpcReader(bytes);
                reader.ReadMessage();
                return reader.BytesRemaining == 0;
            }
            catch
            {
                return false;
            }
        }

        private const int FrpcDumpMaxArrayItems = 20;
        private const int FrpcDumpMaxBytes = 32;

        private static void DumpFrpcValue(object value, int depth)
        {
            string indent = new string(' ', depth * 2);

            if (value == null) { Console.WriteLine(indent + "null"); return; }

            var dict = value as Dictionary<string, object>;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    Console.Write(indent + kv.Key + ": ");
                    var scalar = kv.Value as Dictionary<string, object> == null && !(kv.Value is List<object>);
                    if (scalar) { DumpFrpcScalar(kv.Value); continue; }
                    Console.WriteLine();
                    DumpFrpcValue(kv.Value, depth + 1);
                }
                return;
            }

            var list = value as List<object>;
            if (list != null)
            {
                Console.WriteLine(indent + "[array len=" + list.Count + "]");
                int shown = Math.Min(list.Count, FrpcDumpMaxArrayItems);
                for (int i = 0; i < shown; i++)
                {
                    Console.Write(indent + "  [" + i + "]: ");
                    bool scalar = !(list[i] is Dictionary<string, object>) && !(list[i] is List<object>);
                    if (scalar) { DumpFrpcScalar(list[i]); continue; }
                    Console.WriteLine();
                    DumpFrpcValue(list[i], depth + 2);
                }
                if (list.Count > shown) Console.WriteLine(indent + "  ... (" + (list.Count - shown) + " more)");
                return;
            }

            Console.Write(indent);
            DumpFrpcScalar(value);
        }

        private static void DumpFrpcScalar(object value)
        {
            if (value == null) { Console.WriteLine("null"); return; }
            var bytes = value as byte[];
            if (bytes != null)
            {
                int shown = Math.Min(bytes.Length, FrpcDumpMaxBytes);
                Console.WriteLine("[bytes len=" + bytes.Length + "] " +
                    BitConverter.ToString(bytes, 0, shown).Replace("-", " ") +
                    (bytes.Length > shown ? " ..." : ""));
                return;
            }
            Console.WriteLine("(" + value.GetType().Name + ") " + value);
        }

        /// <summary>Dumps EVERY attribute of every feature in one .br4, with its CLR type -
        /// unlike `debug`, which only prints attributes whose value is a non-empty string and
        /// therefore silently hides every numeric attribute. Written to answer a specific
        /// Phase 7 question: what actually feeds poi_multiset.xml's
        /// imgSrc="func://resolvePoiIcon" (the icon selector), which `debug` could never have
        /// shown because an icon id would be numeric.</summary>
        private static void PoiDump(string path, int zoom)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            var blocks = Br4Tile.Load(File.ReadAllBytes(path), zoom);
            Console.WriteLine($"{path}: {blocks.Count} block(s)");
            foreach (var block in blocks)
            {
                if (block.LeafReadError != null) { Console.WriteLine("  leaf error: " + block.LeafReadError.Message); continue; }
                Console.WriteLine($"  {block.Features.Count} features");
                int shown = 0;
                foreach (var f in block.Features)
                {
                    if (shown++ >= 12) { Console.WriteLine("  ... (truncated)"); break; }
                    string coord = f.Geometry is PointGeometry pg ? $" @({pg.Point.X:F1},{pg.Point.Y:F1})" : "";
                    Console.WriteLine($"  typeId={f.TypeId} geom={f.Geometry.GetType().Name}{coord} attrs={f.Attributes?.Count ?? 0}");
                    if (f.Attributes == null) continue;
                    foreach (var kv in f.Attributes)
                    {
                        object v = kv.Value;
                        string t = v == null ? "null" : v.GetType().Name;
                        string shownVal;
                        if (v is string s)
                        {
                            // Print the raw leading bytes too - real POI names carry a
                            // non-alphanumeric prefix byte that plain printing hides.
                            var codes = new List<string>();
                            for (int i = 0; i < s.Length && i < 4; i++) codes.Add(((int)s[i]).ToString());
                            shownVal = $"\"{s}\"  [first codepoints: {string.Join(",", codes)}]";
                        }
                        else shownVal = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
                        Console.WriteLine($"      attrHash={kv.Key} ({t}) = {shownVal}");
                    }
                }
            }
        }

        /// <summary>
        /// Phase 7: sweeps /poiagg lookupbox's `zoom` field to find the right correction.
        ///
        /// PoiLookupOptions.ZoomCorrection defaults to -2 because that is what mapy.com's own
        /// poi.js does, but poi.js's "zoom" is not necessarily this renderer's display zoom, and
        /// a wrong correction shows up as the POI layer being uniformly too sparse or too dense
        /// rather than as an error. This asks the live server for the SAME bounding box at each
        /// correction and prints how many markers come back, so the value can be chosen from
        /// data instead of inherited.
        /// </summary>
        /// <summary>Lists every marker of one live /poiagg lookup (typeId, title, position, source and
        /// the raw field names) - for finding out which typeId means what, since the icon catalog
        /// carries no type names. Used to identify mountain peaks for the 3D terrain scene.</summary>
        private static void PoiList(double lon, double lat, int displayZoom, double viewW, double viewH, long? mapsetId)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            var box = MapRender.Poi.BoundingBox.FromCenter(lon, lat, displayZoom, viewW, viewH);
            using (var http = new System.Net.Http.HttpClient())
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0");
                http.DefaultRequestHeaders.Referrer = new Uri("https://mapy.com/");
                http.DefaultRequestHeaders.Add("Origin", "https://mapy.com");
                byte[] request = MapRender.Poi.PoiAggProtocol.BuildLookupBox(box, displayZoom, new MapRender.Poi.PoiLookupOptions { MapsetId = mapsetId });
                using (var msg = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, MapRender.Poi.PoiAggProtocol.DefaultEndpoint))
                using (var content = new System.Net.Http.ByteArrayContent(request))
                {
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(MapRender.Poi.PoiAggProtocol.ContentType);
                    msg.Content = content;
                    msg.Headers.Accept.ParseAdd(MapRender.Poi.PoiAggProtocol.ContentType);
                    var resp = http.SendAsync(msg).GetAwaiter().GetResult();
                    resp.EnsureSuccessStatusCode();
                    byte[] response = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    var parsed = MapRender.Poi.PoiAggProtocol.ParseLookupResponse(response);
                    foreach (var m in parsed.Markers)
                    {
                        if (m.Lon < box.MinLon || m.Lon > box.MaxLon || m.Lat < box.MinLat || m.Lat > box.MaxLat) continue;
                        Console.WriteLine($"{m.TypeId,6}  {m.Source,-6} {m.Lat:F5},{m.Lon:F5}  {m.Title}   [{string.Join(",", m.RawFields.Keys)}]");
                    }
                }
            }
        }

        private static void PoiAggTest(double lon, double lat, int displayZoom, double viewW, double viewH)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            var box = MapRender.Poi.BoundingBox.FromCenter(lon, lat, displayZoom, viewW, viewH);
            Console.WriteLine($"centre {lon},{lat} z{displayZoom} viewport {viewW}x{viewH}");
            Console.WriteLine($"bbox {box.MinLon:F6},{box.MinLat:F6} .. {box.MaxLon:F6},{box.MaxLat:F6}");

            using (var http = new System.Net.Http.HttpClient())
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0");
                http.DefaultRequestHeaders.Referrer = new Uri("https://mapy.com/");
                http.DefaultRequestHeaders.Add("Origin", "https://mapy.com");

                for (int correction = -3; correction <= 1; correction++)
                {
                    var options = new MapRender.Poi.PoiLookupOptions { ZoomCorrection = correction };
                    byte[] request = MapRender.Poi.PoiAggProtocol.BuildLookupBox(box, displayZoom, options);
                    try
                    {
                        byte[] response;
                        using (var msg = new System.Net.Http.HttpRequestMessage(
                                   System.Net.Http.HttpMethod.Post, MapRender.Poi.PoiAggProtocol.DefaultEndpoint))
                        using (var content = new System.Net.Http.ByteArrayContent(request))
                        {
                            content.Headers.ContentType =
                                new System.Net.Http.Headers.MediaTypeHeaderValue(MapRender.Poi.PoiAggProtocol.ContentType);
                            msg.Content = content;
                            msg.Headers.Accept.ParseAdd(MapRender.Poi.PoiAggProtocol.ContentType);
                            var resp = http.SendAsync(msg).GetAwaiter().GetResult();
                            resp.EnsureSuccessStatusCode();
                            response = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                        }
                        var parsed = MapRender.Poi.PoiAggProtocol.ParseLookupResponse(response);
                        int inView = 0;
                        var titles = new List<string>();
                        foreach (var m in parsed.Markers)
                        {
                            if (m.Lon < box.MinLon || m.Lon > box.MaxLon) continue;
                            if (m.Lat < box.MinLat || m.Lat > box.MaxLat) continue;
                            inView++;
                            if (titles.Count < 6 && !string.IsNullOrEmpty(m.Title)) titles.Add(m.Title);
                        }
                        Console.WriteLine($"  correction {correction,2} (zoom field {displayZoom + correction,2}): "
                            + $"{parsed.Markers.Count,4} markers, {inView,4} inside bbox, {response.Length,6}B"
                            + (titles.Count > 0 ? "  e.g. " + string.Join(", ", titles) : ""));
                        if (correction == 0) ReportColocation(parsed, displayZoom);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"  correction {correction,2}: FAILED {ex.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// How close together are the POIs really? The same-mark spread (SameMarkSpiral) only
        /// fires on EXACTLY shared positions, so if mapy.cz visibly separates pins that this
        /// renderer suppresses, the question is whether those pins are truly co-located or merely
        /// near each other - and those need different mechanisms (spiral slots vs. a collision
        /// search). Buckets by screen-pixel distance at the given display zoom.
        /// </summary>
        private static void ReportColocation(MapRender.Poi.PoiLookupResult parsed, int displayZoom)
        {
            var xs = new List<double>();
            var ys = new List<double>();
            var titles = new List<string>();
            foreach (var m in parsed.Markers)
            {
                if (m.Lat == 0 && m.Lon == 0) continue;
                double gx, gy;
                MapRender.Poi.PoiAggProtocol.ToGlobalPixels(m.Lon, m.Lat, displayZoom, 256, out gx, out gy);
                xs.Add(gx); ys.Add(gy); titles.Add(m.Title ?? "");
            }

            int exact = 0, within2 = 0, within10 = 0, within20 = 0;
            var examples = new List<string>();
            for (int i = 0; i < xs.Count; i++)
                for (int j = i + 1; j < xs.Count; j++)
                {
                    double d = Math.Sqrt((xs[i] - xs[j]) * (xs[i] - xs[j]) + (ys[i] - ys[j]) * (ys[i] - ys[j]));
                    if (d < 0.25) exact++;
                    if (d < 2) within2++;
                    if (d < 10) within10++;
                    if (d < 20)
                    {
                        within20++;
                        if (examples.Count < 8)
                            examples.Add($"{d:F1}px \"{titles[i]}\" / \"{titles[j]}\"");
                    }
                }

            Console.WriteLine($"    co-location at z{displayZoom}: {exact} pairs identical, {within2} within 2px, "
                            + $"{within10} within 10px, {within20} within 20px (of {xs.Count} markers)");
            foreach (var e in examples) Console.WriteLine("      " + e);
        }

        /// <summary>
        /// Phase 7 (Stage C) end-to-end check, offline by default:
        ///  1. finds every poi/online/v7 tile on disk at the requested display zoom's dataGrid,
        ///  2. runs each through PoiTileReader (the shared decode + global-pixel transform),
        ///  3. reports how many point POIs came out, how many distinct typeIds, and whether the
        ///     names are clean (a leading codepoint below 'space' means the localized-string
        ///     length prefix regressed).
        /// Pass "online" as a second argument to additionally fetch the live poiicons catalog and
        /// report what fraction of those typeIds actually resolve to an icon - the one part that
        /// cannot be verified from the corpus alone.
        /// </summary>
        private static void PoiTest(int displayZoom, bool online)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            int dataZoom = MapRender.Poi.PoiTileReader.DataGridForZoom(displayZoom);
            Console.WriteLine($"display zoom {displayZoom} -> POI dataGrid {dataZoom}");

            // One file per tile COORDINATE, not per path. The corpus holds several independent
            // HAR captures of the same area (hajveslezsku/z18 and hajveslezsku/z18_v2 among
            // them), so the same tile exists on disk more than once - and counting each copy
            // makes every POI in it look duplicated. The renderer never sees this: FileTileStore
            // resolves one file per coordinate. This is the same de-dup it does, made explicit.
            var files = new Dictionary<string, string>();
            int copiesSkipped = 0;
            foreach (var root in DefaultRoots())
            {
                if (!Directory.Exists(root)) continue;
                foreach (var f in Directory.GetFiles(root, dataZoom + "-*.br4", SearchOption.AllDirectories))
                {
                    if (!f.Replace('\\', '/').Contains("/poi/online/")) continue;
                    string coord = Path.GetFileNameWithoutExtension(f);
                    if (files.ContainsKey(coord)) { copiesSkipped++; continue; }
                    files[coord] = f;
                }
            }
            Console.WriteLine($"{files.Count} POI tile(s) on disk at that grid"
                + (copiesSkipped > 0 ? $" ({copiesSkipped} duplicate capture(s) of the same coordinates ignored)" : ""));
            if (files.Count == 0)
            {
                Console.WriteLine("  (nothing to test - try a zoom the corpus actually covers, e.g. 12 or 15)");
                return;
            }

            int total = 0, named = 0, suspicious = 0, branded = 0, dupIds = 0;
            var distinctIds = new HashSet<ulong>();
            var typeIds = new HashSet<long>();
            var pointTypes = new Dictionary<long, int>();
            var sample = new List<MapRender.Poi.PoiFeature>();
            var allPois = new List<MapRender.Poi.PoiFeature>();
            foreach (var path in files.Values)
            {
                string[] nameParts = Path.GetFileNameWithoutExtension(path).Split('-');
                long tx = long.Parse(nameParts[1]), ty = long.Parse(nameParts[2]);
                var pois = MapRender.Poi.PoiTileReader.Read(File.ReadAllBytes(path), dataZoom, tx, ty, displayZoom, 256);
                foreach (var p in pois)
                {
                    total++;
                    if (!distinctIds.Add(p.PoiId)) dupIds++;
                    allPois.Add(p);
                    typeIds.Add(p.TypeId);
                    int n;
                    pointTypes.TryGetValue(p.PointType, out n);
                    pointTypes[p.PointType] = n + 1;
                    if (!string.IsNullOrEmpty(p.BrandedImages)) branded++;
                    if (!string.IsNullOrEmpty(p.Name))
                    {
                        named++;
                        // The old bug put codepoint 34 then a raw length byte in front of every
                        // name; a control character or a bare '"' at position 0 means it is back.
                        if (p.Name[0] < ' ' || p.Name[0] == '"') suspicious++;
                    }
                    if (sample.Count < 8) sample.Add(p);
                }
            }

            Console.WriteLine($"  point POIs: {total}  named: {named}  branded: {branded}  distinct typeIds: {typeIds.Count}");
            // A POI that shows up more than once (the same database id at the same place, emitted
            // by more than one block or tile) costs nothing in the decoder but shows up on screen
            // as pins mutually suppressing each other in the collision pass, which reads as
            // "most POI icons are missing".
            Console.WriteLine($"  [{(dupIds == 0 ? "PASS" : "FAIL")}] duplicate POI ids: {dupIds} of {total} ({distinctIds.Count} distinct)");
            // Do NOT assume a repeated id means a redundant copy - print what the repeats
            // actually are. If they share a name AND a position they are true duplicates and can
            // be dropped; if they differ in either, then attribute 3607263080 is not a unique
            // POI id and anything built on that assumption is wrong.
            {
                var byId = new Dictionary<ulong, List<MapRender.Poi.PoiFeature>>();
                foreach (var p in allPois)
                {
                    List<MapRender.Poi.PoiFeature> g;
                    if (!byId.TryGetValue(p.PoiId, out g)) { g = new List<MapRender.Poi.PoiFeature>(); byId[p.PoiId] = g; }
                    g.Add(p);
                }
                int shownGroups = 0, sameEverything = 0, differingGroups = 0;
                foreach (var kv in byId)
                {
                    if (kv.Value.Count < 2) continue;
                    var first = kv.Value[0];
                    bool identical = true;
                    foreach (var p in kv.Value)
                        if (p.Name != first.Name || Math.Abs(p.GlobalX - first.GlobalX) > 0.01
                            || Math.Abs(p.GlobalY - first.GlobalY) > 0.01 || p.TypeId != first.TypeId)
                        { identical = false; break; }
                    if (identical) sameEverything++; else differingGroups++;
                    if (shownGroups++ >= 6) continue;
                    Console.WriteLine($"    id {kv.Key} x{kv.Value.Count} {(identical ? "IDENTICAL" : "DIFFERS")}:");
                    foreach (var p in kv.Value)
                        Console.WriteLine($"       typeId={p.TypeId} kind={p.PointType} ({p.GlobalX:F1},{p.GlobalY:F1}) \"{p.Name}\"");
                }
                Console.WriteLine($"  repeated-id groups: {sameEverything} identical, {differingGroups} differing");
            }
            // How crowded is this at the requested display zoom? A 20x20 icon plus the default
            // 2px collision margin means two pins whose centres are within ~24px suppress one
            // another, so this is the number that decides how many icons can survive at all.
            {
                const double icon = 20.0 + 2 * MapRender.Label.CollisionIndex.DefaultMargin;
                int crowded = 0;
                double nearestSum = 0; int nearestN = 0;
                for (int i = 0; i < allPois.Count; i++)
                {
                    double best = double.MaxValue;
                    for (int j = 0; j < allPois.Count; j++)
                    {
                        if (i == j) continue;
                        double dx = allPois[i].GlobalX - allPois[j].GlobalX;
                        double dy = allPois[i].GlobalY - allPois[j].GlobalY;
                        double d = Math.Sqrt(dx * dx + dy * dy);
                        if (d < best) best = d;
                    }
                    if (best < icon) crowded++;
                    if (best < double.MaxValue) { nearestSum += best; nearestN++; }
                }
                Console.WriteLine($"  crowding at z{displayZoom}: {crowded}/{total} POIs have a neighbour closer than {icon:F0}px" +
                                  (nearestN > 0 ? $"; mean nearest-neighbour {nearestSum / nearestN:F1}px" : ""));
            }
            var kinds = new List<string>();
            foreach (var kv in pointTypes) kinds.Add($"type{kv.Key}={kv.Value}");
            Console.WriteLine("  point kinds: " + string.Join(", ", kinds));
            Console.WriteLine($"  [{(suspicious == 0 ? "PASS" : "FAIL")}] name length-prefix: {suspicious} name(s) still start with a prefix character");
            foreach (var p in sample)
                Console.WriteLine($"    typeId={p.TypeId} kind={p.PointType} at global ({p.GlobalX:F1}, {p.GlobalY:F1})  \"{p.Name}\"");

            if (!online) { Console.WriteLine("  (skipping live catalog check - pass \"online\" to include it)"); return; }

            Console.WriteLine("fetching poiicons catalog...");
            byte[] response;
            using (var http = new System.Net.Http.HttpClient())
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0");
                // Required, not cosmetic: without it the endpoint answers with an XML/HTML error
                // page instead of FRPC (first bytes "<?"), which then fails the magic check.
                http.DefaultRequestHeaders.Accept.ParseAdd("application/x-frpc");
                http.DefaultRequestHeaders.Referrer = new Uri("https://mapy.com/");
                http.DefaultRequestHeaders.Add("Origin", "https://mapy.com");
                using (var content = new System.Net.Http.ByteArrayContent(MapRender.Poi.PoiIconCatalog.BuildRequest()))
                {
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-frpc");
                    var resp = http.PostAsync("https://mapy.com/api/poiagg", content).GetAwaiter().GetResult();
                    resp.EnsureSuccessStatusCode();
                    response = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                }
            }
            var catalog = MapRender.Poi.PoiIconCatalog.Parse(response);
            Console.WriteLine($"  catalog: {catalog.TypeCount} types -> {catalog.IconCount} icons ({response.Length} bytes)");

            int resolved = 0;
            var missing = new List<long>();
            foreach (long t in typeIds)
            {
                MapRender.Poi.PoiIconInfo info;
                if (catalog.TryGetIcon(t, out info)) resolved++;
                else missing.Add(t);
            }
            Console.WriteLine($"  [{(resolved == typeIds.Count ? "PASS" : "PARTIAL")}] {resolved}/{typeIds.Count} of this corpus's typeIds resolve to an icon");
            if (missing.Count > 0) Console.WriteLine("    unresolved: " + string.Join(", ", missing.GetRange(0, Math.Min(20, missing.Count))));

            // Prove the image half of the chain too: build the URL exactly the way the renderer
            // does, fetch it, and decode it. A catalog entry that resolves but whose art 404s or
            // isn't a real PNG would otherwise only show up as silently missing icons on screen.
            var iconDecoder = new GdiImageDecoder();
            int checkedIcons = 0, okIcons = 0;
            using (var http = new System.Net.Http.HttpClient())
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0");
                http.DefaultRequestHeaders.Referrer = new Uri("https://mapy.com/");
                foreach (long t in typeIds)
                {
                    if (checkedIcons >= 5) break;
                    MapRender.Poi.PoiIconInfo info;
                    if (!catalog.TryGetIcon(t, out info)) continue;
                    checkedIcons++;
                    string url = MapRender.Poi.PoiIconCatalog.IconUrl(info.Id, 2.0);
                    try
                    {
                        byte[] png = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
                        var img = iconDecoder.Decode(png);
                        okIcons++;
                        Console.WriteLine($"    typeId {t} -> icon {info.Id} ({info.Width}x{info.Height} declared): {png.Length}B, decoded {img.Width}x{img.Height}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"    typeId {t} -> icon {info.Id}: FAILED {ex.Message}  ({url})");
                    }
                }
            }
            Console.WriteLine($"  [{(okIcons == checkedIcons && checkedIcons > 0 ? "PASS" : "FAIL")}] {okIcons}/{checkedIcons} sampled icon images fetched and decoded");
        }

        /// <summary>Stage A9 (RENDERER-PLAN.md's Phase 6d/7 implementation plan): hand-computed
        /// SAT correctness cases for CollisionIndex, run directly against real geometry - not
        /// against any .br4 data. The last case is the one that actually proves the OBB/SAT
        /// path is doing real work rather than silently degrading to an AABB test: two convex
        /// shapes whose AXIS-ALIGNED BOUNDING BOXES overlap (so a naive AABB check would wrongly
        /// report a collision) but whose true rotated shapes do not intersect.</summary>
        private static void CollisionTest()
        {
            int pass = 0, fail = 0;
            void Check(string name, bool expected, bool actual)
            {
                bool ok = expected == actual;
                Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}: expected collision={expected}, got {actual}");
                if (ok) pass++; else fail++;
            }

            MapRender.Label.CollisionQuad Square(float x, float y, float size) =>
                MapRender.Label.CollisionQuad.AxisAligned(x, y, size, size);

            // A 45deg-rotated square ("diamond") of vertex-radius r centered at (cx,cy) - the
            // region |x-cx|+|y-cy| <= r, corners in proper cyclic (not diagonal-pair) order.
            MapRender.Label.CollisionQuad Diamond(float cx, float cy, float r) =>
                new MapRender.Label.CollisionQuad(
                    new Vec2(cx + r, cy), new Vec2(cx, cy + r),
                    new Vec2(cx - r, cy), new Vec2(cx, cy - r));

            MapRender.Label.Collidable OneBox(MapRender.Label.CollisionQuad q, ulong order) => new MapRender.Label.Collidable
            {
                Boxes = new[] { q },
                Margin = 0f,
                StaticOrder = order,
                Layer = 0,
                CanCollideWith = 1, // bit 0
            };

            Console.WriteLine("collisiontest - hand-computed SAT correctness cases:");

            // 1. Two identical squares - must collide.
            {
                var idx = new MapRender.Label.CollisionIndex();
                idx.Reset(1000, 1000);
                bool firstOk = idx.TryPlace(OneBox(Square(0, 0, 10), 0));
                bool secondOk = idx.TryPlace(OneBox(Square(0, 0, 10), 1));
                Check("identical squares collide", true, firstOk && !secondOk);
            }

            // 2. Same two squares, second shifted far away (gap 10 >> margin 0) - must NOT collide.
            {
                var idx = new MapRender.Label.CollisionIndex();
                idx.Reset(1000, 1000);
                bool firstOk = idx.TryPlace(OneBox(Square(0, 0, 10), 0));
                bool secondOk = idx.TryPlace(OneBox(Square(20, 0, 10), 1));
                Check("separated squares do not collide", false, !(firstOk && secondOk));
            }

            // 3. Diamond genuinely overlapping the square - both AABB and true SAT agree yes.
            //    Square A: (0,0)-(2,2). Diamond center (2.5,2.5) r=1.6: min L1 distance from A
            //    to diamond center is |2-2.5|+|2-2.5|=1.0 <= 1.6 -> real overlap.
            {
                var idx = new MapRender.Label.CollisionIndex();
                idx.Reset(1000, 1000);
                bool firstOk = idx.TryPlace(OneBox(Square(0, 0, 2), 0));
                bool secondOk = idx.TryPlace(OneBox(Diamond(2.5f, 2.5f, 1.6f), 1));
                Check("overlapping diamond vs square collide (AABB and SAT agree)", true, firstOk && !secondOk);
            }

            // 4. THE proof case. Square A: (0,0)-(2,2). Diamond center (3.5,3.5) r=1.6:
            //    AABB of diamond is [1.9,5.1]x[1.9,5.1], which overlaps AABB A=[0,2]x[0,2] in
            //    the tiny corner [1.9,2]x[1.9,2] - a naive AABB test says "maybe collide".
            //    But the true minimum L1 distance from square A to the diamond's center is
            //    |2-3.5|+|2-3.5|=3.0 > r=1.6, so the real rotated shapes do NOT intersect.
            //    A correct SAT implementation must accept both; an AABB-only implementation
            //    would wrongly reject the second.
            {
                var idx = new MapRender.Label.CollisionIndex();
                idx.Reset(1000, 1000);
                bool firstOk = idx.TryPlace(OneBox(Square(0, 0, 2), 0));
                bool secondOk = idx.TryPlace(OneBox(Diamond(3.5f, 3.5f, 1.6f), 1));
                Check("AABB-overlapping but SAT-separated diamond does NOT collide (the real OBB proof)", false, !(firstOk && secondOk));
            }

            // 5. ORDER INDEPENDENCE - the property behind the real reported "house numbers and
            //    trail names appear in and out constantly while panning" bug. The label engine
            //    used to call TryPlace inline while walking a Dictionary of active tiles, and
            //    derived each candidate's `minor` priority from a counter incremented in that
            //    same walk. A Dictionary's enumeration order changes as entries are added and
            //    removed, so the same on-screen label set could be arbitrated in a different
            //    order - and with different priorities - on consecutive rebuilds, handing the
            //    win to a different candidate each time. The fix is the real engine's own
            //    design (CCollisionObject::CollisionOrderComparator + an explicit introsort):
            //    give every candidate a STABLE content-derived order, sort, then place. This
            //    checks exactly that - the same candidates presented in several different input
            //    orders must produce an identical accepted set.
            {
                var quads = new[]
                {
                    Square(0, 0, 10), Square(5, 5, 10), Square(12, 0, 10),
                    Square(30, 30, 10), Square(33, 33, 10), Square(100, 100, 10),
                };
                // Deliberately NOT in sorted order, and deliberately with priorities that do
                // not follow position - a stable sort must impose the order, not the input.
                var orders = new ulong[] { 40, 10, 50, 20, 30, 60 };

                string AcceptedSetFor(int[] order)
                {
                    var idx = new MapRender.Label.CollisionIndex();
                    idx.Reset(1000, 1000);
                    var items = new List<(MapRender.Label.Collidable c, int id)>();
                    foreach (int i in order) items.Add((OneBox(quads[i], orders[i]), i));
                    // The engine's real pass: sort by StaticOrder, then place in that order.
                    items.Sort((a, b) => a.c.StaticOrder.CompareTo(b.c.StaticOrder));
                    var accepted = new List<int>();
                    foreach (var it in items) if (idx.TryPlace(it.c)) accepted.Add(it.id);
                    accepted.Sort();
                    return string.Join(",", accepted);
                }

                string baseline = AcceptedSetFor(new[] { 0, 1, 2, 3, 4, 5 });
                string reversed = AcceptedSetFor(new[] { 5, 4, 3, 2, 1, 0 });
                string shuffled = AcceptedSetFor(new[] { 3, 0, 5, 1, 4, 2 });
                bool stable = baseline == reversed && baseline == shuffled;
                Console.WriteLine($"  [{(stable ? "PASS" : "FAIL")}] accepted set is independent of input order: " +
                                  $"in-order='{baseline}' reversed='{reversed}' shuffled='{shuffled}'");
                if (stable) pass++; else fail++;
            }

            Console.WriteLine($"{pass} passed, {fail} failed");
        }

        /// <summary>Stage B5's prerequisite check (RENDERER-PLAN.md's Phase 6d/7 implementation
        /// plan): before building LinkedLines-style cross-tile line assembly on the ASSUMPTION
        /// that a road's endpoint on a shared data-tile boundary decodes to bit-identical world
        /// coordinates on both sides, actually verify it against two real adjacent data tiles.
        /// Converts every line endpoint in both tiles to world Mercator meters (tileIndex *
        /// tileSizeMeters + localMeters, same convention TileTransform.Apply uses including its
        /// confirmed Y-flip) and reports the closest cross-tile endpoint pairs by distance - a
        /// near-zero distance confirms exact/near-exact stitching is viable; anything else means
        /// B5 needs an epsilon-match fallback instead of the real engine's exact hash match.</summary>
        private static void LineStitchTest(int dataZ, long x1, long y1, long x2, long y2)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            var tileStore = new FileTileStore(DefaultRoots());
            double tileSizeMeters = Utils.CGeoMath.TileSizeInMercatorsAtZoom(dataZ);

            List<(long typeId, double wx, double wy, string tileTag)> Endpoints(long tx, long ty, string tag)
            {
                var result = new List<(long, double, double, string)>();
                byte[] bytes = tileStore.GetBr4Bytes(dataZ, tx, ty);
                if (bytes == null) { Console.WriteLine($"  {tag}: no file found"); return result; }
                var blocks = Br4Tile.Load(bytes, dataZ);
                foreach (var block in blocks)
                {
                    if (block.LeafReadError != null) continue;
                    foreach (var f in block.Features)
                    {
                        if (!(f.Geometry is MultiLineGeometry ml)) continue;
                        foreach (var line in ml.Lines)
                        {
                            if (line.Count < 2) continue;
                            foreach (var p in new[] { line[0], line[line.Count - 1] })
                            {
                                double wx = tx * tileSizeMeters + p.X;
                                double wy = ty * tileSizeMeters + (tileSizeMeters - p.Y); // same Y-flip convention as TileTransform.Apply
                                result.Add((f.TypeId, wx, wy, tag));
                            }
                        }
                    }
                }
                return result;
            }

            Console.WriteLine($"linestitchtest: dataZ={dataZ} tileSizeMeters={tileSizeMeters:F3}");
            var e1 = Endpoints(x1, y1, $"({x1},{y1})");
            var e2 = Endpoints(x2, y2, $"({x2},{y2})");
            Console.WriteLine($"  {e1.Count} line endpoints in tile 1, {e2.Count} in tile 2");

            var matches = new List<(double dist, long typeId, double x, double y)>();
            foreach (var a in e1)
                foreach (var b in e2)
                {
                    if (a.typeId != b.typeId) continue; // only compare endpoints of the same feature type
                    double dx = a.wx - b.wx, dy = a.wy - b.wy;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    matches.Add((dist, a.typeId, a.wx, a.wy));
                }
            matches.Sort((p, q) => p.dist.CompareTo(q.dist));

            Console.WriteLine("  closest same-typeId cross-tile endpoint pairs (distance in meters):");
            foreach (var m in matches.Take(15))
                Console.WriteLine($"    dist={m.dist:F6}m  typeId={m.typeId}  at world=({m.x:F3},{m.y:F3})");
        }

        private static void LabelTest(int z, long x, long y)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8; // real labels are full of diacritics (Czech) - console defaults to a codepage that mangles them
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string stylePath = Path.Combine(repoRoot, "wasm_styles_17_108_map_map_tourist.xml");

            MapStyle style;
            using (var fs = File.OpenRead(stylePath)) style = StyleReader.Load(fs);

            var tileStore = new FileTileStore(DefaultRoots());
            var imageDecoder = new GdiImageDecoder();

            bool hasData;
            System.Collections.Generic.List<MapRender.Label.LabelCandidate> labels;
            TileRenderer.Render(style, tileStore, imageDecoder, z, (int)x, (int)y, out hasData, out labels);

            Console.WriteLine($"z{z}/{x}/{y}: hasData={hasData}, labels={labels.Count}");
            foreach (var l in labels)
            {
                var ic = System.Globalization.CultureInfo.InvariantCulture;
                if (l.Kind == MapRender.Label.LabelGeometryKind.Line)
                {
                    double len = 0;
                    for (int i = 1; i < l.Polyline.Count; i++)
                    {
                        float dx = l.Polyline[i].X - l.Polyline[i - 1].X, dy = l.Polyline[i].Y - l.Polyline[i - 1].Y;
                        len += Math.Sqrt(dx * dx + dy * dy);
                    }
                    Console.WriteLine($"  [LINE] \"{l.Text}\"  face={l.FaceName}  size={l.Size}  pts={l.Polyline.Count}  length={len.ToString("F0", ic)}  maxAngle={l.MaxCharAngleDeltaDegrees}  spacing={l.Spacing}  repeatDistance={l.RepeatDistance}");
                }
                else
                {
                    Console.WriteLine($"  [PT]   \"{l.Text}\"  face={l.FaceName}  size={l.Size}  fill=0x{l.Fill:X8}  at=({l.X.ToString("F1", ic)}, {l.Y.ToString("F1", ic)})  halign={l.HorizontalAlignment ?? "(none)"}  valign={l.VerticalAlignment ?? "(none)"}  wrap={l.WrapWidth}");
                }
            }
        }

        /// <summary>Round-trip check for LabelCandidateCodec + the composite tile-file layout
        /// DiskTileCache is about to adopt ([version][rleByteCount][RLE pixels][label blob], see
        /// br4-research/PHONE-LABEL-DISK-CACHE-PLAN.md). Deliberately run on the DESKTOP against
        /// a real rendered tile before the phone cache is touched: a silent codec bug would
        /// present on-device as "labels randomly wrong or missing", which is miserable to debug
        /// there, whereas here every field can just be compared directly.
        ///
        /// Also exercises SimpleRlePixelCodec's new offset/count overload against a buffer that
        /// really does have trailing bytes after the RLE run - the exact condition the 2-arg
        /// overload cannot handle (it decodes until encoded.Length) and therefore the exact
        /// thing that would corrupt every cached tile if it were got wrong.</summary>
        private static void LabelCodecTest(int z, long x, long y)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string stylePath = Path.Combine(repoRoot, "wasm_styles_17_108_map_map_tourist.xml");

            MapStyle style;
            using (var fs = File.OpenRead(stylePath)) style = StyleReader.Load(fs);

            var tileStore = new FileTileStore(DefaultRoots());
            var imageDecoder = new GdiImageDecoder();

            bool hasData;
            List<MapRender.Label.LabelCandidate> labels;
            int[] pixels = TileRenderer.Render(style, tileStore, imageDecoder, z, (int)x, (int)y, out hasData, out labels);

            Console.WriteLine($"z{z}/{x}/{y}: hasData={hasData}, labels={labels.Count}, pixels={pixels.Length}");

            // ---- 1. label codec round trip -------------------------------------------------
            byte[] blob = MapRender.Label.LabelCandidateCodec.Write(labels);
            var back = MapRender.Label.LabelCandidateCodec.Read(blob, 0, blob.Length);

            int failures = 0;
            if (back == null || back.Count != labels.Count)
            {
                Console.WriteLine($"  FAIL count: wrote {labels.Count}, read {(back == null ? "null" : back.Count.ToString())}");
                failures++;
            }
            else
            {
                for (int i = 0; i < labels.Count; i++)
                    failures += CompareCandidate(i, labels[i], back[i]);
            }

            double bytesPerLabel = labels.Count == 0 ? 0 : (double)blob.Length / labels.Count;
            Console.WriteLine($"  label blob: {blob.Length} bytes ({bytesPerLabel:F0} B/label)");

            // ---- 2. composite layout + RLE slice round trip --------------------------------
            var bgra = new byte[pixels.Length * 4];
            // System.Buffer explicitly - `using SharpDX.Direct3D11` at the top of this file also
            // brings in a `Buffer` type, so the bare name is ambiguous here (CS0104).
            System.Buffer.BlockCopy(pixels, 0, bgra, 0, bgra.Length);
            var rgb = new byte[pixels.Length * 3];
            for (int i = 0; i < pixels.Length; i++)
            {
                rgb[i * 3] = bgra[i * 4];
                rgb[i * 3 + 1] = bgra[i * 4 + 1];
                rgb[i * 3 + 2] = bgra[i * 4 + 2];
            }
            byte[] encoded = SimpleRlePixelCodec.Encode(rgb, pixels.Length);

            byte[] file;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)2);
                w.Write(encoded.Length);
                w.Write(encoded);
                w.Write(blob);
                w.Flush();
                file = ms.ToArray();
            }

            int version = file[0];
            int rleLen = BitConverter.ToInt32(file, 1);
            const int headerLen = 1 + 4;
            byte[] rgbBack = SimpleRlePixelCodec.Decode(file, headerLen, rleLen, pixels.Length);
            var labelsBack = MapRender.Label.LabelCandidateCodec.Read(
                file, headerLen + rleLen, file.Length - headerLen - rleLen);

            if (version != 2) { Console.WriteLine("  FAIL version byte"); failures++; }
            if (rgbBack.Length != rgb.Length) { Console.WriteLine("  FAIL rgb length"); failures++; }
            else
            {
                for (int i = 0; i < rgb.Length; i++)
                    if (rgb[i] != rgbBack[i])
                    {
                        Console.WriteLine($"  FAIL pixel byte {i}: {rgb[i]} != {rgbBack[i]}");
                        failures++;
                        break;
                    }
            }
            if (labelsBack == null || labelsBack.Count != labels.Count)
            {
                Console.WriteLine("  FAIL labels-after-composite count");
                failures++;
            }
            else
            {
                for (int i = 0; i < labels.Count; i++)
                    failures += CompareCandidate(i, labels[i], labelsBack[i]);
            }

            Console.WriteLine($"  composite file: {file.Length} bytes (header {headerLen} + rle {rleLen} + labels {blob.Length})");
            Console.WriteLine(failures == 0 ? "  OK - all fields round-tripped" : $"  {failures} FAILURE(S)");
        }

        /// <summary>Field-by-field compare of a label candidate against its round-tripped copy.
        /// Exact equality throughout, including on the floats: nothing here is computed on the
        /// way through the codec, the bytes are just copied, so anything other than bit-identical
        /// is a real bug rather than rounding.</summary>
        private static int CompareCandidate(int idx, MapRender.Label.LabelCandidate a, MapRender.Label.LabelCandidate b)
        {
            int bad = 0;
            Action<string, object, object> check = (name, av, bv) =>
            {
                bool equal = av == null ? bv == null : av.Equals(bv);
                if (!equal)
                {
                    Console.WriteLine($"  FAIL [{idx}] {name}: {av ?? "(null)"} != {bv ?? "(null)"}");
                    bad++;
                }
            };

            check("Text", a.Text, b.Text);
            check("FaceName", a.FaceName, b.FaceName);
            check("Size", a.Size, b.Size);
            check("Fill", a.Fill, b.Fill);
            check("HaloFill", a.HaloFill, b.HaloFill);
            check("HaloRadius", a.HaloRadius, b.HaloRadius);
            check("WrapWidth", a.WrapWidth, b.WrapWidth);
            check("VerticalAlignment", a.VerticalAlignment, b.VerticalAlignment);
            check("HorizontalAlignment", a.HorizontalAlignment, b.HorizontalAlignment);
            check("JustifyAlignment", a.JustifyAlignment, b.JustifyAlignment);
            check("Kind", a.Kind, b.Kind);
            check("X", a.X, b.X);
            check("Y", a.Y, b.Y);
            check("MaxCharAngleDeltaDegrees", a.MaxCharAngleDeltaDegrees, b.MaxCharAngleDeltaDegrees);
            check("Spacing", a.Spacing, b.Spacing);
            check("RepeatDistance", a.RepeatDistance, b.RepeatDistance);
            check("PerpendicularOffset", a.PerpendicularOffset, b.PerpendicularOffset);
            check("Margin", a.Margin, b.Margin);
            check("DrawOrderIndex", a.DrawOrderIndex, b.DrawOrderIndex);

            // PartVertexStarts is intentionally not serialized (always null pre-assembly - see
            // LabelCandidateCodec.WriteOne). Assert the INPUT really is null rather than skipping
            // the field silently: if a future change ever starts populating it before the cache
            // sees it, this test is where that should surface, not in mysteriously misplaced
            // repeat anchors on-device.
            if (a.PartVertexStarts != null)
            {
                Console.WriteLine($"  FAIL [{idx}] PartVertexStarts was NOT null pre-assembly - the codec's skip-it assumption is broken");
                bad++;
            }
            if (b.PartVertexStarts != null)
            {
                Console.WriteLine($"  FAIL [{idx}] PartVertexStarts came back non-null");
                bad++;
            }

            if (a.Polyline == null)
            {
                if (b.Polyline != null) { Console.WriteLine($"  FAIL [{idx}] Polyline: null != non-null"); bad++; }
            }
            else if (b.Polyline == null || a.Polyline.Count != b.Polyline.Count)
            {
                Console.WriteLine($"  FAIL [{idx}] Polyline count: {a.Polyline.Count} != {(b.Polyline == null ? "null" : b.Polyline.Count.ToString())}");
                bad++;
            }
            else
            {
                for (int i = 0; i < a.Polyline.Count; i++)
                {
                    if (a.Polyline[i].X != b.Polyline[i].X || a.Polyline[i].Y != b.Polyline[i].Y)
                    {
                        Console.WriteLine($"  FAIL [{idx}] Polyline[{i}]: ({a.Polyline[i].X},{a.Polyline[i].Y}) != ({b.Polyline[i].X},{b.Polyline[i].Y})");
                        bad++;
                        break;
                    }
                }
            }

            return bad;
        }

        /// <summary>Desktop gate for MapyGeometryCodec (br4-research/PHONE-ROUTE-BACKEND-PLAN.md
        /// step 2, "routecodectest"), run against the 5 byte-exact reference responses committed
        /// under br4-research/planroute_data/tplanner-response-{car,bike,walk,boat,pt}.bin. Checks
        /// the exact numbers already measured and recorded in PHONE-ROUTE-PLANNING-FORMAT.md:
        /// - 17 real absolute waypoint codes round-trip byte-identically through EncodePoint
        /// - walk decodes to 8 points / 364 m; car to 4878 points / 377,405 m; the PT trip's whole-
        ///   trip geometry to 3974 points / 364,725 m
        /// - the PT response's items[].distance sums to exactly 362,983, matching its own
        ///   totalLength (a DIFFERENT number from the geometry-decode length above - both are
        ///   correct, they measure different things; see the format doc)
        /// Distances are measured with a flat-earth approximation good to well under 1% at these
        /// scales (matches the tolerances already validated in the format doc), not a full
        /// geodesic - this is a sanity gate, not a mapping-grade distance calculator.</summary>
        private static void RouteCodecTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string dataDir = Path.Combine(repoRoot, "br4-research", "planroute_data");

            int failures = 0;

            // ---- 1. absolute waypoint code round-trip -------------------------------------
            // Codes pulled from 5 real captures - see tplanner-waypoint-codes.json for the same
            // data (alongside the lon/lat mapy.com itself showed for each) in case this ever needs
            // regenerating from a fresh HAR. The lon/lat there are printed at limited decimal
            // precision though - re-encoding THAT would round-trip to a neighbouring quantum on a
            // few of these (quantum is ~0.15 m; a truncated decimal is easily that far off). The
            // gate that actually matters, and that IS exactly byte-identical, is decode -> encode
            // on the code's own already-quantized value, not on a human-rounded decimal.
            var waypointCodes = new[]
            {
                "9gzjpxXsXH", "9gz1uxXrkc", "9pYo9xWsm7", "9pYqpxWsiS", "9pYmVxW9-C",
                "9ppCNxWWTz", "9hC.oxXv7y", "9hC5nxXvsN", "9hC0TxXtxZ", "9hC0ixXtwi", "9gznExXsoj",
            };
            foreach (string code in waypointCodes)
            {
                MapRender.Route.GeoPoint p;
                if (!MapRender.Route.MapyGeometryCodec.TryDecodePoint(code, out p))
                {
                    Console.WriteLine("  FAIL waypoint decode: " + code + " did not parse");
                    failures++;
                    continue;
                }
                string encoded = MapRender.Route.MapyGeometryCodec.EncodePoint(p.Lon, p.Lat);
                if (encoded != code)
                {
                    Console.WriteLine("  FAIL waypoint round-trip: " + code + " -> decoded (" + p.Lon + "," + p.Lat + ") -> encoded " + encoded);
                    failures++;
                }
            }
            Console.WriteLine("waypoint round-trip: " + waypointCodes.Length + " codes checked");

            // ---- 2. per-mode geometry decode -----------------------------------------------
            // walk/car use the ORIGINAL exploratory captures (short 364 m walk / 377 km car) that
            // the format doc's numbers were actually measured against - the later "walk"/"car"
            // mode-comparison HARs (tplanner-response-walk.bin/tplanner-response-car.bin, used by
            // routereqtest for their matched REQUEST bodies) happen to be different, longer real
            // routes and were never claimed to match these point counts.
            failures += CheckModeGeometry(dataDir, "walk-original", expectedPoints: 8, expectedMeters: 364, toleranceFraction: 0.02);
            failures += CheckModeGeometry(dataDir, "car-original", expectedPoints: 4878, expectedMeters: 377405, toleranceFraction: 0.005);
            failures += CheckModeGeometry(dataDir, "pt", expectedPoints: 3974, expectedMeters: 364725, toleranceFraction: 0.005);

            // ---- 3. PT items[].distance sum vs totalLength ----------------------------------
            string ptPath = Path.Combine(dataDir, "tplanner-response-pt.bin");
            var ptMsg = MapRender.Frpc.FrpcReader.Decode(File.ReadAllBytes(ptPath));
            var ptRoot = ptMsg.Value as IDictionary<string, object>;
            var ptData = NavigateToData(ptRoot);
            if (ptData == null)
            {
                Console.WriteLine("  FAIL: could not navigate to PT data struct");
                failures++;
            }
            else
            {
                var items = ptData.ContainsKey("items") ? ptData["items"] as List<object> : null;
                double distanceSum = 0;
                if (items != null)
                {
                    foreach (object itemObj in items)
                    {
                        var item = itemObj as IDictionary<string, object>;
                        if (item != null && item.ContainsKey("distance"))
                            distanceSum += Convert.ToDouble(item["distance"]);
                    }
                }
                var altRoutes = ptRoot != null && ptRoot.ContainsKey("altRoutes") ? ptRoot["altRoutes"] as List<object> : null;
                var alt0 = altRoutes != null && altRoutes.Count > 0 ? altRoutes[0] as IDictionary<string, object> : null;
                double totalLength = alt0 != null && alt0.ContainsKey("totalLength") ? Convert.ToDouble(alt0["totalLength"]) : -1;

                bool ok = distanceSum == 362983 && totalLength == 362983;
                Console.WriteLine((ok ? "  OK" : "  FAIL") + " PT items[].distance sum=" + distanceSum + ", totalLength=" + totalLength + " (expected 362983)");
                if (!ok) failures++;
            }

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "routecodectest: ALL PASS" : "routecodectest: " + failures + " FAILURE(S)");
        }

        /// <summary>Decodes one mode's committed response and checks point count / total geometry
        /// length against the numbers recorded in the format doc. toleranceFraction is generous
        /// (the format doc itself records geometry-decode length landing at 100.0-100.1% of the
        /// response's own stated length, never exact - quantization plus the polyline being a
        /// slightly different measurement than the routing engine's own arc-length).</summary>
        private static int CheckModeGeometry(string dataDir, string mode, int expectedPoints, double expectedMeters, double toleranceFraction)
        {
            string path = Path.Combine(dataDir, "tplanner-response-" + mode + ".bin");
            var msg = MapRender.Frpc.FrpcReader.Decode(File.ReadAllBytes(path));
            var root = msg.Value as IDictionary<string, object>;
            var data = NavigateToData(root);
            if (data == null || !data.ContainsKey("geometry"))
            {
                Console.WriteLine("  FAIL " + mode + ": could not find data.geometry");
                return 1;
            }

            string geometry = data["geometry"] as string;
            List<MapRender.Route.GeoPoint> pts = MapRender.Route.MapyGeometryCodec.Decode(geometry);
            double meters = FlatEarthLength(pts);

            bool pointsOk = pts.Count == expectedPoints;
            bool lengthOk = Math.Abs(meters - expectedMeters) <= expectedMeters * toleranceFraction;

            Console.WriteLine((pointsOk && lengthOk ? "  OK" : "  FAIL") + " " + mode + ": " + pts.Count +
                " points (expected " + expectedPoints + "), " + meters.ToString("F0") +
                " m (expected " + expectedMeters.ToString("F0") + ")");

            return (pointsOk && lengthOk) ? 0 : 1;
        }

        /// <summary>altRoutes[0].routes[0].routes[0].data - the leg-geometry struct's fixed
        /// location, per PHONE-ROUTE-PLANNING-FORMAT.md ("the geometry hangs off the FIRST echoed
        /// waypoint, not off the alternative").</summary>
        private static IDictionary<string, object> NavigateToData(IDictionary<string, object> root)
        {
            if (root == null) return null;
            var altRoutes = root.ContainsKey("altRoutes") ? root["altRoutes"] as List<object> : null;
            var alt0 = altRoutes != null && altRoutes.Count > 0 ? altRoutes[0] as IDictionary<string, object> : null;
            var routes = alt0 != null && alt0.ContainsKey("routes") ? alt0["routes"] as List<object> : null;
            var routes0 = routes != null && routes.Count > 0 ? routes[0] as IDictionary<string, object> : null;
            var subRoutes = routes0 != null && routes0.ContainsKey("routes") ? routes0["routes"] as List<object> : null;
            var sub0 = subRoutes != null && subRoutes.Count > 0 ? subRoutes[0] as IDictionary<string, object> : null;
            return sub0 != null && sub0.ContainsKey("data") ? sub0["data"] as IDictionary<string, object> : null;
        }

        /// <summary>Sum of flat-earth segment distances (equirectangular approximation, accurate
        /// to well under 1% at Czech latitudes and route scales) - a sanity check, not a geodesic.</summary>
        private static double FlatEarthLength(List<MapRender.Route.GeoPoint> pts)
        {
            const double metersPerDegreeLat = 111320.0;
            double total = 0;
            for (int i = 1; i < pts.Count; i++)
            {
                double latMid = (pts[i].Lat + pts[i - 1].Lat) * 0.5;
                double metersPerDegreeLon = metersPerDegreeLat * Math.Cos(latMid * Math.PI / 180.0);
                double dx = (pts[i].Lon - pts[i - 1].Lon) * metersPerDegreeLon;
                double dy = (pts[i].Lat - pts[i - 1].Lat) * metersPerDegreeLat;
                total += Math.Sqrt(dx * dx + dy * dy);
            }
            return total;
        }

        /// <summary>Desktop gate for RoutePlanProtocol.BuildRouteRequest (backend plan step 3,
        /// "routereqtest"): rebuilds the request for all 5 captured modes from their own decoded
        /// values and byte-diffs against the real captured body, exactly as PhotoBatchTest does for
        /// the photo batch call. This is the gate that actually proves the per-mode key-presence
        /// rules (departure omitted for boat, alter omitted for PT, ...) rather than just the happy
        /// path - see PHONE-ROUTE-BACKEND-PLAN.md. Waypoint lon/lat are decoded from each request's
        /// OWN geometry code (not retyped by hand) so this never drifts from the captures.</summary>
        private static void RouteReqTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string dataDir = Path.Combine(repoRoot, "br4-research", "planroute_data");

            int failures = 0;

            failures += CheckRoundTrip(dataDir, "car",
                Wp(15305988, "pubt", "9gz2wxXsFJ"), Wp(15305980, "pubt", "9h4H5xY41I"),
                111, new MapRender.Route.RouteRequestOptions { UseTraffic = true, AvoidFerries = false, Alter = true });

            failures += CheckRoundTrip(dataDir, "bike",
                Wp(15305988, "pubt", "9gz2wxXsFJ"), Wp(15305980, "pubt", "9h4H5xY41I"),
                121, new MapRender.Route.RouteRequestOptions { UseTraffic = false, AvoidFerries = false, Alter = true });

            failures += CheckRoundTrip(dataDir, "walk",
                Wp(15305988, "pubt", "9gz2wxXsFJ"), Wp(15305980, "pubt", "9h4H5xY41I"),
                132, new MapRender.Route.RouteRequestOptions { UseTraffic = false, AvoidFerries = false, Alter = true });

            failures += CheckRoundTrip(dataDir, "boat",
                Wp(15305988, "pubt", "9gz2wxXsFJ"), Wp(15305980, "pubt", "9h4H5xY41I"),
                144, new MapRender.Route.RouteRequestOptions { UseTraffic = false, AvoidFerries = false, Alter = true, Departure = null });

            var ptWp1 = Wp(12985655, "firm", "9gzjpxXsXH");
            ptWp1.FavoriteId = "0";
            failures += CheckRoundTrip(dataDir, "pt",
                Wp(11188625, "addr", "9pYo9xWsm7"), ptWp1,
                200, new MapRender.Route.RouteRequestOptions
                {
                    UseTraffic = false, AvoidFerries = false, Alter = null,
                    DateTimeLocal = new DateTime(2026, 9, 10, 18, 8, 15), Index = 0,
                });

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "routereqtest: ALL PASS" : "routereqtest: " + failures + " FAILURE(S)");
        }

        private static MapRender.Route.RouteRequestWaypoint Wp(long id, string source, string geometryCode)
        {
            MapRender.Route.GeoPoint p;
            if (!MapRender.Route.MapyGeometryCodec.TryDecodePoint(geometryCode, out p))
                throw new FormatException("bad waypoint code in test fixture: " + geometryCode);
            return new MapRender.Route.RouteRequestWaypoint { Id = id, Source = source, Lon = p.Lon, Lat = p.Lat };
        }

        private static int CheckRoundTrip(string dataDir, string mode,
            MapRender.Route.RouteRequestWaypoint wp0, MapRender.Route.RouteRequestWaypoint wp1,
            int criterion, MapRender.Route.RouteRequestOptions options)
        {
            string path = Path.Combine(dataDir, "tplanner-request-" + mode + ".bin");
            byte[] captured = File.ReadAllBytes(path);

            byte[] rebuilt = MapRender.Route.RoutePlanProtocol.BuildRouteRequest(
                new[] { wp0, wp1 }, criterion, options);

            bool identical = rebuilt.Length == captured.Length;
            if (identical)
                for (int i = 0; i < rebuilt.Length; i++)
                    if (rebuilt[i] != captured[i]) { identical = false; break; }

            Console.WriteLine((identical ? "  OK" : "  FAIL") + " " + mode + ": rebuilt " + rebuilt.Length +
                " bytes (captured " + captured.Length + " bytes)");
            if (!identical)
            {
                Console.WriteLine("    rebuilt : " + BitConverter.ToString(rebuilt).Replace("-", " "));
                Console.WriteLine("    captured: " + BitConverter.ToString(captured).Replace("-", " "));
            }
            return identical ? 0 : 1;
        }

        /// <summary>Desktop gate for RoutePlanProtocol.ParseRouteResponse - the gate that was
        /// MISSING, and whose absence let four wrong field types reach a real device:
        /// `status`, `tripID`, `routeID` and `routePersistentID` are all Int64 on the wire but
        /// were modeled as strings, so each silently parsed to null/0. `status` was the fatal one -
        /// RoutePlannerClient compared it against "OK", got null, and rejected every successful
        /// plan, which on the phone looked like "Trasu se nepodarilo naplanovat" for a request that
        /// had actually worked perfectly.
        ///
        /// The lesson this encodes: routecodectest/routereqtest/routeranktest between them covered
        /// the codec, the request bytes and the ranker - every part EXCEPT turning a real response
        /// into the model the UI reads. A parse gate is cheap and catches a whole class of silent
        /// type mismatches that no amount of request-side verification can.
        ///
        /// Assertions are pinned to the committed captures' real values (printed by this same
        /// command when it fails, so re-pinning against a new capture is mechanical).</summary>
        private static void RouteParseTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string dataDir = Path.Combine(repoRoot, "br4-research", "planroute_data");

            int failures = 0;

            // ---- every capture parses with a real 200 status --------------------------------
            foreach (string mode in new[] { "car", "bike", "walk", "boat", "pt", "car-original", "walk-original" })
            {
                MapRender.Route.RoutePlan plan = ParseCapture(dataDir, mode);
                bool ok = plan.Status == 200 && plan.StatusMessage == "OK" && plan.Alternatives.Count > 0;
                if (!ok) failures++;
                Console.WriteLine((ok ? "  OK  " : "  FAIL") + " " + mode.PadRight(14) +
                    " status=" + plan.Status + " msg=\"" + plan.StatusMessage + "\" alternatives=" + plan.Alternatives.Count +
                    " criterions=" + plan.PlanableCriterions.Count);
            }

            // ---- car/walk: the geometry really lands in the model, not just in the codec -----
            Console.WriteLine();
            failures += CheckLegGeometry(dataDir, "walk-original", 8);
            failures += CheckLegGeometry(dataDir, "car-original", 4878);

            // ---- PT: the itinerary half of the model ----------------------------------------
            Console.WriteLine();
            MapRender.Route.RoutePlan pt = ParseCapture(dataDir, "pt");
            MapRender.Route.RouteAlternative alt = pt.Alternatives[0];

            failures += Expect("pt totalLength", alt.TotalLengthMeters, 362983);
            failures += Expect("pt transit items", alt.TransitItems == null ? -1 : alt.TransitItems.Count, 11);
            failures += Expect("pt geometry points (deduped)", alt.TransitGeometry == null ? -1 : alt.TransitGeometry.Count, 3779);

            int rides = 0, ridesWithTrip = 0, ridesWithHeadsign = 0;
            foreach (MapRender.Route.RouteTransitLeg leg in alt.TransitItems)
            {
                if (leg.Kind != MapRender.Route.RouteLegKind.Ride) continue;
                rides++;
                if (leg.TripId != 0) ridesWithTrip++;
                if (!string.IsNullOrEmpty(leg.Headsign)) ridesWithHeadsign++;
            }
            // Every ride leg must carry a usable tripID and a real headsign - these are exactly the
            // fields RouteRefresh and the nav panel are built on, and both were silently null.
            failures += Expect("pt ride legs", rides, 4);
            failures += Expect("pt rides with tripID", ridesWithTrip, rides);
            failures += Expect("pt rides with headsign", ridesWithHeadsign, rides);

            double total = -1;
            foreach (MapRender.Route.RoutePayment p in alt.Payments)
                if (p.Kind == "price") total = p.Price;
            failures += Expect("pt total price (CZK, a float - NOT haleru)", total, 801.5);

            // StopsToAlight ("za N zastavek") pinned against real Prague geography, checked by
            // hand against the actual line: metro C Hlavni nadrazi -> I.P.Pavlova is genuinely
            // 2 stops travelled (via Muzeum).
            int[] expectedStopsToAlight = { 1, 6, 2, 5 };
            int rideIdx = 0;
            foreach (MapRender.Route.RouteTransitLeg leg in alt.TransitItems)
            {
                if (leg.Kind != MapRender.Route.RouteLegKind.Ride) continue;
                failures += Expect("pt ride[" + rideIdx + "] (" + leg.RouteName + ") stopsToAlight",
                    leg.StopsToAlight, expectedStopsToAlight[rideIdx]);
                // RiddenStops (the per-stop itinerary expansion - real user request) must be the
                // SAME scan as StopsToAlight, just keeping the stops instead of only counting them
                // - Count is always StopsToAlight+1 (boarding through alighting inclusive), every
                // entry needs a real stop name, and departure times must be non-decreasing along
                // the ride (a real ISO-8601 string comparison works here since every stop is the
                // same trip, same day, same "YYYY-MM-DDTHH:MM:SS" format - lexicographic order IS
                // chronological order for that shape).
                failures += Expect("pt ride[" + rideIdx + "] riddenStops.Count",
                    leg.RiddenStops.Count, leg.StopsToAlight + 1);
                bool namesOk = true, timesOk = true;
                string prevDeparture = null;
                foreach (var stop in leg.RiddenStops)
                {
                    if (string.IsNullOrEmpty(stop.StopName)) namesOk = false;
                    if (prevDeparture != null && !string.IsNullOrEmpty(stop.DepartureIso) &&
                        string.CompareOrdinal(stop.DepartureIso, prevDeparture) < 0) timesOk = false;
                    if (!string.IsNullOrEmpty(stop.DepartureIso)) prevDeparture = stop.DepartureIso;
                }
                Console.WriteLine((namesOk ? "  OK  " : "  FAIL") + " pt ride[" + rideIdx + "] riddenStops all have a name");
                Console.WriteLine((timesOk ? "  OK  " : "  FAIL") + " pt ride[" + rideIdx + "] riddenStops departure times non-decreasing");
                if (!namesOk) failures++;
                if (!timesOk) failures++;
                rideIdx++;
            }

            Console.WriteLine();
            Console.WriteLine("  first ride leg, as the nav panel would read it:");
            foreach (MapRender.Route.RouteTransitLeg leg in alt.TransitItems)
            {
                if (leg.Kind != MapRender.Route.RouteLegKind.Ride) continue;
                Console.WriteLine("    " + leg.RouteName + " (" + leg.VehicleKind + ")  " +
                    leg.StartStopName + " -> " + leg.EndStopName +
                    "  smer " + (leg.Headsign ?? "(none)") +
                    "  tripID=" + leg.TripId +
                    "  platform=" + (leg.StartPlatform ?? "(none)") +
                    "  stand=" + (leg.BoardingStand ?? "(none)") +
                    "  stopsToAlight=" + leg.StopsToAlight);
                foreach (var stop in leg.RiddenStops)
                    Console.WriteLine("      " + stop.ArrivalIso + " / " + stop.DepartureIso + "  " + stop.StopName);
            }

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "routeparsetest: ALL PASS" : "routeparsetest: " + failures + " FAILURE(S)");
        }

        private static MapRender.Route.RoutePlan ParseCapture(string dataDir, string mode)
        {
            string path = Path.Combine(dataDir, "tplanner-response-" + mode + ".bin");
            return MapRender.Route.RoutePlanProtocol.ParseRouteResponse(File.ReadAllBytes(path));
        }

        private static int CheckLegGeometry(string dataDir, string mode, int expectedPoints)
        {
            MapRender.Route.RoutePlan plan = ParseCapture(dataDir, mode);
            var alt = plan.Alternatives[0];
            int points = alt.Legs.Count > 0 ? alt.Legs[0].Geometry.Count : -1;
            return Expect(mode + " leg[0] geometry points", points, expectedPoints);
        }

        /// <summary>Ad hoc diagnostic (2026-09-12, real user report: "renders the white outline
        /// but no balloon") for the new start/finish balloon markers - RouteModule reads its
        /// endpoints off alt.Stops[0]/[last].Mark, so this just prints what that actually parses
        /// to for every captured mode, to rule the PARSE side in/out before chasing a WinRT-side
        /// bug.</summary>
        private static void StopsDump()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string dataDir = Path.Combine(repoRoot, "br4-research", "planroute_data");

            foreach (string mode in new[] { "car", "bike", "walk", "boat", "pt", "car-original", "walk-original" })
            {
                MapRender.Route.RoutePlan plan = ParseCapture(dataDir, mode);
                Console.WriteLine(mode + ": alternatives=" + plan.Alternatives.Count);
                for (int a = 0; a < plan.Alternatives.Count; a++)
                {
                    var alt = plan.Alternatives[a];
                    Console.WriteLine("  alt[" + a + "] stops=" + alt.Stops.Count);
                    for (int s = 0; s < alt.Stops.Count; s++)
                    {
                        var stop = alt.Stops[s];
                        Console.WriteLine("    [" + s + "] " + stop.Name + "  mark=(" + stop.Mark.Lon + "," + stop.Mark.Lat + ")");
                    }
                }
            }
        }

        /// <summary>Tolerance-taking overload - lat/lon comparisons need a much tighter epsilon
        /// than the default 0.001 (a thousandth of a degree is ~110 m), and fractions need a
        /// looser one.</summary>
        private static int Expect(string what, double actual, double expected, double tolerance)
        {
            bool ok = Math.Abs(actual - expected) < tolerance;
            Console.WriteLine((ok ? "  OK  " : "  FAIL") + " " + what + " = " + actual +
                (ok ? "" : "  (expected " + expected + " +/- " + tolerance + ")"));
            return ok ? 0 : 1;
        }

        private static int Expect(string what, double actual, double expected)
        {
            bool ok = Math.Abs(actual - expected) < 0.001;
            Console.WriteLine((ok ? "  OK  " : "  FAIL") + " " + what + " = " + actual +
                (ok ? "" : "  (expected " + expected + ")"));
            return ok ? 0 : 1;
        }

        private static int ExpectString(string what, string actual, string expected)
        {
            bool ok = string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
            Console.WriteLine((ok ? "  OK  " : "  FAIL") + " " + what + " = \"" + actual + "\"" +
                (ok ? "" : "  (expected \"" + expected + "\")"));
            return ok ? 0 : 1;
        }

        /// <summary>Desktop gate for PoiModule's new linestring-POI rendering (Prague's metro-line
        /// overlay, source="base", title "Trasa metra A/B/C" - reverse-engineered from a real
        /// poiagg/lookupbox capture, br4-research/poiagg_prague_metro). Runs the EXACT same parse
        /// path PoiModule.StartBlockFetch uses in production - PoiAggProtocol.ParseLookupResponse
        /// then MapyGeometryCodec.Decode on each linestring marker's geometry - against the three
        /// real "lookupbox" responses extracted from that capture (br4-research/planroute_data/
        /// poiagg_metro_resp_0.b64), so a wrong FRPC field type (see [[frpc-field-types-must-be-
        /// checked]]) or a codec regression fails here before it ever reaches a device.</summary>
        private static void PoiLineTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string path = Path.Combine(repoRoot, "br4-research", "planroute_data", "poiagg_metro_resp_0.b64");

            int failures = 0;
            byte[] bytes = DecodeFrpcFile(path);
            MapRender.Poi.PoiLookupResult result = MapRender.Poi.PoiAggProtocol.ParseLookupResponse(bytes);

            failures += Expect("response status", result.Status, 200);

            var lines = new System.Collections.Generic.List<MapRender.Poi.PoiMarker>();
            foreach (MapRender.Poi.PoiMarker m in result.Markers)
                if (m.Geometry != null && m.Geometry.Type == "linestring") lines.Add(m);

            failures += Expect("linestring markers found", lines.Count, 3);

            // Pinned against the real capture: A/B/C, in this exact order, with their real PID
            // line colours (also RouteModule's own metro-segment palette source - see
            // RouteModule.MetroABrush/MetroBBrush/MetroCBrush's own doc comment on why POI-line
            // dimming exists at all: these are within a few hex digits of each other by design).
            string[] expectedTitles = { "Trasa metra A", "Trasa metra B", "Trasa metra C" };
            string[] expectedColors = { "#00713d", "#e19122", "#D52B30" };

            for (int i = 0; i < lines.Count && i < expectedTitles.Length; i++)
            {
                MapRender.Poi.PoiMarker m = lines[i];
                failures += ExpectString("line[" + i + "] title", m.Title, expectedTitles[i]);

                object colorObj;
                string color = (m.Geometry.Style != null && m.Geometry.Style.TryGetValue("color", out colorObj))
                    ? colorObj as string : null;
                failures += ExpectString("line[" + i + "] style.color", color, expectedColors[i]);

                failures += Expect("line[" + i + "] geometry parts", m.Geometry.Data.Count, 1);

                var decoded = MapRender.Route.MapyGeometryCodec.Decode(m.Geometry.Data[0]);
                bool plausible = decoded.Count > 10;
                // Prague is roughly lon 14.2-14.7, lat 50.0-50.15 - every decoded vertex of a
                // Prague metro line must land in a generous box around that, or the codec/lon-lat
                // axis order regressed silently.
                foreach (MapRender.Route.GeoPoint p in decoded)
                {
                    if (p.Lon < 13.5 || p.Lon > 15.5 || p.Lat < 49.5 || p.Lat > 50.5) { plausible = false; break; }
                }
                Console.WriteLine((plausible ? "  OK  " : "  FAIL") + " line[" + i + "] decoded " + decoded.Count +
                    " points, all within Prague's bounding box" + (plausible ? "" : "  (FAILED - see above)"));
                if (!plausible) failures++;
            }

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "poilinetest: ALL PASS" : "poilinetest: " + failures + " FAILURE(S)");
            if (failures > 0) Environment.ExitCode = 1;
        }

        /// <summary>Desktop gate for RouteProgress (UI plan step 6, "routeprogresstest"): checks
        /// the nearest-point/distance-remaining/time-remaining/off-route maths against the real
        /// 8-point walk route and the 4878-point car route, using synthetic fixes placed AT real
        /// route vertices (fix-at-start, fix-at-end, fix-at-midpoint, monotonic decrease walking
        /// along the route) plus one fix offset a known distance off the route (off-route flag).</summary>
        /// <summary>Desktop gate for MapRender.Backpack (BackpackRecord/BackpackCodec, Baťůžek
        /// plan 2026-09-13). No Windows.Storage involved at all - this is pure round-trip logic,
        /// same reasoning as routecodectest for MapyGeometryCodec.</summary>
        private static void BackpackTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            int failures = 0;

            // Ordinary record - baseline round trip.
            var plain = new MapRender.Backpack.BackpackRecord
            {
                Source = "firm",
                PoiId = 123456789,
                Title = "Lesní Hotel, s.r.o.",
                Subtitle = "Kuřivodská 454, 47201 Doksy",
                Lat = 50.5551,
                Lon = 14.6714,
            };
            failures += CheckRoundTrip("plain", plain);

            // The adversarial case this codec exists for - tabs, newlines, backslashes and a
            // literal escape-looking substring, all inside title/subtitle. Also a renamed title
            // ("Domov") - since 2026-09-13 that's not a separate kind, just ordinary free text.
            var nasty = new MapRender.Backpack.BackpackRecord
            {
                Source = "",
                PoiId = 0,
                Title = "Weird\tTitle\nWith \\t fake-escape and a\r\nreal CRLF",
                Subtitle = "Back\\slash \"quote\" konec",
                Lat = -49.8962699621916,
                Lon = 18.0935248732567,
            };
            failures += CheckRoundTrip("nasty", nasty);

            // Negative-ish edge lat/lon, empty title/subtitle.
            var empty = new MapRender.Backpack.BackpackRecord
            {
                Source = "addr",
                PoiId = 1,
                Title = "",
                Subtitle = "",
                Lat = 0,
                Lon = 0,
            };
            failures += CheckRoundTrip("empty", empty);

            // DecodeAll over a multi-record blob, INCLUDING a deliberately corrupted line in the
            // middle - must skip just that one line, not lose the records around it, and not
            // throw. Also checks CRLF line endings survive (TrimEnd('\r') in DecodeAll).
            string blob = MapRender.Backpack.BackpackCodec.Encode(plain) + "\r\n" +
                          "this is not a valid record at all\r\n" +
                          "0\ttoo\tfew\tfields\r\n" +
                          MapRender.Backpack.BackpackCodec.Encode(nasty) + "\n" +
                          "\n" + // blank line - must be skipped, not counted
                          MapRender.Backpack.BackpackCodec.Encode(empty) + "\n";
            var decoded = MapRender.Backpack.BackpackCodec.DecodeAll(blob);
            if (decoded.Count != 3)
            {
                Console.WriteLine("  FAIL DecodeAll count = " + decoded.Count + " (expected 3, corrupted lines should be skipped)");
                failures++;
            }
            else
            {
                Console.WriteLine("  OK   DecodeAll skipped the 2 bad lines, kept the 3 good ones");
            }

            // Null/empty input must degrade gracefully, not throw.
            if (MapRender.Backpack.BackpackCodec.Decode(null) != null) { Console.WriteLine("  FAIL Decode(null) should return null"); failures++; }
            else Console.WriteLine("  OK   Decode(null) = null");
            if (MapRender.Backpack.BackpackCodec.DecodeAll("").Count != 0) { Console.WriteLine("  FAIL DecodeAll(\"\") should be empty"); failures++; }
            else Console.WriteLine("  OK   DecodeAll(\"\") = empty list");

            // Wrong field count (7, from before the 2026-09-13 Kind removal) must be rejected,
            // not silently truncated or misparsed.
            string wrongFieldCount = "\t0\ttitle\tsubtitle\t0\t0\textra";
            if (MapRender.Backpack.BackpackCodec.Decode(wrongFieldCount) != null) { Console.WriteLine("  FAIL Decode should reject a 7-field (pre-Kind-removal) line"); failures++; }
            else Console.WriteLine("  OK   Decode rejects a 7-field line");

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "backpacktest: ALL PASS" : "backpacktest: " + failures + " FAILURE(S)");
        }

        private static int CheckRoundTrip(string label, MapRender.Backpack.BackpackRecord original)
        {
            string encoded = MapRender.Backpack.BackpackCodec.Encode(original);
            MapRender.Backpack.BackpackRecord decoded = MapRender.Backpack.BackpackCodec.Decode(encoded);
            int failures = 0;

            if (decoded == null)
            {
                Console.WriteLine("  FAIL " + label + ": Decode returned null for its own Encode output");
                return 1;
            }

            failures += ExpectString(label + " Source", decoded.Source, original.Source);
            failures += Expect(label + " PoiId", decoded.PoiId, original.PoiId);
            failures += ExpectString(label + " Title", decoded.Title, original.Title);
            failures += ExpectString(label + " Subtitle", decoded.Subtitle, original.Subtitle);
            failures += Expect(label + " Lat", decoded.Lat, original.Lat, 1e-9);
            failures += Expect(label + " Lon", decoded.Lon, original.Lon, 1e-9);
            return failures;
        }

        // ---- gpssmoothtest (PHONE-GPS-SMOOTHING-PLAN.md) --------------------------------------

        private const double GpsTestLat0 = 49.8209;
        private const double GpsTestLon0 = 18.2625;
        private const double GpsMetersPerDegree = 111319.49079327358;
        private const double GpsTickSeconds = 0.05;  // 20 Hz sampling - finer than the app will use
        /// <summary>1 Hz, the receiver's measured PRODUCTION rate on-device - deliberately not
        /// GpsMarkerModule's 500ms polling rate, which merely asks more often than the hardware
        /// answers. This matters to every bound below, because the prediction horizon is one fix
        /// interval and prediction error grows with it.</summary>
        private const double GpsFixSeconds = 1.0;

        /// <summary>Desktop gate for MapRender.Gps.GpsSmoother. Synthetic fix sequences only - no
        /// Geolocator, no captured data, because what is being tested is the reconciliation
        /// maths and those need situations (an exact 90-degree corner, a fix glitched 20m
        /// sideways, a clean signal dropout) that no real capture conveniently contains.
        ///
        /// The load-bearing assertion is CONTINUITY: no single tick may move the marker further
        /// than a small multiple of its nominal per-tick travel. A naive implementation that
        /// re-evaluates its curve from each new fix passes every other check here and fails that
        /// one, which is exactly the visible-snap failure this design exists to avoid.
        ///
        /// The second most useful is ZERO LAG - a fixed-lag interpolator (the rejected
        /// alternative, see GpsSmoother's own doc comment) would sail through the continuity and
        /// smoothness checks while sitting a whole interval behind the truth.</summary>
        private static void GpsSmoothTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            int failures = 0;

            failures += GpsSmoothStraightLine("chip velocity", true);
            failures += GpsSmoothStraightLine("derived velocity", false);
            failures += GpsSmoothNoSnap();
            failures += GpsSmoothDropoutFreeze();
            failures += GpsSmoothCorner();
            failures += GpsSmoothStandstill();
            failures += GpsSmoothStop();
            failures += GpsSmoothNoisyPositionsCleanVelocity();

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "gpssmoothtest: ALL PASS" : "gpssmoothtest: " + failures + " FAILURE(S)");
        }

        private static void GpsOffsetToLatLon(double east, double north, out double lat, out double lon)
        {
            lat = GpsTestLat0 + north / GpsMetersPerDegree;
            lon = GpsTestLon0 + east / (GpsMetersPerDegree * Math.Cos(GpsTestLat0 * Math.PI / 180.0));
        }

        private static double GpsDistanceMeters(double latA, double lonA, double latB, double lonB)
        {
            double dy = (latB - latA) * GpsMetersPerDegree;
            double dx = (lonB - lonA) * GpsMetersPerDegree * Math.Cos(GpsTestLat0 * Math.PI / 180.0);
            return Math.Sqrt(dx * dx + dy * dy);
        }

        /// <summary>Passes when actual is at or under limit - the natural shape for "never moved
        /// more than", unlike Expect's equality-with-tolerance.</summary>
        private static int ExpectAtMost(string what, double actual, double limit)
        {
            if (actual <= limit)
            {
                Console.WriteLine("  OK   " + what + " = " + actual.ToString("F3") + " (<= " + limit.ToString("F3") + ")");
                return 0;
            }
            Console.WriteLine("  FAIL " + what + " = " + actual.ToString("F3") + " (expected <= " + limit.ToString("F3") + ")");
            return 1;
        }

        /// <summary>Constant 10 m/s due east. Run twice: once with a chip-reported speed/heading,
        /// once forcing the differenced-velocity fallback (speed/heading passed as -1), because
        /// whether Geocoordinate.Speed/.Heading actually project on the WP8.1 profile decides
        /// which path the phone takes and BOTH have to work.</summary>
        private static int GpsSmoothStraightLine(string label, bool useChipVelocity)
        {
            Console.WriteLine("straight line, 10 m/s east (" + label + "):");
            var smoother = new MapRender.Gps.GpsSmoother();
            const double speed = 10.0;

            double maxError = 0, maxStep = 0, worstBearingError = 0;
            double prevLat = 0, prevLon = 0;
            bool havePrev = false;
            double nextFix = 0;

            for (double t = 0; t <= 10.0 + 1e-9; t += GpsTickSeconds)
            {
                if (t >= nextFix - 1e-9)
                {
                    double flat, flon;
                    GpsOffsetToLatLon(speed * t, 0, out flat, out flon);
                    smoother.AddFix(t, flat, flon, useChipVelocity ? speed : -1, useChipVelocity ? 90.0 : -1);
                    nextFix = t + GpsFixSeconds;
                }

                MapRender.Gps.SmoothedPosition p;
                if (!smoother.TryGetPosition(t, out p)) continue;

                if (havePrev)
                {
                    double step = GpsDistanceMeters(prevLat, prevLon, p.Lat, p.Lon);
                    if (step > maxStep) maxStep = step;
                }
                prevLat = p.Lat; prevLon = p.Lon; havePrev = true;

                // Skip the warm-up: the derived-velocity path has no velocity at all until a
                // second fix has arrived, so it legitimately sits still for one interval.
                if (t < 2.0) continue;

                double tlat, tlon;
                GpsOffsetToLatLon(speed * t, 0, out tlat, out tlon);
                double error = GpsDistanceMeters(tlat, tlon, p.Lat, p.Lon);
                if (error > maxError) maxError = error;

                if (p.HasBearing)
                {
                    double bearingError = Math.Abs(p.BearingDegrees - 90.0);
                    if (bearingError > worstBearingError) worstBearingError = bearingError;
                }
            }

            int failures = 0;
            // THE zero-lag assertion. A fixed-lag interpolator would sit speed x interval = 5m
            // behind here and fail this outright.
            failures += ExpectAtMost(label + " max error from true position (m)", maxError, 0.5);
            // Nominal travel per tick is 0.5m; anything approaching a teleport is far larger.
            failures += ExpectAtMost(label + " max single-tick step (m)", maxStep, 1.5);
            failures += ExpectAtMost(label + " max bearing error (deg)", worstBearingError, 5.0);
            return failures;
        }

        /// <summary>The anti-snap case. A clean straight run, then one fix glitched 20m sideways -
        /// the situation where "just draw the new fix" produces a 20m teleport. Reconciling from
        /// the current rendered state instead spreads that same 20m over one interval.</summary>
        private static int GpsSmoothNoSnap()
        {
            Console.WriteLine("20m sideways glitch mid-run:");
            var smoother = new MapRender.Gps.GpsSmoother();
            const double speed = 10.0;

            double maxStep = 0;
            double prevLat = 0, prevLon = 0;
            bool havePrev = false;
            double nextFix = 0;

            for (double t = 0; t <= 8.0 + 1e-9; t += GpsTickSeconds)
            {
                if (t >= nextFix - 1e-9)
                {
                    bool glitch = Math.Abs(t - 4.0) < 1e-9;
                    double flat, flon;
                    GpsOffsetToLatLon(speed * t, glitch ? 20.0 : 0.0, out flat, out flon);
                    smoother.AddFix(t, flat, flon, speed, 90.0);
                    nextFix = t + GpsFixSeconds;
                }

                MapRender.Gps.SmoothedPosition p;
                if (!smoother.TryGetPosition(t, out p)) continue;
                if (havePrev)
                {
                    double step = GpsDistanceMeters(prevLat, prevLon, p.Lat, p.Lon);
                    if (step > maxStep) maxStep = step;
                }
                prevLat = p.Lat; prevLon = p.Lon; havePrev = true;
            }

            // A snap would show up as a single ~20m step. Spread over one 0.5s interval at 20Hz
            // the peak tick is about 3m (the Hermite's mid-segment derivative is 1.5x the mean),
            // so 4m separates the two behaviours by a wide margin in both directions.
            return ExpectAtMost("glitch: max single-tick step (m)", maxStep, 4.0);
        }

        /// <summary>Signal dies mid-run. The dot must coast briefly and then STOP, not keep
        /// flying on a stale velocity - the tunnel case.</summary>
        private static int GpsSmoothDropoutFreeze()
        {
            Console.WriteLine("signal dropout at t=5s:");
            var smoother = new MapRender.Gps.GpsSmoother();
            const double speed = 10.0;
            double nextFix = 0;
            double lastFixLat = 0, lastFixLon = 0;

            double atEightLat = 0, atEightLon = 0;
            MapRender.Gps.SmoothedPosition p = new MapRender.Gps.SmoothedPosition();

            for (double t = 0; t <= 10.0 + 1e-9; t += GpsTickSeconds)
            {
                if (t <= 5.0 + 1e-9 && t >= nextFix - 1e-9)
                {
                    GpsOffsetToLatLon(speed * t, 0, out lastFixLat, out lastFixLon);
                    smoother.AddFix(t, lastFixLat, lastFixLon, speed, 90.0);
                    nextFix = t + GpsFixSeconds;
                }

                if (!smoother.TryGetPosition(t, out p)) continue;
                if (Math.Abs(t - 8.0) < 1e-9) { atEightLat = p.Lat; atEightLon = p.Lon; }
            }

            int failures = 0;
            // Frozen: t=8 and t=10 must be the same point.
            failures += ExpectAtMost("dropout: drift between t=8s and t=10s (m)",
                GpsDistanceMeters(atEightLat, atEightLon, p.Lat, p.Lon), 0.001);
            // And it stopped within the cap rather than coasting for the whole 5 remaining seconds
            // (which at 10 m/s would be 50m).
            failures += ExpectAtMost("dropout: total coast past last fix (m)",
                GpsDistanceMeters(lastFixLat, lastFixLon, p.Lat, p.Lon),
                MapRender.Gps.GpsSmoother.MaxExtrapolationSeconds * speed + 1.0);
            return failures;
        }

        /// <summary>An instantaneous 90-degree corner - harsher than anything physical, so the
        /// overshoot it produces is an upper bound. The failure being guarded against is the
        /// predictor carrying on straight through the turn for an interval before yanking back.</summary>
        private static int GpsSmoothCorner()
        {
            Console.WriteLine("instantaneous 90-degree corner at t=5s:");
            var smoother = new MapRender.Gps.GpsSmoother();
            const double speed = 10.0;
            double nextFix = 0;
            double maxDeviation = 0, maxStep = 0;
            double prevLat = 0, prevLon = 0;
            bool havePrev = false;

            for (double t = 0; t <= 10.0 + 1e-9; t += GpsTickSeconds)
            {
                if (t >= nextFix - 1e-9)
                {
                    double east = t <= 5.0 ? speed * t : 50.0;
                    double north = t <= 5.0 ? 0.0 : speed * (t - 5.0);
                    double flat, flon;
                    GpsOffsetToLatLon(east, north, out flat, out flon);
                    smoother.AddFix(t, flat, flon, speed, t <= 5.0 ? 90.0 : 0.0);
                    nextFix = t + GpsFixSeconds;
                }

                MapRender.Gps.SmoothedPosition p;
                if (!smoother.TryGetPosition(t, out p)) continue;

                if (havePrev)
                {
                    double step = GpsDistanceMeters(prevLat, prevLon, p.Lat, p.Lon);
                    if (step > maxStep) maxStep = step;
                }
                prevLat = p.Lat; prevLon = p.Lon; havePrev = true;

                // Distance to the corner path = nearer of the two legs.
                double east0, north0;
                north0 = (p.Lat - GpsTestLat0) * GpsMetersPerDegree;
                east0 = (p.Lon - GpsTestLon0) * GpsMetersPerDegree * Math.Cos(GpsTestLat0 * Math.PI / 180.0);
                double toLeg1 = GpsPointToSegment(east0, north0, 0, 0, 50, 0);
                double toLeg2 = GpsPointToSegment(east0, north0, 50, 0, 50, 50);
                double deviation = Math.Min(toLeg1, toLeg2);
                if (deviation > maxDeviation) maxDeviation = deviation;
            }

            int failures = 0;
            // Bounded BY THE PREDICTION HORIZON, not by a number picked to fit: predicting one
            // interval ahead costs at most speed x interval (5m here) when the motion changes
            // instantly, and that is inherent, not a defect. What is being asserted is that
            // reconciliation does not AMPLIFY it - hence the 1.2x headroom rather than a
            // free-floating tolerance.
            double predictionErrorMeters = speed * GpsFixSeconds;
            failures += ExpectAtMost("corner: max deviation from path (m)", maxDeviation, predictionErrorMeters * 1.2);
            // Correcting a 5m error must be SPREAD, not applied at once. 40% of it in one tick
            // still means ~3 ticks minimum, and is well under the 5m a snap would show.
            failures += ExpectAtMost("corner: max single-tick step (m)", maxStep, predictionErrorMeters * 0.4);
            return failures;
        }

        private static double GpsPointToSegment(double px, double py, double ax, double ay, double bx, double by)
        {
            double dx = bx - ax, dy = by - ay;
            double lengthSquared = dx * dx + dy * dy;
            double t = lengthSquared > 0 ? ((px - ax) * dx + (py - ay) * dy) / lengthSquared : 0;
            if (t < 0) t = 0; else if (t > 1) t = 1;
            double cx = ax + t * dx, cy = ay + t * dy;
            return Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
        }

        /// <summary>Standing still with the usual few metres of GPS noise. Without the standstill
        /// gate the predictor turns that noise into a velocity and the dot wanders visibly, which
        /// reads as broken in a way an occasional honest jump does not. Deterministic LCG so a
        /// failure here is reproducible.</summary>
        private static int GpsSmoothStandstill()
        {
            Console.WriteLine("stationary with +/-3m noise:");
            var smoother = new MapRender.Gps.GpsSmoother();
            uint seed = 12345;
            double nextFix = 0;
            double maxExcursion = 0, maxStep = 0;
            double prevLat = 0, prevLon = 0;
            bool havePrev = false;
            bool anyBearing = false;

            for (double t = 0; t <= 20.0 + 1e-9; t += GpsTickSeconds)
            {
                if (t >= nextFix - 1e-9)
                {
                    seed = seed * 1664525u + 1013904223u;
                    double jx = ((seed >> 16) % 1000) / 1000.0 * 6.0 - 3.0;
                    seed = seed * 1664525u + 1013904223u;
                    double jy = ((seed >> 16) % 1000) / 1000.0 * 6.0 - 3.0;
                    double flat, flon;
                    GpsOffsetToLatLon(jx, jy, out flat, out flon);
                    smoother.AddFix(t, flat, flon, 0.0, -1);
                    nextFix = t + GpsFixSeconds;
                }

                MapRender.Gps.SmoothedPosition p;
                if (!smoother.TryGetPosition(t, out p)) continue;
                if (p.HasBearing) anyBearing = true;

                if (havePrev)
                {
                    double step = GpsDistanceMeters(prevLat, prevLon, p.Lat, p.Lon);
                    if (step > maxStep) maxStep = step;
                }
                prevLat = p.Lat; prevLon = p.Lon; havePrev = true;

                double excursion = GpsDistanceMeters(GpsTestLat0, GpsTestLon0, p.Lat, p.Lon);
                if (excursion > maxExcursion) maxExcursion = excursion;
            }

            int failures = 0;
            // Noise is +/-3m on each axis, so ~4.3m at the corner. Anything beyond means the
            // predictor amplified it rather than just following it.
            failures += ExpectAtMost("standstill: max excursion from centre (m)", maxExcursion, 5.0);
            failures += ExpectAtMost("standstill: max single-tick step (m)", maxStep, 1.0);
            if (anyBearing)
            {
                Console.WriteLine("  FAIL standstill: reported a bearing while stationary (noise direction is meaningless)");
                failures++;
            }
            else
            {
                Console.WriteLine("  OK   standstill: no bearing reported");
            }
            return failures;
        }

        /// <summary>Moving, then stopping dead. The predictor should coast slightly past and
        /// settle on the stop point, not overshoot far or oscillate.</summary>
        private static int GpsSmoothStop()
        {
            Console.WriteLine("10 m/s east then a dead stop at t=5s:");
            var smoother = new MapRender.Gps.GpsSmoother();
            const double speed = 10.0;
            double nextFix = 0;
            double stopLat, stopLon;
            GpsOffsetToLatLon(50.0, 0, out stopLat, out stopLon);

            double maxOvershoot = 0;
            MapRender.Gps.SmoothedPosition p = new MapRender.Gps.SmoothedPosition();

            for (double t = 0; t <= 10.0 + 1e-9; t += GpsTickSeconds)
            {
                if (t >= nextFix - 1e-9)
                {
                    double east = t <= 5.0 ? speed * t : 50.0;
                    double flat, flon;
                    GpsOffsetToLatLon(east, 0, out flat, out flon);
                    smoother.AddFix(t, flat, flon, t <= 5.0 ? speed : 0.0, t <= 5.0 ? 90.0 : -1);
                    nextFix = t + GpsFixSeconds;
                }

                if (!smoother.TryGetPosition(t, out p)) continue;
                if (t < 5.0) continue;
                double past = GpsDistanceMeters(stopLat, stopLon, p.Lat, p.Lon);
                if (past > maxOvershoot) maxOvershoot = past;
            }

            int failures = 0;
            // Same prediction-horizon bound as the corner case: stopping dead from 10 m/s means
            // the last prediction was 5m past the truth, and the dot has to come back from there.
            // An instantaneous stop from 10 m/s is a crash, not driving, so this is an upper
            // bound on anything real.
            failures += ExpectAtMost("stop: max overshoot past the stop point (m)", maxOvershoot, speed * GpsFixSeconds * 1.2);
            failures += ExpectAtMost("stop: settled distance from stop point (m)",
                GpsDistanceMeters(stopLat, stopLon, p.Lat, p.Lon), 0.5);
            return failures;
        }

        /// <summary>The case the chip-velocity plumbing exists for (2026-09-14). A bus at 13 m/s
        /// with the ~18m position accuracy actually seen in a moving vehicle: positions are noisy,
        /// but Doppler speed/heading are clean, because they are an independent measurement.
        ///
        /// Run twice over the SAME noise, once with chip velocity and once forced onto the
        /// differenced fallback, and assert the chip path is materially better. That comparison is
        /// the point - an absolute threshold would pass even if the chip values were silently
        /// ignored, which is exactly the regression worth guarding against.
        ///
        /// Why the difference is so large: differencing two fixes divides their position noise by
        /// dt, so at sigma≈9m and dt=1s the derived velocity carries ~12 m/s of noise - about 100%
        /// error for a bus - and one interval of predicting on it lands metres to the side. That
        /// is the "jumps sideways for a second every few seconds" the user reported.</summary>
        private static int GpsSmoothNoisyPositionsCleanVelocity()
        {
            Console.WriteLine("bus: 13 m/s with +/-9m position noise, clean Doppler velocity:");

            double rawNoise;
            double withChip = GpsSmoothNoisyRun(true, out rawNoise);
            double ignoredRawNoise;
            double withDerived = GpsSmoothNoisyRun(false, out ignoredRawNoise);
            Console.WriteLine("  ..  raw fixes are themselves " + rawNoise.ToString("F3") +
                              "m from truth on average; derived-velocity path: " + withDerived.ToString("F3") + "m");

            int failures = 0;
            // Measured against the INPUT noise rather than a fixed number. With a clean velocity
            // the predictor still anchors on each (noisy) fix, so the residual error IS the
            // position noise - there is nothing here that filters position, and pretending
            // otherwise would just be a threshold tuned to pass. What can be asserted is that the
            // smoother does not AMPLIFY that noise. Getting below it needs the accuracy-weighted
            // position filter, which is a separate piece of work.
            failures += ExpectAtMost("noisy: chip-velocity error vs raw fix error",
                rawNoise > 0 ? withChip / rawNoise : 1.0, 1.05);
            // The whole justification for plumbing Speed/Heading through. If someone stops passing
            // them, or the smoother stops preferring them, this is what notices.
            failures += ExpectAtMost("noisy: chip-velocity error as a fraction of derived",
                withDerived > 0 ? withChip / withDerived : 1.0, 0.75);
            return failures;
        }

        /// <summary>Returns mean distance from the true position over the run, and via
        /// rawNoiseMeters the mean distance the RAW fixes themselves were from truth - the
        /// baseline the smoothed track has to be judged against. Deterministic LCG, seeded
        /// identically for both paths so the two runs see the very same noise.</summary>
        private static double GpsSmoothNoisyRun(bool useChipVelocity, out double rawNoiseMeters)
        {
            var smoother = new MapRender.Gps.GpsSmoother();
            const double speed = 13.0;
            uint seed = 987654321;
            double nextFix = 0, errorSum = 0;
            int errorCount = 0;
            double rawSum = 0;
            int rawCount = 0;

            for (double t = 0; t <= 60.0 + 1e-9; t += GpsTickSeconds)
            {
                if (t >= nextFix - 1e-9)
                {
                    // +/-9m on each axis, the 1-sigma equivalent of the ~18m accuracy reported
                    // on-device in a vehicle.
                    seed = seed * 1664525u + 1013904223u;
                    double jx = ((seed >> 16) % 1000) / 1000.0 * 18.0 - 9.0;
                    seed = seed * 1664525u + 1013904223u;
                    double jy = ((seed >> 16) % 1000) / 1000.0 * 18.0 - 9.0;

                    double flat, flon;
                    GpsOffsetToLatLon(speed * t + jx, jy, out flat, out flon);
                    smoother.AddFix(t, flat, flon,
                        useChipVelocity ? speed : -1,
                        useChipVelocity ? 90.0 : -1);
                    nextFix = t + GpsFixSeconds;

                    if (t >= 3.0)
                    {
                        rawSum += Math.Sqrt(jx * jx + jy * jy);
                        rawCount++;
                    }
                }

                MapRender.Gps.SmoothedPosition p;
                if (!smoother.TryGetPosition(t, out p)) continue;
                if (t < 3.0) continue; // warm-up: the derived path needs two fixes before it has any velocity at all

                double tlat, tlon;
                GpsOffsetToLatLon(speed * t, 0, out tlat, out tlon);
                errorSum += GpsDistanceMeters(tlat, tlon, p.Lat, p.Lon);
                errorCount++;
            }

            rawNoiseMeters = rawCount > 0 ? rawSum / rawCount : 0;
            return errorCount > 0 ? errorSum / errorCount : 0;
        }

        private static void RouteProgressTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string dataDir = Path.Combine(repoRoot, "br4-research", "planroute_data");

            int failures = 0;
            failures += CheckProgress(dataDir, "walk-original", 364, 327);
            failures += CheckProgress(dataDir, "car-original", 377405, null);

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "routeprogresstest: ALL PASS" : "routeprogresstest: " + failures + " FAILURE(S)");
        }

        private static int CheckProgress(string dataDir, string mode, double expectedLength, double? totalTimeSecondsOverride)
        {
            var plan = ParseCapture(dataDir, mode);
            var alt = plan.Alternatives[0];
            List<MapRender.Route.GeoPoint> geometry = alt.Legs.Count > 0 ? alt.Legs[0].Geometry : new List<MapRender.Route.GeoPoint>();
            double totalTimeSeconds = totalTimeSecondsOverride ?? alt.TotalTimeSeconds;

            double[] cumulative = MapRender.Route.RouteProgress.ComputeCumulativeDistances(geometry);
            double totalLength = cumulative[cumulative.Length - 1];

            int failures = 0;
            Console.WriteLine(mode + ": " + geometry.Count + " points, cumulative length=" + totalLength.ToString("F0") + " m");

            // fix at the very first vertex -> remaining ~= full length
            var atStart = MapRender.Route.RouteProgress.Compute(geometry, cumulative, totalTimeSeconds,
                geometry[0].Lat, geometry[0].Lon, 50);
            failures += Expect(mode + " fix-at-start remaining", atStart.DistanceRemainingMeters, totalLength);
            failures += Expect(mode + " fix-at-start off-route dist", atStart.DistanceFromRouteMeters, 0);

            // fix at the very last vertex -> remaining ~= 0
            var atEnd = MapRender.Route.RouteProgress.Compute(geometry, cumulative, totalTimeSeconds,
                geometry[geometry.Count - 1].Lat, geometry[geometry.Count - 1].Lon, 50);
            failures += Expect(mode + " fix-at-end remaining", atEnd.DistanceRemainingMeters, 0);

            // ---- NearestPoint / NearestSegmentFraction (2026-09-12, for the travelled/ahead
            // split RouteModule draws). The projected point must land ON the route, and at the
            // start/end vertices must BE those vertices - a lat/lon argument-order slip here
            // (GeoPoint's ctor is (lon,lat), not (lat,lon)) would show up as a wild coordinate.
            failures += Expect(mode + " start NearestPoint lat", atStart.NearestPoint.Lat, geometry[0].Lat, 1e-6);
            failures += Expect(mode + " start NearestPoint lon", atStart.NearestPoint.Lon, geometry[0].Lon, 1e-6);
            failures += Expect(mode + " end NearestPoint lat", atEnd.NearestPoint.Lat, geometry[geometry.Count - 1].Lat, 1e-6);
            failures += Expect(mode + " end NearestPoint lon", atEnd.NearestPoint.Lon, geometry[geometry.Count - 1].Lon, 1e-6);

            // Midpoint of the first segment: the projection must be that midpoint, with
            // fraction ~0.5 on segment 0 - the exactness the decimated-vertex snap lacked.
            var a0 = geometry[0];
            var b0 = geometry[1];
            var seg0Mid = MapRender.Route.RouteProgress.Compute(geometry, cumulative, totalTimeSeconds,
                (a0.Lat + b0.Lat) * 0.5, (a0.Lon + b0.Lon) * 0.5, 50);
            if (seg0Mid.NearestSegmentIndex == 0)
            {
                failures += Expect(mode + " midpoint fraction", seg0Mid.NearestSegmentFraction, 0.5, 0.02);
                failures += Expect(mode + " midpoint NearestPoint lat", seg0Mid.NearestPoint.Lat, (a0.Lat + b0.Lat) * 0.5, 1e-6);
                failures += Expect(mode + " midpoint NearestPoint lon", seg0Mid.NearestPoint.Lon, (a0.Lon + b0.Lon) * 0.5, 1e-6);
            }

            // ---- BearingAheadDegrees: must be a real compass bearing at the start, NaN once
            // there is nothing ahead, and must roughly agree with the straight-line direction to
            // a point a little way along the route.
            if (double.IsNaN(atStart.BearingAheadDegrees) || atStart.BearingAheadDegrees < 0 || atStart.BearingAheadDegrees >= 360)
            {
                Console.WriteLine("  FAIL " + mode + " start bearing out of range: " + atStart.BearingAheadDegrees);
                failures++;
            }
            else
            {
                var ahead = MapRender.Route.RouteProgress.Compute(geometry, cumulative, totalTimeSeconds,
                    geometry[0].Lat, geometry[0].Lon, 50);
                double mpdLon = 111320.0 * Math.Cos(geometry[0].Lat * Math.PI / 180.0);
                // Reference bearing measured over the same lookahead distance, computed the
                // naive way from the route's own vertices.
                double refLat = geometry[0].Lat, refLon = geometry[0].Lon;
                double acc = 0; int k = 0;
                while (k < geometry.Count - 1 && acc < MapRender.Route.RouteProgress.BearingLookaheadMeters)
                {
                    acc = cumulative[k + 1];
                    k++;
                    refLat = geometry[k].Lat; refLon = geometry[k].Lon;
                }
                double rdx = (refLon - geometry[0].Lon) * mpdLon, rdy = (refLat - geometry[0].Lat) * 111320.0;
                double refBearing = Math.Atan2(rdx, rdy) * 180.0 / Math.PI;
                if (refBearing < 0) refBearing += 360;
                double diff = Math.Abs(refBearing - ahead.BearingAheadDegrees);
                if (diff > 180) diff = 360 - diff;
                if (diff > 25)
                {
                    Console.WriteLine("  FAIL " + mode + " start bearing " + ahead.BearingAheadDegrees.ToString("F1")
                        + " disagrees with reference " + refBearing.ToString("F1"));
                    failures++;
                }
                else Console.WriteLine("  ok   " + mode + " start bearing " + ahead.BearingAheadDegrees.ToString("F1")
                        + " (ref " + refBearing.ToString("F1") + ")");
            }
            if (!double.IsNaN(atEnd.BearingAheadDegrees))
            {
                Console.WriteLine("  FAIL " + mode + " bearing at end should be NaN, got " + atEnd.BearingAheadDegrees);
                failures++;
            }
            else Console.WriteLine("  ok   " + mode + " bearing at end is NaN");

            // monotonic decrease walking vertex by vertex along the route
            double previousRemaining = double.MaxValue;
            bool monotonic = true;
            for (int i = 0; i < geometry.Count; i++)
            {
                var r = MapRender.Route.RouteProgress.Compute(geometry, cumulative, totalTimeSeconds,
                    geometry[i].Lat, geometry[i].Lon, 50);
                if (r.DistanceRemainingMeters > previousRemaining + 0.01) { monotonic = false; break; }
                previousRemaining = r.DistanceRemainingMeters;
            }
            Console.WriteLine((monotonic ? "  OK  " : "  FAIL") + " " + mode + " remaining decreases monotonically vertex-to-vertex");
            if (!monotonic) failures++;

            // a fix offset ~100 m perpendicular from an interior vertex - off-route flag should
            // flip at a 50 m threshold, and the measured offset should land close to 100 m
            // (equirectangular approx, not exact - a generous tolerance is the point of the gate).
            int mid = geometry.Count / 2;
            MapRender.Route.GeoPoint basePt = geometry[mid];
            double metersPerDegreeLat = 111320.0;
            double offsetLat = basePt.Lat + 100.0 / metersPerDegreeLat;
            var offRoute = MapRender.Route.RouteProgress.Compute(geometry, cumulative, totalTimeSeconds,
                offsetLat, basePt.Lon, 50);
            bool offsetOk = Math.Abs(offRoute.DistanceFromRouteMeters - 100.0) < 15.0 && offRoute.OffRoute;
            Console.WriteLine((offsetOk ? "  OK  " : "  FAIL") + " " + mode + " 100m-offset fix: distFromRoute=" +
                offRoute.DistanceFromRouteMeters.ToString("F1") + " offRoute=" + offRoute.OffRoute);
            if (!offsetOk) failures++;

            return failures;
        }

        /// <summary>Desktop gate for PolylineRanker (backend plan step 4, "routeranktest"): ranks
        /// the real 377 km / 4878-point car route once, then at z8/10/12/14/16/18 compares the
        /// filter-by-importance result against ACTUALLY re-running RDP with that zoom's tolerance -
        /// the two must keep exactly the same vertex set (0 differing) for the monotone-parent
        /// clamp to be doing its job. This independent RDP is a brute-force O(n^2) reference
        /// implementation, deliberately NOT sharing any code with PolylineRanker.Rank, so a bug in
        /// the ranker can't hide behind an identical bug in the check.</summary>
        private static void RouteRankTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string path = Path.Combine(repoRoot, "br4-research", "planroute_data", "tplanner-response-car-original.bin");

            var msg = MapRender.Frpc.FrpcReader.Decode(File.ReadAllBytes(path));
            var root = msg.Value as IDictionary<string, object>;
            var data = NavigateToData(root);
            string geometry = data["geometry"] as string;
            List<MapRender.Route.GeoPoint> pts = MapRender.Route.MapyGeometryCodec.Decode(geometry);
            Console.WriteLine("car route: " + pts.Count + " points");

            double[] importance = MapRender.Route.PolylineRanker.Rank(pts);

            // Double precision throughout, matching PolylineRanker.Rank's own GeoPoint (double)
            // fields exactly - a float32 reference here would pick a different "farthest point" on
            // near-collinear stretches purely from rounding, which is not a real algorithm bug.
            var merc = new PointD[pts.Count];
            for (int i = 0; i < pts.Count; i++) merc[i] = ToMercD(pts[i]);

            int failures = 0;
            const double tileSize = 256.0;
            foreach (int zoom in new[] { 8, 10, 12, 14, 16, 18 })
            {
                double tol = MapRender.Route.PolylineRanker.ToleranceFor(zoom, tileSize, 1.0);

                bool[] rdpKeep = RdpKeepReference(merc, tol);
                int rdpCount = 0;
                foreach (bool k in rdpKeep) if (k) rdpCount++;

                int filterCount = 0, diff = 0;
                for (int i = 0; i < pts.Count; i++)
                {
                    bool filterKeep = importance[i] > tol;
                    if (filterKeep) filterCount++;
                    if (filterKeep != rdpKeep[i]) diff++;
                }

                bool ok = diff == 0;
                if (!ok) failures++;
                Console.WriteLine((ok ? "  OK" : "  FAIL") + " z" + zoom + ": RDP=" + rdpCount +
                    " filter=" + filterCount + (ok ? "" : " (" + diff + " vertices differ)"));
            }

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "routeranktest: ALL PASS" : "routeranktest: " + failures + " FAILURE(S)");
        }

        private struct PointD { public double X, Y; public PointD(double x, double y) { X = x; Y = y; } }

        private static PointD ToMercD(MapRender.Route.GeoPoint p)
        {
            double x = (p.Lon + 180.0) / 360.0;
            double sinLat = Math.Sin(p.Lat * Math.PI / 180.0);
            sinLat = Math.Max(-0.9999, Math.Min(0.9999, sinLat));
            double y = 0.5 - Math.Log((1 + sinLat) / (1 - sinLat)) / (4 * Math.PI);
            return new PointD(x, y);
        }

        /// <summary>Brute-force reference RDP (recursive, O(n^2)) - fine on the desktop for one
        /// 4878-point route. Intentionally a separate implementation from PolylineRanker.Rank's
        /// iterative version, so this test can actually catch a bug in that one.</summary>
        private static bool[] RdpKeepReference(PointD[] pts, double eps)
        {
            var keep = new bool[pts.Length];
            if (pts.Length == 0) return keep;
            keep[0] = keep[pts.Length - 1] = true;
            RdpRecurse(pts, 0, pts.Length - 1, eps, keep);
            return keep;
        }

        private static void RdpRecurse(PointD[] pts, int i, int j, double eps, bool[] keep)
        {
            if (j <= i + 1) return;
            double best = -1.0;
            int bestIndex = -1;
            for (int k = i + 1; k < j; k++)
            {
                double d = PointSegDist(pts[k], pts[i], pts[j]);
                if (d > best) { best = d; bestIndex = k; }
            }
            if (best > eps)
            {
                keep[bestIndex] = true;
                RdpRecurse(pts, i, bestIndex, eps, keep);
                RdpRecurse(pts, bestIndex, j, eps, keep);
            }
        }

        private static double PointSegDist(PointD p, PointD a, PointD b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            if (dx == 0 && dy == 0) return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
            double t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / (dx * dx + dy * dy);
            t = Math.Max(0.0, Math.Min(1.0, t));
            double cx = a.X + t * dx, cy = a.Y + t * dy;
            return Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy));
        }

        private static void RenderCheck(int z, long x, long y)
        {
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string stylePath = Path.Combine(repoRoot, "wasm_styles_17_108_map_map_tourist.xml");

            MapStyle style;
            using (var fs = File.OpenRead(stylePath)) style = StyleReader.Load(fs);

            var tileStore = new FileTileStore(DefaultRoots());
            var imageDecoder = new GdiImageDecoder();

            var mapping = style.GetMapping(z);
            Console.WriteLine($"z{z}: mapping={(mapping == null ? "NULL" : "dataGrid=" + mapping.DataGrid.ToString())}");

            int[] pixels = TileRenderer.Render(style, tileStore, imageDecoder, z, (int)x, (int)y, out bool hasData);
            int size = TileRenderer.OutputSize;
            long nonBackground = 0;
            foreach (int px in pixels) if ((px & 0x00FFFFFF) != (int)(style.BackgroundColor & 0x00FFFFFF)) nonBackground++;

            Console.WriteLine($"z{z}/{x}/{y}: hasData={hasData}, nonBackgroundPixels={nonBackground}/{pixels.Length}");

            using (var bmp = new System.Drawing.Bitmap(size, size))
            {
                for (int py = 0; py < size; py++)
                    for (int px = 0; px < size; px++)
                    {
                        int p = pixels[py * size + px];
                        bmp.SetPixel(px, py, System.Drawing.Color.FromArgb(255, (p >> 16) & 0xFF, (p >> 8) & 0xFF, p & 0xFF));
                    }
                string outPath = Path.Combine(binDir, $"rendercheck_{z}_{x}_{y}.png");
                bmp.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);
                Console.WriteLine($"Wrote {outPath}");
            }
        }

        /// <summary>Phase 4b bring-up/verification harness: real elevation data through the
        /// actual GPU shader (MapRender.D3D.HillshadeRenderer), rendered offscreen (no
        /// window/swap chain needed - just a Device + a render-target Texture2D + a staging
        /// readback), saved as a PNG. Runs twice - default sun direction, then azimuth
        /// flipped 180 degrees - so ridge/valley inversion can be checked by eye, exactly the
        /// verification RENDERER-PLAN.md's Phase 4b section calls for given there's no CPU
        /// reference to diff against by design. The vector-tile texture is a real rendered
        /// tile but NOT geographically co-located with the elevation tile - fine for this
        /// pass, which only needs to prove the shader pipeline runs and the shading pattern
        /// looks like real terrain, not a geographically accurate composite yet.</summary>
        /// <summary>Regression check for the "elevation tile shared by a 2x2+ grid of display
        /// tiles" bug (RENDERER-PLAN.md Phase 4b: every sub-tile was sampling the WHOLE
        /// elevation texture instead of its own quadrant, so adjacent tiles showed identical,
        /// squished terrain with hard seams). Renders sub-tile (0,0) and (1,0) of a real
        /// shift=1 (n=2) elevation source using ElevUvOffset/ElevUvScale, and asserts they are
        /// NOT near-identical - a real geographic difference, not the old repeat bug.</summary>
        private static void HillshadeCropTest()
        {
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));

            string[] matches = Directory.GetFiles(Path.Combine(repoRoot, "hajveslezsku"), "15-18030-11127.png", SearchOption.AllDirectories);
            if (matches.Length == 0) { Console.WriteLine("[FAIL] elevation test tile not found"); return; }

            var decoder = new GdiImageDecoder();
            SpriteImage elevation = decoder.Decode(File.ReadAllBytes(matches[0]));
            Console.WriteLine($"Elevation tile: {elevation.Width}x{elevation.Height} ({matches[0]})");

            string stylePath = Path.Combine(repoRoot, "wasm_styles_17_108_map_map_tourist.xml");
            MapStyle style;
            using (var fs = File.OpenRead(stylePath)) style = StyleReader.Load(fs);
            var tileStore = new FileTileStore(DefaultRoots());

            // Real z16 mapping for this exact elevation tile: dataZoom/tileZoom=15, overlap=2
            // (BR4-FORMAT-SPEC.md / Br4Decoder.exe style output) - a real shift=1 (n=2x2) case.
            const int overlap = 2;
            const int n = 2;
            int[] vectorPixelsA = TileRenderer.Render(style, tileStore, decoder, 16, 36060, 22254);
            int[] vectorPixelsB = TileRenderer.Render(style, tileStore, decoder, 16, 36061, 22254);

            Device device;
            try { device = new Device(DriverType.Hardware, DeviceCreationFlags.None, FeatureLevel.Level_9_3); }
            catch { device = new Device(DriverType.Warp, DeviceCreationFlags.None, FeatureLevel.Level_9_3); }

            using (device)
            using (var context = device.ImmediateContext)
            using (var renderer = new HillshadeRenderer(device, context))
            {
                const int outSize = 256;
                var rtDesc = new Texture2DDescription
                {
                    Width = outSize, Height = outSize, MipLevels = 1, ArraySize = 1,
                    Format = Format.R8G8B8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget,
                    CpuAccessFlags = CpuAccessFlags.None, OptionFlags = ResourceOptionFlags.None,
                };
                var stagingDesc = rtDesc;
                stagingDesc.Usage = ResourceUsage.Staging;
                stagingDesc.BindFlags = BindFlags.None;
                stagingDesc.CpuAccessFlags = CpuAccessFlags.Read;

                double coreU0 = overlap / (double)elevation.Width;
                double coreV0 = overlap / (double)elevation.Height;
                double coreSpanU = (elevation.Width - 2.0 * overlap) / elevation.Width;
                double coreSpanV = (elevation.Height - 2.0 * overlap) / elevation.Height;

                renderer.LoadTile(elevation.Width, elevation.Height, PixelConversion.ToRgbaBytes(elevation),
                    outSize, outSize, PixelConversion.ToRgbaBytes(vectorPixelsA, outSize, outSize));
                var cA = HillshadeConstants.Default(elevation.Width, elevation.Height);
                cA.ElevUvOffset = new SharpDX.Vector2((float)(coreU0 + 0 * coreSpanU / n), (float)(coreV0 + 0 * coreSpanV / n));
                cA.ElevUvScale = new SharpDX.Vector2((float)(coreSpanU / n), (float)(coreSpanV / n));
                renderer.Constants = cA;
                RenderAndSave(renderer, device, context, rtDesc, stagingDesc, outSize, binDir, "hillshadecroptest_sub0.png", flipSun: false);

                renderer.LoadTile(elevation.Width, elevation.Height, PixelConversion.ToRgbaBytes(elevation),
                    outSize, outSize, PixelConversion.ToRgbaBytes(vectorPixelsB, outSize, outSize));
                var cB = HillshadeConstants.Default(elevation.Width, elevation.Height);
                cB.ElevUvOffset = new SharpDX.Vector2((float)(coreU0 + 1 * coreSpanU / n), (float)(coreV0 + 0 * coreSpanV / n));
                cB.ElevUvScale = new SharpDX.Vector2((float)(coreSpanU / n), (float)(coreSpanV / n));
                renderer.Constants = cB;
                RenderAndSave(renderer, device, context, rtDesc, stagingDesc, outSize, binDir, "hillshadecroptest_sub1.png", flipSun: false);
            }

            using (var a = new System.Drawing.Bitmap(Path.Combine(binDir, "hillshadecroptest_sub0.png")))
            using (var b = new System.Drawing.Bitmap(Path.Combine(binDir, "hillshadecroptest_sub1.png")))
            {
                long diffPixels = 0;
                for (int y = 0; y < a.Height; y++)
                    for (int x = 0; x < a.Width; x++)
                        if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb()) diffPixels++;
                double frac = diffPixels / (double)(a.Width * a.Height);
                Console.WriteLine($"sub0 vs sub1: {diffPixels}/{a.Width * a.Height} pixels differ ({frac:P1})");
                Console.WriteLine(frac > 0.5 ? "[OK] adjacent sub-tiles show substantially different terrain (crop fix working)"
                                              : "[FAIL] adjacent sub-tiles look near-identical (crop bug still present)");
            }
        }

        /// <summary>Isolates whether FlatDampStrength actually reaches the shader/affects
        /// output at all - user reported ZERO pixel difference between FlatDampStrength=0 and
        /// =1 in the live viewer, which could mean either a wiring bug (constant never reaches
        /// the shader) or a math one (flatFade saturates to a constant 0 or 1 across this
        /// whole tile, so the strength multiplier never matters). Renders the same real tile
        /// twice, only FlatDampStrength differing, and reports both the pixel diff AND the raw
        /// flatFade value range so which case it is is obvious from the output.</summary>
        private static void FlatDampTest(string pathOverride = null, float noiseFloorLow = 0.3f, float noiseFloorHigh = 2.5f)
        {
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string elevationPath = pathOverride ?? Path.Combine(repoRoot, "testbr4files", "13-4540-2813.png");
            var decoder = new GdiImageDecoder();
            SpriteImage elevation = decoder.Decode(File.ReadAllBytes(elevationPath));

            string stylePath = Path.Combine(repoRoot, "wasm_styles_17_108_map_map_tourist.xml");
            MapStyle style;
            using (var fs = File.OpenRead(stylePath)) style = StyleReader.Load(fs);
            var tileStore = new FileTileStore(DefaultRoots());
            int[] vectorPixels = TileRenderer.Render(style, tileStore, decoder, 17, 72123, 44510);

            Device device;
            try { device = new Device(DriverType.Hardware, DeviceCreationFlags.None, FeatureLevel.Level_9_3); }
            catch { device = new Device(DriverType.Warp, DeviceCreationFlags.None, FeatureLevel.Level_9_3); }

            using (device)
            using (var context = device.ImmediateContext)
            using (var renderer = new HillshadeRenderer(device, context))
            {
                renderer.LoadTile(
                    elevation.Width, elevation.Height, PixelConversion.ToRgbaBytes(elevation),
                    TileRenderer.OutputSize, TileRenderer.OutputSize, PixelConversion.ToRgbaBytes(vectorPixels, TileRenderer.OutputSize, TileRenderer.OutputSize));

                const int outSize = 256;
                var rtDesc = new Texture2DDescription
                {
                    Width = outSize, Height = outSize, MipLevels = 1, ArraySize = 1,
                    Format = Format.R8G8B8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget,
                    CpuAccessFlags = CpuAccessFlags.None, OptionFlags = ResourceOptionFlags.None,
                };
                var stagingDesc = rtDesc;
                stagingDesc.Usage = ResourceUsage.Staging;
                stagingDesc.BindFlags = BindFlags.None;
                stagingDesc.CpuAccessFlags = CpuAccessFlags.Read;

                var c0 = renderer.Constants;
                c0.FlatDampStrength = 0f;
                c0.NoiseFloorRange = new SharpDX.Vector2(noiseFloorLow, noiseFloorHigh);
                renderer.Constants = c0;
                RenderAndSave(renderer, device, context, rtDesc, stagingDesc, outSize, binDir, "flattest_0.png", flipSun: false);

                var c1 = renderer.Constants;
                c1.FlatDampStrength = 1f;
                c1.NoiseFloorRange = new SharpDX.Vector2(noiseFloorLow, noiseFloorHigh);
                renderer.Constants = c1;
                RenderAndSave(renderer, device, context, rtDesc, stagingDesc, outSize, binDir, "flattest_1.png", flipSun: false);
            }

            using (var a = new System.Drawing.Bitmap(Path.Combine(binDir, "flattest_0.png")))
            using (var b = new System.Drawing.Bitmap(Path.Combine(binDir, "flattest_1.png")))
            {
                long diffPixels = 0;
                for (int y = 0; y < a.Height; y++)
                    for (int x = 0; x < a.Width; x++)
                        if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb()) diffPixels++;
                Console.WriteLine($"FlatDampStrength=0 vs =1: {diffPixels}/{a.Width * a.Height} pixels differ");
            }
        }

        /// <summary>Diagnostic: computes the real gradMagnitude (PSMain's raw, un-zFactor-
        /// scaled Sobel gradient length, in meters) distribution across a real elevation tile,
        /// on the CPU, replicating the shader math exactly - so NoiseFloorRange can be
        /// calibrated against real numbers instead of guessed a third time.</summary>
        private static void GradientStats(string pathOverride)
        {
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string elevationPath = pathOverride ?? Path.Combine(repoRoot, "testbr4files", "13-4540-2813.png");
            var decoder = new GdiImageDecoder();
            SpriteImage elevation = decoder.Decode(File.ReadAllBytes(elevationPath));
            int w = elevation.Width, h = elevation.Height;

            Func<int, int, float> decodeAt = (x, y) =>
            {
                x = Math.Max(0, Math.Min(w - 1, x));
                y = Math.Max(0, Math.Min(h - 1, y));
                int p = elevation.Pixels[y * w + x];
                int r = (p >> 16) & 0xFF, g = (p >> 8) & 0xFF, b = p & 0xFF;
                return (r * 65536f + g * 256f + b) * 0.1f - 10000f;
            };

            float texelX = 1f / w, texelY = 1f / h;
            const float smoothTexels = 1.5f;
            float tx = texelX * smoothTexels, ty = texelY * smoothTexels;

            Func<float, float, float> bilinear = (u, v) =>
            {
                float texelPosX = u / texelX - 0.5f;
                float texelPosY = v / texelY - 0.5f;
                float fx = (float)Math.Floor(texelPosX), fy = (float)Math.Floor(texelPosY);
                float fracX = texelPosX - fx, fracY = texelPosY - fy;
                int ix = (int)fx, iy = (int)fy;
                float e00 = decodeAt(ix, iy), e10 = decodeAt(ix + 1, iy);
                float e01 = decodeAt(ix, iy + 1), e11 = decodeAt(ix + 1, iy + 1);
                float top = e00 + (e10 - e00) * fracX, bot = e01 + (e11 - e01) * fracX;
                return top + (bot - top) * fracY;
            };

            var mags = new List<float>();
            const int outSize = 256;
            for (int py = 0; py < outSize; py++)
            {
                for (int px = 0; px < outSize; px++)
                {
                    float u = (px + 0.5f) / outSize, v = (py + 0.5f) / outSize;
                    float hL = bilinear(u - tx, v), hR = bilinear(u + tx, v);
                    float hU = bilinear(u, v - ty), hD = bilinear(u, v + ty);
                    float hUL = bilinear(u - tx, v - ty), hUR = bilinear(u + tx, v - ty);
                    float hDL = bilinear(u - tx, v + ty), hDR = bilinear(u + tx, v + ty);

                    float dx = (hUR + 2 * hR + hDR) - (hUL + 2 * hL + hDL);
                    float dy = (hDL + 2 * hD + hDR) - (hUL + 2 * hU + hUR);
                    mags.Add((float)Math.Sqrt(dx * dx + dy * dy));
                }
            }

            mags.Sort();
            Func<double, float> pct = p => mags[(int)Math.Min(mags.Count - 1, p * mags.Count)];
            Console.WriteLine($"gradMagnitude stats over {mags.Count} pixels ({Path.GetFileName(elevationPath)}):");
            Console.WriteLine($"  min={mags[0]:F3}  p10={pct(0.10):F3}  p25={pct(0.25):F3}  median={pct(0.50):F3}  p75={pct(0.75):F3}  p90={pct(0.90):F3}  max={mags[mags.Count - 1]:F3}");
        }

        private static void HillshadeTest()
        {
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));

            string elevationPath = Path.Combine(repoRoot, "testbr4files", "13-4540-2813.png");
            if (!File.Exists(elevationPath))
            {
                Console.WriteLine($"[FAIL] elevation test tile not found: {elevationPath}");
                return;
            }

            var decoder = new GdiImageDecoder();
            SpriteImage elevation = decoder.Decode(File.ReadAllBytes(elevationPath));
            Console.WriteLine($"Elevation tile: {elevation.Width}x{elevation.Height}");

            string stylePath = Path.Combine(repoRoot, "wasm_styles_17_108_map_map_tourist.xml");
            MapStyle style;
            using (var fs = File.OpenRead(stylePath)) style = StyleReader.Load(fs);
            var tileStore = new FileTileStore(DefaultRoots());
            int[] vectorPixels = TileRenderer.Render(style, tileStore, decoder, 17, 72123, 44510);
            Console.WriteLine($"Vector tile: {TileRenderer.OutputSize}x{TileRenderer.OutputSize} (not co-located with the elevation tile - see doc comment)");

            Device device;
            try
            {
                device = new Device(DriverType.Hardware, DeviceCreationFlags.None, FeatureLevel.Level_9_3);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] no hardware D3D11 device at feature level 9_3 ({ex.Message}), trying WARP (software)...");
                device = new Device(DriverType.Warp, DeviceCreationFlags.None, FeatureLevel.Level_9_3);
            }

            using (device)
            using (var context = device.ImmediateContext)
            {
                var renderer = new HillshadeRenderer(device, context);
                renderer.LoadTile(
                    elevation.Width, elevation.Height, PixelConversion.ToRgbaBytes(elevation),
                    TileRenderer.OutputSize, TileRenderer.OutputSize, PixelConversion.ToRgbaBytes(vectorPixels, TileRenderer.OutputSize, TileRenderer.OutputSize));

                const int outSize = 256;
                var rtDesc = new Texture2DDescription
                {
                    Width = outSize,
                    Height = outSize,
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

                RenderAndSave(renderer, device, context, rtDesc, stagingDesc, outSize, binDir, "hillshadetest_default.png", flipSun: false);
                RenderAndSave(renderer, device, context, rtDesc, stagingDesc, outSize, binDir, "hillshadetest_flipped.png", flipSun: true);

                // Slope-color overlay (BR4-FORMAT-SPEC.md 11.4a's normalToHillslopeColor) is
                // off by default (SlopeEnabled=0) - flip it on here to visually confirm the
                // 8-band steepness lookup actually fires and composites over hillshade.
                var slopeConstants = renderer.Constants;
                slopeConstants.SlopeEnabled = 1f;
                renderer.Constants = slopeConstants;
                RenderAndSave(renderer, device, context, rtDesc, stagingDesc, outSize, binDir, "hillshadetest_slope.png", flipSun: false);
                var restoreConstants = renderer.Constants;
                restoreConstants.SlopeEnabled = 0f;
                renderer.Constants = restoreConstants;

                // PHONE-HILLSHADE-PLAN.md (separate-overlay rewrite) Stage 1 verification -
                // same elevation tile, but through LoadElevationOnly + RenderTranslucent (no
                // vector texture at all) instead of LoadTile + Render. Composited over a gray
                // checkerboard (not the real vector tile) below so the straight-alpha output is
                // visible in the saved PNG - the actual pass/fail is eyeballing that the shading
                // pattern (ridge/valley placement, opacity falloff) matches hillshadetest_
                // default.png's shading, just without any vector-color blend baked in.
                renderer.LoadElevationOnly(elevation.Width, elevation.Height, PixelConversion.ToRgbaBytes(elevation));
                RenderAndSaveTranslucent(renderer, device, context, rtDesc, stagingDesc, outSize, binDir, "hillshadetest_translucent.png");

                renderer.Dispose();
            }
        }

        private static void RenderAndSaveTranslucent(HillshadeRenderer renderer, Device device, DeviceContext context,
            Texture2DDescription rtDesc, Texture2DDescription stagingDesc, int outSize, string binDir, string fileName)
        {
            using (var renderTarget = new Texture2D(device, rtDesc))
            using (var rtv = new RenderTargetView(device, renderTarget))
            using (var staging = new Texture2D(device, stagingDesc))
            {
                renderer.RenderTranslucent(rtv, outSize, outSize);
                context.CopyResource(renderTarget, staging);

                var box = context.MapSubresource(staging, 0, MapMode.Read, MapFlags.None);
                try
                {
                    using (var bmp = new System.Drawing.Bitmap(outSize, outSize))
                    {
                        for (int y = 0; y < outSize; y++)
                        {
                            for (int x = 0; x < outSize; x++)
                            {
                                int p = System.Runtime.InteropServices.Marshal.ReadInt32(box.DataPointer, y * box.RowPitch + x * 4);
                                byte r = (byte)p, g = (byte)(p >> 8), b = (byte)(p >> 16), a = (byte)(p >> 24);
                                // Straight-alpha composite over a checkerboard so the alpha
                                // channel (which the shader now returns un-blended) is visible
                                // in a plain PNG viewer rather than silently discarded.
                                byte bg = ((x / 16) + (y / 16)) % 2 == 0 ? (byte)200 : (byte)150;
                                float af = a / 255f;
                                byte outR = (byte)(r * af + bg * (1 - af));
                                byte outG = (byte)(g * af + bg * (1 - af));
                                byte outB = (byte)(b * af + bg * (1 - af));
                                bmp.SetPixel(x, y, System.Drawing.Color.FromArgb(255, outR, outG, outB));
                            }
                        }
                        string outPath = Path.Combine(binDir, fileName);
                        bmp.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);
                        Console.WriteLine($"Wrote {outPath} (translucent, composited over checkerboard for visibility)");
                    }
                }
                finally
                {
                    context.UnmapSubresource(staging, 0);
                }
            }
        }

        private static void RenderAndSave(HillshadeRenderer renderer, Device device, DeviceContext context,
            Texture2DDescription rtDesc, Texture2DDescription stagingDesc, int outSize, string binDir, string fileName, bool flipSun)
        {
            var constants = renderer.Constants;
            if (flipSun) constants.SunDirection = -constants.SunDirection;
            renderer.Constants = constants;

            using (var renderTarget = new Texture2D(device, rtDesc))
            using (var rtv = new RenderTargetView(device, renderTarget))
            using (var staging = new Texture2D(device, stagingDesc))
            {
                renderer.Render(rtv, outSize, outSize);
                context.CopyResource(renderTarget, staging);

                var box = context.MapSubresource(staging, 0, MapMode.Read, MapFlags.None);
                try
                {
                    using (var bmp = new System.Drawing.Bitmap(outSize, outSize))
                    {
                        for (int y = 0; y < outSize; y++)
                        {
                            for (int x = 0; x < outSize; x++)
                            {
                                int p = System.Runtime.InteropServices.Marshal.ReadInt32(box.DataPointer, y * box.RowPitch + x * 4);
                                byte r = (byte)p, g = (byte)(p >> 8), b = (byte)(p >> 16), a = (byte)(p >> 24);
                                bmp.SetPixel(x, y, System.Drawing.Color.FromArgb(255, r, g, b));
                            }
                        }
                        string outPath = Path.Combine(binDir, fileName);
                        bmp.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);
                        Console.WriteLine($"Wrote {outPath} (flipSun={flipSun})");
                    }
                }
                finally
                {
                    context.UnmapSubresource(staging, 0);
                }
            }
        }

        /// <summary>Phase 3 verification harness: renders a real 2x2 grid of display tiles
        /// from one real data tile, through the real style file, and stitches them into one
        /// PNG - both a seam check (do the 4 TileTransforms agree at their shared edges) and
        /// a plausibility check (does it look like an actual street map, not scrambled
        /// geometry) in one image. z17 chosen because z17's real DataGrid is 16 (one level
        /// coarser - see BR4-FORMAT-SPEC.md section 11.3's captured table), so a single real
        /// z16 tile maps to exactly a 2x2 z17 grid, no synthetic style override needed.</summary>
        private static void RenderTileTest()
        {
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            string stylePath = Path.Combine(repoRoot, "wasm_styles_17_108_map_map_tourist.xml");

            MapStyle style;
            using (var fs = File.OpenRead(stylePath)) style = StyleReader.Load(fs);

            var tileStore = new FileTileStore(DefaultRoots());

            const int displayZ = 17;
            const long dataX = 36060, dataY = 22253; // real z16 tile - hajveslezsku\z18\...\16-36060-22253.br4
            long baseX = dataX * 2, baseY = dataY * 2;
            var imageDecoder = new GdiImageDecoder();

            int size = TileRenderer.OutputSize;
            int stitched = size * 2;
            long nonBackground = 0;

            using (var bmp = new System.Drawing.Bitmap(stitched, stitched))
            {
                for (int tx = 0; tx < 2; tx++)
                {
                    for (int ty = 0; ty < 2; ty++)
                    {
                        int[] pixels = TileRenderer.Render(style, tileStore, imageDecoder, displayZ, (int)(baseX + tx), (int)(baseY + ty));
                        for (int y = 0; y < size; y++)
                        {
                            for (int x = 0; x < size; x++)
                            {
                                int px = pixels[y * size + x];
                                if ((px & 0x00FFFFFF) != (int)(style.BackgroundColor & 0x00FFFFFF)) nonBackground++;
                                var color = System.Drawing.Color.FromArgb(255, (px >> 16) & 0xFF, (px >> 8) & 0xFF, px & 0xFF);
                                bmp.SetPixel(tx * size + x, ty * size + y, color);
                            }
                        }
                    }
                }
                string outPath = Path.Combine(binDir, "rendertile.png");
                bmp.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);
                Console.WriteLine($"Wrote {outPath} ({stitched}x{stitched}, 2x2 z{displayZ} tiles from data tile z16/{dataX}/{dataY})");
                Console.WriteLine(nonBackground > 0
                    ? $"[PASS] {nonBackground} non-background pixels drawn"
                    : "[FAIL] nothing drew - every pixel is background colour");
            }
        }

        /// <summary>Phase 3b verification harness: exercises SpriteBlitter/LineMarkerPlacer/
        /// PatternFiller directly against two REAL sprite assets found on disk
        /// ("smer-toku-z-linie-*.png" - a real flow-direction marker sprite; "bazina-*.png" -
        /// a real marsh polygon-pattern texture) rather than depending on one specific real
        /// .br4 tile happening to reference them at the same zoom as a geometry test tile.</summary>
        private static void SpriteTest()
        {
            var tileStore = new FileTileStore(DefaultRoots());
            var decoder = new GdiImageDecoder();
            bool allPassed = true;

            byte[] markerBytes = tileStore.GetSpriteBytes("smer-toku-z-linie-9ee590b6");
            byte[] patternBytes = tileStore.GetSpriteBytes("bazina-bc9c2a54");
            if (markerBytes == null || patternBytes == null)
            {
                Console.WriteLine("[FAIL] couldn't find the real test sprites on disk (smer-toku-z-linie-9ee590b6.png / bazina-bc9c2a54.png under hajveslezsku)");
                return;
            }
            var marker = decoder.Decode(markerBytes);
            var pattern = decoder.Decode(patternBytes);
            Console.WriteLine($"marker sprite: {marker.Width}x{marker.Height}, pattern sprite: {pattern.Width}x{pattern.Height}");

            const int size = 220;
            var visual = new PixelBuffer(size, size);
            visual.Clear(0xFFFFFFFFu);

            // --- Test 1: plain blit at 0 rotation, then at 90 degrees, side by side --------
            SpriteBlitter.Blit(visual, marker, new Vec2(40, 40), 1f, 0f);
            SpriteBlitter.Blit(visual, marker, new Vec2(90, 40), 1f, (float)(Math.PI / 2));
            {
                // Sanity check: something actually got drawn near both blit centres.
                bool near0 = HasNonWhitePixelNear(visual, 40, 40, 15);
                bool near90 = HasNonWhitePixelNear(visual, 90, 40, 15);
                bool pass = near0 && near90;
                allPassed &= pass;
                Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] plain sprite blit: drew near both test points (0deg={near0}, 90deg={near90})");
            }

            // --- Test 2: LineMarkerPlacer along a straight line, spacing=40 -----------------
            {
                var line = new List<Vec2> { new Vec2(10, 100), new Vec2(210, 100) }; // length 200 -> expect 5 markers at spacing 40 (200/40)
                var sym = new MarkersSymbolizer { Spacing = 40f, DirectionAuto = true, Transform = "scale(1)" };
                int before = CountNonWhitePixels(visual);
                LineMarkerPlacer.PlaceAlongLine(line, sym, 0f, marker, visual);
                int after = CountNonWhitePixels(visual);
                bool pass = after > before;
                allPassed &= pass;
                Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] line marker placement: {after - before} new non-white pixels along a 200px line at spacing 40");
            }

            // --- Test 3: PatternFiller on a square, coverage roughly matches the area -------
            {
                var coverageBuf = new PixelBuffer(size, size); // transparent, for a clean coverage read
                var path = new PathBuilder();
                path.AddContour(new List<Vec2> { new Vec2(10, 150), new Vec2(90, 150), new Vec2(90, 210), new Vec2(10, 210) }); // 80x60 = 4800
                PatternFiller.Fill(path, FillRule.NonZero, pattern, 20f, 20f, coverageBuf);
                PatternFiller.Fill(path, FillRule.NonZero, pattern, 20f, 20f, visual);

                float measured = SumAlphaCoverage(coverageBuf);
                const float expected = 80f * 60f;
                // Looser tolerance than rastertest's solid-fill check - the pattern sprite's
                // own alpha isn't uniformly opaque (it's a texture, not a flat colour), so
                // "coverage" here also reflects the pattern's own transparent parts, not just
                // the polygon edge's AA. Still should land in the right ballpark.
                bool pass = measured > expected * 0.05f && measured < expected * 1.01f;
                allPassed &= pass;
                Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] pattern fill: measured={measured:F1} polygon area={expected:F1} (pattern has its own transparency, so well under 100% is expected)");
            }

            string outPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "spritetest.png");
            ExportPng(visual, outPath);
            Console.WriteLine();
            Console.WriteLine($"Visual reference written to {outPath}");
            Console.WriteLine();
            Console.WriteLine(allPassed ? "ALL SPRITE TESTS PASSED" : "SOME SPRITE TESTS FAILED");
        }

        private static bool HasNonWhitePixelNear(PixelBuffer buf, int cx, int cy, int radius)
        {
            for (int y = Math.Max(0, cy - radius); y <= Math.Min(buf.Height - 1, cy + radius); y++)
                for (int x = Math.Max(0, cx - radius); x <= Math.Min(buf.Width - 1, cx + radius); x++)
                    if ((buf.Pixels[y * buf.Width + x] & 0x00FFFFFF) != 0x00FFFFFF) return true;
            return false;
        }

        private static int CountNonWhitePixels(PixelBuffer buf)
        {
            int count = 0;
            foreach (int px in buf.Pixels) if ((px & 0x00FFFFFF) != 0x00FFFFFF) count++;
            return count;
        }

        /// <summary>File-backed ITileStore for tests: looks up "{zoom}-{x}-{y}.br4" by name
        /// under the same roots the corpus-wide summary walks - matches how every real sample
        /// in this repo is actually named.</summary>
        private sealed class FileTileStore : ITileStore
        {
            private readonly List<string> _roots;
            private readonly Dictionary<string, byte[]> _cache = new Dictionary<string, byte[]>();

            public FileTileStore(List<string> roots) => _roots = roots;

            public byte[] GetBr4Bytes(int zoom, long x, long y)
            {
                string key = $"{zoom}-{x}-{y}";
                if (_cache.TryGetValue(key, out var cached)) return cached;

                byte[] result = null;
                foreach (var root in _roots)
                {
                    if (!Directory.Exists(root)) continue;
                    var matches = Directory.GetFiles(root, key + ".br4", SearchOption.AllDirectories);
                    if (matches.Length == 0) continue;
                    result = File.ReadAllBytes(PickMapTileMatch(matches));
                    break;
                }
                _cache[key] = result;
                return result;
            }

            /// <summary>GetBr4Bytes is for map_tourist.xml's vector-tile data specifically -
            /// the corpus also has same-named "{zoom}-{x}-{y}.br4" files under
            /// poi/online/v7/... (a totally different type namespace/mapset, Phase 7
            /// territory) that can collide by filename with the real map-tourist tile at the
            /// same coordinates (e.g. 15-18030-11127.br4 exists under both). Confirmed real:
            /// picking the wrong one silently "succeeds" (valid bytes, valid decode, hasData
            /// true) but draws nothing, since none of its typeIds match map_tourist.xml's
            /// mapping. Prefer a match under a "wasm/tiles" path segment; fall back to
            /// whatever's first if no such match exists rather than returning null, to stay
            /// permissive for corpus layouts not seen yet.</summary>
            private static string PickMapTileMatch(string[] matches)
            {
                foreach (var m in matches)
                    if (m.Replace('\\', '/').Contains("/wasm/tiles/")) return m;
                return matches[0];
            }

            public byte[] GetSpriteBytes(string key)
            {
                string cacheKey = "sprite:" + key;
                if (_cache.TryGetValue(cacheKey, out var cached)) return cached;

                byte[] result = null;
                foreach (var root in _roots)
                {
                    if (!Directory.Exists(root)) continue;
                    var matches = Directory.GetFiles(root, key + ".png", SearchOption.AllDirectories);
                    if (matches.Length == 0) continue;
                    result = File.ReadAllBytes(matches[0]);
                    break;
                }
                _cache[cacheKey] = result;
                return result;
            }

            public byte[] GetRasterLayerBytes(string path, int zoom, long x, long y)
            {
                string fileName = $"{zoom}-{x}-{y}.png";
                string cacheKey = $"rl:{path}:{fileName}";
                if (_cache.TryGetValue(cacheKey, out var cached)) return cached;

                byte[] result = null;
                foreach (var root in _roots)
                {
                    if (!Directory.Exists(root)) continue;
                    var matches = Directory.GetFiles(root, fileName, SearchOption.AllDirectories);
                    if (matches.Length == 0) continue;
                    string preferred = null;
                    foreach (var m in matches)
                        if (m.Replace('\\', '/').Contains("/" + path + "/")) { preferred = m; break; }
                    result = File.ReadAllBytes(preferred ?? matches[0]);
                    break;
                }
                _cache[cacheKey] = result;
                return result;
            }
        }

        /// <summary>System.Drawing-backed IImageDecoder for tests - Phase 5's real
        /// WpfImageDecoder/SilverlightImageDecoder are platform-specific and don't exist yet;
        /// Br4Decoder targets net4.8 desktop, so System.Drawing (already referenced for PNG
        /// export) is a fine stand-in here.</summary>
        private sealed class GdiImageDecoder : IImageDecoder
        {
            public SpriteImage Decode(byte[] pngBytes)
            {
                using (var ms = new MemoryStream(pngBytes))
                using (var bmp = new System.Drawing.Bitmap(ms))
                {
                    int w = bmp.Width, h = bmp.Height;
                    var pixels = new int[w * h];
                    var rect = new System.Drawing.Rectangle(0, 0, w, h);
                    var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        // Format32bppArgb (not PArgb) is GDI+'s STRAIGHT-alpha format, matching
                        // SpriteImage's contract. Little-endian in-memory byte order (B,G,R,A)
                        // read as a packed int32 comes out as 0xAARRGGBB - our convention
                        // exactly, no channel swizzle needed.
                        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, w * h);
                    }
                    finally { bmp.UnlockBits(data); }
                    return new SpriteImage(w, h, pixels);
                }
            }
        }

        private static List<string> DefaultRoots()
        {
            // Repo root is two levels up from bin\Debug\.
            string binDir = AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            return new List<string>
            {
                Path.Combine(repoRoot, "testbr4files"),
                Path.Combine(repoRoot, "hajveslezsku"),
                // Live tiles saved by hand for ad-hoc investigation (3D terrain peak labels).
                Path.Combine(repoRoot, "br4-research", "terrain_data"),
            };
        }
    }
}
