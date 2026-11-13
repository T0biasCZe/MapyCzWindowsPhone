using System;
using System.Collections.Generic;

namespace Br4Decoder
{
    /// <summary>
    /// Port of Utils::CBitStream - see BR4-FORMAT-SPEC.md section 3.
    ///
    /// Bytes are loaded LSB-first into a growing bit buffer:
    ///     buffer |= nextByte &lt;&lt; bitsAvailable; bitsAvailable += 8
    /// GetBits(n) returns the low n bits of the buffer, then shifts right by n.
    /// This is classic LSB-first / "DEFLATE-style" bit packing.
    ///
    /// The real CBitStream::GetBits only ever handles up to 32 bits at once;
    /// GetBits64 is built from two GetBits calls split at 32 (confirmed by
    /// reading func9705's body - see spec section 3). Mirrored here exactly
    /// rather than using a wider accumulator, so the internal buffer never
    /// needs to hold more than ~39 bits and can't silently overflow.
    /// </summary>
    public sealed class BitStream
    {
        private readonly byte[] _data;
        private int _bytePos;
        private ulong _buf;
        private int _bitsBuffered;

        public BitStream(byte[] data)
        {
            // Not "data ?? throw ..." (C#7 throw-expression) - this file is compiled into
            // the WP8.1 Silverlight target via MapRender.Shared, which only supports C#6.
            if (data == null) throw new ArgumentNullException(nameof(data));
            _data = data;
        }

        private void Fill(int want)
        {
            while (_bitsBuffered < want)
            {
                if (_bytePos >= _data.Length)
                    throw new Br4FormatException(
                        $"ran out of data wanting {want} bits (have {_bitsBuffered}) at byte {_bytePos}/{_data.Length}");
                _buf |= (ulong)_data[_bytePos] << _bitsBuffered;
                _bytePos++;
                _bitsBuffered += 8;
            }
        }

        /// <summary>Read up to 32 bits. Matches the real CBitStream::GetBits(unsigned int).</summary>
        public uint GetBits(int n)
        {
            if (n == 0) return 0;
            if (n < 0 || n > 32) throw new ArgumentOutOfRangeException(nameof(n), "GetBits handles at most 32 bits - use GetBits64 for more");
            Fill(n);
            uint v = (uint)(_buf & ((1UL << n) - 1));
            _buf >>= n;
            _bitsBuffered -= n;
            return v;
        }

        /// <summary>Read up to 64 bits, built from two GetBits calls split at 32 (matches func9705).</summary>
        public ulong GetBits64(int n)
        {
            if (n <= 32) return GetBits(n);
            if (n > 64) throw new ArgumentOutOfRangeException(nameof(n), "GetBits64 handles at most 64 bits");
            ulong lo = GetBits(32);
            ulong hi = GetBits(n - 32);
            return lo | (hi << 32);
        }

        /// <summary>Current absolute position in the stream, in bits.</summary>
        public long BitPosition => (long)_bytePos * 8 - _bitsBuffered;

        /// <summary>Total size of the underlying buffer, in bits. The real CBitStream exposes
        /// the same thing (the GetSize call CLocalizedStringDecoder::Decode loops against -
        /// see LocalizedString.cs).</summary>
        public long BitLength => (long)_data.Length * 8;

        /// <summary>Discards bits until the stream is byte-aligned. Used at every section boundary.</summary>
        public void AlignByte()
        {
            int rem = (int)(BitPosition % 8);
            if (rem != 0) GetBits(8 - rem);
        }

        /// <summary>Absolute seek, in bits.</summary>
        public void Seek(long bitPos)
        {
            if (bitPos < 0) throw new ArgumentOutOfRangeException(nameof(bitPos));
            _bytePos = (int)(bitPos / 8);
            _buf = 0;
            _bitsBuffered = 0;
            int rem = (int)(bitPos % 8);
            if (rem != 0) GetBits(rem);
        }

        /// <summary>Standard LEB128-style unsigned varint, read 8 bits at a time via GetBits(8)
        /// so it works at any bit offset, not just byte-aligned ones (func9709).</summary>
        public ulong ReadVarUInt()
        {
            ulong result = 0;
            int shift = 0;
            while (true)
            {
                uint b = GetBits(8);
                result |= (ulong)(b & 0x7F) << shift;
                shift += 7;
                if ((b & 0x80) == 0) break;
                if (shift > 63) throw new Br4FormatException("ReadVarUInt: varint too long (corrupt stream?)");
            }
            return result;
        }

        /// <summary>Same raw accumulation as ReadVarUInt, then zigzag decode (func9710).</summary>
        public long ReadVarInt()
        {
            ulong raw = ReadVarUInt();
            return ((long)(raw >> 1)) ^ -((long)(raw & 1));
        }

        /// <summary>Raw byte copy of exactly n bytes, read bit-by-bit via GetBits(8) so it stays
        /// correct at any bit offset (mirrors ReadVarUInt's approach; whether the real
        /// CBitStream::Read has an aligned-fast-path was never confirmed - see spec 5.3).</summary>
        public byte[] ReadBytes(int n)
        {
            var buf = new byte[n];
            for (int i = 0; i < n; i++) buf[i] = (byte)GetBits(8);
            return buf;
        }

        // ---- Fibonacci coding (Zeckendorf representation) - see spec section 3 ----
        // CAVEAT: the real Fibonacci lookup table lives in a WASM passive data segment
        // populated at runtime (multithreaded/shared-memory build); it was never
        // independently extracted. This uses the textbook Fibonacci-coding sequence
        // (2,3,5,8,13,21,...) as a strong-but-unverified assumption. If any decoded
        // numeric value comes out implausible, re-derive this table first.
        private static readonly long[] Fib = BuildFibTable(90);

        private static long[] BuildFibTable(int n)
        {
            var f = new long[n];
            f[0] = 2; f[1] = 3;
            for (int i = 2; i < n; i++) f[i] = f[i - 1] + f[i - 2];
            return f;
        }

        /// <summary>Returns a value &gt;= 1. Minimal codeword "11" -&gt; 1.</summary>
        public long DecodeFibonacci()
        {
            long d = GetBits(1);
            int i = 0;
            uint prev = (uint)d;
            while (true)
            {
                uint bit = GetBits(1);
                if (bit != 0 && prev != 0) return d;
                if (bit != 0) d += Fib[i];
                prev = bit;
                i++;
                if (i >= Fib.Length) throw new Br4FormatException("DecodeFibonacci: codeword too long (corrupt stream or wrong Fibonacci table?)");
            }
        }

        /// <summary>Returns a value &gt;= 0 (DecodeFibonacci() - 1).</summary>
        public long DecodeFibonacciZeroable() => DecodeFibonacci() - 1;
    }
}
