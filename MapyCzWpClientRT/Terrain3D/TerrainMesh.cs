using System;
using System.Collections.Generic;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>One renderable piece of terrain: interleaved vertices (pos.xyz, normal.xyz,
    /// altitude, u, v) and 16-bit indices. 16-bit on purpose - a chunk is a few thousand
    /// vertices, and it keeps the mesh valid on the feature-level-9_1 fallback as well as 9_3.</summary>
    internal sealed class TerrainChunk
    {
        /// <summary>pos.xyz, normal.xyz, altitude, u, v.</summary>
        public const int FloatsPerVertex = 9;

        public float[] Vertices;
        public ushort[] Indices;
        public int VertexCount;

        /// <summary>Index ranges inside <see cref="Indices"/>: [0..3] start of the NW, NE, SW, SE
        /// quadrant triangles, [4] start of the skirt triangles, [5] end. A quadrant's range is empty
        /// where a finer ring covers it (a hole). Quadrants matter only for the innermost ring, whose
        /// quarters each carry their own map-tile texture.</summary>
        public int[] RangeStart;

        /// <summary>Streaming-quadtree nodes only: the 16 blocks (4x4 of 8x8 cells), ordered quadrant-major
        /// (block = quadrant * 4 + sub-quadrant), so a quadrant is a contiguous run of four blocks.
        /// [0..15] start of each block's triangles, [16] end of the blocks (= start of the skirts).</summary>
        public int[] BlockStart;
    }

    /// <summary>
    /// Turns a <see cref="HeightField"/> into one mesh per source elevation tile.
    ///
    /// Per-tile chunks rather than one big mesh, deliberately: it keeps every chunk well inside
    /// 16-bit indices, and it is the shape that later streaming would want anyway.
    ///
    /// NO SEAMS between chunks of one ring, by construction: neighbouring chunks place their edge
    /// vertices at identical positions and both read height AND normal from the shared field.
    ///
    /// LOD rings: a coarser ring is built with a HOLE where a finer ring already covers the
    /// ground. The hole is a rectangle in local metres, aligned to the cell lattice (a finer tile
    /// edge always falls on a coarser cell edge, because the cell counts divide evenly). Where two
    /// rings meet their vertices differ in density and height, which would leave cracks, so every
    /// cell edge that borders a hole or the outside of the block gets a SKIRT - a strip hanging
    /// down from the edge that fills any gap seen from above.
    ///
    /// Altitudes are real metres; vertical exaggeration is applied in the vertex shader.
    /// </summary>
    internal static class TerrainMesh
    {
        /// <param name="hole">null, or {minX, minZ, maxX, maxZ} in local metres: cells whose centre is
        /// inside are left out (a finer ring draws there).</param>
        /// <param name="skirtDepth">How far skirts hang below the edge, in real metres.</param>
        public static List<TerrainChunk> BuildTileChunks(HeightField field, int cellsPerTile, double[] hole, float skirtDepth)
        {
            var chunks = new List<TerrainChunk>(field.TilesX * field.TilesY);
            for (int ty = 0; ty < field.TilesY; ty++)
            {
                for (int tx = 0; tx < field.TilesX; tx++)
                {
                    double xMin, xMax, zMin, zMax;
                    field.TileBounds(tx, ty, out xMin, out xMax, out zMin, out zMax);
                    chunks.Add(BuildChunk(field, xMin, xMax, zMin, zMax, cellsPerTile, hole, skirtDepth));
                }
            }
            return chunks;
        }

        private static TerrainChunk BuildChunk(HeightField field, double xMin, double xMax, double zMin, double zMax,
                                               int cells, double[] hole, float skirtDepth)
        {
            int side = cells + 1;
            int fpv = TerrainChunk.FloatsPerVertex;
            var vertexList = new List<float>(side * side * fpv + 4096);

            double cellX = (xMax - xMin) / cells;
            double cellZ = (zMax - zMin) / cells;
            // Normals from a central difference over +/- one MESH cell, not one source sample:
            // at ~6m samples the gradient is dominated by noise the ~65m mesh cannot show, which
            // would make the lighting sparkle and look unrelated to the visible shape.
            double step = Math.Max(cellX, cellZ);

            for (int j = 0; j < side; j++)
            {
                double z = zMax - j * cellZ;               // row 0 = north edge
                for (int i = 0; i < side; i++)
                {
                    double x = xMin + i * cellX;
                    float h = field.HeightAt(x, z);

                    float dhdx = (field.HeightAt(x + step, z) - field.HeightAt(x - step, z)) / (float)(2 * step);
                    float dhdz = (field.HeightAt(x, z + step) - field.HeightAt(x, z - step)) / (float)(2 * step);
                    // Surface (x, h(x,z), z): normal is (-dh/dx, 1, -dh/dz), normalised.
                    float nx = -dhdx, ny = 1f, nz = -dhdz;
                    float inv = 1f / (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);

                    vertexList.Add((float)x);
                    vertexList.Add(h);
                    vertexList.Add((float)z);
                    vertexList.Add(nx * inv);
                    vertexList.Add(ny * inv);
                    vertexList.Add(nz * inv);
                    vertexList.Add(h);   // altitude again, for the colour ramp (unaffected by exaggeration)
                    // 0..1 across the chunk, row 0 = north edge: exactly the layout of a map-tile
                    // mosaic, whose first row is also its northern edge (Web-Mercator is linear in
                    // both axes across a single source tile, so no per-vertex warping is needed).
                    vertexList.Add(i / (float)cells);
                    vertexList.Add(j / (float)cells);
                }
            }

            // A cell is drawn when its centre is inside this ring's block and outside the hole.
            Func<double, double, bool> included = (cx, cz) =>
            {
                if (!field.Contains(cx, cz)) return false;
                if (hole != null && cx > hole[0] && cx < hole[2] && cz > hole[1] && cz < hole[3]) return false;
                return true;
            };

            // Indices are grouped by QUADRANT so each quarter of the chunk is one contiguous range:
            // quadrant q = qy*2 + qx (qx east, qy south), each cells/2 x cells/2 cells. Requires an
            // even cell count.
            var indices = new List<ushort>(cells * cells * 6);
            var rangeStart = new int[6];
            int half = cells / 2;
            for (int qy = 0; qy < 2; qy++)
            {
                for (int qx = 0; qx < 2; qx++)
                {
                    rangeStart[qy * 2 + qx] = indices.Count;
                    for (int j = qy * half; j < (qy + 1) * half; j++)
                    {
                        for (int i = qx * half; i < (qx + 1) * half; i++)
                        {
                            if (!included(xMin + (i + 0.5) * cellX, zMax - (j + 0.5) * cellZ)) continue;
                            ushort a = (ushort)(j * side + i);          // NW
                            ushort b = (ushort)(a + 1);                 // NE
                            ushort c = (ushort)(a + side);              // SW
                            ushort d = (ushort)(c + 1);                 // SE
                            indices.Add(a); indices.Add(b); indices.Add(c);
                            indices.Add(b); indices.Add(d); indices.Add(c);
                        }
                    }
                }
            }

            // Skirts: for every drawn cell, each of its four edges whose neighbour is NOT drawn gets
            // a strip down to skirtDepth below the edge. Duplicated bottom vertices keep the top's
            // normal and altitude so the strip shades like the ground it hangs from.
            rangeStart[4] = indices.Count;
            if (skirtDepth > 0f)
            {
                for (int j = 0; j < cells; j++)
                {
                    for (int i = 0; i < cells; i++)
                    {
                        double cx = xMin + (i + 0.5) * cellX, cz = zMax - (j + 0.5) * cellZ;
                        if (!included(cx, cz)) continue;

                        int a = j * side + i, b = a + 1, c = a + side, d = c + 1;
                        if (!included(cx, cz + cellZ)) AddSkirt(vertexList, indices, a, b, skirtDepth);   // north edge
                        if (!included(cx, cz - cellZ)) AddSkirt(vertexList, indices, c, d, skirtDepth);   // south edge
                        if (!included(cx - cellX, cz)) AddSkirt(vertexList, indices, a, c, skirtDepth);   // west edge
                        if (!included(cx + cellX, cz)) AddSkirt(vertexList, indices, b, d, skirtDepth);   // east edge
                    }
                }
            }
            rangeStart[5] = indices.Count;

            int vertexCount = vertexList.Count / fpv;
            if (vertexCount > ushort.MaxValue)
                throw new InvalidOperationException("terrain chunk has " + vertexCount + " vertices, over the 16-bit index limit");

            return new TerrainChunk
            {
                Vertices = vertexList.ToArray(),
                Indices = indices.ToArray(),
                VertexCount = vertexCount,
                RangeStart = rangeStart,
            };
        }

        /// <summary>Adds a strip below the edge between two existing vertices (indices into the
        /// vertex list) and its two triangles.</summary>
        private static void AddSkirt(List<float> vertices, List<ushort> indices, int top1, int top2, float depth)
        {
            int fpv = TerrainChunk.FloatsPerVertex;
            int baseIndex = vertices.Count / fpv;
            for (int e = 0; e < 2; e++)
            {
                int src = (e == 0 ? top1 : top2) * fpv;
                for (int f = 0; f < fpv; f++)
                {
                    float value = vertices[src + f];
                    if (f == 1) value -= depth;            // y of the position only; the altitude attribute stays
                    vertices.Add(value);
                }
            }
            ushort t1 = (ushort)top1, t2 = (ushort)top2, b1 = (ushort)baseIndex, b2 = (ushort)(baseIndex + 1);
            indices.Add(t1); indices.Add(t2); indices.Add(b1);
            indices.Add(t2); indices.Add(b2); indices.Add(b1);
        }
    }
}
