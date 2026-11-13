namespace MapRender.Raster
{
    /// <summary>
    /// A point/vector in buffer-pixel space (float, not the tile-local-metres LocalPoint used
    /// by the Br4 decoder - Phase 3's TileTransform is what converts between the two). Not
    /// System.Drawing.PointF - that assembly doesn't exist on WP8.1 Silverlight.
    /// </summary>
    public struct Vec2
    {
        public float X;
        public float Y;

        public Vec2(float x, float y) { X = x; Y = y; }

        public static Vec2 operator +(Vec2 a, Vec2 b) => new Vec2(a.X + b.X, a.Y + b.Y);
        public static Vec2 operator -(Vec2 a, Vec2 b) => new Vec2(a.X - b.X, a.Y - b.Y);
        public static Vec2 operator *(Vec2 a, float s) => new Vec2(a.X * s, a.Y * s);

        public float Length() => (float)System.Math.Sqrt(X * X + Y * Y);

        /// <summary>Returns Vec2.Zero for a (near-)zero-length input rather than throwing or
        /// producing NaN - callers that hit a degenerate segment should check for this and
        /// skip it, not propagate NaN through the rest of the geometry.</summary>
        public Vec2 Normalized()
        {
            float len = Length();
            return len < 1e-6f ? new Vec2(0, 0) : new Vec2(X / len, Y / len);
        }

        /// <summary>90-degree counter-clockwise rotation (screen space: X right, Y down) -
        /// the "left normal" convention used consistently by Stroker.</summary>
        public Vec2 PerpCcw() => new Vec2(-Y, X);

        public override string ToString() => $"({X:F2},{Y:F2})";
    }
}
