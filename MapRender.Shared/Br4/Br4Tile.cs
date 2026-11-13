using System.Collections.Generic;

namespace Br4Decoder
{
    /// <summary>
    /// Top-level entry point - decodes one .br4 file's bytes (the whole HTTP
    /// response body, before any outer-container splitting) into one BarrelBlock
    /// per outer-container block (1 for outer v1, 2 for outer v2, 0 for the
    /// "empty tile" sentinel).
    ///
    /// IMPORTANT LIMITATION (see BR4-FORMAT-SPEC.md section 6.9/10): this reads
    /// each block's ROOT-LEVEL data directly and does NOT perform quad-tree
    /// recursive descent (CDataQTree::ReadChildrenOffsets, func9422, not yet
    /// reverse-engineered). This is correct whenever a tile's data lives entirely
    /// in the root node - true of every real sample examined so far (tag8's raw
    /// value, which would signal a nonzero bulk-data offset from a deeper node,
    /// was 0 in all of them) - but is NOT a general implementation of the format.
    /// If GetTree().BulkDataOffset ends up not matching what LoadBlock()
    /// naturally seeks to, or a tile's decoded feature count looks suspiciously
    /// low, that's the sign this assumption has been outgrown.
    /// </summary>
    public static class Br4Tile
    {
        /// <param name="rawFileBytes">The whole response body of a .br4 request.</param>
        /// <param name="requestedZoom">The zoom actually requested (the Z in
        /// .../{z}/{z}-{x}-{y}.br4's filename, or the outer request's own zoom for
        /// the poi/online/v7 endpoint) - this is CTileMath's coarseZoom (spec 6.6b)
        /// and is NOT stored in the file itself, so the caller must supply it.</param>
        public static List<BarrelBlock> Load(byte[] rawFileBytes, int requestedZoom)
        {
            var outer = OuterContainer.Split(rawFileBytes);
            var result = new List<BarrelBlock>();
            if (outer.Kind == OuterKind.Empty) return result;

            foreach (var blockBytes in outer.Blocks)
            {
                result.Add(LoadBlock(blockBytes, requestedZoom));
            }
            return result;
        }

        /// <summary>One outer-container block = one complete, independent BarrelV4 payload.</summary>
        private static BarrelBlock LoadBlock(byte[] blockBytes, int requestedZoom)
        {
            var bs = new BitStream(blockBytes);
            var block = new BarrelBlock();

            // --- CBarrelV4::LoadBarrelHead (func9335) - spec section 4 ---
            bs.Seek(0);
            block.InnerVersion = bs.ReadVarUInt();
            block.BodyLength = bs.ReadVarUInt();
            // In BITS, not bytes - this value gets stored (via tag8) into
            // DataQTreeHead.BulkDataOffset and used directly as a raw CBitStream::Seek
            // argument later (spec 6.2/6.6b), and Seek takes bits. Dividing this down to
            // bytes here was the bug: every leaf read started 8x too early in the stream.
            long barrelBodyEndOffset = bs.BitPosition + (long)block.BodyLength * 8;

            TagDirectory.Read(bs, block.BodyLength, (tagId, wireType, value, s) =>
            {
                switch (tagId)
                {
                    case 1: // LEN -> CDataQTree
                        block.Tree = DataQTree.Load(s, value, barrelBodyEndOffset);
                        break;
                    case 2: // LEN -> CAttributeDecoderV4::LoadDeclarations
                        block.AttributeSchema = AttributeDecoder.LoadDeclarations(s);
                        break;
                    // tags 3/4/5 (CCountryCode / raw field / raw blob) never observed in any
                    // real sample - left unimplemented, matches spec section 4.2.
                }
            });

            if (block.Tree == null)
            {
                // No tag1 in this block at all (never observed, but be honest about it
                // rather than NullReferenceException-ing later).
                return block;
            }

            try
            {
                ReadLeafData(bs, block, requestedZoom);
            }
            catch (System.Exception ex)
            {
                // Isolate leaf-data failures to this one outer-container block - most
                // commonly the still-unresolved block2 (spec section 2) or geomKind=2
                // (ReadMultiPolygon, spec 6.9). Header/schema/Tree parsed fine and are
                // still usable; don't throw away a good block1 over a bad block2.
                block.LeafReadError = ex;
            }
            return block;
        }

        /// <summary>
        /// Port of the relevant parts of CDataQTree::ReadItemsFromLeafUncompressed
        /// (func9429) - spec section 6.6b - under the "root-only" simplification
        /// described in this class's doc comment. Does NOT implement the
        /// zstd-compressed-leaf path (CDataQTree field@60/@64, spec 6.6b) since it
        /// has never been observed in a real sample; throws clearly if hit.
        /// </summary>
        internal static void ReadLeafData(BitStream bs, BarrelBlock block, int requestedZoom)
        {
            var tree = block.Tree;
            bs.Seek(tree.BulkDataOffset); // already in bits, see LoadBlock's barrelBodyEndOffset comment

            // Per-node header from CDataQTree::ReadItemsFromTree (spec 6.6b) - NOT
            // part of ReadItemsFromLeaf itself, but always read immediately before
            // calling into it. A 1-bit "is this a leaf" flag, then a 5-bit value
            // (used elsewhere for quad-tree depth tracking - not needed here), then
            // byte-align. Skipping this was an earlier bug: it silently shifted
            // every subsequent read by up to a full byte.
            uint isLeaf = bs.GetBits(1);
            bs.GetBits(5);
            bs.AlignByte();
            if (isLeaf == 0)
                throw new Br4FormatException(
                    "root node is not a leaf - quad-tree child descent (ReadChildrenOffsets, spec 6.9) is required and not implemented yet");

            // Country-code list - skipped (not needed for geometry; would need
            // CCountryCode's real meaning to be useful, not yet traced).
            ulong countryCodeCount = bs.ReadVarUInt();
            for (ulong i = 0; i < countryCodeCount; i++) bs.GetBits(32);

            var blockMetas = DataQTree.ReadDataBlocksMeta(bs);
            bs.AlignByte();
            long runningByteOffset = bs.BitPosition >> 3; // "leafOffsetBase" in the spec's terms

            int fineZoom = (int)tree.FineZoom;
            var tileMath = new TileMath(requestedZoom, fineZoom);

            foreach (var meta in blockMetas)
            {
                bs.Seek(runningByteOffset * 8);
                try
                {
                    var result = DataBlockReader.ReadDataBlock(bs, tileMath, meta, tree.ItemTypes, block.AttributeSchema);
                    // result.Features holds every item that decoded fine, even if a
                    // later item in this same block failed (DataBlockReader isolates
                    // per-item now, not just per-block) - always keep them.
                    block.Features.AddRange(result.Features);
                    if (result.ItemError != null)
                        block.DataBlockErrors.Add(new DataBlockError(meta.TypeIndex, result.ItemError));
                }
                catch (System.Exception ex)
                {
                    // Whole-block-level failures only reach here now (e.g. the
                    // typeIndex-out-of-range bounds check at the top of
                    // ReadDataBlock, before any item is attempted) - isolate those
                    // too so one bad block doesn't discard other blocks in the same leaf.
                    block.DataBlockErrors.Add(new DataBlockError(meta.TypeIndex, ex));
                }
                runningByteOffset += meta.Length;
            }
        }
    }
}
