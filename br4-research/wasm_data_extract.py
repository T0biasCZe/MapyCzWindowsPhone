r"""
Parse the WASM binary's Data section directly and dump the raw bytes of any
passive data segment by index. Written to extract the real Fibonacci-coding
table bytes (see BR4-FORMAT-SPEC.md section 3) - all 298 data segments in
release-sym-v1.13.11-lib-maps-mt.wasm are passive (multithreaded/shared-memory
build), populated at runtime via `memory.init` calls inside `wasm_init_memory`
(func330 in the .dcmp) rather than fixed active offsets, so this bypasses that
runtime step entirely and reads the segment bytes straight out of the file.

Usage:
    python wasm_data_extract.py                          # Fibonacci table (segment 257, offset 2420)
    python wasm_data_extract.py <segment_index> <offset>  # dump 40 int32 LE values from any segment

How segment_index was found for the Fibonacci table: `wasm_init_memory` has one
`MemoryInit(dest, 0, size)` call per passive segment, in segment-index order.
Grep the .dcmp for `MemoryInit\(\d+, 0, \d+\)`, and find the call whose
[dest, dest+size) range contains the target address (437380 for the Fibonacci
table, found by reading DecodeFibonacci's/DecodeFibonacciZeroAble's body -
funcs 9706/9707 - which hardcode that address as their table pointer).
"""
import struct
import sys

WASM_PATH = r"C:\Users\user\source\repos\HikeMapy\wasm decomp files\release-sym-v1.13.11-lib-maps-mt.wasm"

# Fibonacci table: MemoryInit call #257 (0-indexed) = MemoryInit(434960, 0, 3387),
# and 437380 - 434960 = 2420 is the byte offset within that segment.
DEFAULT_SEGMENT = 257
DEFAULT_OFFSET = 2420


def read_uleb128(data, pos):
    result = 0
    shift = 0
    while True:
        b = data[pos]
        pos += 1
        result |= (b & 0x7F) << shift
        if not (b & 0x80):
            break
        shift += 7
    return result, pos


def read_sleb128(data, pos):
    result = 0
    shift = 0
    while True:
        b = data[pos]
        pos += 1
        result |= (b & 0x7F) << shift
        shift += 7
        if not (b & 0x80):
            if shift < 32 and (b & 0x40):
                result |= -(1 << shift)
            break
    return result, pos


def parse_data_segments(wasm_path):
    data = open(wasm_path, "rb").read()
    assert data[:4] == b"\0asm", "bad magic"
    pos = 8  # skip magic + version

    data_section = None
    while pos < len(data):
        section_id, pos = read_uleb128(data, pos)
        section_size, pos = read_uleb128(data, pos)
        section_start = pos
        if section_id == 11:  # Data section
            data_section = (section_start, section_start + section_size)
            break
        pos = section_start + section_size
    assert data_section, "no data section found in this wasm file"

    pos = data_section[0]
    count, pos = read_uleb128(data, pos)

    segments = []
    for i in range(count):
        flags, pos = read_uleb128(data, pos)
        offset = None
        if flags in (0, 2):  # active (implicit or explicit memory index)
            if flags == 2:
                _memidx, pos = read_uleb128(data, pos)
            opcode = data[pos]
            pos += 1
            assert opcode == 0x41, f"unexpected offset opcode {opcode:#x} at segment {i}"
            offset, pos = read_sleb128(data, pos)
            end_op = data[pos]
            pos += 1
            assert end_op == 0x0B
        elif flags != 1:
            raise ValueError(f"unknown segment flags {flags} at segment {i}")
        size, pos = read_uleb128(data, pos)
        seg_bytes = data[pos:pos + size]
        pos += size
        segments.append((flags, offset, seg_bytes))

    return segments


def main():
    if len(sys.argv) >= 3:
        seg_idx = int(sys.argv[1])
        offset = int(sys.argv[2])
    else:
        seg_idx = DEFAULT_SEGMENT
        offset = DEFAULT_OFFSET

    segments = parse_data_segments(WASM_PATH)
    print(f"{len(segments)} data segments total, flags seen: {set(s[0] for s in segments)}")

    flags, seg_offset, seg_bytes = segments[seg_idx]
    print(f"segment {seg_idx}: flags={flags} offset={seg_offset} size={len(seg_bytes)}")

    print("raw bytes at offset:", seg_bytes[offset:offset + 40].hex())
    values = struct.unpack_from("<40i", seg_bytes, offset)
    print("as 40 int32 LE values:", list(values))


if __name__ == "__main__":
    main()
