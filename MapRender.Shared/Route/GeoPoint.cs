namespace MapRender.Route
{
    /// <summary>A raw WGS84 lon/lat pair, global scale. Deliberately NOT Raster.Vec2 - Vec2 is
    /// float (~7 significant digits), not enough for a global longitude like 14.4069211 (already
    /// ~1 m / ~2 px of error at z18 before any further math). Vec2 stays correct for its own job
    /// (tile-local coordinates); this type is for route geometry, which spans the globe. A 4878-
    /// point route at 16 bytes/point is 78 KB - a non-issue on this platform.</summary>
    public struct GeoPoint
    {
        public double Lon;
        public double Lat;

        public GeoPoint(double lon, double lat)
        {
            Lon = lon;
            Lat = lat;
        }
    }
}
