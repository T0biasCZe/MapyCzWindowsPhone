using System;

namespace MapRender.Poi {
    /// <summary>A WGS84 lat/lon bounding box - the area you want markers for.</summary>
    public struct BoundingBox {
        public double MinLon;
        public double MinLat;
        public double MaxLon;
        public double MaxLat;

        public BoundingBox(double minLon, double minLat, double maxLon, double maxLat) {
            MinLon = minLon;
            MinLat = minLat;
            MaxLon = maxLon;
            MaxLat = maxLat;
        }

        public double CenterLat { get { return (MinLat + MaxLat) / 2.0; } }
        public double CenterLon { get { return (MinLon + MaxLon) / 2.0; } }

        /// <summary>
        /// Builds the bbox mapy.com's own client sends: map center +/- half the viewport, in
        /// standard spherical-Mercator pixel space at the given zoom (same projection
        /// TileMapControl already uses for tile placement - 256px tiles, "mapSize = 256*2^zoom").
        /// Verified against a real capture: center (18.0940969, 49.8983786) @ zoom 16 with a
        /// 1520x716px viewport reproduces the captured bbox (18.077789,49.893430,18.110405,49.903327)
        /// to 6 decimal places.
        /// </summary>
        public static BoundingBox FromCenter(double centerLon, double centerLat, double zoom,
                double viewportWidthPx, double viewportHeightPx) {
            double mapSize = 256.0 * Math.Pow(2, zoom);

            double cx = (centerLon + 180.0) / 360.0 * mapSize;
            double sinLat = Math.Sin(centerLat * Math.PI / 180.0);
            double cy = (0.5 - Math.Log((1.0 + sinLat) / (1.0 - sinLat)) / (4.0 * Math.PI)) * mapSize;

            double halfW = viewportWidthPx / 2.0;
            double halfH = viewportHeightPx / 2.0;

            double minLon = PixelXToLon(cx - halfW, mapSize);
            double maxLon = PixelXToLon(cx + halfW, mapSize);
            double maxLat = PixelYToLat(cy - halfH, mapSize); // smaller y = further north = top = MaxLat
            double minLat = PixelYToLat(cy + halfH, mapSize);

            return new BoundingBox(minLon, minLat, maxLon, maxLat);
        }

        private static double PixelXToLon(double px, double mapSize) {
            return px / mapSize * 360.0 - 180.0;
        }

        private static double PixelYToLat(double py, double mapSize) {
            double y = 0.5 - py / mapSize;
            return 90.0 - 360.0 * Math.Atan(Math.Exp(-y * 2.0 * Math.PI)) / Math.PI;
        }
    }
}
