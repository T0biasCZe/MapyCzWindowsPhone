namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>What a tap resolved to. Plain data with no SharpDX types, so the page can hold
    /// and read it freely (see Terrain3DLauncher for why that matters).</summary>
    public sealed class TerrainPickInfo
    {
        public string Title;
        public string Subtitle;
        public bool IsPeak;
        public long PoiId;
        public string Source;
        public double Lat, Lon;
        /// <summary>POI icon id (0 = none), for lists that show the icon next to the title.</summary>
        public long IconId;
    }

    /// <summary>One tappable billboard: its anchor in local space (Y = real altitude, exaggeration
    /// is applied at pick time exactly as the vertex shader applies it) and its on-screen size in
    /// physical pixels. The billboard extends UP from the anchor and is centred on it
    /// horizontally.</summary>
    internal sealed class TerrainPickable
    {
        public TerrainPickInfo Info;
        public float X, Y, Z;
        public float WidthPx, HeightPx;
        /// <summary>Only keeps map text clear of it (a 3D model); never the answer to a tap.</summary>
        public bool ObstacleOnly;
        public float OffXPx, OffYPx;     // screen offset from the projected anchor (grouped POIs spread in a grid; y down)
    }
}
