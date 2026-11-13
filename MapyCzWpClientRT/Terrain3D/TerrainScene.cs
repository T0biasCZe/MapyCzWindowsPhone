using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using MapRender.Poi;
using MapRender.Raster;
using MapyCzWpClientRT.Modules.Poi;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>All the quads that share one icon texture, so the whole group is one draw call.
    /// Vertex layout (7 floats): anchor x,y,z (local metres; y = real altitude, exaggeration is
    /// applied in the shader) then corner x,y (SCREEN pixels from the anchor, y up) then u,v.</summary>
    internal sealed class PoiBillboardGroup
    {
        public const int FloatsPerVertex = 7;

        public int IconWidth, IconHeight;
        public int[] IconPixels;        // 0xAARRGGBB, straight alpha
        public float[] Vertices;
        public ushort[] Indices;
        public int QuadCount;
    }

    /// <summary>Everything the renderer needs, fully built on CPU - no GPU object in here, so it
    /// can be produced on a background thread and survives a device re-creation (rotation).</summary>
    internal sealed class TerrainScene
    {
        public HeightField Field;
        public TerrainQuadtree Tree;
        public List<TerrainChunk> Chunks;
        public List<PoiBillboardGroup> Billboards = new List<PoiBillboardGroup>();
        public int PoiCount;
        public int TilesLoaded;

        /// <summary>Tappable POI billboards (the renderer adds the peak labels to its own pick
        /// list at upload time, since only it knows how big their text came out).</summary>
        public List<TerrainPickable> Pickables = new List<TerrainPickable>();
        public List<TerrainPeak> Peaks = new List<TerrainPeak>();
        public List<NameCandidate> NameCandidates = new List<NameCandidate>();
        /// <summary>Draped map tiles, 4 per chunk (slot = chunk * 4 + row * 2 + column), filled in
        /// AFTER the scene is first shown as TerrainDrapeLoader finishes each tile. Kept on the scene
        /// (CPU side) so a device re-creation can re-upload them. Entries stay null until they arrive.</summary>
        public TerrainTexture[] TileTextures;

        /// <summary>Distant, coarser terrain blocks (z11 then z9), added after the scene is first shown.
        /// UI thread only - kept so a device re-creation can re-upload them.</summary>
        public List<TerrainRing> Rings = new List<TerrainRing>();
        public List<PlaceLabel> PlaceLabels;
        public string Timings;          // per-stage wall-clock report, shown on the page
        public string PoiNote;          // why there are no POIs, when there are none

        public int TriangleCount
        {
            get
            {
                int t = 0;
                foreach (var c in Chunks) t += c.Indices.Length / 3;
                return t;
            }
        }
    }

    /// <summary>
    /// Builds a <see cref="TerrainScene"/> around a lat/lon: fetches the 3x3 block of z13
    /// terrain-v1 tiles, stitches them into a height field, meshes it, then (best effort) looks
    /// up POIs inside the same bounding box and anchors each one on the terrain.
    ///
    /// Everything here is CPU + network and is meant to be run off the UI thread; the page
    /// uploads the result to the GPU afterwards. D3D calls never happen here - see
    /// Terrain3DPage's lifecycle note for why that matters on this platform.
    /// </summary>
    internal static class TerrainSceneLoader
    {
        public const int ElevationZoom = 13;
        public const int TilesAcross = 3;
        public const int CellsPerTile = 48;

        // 15, not 14: measured with Br4Decoder poilist - the summit signposts that name a peak
        // ("Chopok, vrchol", typeId 1117) are only returned from zoom 15 up, so at 14 every
        // summit came out unnamed. Costs more markers per lookup; MaxPois still caps the icons.
        private const int PoiRequestZoom = 15;
        private const int MaxPois = 80;
        private const int MaxPeaks = 10;
        private const double IconRequestScale = 2.0;    // matches PoiModule's proven request
        private const float IconDrawScale = 0.8f;
        private const double IconLiftMeters = 6.0;      // keeps the icon base off the surface (z-fighting)

        public static async Task<TerrainScene> LoadAsync(double lat, double lon, Action<string> status)
        {
            status = status ?? (_ => { });
            var store = new RTTileStore();
            var decoder = new RTImageDecoder();

            // Which tiles are needed - same arithmetic HeightField.Build uses.
            double ctx, cty;
            HeightField.LatLonToTile(lat, lon, ElevationZoom, out ctx, out cty);
            int firstX = (int)Math.Floor(ctx) - TilesAcross / 2;
            int firstY = (int)Math.Floor(cty) - TilesAcross / 2;

            var clock = Stopwatch.StartNew();
            Terrain3DLog.Write("LoadAsync begin: " + (TilesAcross * TilesAcross) + " tiles at z" + ElevationZoom +
                               ", first tile " + firstX + "," + firstY);
            var fetchMs = new List<string>();
            var decodeMs = new List<long>();
            var kilobytes = new List<long>();

            // Opening the source-tile cache is timed and shown on its own. SourceTileDiskCache
            // builds its index lazily on first use, under one global lock, by enumerating the
            // whole cache folder - and the nine tile tasks below would all queue behind that
            // single lock, then finish together, which is indistinguishable from nine slow
            // downloads unless it is measured separately. Calling it once up front changes
            // nothing about the work done, it just makes the wait visible and attributable.
            status("Opening tile cache index...");
            long indexMs = 0;
            await Task.Run(() =>
            {
                Terrain3DLog.Write("source-tile cache index warm-up: begin (first use enumerates the cache folder)");
                var t = Stopwatch.StartNew();
                SourceTileDiskCache.TryLoad("elev", ElevationZoom, firstX, firstY, 0);
                indexMs = t.ElapsedMilliseconds;
                Terrain3DLog.Write("source-tile cache index warm-up: done in " + indexMs + " ms");
            });

            status("Loading elevation tiles (0/" + (TilesAcross * TilesAcross) + ")...");
            long tilesStart = clock.ElapsedMilliseconds;
            var images = new Dictionary<long, SpriteImage>();
            var tasks = new List<Task>();
            int done = 0;
            var gate = new object();
            for (int ty = 0; ty < TilesAcross; ty++)
            {
                for (int tx = 0; tx < TilesAcross; tx++)
                {
                    int x = firstX + tx, y = firstY + ty;
                    long createdAt = Terrain3DLog.ElapsedMs;
                    tasks.Add(Task.Run(() =>
                    {
                        string id = "tile " + x + "," + y;
                        Terrain3DLog.Write(id + ": task started, waited " + (Terrain3DLog.ElapsedMs - createdAt) + " ms for a pool thread");
                        SpriteImage img = null;
                        long fMs = 0, dMs = 0, kb = 0;
                        string source = "?";
                        try
                        {
                            var t = Stopwatch.StartNew();
                            // Probe the disk cache first purely so the report can say WHERE the
                            // bytes came from - a second visit that is still slow means very
                            // different things depending on whether these say "disk" or "net".
                            byte[] bytes = SourceTileDiskCache.TryLoad("elev", ElevationZoom, x, y, TimeSpan.FromDays(7).Ticks);
                            source = bytes != null ? "disk" : "net";
                            Terrain3DLog.Write(id + ": disk cache " + (bytes != null ? "HIT " + (bytes.Length / 1024) + " KB" : "miss") +
                                               " (" + t.ElapsedMilliseconds + " ms)");
                            if (bytes == null)
                            {
                                Terrain3DLog.Write(id + ": network fetch begin");
                                bytes = store.GetElevationTileBytes(ElevationZoom, x, y);
                                Terrain3DLog.Write(id + ": network fetch done, " +
                                                   (bytes != null ? (bytes.Length / 1024) + " KB" : "FAILED (null)") +
                                                   " (" + t.ElapsedMilliseconds + " ms since start of lookup)");
                            }
                            fMs = t.ElapsedMilliseconds;
                            if (bytes != null)
                            {
                                kb = bytes.Length / 1024;
                                t.Restart();
                                Terrain3DLog.Write(id + ": decode begin");
                                img = decoder.Decode(bytes);
                                dMs = t.ElapsedMilliseconds;
                                Terrain3DLog.Write(id + ": decode done in " + dMs + " ms" +
                                                   (img != null ? " (" + img.Width + "x" + img.Height + ")" : " (null)"));
                            }
                        }
                        catch (Exception ex)
                        {
                            img = null;   // a missing tile degrades to flat, see HeightField.Build
                            Terrain3DLog.Write(id + ": EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                        }

                        int n;
                        lock (gate)
                        {
                            images[((long)x << 32) | (uint)y] = img;
                            fetchMs.Add(source + " " + fMs); decodeMs.Add(dMs); kilobytes.Add(kb);
                            n = ++done;
                        }
                        Terrain3DLog.Write(id + ": complete (" + n + "/" + (TilesAcross * TilesAcross) + ")");
                        status("Loading elevation tiles (" + n + "/" + (TilesAcross * TilesAcross) + ")...");
                    }));
                }
            }
            await Task.WhenAll(tasks);

            long tilesMs = clock.ElapsedMilliseconds - tilesStart;
            Terrain3DLog.Write("all tile tasks finished: tiles phase took " + tilesMs + " ms");

            status("Stitching height field...");
            long stitchStart = clock.ElapsedMilliseconds;
            HeightField field = null;
            await Task.Run(() =>
            {
                field = HeightField.Build(lat, lon, ElevationZoom, TilesAcross, (x, y) =>
                {
                    SpriteImage img;
                    return images.TryGetValue(((long)x << 32) | (uint)y, out img) ? img : null;
                }, HeightField.DefaultPrecision);
            });
            if (field == null) return null;

            int loaded = 0;
            foreach (var kv in images) if (kv.Value != null) loaded++;

            long stitchMs = clock.ElapsedMilliseconds - stitchStart;
            Terrain3DLog.Write("stitch done in " + stitchMs + " ms (grid " + field.Width + "x" + field.Height +
                               ", " + Math.Round(field.MinElevation) + "-" + Math.Round(field.MaxElevation) + " m)");

            status("Building mesh...");
            long meshStart = clock.ElapsedMilliseconds;
            var scene = new TerrainScene { Field = field, TilesLoaded = loaded };
            await Task.Run(() =>
            {
                // The terrain itself is now the streaming quadtree (built lazily per frame); the start
                // block only supplies the coordinate frame, POI heights and the peak search.
                scene.Chunks = new List<TerrainChunk>();
                scene.Tree = new TerrainQuadtree(field);
                scene.Peaks = PeakFinder.Find(field, MaxPeaks);
            });

            long meshMs = clock.ElapsedMilliseconds - meshStart;
            Terrain3DLog.Write("mesh + peak detection done in " + meshMs + " ms (" + scene.Chunks.Count + " chunks, " +
                               scene.TriangleCount + " triangles, " + scene.Peaks.Count + " peaks)");

            status("Loading POIs...");
            long poiStart = clock.ElapsedMilliseconds;
            await Task.Run(() =>
            {
                try { LoadPois(scene, decoder); }
                catch (Exception ex) { scene.PoiNote = "POIs failed: " + ex.GetType().Name; }
                // Runs even when the POI lookup failed - with no candidates every peak simply
                // stays unnamed and is labelled by altitude alone.
                PeakFinder.AssignNames(scene.Peaks, scene.NameCandidates);
            });

            long poiMs = clock.ElapsedMilliseconds - poiStart;
            Terrain3DLog.Write("POIs done in " + poiMs + " ms (" + scene.PoiCount + " icons, " + scene.Billboards.Count +
                               " textures" + (scene.PoiNote != null ? ", note: " + scene.PoiNote : "") + ")");

            scene.Timings =
                "cache index " + indexMs + " ms; tiles " + tilesMs + " ms\n" +
                "  fetch (source ms) [" + string.Join(", ", fetchMs) + "]\n" +
                "  decode ms [" + string.Join(" ", decodeMs) + "]  KB [" + string.Join(" ", kilobytes) + "]\n" +
                "stitch " + stitchMs + " ms; mesh+peaks " + meshMs + " ms; POIs " + poiMs + " ms; total " + clock.ElapsedMilliseconds + " ms";
            Terrain3DLog.Write("LoadAsync complete, total " + clock.ElapsedMilliseconds + " ms");
            return scene;
        }

        private static void LoadPois(TerrainScene scene, RTImageDecoder decoder)
        {
            HeightField field = scene.Field;

            // Icon catalog: typeId -> icon id. Same cache-then-fetch order PoiModule uses.
            var poiClock = Stopwatch.StartNew();
            PoiIconCatalog catalog = null;
            byte[] cachedCatalog = PoiIconCache.TryLoadCatalogBytes();
            Terrain3DLog.Write("POI icon catalog: disk cache " + (cachedCatalog != null ? "HIT" : "miss") + " (" + poiClock.ElapsedMilliseconds + " ms)");
            if (cachedCatalog != null)
            {
                try { catalog = PoiIconCatalog.Parse(cachedCatalog); } catch { catalog = null; }
            }
            if (catalog == null || catalog.TypeCount == 0)
            {
                byte[] resp = MapyHttpClient.PostFrpc(PoiAggProtocol.DefaultEndpoint, PoiIconCatalog.BuildRequest());
                if (resp != null)
                {
                    try
                    {
                        var fetched = PoiIconCatalog.Parse(resp);
                        if (fetched.TypeCount > 0) { catalog = fetched; PoiIconCache.SaveCatalogBytes(resp); }
                    }
                    catch { }
                }
            }
            if (catalog == null) { scene.PoiNote = "no POI icon catalog"; return; }

            double minLat, minLon, maxLat, maxLon;
            field.LocalToLatLon(field.MinX, field.MinZ, out minLat, out minLon);
            field.LocalToLatLon(field.MaxX, field.MaxZ, out maxLat, out maxLon);

            var box = new BoundingBox(Math.Min(minLon, maxLon), Math.Min(minLat, maxLat),
                                      Math.Max(minLon, maxLon), Math.Max(minLat, maxLat));
            byte[] req = PoiAggProtocol.BuildLookupBox(box, PoiRequestZoom, new PoiLookupOptions());
            Terrain3DLog.Write("POI lookup: request begin");
            byte[] respBytes = MapyHttpClient.PostFrpc(PoiAggProtocol.DefaultEndpoint, req);
            Terrain3DLog.Write("POI lookup: response " + (respBytes != null ? (respBytes.Length / 1024) + " KB" : "FAILED") +
                               " (" + poiClock.ElapsedMilliseconds + " ms since POI phase start)");
            if (respBytes == null) { scene.PoiNote = "POI lookup failed"; return; }

            PoiLookupResult result = PoiAggProtocol.ParseLookupResponse(respBytes);

            // iconId -> markers using it
            var byIcon = new Dictionary<long, List<PoiMarker>>();
            int taken = 0;
            foreach (PoiMarker m in result.Markers)
            {
                if (m.Geometry != null && m.Geometry.Type == "linestring") continue;   // trail/metro overlays, not points
                if (m.Lat == 0 && m.Lon == 0) continue;

                double x, z;
                field.LatLonToLocal(m.Lat, m.Lon, out x, out z);
                if (!field.Contains(x, z)) continue;

                // Every titled marker is a possible summit name, whether or not it gets an icon
                // or fits under the MaxPois cap - see PeakFinder.AssignNames.
                if (!string.IsNullOrEmpty(m.Title))
                    scene.NameCandidates.Add(new NameCandidate { Title = m.Title, X = x, Z = z });

                if (taken >= MaxPois) continue;
                PoiIconInfo icon;
                if (!catalog.TryGetIcon(m.TypeId, out icon)) continue;

                List<PoiMarker> list;
                if (!byIcon.TryGetValue(icon.Id, out list)) { list = new List<PoiMarker>(); byIcon[icon.Id] = list; }
                list.Add(m);
                taken++;
            }
            if (taken == 0) { scene.PoiNote = "lookup returned " + result.Markers.Count + " markers, none usable"; return; }

            // The icons themselves are no longer built here: PoiStreamer fetches POIs (and their icons)
            // for whatever ground the camera is over. This lookup only feeds the summit name candidates.
            scene.PoiCount = taken;
        }

        private static PoiBillboardGroup BuildGroup(TerrainScene scene, HeightField field, SpriteImage sprite, List<PoiMarker> markers)
        {
            int n = markers.Count;
            var vertices = new float[n * 4 * PoiBillboardGroup.FloatsPerVertex];
            var indices = new ushort[n * 6];

            float halfW = sprite.Width * IconDrawScale * 0.5f;
            float h = sprite.Height * IconDrawScale;

            int v = 0, k = 0;
            for (int q = 0; q < n; q++)
            {
                double x, z;
                field.LatLonToLocal(markers[q].Lat, markers[q].Lon, out x, out z);
                float y = field.HeightAt(x, z) + (float)IconLiftMeters;

                scene.Pickables.Add(new TerrainPickable
                {
                    X = (float)x, Y = y, Z = (float)z,
                    WidthPx = sprite.Width * IconDrawScale,
                    HeightPx = h,
                    Info = new TerrainPickInfo
                    {
                        Title = string.IsNullOrEmpty(markers[q].Title) ? "(unnamed)" : markers[q].Title,
                        Subtitle = markers[q].Lat.ToString("F5", System.Globalization.CultureInfo.InvariantCulture) + ", " +
                                   markers[q].Lon.ToString("F5", System.Globalization.CultureInfo.InvariantCulture),
                        PoiId = markers[q].Id,
                        Source = markers[q].Source,
                        Lat = markers[q].Lat,
                        Lon = markers[q].Lon,
                    },
                });

                // BL, BR, TR, TL - the anchor is the bottom-centre, like a map pin's tip.
                float[,] corner = { { -halfW, 0, 0, 1 }, { halfW, 0, 1, 1 }, { halfW, h, 1, 0 }, { -halfW, h, 0, 0 } };
                for (int c = 0; c < 4; c++)
                {
                    vertices[v++] = (float)x; vertices[v++] = y; vertices[v++] = (float)z;
                    vertices[v++] = corner[c, 0]; vertices[v++] = corner[c, 1];
                    vertices[v++] = corner[c, 2]; vertices[v++] = corner[c, 3];
                }
                ushort b = (ushort)(q * 4);
                indices[k++] = b; indices[k++] = (ushort)(b + 1); indices[k++] = (ushort)(b + 2);
                indices[k++] = b; indices[k++] = (ushort)(b + 2); indices[k++] = (ushort)(b + 3);
            }

            return new PoiBillboardGroup
            {
                IconWidth = sprite.Width,
                IconHeight = sprite.Height,
                IconPixels = sprite.Pixels,
                Vertices = vertices,
                Indices = indices,
                QuadCount = n,
            };
        }
    }
}
