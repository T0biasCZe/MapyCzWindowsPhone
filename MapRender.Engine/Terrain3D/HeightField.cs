using System;
using MapRender.Raster;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>
    /// A stitched block of terrain-v1 elevation tiles as one grid of real altitudes in metres,
    /// plus the geographic frame needed to put a lat/lon on it.
    ///
    /// LOCAL FRAME (what the mesh, camera and billboards all use): metres, x = east, z = north,
    /// origin at the scene centre, altitude kept separate as the "y" you get from
    /// <see cref="HeightAt"/>. A ~10km scene therefore stays at millimetre float32 precision -
    /// raw global map pixels (~33M at z17) are exactly the trap the label code already fell into
    /// once (see the Vec2 note in phone-app-rt-architecture).
    ///
    /// TILE LAYOUT: each terrain-v1 image is 516 px = 512 interior samples + 2 px of overlap on
    /// every side (style.xml overlap="2"). Interior sample j of a tile is image pixel j+2, and the
    /// grid's final column/row comes from the LAST tile's right/bottom overlap (image pixel
    /// 514), which is what makes a block of N tiles N*512+1 samples wide with no seams and no
    /// duplicated edge. Samples are treated as corner-registered (sample i sits at i/512 of a
    /// tile); a half-sample (~3m) misregistration at this resolution is far below anything the
    /// 60+m render mesh can show.
    ///
    /// DECODE: elevation_m = ((R&lt;&lt;16)|(G&lt;&lt;8)|B) * precision - 10000, the same packed
    /// 24-bit scheme HillshadeBaker and the hillshade shader use. Decoded to float BEFORE any
    /// resampling - interpolating the packed bytes corrupts values at byte-carry boundaries.
    /// </summary>
    internal interface IHeightSource
    {
        float HeightAt(double x, double z);
    }

    internal sealed class HeightField : IHeightSource
    {
        public const int TilePx = 512;
        public const int OverlapPx = 2;
        public const float DefaultPrecision = 0.1f;

        private const double EarthCircumferenceMeters = 40075016.686;

        public readonly int Zoom;
        public readonly int FirstTileX, FirstTileY, TilesX, TilesY;
        public readonly int Width, Height;
        public readonly float[] Elevation;          // row-major; row 0 is the NORTH edge
        public readonly double CenterLat, CenterLon;
        public readonly double MetersPerSample;
        public readonly double TileMeters;

        public float MinElevation { get; private set; }
        public float MaxElevation { get; private set; }

        /// <summary>The next coarser block, consulted by <see cref="HeightAt"/> for positions outside
        /// this one. Set by the ring loader (a plain reference write; readers tolerate either value).</summary>
        public volatile HeightField Fallback;

        private readonly double _centerSampleX, _centerSampleY;
        private readonly double _centerTileX, _centerTileY;

        public double MinX { get { return -_centerSampleX * MetersPerSample; } }
        public double MaxX { get { return (Width - 1 - _centerSampleX) * MetersPerSample; } }
        public double MaxZ { get { return _centerSampleY * MetersPerSample; } }
        public double MinZ { get { return -(Height - 1 - _centerSampleY) * MetersPerSample; } }

        private HeightField(int zoom, int firstTileX, int firstTileY, int tilesX, int tilesY,
                            double centerLat, double centerLon, float[] elevation)
        {
            Zoom = zoom;
            FirstTileX = firstTileX; FirstTileY = firstTileY;
            TilesX = tilesX; TilesY = tilesY;
            Width = tilesX * TilePx + 1;
            Height = tilesY * TilePx + 1;
            Elevation = elevation;
            CenterLat = centerLat; CenterLon = centerLon;

            double n = Math.Pow(2, zoom);
            TileMeters = EarthCircumferenceMeters * Math.Cos(centerLat * Math.PI / 180.0) / n;
            MetersPerSample = TileMeters / TilePx;

            LatLonToTile(centerLat, centerLon, zoom, out _centerTileX, out _centerTileY);
            _centerSampleX = (_centerTileX - firstTileX) * TilePx;
            _centerSampleY = (_centerTileY - firstTileY) * TilePx;
        }

        /// <summary>Builds a tilesAcross x tilesAcross block centred on the tile containing
        /// (centerLat, centerLon). getTile returns the decoded elevation image for a tile, or
        /// null if it could not be had - a missing tile is filled with the lowest altitude
        /// found elsewhere (flat), so one failed download degrades the scene instead of
        /// killing it. Returns null only if NO tile at all was available.</summary>
        public static HeightField Build(double centerLat, double centerLon, int zoom, int tilesAcross,
                                        Func<int, int, SpriteImage> getTile, float precision)
        {
            double ctx, cty;
            LatLonToTile(centerLat, centerLon, zoom, out ctx, out cty);
            int firstX = (int)Math.Floor(ctx) - tilesAcross / 2;
            int firstY = (int)Math.Floor(cty) - tilesAcross / 2;

            int w = tilesAcross * TilePx + 1;
            int h = tilesAcross * TilePx + 1;
            var elev = new float[w * h];
            for (int i = 0; i < elev.Length; i++) elev[i] = float.NaN;

            int tilesPresent = 0;
            for (int ty = 0; ty < tilesAcross; ty++)
            {
                for (int tx = 0; tx < tilesAcross; tx++)
                {
                    SpriteImage img = getTile(firstX + tx, firstY + ty);
                    if (img == null) continue;
                    int expected = TilePx + 2 * OverlapPx;
                    if (img.Width != expected || img.Height != expected) continue;
                    tilesPresent++;

                    bool lastCol = tx == tilesAcross - 1;
                    bool lastRow = ty == tilesAcross - 1;
                    int cols = TilePx + (lastCol ? 1 : 0);
                    int rows = TilePx + (lastRow ? 1 : 0);

                    for (int j = 0; j < rows; j++)
                    {
                        int srcRow = (j + OverlapPx) * img.Width;
                        int dstRow = (ty * TilePx + j) * w + tx * TilePx;
                        for (int i = 0; i < cols; i++)
                        {
                            int p = img.Pixels[srcRow + i + OverlapPx];
                            int r = (p >> 16) & 0xFF, g = (p >> 8) & 0xFF, b = p & 0xFF;
                            elev[dstRow + i] = (r * 65536 + g * 256 + b) * precision - 10000f;
                        }
                    }
                }
            }

            if (tilesPresent == 0) return null;

            float min = float.MaxValue, max = float.MinValue;
            for (int i = 0; i < elev.Length; i++)
            {
                float v = elev[i];
                if (float.IsNaN(v)) continue;
                if (v < min) min = v;
                if (v > max) max = v;
            }
            for (int i = 0; i < elev.Length; i++)
                if (float.IsNaN(elev[i])) elev[i] = min;

            var field = new HeightField(zoom, firstX, firstY, tilesAcross, tilesAcross, centerLat, centerLon, elev);
            field.MinElevation = min;
            field.MaxElevation = max;
            return field;
        }

        /// <summary>Altitude in metres at a local position, bilinearly interpolated and clamped
        /// at the grid edge.</summary>
        public float HeightAt(double x, double z)
        {
            double sx = _centerSampleX + x / MetersPerSample;
            double sy = _centerSampleY - z / MetersPerSample;
            // Outside this block: ask the next coarser one, if there is one (LOD rings). Keeps the
            // camera, normals and picking sensible past the edge of the finest data instead of
            // clamping to a flat border.
            HeightField fallback = Fallback;
            if (fallback != null && (sx < 0 || sy < 0 || sx > Width - 1 || sy > Height - 1))
                return fallback.HeightAt(x, z);
            if (sx < 0) sx = 0; else if (sx > Width - 1) sx = Width - 1;
            if (sy < 0) sy = 0; else if (sy > Height - 1) sy = Height - 1;

            int x0 = (int)sx, y0 = (int)sy;
            int x1 = Math.Min(x0 + 1, Width - 1), y1 = Math.Min(y0 + 1, Height - 1);
            float fx = (float)(sx - x0), fy = (float)(sy - y0);

            float e00 = Elevation[y0 * Width + x0], e10 = Elevation[y0 * Width + x1];
            float e01 = Elevation[y1 * Width + x0], e11 = Elevation[y1 * Width + x1];
            float top = e00 + (e10 - e00) * fx;
            float bottom = e01 + (e11 - e01) * fx;
            return top + (bottom - top) * fy;
        }

        /// <summary>Local position of an integer sample (sx = column, sy = row, row 0 = north).</summary>
        public void SampleToLocal(int sx, int sy, out double x, out double z)
        {
            x = (sx - _centerSampleX) * MetersPerSample;
            z = -(sy - _centerSampleY) * MetersPerSample;
        }

        public bool Contains(double x, double z)
        {
            return x >= MinX && x <= MaxX && z >= MinZ && z <= MaxZ;
        }

        public void LatLonToLocal(double lat, double lon, out double x, out double z)
        {
            double tx, ty;
            LatLonToTile(lat, lon, Zoom, out tx, out ty);
            x = (tx - _centerTileX) * TileMeters;
            z = -(ty - _centerTileY) * TileMeters;
        }

        /// <summary>Local position of a point given as FRACTIONAL tile coordinates at this field's
        /// own zoom (e.g. a z14 tile position divided by 2). Web-Mercator tile space is linear in
        /// the same way the local frame is, so this is a plain scale-and-shift - no trigonometry.</summary>
        public void TileFractionToLocal(double tileX, double tileY, out double x, out double z)
        {
            x = (tileX - _centerTileX) * TileMeters;
            z = -(tileY - _centerTileY) * TileMeters;
        }

        /// <summary>Metres per tile edge at ANY zoom (web-Mercator tile space is linear, so this is
        /// the field's own tile size scaled by a power of two; latitude drift is ignored, as everywhere).</summary>
        public double TileMetersAt(int zoom)
        {
            return TileMeters * Math.Pow(2, Zoom - zoom);
        }

        // Per zoom: [2z] = 2^(zoom - Zoom), [2z+1] = tile metres. Height lookups call LocalToTile up to ten
        // times each, and Math.Pow was most of their cost on the phone.
        private volatile double[] _zoomConsts;

        private void ZoomConsts(int zoom, out double s, out double tm)
        {
            double[] t = _zoomConsts;
            if (t == null)
            {
                t = new double[64];
                for (int i = 0; i < 32; i++) { t[2 * i] = Math.Pow(2, i - Zoom); t[2 * i + 1] = TileMeters * Math.Pow(2, Zoom - i); }
                _zoomConsts = t;
            }
            if ((uint)zoom < 32u) { s = t[2 * zoom]; tm = t[2 * zoom + 1]; }
            else { s = Math.Pow(2, zoom - Zoom); tm = TileMetersAt(zoom); }
        }

        /// <summary>Local metres -> fractional tile coordinates at <paramref name="zoom"/>.</summary>
        public void LocalToTile(int zoom, double x, double z, out double tileX, out double tileY)
        {
            double s, tm;
            ZoomConsts(zoom, out s, out tm);
            tileX = _centerTileX * s + x / tm;
            tileY = _centerTileY * s - z / tm;
        }

        /// <summary>Fractional tile coordinates at <paramref name="zoom"/> -> local metres.</summary>
        public void TileToLocal(int zoom, double tileX, double tileY, out double x, out double z)
        {
            double s, tm;
            ZoomConsts(zoom, out s, out tm);
            x = (tileX - _centerTileX * s) * tm;
            z = -(tileY - _centerTileY * s) * tm;
        }

        public void LocalToLatLon(double x, double z, out double lat, out double lon)
        {
            double tx = _centerTileX + x / TileMeters;
            double ty = _centerTileY - z / TileMeters;
            double n = Math.Pow(2, Zoom);
            lon = tx / n * 360.0 - 180.0;
            lat = Math.Atan(Math.Sinh(Math.PI * (1.0 - 2.0 * ty / n))) * 180.0 / Math.PI;
        }

        /// <summary>Local x/z extent of one source tile (tx,ty are 0-based within this block).
        /// North edge is zMax.</summary>
        public void TileBounds(int tx, int ty, out double xMin, out double xMax, out double zMin, out double zMax)
        {
            xMin = (tx * TilePx - _centerSampleX) * MetersPerSample;
            xMax = ((tx + 1) * TilePx - _centerSampleX) * MetersPerSample;
            zMax = -(ty * TilePx - _centerSampleY) * MetersPerSample;
            zMin = -((ty + 1) * TilePx - _centerSampleY) * MetersPerSample;
        }

        public static void LatLonToTile(double lat, double lon, int zoom, out double tileX, out double tileY)
        {
            double n = Math.Pow(2, zoom);
            double latRad = lat * Math.PI / 180.0;
            tileX = (lon + 180.0) / 360.0 * n;
            tileY = (1.0 - Math.Log(Math.Tan(latRad) + 1.0 / Math.Cos(latRad)) / Math.PI) / 2.0 * n;
        }
    }
}
