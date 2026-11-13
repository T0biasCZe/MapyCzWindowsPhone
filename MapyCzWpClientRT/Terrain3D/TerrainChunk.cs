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
}
