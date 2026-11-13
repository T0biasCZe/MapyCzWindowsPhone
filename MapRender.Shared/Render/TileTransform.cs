using System;
using Br4Decoder;
using MapRender.Raster;

namespace MapRender.Render
{
    /// <summary>
    /// Converts data-tile-local metres (a decoded feature's LocalPoint, from Br4Tile via
    /// CTileMath - BR4-FORMAT-SPEC.md section 6.8) into pixel coordinates within a specific
    /// display tile's output buffer, accounting for the data tile usually being coarser than
    /// the display tile it's covering (the dataGrid mechanism - BR4-FORMAT-SPEC.md section
    /// 11.3, one data tile commonly serves up to a 16x16 grid of display tiles at z20).
    ///
    /// Y AXIS IS FLIPPED relative to X - CONFIRMED EMPIRICALLY, not assumed. Decoded real
    /// city-name Point features from testbr4files/7-68-43.br4 and cross-checked their local
    /// Y against real known latitude:
    ///   Klatovy  (49.40N) Y= 80412
    ///   Pribram  (49.69N) Y=129943
    ///   Cheb     (50.08N) Y=198125
    ///   Chomutov (50.46N) Y=264166
    ///   Most     (50.50N) Y=272116
    ///   Teplice  (50.64N) Y=296576
    /// Local Y increases WITH latitude (northward) - the opposite of the standard slippy-tile
    /// pixel convention (Y increasing southward/downward, matching how a raster tile's rows
    /// are stored top-to-bottom north-to-south). X was cross-checked the same way against
    /// real longitude and needs NO flip (increases eastward as expected). So CTileMath's
    /// local coordinate origin is effectively each data tile's SOUTH-WEST corner, not the
    /// usual north-west - this transform flips Y (in local-metres space, before the
    /// zoom/offset scale) to correct for that.
    /// </summary>
    public struct TileTransform
    {
        private readonly float _scale;
        private readonly float _offsetX;
        private readonly float _offsetY;
        private readonly float _dataTileSizeMeters;
        private readonly float _margin;

        /// <param name="displayZ">The zoom of the tile actually being rendered.</param>
        /// <param name="displayX">The display tile's own X index.</param>
        /// <param name="displayY">The display tile's own Y index.</param>
        /// <param name="dataZ">The .br4 tile's own zoom (ZoomMapping.DataGrid).</param>
        /// <param name="dataX">The specific data tile's X index.</param>
        /// <param name="dataY">The specific data tile's Y index.</param>
        /// <param name="outputSize">256, the display tile's pixel size.</param>
        /// <param name="margin">Added to every output coordinate - matches the margin baked
        /// into the target PixelBuffer (TileRenderer renders at outputSize+2*margin and crops
        /// at the end), so callers can use this transform's output directly with no further
        /// offset math.</param>
        public TileTransform(int displayZ, int displayX, int displayY, int dataZ, long dataX, long dataY, int outputSize, float margin)
        {
            _dataTileSizeMeters = (float)Br4Decoder.Utils.CGeoMath.TileSizeInMercatorsAtZoom(dataZ);
            double scaleUp = Math.Pow(2, displayZ - dataZ); // data tiles per display tile, per axis (>=1 typically)
            _scale = (float)(outputSize * scaleUp / _dataTileSizeMeters);
            _offsetX = (float)((dataX * scaleUp - displayX) * outputSize);
            _offsetY = (float)((dataY * scaleUp - displayY) * outputSize);
            _margin = margin;
        }

        public Vec2 Apply(LocalPoint p)
        {
            float flippedY = _dataTileSizeMeters - (float)p.Y;
            float x = (float)p.X * _scale + _offsetX + _margin;
            float y = flippedY * _scale + _offsetY + _margin;
            return new Vec2(x, y);
        }
    }
}
