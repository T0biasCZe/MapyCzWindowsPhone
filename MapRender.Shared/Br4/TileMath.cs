using System;

namespace Br4Decoder
{
    /// <summary>
    /// Port of DataLoader::Sources::BarrelV4::Internal::CTileMath (funcs 9471-9473)
    /// - see BR4-FORMAT-SPEC.md sections 6.6b and 6.8.
    ///
    /// coarseZoom = the requested tile's own zoom (the Z in .../{z}/{z}-{x}-{y}.br4) -
    ///              constant for the whole file.
    /// fineZoom   = DataQTreeHead.FineZoom, read from the wire - varies per tile
    ///              (usually coarseZoom+10, but +12 was observed on some z16 tiles -
    ///              always read it, never assume the formula).
    ///
    /// TransformCoord is a pure scale, no offset - output is tile-local Mercator
    /// meters relative to the tile's own origin. No lat/lon needed inside a tile.
    /// </summary>
    public sealed class TileMath
    {
        public int BitsPerCoord { get; }
        public double Scale { get; }

        public TileMath(int coarseZoom, int fineZoom)
        {
            if (coarseZoom >= fineZoom)
                throw new Br4FormatException($"CTileMath: coarseZoom ({coarseZoom}) must be < fineZoom ({fineZoom})");
            BitsPerCoord = fineZoom - coarseZoom;
            if (BitsPerCoord > 32)
                throw new Br4FormatException($"CTileMath: bitsPerCoord {BitsPerCoord} exceeds 32 - BitStream.GetBits can't read it directly");
            double tileSizeMeters = Utils.CGeoMath.TileSizeInMercatorsAtZoom(coarseZoom);
            Scale = tileSizeMeters / Math.Pow(2, BitsPerCoord);
        }

        public LocalPoint TransformCoord(long x, long y) => new LocalPoint(x * Scale, y * Scale);
    }

    namespace Utils
    {
        /// <summary>func9734 - full Web Mercator circumference in meters / 2^zoom.</summary>
        public static class CGeoMath
        {
            private const double WebMercatorCircumferenceMeters = 40075016.685578;

            public static double TileSizeInMercatorsAtZoom(int zoom) => WebMercatorCircumferenceMeters / Math.Pow(2, zoom);
        }
    }
}
