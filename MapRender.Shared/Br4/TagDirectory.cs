namespace Br4Decoder
{
    /// <summary>
    /// Port of DataLoader::Sources::BarrelV4::Internal::readTagBasedStructure
    /// (func9474) - see BR4-FORMAT-SPEC.md section 4.1. Generic, reused for both
    /// CBarrelV4::LoadBarrelHead and CDataQTree's own head section.
    /// </summary>
    public static class TagDirectory
    {
        public const int WireValue = 0;
        public const int WireLength = 2;

        public delegate void EntryHandler(int tagId, int wireType, ulong value, BitStream bs);

        /// <summary>
        /// Reads entries until lengthBytes worth of the directory has been consumed.
        /// For WireLength entries, the handler may read up to "value" bytes of its
        /// own sub-section; afterward the stream is force-seeked to the declared end
        /// regardless of what the handler actually consumed - this is what makes an
        /// unrecognized section always safely skippable.
        /// </summary>
        public static void Read(BitStream bs, ulong lengthBytes, EntryHandler onEntry)
        {
            bs.AlignByte();
            long startBit = bs.BitPosition;
            long endByte = (startBit >> 3) + (long)lengthBytes;

            while (((bs.BitPosition + 7) >> 3) < endByte)
            {
                ulong tagWord = bs.ReadVarUInt();
                int tagId = (int)(tagWord >> 3);
                int wireType = (int)(tagWord & 7);

                if (wireType == WireValue)
                {
                    ulong value = bs.ReadVarUInt();
                    onEntry?.Invoke(tagId, wireType, value, bs);
                }
                else if (wireType == WireLength)
                {
                    ulong subLen = bs.ReadVarUInt();
                    long posBefore = bs.BitPosition;
                    onEntry?.Invoke(tagId, wireType, subLen, bs);
                    long targetByte = (posBefore >> 3) + (long)subLen;
                    bs.Seek(targetByte * 8);
                }
                else
                {
                    throw new Br4FormatException($"unsupported wire type {wireType} for tag {tagId}");
                }
            }
        }
    }
}
