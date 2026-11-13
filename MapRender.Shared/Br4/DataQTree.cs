using System.Collections.Generic;

namespace Br4Decoder
{
    /// <summary>
    /// Port of CDataQTree's head parsing - see BR4-FORMAT-SPEC.md section 6.1-6.5.
    /// LoadHead's logic is fully inlined into the real ctor; the actual dispatch
    /// lives in a lambda (func9443) reproduced here as the switch in Load().
    /// </summary>
    public static class DataQTree
    {
        /// <param name="bs">Positioned at the start of CDataQTree's own tag directory.</param>
        /// <param name="ownLength">Declared length of that directory, in bytes (the tag1 sub_len from LoadBarrelHead).</param>
        /// <param name="barrelBodyEndOffset">Absolute BIT offset where CBarrelV4's tag directory ends (spec 4.2/6.2, used for tag8/field48 - Seek takes bits, not bytes).</param>
        public static DataQTreeHead Load(BitStream bs, ulong ownLength, long barrelBodyEndOffset)
        {
            var head = new DataQTreeHead();
            TagDirectory.Read(bs, ownLength, (tagId, wireType, value, s) =>
            {
                switch (tagId)
                {
                    case 1: head.FineZoom = (long)value; break;
                    case 2: head.Field4Unknown = (long)value; break;
                    case 3: LoadBBoxes(s, head); break;
                    case 4: LoadItemTypeDefinitions(s, head); break;
                    case 5: head.SelfZoom = (long)value; break;
                    case 6: head.SelfX = (long)value; break;
                    case 7: head.SelfY = (long)value; break;
                    case 8: head.BulkDataOffset = barrelBodyEndOffset + (long)value; break;
                    // other tags: log-and-ignore in the real code; nothing to do here -
                    // the outer TagDirectory.Read force-seeks past it regardless.
                }
            });
            return head;
        }

        /// <summary>func9424 - plain VarUInt (NOT Fibonacci), 16 bytes/entry conceptually.</summary>
        private static void LoadBBoxes(BitStream bs, DataQTreeHead head)
        {
            ulong count = bs.ReadVarUInt();
            for (ulong i = 0; i < count; i++)
            {
                long minX = (long)bs.ReadVarUInt();
                long minY = (long)bs.ReadVarUInt();
                long width = (long)bs.ReadVarUInt();
                long height = (long)bs.ReadVarUInt();
                head.BBoxes.Add(new BBox { MinX = minX, MinY = minY, MaxX = minX + width, MaxY = minY + height });
            }
        }

        /// <summary>func9425 - delta-coded ascending typeId, Fibonacci throughout.</summary>
        private static void LoadItemTypeDefinitions(BitStream bs, DataQTreeHead head)
        {
            long count = bs.DecodeFibonacciZeroable();
            long runningTypeId = 0;
            for (long i = 0; i < count; i++)
            {
                runningTypeId += bs.DecodeFibonacci();
                long secondField = bs.DecodeFibonacciZeroable();
                head.ItemTypes.Add(new ItemTypeDef { TypeId = runningTypeId, GeomKind = secondField });
            }
        }

        /// <summary>func9432 - the block directory. Offset is delta-coded (VarUInt);
        /// length is read directly, not accumulated (spec 6.5).</summary>
        public static List<DataBlockMeta> ReadDataBlocksMeta(BitStream bs)
        {
            var list = new List<DataBlockMeta>();
            ulong count = bs.ReadVarUInt();
            long runningOffset = -1;
            for (ulong i = 0; i < count; i++)
            {
                ulong delta = bs.ReadVarUInt();
                runningOffset += (long)delta;
                long length = (long)bs.ReadVarUInt();
                list.Add(new DataBlockMeta { TypeIndex = runningOffset, Length = length });
            }
            return list;
        }
    }
}
