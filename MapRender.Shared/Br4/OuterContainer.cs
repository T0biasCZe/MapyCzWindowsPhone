using System;

namespace Br4Decoder
{
    public enum OuterKind
    {
        Empty,  // 4 zero bytes total - the "empty tile" sentinel
        V1,     // single block
        V2,     // two independent, complete BarrelV4 payloads back to back
    }

    /// <summary>
    /// Layer 1 of the format - NOT part of CBitStream at all, stripped before the
    /// bytes ever reach it. See BR4-FORMAT-SPEC.md section 2. All integers little-endian.
    /// </summary>
    public sealed class OuterContainer
    {
        public OuterKind Kind { get; private set; }
        public byte[][] Blocks { get; private set; }

        public static OuterContainer Split(byte[] data)
        {
            if (data.Length == 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 0)
                return new OuterContainer { Kind = OuterKind.Empty, Blocks = new byte[0][] };

            if (data.Length < 8)
                throw new Br4FormatException($"file too short ({data.Length} bytes) to contain an outer container header");

            uint version = BitConverter.ToUInt32(data, 0);
            if (version == 2)
            {
                if (data.Length < 12) throw new Br4FormatException("outer v2 header truncated");
                uint len1 = BitConverter.ToUInt32(data, 4);
                uint len2 = BitConverter.ToUInt32(data, 8);
                CheckLength(data, 12, len1, "block1");
                CheckLength(data, 12 + (int)len1, len2, "block2");
                var b1 = new byte[len1];
                var b2 = new byte[len2];
                Array.Copy(data, 12, b1, 0, (int)len1);
                Array.Copy(data, 12 + (int)len1, b2, 0, (int)len2);
                return new OuterContainer { Kind = OuterKind.V2, Blocks = new[] { b1, b2 } };
            }
            else if (version == 1)
            {
                uint len1 = BitConverter.ToUInt32(data, 4);
                CheckLength(data, 8, len1, "block1");
                var b1 = new byte[len1];
                Array.Copy(data, 8, b1, 0, (int)len1);
                return new OuterContainer { Kind = OuterKind.V1, Blocks = new[] { b1 } };
            }
            else
            {
                throw new Br4FormatException($"unknown outer container version {version}");
            }
        }

        private static void CheckLength(byte[] data, int offset, uint len, string name)
        {
            if (offset + (long)len > data.Length)
                throw new Br4FormatException($"outer container {name} length {len} at offset {offset} exceeds file length {data.Length}");
        }
    }
}
