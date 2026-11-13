"""
Reference decoder for mapy.com's "BarrelV4" (.br4) vector tile format.

Implements everything VERIFIED in BR4-FORMAT-SPEC.md sections 2-5.1:
  - outer per-file container framing (section 2)
  - Utils::CBitStream primitives: GetBits, ReadVarUInt, ReadVarInt, Fibonacci
    coding, AlignByte, Seek (section 3)
  - the generic tag-directory mechanism (readTagBasedStructure) (section 4.1)
  - CBarrelV4::LoadBarrelHead - the two header varints + tag directory (section 4)

NOT yet implemented (see BR4-FORMAT-SPEC.md section 10 for what's next):
  - CDataQTree (the actual geometry/spatial index) - section 6
  - per-declaration parsing inside LoadDeclarations (currently only the outer
    tag-2 section length is read, not the individual {name_hash, type} entries)
  - attribute VALUE decoding (section 5.2's table is documented but not wired up)

Run with no arguments to walk every *.br4 in ..\\testbr4files\\ (relative to this
file) and print the same table as BR4-FORMAT-SPEC.md section 7. Pass explicit
paths to target specific files instead.
"""

import struct
import os
import glob
import sys


class BitStream:
    """Port of Utils::CBitStream (verified against real files - see spec section 3).

    Bytes are loaded LSB-first into a growing integer buffer:
        buffer |= next_byte << bits_available; bits_available += 8
    get_bits(n) returns the low n bits of the buffer, then shifts right by n.
    => classic LSB-first bit packing (like DEFLATE), byte-at-a-time refill.
    """

    def __init__(self, data):
        self.data = data
        self.bytepos = 0
        self.buf = 0
        self.nbits = 0

    def _fill(self, want):
        while self.nbits < want:
            if self.bytepos >= len(self.data):
                raise EOFError("ran out of data wanting %d bits (have %d)" % (want, self.nbits))
            b = self.data[self.bytepos]
            self.bytepos += 1
            self.buf |= b << self.nbits
            self.nbits += 8

    def get_bits(self, n):
        if n == 0:
            return 0
        self._fill(n)
        v = self.buf & ((1 << n) - 1)
        self.buf >>= n
        self.nbits -= n
        return v

    def get_bits64(self, n):
        return self.get_bits(n)  # python ints are arbitrary precision, no need to split at 32

    def bit_position(self):
        return self.bytepos * 8 - self.nbits

    def align_byte(self):
        rem = self.bit_position() % 8
        if rem:
            self.get_bits(8 - rem)

    def seek(self, bitpos):
        self.bytepos = bitpos // 8
        self.buf = 0
        self.nbits = 0
        rem = bitpos % 8
        if rem:
            self.get_bits(rem)

    def read_var_uint(self):
        result = 0
        shift = 0
        while True:
            byte = self.get_bits(8)
            result |= (byte & 0x7F) << shift
            shift += 7
            if not (byte & 0x80):
                break
        return result

    def read_var_int(self):
        raw = self.read_var_uint()
        return (raw >> 1) ^ -(raw & 1)

    # Fibonacci coding table - CAVEAT: not independently verified against the real
    # WASM data (it lives in a runtime-initialized passive data segment we haven't
    # traced). This is the textbook Fibonacci-coding sequence. See spec section 3.
    _FIB = None

    @classmethod
    def _fib_table(cls, n=100):
        if cls._FIB is None:
            fibs = [2, 3]
            while len(fibs) < n:
                fibs.append(fibs[-1] + fibs[-2])
            cls._FIB = fibs
        return cls._FIB

    def decode_fibonacci(self):
        """Returns a value >= 1. Minimal codeword "11" -> 1."""
        fib = self._fib_table()
        d = self.get_bits(1)
        i = 0
        prev = d
        while True:
            bit = self.get_bits(1)
            if bit and prev:
                return d
            if bit:
                d += fib[i]
            prev = bit
            i += 1

    def decode_fibonacci_zeroable(self):
        """Returns a value >= 0."""
        return self.decode_fibonacci() - 1


WIRE_VALUE = 0
WIRE_LENGTH = 2


def read_tag_directory(bs, length_bytes, on_entry=None):
    """Port of DataLoader::Sources::BarrelV4::Internal::readTagBasedStructure.

    on_entry(tag_id, wire_type, value_or_length, bitstream) is called per entry.
    For wire_type == WIRE_LENGTH, on_entry may consume up to value_or_length bytes;
    we always force-seek to the declared end afterward, exactly like the real code
    (this is what makes unknown sections always safely skippable).
    """
    bs.align_byte()
    start_bitpos = bs.bit_position()
    end_bytepos = (start_bitpos >> 3) + length_bytes
    entries = []
    while (bs.bit_position() + 7) >> 3 < end_bytepos:
        tag_word = bs.read_var_uint()
        tag_id = tag_word >> 3
        wire_type = tag_word & 7
        if wire_type == WIRE_VALUE:
            value = bs.read_var_uint()
            entries.append((tag_id, wire_type, value, None))
            if on_entry:
                on_entry(tag_id, wire_type, value, bs)
        elif wire_type == WIRE_LENGTH:
            sub_len = bs.read_var_uint()
            pos_before = bs.bit_position()
            entries.append((tag_id, wire_type, sub_len, pos_before))
            if on_entry:
                on_entry(tag_id, wire_type, sub_len, bs)
            target_byte = (pos_before >> 3) + sub_len
            bs.seek(target_byte * 8)
        else:
            raise ValueError("unsupported wire_type %d for tag %d" % (wire_type, tag_id))
    return entries


def load_barrel_head(bs):
    """CBarrelV4::LoadBarrelHead - the two header varints + tag directory."""
    bs.seek(0)
    inner_version = bs.read_var_uint()
    body_length = bs.read_var_uint()
    entries = read_tag_directory(bs, body_length, None)
    return inner_version, body_length, entries


def split_outer_container(data):
    """The outer per-file framing - NOT part of CBitStream at all. version=2 ->
    two length-prefixed blocks (each an independent BarrelV4 payload); version=1
    -> one block. version=0 with exactly 4 bytes total is the observed "empty
    tile" sentinel (seen from poi/online/v7 at low zoom)."""
    if len(data) == 4 and data == b"\x00\x00\x00\x00":
        return 0, []
    version = struct.unpack_from('<I', data, 0)[0]
    if version == 2:
        len1, len2 = struct.unpack_from('<II', data, 4)
        block1 = data[12:12 + len1]
        block2 = data[12 + len1:12 + len1 + len2]
        return version, [block1, block2]
    elif version == 1:
        len1 = struct.unpack_from('<I', data, 4)[0]
        block1 = data[8:8 + len1]
        return version, [block1]
    else:
        raise ValueError("unknown outer container version %d" % version)


def describe_file(path):
    data = open(path, 'rb').read()
    name = os.path.basename(path)
    try:
        version, blocks = split_outer_container(data)
    except Exception as e:
        print("%s: outer container FAILED: %s" % (name, e))
        return
    if version == 0:
        print("%s -> 4 zero bytes, 'empty tile' sentinel" % name)
        return
    print("=== %s (outer v%d, %d block(s), total %d bytes) ===" % (name, version, len(blocks), len(data)))
    for bi, block in enumerate(blocks):
        bs = BitStream(block)
        try:
            inner_version, body_length, entries = load_barrel_head(bs)
            print("  block%d: len=%d innerVersion=%d bodyLength=%d entries=%d" % (
                bi, len(block), inner_version, body_length, len(entries)))
            for (tag_id, wire_type, val, extra) in entries:
                kind = 'VALUE' if wire_type == WIRE_VALUE else 'LEN'
                print("    tag=%-4d wire=%s value/len=%s" % (tag_id, kind, val))
        except Exception as e:
            print("  block%d: len=%d FAILED: %s" % (bi, len(block), e))


if __name__ == '__main__':
    paths = sys.argv[1:]
    if not paths:
        default_dir = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'testbr4files')
        paths = sorted(glob.glob(os.path.join(default_dir, '*.br4')))
    for path in paths:
        describe_file(path)


def debug_leaf(path):
    data = open(path, 'rb').read()
    version, blocks = split_outer_container(data)
    block = blocks[0]
    bs = BitStream(block)
    bs.seek(0)
    inner_version = bs.read_var_uint()
    body_length = bs.read_var_uint()
    barrel_body_end_bits = bs.bit_position() + body_length * 8
    print("barrelBodyEndBits", barrel_body_end_bits, "byte", barrel_body_end_bits // 8)

    tag8_val = [0]
    def on_barrel(tag_id, wire_type, val, bs2):
        if tag_id == 1 and wire_type == WIRE_LENGTH:
            def on_qtree(qtag, qwire, qval, bs3):
                if qtag == 8:
                    tag8_val[0] = qval
            read_tag_directory(bs2, val, on_qtree)
    read_tag_directory(bs, body_length, on_barrel)

    bulk_offset_bits = barrel_body_end_bits + tag8_val[0]
    print("bulkOffsetBits", bulk_offset_bits, "byte", bulk_offset_bits // 8)
    bs.seek(bulk_offset_bits)

    country_count = bs.read_var_uint()
    print("countryCount", country_count, "@byte", bs.bit_position() // 8)
    for _ in range(country_count):
        bs.get_bits(32)
    print("after countries @byte", bs.bit_position() // 8)

    count = bs.read_var_uint()
    print("blockMetaCount", count, "@byte", bs.bit_position() // 8)
    running = -1
    for i in range(min(count, 15)):
        delta = bs.read_var_uint()
        running += delta
        length = bs.read_var_uint()
        print(f"  meta[{i}] typeIndex={running} length={length}")


if __name__ == '__main__' and len(sys.argv) == 1:
    pass
