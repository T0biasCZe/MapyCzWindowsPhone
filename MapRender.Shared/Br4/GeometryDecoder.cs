using System.Collections.Generic;

namespace Br4Decoder
{
    /// <summary>
    /// Port of DataLoader::Sources::BarrelV4::Internal::CGeometryDecoder
    /// (funcs 9475-9482) - see BR4-FORMAT-SPEC.md section 6.7.
    /// </summary>
    public sealed class GeometryDecoder
    {
        private readonly TileMath _tileMath;
        private readonly int _bitsPerCoord;
        private readonly long _extent;

        public GeometryDecoder(TileMath tileMath)
        {
            _tileMath = tileMath;
            _bitsPerCoord = tileMath.BitsPerCoord;
            _extent = 1L << _bitsPerCoord;
        }

        /// <summary>Shared coordinate primitive (inlined at every read site in the
        /// real code, not a separate function) - fixed-width with a one-bit
        /// "extend to exactly extent" escape hatch, spec 6.7.2.</summary>
        private long ReadCoord(BitStream bs)
        {
            long v = bs.GetBits(_bitsPerCoord);
            if (v == _extent - 1)
            {
                if (bs.GetBits(1) != 0) v = _extent;
            }
            return v;
        }

        /// <summary>func9476 - spec 6.7.3.</summary>
        public PointGeometry ReadPoint(BitStream bs)
        {
            bs.GetBits(1); // leading flag - purpose not fully resolved, only the "normal" path was traced
            long x = ReadCoord(bs);
            long y = ReadCoord(bs);
            return new PointGeometry { Point = _tileMath.TransformCoord(x, y) };
        }

        // Defensive caps, not derived from the format itself: a real tile has at
        // most a few thousand vertices per line/lines per block. If a count comes
        // out far beyond that, something upstream has desynced (see the known open
        // bug in BR4-FORMAT-SPEC.md section 10 - occasionally observed corrupting
        // one item's read and running arbitrarily far past its block's declared
        // end). Throwing here converts silent garbage + runaway byte consumption
        // into a clean, isolated failure of just that one item.
        // Not "1_000_000" (C#7 digit separators) - this file is compiled into the
        // WP8.1 Silverlight target via MapRender.Shared, which only supports C#6.
        private const ulong MaxPlausibleLineCount = 1000000;
        private const long MaxPlausibleVertexCount = 1000000;

        /// <summary>func9479 - spec 6.7.4.</summary>
        public MultiLineGeometry ReadMultiLine(BitStream bs)
        {
            var geom = new MultiLineGeometry();
            ulong lineCount = bs.ReadVarUInt(); // plain VarUInt, not Fibonacci
            if (lineCount > MaxPlausibleLineCount)
                throw new Br4FormatException($"implausible lineCount {lineCount} - likely desync (spec section 10)");
            for (ulong i = 0; i < lineCount; i++)
            {
                bs.AlignByte(); // each sub-line is byte-aligned
                geom.Lines.Add(ReadLineString(bs));
            }
            return geom;
        }

        /// <summary>func9480 - the actual per-vertex coordinate stream. Spec 6.7.5.</summary>
        private List<LocalPoint> ReadLineString(BitStream bs)
        {
            long vcBit = bs.BitPosition;
            long vertexCount = bs.DecodeFibonacci();
            if (Trace.On) System.Diagnostics.Debug.WriteLine($"          vertexCount={vertexCount} @bit={vcBit} .. {bs.BitPosition}");
            if (vertexCount > MaxPlausibleVertexCount)
                throw new Br4FormatException($"implausible vertexCount {vertexCount} - likely desync (spec section 10)");
            var output = new List<LocalPoint>(vertexCount > 0 && vertexCount < 100000 ? (int)vertexCount : 4);

            bool deltaMode = bs.GetBits(1) != 0; // per-line mode flag, chosen by the encoder
            if (Trace.On) System.Diagnostics.Debug.WriteLine($"          deltaMode={deltaMode} @bit={bs.BitPosition}");

            long v0Bit = bs.BitPosition;
            long x = ReadCoord(bs);
            long y = ReadCoord(bs);
            if (Trace.On) System.Diagnostics.Debug.WriteLine($"          vertex[0] absolute x={x} y={y} @bit={v0Bit} .. {bs.BitPosition}");
            output.Add(_tileMath.TransformCoord(x, y)); // first vertex: always absolute

            // Delta-mode coordinates should stay within a few multiples of the
            // tile's own coordinate range - anything wildly beyond that means a
            // corrupt/desynced Fibonacci read (see the MaxPlausible* comment above).
            long boundMargin = _extent * 8;

            for (long i = 1; i < vertexCount; i++)
            {
                long viBit = bs.BitPosition;
                if (deltaMode)
                {
                    bool signX = bs.GetBits(1) != 0;
                    long magX = bs.DecodeFibonacci();
                    bool signY = bs.GetBits(1) != 0;
                    long magY = bs.DecodeFibonacci();
                    // same asymmetric convention as DecodeSignedFibonacci (spec 5.2):
                    // negative uses raw magnitude, positive/zero subtracts 1.
                    x += signX ? -magX : (magX - 1);
                    y += signY ? -magY : (magY - 1);
                    if (Trace.On) System.Diagnostics.Debug.WriteLine($"          vertex[{i}] delta signX={signX} magX={magX} signY={signY} magY={magY} -> x={x} y={y} @bit={viBit} .. {bs.BitPosition}");
                    if (x < -boundMargin || x > boundMargin || y < -boundMargin || y > boundMargin)
                        throw new Br4FormatException($"delta-decoded coordinate ({x},{y}) far outside plausible range - likely desync (spec section 10)");
                }
                else
                {
                    x = ReadCoord(bs);
                    y = ReadCoord(bs);
                    if (Trace.On) System.Diagnostics.Debug.WriteLine($"          vertex[{i}] absolute x={x} y={y} @bit={viBit} .. {bs.BitPosition}");
                }
                output.Add(_tileMath.TransformCoord(x, y));
            }
            return output;
        }

        /// <summary>func9481 - geomKind=1. Confirmed against the real WASM br_table dispatch
        /// in CDataQTree::ReadDataBlock (previously mis-documented as geomKind=2's function).
        /// Structurally identical to ReadMultiLine: a plain VarUInt ring count, each ring
        /// byte-aligned and read independently.</summary>
        public PolygonGeometry ReadMultiPolygon(BitStream bs)
        {
            var geom = new PolygonGeometry();
            ulong ringCount = bs.ReadVarUInt();
            if (ringCount > MaxPlausibleLineCount)
                throw new Br4FormatException($"implausible ringCount {ringCount} - likely desync (spec section 10)");
            for (ulong i = 0; i < ringCount; i++)
            {
                bs.AlignByte(); // each ring is byte-aligned, same as a MultiLine's lines
                geom.Rings.Add(ReadPolygonRing(bs));
            }
            return geom;
        }

        /// <summary>func9482. Same vertex-stream shape as ReadLineString (deltaMode flag,
        /// first vertex always absolute, same asymmetric signed-Fibonacci delta convention)
        /// with two confirmed differences:
        ///   - the encoded count is (DecodeFibonacci() - 1), not DecodeFibonacci() directly
        ///   - a count of 0 is a special case: an implicit rectangle covering the WHOLE tile
        ///     extent - (0,0),(extent,0),(extent,extent),(0,extent) - with no further bits
        ///     consumed for coordinates. Used for polygon features that just fill their tile.</summary>
        private List<LocalPoint> ReadPolygonRing(BitStream bs)
        {
            long vertexCount = bs.DecodeFibonacciZeroable();
            if (Trace.On) System.Diagnostics.Debug.WriteLine($"          ring vertexCount={vertexCount} @bit={bs.BitPosition}");
            if (vertexCount == 0)
            {
                return new List<LocalPoint>
                {
                    _tileMath.TransformCoord(0, 0),
                    _tileMath.TransformCoord(_extent, 0),
                    _tileMath.TransformCoord(_extent, _extent),
                    _tileMath.TransformCoord(0, _extent),
                };
            }
            if (vertexCount > MaxPlausibleVertexCount)
                throw new Br4FormatException($"implausible ring vertexCount {vertexCount} - likely desync (spec section 10)");
            var output = new List<LocalPoint>(vertexCount < 100000 ? (int)vertexCount : 4);

            bool deltaMode = bs.GetBits(1) != 0;
            long x = ReadCoord(bs);
            long y = ReadCoord(bs);
            output.Add(_tileMath.TransformCoord(x, y)); // first vertex: always absolute

            long boundMargin = _extent * 8;
            for (long i = 1; i < vertexCount; i++)
            {
                if (deltaMode)
                {
                    bool signX = bs.GetBits(1) != 0;
                    long magX = bs.DecodeFibonacci();
                    bool signY = bs.GetBits(1) != 0;
                    long magY = bs.DecodeFibonacci();
                    x += signX ? -magX : (magX - 1);
                    y += signY ? -magY : (magY - 1);
                    if (x < -boundMargin || x > boundMargin || y < -boundMargin || y > boundMargin)
                        throw new Br4FormatException($"delta-decoded ring coordinate ({x},{y}) far outside plausible range - likely desync (spec section 10)");
                }
                else
                {
                    x = ReadCoord(bs);
                    y = ReadCoord(bs);
                }
                output.Add(_tileMath.TransformCoord(x, y));
            }
            return output;
        }
    }
}
