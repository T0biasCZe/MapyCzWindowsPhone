using System;
using System.Collections.Generic;
using System.Linq;

namespace Br4Decoder
{
    /// <summary>
    /// Port of CDataQTree::ReadDataBlock (func9434) - see BR4-FORMAT-SPEC.md
    /// section 6.6. Reads one block's worth of same-typeId items, byte-aligning
    /// before each one, until exactly meta.Length bytes have been consumed.
    /// </summary>
    /// <summary>Result of a ReadDataBlock call: features successfully decoded
    /// before any failure, plus the failure itself if one item's read (geometry
    /// or attributes) went wrong. Partial results are always usable - an item
    /// failing partway through a block does NOT discard earlier items already
    /// decoded fine in that same block.</summary>
    public struct DataBlockResult
    {
        public List<DecodedFeature> Features;
        public Exception ItemError;
        public int? FailedItemIndex;
    }

    public static class DataBlockReader
    {
        public static DataBlockResult ReadDataBlock(BitStream bs, TileMath tileMath, DataBlockMeta meta, IReadOnlyList<ItemTypeDef> itemTypes, IReadOnlyList<AttributeDeclaration> attributeSchema)
        {
            if (meta.TypeIndex < 0 || meta.TypeIndex >= itemTypes.Count)
                throw new Br4FormatException($"data block type index {meta.TypeIndex} out of range (have {itemTypes.Count} item types)");

            var itemType = itemTypes[(int)meta.TypeIndex];
            var decoder = new GeometryDecoder(tileMath);
            var results = new List<DecodedFeature>();
            Trace.CurrentTypeIndex = meta.TypeIndex;

            long endByte = meta.Length + (bs.BitPosition >> 3);
            int itemIndex = 0;
            while (((bs.BitPosition + 7) >> 3) < endByte)
            {
                bs.AlignByte(); // each item is byte-aligned - confirmed
                if (Trace.On) System.Diagnostics.Debug.WriteLine($"      [item {itemIndex}] geom start @bit={bs.BitPosition} byte={bs.BitPosition >> 3}");

                // A desync inside ONE item's read used to propagate out of this whole
                // method, discarding every earlier item already decoded fine in this
                // same block. The desync's root cause turned out to be the geomKind
                // dispatch bug just below (fixed - spec section 10 item 1) and is no
                // longer expected to trigger on real data, but this per-item isolation
                // is kept as defense-in-depth: geometry is split from attributes so a
                // (now hypothetical) bad attribute read for one item would only drop
                // that item's attributes rather than discarding its already-decoded
                // geometry or aborting the rest of the block.
                object geometry;
                try
                {
                    // Dispatch confirmed against the real WASM br_table in
                    // CDataQTree::ReadDataBlock (func9434): 0=Point, 1=MultiPolygon,
                    // 2=MultiLine. Previously implemented as 0=Point/1=MultiLine/
                    // 2=MultiPolygon(unimplemented), which was wrong - see spec section 10.
                    switch (itemType.GeomKind)
                    {
                        case 0: geometry = decoder.ReadPoint(bs); break;
                        case 1: geometry = decoder.ReadMultiPolygon(bs); break;
                        case 2: geometry = decoder.ReadMultiLine(bs); break;
                        default:
                            throw new Br4FormatException($"unknown geometry kind {itemType.GeomKind} for typeId {itemType.TypeId}");
                    }
                }
                catch (Br4FormatException ex)
                {
                    // A geometry-read failure genuinely can't be recovered from - the
                    // stream position after a failed geometry read is meaningless, so
                    // this block has to stop here (matches the old behavior).
                    if (Trace.On) System.Diagnostics.Debug.WriteLine($"      [item {itemIndex}] geometry FAILED: {ex.Message}");
                    return new DataBlockResult { Features = results, ItemError = ex, FailedItemIndex = itemIndex };
                }
                if (Trace.On) System.Diagnostics.Debug.WriteLine($"      [item {itemIndex}] geom end / attrs start @bit={bs.BitPosition} byte={bs.BitPosition >> 3}  geometry={Describe(geometry)}");

                // ReadAttributes is called once per item, immediately after its
                // geometry, from within this same per-item loop in the real code
                // (confirmed by finding ReadAttributes's one and only call site
                // sits directly inside ReadDataBlock's body, right after the
                // geometry br_table dispatch) - spec section on ReadAttributes.
                Dictionary<uint, object> attributes;
                Exception attrError = null;
                try
                {
                    attributes = AttributeValueDecoder.ReadAttributes(bs, attributeSchema);
                    if (Trace.On) System.Diagnostics.Debug.WriteLine($"      [item {itemIndex}] attrs end @bit={bs.BitPosition} byte={bs.BitPosition >> 3}  count={attributes.Count}");
                }
                catch (PartialAttributesException ex)
                {
                    if (Trace.On) System.Diagnostics.Debug.WriteLine($"      [item {itemIndex}] attrs FAILED, kept {ex.PartialAttributes.Count} decoded before it (geometry also kept): {ex.Message}");
                    attributes = ex.PartialAttributes;
                    attrError = ex;
                }
                catch (Br4FormatException ex)
                {
                    if (Trace.On) System.Diagnostics.Debug.WriteLine($"      [item {itemIndex}] attrs FAILED (geometry kept): {ex.Message}");
                    attributes = new Dictionary<uint, object>();
                    attrError = ex;
                }

                results.Add(new DecodedFeature { TypeId = itemType.TypeId, Geometry = geometry, Attributes = attributes });

                if (attrError != null)
                {
                    // The bitstream position is untrustworthy after a failed
                    // attribute read (same desync problem) - can't safely attempt
                    // more items in this block, but this item's geometry (and every
                    // earlier item) is still real, kept data.
                    return new DataBlockResult { Features = results, ItemError = attrError, FailedItemIndex = itemIndex };
                }

                // Defensive: a single item should never read past this block's own
                // declared end by more than a small margin (a little overshoot right
                // at the boundary is expected/harmless, see BR4-FORMAT-SPEC.md
                // section 6.6b). A large overshoot means a desync happened inside
                // this item's own read (known open issue, spec section 10) and this
                // block's remaining bytes can no longer be trusted - stop here
                // instead of silently consuming subsequent blocks' data as garbage.
                long overshoot = ((bs.BitPosition + 7) >> 3) - endByte;
                if (overshoot > meta.Length + 64)
                {
                    var ex = new Br4FormatException(
                        $"item read {overshoot} bytes past declared block end (length={meta.Length}) - likely desync (spec section 10)");
                    if (Trace.On) System.Diagnostics.Debug.WriteLine($"      [item {itemIndex}] FAILED: {ex.Message}");
                    return new DataBlockResult { Features = results, ItemError = ex, FailedItemIndex = itemIndex };
                }
                itemIndex++;
            }
            return new DataBlockResult { Features = results, ItemError = null, FailedItemIndex = null };
        }

        // Written without C#7 pattern-matching ("is X p") or ??/?. null-propagation
        // shortcuts - this file is compiled into the WP8.1 Silverlight target via
        // MapRender.Shared, which only supports C#6 syntax.
        private static string Describe(object geometry)
        {
            var p = geometry as PointGeometry;
            if (p != null) return $"Point{p.Point}";
            var ml = geometry as MultiLineGeometry;
            if (ml != null) return $"MultiLine({ml.Lines.Count} lines, {ml.Lines.Sum(l => l.Count)} verts)";
            var pg = geometry as PolygonGeometry;
            if (pg != null) return $"Polygon({pg.Rings.Count} rings, {pg.Rings.Sum(r => r.Count)} verts)";
            return geometry == null ? "null" : geometry.GetType().Name;
        }
    }
}
