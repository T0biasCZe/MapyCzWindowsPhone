using System;
using System.Collections.Generic;
using System.Text;

namespace Br4Decoder
{
    /// <summary>
    /// Port of CAttributeDecoderV4::ReadAttributes (func9325) and the per-type
    /// Decode* functions (funcs 9307-9323) - see BR4-FORMAT-SPEC.md section 5.2
    /// and the ReadAttributes trace added while investigating text labels.
    ///
    /// Called once per item, immediately after its geometry is decoded, from
    /// within the same per-item loop as CDataQTree::ReadDataBlock (spec 6.6) -
    /// confirmed by finding ReadAttributes's one and only call site sits directly
    /// inside ReadDataBlock's body, right after the geometry br_table dispatch.
    /// </summary>
    public static class AttributeValueDecoder
    {
        /// <summary>Language the type-15 attribute decoder resolves translations against - the
        /// equivalent of CLanguageSelector's application language, which wins outright when a
        /// translation matches it (func4683). Czech to match the corpus and the /poiagg
        /// lang:[cs,sk,en] the real client sends.</summary>
        public static string ApplicationLanguage = "cs";

        /// <summary>Second-choice language (CLanguageSelector's system language). After this
        /// comes "en", then whichever translation carries the default flag - which is the one
        /// real POI tiles actually hit, since they ship a single "other" (local-name)
        /// translation.</summary>
        public static string SystemLanguage = "cs";

        /// <summary>
        /// count = C# reads: "has any attributes" flag, then how many of the
        /// DECLARED schema entries are actually PRESENT for this item (sparse -
        /// not every feature has every declared attribute), then that many
        /// delta-coded indices into the schema, decoding each value by its
        /// declared type.
        /// </summary>
        public static Dictionary<uint, object> ReadAttributes(BitStream bs, IReadOnlyList<AttributeDeclaration> schema)
        {
            var result = new Dictionary<uint, object>();
            long hasAnyBit = bs.BitPosition;
            uint hasAny = bs.GetBits(1);
            if (Trace.On) System.Diagnostics.Debug.WriteLine($"        hasAny={hasAny} @bit={hasAnyBit}");
            if (hasAny == 0) return result; // no attributes at all for this item
            bs.AlignByte();
            long countBit = bs.BitPosition;
            ulong presentCount = bs.ReadVarUInt();
            if (Trace.On) System.Diagnostics.Debug.WriteLine($"        presentCount={presentCount} @bit={countBit} .. {bs.BitPosition}");
            if (presentCount == 0) return result;

            long runningIndex = -1;
            for (ulong i = 0; i < presentCount; i++)
            {
                bs.AlignByte();
                long deltaBit = bs.BitPosition;
                ulong delta = bs.ReadVarUInt();
                runningIndex += (long)delta;
                if (Trace.On) System.Diagnostics.Debug.WriteLine($"        [{i}] delta={delta} -> index={runningIndex} @bit={deltaBit} .. {bs.BitPosition}");
                if (runningIndex < 0 || runningIndex >= schema.Count)
                    // Keep whatever attributes already decoded fine THIS call before
                    // throwing - a desync partway through one item's attribute list
                    // (spec section 10, still unexplained) shouldn't discard the
                    // earlier attributes on the SAME item that were read correctly.
                    throw new PartialAttributesException(result,
                        $"attribute schema index {runningIndex} out of range (have {schema.Count} declared)");
                var decl = schema[(int)runningIndex];
                long valBit = bs.BitPosition;
                object value;
                try
                {
                    value = DecodeValue(bs, decl.TypeSelector);
                }
                catch (Br4FormatException ex)
                {
                    throw new PartialAttributesException(result, ex.Message);
                }
                if (Trace.On) System.Diagnostics.Debug.WriteLine($"        [{i}] schema[{runningIndex}] nameHash={decl.NameHash} type={decl.TypeSelector} value={value} @bit={valBit} .. {bs.BitPosition}");
                result[decl.NameHash] = value;
            }
            return result;
        }

        /// <summary>Dispatches by the type_selector recorded in LoadDeclarations
        /// (spec 5.1/5.2). Matches funcs 9307 (Bool) through 9323 (Unknown) 1:1.</summary>
        public static object DecodeValue(BitStream bs, int typeSelector)
        {
            switch (typeSelector)
            {
                case 1: // Bool
                    return bs.GetBits(1) != 0;
                case 2: // UnsignedFibonacci
                    return bs.DecodeFibonacciZeroable();
                case 3: // SignedFibonacci - sign bit, then Fibonacci; same asymmetric
                        // convention as the line-delta coding (spec 6.7.5)
                    {
                        bool sign = bs.GetBits(1) != 0;
                        long mag = bs.DecodeFibonacci();
                        return sign ? -mag : (mag - 1);
                    }
                case 4: // Int32
                    return unchecked((int)bs.GetBits(32));
                case 5: // UInt32
                    return bs.GetBits(32);
                case 6: // Int64
                    return unchecked((long)bs.GetBits64(64));
                case 7: // UInt64
                    return bs.GetBits64(64);
                case 8: // VariableUInt
                    return bs.ReadVarUInt();
                case 9: // VariableInt
                    return bs.ReadVarInt();
                case 10: // Float32
                    {
                        uint bits = bs.GetBits(32);
                        return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
                    }
                case 11: // Float64
                    {
                        ulong bits = bs.GetBits64(64);
                        return BitConverter.ToDouble(BitConverter.GetBytes(bits), 0);
                    }
                case 12: // String - VarUInt length + raw UTF-8 bytes (func9318, verified)
                    return DecodeString(bs);
                case 13: // GeometryAngle360 - VarUInt, *0.1 -> degrees (func9319, verified)
                    return (double)bs.ReadVarUInt() * 0.1;
                case 14: // PoiZoomMinMax - two raw bytes {minZoom, maxZoom} (func9320, verified -
                         // the real code then packs these into a zoom-range bitmask; the two
                         // raw values are what matters for a decoder, so that's what's returned)
                    {
                        uint minZoom = bs.GetBits(8);
                        uint maxZoom = bs.GetBits(8);
                        return new PoiZoomRange(minZoom, maxZoom);
                    }
                case 15: // Selected localized string (func9321). Same OUTER shape as a plain
                         // String - VarUInt length + that many bytes - but the bytes are a
                         // nested localized-string blob, not text. func9321 hands them to
                         // CLocalizedStringDecoder::Decode along with the configured language
                         // and gets back one translation. See LocalizedString.cs. Decoding the
                         // blob as text is what put a stray '"' and a length byte at the front
                         // of every POI name.
                    return DecodeLocalized(bs).Select(ApplicationLanguage, SystemLanguage);
                case 16: // Localized string (func9322) - identical wire shape, but the whole
                         // CLocalizedString survives into the attribute rather than one picked
                         // translation. Not yet seen in any real tile; decoded rather than
                         // thrown so that it degrades to a readable value if it ever appears.
                    return DecodeLocalized(bs);
                default: // 0 or >=17 - Unknown (func9323)
                    throw new Br4FormatException($"attribute type {typeSelector} has no known decode (spec section 5.2)");
            }
        }

        /// <summary>Reads the outer VarUInt-length-prefixed blob and parses it as a
        /// CLocalizedString (func9321/func9322 both do exactly this before diverging on what
        /// they do with the result).</summary>
        private static LocalizedString DecodeLocalized(BitStream bs)
        {
            ulong len = bs.ReadVarUInt();
            if (len > 10000000) throw new Br4FormatException($"implausible localized-string length {len} - likely desync");
            return LocalizedString.Parse(bs.ReadBytes((int)len));
        }

        private static string DecodeString(BitStream bs)
        {
            ulong len = bs.ReadVarUInt();
            // Not "10_000_000" (C#7 digit separators) - this file is compiled into the
            // WP8.1 Silverlight target via MapRender.Shared, which only supports C#6.
            if (len > 10000000) throw new Br4FormatException($"implausible string length {len} - likely desync");
            byte[] bytes = bs.ReadBytes((int)len);
            // Not Encoding.GetString(byte[]) - Silverlight's Encoding class only has the
            // (byte[], int, int) overload (this file is compiled into the WP8.1
            // Silverlight target via MapRender.Shared).
            return Encoding.UTF8.GetString(bytes, 0, bytes.Length);
        }
    }
}
