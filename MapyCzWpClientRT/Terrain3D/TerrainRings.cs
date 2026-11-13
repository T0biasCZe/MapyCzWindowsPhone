using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using MapRender.Raster;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>One coarser block of terrain around the near scene: its own height field (at a lower
    /// zoom, so each source tile covers 4x the ground per step) and a low-poly mesh with a hole where
    /// the next finer ring already draws.</summary>
    internal sealed class TerrainRing
    {
        public int Zoom;
        public HeightField Field;
        public List<TerrainChunk> Chunks;
        public int TriangleCount;
    }

    /// <summary>
    /// Loads the distant terrain: a 3x3 block of z11 tiles (12.8 km each, 25 m per sample) and a 3x3
    /// block of z9 tiles (51 km each, 100 m per sample), both centred on the same point as the near
    /// z13 block and sharing its local metre frame (web-Mercator is linear, so a tile's position in
    /// metres at any zoom lines up with the others). Together they reach tens of kilometres, so
    /// mountains far away show when the camera is tilted toward the horizon.
    ///
    /// Runs entirely off the UI thread AFTER the near scene is already visible, one ring at a time
    /// (z11, then z9 so the z9 hole matches the z11 block); each finished ring is handed to the page,
    /// which uploads it. A ring that fails to load is simply absent - the next one then borders the
    /// last ring that did load. The far rings are drawn with the altitude colour ramp only: map
    /// textures stop at the near block, which is what the shader's edge fade expects.
    /// </summary>
    internal static class TerrainRingLoader
    {
        private struct RingSpec
        {
            public int Zoom, CellsPerTile;
            public float SkirtDepth;
        }

        // Cells per tile are chosen so a finer tile edge lands exactly on a coarser cell edge
        // (z13 edge = every 12th z11 cell; z11 edge = every 16th z9 cell), which keeps holes
        // cell-aligned. Coarse meshes are cheap per triangle but a z9 cell is ~800 m, so the skirt
        // has to be deep enough to cover the height mismatch across such a cell.
        private static readonly RingSpec[] Rings =
        {
            new RingSpec { Zoom = 11, CellsPerTile = 48, SkirtDepth = 100f },
            new RingSpec { Zoom = 9,  CellsPerTile = 64, SkirtDepth = 220f },
        };

        public const int TilesAcross = 3;

        public static Task RunAsync(TerrainScene scene, Func<bool> cancelled, Action<TerrainRing> onRing, Action<string> status)
        {
            return Task.Run(() =>
            {
                try { Run(scene, cancelled, onRing, status); }
                catch (Exception ex)
                {
                    Terrain3DLog.Write("rings EXCEPTION " + ex);
                    status("Distant terrain failed: " + ex.GetType().Name + ": " + ex.Message);
                }
            });
        }

        private static void Run(TerrainScene scene, Func<bool> cancelled, Action<TerrainRing> onRing, Action<string> status)
        {
            var clock = Stopwatch.StartNew();
            var store = new RTTileStore();
            var decoder = new RTImageDecoder();
            HeightField inner = scene.Field;

            foreach (RingSpec spec in Rings)
            {
                if (cancelled()) return;
                var ringClock = Stopwatch.StartNew();
                status("Loading distant terrain (z" + spec.Zoom + ")...");

                double ctx, cty;
                HeightField.LatLonToTile(inner.CenterLat, inner.CenterLon, spec.Zoom, out ctx, out cty);
                int firstX = (int)Math.Floor(ctx) - TilesAcross / 2;
                int firstY = (int)Math.Floor(cty) - TilesAcross / 2;

                var images = new Dictionary<long, SpriteImage>();
                var tasks = new List<Task>();
                long kb = 0;
                for (int ty = 0; ty < TilesAcross; ty++)
                {
                    for (int tx = 0; tx < TilesAcross; tx++)
                    {
                        int x = firstX + tx, y = firstY + ty, zoom = spec.Zoom;
                        tasks.Add(Task.Run(() =>
                        {
                            SpriteImage img = null;
                            try
                            {
                                byte[] bytes = store.GetElevationTileBytes(zoom, x, y);
                                if (bytes != null)
                                {
                                    System.Threading.Interlocked.Add(ref kb, bytes.Length / 1024);
                                    img = decoder.Decode(bytes);
                                }
                            }
                            catch (Exception ex)
                            {
                                Terrain3DLog.Write("ring z" + zoom + " tile " + x + "," + y + " EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                            }
                            lock (images) images[((long)x << 32) | (uint)y] = img;
                        }));
                    }
                }
                Task.WaitAll(tasks.ToArray());
                if (cancelled()) return;
                long fetchMs = ringClock.ElapsedMilliseconds;

                HeightField field = HeightField.Build(inner.CenterLat, inner.CenterLon, spec.Zoom, TilesAcross, (x, y) =>
                {
                    SpriteImage img;
                    return images.TryGetValue(((long)x << 32) | (uint)y, out img) ? img : null;
                }, HeightField.DefaultPrecision);
                if (field == null)
                {
                    Terrain3DLog.Write("ring z" + spec.Zoom + ": no tiles could be loaded, skipped");
                    continue;
                }
                long stitchMs = ringClock.ElapsedMilliseconds - fetchMs;

                // Chain the lookups before meshing so normals at this ring's own edge, and the
                // inner field's height queries past ITS edge, read real data instead of clamping.
                inner.Fallback = field;

                double[] hole = { inner.MinX, inner.MinZ, inner.MaxX, inner.MaxZ };
                var ring = new TerrainRing { Zoom = spec.Zoom, Field = field };
                ring.Chunks = TerrainMesh.BuildTileChunks(field, spec.CellsPerTile, hole, spec.SkirtDepth);
                foreach (var c in ring.Chunks) ring.TriangleCount += c.Indices.Length / 3;
                long meshMs = ringClock.ElapsedMilliseconds - fetchMs - stitchMs;

                Terrain3DLog.Write("ring z" + spec.Zoom + " built: fetch " + fetchMs + " ms (" + kb + " KB), stitch " + stitchMs +
                                   " ms, mesh " + meshMs + " ms, " + ring.TriangleCount + " triangles, reach " +
                                   Math.Round(field.MinX / 1000) + ".." + Math.Round(field.MaxX / 1000) + " km east, " +
                                   Math.Round(field.MinZ / 1000) + ".." + Math.Round(field.MaxZ / 1000) + " km north");
                onRing(ring);
                inner = field;     // the next (coarser) ring's hole is this one's block
            }

            Terrain3DLog.Write("rings complete in " + clock.ElapsedMilliseconds + " ms");
            status("Distant terrain loaded (" + clock.ElapsedMilliseconds + " ms)");
        }
    }
}
