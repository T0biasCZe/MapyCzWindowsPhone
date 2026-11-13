# mapy.com "BarrelV4" (`.br4`) vector tile format — reverse-engineering notes

Status as of 2026-08-24. This document is the durable record of everything established
about the format so far, so nothing is lost if a session compacts. It is written to be
picked back up cold — every claim below is either **VERIFIED** (checked against real
captured bytes or the actual decompiled code) or explicitly marked **HYPOTHESIS**/
**UNVERIFIED**.

Companion file: [`br4_decoder.py`](br4_decoder.py) — a working Python implementation of
everything in this document (outer container split, `CBitStream` primitives, tag
directory walker, attribute-schema reader). Tested against every file in
`..\testbr4files\`.

## 0. How we got here / source material

- The renderer is `https://mapy.com/wasm/release-sym-v1.13.11-lib-maps-mt.wasm` — an
  Emscripten-compiled, **multithreaded** (SharedArrayBuffer) C++ build. It is a
  "-sym" build: the WASM **name section is intact** (not stripped) and gives full
  demangled C++ signatures for essentially every function.
- It also carries an `external_debug_info` custom section pointing at
  `release-sym-v1.13.11-lib-maps-mt.wasm.debug.wasm` (split DWARF) — **checked, 404,
  not publicly served.** No full source-level debug info available; the name section
  is the best we get.
- Decompilation artifacts used (all in `..\wasm decomp files\`):
  - `release-sym-v1.13.11-lib-maps-mt-module_summary.txt` — `wasm-objdump -x` style
    dump. **Primary reference for function names/indices and the `elem[]` (indirect
    call table) mapping.** 78,796 lines.
  - `release-sym-v1.13.11-lib-maps-mt.dcmp` — wasm2c-derived pseudocode, one
    `function NAME(...) { ... } // funcNNNN` block per function. **Primary reference
    for actual function bodies** — far more readable than the raw `.wat`, and unlike
    Ghidra's export it resolves `invoke_*` trampoline targets to plain literal
    indices instead of synthetic `DAT_ram_*` addresses. 19MB / ~700k lines.
  - `ghidra\out.c` — Ghidra's decompilation. Compared directly against `.dcmp` for
    the same function (`DecodeBarrel`): not more useful as flat text (weaker callee
    name resolution, same fundamental offset-soup). Only likely to pay off if driven
    interactively (GUI xref-following), not used further here.
  - `.wat` (79MB) / `output_0.c` + `output.h` + `output-impl.h` (wasm2c C source,
    actually compilable) — available but not yet used. The wasm2c C is the fallback
    if static reading stalls: compile it, write a harness calling `DecodeBarrel`
    directly with real bytes, instrument with printf at the offset-access points.
  - `..\vectmap_mapycz_wasm_styles_17_108_stylesets_sets.xml` and
    `..\wasm_styles_17_108_map_map_tourist.xml` — the **style/rendering catalog**,
    downloaded separately (not part of the WASM). Not reverse-engineered at all —
    plain readable XML. This is what turns decoded geometry + `typeId` into pixels;
    see §11.
- **Crucial technique**: `invoke_iiii(N, ...)` / `invoke_vii(N, ...)` etc. calls in
  the `.dcmp` take an **indirect function TABLE index**, not a raw function index.
  Resolve via `grep "elem\[N\] "` in `module_summary.txt` — NOT `func[N]`. Getting
  this backwards (looking up `func[N]` directly) gives confidently-wrong, unrelated
  function names.

## 1. Naming

`.br4` = **BarrelV4**. Confirmed from the C++ namespace/class names:
`DataLoader::Sources::BarrelV4::CBarrelV4`, `MapControl::VectorDataLayer::BarrelV4::
CBarrelV4OnlineSource`. "Barrel" appears to be Seznam's internal name for this
container format generally (also saw `DataLoader::Decoder::CMercatorBarrelMath`).

Two known producing endpoints, both wrapped in the same outer container and inner
format (VERIFIED — same header/tag-directory structure parses cleanly for both):

- `https://vectmap.mapy.cz/wasm/tiles/{z}/{z}-{x}-{y}.br4` — main vector basemap
  (roads, buildings, water, etc.) — the "wasm/tiles" endpoint. **Correction: the
  first `{z}` in the path is NOT a zoom parameter** — verified via a 7-display-zoom
  HAR capture (§7.1) that it's a constant `17` regardless of what zoom is actually
  being viewed/requested. It's a schema/style version number — matches the `17` in
  the separately-downloaded `wasm_styles_17_108_map_map_tourist.xml`'s filename.
  The *real* zoom is only the one embedded in the filename (the second `{z}`).
- `https://vectmap.mapy.cz/poi/online/v7/{mapsetId}/{z}-{x}-{y}.br4?al=cs&nocache=0&sl=cs&zh={zh}&zl={zl}`
  — POI/label layer for a specific mapset (e.g. mapsetId=3 = "turistika"/hiking,
  matching the FRPC `/poiagg` `mapsetId` finding from the earlier `/poiagg`
  investigation — see `..\..\ParserTest\` for that unrelated-but-related work).

Entry point in the WASM: `MapControl::VectorDataLayer::BarrelV4::CBarrelV4OnlineSource::
DecodeBarrel(DataLoader::CDataId const&, unordered_set<unsigned int> const&,
basic_string<char> const&, char const*, unsigned long)` — `func5600`. Takes a raw
byte pointer + length (i.e. whatever the caller already stripped down to raw bytes —
the HTTP response body verbatim, based on matching our downloaded files).

## 2. Layer 1 — outer file container

**VERIFIED** against every sample file in `testbr4files\` (18 non-trivial files, all
parse cleanly; see §7 for the full table). This framing is NOT part of `CBitStream` —
it's stripped by `DecodeBarrel`'s caller before the bytes ever reach `CBitStream`
(confirmed: `DecodeBarrel`'s own params are already raw `char*`+`length`, i.e. this
splitting happens even earlier, outside anything we've traced).

All integers little-endian.

```
u32 outer_version

if outer_version == 1:
    u32 block1_len
    bytes block1[block1_len]           // = all remaining bytes; verified exactly

if outer_version == 2:
    u32 block1_len
    u32 block2_len
    bytes block1[block1_len]
    bytes block2[block2_len]           // block1_len + block2_len == all remaining bytes; verified exactly

else:
    // observed: version==0, file is exactly 4 zero bytes total, nothing else.
    // This is the "empty tile" sentinel — seen from the poi/online/v7 endpoint
    // at low zoom (z7) where the POI layer legitimately has nothing to say.
    // NOT yet seen for the wasm/tiles endpoint.
```

Both `block1` and `block2` (when present) are **independently valid, complete BarrelV4
payloads** — each has its own inner header + tag directory (VERIFIED — both parse
cleanly with sane tag-1/tag-2 structure in every v2 sample). This was a specific
correction during investigation: earlier assumption was "block1 = main data, block2 =
something secondary/opaque" — wrong, both are full peer barrels.

**HYPOTHESIS (unverified):** `outer_version` correlates with zoom, not endpoint —
z7 wasm/tiles samples are `v1` (single block), z12–z15 wasm/tiles samples are `v2`
(two blocks). If true, block2 is likely something zoom-dependent (label/overzoom data,
generalized-for-zoom-out geometry, etc.) rather than tied to a specific
endpoint. Not confirmed by tracing the caller (`CBarrelV4OnlineSource::Load`) yet —
that caller hasn't been read.

**Observation supporting "block2 is boilerplate/near-static":** across every z13 and
z15 wasm/tiles sample, block2's tag-directory sizes are *exactly* `tag=1 len=25,
tag=2 len=6` (z12 differs slightly: `21, 1`). A `tag=2` (attribute declarations)
section of exactly 6 bytes is precisely the minimum size for **one single** attribute
declaration (`1-byte VarUInt count=1` + `4-byte name hash` + `1-byte type selector`
= 6 bytes) — meaning block2's data layer has a fixed, minimal one-attribute schema,
consistent across tiles/zooms, unlike block1/main whose sizes scale with content
density. Strongly suggests block2 is a distinct, simpler, purpose-specific layer
(candidate guesses, unverified: administrative boundaries, a "zoom-out preview"
layer, a collision/label-priority layer — genuinely unknown, needs `CBarrelV4OnlineSource::
Load`/`CreateUrl` traced, or block2's actual quad-tree leaf content decoded, to
resolve).

## 3. Layer 2 — `Utils::CBitStream` primitives

**VERIFIED**: implemented and round-tripped against 18 real files with fully
consistent, sane results (see §7). Source: `.dcmp` lines ~530166–530688 (functions
`func9694`–`func9710`).

### Bit order

Bytes are loaded **LSB-first** into a growing integer buffer:
```
on refill: buffer |= next_byte << bits_available; bits_available += 8
```
`GetBits(n)` returns the **low `n` bits** of the buffer, then shifts the buffer right
by `n` and decrements `bits_available` by `n`. So: within the stream, bit 0 of byte 0
is consumed first, then bit 1, ... bit 7, then bit 0 of byte 1, etc. — i.e. classic
LSB-first / "DEFLATE-style" bit packing, byte-at-a-time refill order.

### Primitives (all confirmed by reading their `.dcmp` bodies directly)

- **`GetBits(n)`** (`func9703`, ≤32 bits) / **`GetBits64(n)`** (`func9705`, ≤64 bits,
  built from two `GetBits` calls split at 32) — the fundamental read. Refills via
  `LoadMoreData` (`func9704`) as needed, byte at a time, LSB-first as above.
- **`AlignByte()`** (`func9698`) — discards bits until the stream is byte-aligned.
  Used at section boundaries (e.g. start of every tag-directory).
- **`Seek(bitpos)`** / internal `SeekInternal` (`func9695`/`9697`) — absolute seek,
  used e.g. by the tag directory's "force skip to declared end" safety net.
- **`GetBitPosition()`** (`func9699`), **`GetSizeInBits()`** (`func9700`) — self-
  explanatory.
- **`Read(char* dst, unsigned int n)`** (`func9701`) / **`ReadBytes(n)`**
  (`func9702`) — raw byte copy (used directly by `DecodeString`, see §5).
- **`SkipBits(n)`** (`func9708`).
- **`ReadVarUInt()`** (`func9709`) — standard LEB128-style unsigned varint, but
  read **8 bits at a time via `GetBits(8)`** rather than assuming byte alignment on
  the underlying stream (i.e. it works correctly at any bit offset, not just
  byte-aligned ones):
  ```
  result = 0; shift = 0
  loop:
      byte = GetBits(8)
      result |= (byte & 0x7F) << shift
      shift += 7
      if not (byte & 0x80): break
  return result
  ```
- **`ReadVarInt()`** (`func9710`) — same raw accumulation as `ReadVarUInt`, then
  standard zigzag decode: `(raw >> 1) ^ -(raw & 1)`.
- **`DecodeFibonacci()`** (`func9706`) / **`DecodeFibonacciZeroAble()`** (`func9707`,
  `= DecodeFibonacci() - 1`) — **Fibonacci coding** (Zeckendorf representation),
  decoded bit-by-bit from the LSB-first stream:
  ```
  fib = [2, 3, 5, 8, 13, 21, ...]      // F(i) table — see caveat below
  d = get_bits(1)          // first bit, implicit weight 1 (= F(1))
  i = 0
  prev = d
  loop:
      bit = get_bits(1)
      if bit and prev: return d        // terminator: two consecutive 1-bits
      if bit: d += fib[i]
      prev = bit
      i += 1
  ```
  `DecodeFibonacci()` returns values ≥ 1 (minimal codeword `"11"` → 1).
  `DecodeFibonacciZeroAble()` allows 0 by subtracting 1 from the result.

  **VERIFIED (was a caveat/unverified assumption in earlier revisions of this
  document) — the table is exactly the textbook sequence, confirmed by reading
  the real bytes out of the WASM binary directly.** `wasm_init_memory` (`func330`)
  has 298 `MemoryInit(dest, 0, size)` calls, one per passive data segment, in
  segment-index order (all 298 segments are passive - multithreaded/shared-memory
  build, confirmed). Call #257 (0-indexed) is `MemoryInit(434960, 0, 3387)`,
  covering address `437380` at byte offset 2420 within that segment. Parsing the
  `.wasm` file's Data section directly (a small standalone script,
  [`wasm_data_extract.py`](wasm_data_extract.py) - reads the file's own binary
  Data section format, not the decompiled output) to extract passive segment
  #257's actual bytes and reading 32-bit little-endian integers from offset
  2420 gives:
  `2, 3, 5, 8, 13, 21, 34, 55, 89, 144, 233, 377, 610, 987, 1597, 2584, 4181,
  6765, 10946, 17711, 28657, ...` — **exactly the assumed textbook table, bit for
  bit.** This rules out the Fibonacci table as a source of any decode
  discrepancy; see the still-open desync bug tracked in §10 for what's actually
  wrong (confirmed NOT this).

## 4. Layer 3 — `CBarrelV4` top-level structure

**VERIFIED.** Constructed via `CBarrelV4::CBarrelV4(CBitStream&, shared_ptr<
ILanguageSelector> const&)` (`func9334`, resolved via `elem[3939]`) — takes a
language-priority list (ties to the FRPC `lang:[cs,sk,en]` field seen in the
`/poiagg` work; used later for the "localized string" attribute type, §5).

Constructor calls `LoadBarrelHead(CBitStream&)` (`func9335`, `elem[3940]`... wait,
correction: `elem[3941]` in the `DecodeBarrel` call chain resolves to the
`CCountryCode` vector ctor, NOT `LoadBarrelHead` — `LoadBarrelHead` is called
directly by name from inside the `CBarrelV4` constructor body, not through the
`invoke_*` indirection). `LoadBarrelHead`:

```
Seek(0)                                    // start of this block's bitstream
inner_version = ReadVarUInt()              // seen: always 1 so far
body_length   = ReadVarUInt()              // byte length of the tag directory that follows
read_tag_directory(body_length, dispatch)  // see §4.1 — the callback is a lambda,
                                            // func9345, confirmed by reading its body
```

`inner_version` was `1` in **every single sample file** — no variation observed yet.

### 4.1 Generic tag-directory mechanism

`DataLoader::Sources::BarrelV4::Internal::readTagBasedStructure(CBitStream&,
unsigned long long length, function<void(unsigned int, unsigned long long)> const&
callback)` — `func9474`. **VERIFIED** by reading the full body and by successfully
parsing all 18 real sample files with it.

This is a generic, reusable mechanism — also used elsewhere (`CDataQTree::LoadHead`
has its own lambda of the identical `void(unsigned int, unsigned long long)`
signature, i.e. the quad-tree's own head section is ALSO a tag directory, not yet
traced — see §6).

```
AlignByte()
start_bit = GetBitPosition()
end_byte  = (start_bit >> 3) + length
while (GetBitPosition() + 7) >> 3 < end_byte:
    tag_word  = ReadVarUInt()
    tag_id    = tag_word >> 3
    wire_type = tag_word & 7
    if wire_type == 0:                          // "VALUE" — inline scalar
        value = ReadVarUInt()
        callback(tag_id, value)
    elif wire_type == 2:                        // "LENGTH" — nested sub-block
        sub_len    = ReadVarUInt()
        pos_before = GetBitPosition()
        callback(tag_id, sub_len)                // callback may read up to sub_len bytes
        Seek((pos_before >> 3) + sub_len)         // force-skip to declared end regardless
                                                   // of what the callback actually consumed
                                                   // (logs an error if callback overran)
                                                   // CORRECTED: no "* 8" here - the real
                                                   // CBitStream::Seek(unsigned int) takes a
                                                   // BYTE offset, not bits (see the note right
                                                   // after this code block - an earlier revision
                                                   // of this document had this wrong).
    else:
        throw   // wire types 1,3,4,5,6,7 are not implemented by this mechanism
```

**CORRECTION (found while root-causing the desync bug, spec section 10): `Utils::CBitStream::Seek(unsigned int)` takes a BYTE offset, not a bit offset.** Verified by re-reading `readTagBasedStructure`'s (func9474) actual `Seek` call directly: `b = (t0 >> 3L) + b; ...; Utils_CBitStream_Seek(a, i32_wrap_i64(b))` - `b` here is computed purely in bytes (a byte position plus a byte-count `sub_len`), with no `*8` anywhere in the real code. An earlier revision of this document had an incorrect `*8` in the pseudocode above (now fixed) and in the `BulkDataOffset`/field48 discussion (§6.2/§6.6b - not fixed there, see below, because it turned out not to matter). **This does NOT change any of `Br4Decoder`'s actual behavior**: the C# port's own `BitStream.Seek(long bitPos)` intentionally takes bits (a deliberate implementation choice, not a mirror of the real ABI), and every call site in the C# code already converts its byte-valued positions to bits before calling it (e.g. `bs.Seek(runningByteOffset * 8)`) - so it was already numerically correct, just documented with the wrong justification. Re-verified end to end while chasing this: computed the real per-field units two different ways (`bytes` for the real WASM's own `q = GetBitPosition()>>3` in `ReadItemsFromLeafUncompressed`, vs `bits` for `Br4Tile.cs`'s `barrelBodyEndOffset`) and confirmed both conventions land on the identical final seek target for every case checked - they're just two different, individually self-consistent unit choices, not a functional bug.
This is structurally a protobuf-shaped tag scheme (`tag = (id<<3)|wireType`,
wire-type 0 = varint-ish value, wire-type 2 = length-delimited), but riding on a
bit-stream instead of byte-aligned bytes, and only two of the eight possible wire
types are implemented. The forced-seek-to-declared-end behavior means **a section
we don't understand can always be safely skipped once its tag/length is known** —
this significantly de-risks further work; we don't need 100% coverage to make
progress on any single section.

### 4.2 `LoadBarrelHead`'s tag dispatch (the actual callback, `func9345`)

**VERIFIED by reading the callback body directly** (`.dcmp` ~510597–510689),
dispatched via `br_table` on `(tag_id - 1)`:

| `tag_id` | wire type seen | handler | status |
|---|---|---|---|
| **1** | LEN | constructs `CDataQTree(CBitStream&, u64 own_len, u64 barrel_body_end, CAttributeDecoderV4&)` via `operator new(72)` + placement construction (`elem[6705]` → `func9418`) | **seen in every sample** |
| **2** | LEN | `CAttributeDecoderV4::LoadDeclarations(CBitStream&)` called directly (`func9306`) | **seen in every sample** |
| 3 | VALUE | constructs a `DataLoader::CCountryCode` from the tag's scalar value | never observed in samples |
| 4 | VALUE | stores the raw 64-bit value directly into a `CBarrelV4` field at offset 44 (purpose unknown — never observed) | never observed |
| 5 | LEN | `CBitStream::ReadBytes(...)` into a raw buffer stored on the `CBarrelV4` object (purpose unknown — a blob of some kind) | never observed |
| other | — | logs an app error (`Utils::Logging::CPlatformLogger::logAppError`) and is otherwise ignored | never observed |

Two important details for `CDataQTree`'s constructor call: it receives **two**
`unsigned long long` values — the tag's own declared sub-block length (`sub_len`
from §4.1) AND a second value read from a captured field that traces back to
`h + (k>>3)` computed at the very top of `LoadBarrelHead` (`h` = the `body_length`
varint, `k` = bit position right after reading both header varints) — i.e. this
second value is **the byte offset where the entire tag-directory ends** (= where the
"bulk" data after the small header/schema section begins). This strongly supports
the hypothesis that `CDataQTree` needs to know both "how big is my own head
section" and "where does the surrounding barrel's indexed/bulk region start", so it
can compute absolute byte offsets into the bulk region for its quad-tree leaves
(not yet confirmed by reading `CDataQTree`'s constructor body itself — next thing to
trace).

## 5. Layer 4 — `CAttributeDecoderV4` (fully cracked)

### 5.1 `LoadDeclarations(CBitStream&)` — `func9306` — **VERIFIED, full body read**

```
count = ReadVarUInt()
repeat count times:
    name_hash     = GetBits(32)     // FNV-1 hash (Utils::Hash::TFnv1Hash<unsigned int>) of the
                                     // attribute's ORIGINAL NAME STRING — the name itself is NOT
                                     // in the wire format, only this hash. Recovering names means
                                     // dictionary/brute-force matching candidate strings' FNV-1
                                     // hash against observed values (not yet done).
    type_selector = GetBits(8)      // 1..15 known, 0/16+ = "unknown" fallback (see table below)
    append {name_hash, decoder_for(type_selector)} to the schema list
```

Every `LoadDeclarations` call across our samples produced a plausible, small count
(schema sizes ranging from a handful up to what a ~190-byte tag-2 section implies —
consistent with maybe 10–30 attributes per tile's declared schema for the busiest
sample; the fixed 1-attribute block2 schema noted in §2 is the extreme minimal case).

### 5.2 Attribute type enum — `type_selector` values 1–15, `func9307`–`func9323`

**VERIFIED**: dispatch table read directly from `LoadDeclarations`'s `br_table`, and
cross-checked against the `elem[6674..6690]` table (17 consecutive entries,
`elem[6674]` → `func9307` `DecodeBoolAttribute` ... `elem[6690]` → `func9323`
`UnknownAttributeTypeDecoder` — exact 1:1 match, confirmed not just inferred from
proximity).

| `type_selector` | name | `func#` | decode |
|---|---|---|---|
| 1 | Bool | 9307 | 1 bit |
| 2 | UnsignedFibonacci | 9308 | `DecodeFibonacciZeroAble()` (stored value = `Fibonacci() - 1`) |
| 3 | SignedFibonacci | 9309 | 1 sign bit, then `Fibonacci()`; value = `bit ? -(fib) : fib-1` (see exact code below) |
| 4 | Int32 | 9310 | `GetBits(32)` as signed |
| 5 | UInt32 | 9311 | `GetBits(32)` |
| 6 | Int64 | 9312 | `GetBits64(64)` as signed |
| 7 | UInt64 | 9313 | `GetBits64(64)` |
| 8 | VariableUInt | 9314 | `ReadVarUInt()` |
| 9 | VariableInt | 9315 | `ReadVarInt()` (zigzag) |
| 10 | Float32 | 9316 | 32 raw bits, reinterpreted as IEEE-754 float |
| 11 | Float64 | 9317 | 64 raw bits, reinterpreted as IEEE-754 double |
| **12** | **String** | 9318 | see §5.3 — length-prefixed raw bytes |
| 13 | GeometryAngle360 | 9319 | **VERIFIED, see §12.2**: `ReadVarUInt() * 0.1` → degrees |
| 14 | PoiZoomMinMax | 9320 | **VERIFIED, see §12.2**: two raw bytes `{minZoom, maxZoom}` (real code then packs into a zoom-range bitmask) |
| 15 | Localized string | 9321 (`DecodeSelectedLocalizedString`) or 9322 (`DecodeLocalizedString`), chosen **at declaration-parse time** by a runtime flag on the `CAttributeDecoderV4` object (`f_bxr(a,12)` — presumably "was a specific language actually selected/available") | **`DecodeSelectedLocalizedString` VERIFIED, see §12.2**: identical wire shape to plain `String` (type 12). `DecodeLocalizedString` (func9322, the other variant) still not read. |
| 0 or ≥16 | Unknown | 9323 | fallback/error path |

`DecodeSignedFibonacci` exact logic (read directly, worth preserving precisely):
```
sign_bit = GetBits(1)
magnitude = DecodeFibonacci()          // NOTE: the *non*-zeroable variant here
value = sign_bit ? -magnitude : (magnitude - 1)
```
(Slightly asymmetric — negative values use the raw Fibonacci value as magnitude,
positive/zero values subtract 1. Transcribed exactly as seen; not yet sanity-checked
against a known real value.)

### 5.3 `DecodeString` — `func9318` — **VERIFIED, full body read**

```
len = ReadVarUInt()
allocate/reserve a buffer of `len` bytes (via std::string::append(len, placeholder) — elem[6629])
Read(buffer, len)                       // CBitStream::Read(char*, unsigned int) — elem[6691],
                                         // i.e. func9701 — raw byte copy from the current stream
                                         // position, `len` bytes, presumably UTF-8 text
construct CValue(string) — elem[6692] → func9794 CValue::CValue(string const&)
store into the CGeometryAttributes output map under this attribute's name-hash key
```

Whether `Read()` requires the stream to already be byte-aligned at this point, or
transparently reads unaligned bytes bit-by-bit (like `ReadVarUInt` does via
`GetBits(8)`), was **not checked** — `func9701`'s own body wasn't read yet. Given
every other primitive here works at arbitrary bit offsets, byte-level alignment is
not assumed to be required, but this should be confirmed before it matters (i.e.
before implementing `DecodeString` for real against a leaf record that isn't
byte-aligned when it starts).

### 5.4 `ReadAttributes(CBitStream&, CGeometryAttributes&) const` — `func9325`

**VERIFIED, full body read — see §12.1** for the complete algorithm. Short
version: reads a "has any attributes" bit, then how many of the declared
schema entries are actually present for this feature (sparse), then that many
delta-coded schema indices, decoding each value by its declared type (§5.2).
Called once per item, immediately after its geometry, from inside
`ReadDataBlock` (§6.6) — not a separate pass.

## 6. Layer 5 — `CDataQTree` (spatial index + bulk geometry) — **partially traced**

Rendering-priority note (from planning discussion): tile-local coordinates do NOT
need conversion to lat/lon if tiles are rendered independently and placed on a grid
using the existing z/x/y → Mercator tile-placement math already in `TileMapControl`.
Planned rendering architecture: render each tile's vector data to a cached raster
once (no text/POI markers baked in), rotate the *raster* cheaply at runtime via
affine transform for map-rotation support, and overlay text separately,
counter-rotated to stay upright. This means step 3 of "what's needed to render
something" only requires tile-local-coords → local raster-pixel scaring, not a full
inverse Mercator per vertex.

### 6.1 `CDataQTree::CDataQTree` ctor (`func9418`) — **VERIFIED, full body read**

Short — `LoadHead`'s logic is fully inlined into the constructor by the compiler as
just "zero out a few fields, then call `readTagBasedStructure(bitstream, length,
<lambda>)`" (§4.1 mechanism, `elem[6702]`). All the real logic lives in the lambda
(`func9443`, see §6.2) — there is no separate standalone `LoadHead` function body to
find; the class member function of that name got fully inlined.

### 6.2 `CDataQTree`'s own tag directory — `func9443` (the `LoadHead(...)::$_0` lambda) — **VERIFIED, full body read**

Dispatched via `br_table` on `(tag_id - 1)`, same mechanism as §4.2:

| `tag_id` | wire type | handler | status |
|---|---|---|---|
| 1 | VALUE | store raw u64 directly into `CDataQTree` field @ offset 0 | **RESOLVED — this is `fineZoom`**, see §6.8. Confirmed by cross-referencing against every sample file's filename-encoded zoom: it's always `requestedZoom + 10`, except three z16 samples which read `requestedZoom + 12` — i.e. **not a fixed formula, a genuine per-tile value that must be read from the file**, not computed. |
| 2 | VALUE | store raw u64 into field @ offset 4 | seen; still unresolved. Empirically **not** a simple function of `bitsPerCoord` alone (e.g. z16 samples with `bitsPerCoord=12` have `field4=1966080`, not a clean power of two) — candidate guesses: total item/vertex count budget, some other quad-tree sizing constant. Low priority (not needed for geometry decode). |
| 3 | LEN | `LoadBBoxes(CBitStream&)` — §6.3 | seen |
| 4 | LEN | `LoadItemTypeDefinitions(CBitStream&)` — §6.4 | seen |
| 5 | VALUE | store into field @ offset 40 | **RESOLVED — this is the tile's own `zoom`** (self-describing copy of the requested tile identity, stored inside the header). Verified exactly equal to the filename-encoded zoom on all 18 samples. |
| 6 | VALUE | store into field @ offset 32 | **RESOLVED — this is the tile's own `x`.** Verified exactly equal to the filename-encoded x on all 18 samples. |
| 7 | VALUE | store into field @ offset 36 | **RESOLVED — this is the tile's own `y`.** Verified exactly equal to the filename-encoded y on all 18 samples. |
| 8 | VALUE | store `(capturedBarrelBodyEndOffset + tag_value)` into field @ offset 48 | seen — **CONFIRMED (was HYPOTHESIS in an earlier revision): the absolute BIT offset (not byte - see §6.6b's correction) where the tree's bulk/leaf data region begins**, used directly as a `CBitStream::Seek` argument in `ReadItemsFromTree`. The captured value traces back to the "end of tag-directory" bit-position computed in `LoadBarrelHead` (§4.2) and passed down through the `CDataQTree` ctor's second `u64` parameter. `tag_value` itself was `0` in every sample checked so far (see §6.8's table), so this hasn't actually been exercised with a nonzero offset yet. |
| other | — | log app error | never observed |

**Two more `CDataQTree` fields exist that are NOT set via this tag dispatch table at
all** — discovered while tracing `ReadItemsFromLeaf` (§6.6b):
- **field @ offset 60** — a bool, "is this leaf's data Zstandard-compressed" (checked
  as `f_twr(a, 60) == 1`). Set somewhere else — **not yet traced where** (candidate:
  `CBarrelV4::LoadItems`, `func9338`, which constructs/configures the `CDataQTree`
  after `LoadBarrelHead` returns — not yet read).
- **field @ offset 64** — a pointer to a `std::string` used as a **Zstandard preset
  dictionary** when the above flag is set (loaded via `ZSTD_DCtx_loadDictionary`, see
  §6.6b). Same "not yet traced where it's populated" caveat.

### 6.3 `LoadBBoxes(CBitStream&)` — `func9424` — **VERIFIED, full body read**

Per-node axis-aligned bounding boxes, appended to a `vector<Utils::TBoundingBox>`
(16 bytes/entry: 4×i32). Plain `ReadVarUInt` (NOT Fibonacci) — notably different
choice from the delta/Fibonacci-heavy encoding used elsewhere, suggesting bbox
values are not expected to be small/skewed the way deltas are:

```
count = ReadVarUInt()
repeat count times:
    minX  = ReadVarUInt()
    minY  = ReadVarUInt()
    width  = ReadVarUInt()
    height = ReadVarUInt()
    maxX = minX + width
    maxY = minY + height
    append {minX, minY, maxX, maxY}
```

Coordinates are non-negative integers. **Units/scale not yet known** — could be
tile-local quantized units, or absolute global Mercator-pixel-at-some-zoom units;
needs either a field-purpose resolution from §6.2 or direct comparison against a
real geometry item's coordinates once those are decodable.

### 6.4 `LoadItemTypeDefinitions(CBitStream&)` — `func9425` — **VERIFIED, full body read**

A per-tile type catalog, **delta-coded ascending**, appended to
`vector<SItemTypeDescriptor>` (2 fields per entry):

```
count = DecodeFibonacci() - 1          // (equivalent to DecodeFibonacciZeroAble)
runningTypeId = 0
repeat count times:
    runningTypeId += DecodeFibonacci()      // ascending delta -> typeId
    secondField = DecodeFibonacciZeroAble() // purpose unknown — geometry-kind flag? attribute-schema index?
    append {typeId: runningTypeId, secondField}
```

**HYPOTHESIS:** individual features later reference a type by a small index into
*this* per-tile array rather than repeating the full `typeId`, to save bits — not
yet confirmed by reading the item-record decode itself. Note this per-tile `typeId`
is presumably NOT numerically the same namespace as the `/poiagg` FRPC endpoint's
`typeId` (e.g. 1415 for lakes) explored in the unrelated earlier `ParserTest` work —
plausibly a parallel/analogous concept, not confirmed to share numbering.

### 6.5 `ReadDataBlocksMeta(CBitStream&) const` — `func9432` — **VERIFIED, full body read**

The block directory — where each leaf's actual item data lives:

```
count = ReadVarUInt()
resize vector<SDataBlockMeta>(count)     // SDataBlockMeta = {length: u32, offset: u32}, 8 bytes/entry
runningOffset = -1
repeat count times:
    delta = ReadVarUInt()
    runningOffset += delta
    entry.offset = runningOffset          // ascending, delta-coded (VarUInt, not Fibonacci)
    entry.length = ReadVarUInt()          // NOT accumulated, read directly
```

(`elem[6740]` resolves to `func9709` = `ReadVarUInt`, confirmed — NOT the signed
variant, despite the wasm2c-inferred "returns i64/long" signature initially
suggesting otherwise; `long` here is just the natural return width for a >32-bit
unsigned varint, not a signedness signal.)

### 6.6 `ReadDataBlock` — **VERIFIED, full body read** — per-block record loop

`func9434`. Reads one block given its `SDataBlockMeta {length, offset}` (§6.5).
`offset` here is used as an **index into the `LoadItemTypeDefinitions` table
(§6.4)**, not a byte position — i.e. each data block corresponds to exactly one
declared item-type entry, and that entry's second field (previously "purpose
unknown") is a **geometry-kind selector**:

```
typeIndex = blockMeta.offset            // NOTE: reused as an index, not a byte offset
geomKind  = itemTypeDefs[typeIndex].secondField    // 0/1/2 -> Point/MultiPolygon/MultiLine (see below)
CGeometryDecoder decoder(tileMath)      // tileMath is constructed by the CALLER, once per matched
                                         // block, and passed in as ReadDataBlock's 2nd param - see
                                         // §6.6b for the resolved construction site and its args
end_byte = blockMeta.length + (GetBitPosition() >> 3)   // same "read until declared end" pattern as the tag directory
while (GetBitPosition()+7)>>3 < end_byte:
    AlignByte()                          // each ITEM is byte-aligned - confirmed
    switch geomKind:
        0: CGeometryDecoder::ReadPoint(bitstream)          -> elem[6743] = func9476
        1: CGeometryDecoder::ReadMultiPolygon(bitstream)    -> elem[6745] = func9481
        2: CGeometryDecoder::ReadMultiLine(bitstream)       -> elem[6744] = func9479
        else: throw
    // each produces a shared_ptr<CGeometryDescriptor>, appended to output (exact
    // append-target not yet traced - presumably back up into ReadItemsFromLeaf's
    // SVectorDataBucket& output param)
```

**CORRECTED** (was previously documented backwards as 0/1/2 = Point/MultiLine/MultiPolygon,
which was never actually read off the real `br_table` — it was inferred, and wrong). The
`br_table` in `func9434`'s decompiled body reads `br_table[B_p, B_n, B_o, ..B_m](l)`, i.e.
case0→B_p, case1→B_n, case2→B_o, default→B_m; `B_p` calls `elem[6743]` (`ReadPoint`), `B_n`
calls `elem[6745]` (`ReadMultiPolygon`), `B_o` calls `elem[6744]` (`ReadMultiLine`) — read
directly off the decompiled `.dcmp` source and cross-checked against the `elem[]` table in
the `.wat` file, not inferred from the style file. This was independently confirmed by the
practical result: fixing the C# dispatch to match this now decodes every block across the
full corpus (0 leaf-data failures, 144,736 features / 989 typeIds, up from 9,651 / 279), and
the newly-decoded `geomKind=2` (line) features cleanly match `linesymbolizer`/`markerssymbolizer`
entries in `map_tourist.xml` while `geomKind=1` (polygon) features cleanly match
`polygonsymbolizer`/`polygonpattern`/`buildingsymbolizer` entries — see §10 for the
cross-validation table.

(`elem[6741]` = `CGeometryDecoder::CGeometryDecoder(CTileMath)` - constructed once
per block, not once per item. `elem[6742]` = an `SItemTypeDescriptor` vector
out-of-range-throw helper, i.e. the "index" interpretation of `blockMeta.offset`
above is airtight - confirmed by the bounds-check code guarding this exact lookup.)

### 6.6b `ReadItems` / `ReadItemsFromTree` / `ReadItemsFromLeaf(Uncompressed)` — traversal + the real `CTileMath` call site — **VERIFIED, full bodies read**

This closes out the single highest-priority open question from the previous
revision of this document (§10 item 1). `func9419` / `func9420` / `func9421` /
`func9429`.

**`CDataQTree::ReadItems(CBitStream&, CTileId const& queryTile, vector<int> const&
itemTypeIndices, SVectorDataBucket& out, set<CCountryCode>& countries) const`**
(`func9419`) — the public entry point. Constructs a local `CTileId` copy of the
*requested/queried tile's own* `(x, y, zoom)`, checks a per-mapset-bit "is this
mapset enabled" flag, resolves `itemTypeIndices` from a wanted-type filter, then
calls `ReadItemsFromTree` (`elem[6719]`) with that `CTileId`.

**`ReadItemsFromTree(CBitStream&, CTileId const& tileId, vector<int> const&,
SVectorDataBucket&, set<CCountryCode>&) const`** (`func9420`) — recursive quad-tree
descent:
```
loop:
    Seek(current node's bit offset)
    if Contains(current node's own bbox, queried tileId):   // CTileId::Contains, §-below
        currentDepthZoom = read/derive from AlignByte()+GetBits(...) bookkeeping
                            (accumulated shift count across recursion levels)
        childOffsets = ReadChildrenOffsets(...)             // func9422, NOT yet read in detail
        if leaf (no children / matched exactly):
            ReadItemsFromLeaf(bitstream, childTileId, ORIGINAL_QUERY_ZOOM, itemTypeIndices, out, countries)
            break
        else:
            recurse into the matching child, incrementing depth
```
The important detail: the **`int` parameter threaded down into `ReadItemsFromLeaf`
is NOT a depth counter** — tracing the exact value passed (`c = f_bxr(c, 8)` right
before the call, where `c` at that point is still the original queried `CTileId&`)
shows it is **the *original requested tile's own `zoom` field*, unchanged, copied out
before `c` gets reused as scratch space**. It is threaded down unmodified through
every recursion level — i.e. it's a constant for the whole `ReadItems` call, not
something that varies with quad-tree depth.

**`ReadItemsFromLeaf(CBitStream&, CTileId const&, int requestedZoom, vector<int>
const& itemTypeIndices, SVectorDataBucket&, set<CCountryCode>&) const`** (`func9421`)
— **first surprise: leaf data can be Zstandard-compressed.** Checks `CDataQTree`
field @60 (bool, see §6.2); if set:
```
dctx = ZSTD_createDStream(); ZSTD_initDStream(dctx)
if field@64 (dictionary string) is non-empty:
    ZSTD_DCtx_loadDictionary(dctx, dict.data(), dict.size())   // preset dictionary!
loop:
    chunk = CBitStream::Read(bitstream, 8192-byte buffer)      // pull compressed bytes from the ORIGINAL stream
    out += ZSTD_decompressStream(dctx, outBuf(8192), chunk)    // accumulate decompressed bytes into a growing string
    until ZSTD_decompressStream signals "frame complete" (returns 0 remaining)
wrap the fully decompressed buffer in a std::stringstream, then a fresh CBitStream
call ReadItemsFromLeafUncompressed(this, freshBitstream, tileId, requestedZoom, itemTypeIndices, out, countries)
```
else (not compressed):
```
call ReadItemsFromLeafUncompressed(this, bitstream, tileId, requestedZoom, itemTypeIndices, out, countries)   // same bitstream, no copy
```
**None of the 18 real sample files exercised the compressed path** (field@60 was
always false in everything decoded so far) — this is a real, confirmed code path in
the WASM but has not been observed in practice yet. Where field@60/@64 actually get
set is not yet traced (see §6.2). A preset dictionary implies Seznam ships a
**shared, out-of-band Zstandard dictionary** (likely trained on common attribute
name-hashes / small integer patterns across many tiles) — if the compressed path
*is* hit for some tile/endpoint combination we haven't sampled, that dictionary would
need to be obtained too (not available from anything downloaded so far).

**`ReadItemsFromLeafUncompressed(CBitStream&, CTileId const&, int requestedZoom,
vector<int> const& itemTypeIndices, SVectorDataBucket&, set<CCountryCode>&) const`**
(`func9429`) — the actual leaf-record reader, and **the real `CTileMath`
construction site**:
```
countryCodeCount = ReadVarUInt()
repeat countryCodeCount times: GetBits(32) -> CCountryCode, insert into countries set
ReadDataBlocksMeta(bitstream)          // §6.5 - vector<SDataBlockMeta>
AlignByte()
leafOffsetBase = GetBitPosition() >> 3     // ReadVarInt-derived running base, exact use not fully traced
for each blockMeta whose typeIndex is in the wanted itemTypeIndices filter:
    tileMath = CTileMath(queriedTileId, /*coarseZoom=*/ requestedZoom, /*fineZoom=*/ dataQTree.field0)
    Seek(leafOffsetBase + blockMeta's running offset)
    ReadDataBlock(bitstream, tileMath, blockMeta)      // §6.6 - appends into a red-black-tree-keyed
                                                        // bucket structure, one entry per typeId, later
                                                        // merged into SVectorDataBucket's output map
```

**This resolves §10 item 1 completely and unambiguously:**
```
coarseZoom = requestedZoom     // the zoom of the tile you actually asked for (e.g. the Z in .../{z}/{z}-{x}-{y}.br4) —
                                // a constant for the whole file, NOT read from the wire, NOT dependent on quad-tree depth
fineZoom   = CDataQTree.field0 // read from the wire (tag 1 VALUE in CDataQTree's own head, §6.2) —
                                // varies per tile; empirically requestedZoom+10 in most samples, but
                                // requestedZoom+12 was observed for 3 different z16 samples - MUST be
                                // read per-file, never assumed/computed
bitsPerCoord = fineZoom - coarseZoom
scale = (40075016.685578 / 2^coarseZoom) / 2^bitsPerCoord   // meters per raw coordinate unit,
                                                              // Utils::CGeoMath::TileSizeInMercatorsAtZoom(coarseZoom) confirmed = 40075016.685578 / 2^zoom (func9734, full Web
                                                              // Mercator circumference in meters / 2^zoom - textbook, exact)
```
Empirical cross-check, all 18 real sample files (verified with a throwaway script
reading `CDataQTree` tag1 directly): every file's `field0` (fineZoom) and
`field40/field32/field36` (self-described zoom/x/y) matched the filename-encoded
`z-x-y` exactly, and `bitsPerCoord` came out as `10` for 15 of 18 files and `12` for
the 3 full-size z16 samples (the corresponding `_smallest` variant of one of those
z16 tiles was back to `10`) — i.e. precision genuinely varies per-tile, presumably
based on source data density, and the format is fine with mixed precision since
`bitsPerCoord` is always re-derived from the file itself, never hardcoded.

**Practical takeaway for a decoder:** there is exactly ONE `(coarseZoom, fineZoom)`
pair per requested tile (not per quad-tree node) — read `fineZoom` once from
`CDataQTree`'s tag-1 value, combine with the already-known requested zoom, and every
`ReadDataBlock` call for that tile uses the same `bitsPerCoord`/`scale`. The
`CTileId` shifting/bookkeeping seen during `ReadItemsFromTree`'s descent is purely
for **quad-tree navigation** (finding which node/leaf contains the queried tile) —
it does NOT feed into coordinate precision at all.

**Two things found and corrected while building the C# port (`../Br4Decoder/`) against this section - both were real bugs, now fixed and verified against ~730 real leaf blocks:**

1. **`BulkDataOffset` (field@48, tag8) is in BITS, not bytes.** It's used directly
   as a raw `CBitStream::Seek(unsigned int)` argument at the top of
   `ReadItemsFromTree` (`Seek(b, a.field48)`, confirmed by re-reading that exact
   call site) - Seek's own contract is bits everywhere else in this format, so
   `barrelBodyEndOffset` (the value tag8's stored value gets added to) must be
   computed as `bitPositionAfterHeaderVarints + bodyLength*8`, staying in bits
   throughout, not `bodyLength + bitPosition>>3` (mixed/byte units) as an earlier
   revision of this document implied. Dividing down to bytes and only
   multiplying back by 8 at the point of use happens to produce the same number
   when body_length lands on a byte boundary (true of every original 18-sample
   file, which is why this wasn't caught initially) but is wrong in general.
2. **A small per-node header precedes `ReadItemsFromLeaf`'s own body, and is NOT
   part of `ReadItemsFromLeaf` itself** - easy to miss since it's read by the
   *caller* (`ReadItemsFromTree`), immediately after `Contains()` passes and
   right after seeking to the node's own bit offset:
   ```
   isLeafFlag = GetBits(1)      // 0 -> this node has children, needs ReadChildrenOffsets (not implemented)
   depthValue = GetBits(5)      // used elsewhere for quad-tree depth/tileId-shift bookkeeping during descent
   AlignByte()
   if isLeafFlag: call ReadItemsFromLeaf(...) starting exactly here
   ```
   Skipping this (i.e. jumping straight from `BulkDataOffset` to reading the
   country-code count) silently misaligned every subsequent read by up to a
   full byte - country-code count, block-metas, and every data block all came
   out as plausible-looking-but-wrong numbers (confirmed: an independent,
   from-scratch Python re-implementation of the *old*, buggy sequence produced
   byte-for-byte the *same* wrong numbers as the C# port, which is what proved
   this was an algorithm-understanding gap and not a language-specific coding
   mistake). For every real sample examined so far `isLeafFlag` was always `1`
   (root node is a leaf) - the `else` branch (quad-tree child descent,
   `ReadChildrenOffsets`, func9422) is still not implemented.

### 6.7 `CGeometryDecoder` — geometry & coordinate decoding — **Point + MultiLine + MultiPolygon fully VERIFIED**

#### 6.7.1 `CGeometryDecoder::CGeometryDecoder(CTileMath const&)` — `func9475`

```
bitsPerCoord = tileMath.GetBitsPerCoord()   // see §6.8 - this is (fineZoom - coarseZoom)
extent       = 1 << bitsPerCoord            // the coordinate quantization range: valid raw coords are [0, extent]
```

#### 6.7.2 Shared coordinate primitive (inlined at every read site, not a separate function)

Reading one raw axis value, fixed-width with a one-bit "overflow to exactly `extent`"
escape hatch (this exact pattern repeats for every x and every y read anywhere in
the geometry decoders):

```
v = GetBits(bitsPerCoord)
if v == extent - 1:            // max representable value in bitsPerCoord bits
    if GetBits(1):
        v = extent             // bump up by one, using the extra bit as an escape
return v
```
This lets `bitsPerCoord` bits encode the *closed* range `[0, extent]` (extent+1
possible values) instead of just `[0, extent-1]`, at the cost of one extra bit only
for values that hit the top of the normal range - presumably so a coordinate can
land exactly on a tile edge/corner without needing a wider bit width for everyone.

#### 6.7.3 `ReadPoint(CBitStream&)` — `func9476` — **VERIFIED, full body read**

```
allocate CGeometryDescriptor (kind tag 0)
skip/read a leading GetBits(1) (purpose not fully resolved - a "compact form" flag? only one branch was traced, the "normal" path)
x = read_coord()   // §6.7.2
y = read_coord()
store {x, y} -> TransformCoord -> descriptor
```

#### 6.7.4 `ReadMultiLine(CBitStream&)` — `func9479` — **VERIFIED, full body read**

```
allocate CGeometryDescriptor (kind tag 1)
lineCount = ReadVarUInt()          // NOT Fibonacci here - plain VarUInt
repeat lineCount times:
    AlignByte()                     // each sub-line byte-aligned
    ReadLineString(decoder, bitstream) -> one line's TVector2<float> array
    append to descriptor
```

#### 6.7.5 `ReadLineString(CGeometryDecoder const&, CBitStream&, out vector<TVector2<float>>&)` — `func9480` — **VERIFIED, full body read**

The actual per-vertex coordinate stream. This is the single most important piece
for rendering roads/lines:

```
vertexCount = DecodeFibonacci()      // small numbers expected - Fibonacci coding
resize(output, vertexCount)
deltaMode = GetBits(1)               // per-LINE mode flag, chosen by the encoder

x, y = read_coord(), read_coord()    // first vertex: ALWAYS absolute, §6.7.2
output[0] = TransformCoord({x, y})

for i in 1..vertexCount-1:
    if deltaMode:
        # remaining vertices as SIGNED FIBONACCI DELTAS from the previous vertex
        signX = GetBits(1); magX = DecodeFibonacci()
        signY = GetBits(1); magY = DecodeFibonacci()
        x += signX ? -magX : (magX - 1)    # same asymmetric convention as DecodeSignedFibonacci (§5.2)
        y += signY ? -magY : (magY - 1)
    else:
        # remaining vertices as independent ABSOLUTE fixed-width coords
        x, y = read_coord(), read_coord()
    output[i] = TransformCoord({x, y})
```

#### 6.7.6 `ReadMultiPolygon(CBitStream&)` — `func9481` — **VERIFIED, full body read**

Structurally identical to `ReadMultiLine` — a plain `VarUInt` ring count, each ring
byte-aligned and read independently via a dedicated per-ring reader:

```
allocate CGeometryDescriptor (kind tag 2)
ringCount = ReadVarUInt()          // NOT Fibonacci here - plain VarUInt, same as ReadMultiLine
repeat ringCount times:
    AlignByte()                     // each ring byte-aligned
    ReadPolygonRing(decoder, bitstream) -> one ring's TVector2<float> array
    append to descriptor
```

#### 6.7.7 `ReadPolygonRing(CGeometryDecoder const&, CBitStream&, out vector<TVector2<float>>&)` — `func9482` — **VERIFIED, full body read**

Same vertex-stream shape as `ReadLineString` (deltaMode flag, first vertex always
absolute, same asymmetric signed-Fibonacci delta convention as §6.7.5) with two
confirmed differences:

```
vertexCount = DecodeFibonacci() - 1   // NOTE the -1, unlike ReadLineString's plain DecodeFibonacci()
if vertexCount == 0:
    # special case: NO further bits consumed. The ring is an implicit rectangle
    # covering the WHOLE tile extent - used for polygon features that simply
    # fill their entire tile (e.g. a forest/land-cover polygon with no partial
    # tile-edge boundary to encode).
    output = [ TransformCoord(0,0), TransformCoord(extent,0),
               TransformCoord(extent,extent), TransformCoord(0,extent) ]
    return output

resize(output, vertexCount)
deltaMode = GetBits(1)
x, y = read_coord(), read_coord()    // first vertex: ALWAYS absolute, §6.7.2
output[0] = TransformCoord({x, y})
for i in 1..vertexCount-1:
    # identical body to ReadLineString's loop - same deltaMode branch, same
    # asymmetric signed-Fibonacci-delta convention
    ...
    output[i] = TransformCoord({x, y})
```

Ring winding (CW exterior / CCW hole, or vice versa) was not independently
determined — the rasterizer should use even-odd fill so holes render correctly
regardless of which convention the encoder actually used.

**geomKind dispatch correction:** `ReadMultiLine` is geomKind **2**, not geomKind 1
as an earlier revision of this document assumed, and `ReadMultiPolygon` is geomKind
**1**, not geomKind 2. This was read directly off the real `br_table` in
`CDataQTree::ReadDataBlock` (§6.6), not inferred — see that section for the full
correction and the empirical corpus-wide confirmation (144,736 features / 989
typeIds decoded with zero leaf-data failures once the dispatch was fixed, up from
9,651 / 279 when geomKind=1 mis-dispatched to `ReadMultiLine` and geomKind=2 threw
"not implemented").

### 6.8 `CTileMath` — coordinate scale, confirms tile-local-only rendering is correct — **VERIFIED, full body read**

`func9471` (ctor), `func9472` (`TransformCoord`), `func9473` (`GetBitsPerCoord`):

```
CTileMath(dataQTree, coarseZoom, fineZoom):
    assert(coarseZoom < fineZoom)
    assert(dataQTree.field8 <= coarseZoom)     // one of the CDataQTree head's "unknown" fields (§6.2) - candidate: some kind of min/base zoom
    bitsPerCoord = fineZoom - coarseZoom
    scale = Utils::CGeoMath::TileSizeInMercatorsAtZoom(coarseZoom) / 2^bitsPerCoord   // meters per raw coordinate unit

TransformCoord({x, y}) -> {x * scale, y * scale}    // NO offset, pure scale
```

**This confirms the rendering-architecture assumption from the planning discussion
is exactly right**: `TransformCoord`'s output is tile-local Mercator-meters
relative to the tile's own origin, with zero absolute/global component. For
rendering, `rawCoord / 2^bitsPerCoord` is directly a `[0,1]` normalized local
fraction — no lat/lon or global Mercator math needed anywhere inside a tile; only
tile *placement* on the grid needs that (already solved elsewhere via the existing
z/x/y tile math).

**RESOLVED (was "not yet determined" in the previous revision):** the real call site
is in `ReadItemsFromLeafUncompressed` — `coarseZoom` = the requested tile's own zoom
(constant per file, not per-node), `fineZoom` = `CDataQTree.field0` (read from the
wire, varies per tile). Every leaf in a given tile uses the *same* `bitsPerCoord` —
it does NOT vary by quad-tree depth. Full derivation, empirical cross-check against
all 18 samples, and the exact formula: see §6.6b.

### 6.9 Not yet traced — remaining gaps for a full implementation

| method | func# | needed for |
|---|---|---|
| ~~`ReadMultiPolygon`~~ | 9481 | **RESOLVED, see §6.7.6/6.7.7** - fully traced (it's geomKind=1, not 2) and wired into `Br4Decoder`; corpus-wide 0 leaf-data failures |
| `ReadChildrenOffsets` | 9422 | recursive descent into child quadrants - only needed once a tile's data spans more than the root block (still not stressed by any real sample gathered so far, now ~1690 files) |
| ~~`CAttributeDecoderV4::ReadAttributes`~~ | 9325 | **RESOLVED, see §5.4/§12.1** - fully traced and wired into `Br4Decoder`, tested against real tiles |
| `SVectorDataBucket` / `CGeometryDescriptor` struct layout | — | exact output shape - inferred piecemeal above (kind tag + `TSharedArray<TVector2<float>>` of points) but not read from a struct definition directly |
| where `CDataQTree` fields @60 (zstd-compressed flag) / @64 (zstd dictionary) get set | likely `CBarrelV4::LoadItems`, 9338 | only matters if a compressed leaf is ever actually encountered - not seen in any of the 18 samples yet, see §6.6b |

`ReadItems`/`ReadItemsFromTree`/`ReadItemsFromLeaf(Uncompressed)` are now **fully
traced** — see §6.6b. That closes the previous #1 priority item (real
`coarseZoom`/`fineZoom`).

**For "just render lines from block0 of a simple single-block tile" specifically**,
everything needed is now traced and documented (§6.2, §6.5, §6.6, §6.6b, §6.7, §6.8).
What remains is purely implementation: wire up §6.5-§6.8's logic in
`br4_decoder.py` (currently only implements the outer container + header/tag
directory, not geometry) and test directly against real bytes.

## 7. Empirical data — every sample file, current parser output

Produced by `br4_decoder.py` (§9) against every file in `..\testbr4files\
` (2026-08-24). All parsed without error except the three 4-byte empty-tile files
noted in §2.

```
12-2255-1391.br4 (outer v2, 2 blocks, 25628 bytes total)
  block0: len=24438  innerVersion=1 bodyLength=258  tag1(LEN)=192  tag2(LEN)=61
  block1: len=1178   innerVersion=1 bodyLength=26   tag1(LEN)=21   tag2(LEN)=1
12-2255-1391_smaller.br4 (outer v1, 1 block, 1051 bytes total)
  block0: len=1043   innerVersion=1 bodyLength=50   tag1(LEN)=20   tag2(LEN)=26
13-4539-2813.br4 (outer v2, 2 blocks, 25453 bytes total)
  block0: len=9635   innerVersion=1 bodyLength=160  tag1(LEN)=95   tag2(LEN)=61
  block1: len=15806  innerVersion=1 bodyLength=35   tag1(LEN)=25   tag2(LEN)=6
13-4539-2813_smaller.br4 (outer v1, 1 block, 252 bytes total)
  block0: len=244    innerVersion=1 bodyLength=44   tag1(LEN)=19   tag2(LEN)=21
13-4539-2814.br4 (outer v2, 2 blocks, 27282 bytes total)
  block0: len=13553  innerVersion=1 bodyLength=106  tag1(LEN)=76   tag2(LEN)=26
  block1: len=13717  innerVersion=1 bodyLength=35   tag1(LEN)=25   tag2(LEN)=6
13-4539-2814_smaller.br4 (outer v1, 1 block, 158 bytes total)
  block0: len=150    innerVersion=1 bodyLength=44   tag1(LEN)=19   tag2(LEN)=21
13-4539-2815.br4 (outer v2, 2 blocks, 20063 bytes total)
  block0: len=4091   innerVersion=1 bodyLength=173  tag1(LEN)=78   tag2(LEN)=91
  block1: len=15960  innerVersion=1 bodyLength=35   tag1(LEN)=25   tag2(LEN)=6
13-4539-2815_smaller.br4 (outer v1, 1 block, 149 bytes total)
  block0: len=141    innerVersion=1 bodyLength=44   tag1(LEN)=19   tag2(LEN)=21
13-4540-2813.br4 (outer v2, 2 blocks, 26359 bytes total)
  block0: len=7921   innerVersion=1 bodyLength=153  tag1(LEN)=88   tag2(LEN)=61
  block1: len=18426  innerVersion=1 bodyLength=35   tag1(LEN)=25   tag2(LEN)=6
13-4540-2813_smaller.br4 (outer v1, 1 block, 302 bytes total)
  block0: len=294    innerVersion=1 bodyLength=44   tag1(LEN)=19   tag2(LEN)=21
13-4540-2814.br4 (outer v2, 2 blocks, 23734 bytes total)
  block0: len=7418   innerVersion=1 bodyLength=105  tag1(LEN)=65   tag2(LEN)=36
  block1: len=16304  innerVersion=1 bodyLength=35   tag1(LEN)=25   tag2(LEN)=6
13-4540-2814_smaller.br4 (outer v1, 1 block, 242 bytes total)
  block0: len=234    innerVersion=1 bodyLength=45   tag1(LEN)=20   tag2(LEN)=21
13-4540-2815.br4 (outer v2, 2 blocks, 26448 bytes total)
  block0: len=3913   innerVersion=1 bodyLength=146  tag1(LEN)=71   tag2(LEN)=71
  block1: len=22523  innerVersion=1 bodyLength=35   tag1(LEN)=25   tag2(LEN)=6
13-4540-2815_smaller.br4 (outer v1, 1 block, 131 bytes total)
  block0: len=123    innerVersion=1 bodyLength=44   tag1(LEN)=19   tag2(LEN)=21
15-18169-11259.br4 (outer v2, 2 blocks, 7686 bytes total)
  block0: len=1571   innerVersion=1 bodyLength=99   tag1(LEN)=54   tag2(LEN)=41
  block1: len=6103   innerVersion=1 bodyLength=35   tag1(LEN)=25   tag2(LEN)=6
15-18169-11259_smaller.br4 (outer v1, 1 block, 95 bytes total)
  block0: len=87     innerVersion=1 bodyLength=45   tag1(LEN)=20   tag2(LEN)=21
7-68-43.br4 (outer v1, 1 block, 151254 bytes total)
  block0: len=151246 innerVersion=1 bodyLength=100  tag1(LEN)=60   tag2(LEN)=36
7-68-43_smaller.br4  -> 4 zero bytes, "empty tile" sentinel (see §2)
7-68-44.br4 (outer v1, 1 block, 135317 bytes total)
  block0: len=135309 innerVersion=1 bodyLength=97   tag1(LEN)=57   tag2(LEN)=36
7-68-44_smaller.br4  -> 4 zero bytes, "empty tile" sentinel
7-72-44.br4 (outer v1, 1 block, 111636 bytes total)
  block0: len=111628 innerVersion=1 bodyLength=83   tag1(LEN)=48   tag2(LEN)=31
7-72-44_smaller.br4  -> 4 zero bytes, "empty tile" sentinel
```

Note the z7 (`7-*.br4`) main tiles are outer **v1** (single block) despite being from
the same `wasm/tiles` endpoint that produces v2 at z12–z15 — supports the
zoom-correlation hypothesis in §2, doesn't confirm the mechanism.

### 7.1 Larger real-world dataset — HAR capture, 7 display zooms, ~800+ files

Beyond the original 18 hand-picked sample files above, a much larger real dataset
was collected via Firefox's DevTools Network panel ("Save All As HAR") at 7
different display zooms while panning around one real area (Beskydy/Beskids, Czech
Republic): z3, z6, z7, z12, z15, z18, z19. Extracted with
[`har_extract.py`](har_extract.py) into `..\hajveslezsku\z*\har_extracted\`
(outside this folder — not committed alongside the spec, but the extraction script
is). Counts: 44/60/69/91/146/301/437 files respectively (~1150 total incl.
duplicates across endpoints).

This dataset is what verified the `dataGrid` finding in §11.3, and is a much
better source of geometry-decoding test fixtures than the original 18 — especially
useful for stress-testing `ReadChildrenOffsets`/multi-block tiles (still unread,
§6.9) since it has far more high-zoom, information-dense tiles than the original
set. Several more things confirmed/corrected by this capture beyond what was inferred
from reading `map_tourist.xml` alone:
- **CORRECTION (previous revision of this doc got this wrong): it's not that "no
  raster tiles exist below zoom 7" — only `terrain-v1`/hillshade has no source
  below zoom 7.** There is a SEPARATE always-on raster base layer
  (`background-common`/`background-base` from `map_tourist.xml` §11.1) present at
  *every* zoom including 2-6, served from a completely different URL family that
  the original HAR-extraction pattern list didn't catch on the first pass:
  `https://vectmap.mapy.cz/wasm/styles/{ver}/{setId}/map/{path}/{z}-{x}-{y}`
  (no zoom subfolder, no file extension in the URL itself — `{path}` matches a
  `<source path="...">` from a `<rasterLayer>`, e.g. `background-common-2x` at low
  zoom, `background-base` from zoom 7 up, matching the split point in the XML's
  own `<rasterLayer>` declarations, §11.1). `har_extract.py` now also captures
  this family (pattern added, infers `.png`/`.webp`/`.jpg` from the HAR's recorded
  MIME type since the URL itself has no extension).
  **This also explains the earlier-downloaded style file's own name**:
  `wasm_styles_17_108_map_map_tourist.xml` is literally this URL path
  (`wasm/styles/17/108/map/map_tourist.xml`) with slashes flattened to
  underscores by the browser's save dialog — i.e. `108` there is a `{setId}`,
  same slot as the `{setId}` in the raster tile URL above.
  **`terrain-v1`'s actual no-source-below-z7 / caps-at-z15 findings (still
  correct, unaffected by the above) stay as originally stated**, and match
  `hillshadeAndSlopeLayer`'s `<source>` list which starts at `zoom="7"` and tops
  out at `dataZoom="15"`.
- **`{setId}` is NOT stable — flagged as a new gotcha for a real client.** The z3
  and z6 captures used `setId=108`; z7 through z19 (captured minutes later in the
  same session) used `setId=72`. Since these were captured at different times,
  this could be per-session/build-rollout churn on mapy.cz's side rather than
  anything tied to zoom — **a real client must discover the current `{setId}` at
  runtime** (almost certainly from whatever bootstrap/config request the page
  itself makes on load — not yet identified) rather than hardcoding a value.
- **Unprompted bonus discovery while re-scanning with the new pattern**: an
  entire `wasm/styles/{ver}/{setId}/map/symbols/{name}-{hash}.png` directory of
  individual small PNG icons (peaks, swamps, bunkers, orchards, vineyards, bus
  stops, highway-exit markers, etc. — Czech names matching `map_tourist.xml`
  `<markerssymbolizer>`/`<shieldsymbolizer>` entries), plus at least one
  `wasm/styles/{ver}/{setId}/poi/{name}.png` (`kapka.png` = "droplet", seen once).
  These are almost certainly the actual per-feature icon assets the symbolizer
  catalog (§11.2) references, fetched on demand per visible feature type — a
  second, separate icon system from the FRPC `/poiagg` icon catalog explored
  earlier (`poiimg/icon/{id}`). Not investigated further yet — flagging for later.
- **Roads/lines genuinely stop being requested/rendered at display zoom ≤6** — the
  z3 and z6 captures' `wasm/tiles` data contains only water/border/label-scale
  features, matching the zoom 2-6 `<mapping>` blocks in `map_tourist.xml` which
  contain zero road-related `<m>` entries (§11.3) — this was a user observation on
  the real site, now corroborated both by reading the style file and by the
  captured wire data. (This part was correct in the previous revision.)

## 8. Function/symbol index quick-reference

For resuming without re-grepping from scratch. All from
`release-sym-v1.13.11-lib-maps-mt-module_summary.txt` / `.dcmp`.

| symbol | func# | elem/table# (if called indirectly) |
|---|---|---|
| `CBarrelV4OnlineSource::DecodeBarrel` | 5600 | — (called directly) |
| `CBarrelV4::~CBarrelV4` | 5611 | elem[3941] — NOTE: this elem slot is reused/reassigned per call site, don't trust globally, always re-resolve locally |
| `Utils::CMemorySreamBuf::CMemorySreamBuf(char const*, long)` | 9751 | elem[3937] (in `DecodeBarrel`'s call chain) |
| `Utils::CBitStream::CBitStream(istream&, uint)` | 9694 | elem[3938] |
| `CBarrelV4::CBarrelV4(CBitStream&, shared_ptr<ILanguageSelector> const&)` | 9334 | elem[3939] |
| `CBarrelV4::LoadItems(...)` | 9338 | elem[3940] |
| `CBarrelV4::LoadBarrelHead(CBitStream&)` | 9335 | elem[6701] |
| `Internal::readTagBasedStructure(CBitStream&, u64, function<...> const&)` | 9474 | elem[6702] |
| `LoadBarrelHead(...)::$_0::operator()` (the tag=1/2 dispatcher) | 9345 | elem[6712] |
| `CDataQTree::CDataQTree(...)` | 9418 | elem[6705] |
| `CAttributeDecoderV4::LoadDeclarations` | 9306 | — (called directly from func9345) |
| `CAttributeDecoderV4::DecodeBoolAttribute` .. `UnknownAttributeTypeDecoder` | 9307–9323 (contiguous) | elem[6674]–elem[6690] (contiguous, 1:1, confirmed) |
| `CAttributeDecoderV4::ReadAttributes` | 9325 | elem[6746] — one call site, inside `ReadDataBlock` |
| `CAttributeDecoderV4::DecodeGeometryAngle360` | 9319 | elem[6686] (part of the 6674-6690 contiguous range above, offset = func# - 9307) |
| `CAttributeDecoderV4::DecodePoiZoomMinMax` | 9320 | elem[6687] |
| `CAttributeDecoderV4::DecodeSelectedLocalizedString` | 9321 | elem[6688] |
| `CAttributeDecoderV4::DecodeLocalizedString` (other variant, not traced) | 9322 | elem[6689] |
| `CBitStream::Read(char*, uint)` | 9701 | elem[6691] |
| `CValue::CValue(string const&)` | 9794 | elem[6692] |
| `string::append(unsigned long, char)` | 12248 | elem[6629] |
| `CDataQTree::LoadHead` | fully inlined into ctor (9418); real logic is the lambda | elem[6702] (`readTagBasedStructure`, shared with §4.1) |
| `LoadHead(...)::$_0::operator()` (tag dispatcher, §6.2) | 9443 | elem[6753] |
| `CDataQTree::LoadBBoxes` | 9424 | called directly from func9443 |
| `CDataQTree::LoadItemTypeDefinitions` | 9425 | called directly from func9443 |
| `CDataQTree::ReadDataBlocksMeta` | 9432 | — |
| `vector<SDataBlockMeta>::__append` | 9433 | elem[6739] |
| `CDataQTree::ReadDataBlock` | 9434 | elem[6737] |
| `CDataQTree::ReadChildrenOffsets` | 9422 | elem[6725] (not yet read in detail) |
| `CDataQTree::ReadItems` | 9419 | — (public entry point, called directly) |
| `CDataQTree::ReadItemsFromTree` | 9420 | elem[6719], recurses into itself via elem[6724]→`ReadItemsFromLeaf` |
| `CDataQTree::ReadItemsFromLeaf` | 9421 | elem[6724] |
| `CDataQTree::ReadItemsFromLeafUncompressed` | 9429 | elem[6733] — **the real `CTileMath` construction site**, see §6.6b |
| `Internal::CTileId::CTileId(x,y,zoom)` | 9469 | — (fields: @0=x, @4=y, @8=zoom) |
| `Internal::CTileId::Contains` | 9470 | elem[6721] |
| `Internal::CTileMath::CTileMath(CTileId const&, int coarseZoom, int fineZoom)` | 9471 | elem[6736] |
| `CGeometryDecoder::CGeometryDecoder(CTileMath)` | 9475 | elem[6741] |
| `CGeometryDecoder::ReadPoint` | 9476 | elem[6743] |
| `CGeometryDecoder::ReadMultiLine` | 9479 | elem[6744] — geomKind **2** |
| `CGeometryDecoder::ReadLineString` | 9480 | elem[6777] |
| `CGeometryDecoder::ReadMultiPolygon` | 9481 | elem[6745] — geomKind **1** |
| `CGeometryDecoder::ReadPolygonRing` | 9482 | elem[6778] |
| `Utils::CGeoMath::TileSizeInMercatorsAtZoom(zoom)` | 9734 | — `= 40075016.685578 / 2^zoom` (full Web Mercator circumference in meters / 2^zoom) |
| `ZSTD_createDStream` / `ZSTD_initDStream` / `ZSTD_DCtx_loadDictionary` / `ZSTD_decompressStream` / `ZSTD_isError` / `ZSTD_getErrorName` | 9416/9417 (init/decompress)/9357/9358 (err) | elem[6727]/elem[6731]/elem[6730]/elem[6728]/elem[6729] — see §6.6b, path not yet observed in any real sample |

## 9. Reference implementation

Two reference implementations now exist:

- [`br4_decoder.py`](br4_decoder.py) — Python, implements §2-§5.1 only (outer
  container split, `CBitStream` primitives, tag-directory walker, `LoadBarrelHead`).
  Used mainly as an independent cross-check tool during development (e.g. it's
  what confirmed the leaf-header bug described in §6.6b was an algorithm gap and
  not a C#-specific mistake). Not being extended further - superseded by the C#
  port below for anything beyond header parsing.
- **`../Br4Decoder/`** (C#, .NET Framework 4.8, old-style non-SDK `.csproj` matching
  the rest of this repo) — the real, ongoing decoder. Implements everything through
  §6.8/6.6b: outer container, all `CBitStream` primitives, tag directories,
  `CAttributeDecoderV4` schema (not per-feature values yet), full `CDataQTree` head
  parsing, `ReadDataBlocksMeta`, `ReadDataBlock`, `CGeometryDecoder` (Point +
  MultiLine, not MultiPolygon), `CTileMath`, and the "root-only" leaf-reading path
  (§6.6b) - i.e. everything needed to decode Point/MultiLine geometry from a tile
  whose data fits entirely in the quad-tree root node, which is every real sample
  gathered so far. `Program.cs` is a console harness: run with no arguments to walk
  every `.br4` under `..\testbr4files\` and `..\hajveslezsku\`, or
  `Br4Decoder.exe debug <path> <zoom>` to trace one file's decode step by step.
  Chose C# directly (rather than finishing the Python port first) since the WP8.1
  target is C# anyway and the geometry-decode work hadn't been started in Python -
  no porting cost either way.

  **Verified against the full real-world corpus** (§7.1's HAR captures + the
  original 18 samples + the later `z18_v2` recapture, ~1550 `.br4` files total,
  most of them `wasm/tiles`): every block now parses its header/schema/leaf
  structure without a whole-block error; per the latest full-corpus run, 1117
  data blocks fully decoded (no item-level error at all) plus additional
  partial blocks (some items decoded, then one item hit the still-open bug -
  see below, and everything decoded before that point is kept), 9033+ features
  decoded across 259+ distinct typeIds (a strong signal on its own - real map
  data has hundreds of feature types; a wrong decode tends to collapse into a
  handful of typeIds or none at all, which is exactly what happened before the
  two bugs below were found and fixed). Exact numbers drift between runs as the
  sample corpus grows (more HAR captures added over the course of this
  investigation) - treat any specific count here as "as of the run that
  produced it," not a fixed target.

  **Two real bugs found and fixed while building this** (full detail in §6.6b):
  `BulkDataOffset` needing to stay in bits rather than being rounded through
  bytes, and a small per-node "is this a leaf" + depth header that precedes
  `ReadItemsFromLeaf`'s own body but isn't part of it.

  **One bug found but NOT yet fixed** - contained by defensive guards rather
  than silently producing garbage (see §10's top item): a nonzero minority of
  items - across both `MultiLine` geometry reads AND `ReadAttributes` reads
  (broader than first thought, see §12.4) - desync mid-read, producing an
  implausible vertex/line count, a coordinate wildly outside the tile's own
  range, or an out-of-range attribute schema index. `GeometryDecoder`/
  `DataBlockReader`/`AttributeValueDecoder` throw a clearly-labeled
  `Br4FormatException` when this happens. **Isolation is now genuinely
  per-item, not just per-block** (a real fix made partway through this
  investigation, not just a description that was already true - `ReadDataBlock`
  used to propagate a per-item exception straight out of the whole method,
  silently discarding every earlier item already decoded fine in that same
  block; it now returns a `DataBlockResult{Features, ItemError,
  FailedItemIndex}` so partial per-block progress always survives). Every
  other item in the same block (decoded before the failure) and every other
  block in the same file still
  decodes normally) rather than letting it silently run past its block's declared
  end and corrupt whatever comes next - but the root cause itself is still open.

  **Update: containment taken one step further.** A dedicated root-cause
  attempt (full detail in §10 item 1) came up empty despite exhaustively
  re-verifying the entire decode path involved, so the fix applied is
  containment, not a cure: `ReadDataBlock` now separates geometry from
  attributes per item - a failed attribute read no longer discards that item's
  (already-good) geometry, and `AttributeValueDecoder.ReadAttributes` throws a
  `PartialAttributesException` carrying whichever attributes on that same item
  decoded fine before the failing one, instead of discarding all of them.
  Measured effect on the same corpus: 9033 → 9651 features, 259 → 279 distinct
  typeIds (mostly line-typed features previously lost entirely).

  **Update: root cause found and fixed (Phase 0 of the renderer plan).** The
  "one bug found but NOT yet fixed" above was the geomKind dispatch bug from
  §6.6/§6.7 - not a separate mystery. Fixing the dispatch (0=Point,
  1=MultiPolygon, 2=MultiLine, previously implemented backward for 1/2) and
  implementing `ReadMultiPolygon`/`ReadPolygonRing` (§6.7.6/6.7.7) resolved it
  completely: **0 leaf-data failures across the full ~1690-file corpus**,
  144,736 features across 989 distinct typeIds (up from 9,651 / 279). See §10
  item 1 for the full resolution writeup and the confirmed repro-case re-run.
  The containment machinery described above (`DataBlockResult`,
  `PartialAttributesException`) stays in the code as defense-in-depth but is no
  longer masking anything on the corpus gathered so far.

Not yet implemented in either: attribute name-hash → real-name recovery (though
the 64-name style vocabulary + FNV-1 now makes the common ones directly
computable, see §12.5) and `ReadChildrenOffsets` (quad-tree child descent).
`ReadMultiPolygon`/`ReadPolygonRing` are now implemented and verified (§6.7.6/
6.7.7, §10 item 1/3) - corpus-wide 0 leaf-data failures, 144,736 features / 989
typeIds (up from 9,651 / 279).

## 10. Open questions / TODO, prioritized

**Resolved since the previous revision of this list:** `CDataQTree`'s head tags,
`LoadBBoxes`, `LoadItemTypeDefinitions`, `ReadDataBlocksMeta`, `ReadDataBlock`'s
dispatch, full `Point`/`MultiLine` geometry + coordinate decoding (§6.2-§6.8), AND
**the previous #1/#2 priorities**: the full `ReadItems`/`ReadItemsFromTree`/
`ReadItemsFromLeaf(Uncompressed)` traversal, the real `CTileMath` construction site,
and the exact `coarseZoom`/`fineZoom` values (§6.6b) — cross-checked empirically
against all 18 sample files. Also newly discovered (unprompted, while tracing the
above): leaf data can optionally be **Zstandard-compressed with a preset
dictionary** (§6.6b), and the entire **rendering/styling pipeline** has been mapped
from a separately-downloaded style file (§11) — this answers how geometry becomes
pixels (casing/fill technique, typeId→symbolizer lookup, per-zoom paint order).
**Since then**: `Br4Decoder` (C#, `../Br4Decoder/`) was built — implements §2-§6.8
and validated against ~730 real leaf blocks (§9/§7.1). Found and fixed two real
bugs (`BulkDataOffset` bit/byte units, a missing per-node leaf-header) but
surfaced one new one.

**Latest session: dedicated root-cause attempt on the desync bug, exhaustive but
inconclusive, followed by a pragmatic containment fix.** Re-verified, line by
line against the raw `.dcmp`, every piece of the decode path involved in the
concrete repro case below: `ReadLineString`/`ReadMultiLine`'s full bodies
(including hand-decoding the actual Fibonacci-coded bits by hand and getting
the same result as both the C# port and an independent from-scratch Python
re-implementation), `ReadDataBlock`'s per-item loop and boundary check, and
`ReadItemsFromLeafUncompressed`'s block-to-block `Seek` sequencing. All of it
checks out correct. That last check *did* surface one real, standalone finding
(`CBitStream::Seek` takes bytes, not bits - see the correction in §4.1) but
traced it through fully and confirmed it doesn't affect `Br4Decoder`'s actual
behavior (see that section for why). **The root cause is still not found.**
Given how much has now been independently cross-verified clean, further blind
searching had clearly hit diminishing returns, so at the user's direction the
fix for now is containment rather than root-cause: `DataBlockReader`/
`AttributeValueDecoder` were reworked so a failure no longer discards more than
the minimum unavoidable - geometry is kept even when that same item's
attribute read fails afterward (the desync, whatever it is, has never once
been observed corrupting geometry decoded earlier in the same item - only
things read strictly after it), and a mid-attribute-list failure keeps
whichever earlier attributes on that item already decoded fine. Concrete
effect measured on the same real corpus: features recovered rose from 9033 to
9651, and distinct typeIds from 259 to 279 (mostly line-typed features, e.g.
`typeId=10581` - literally this repro case's own type - now contributes 107
features where before it contributed 0). Reprioritized:

1. ~~Root cause still open~~ **RESOLVED.** The desync was the geomKind dispatch bug
   from §6.6/6.7 all along — not a separate, unknown bug. This exact repro item
   (`16-36056-22252.br4`, typeIndex=22, typeId=10581) is geomKind=**1**, which the
   real WASM dispatches to `ReadMultiPolygon`→`ReadPolygonRing` (§6.7.6/6.7.7) —
   but the C# port had geomKind=1 wired to `ReadMultiLine`/`ReadLineString`
   instead (the inverse of the corrected mapping), so this item was being decoded
   with the wrong algorithm entirely: no `vertexCount - 1` offset, no h==0
   whole-tile-rectangle special case, wrong bit consumption from the very first
   Fibonacci decode. That explains every symptom below at once — vertex deltas
   that each looked locally plausible (garbage in, still small numbers out),
   an item that overran its declared block length by a small, variable amount,
   and an attribute-index read landing on whatever garbage bits came next.
   **Re-run after fixing the dispatch** (`Br4Decoder.exe debugblock
   "...\16-36056-22252.br4" 16 22`): `block typeIndex=22 length=10 startByte=1793
   -> 1 features, endByte=1803` — endByte lands exactly on `startByte+length`,
   zero overshoot, no attribute failure. Confirmed corpus-wide too: 0
   leaf-data failures across all ~1690 files, 144,736 features / 989 typeIds (up
   from 9,651 / 279 under the containment fix alone). The `DataBlockResult`/
   `PartialAttributesException` containment machinery (§9) stays in place as
   defense-in-depth — it's harmless now that the actual bug is fixed, and still
   useful if some other, genuinely new desync ever turns up — but it is no
   longer covering for anything on the corpus gathered so far.

   <details><summary>Historical investigation notes (pre-resolution), preserved
   for context - the geomKind/typeId labels below reflect the OLD, WRONG
   mapping and should be read as "geomKind labeled 1 here, decoded with the
   wrong function" rather than corrected terminology</summary>

   The bug was originally thought to be MultiLine-geometry-specific, then
   confirmed to also hit `ReadAttributes`, producing implausible
   `presentCount`/schema-index values (e.g. `presentCount=1631` against 5
   declared attributes). An earlier revision of this document also (wrongly)
   cited "mangled text" as evidence the bug corrupted `String` values - that was
   independently disproven (a console/codepage rendering artifact, not a data
   problem; see §12.4) before the real cause was found. Ruled out along the way:
   the Fibonacci table (verified byte-for-byte against real WASM memory, §3) and
   the `DecodeFibonacci`/delta-vertex algorithm structure (matches the C# port
   exactly - correctly so, since that part of the code was never wrong, only
   which function got called for this geomKind).

   Concrete repro case used throughout: `hajveslezsku\z18_v2\har_extracted\wasm\
   tiles\17\16-36056-22252.br4`, requestedZoom=16, typeIndex=22 (typeId=10581,
   labeled `geomKind=1 (MultiLine)` under the old wrong mapping - it is actually
   geomKind=1/**MultiPolygon**), declared block length=10 bytes. Captured trace
   under the old buggy dispatch (decoding this MultiPolygon item as if it were a
   MultiLine):
   ```
   itemType[22] typeId=10581 geomKind=1 (MultiLine)        <- WRONG LABEL, see above
   block typeIndex=22 length=10 startByte=1793   <- declared end = byte 1803

   vertexCount=5              @bit=14352 .. 14357   (Fibonacci, 5 bits - WRONG: should be DecodeFibonacci()-1 via ReadPolygonRing)
   deltaMode=True             @bit=14358
   vertex[0] absolute x=3483 y=9                  @bit=14358 .. 14382
   vertex[1] delta signX=F magX=3  signY=T magY=9  -> x=3485 y=0    @bit=14382 .. 14394
   vertex[2] delta signX=F magX=76 signY=F magY=1  -> x=3560 y=0    @bit=14394 .. 14408
   vertex[3] delta signX=T magX=6  signY=F magY=26 -> x=3554 y=25   @bit=14408 .. 14423
   vertex[4] delta signX=F magX=467 signY=T magY=1 -> x=4020 y=24   @bit=14423 .. 14441
   [item 0] geom end / attrs start @bit=14441 byte=1805   <- ALREADY 2 bytes past declared end (1803)
   presentCount=1631          @bit=14448 .. 14464   <- implausible (only 5 attrs declared for this type)
   [0] delta=9 -> index=8     @bit=14464 .. 14472
   FAILED: attribute schema index 8 out of range (have 5 declared)
   ```
   Other real occurrences of the same failure class collected during the
   investigation, for context on how varied the wrongness got when the wrong
   reader consumed the wrong number of bits: `schema index 8 (have 5)`,
   `schema index 1512342 (have 3)`, `schema index 691418 (have 3)`,
   `schema index 5050 (have 3)`, `schema index 76 (have 2)`,
   `schema index 4413526127289245646 (have 4)`.
   </details>
2. ~~Cross-validate `.br4` `typeId` against `map_tourist.xml`'s `<m type="...">`
   numbering~~ **RESOLVED — confirmed, they share a namespace.** Diffed
   `Br4Decoder`'s `typeids_seen.txt` against every `type="..."` value used in
   `map_tourist.xml`'s `<m>` entries, and cross-checked the semantics too, not
   just the numbers - each match's real symbolizer name lines up exactly with
   what was independently already learned about that typeId from decoding real
   attribute strings:
   | typeId | symbolizer name | matches independently-decoded evidence |
   |---|---|---|
   | 3582 / 9128 | `cisla-domu-*` ("house numbers") | the point features carrying strings like `"58"`, `"6"`, `"72"` (§12.3) |
   | 1 | `hiking-route-ikony` | by far the most common typeId (664×) - hiking waypoint icons, fits a hiking-focused style set |
   | 5598 / 9992 | `nazvy-sidel-low-zoom` ("settlement names") | the exact foreign city names decoded earlier (`Cottbus - Chóśebuz`, `Jena`, `Magdeburg`, ...) |
   | 1153 | `nazvy-statu` ("country names") | matches |
   | 4665 | `nazvy-ulic` ("street names") | `"Cukrovarská"`/`"U Hřiště"` - confirmed post-Phase-0, see §12.3 |
   | 1913 | (mountain-range/highland-name text symbolizer) | `"Krušné hory"`/`"Český les"`/`"Šumava"`/... - confirmed post-Phase-0, see §12.3 |

   **First checked at 279 typeIds/94.3% match, before the geomKind dispatch fix
   (§6.6/§10 item 1); re-checked after, at the grown corpus: 989 typeIds, 882
   matched directly (89.2%)** - the percentage moved because the corpus grew
   ~3.5x (many newly-decoded line/polygon typeIds), not because the namespace
   match got weaker; the unmatched typeIds are still a small, low-frequency tail.
   The 107 unmatched typeIds skew toward very low-frequency ones — almost
   certainly belong to the separate POI-mapset type catalog (`poi_multiset.xml`,
   used by the `poi/online/v7` endpoint, a different namespace never
   cross-checked) rather than evidence against the match. **Formerly logged as a
   wrinkle, now explained**: typeId `10581` (the
   repro case from §10 item 1) maps to `building_budovy-stin`/`polygon_budovy-
   normal` - which looked like a contradiction back when this typeId was
   (wrongly) decoded as `MultiLine`, since that's a building fill, not a road.
   With the geomKind dispatch fix (§6.6/6.7), `10581` correctly decodes as
   `MultiPolygon` instead, and the mismatch disappears - it was never really a
   wrinkle in the typeId/symbolizer namespace match, just a symptom of the same
   dispatch bug that §10 item 1 was investigating.

   **Practical unlock**: the styling pipeline (§11.5) can now be built with
   confidence - parse `map_tourist.xml` (plain `XDocument`/LINQ-to-XML is
   sufficient, no custom parser needed, matching a scope decision already made:
   this belongs in the renderer project, not `Br4Decoder`, since geometry
   decoding has no reason to know about colors/symbolizers) into the two lookup
   dictionaries described there, and every real decoded typeId will very likely
   resolve to a real, semantically-correct symbolizer.
3. ~~`ReadMultiPolygon`~~ **RESOLVED, see §6.7.6/6.7.7 and item 1 above.** Needed
   for buildings/water/fill areas, AND (confirmed empirically, see the label-
   investigation notes in §12) for area-anchored text labels: region/mountain-
   range names (`Krkonoše` etc.) were traced to a byte offset landing exactly
   inside a geomKind=**1** (Polygon, under the corrected mapping - this item
   previously said "geomKind=2" under the old wrong labeling) block in a real
   sample - not needed for roads/points/simple point labels, but blocks region,
   park, and possibly other area-based labels.
4. **`CBitStream::Read` alignment behavior** — does `DecodeString` require prior
   byte alignment? (`func9701` body unread; low priority.) Strings themselves
   were independently confirmed to decode correctly byte-for-byte (§12.4) even
   during the now-resolved desync bug, so this is genuinely low priority, not
   "somewhat more relevant" as a previous revision of this item claimed.
5. ~~Attribute name-hash dictionary~~ **PARTIALLY RESOLVED, see §12.5.** The
   style file itself supplies the dictionary: every `[name]`/`[text1]`/`[addr]`/
   etc. expression that appears in a `<textsymbolizer>`/`<shieldsymbolizer>`
   body is a candidate attribute name, and there are only 64 distinct ones in
   the whole file. Hashing them with **FNV-1 32-bit** (not FNV-1a) reproduces
   real observed hashes exactly - `addr`→3740121000 (house numbers),
   `text2`→540730906 (`"skatepark"` etc.) confirmed so far. Still open: the
   handful of real hashes seen in decoded output that DON'T match any of the 64
   style names (e.g. `3428364117`/`2751442409` for Czech/foreign place names,
   `1651971894`/`3764471139` for street/area names, `4074777390` for the `"E
   441"` road-number string) - these belong to attributes the style file itself
   never references by name (probably consumed by other client logic, not the
   symbolizer catalog), so still need brute-forcing against a wider vocabulary.
6. **Block2's purpose** (§2) — trace `CBarrelV4OnlineSource::Load`/`CreateUrl`, or
   decode block2's own quad-tree content once traversal works, and compare feature
   types/attributes against block1's.
7. **`SVectorDataBucket` / `CGeometryDescriptor` / `CGeometryAttributes` struct
   layout** — pieced together indirectly above; would benefit from being pinned
   down directly once items are actually being read end-to-end.
8. **Where `CDataQTree` fields @60/@64 (zstd-compressed flag / dictionary) get
    set** (§6.2, §6.6b) — likely `CBarrelV4::LoadItems` (`func9338`, not yet read).
    Only matters once a compressed leaf is actually encountered; none of the 18
    samples hit this path.
9. **Unchecked fallback capture**: while chasing real road-name examples
    (`Antonína Vaška`, `Družstevní`, `Slezského odboje` - visible in the real
    app, not yet found in any decoded sample), the user saved a second HAR
    alongside `z18_v2`'s main capture -
    `hajveslezsku\z18_v2\mapy.com_Archive [...]_everything_but_vectmap.har` -
    specifically as a fallback in case road names come from some other domain
    than `vectmap.mapy.cz`. **Not yet extracted or searched.** Low priority
    relative to item 1 - current best guess is the road names genuinely are in
    the vectmap `.br4` data already gathered, just not reachable yet because of
    the desync bug (item 1), not because they live somewhere else - but this is
    the concrete fallback check if item 1 gets fixed and road names *still*
    don't show up.

## 11. Rendering / styling pipeline — how decoded geometry becomes pixels

Source: two plain-XML files the user downloaded directly (not reverse-engineered —
readable as-is), registered in §0:
- `vectmap_mapycz_wasm_styles_17_108_stylesets_sets.xml` (180 lines) — top-level
  catalog of named style **sets** (`tourist`, `base`, `winter`, `ophoto`, `traffic`,
  ...), each pointing at one `map` XML file (the actual style sheet) and one `poi`
  XML file (`poi_multiset.xml`, already known from the earlier `/poiagg` work — this
  confirms the FRPC POI layer and the BR4 vector-tile layer share the same style
  catalog / same "sets" concept, `poiSets` attribute ties directly to the FRPC
  `mapsetId`). `id="tourist"` → `map_tourist.xml`, matching mapy.com's turistická
  map (what the app targets).
- `wasm_styles_17_108_map_map_tourist.xml` (34,902 lines) — the actual style sheet
  for the `tourist` set. This is the file that answers "how does rendering work" in
  full.

### 11.1 Top-level structure

```xml
<map version="2" minZoom="2" maxZoom="19" name="tourist">
  <colorModTables>...</colorModTables>   <!-- night-mode / desaturate color transforms -->
  <source format="br4" url="https://vectmap.mapy.cz/wasm/tiles/17/"/>
  <background color="#f1f0e5"/>
  <rasterLayer name="...">...</rasterLayer>       <!-- several: background-common, background-base,
                                                        panoLayer, katastr, hillshadeAndSlopeLayer, overlay -->
  <rasterDataProcessors>...</rasterDataProcessors> <!-- per-zoom hillshade/slope tuning, see §11.4 -->
  <fontsets>...</fontsets>
  <symbolizers> ... </symbolizers>        <!-- §11.2 - the full catalog of draw styles -->
  <mappings> ... </mappings>              <!-- §11.3 - typeId -> symbolizerName, per zoom -->
</map>
```

### 11.2 `<symbolizers>` — the style catalog (VERIFIED, read directly, self-explanatory XML)

A flat list of ~thousands of pre-baked draw-style entries, each with a unique
`symbolizerName` and NOTHING ELSE that references geometry or feature types — pure
paint parameters. Element names match the standard Mapnik/CartoCSS vocabulary:
`linesymbolizer`, `polygonsymbolizer`, `polygonpatternsymbolizer`, `textsymbolizer`,
`shieldsymbolizer` (text + icon/background plate), `markerssymbolizer`,
`circlesymbolizer`, `buildingsymbolizer`.

Example (road casing+fill pair, "1tridy" = Czech "1st class road"):
```xml
<linesymbolizer stroke="#db9c3d" stroke-linecap="round" stroke-linejoin="round"
                 stroke-opacity="1" stroke-width="10.2"
                 symbolizerName="line_1tridy-casing_1tridy-casing_012aa3fbd0eb930b" />
<linesymbolizer stroke="#ffcc78" stroke-linecap="round" stroke-linejoin="round"
                 stroke-opacity="1" stroke-width="39.0"
                 symbolizerName="line_1tridy-fill_1tridy-fill_088c73a4d66fec94" />
```

**This directly answers the user's rendering question: roads are a SINGLE LineString
geometry (exactly what §6.7.4/§6.7.5 decode), drawn TWICE by the renderer** — once
with a wider, darker "casing" `linesymbolizer` (drawn first, `#db9c3d`), once with a
narrower, brighter "fill" `linesymbolizer` on top (`#ffcc78`) — the classic
Mapnik/Mapbox-GL "casing" technique for the bordered-road look. **There is no
separate "both sides of the road" geometry** — it's one line, painted twice with
different stroke widths/colors, in that order. Confirmed by inspecting many more
`*-casing_*`/`*-fill_*` symbolizer pairs beyond this one example — the pattern is
consistent throughout the file (also seen for footpaths, borders, water lines,
airport runways, etc., each as their own casing/fill symbolizer pair).

**Color, width, cap/join style, and casing-vs-fill behavior are 100% owned by this
style file, NOT by the `.br4` vector data.** The vector tile itself only carries
geometry + a numeric `typeId` (+ a handful of feature attributes per §5 — name
strings, rotation angle, zoom-visibility range). This is the standard separation of
concerns in Mapnik-style / Mapbox-GL-style renderers: data layer is dumb geometry +
classification, style layer is 100% of the paint logic. Symbolizer **widths are
already pre-computed absolute values, per style variant** — there is no
runtime interpolation/scaling logic visible; each width is a specific final number
(the many symbolizer variants sharing a `name-hash` prefix, e.g. `1tridy-casing_*`
with different trailing hashes, are almost certainly one variant per zoom level —
i.e. width-by-zoom has already been flattened at build time into discrete
per-zoom symbolizer entries, matched via §11.3's per-zoom mapping table, rather than
computed by the renderer from a formula).

### 11.3 `<mappings>` — the `typeId` → `symbolizerName` lookup, and the render order — (VERIFIED, read directly)

```xml
<mappings>
  <mapping zoom="2" dataGrid="1">
    <rl name="background-common"/>
    <rl name="background-base"/>
    <rl name="hillshadeAndSlopeLayer"/>
    <rl name="overlay"/>
    <rl name="panoLayer"/>
  </mapping>
  <mapping zoom="3" dataGrid="2">
    <rl name="background-common"/>
    <rl name="background-base"/>
    <m symbolizerName="polygon_water_areas_2-7_..." type="10251"/>
    <m symbolizerName="line_statni-hranice-fill_..." type="782"/>
    <m symbolizerName="text_nazvy-statu_..." type="1153"/>
    <rl name="hillshadeAndSlopeLayer"/>
    <rl name="overlay"/>
    <rl name="panoLayer"/>
  </mapping>
  ... one <mapping> per integer zoom, 2 through 20 (19 total) ...
</mappings>
```

- **`<rl name="...">`** = "raster layer" — draw an entire named raster tile layer
  (declared up in `<rasterLayer>`, §11.1) at this point in the sequence.
- **`<m symbolizerName="..." type="NNNN"/>`** = "mapping" — draw one feature-type's
  worth of vector data using the named symbolizer. **`type` has exactly two
  attributes total (`symbolizerName`, `type`) — no other conditions, no
  attribute-based rule matching.** Confirmed by scanning every `<m .../>` in the
  file (22,572 total entries across all 19 zoom levels): the attribute set is
  always exactly `{symbolizerName, type}`.
- **Order = paint order, literally.** Each `<mapping zoom="N">` block is a flat,
  fully-flattened, pre-computed ordered list — there is no cascade/specificity
  logic to evaluate at runtime, no wildcard/attribute matching. The renderer's job
  per visible tile at integer zoom `N` is just: **for each feature decoded from the
  tile (with its `typeId`), find all `<m type="typeId">` entries in that zoom's
  `<mapping>` block, and execute their symbolizer draws in document order,
  interleaved with the `<rl>` raster-layer draws at their declared positions.**
  Multiple `<m>` entries sharing the same `type` (e.g. a casing entry immediately
  followed by a fill entry, both `type="87"`) execute in the order written — this
  is how casing-before-fill ordering is enforced per feature type.
- **`type` is the same `typeId` namespace that `.br4` geometry blocks are keyed
  by — CONFIRMED** (§6.4/§6.6). Cross-checked real decoded typeIds against every
  `type="..."` value in this file: 89.2% matched directly (882/989, re-checked
  after the geomKind dispatch fix grew the corpus 3.5x - was 94.3%/263/279
  before), with the matched symbolizer names semantically confirming what was
  independently learned from decoding real attribute strings (house-number
  points, city-name shields, street/mountain-range names, etc.) - full detail
  and the match table in §10 (now-resolved item 2).
- **`dataGrid` — VERIFIED to be exactly the `.br4` zoom actually requested for a
  given display zoom.** Confirmed by capturing real HAR traffic (see §7.1) at 7
  independent display zooms (3, 6, 7, 12, 15, 18, 19) and comparing each
  `<mapping zoom="N" dataGrid="M">`'s `M` against the zoom embedded in the
  `wasm/tiles` filenames actually requested on the wire — **exact match, 7/7**:
  `dataGrid` values `2/5/6/11/14/16/16` for display zooms `3/6/7/12/15/18/19`
  respectively, matching the minimum data-zoom seen in every single capture. (The
  browser sometimes also requests the display zoom's *own*-numbered tile alongside
  `dataGrid`'s — that's just the capture session crossing an integer-zoom boundary
  mid-pan, not a contradiction.) This is the real mechanism behind "vector tiles
  get reused/rescaled across multiple display zooms" — directly explains why
  display zoom 18 and 19 both request the *same* zoom-16 data (`dataGrid="16"` for
  both) and just render it scaled, consistent with `CTileMath`'s scale being fixed
  per-tile regardless of display zoom (§6.6b).
- **Text/shield/marker symbolizers are not architecturally special** — they're just
  more `<m>` entries, and in practice tend to be placed near the end of each zoom's
  list (after polygons/lines), which is presumably why labels visually render last —
  it's an ordering fact, not a separate rendering pass in the style file itself
  (though the actual label-placement/collision-avoidance work almost certainly *is*
  a distinct, later pass in the renderer's C++ code, since collision detection
  inherently needs the whole viewport's candidate labels before it can resolve
  overlaps — not confirmed by tracing, just a reasonable inference).

### 11.4 Hillshade / terrain relief — how the "b&w shading first" look happens

`hillshadeAndSlopeLayer` (`<rasterLayer>`, §11.1) sources PNG raster tiles from
`https://vectmap.mapy.cz/wasm/tiles/terrain-v1/{tileZoom}/...` (already downloaded —
see `testbr4files\*.png`) and composites them through a `<hillshadeAndSlope>`
processor (`<rasterDataProcessors>`) with **partial opacity that varies by zoom**
(`center-opacity` 0.20–0.32, `max-opacity` 0.45 across the zoom-tuned presets
`has_7`..`has_16`) — i.e. it's a **semi-transparent shading modulation layer**, not
an opaque base layer. In the zoom=16 `<mapping>` block, `<rl name="hillshadeAndSlopeLayer"/>`
is declared fairly *late* in the list (after most polygon `<m>` entries), which at
first looks like it contradicts "shading renders first, then color" — but given its
low opacity this reads as intentional: **it's meant to darken/modulate what's
already painted beneath it**, not cover it, so its exact position in the ordered
list matters less than its opacity does.

**The user's observed "shading first, then color/roads, then text" behavior is more
likely a *progressive-loading* artifact than the final static paint order**: raster
PNG tiles (background + hillshade) decode and display almost instantly once
downloaded, while vector tiles require CPU-side parsing + per-feature symbolizer
resolution (slower, especially on first paint of a new area), and label placement
inherently needs the whole visible viewport's candidate text before collision
resolution can run — so text genuinely has to be the last thing that *finishes*,
even if its underlying `<m>` entries aren't declared last in every `<mapping>`
block. Both effects (progressive loading AND declaration order) plausibly contribute
to what was visually observed; only the declaration-order half is confirmed by
reading this file directly.

### 11.4a Hillshade/slope shading — confirmed algorithm (from wasm decompile)

Traced directly in `wasm decomp files\release-sym-v1.13.11-lib-maps-mt.dcmp` (a
symbol-recovered wasm-decompile output — real demangled C++ class/method names, e.g.
`MapControl::Common::CHillshadeAndSlopeDataProcessor`, matching the `func9xxx` numbering
already used elsewhere in this doc) plus an embedded GLSL fragment shader source string
found verbatim inside the binary (fully commented — the most reliable source here, since
it's un-optimized shader text rather than compiler-mangled wasm bytecode).

**Two-stage pipeline, not a single pass.** CPU-side, once per data-tile-zoom-change:
`CHeightMap::CHeightMap` decodes the raw `terrain-v1` elevation PNG, then
`CHillshadeAndSlopeDataProcessor::FillNormalMap` runs a Sobel gradient over that
elevation grid and bakes the result into a **normal-map PNG** (RGB8-encoded unit
normals, standard `value/magnitude*127+127` packing). The GPU fragment shader then
re-shades from that cached normal map every frame as the user pans/zooms, cheaply,
without recomputing gradients. For a one-shot CPU tile renderer (this project) that
two-stage split doesn't matter — go straight from elevation to final shading in one
pass — but it explains why the wasm has two separate normal-computation call sites
(`CHeightMap::GetNormalAt`/`GetNormalAt_1`, func3811/3812) rather than one.

**Elevation decode — confirmed exactly**, in `CHeightMap::CHeightMap` (func3803):
```
elev_m = ((R<<16 | G<<8) | B) * precision - 10000.0
```
`precision` is a real constructor parameter (`<hillshadeAndSlope precision="0.1">`), not
a hardcoded literal — only `-10000.0` is. Matches the formula already documented above,
now verified against the actual decompiled constructor instead of inferred.

**Normal vector**: a standard 3×3 Sobel-kernel gradient (dx, dy) over the elevation
grid, each scaled by a `zFactor` parameter, normalized against a fixed cell-size term
into a unit normal `(dx·zFactor, dy·zFactor, cellSize)`. Hillshade and slope-color each
get their own independently-scaled normal (`shade-zFactor` vs `slope-zFactor` — two
different `GetNormalAt_1` calls per pixel in `FillHillshadeAndSlope`, func3873) — a
steep slope can look "flatter" for hillshade purposes than for slope-color purposes, or
vice versa, purely by choice of these two multipliers.

**Hillshade alpha — confirmed exactly from the GLSL source** (`normalToHillshadeAlpha`):
```glsl
diffuseDot = dot(normal, sunDirection)            // -1..1
diffuseDot = (-diffuseDot + 1.0) / 2.0             // remap to 0..1

reflectVector = (2.0*normal.z)*normal + (0,0,-1)   // "straight down" reflected off the surface
specularDot   = clamp(dot(normal, reflectVector), 0, 1)
specularDot   = 1.0 - specularDot^5                // sharp x^5 falloff, then inverted

finalFactor = diffuseDot * specularDot

// split at finalFactor == 0.5, linear ramp on each side:
isLower = finalFactor <= 0.5
t = isLower ? clamp(finalFactor/0.5, 0,1) : clamp((finalFactor-0.5)/0.5, 0,1)
range   = isLower ? (minOpacity, centerOpacity) : (centerOpacity, maxOpacity)
alpha   = lerp(range.x, range.y, t)
```
`minOpacity` is always `0.0` — hardcoded, not exposed as a style attribute (no
`min-opacity` in `map_tourist.xml`); `centerOpacity`/`maxOpacity` map directly to the
style's own `center-opacity`/`max-opacity` attributes. So flat-facing-the-sun terrain
fades toward fully transparent, flat-facing-away terrain darkens toward `max-opacity`,
and dead-flat ground (`finalFactor≈0.5`) sits at `center-opacity` — the classic hillshade
look, with real confirmed endpoint values instead of a placeholder range.

**Sun direction — confirmed exact, and it's not the plan's original 315°/45° guess.**
Packed as a literal i64 in the `CHillshadeDataProcessor` constructor; decoded:
```
L = (-0.57735, 0.57735, 0.57735)  =  (-1, 1, 1) / sqrt(3)
```
Azimuth **315° (NW)** — matches the guess — but altitude **≈35.26°**
(`asin(1/sqrt(3))`), not 45°. It's the canonical equal-magnitude "cube-corner" unit
vector, a common default in shading code rather than a hand-picked cartographic value.

**Slope color — a completely independent, discrete steepness overlay**
(`normalToHillslopeColor`), NOT a variant of hillshade:
```glsl
v = int(dot(normal, (0,0,1)) * 1000.0)   // "flatness score": 1000 = dead flat, -> 0 as terrain steepens
color = colors[0]                          // default: steepest-terrain color
for each of 8 (key, color) pairs, keys sorted ascending:
    if v >= key: color = that pair's color   // keeps overwriting -> last-satisfied (highest) key wins
```
i.e. an 8-band steepness-to-flat-color lookup (green/yellow/red-style terrain-steepness
shading, common on ski/hiking maps) — has nothing to do with which compass direction a
slope faces. `slope-colors="slopeColors"` in the style XML only *names* this palette;
the actual 8 `(key, RGBA)` pairs (`mat_slopeKeys`/`mat_slopeColors` shader uniforms)
are populated at runtime from elsewhere, not found in this pass — worth another look if
slope-color itself becomes a implementation target later (hillshade alone doesn't need
it: `[hillshade]`/`[hillslope]` are independent style-config toggles).

**Compositing** (front-to-back, standard premultiplied "over"): slope color is drawn in
front of hillshade —
```
outAlpha = slopeColor.a + (1 - slopeColor.a) * hillshadeAlpha
outColor = slopeColor.rgb  (when slopeColor.a > 0, blended down by outAlpha)
```
so flat terrain (where the slope-color palette's matching entry presumably has alpha≈0)
shows pure hillshade, while a steep band's color partially/fully covers it.

**Net effect for this project**: the "unknown constants to calibrate" the plan flagged
are no longer unknown — real elevation formula, real Sobel/zFactor normal computation,
the real sun vector, and the real two-segment alpha ramp are all confirmed above.
Slope-color's exact palette values remain unconfirmed, but the mechanism is fully
understood and it's an independent optional layer, not a blocker for implementing plain
hillshade.

**Implemented** (RENDERER-PLAN.md's Phase 4b, `HillshadeShaderSource.Hlsl`'s
`LookupSlopeColor`): the confirmed 8-band lookup mechanism and premultiplied-over compositing
are both in the GPU shader now, gated by `HillshadeConstants.SlopeEnabled` (default off).
Since the real `mat_slopeKeys`/`mat_slopeColors` values were never located, a clearly-labeled
placeholder palette (`HillshadeConstants.ApplyDefaultSlopePalette`, a green→red ramp keyed to
real slope angles via `v=1000·cos(angle)`) stands in for them — swappable later without
touching the surrounding mechanism if the real values ever surface.

### 11.5 What this means for the WP8.1 renderer

Practically, once §6's geometry decode is wired up, applying real mapy.cz-accurate
styling is **a static lookup, not a runtime rules engine**: parse `<symbolizers>`
into a `Dictionary<string, SymbolizerStyle>` and `<mappings>` into a
`Dictionary<(int zoom, int typeId), List<string symbolizerName>>` once at startup
(or precompute/embed a trimmed subset for just the zoom range + feature types this
app actually needs), then for each decoded `.br4` feature just look up
`(currentIntegerZoom, feature.typeId)` and execute its symbolizer list in order. No
CSS-cascade, no attribute-conditional matching to reimplement — the hard work is
already baked into this file by mapy.cz's own build pipeline.

### 11.6 Reference implementation: `StyleReader` (Phase 1 of the renderer plan) — **VERIFIED**

`MapRender.Shared/Style/{MapStyle,ZoomMapping,Symbolizer,StyleReader}.cs`. A forward-only
`XmlReader` pass (not `XDocument`/`XmlSerializer` - real memory concern for the 5.2MB file on
WP8.1), producing `MapStyle { Dictionary<string, Symbolizer> Symbolizers; Dictionary<int,
ZoomMapping> MappingsByZoom; }`. One typed `Symbolizer` subclass per real element kind
(`LineSymbolizer`, `PolygonSymbolizer`, `PolygonPatternSymbolizer`, `CircleSymbolizer`,
`BuildingSymbolizer`, `MarkersSymbolizer`); `text`/`shieldsymbolizer` are kept as a lightweight
`SkippedSymbolizer` (name only) so a `<mapping>`'s draw-order list stays complete without
prematurely modeling the full label attribute set Phase 6 will need.

**Verified against the real file** (`Br4Decoder.exe style`): 11,698 symbolizers parsed (7300
line / 2695 skipped-text-or-shield / 1412 markers / 129 polygon / 103 circle / 56
polygonpattern / 3 building - exactly matching the counts found during planning), 19 zoom
mappings (2 through 20), and the same **882/989 (89.2%)** real-decoded-typeId match rate
against `Br4Decoder`'s own `typeids_seen.txt` that the one-off Python analysis found -
confirming the C# reader is faithful, not just the throwaway script. Parses in ~90ms.

**Real bug caught by testing against the actual file, not by inspection**: the root `<map
minZoom="2" maxZoom="19">` attributes are stale - the file has a genuine `<mapping
zoom="20">` block the declared `maxZoom` doesn't account for. `StyleReader.Load` now
recomputes `MapStyle.MinZoom`/`MaxZoom` from the zoom values of the mappings actually parsed,
overriding the declared (unreliable) attributes, so `MapStyle.GetMapping`'s clamp-to-range
logic doesn't silently discard the real zoom-20 mapping.

Also confirmed empirically while re-checking real attribute names for the parser: several
attribute-name assumptions from earlier planning-phase Python regex output were wrong due to
a regex bug that silently stripped `stroke-`/other hyphenated prefixes (e.g. the real
`linesymbolizer` attribute is `offset`, not `stroke-offset`; `circlesymbolizer` uses
`outlineColor`/`outlineWidth`/`radius`/`color` with no hyphens at all; `markerssymbolizer` has
no `placement` attribute - that name never existed, it was a misread of `trans-mode`). The
implementation above was re-verified against the raw file with a corrected regex before
writing the parser, not against the earlier (partially wrong) planning notes.

## 12. Attribute value decoding, and what it revealed about text labels

### 12.1 `CAttributeDecoderV4::ReadAttributes` (func9325) — **VERIFIED, full body read**

The per-feature attribute walk, called once per item immediately after its
geometry (confirmed: its one and only call site sits directly inside
`ReadDataBlock`'s body, right after the geometry `br_table` dispatch - i.e. the
per-item wire sequence is `[geometry bits][attribute bits]`, both inside the same
`AlignByte()`-delimited item region already handled by `DataBlockReader`, spec
§6.6):

```
hasAny = GetBits(1)
if !hasAny: return (no attributes at all for this item)
AlignByte()
presentCount = ReadVarUInt()          // how many of the DECLARED schema entries are
                                       // actually present - sparse, not every
                                       // feature has every declared attribute
if presentCount == 0: return
runningSchemaIndex = -1
repeat presentCount times:
    AlignByte()
    runningSchemaIndex += ReadVarUInt()   // delta-coded ascending index into the
                                           // schema array from LoadDeclarations (§5.1)
    decl = schema[runningSchemaIndex]     // bounds-checked; out-of-range = desync
    value = DecodeValue(decl.typeSelector)  // dispatch table, §5.2 - now fully wired up
    store value keyed by decl.nameHash
```

The real code's dispatch mechanism stores an inline function-pointer-like
reference per schema entry (computed as `a + (m>>1)` with an `m&1` indirection
flag, `CAttributeDescriptorV4` being 12 bytes/entry) rather than re-checking
`typeSelector` each time - an implementation detail of the C++ vtable-ish
mechanism that a clean-room port doesn't need to replicate, since the already-
known `typeSelector` (read once in `LoadDeclarations`) is sufficient to pick the
right decoder directly.

### 12.2 The three previously-unread attribute-type decoders — **VERIFIED, full bodies read**

- **Type 13, `GeometryAngle360`** (func9319): `value = ReadVarUInt() * 0.1` — a
  plain rotation angle in **tenths of a degree** (e.g. wire value `3600` = 360.0°).
  Not Fibonacci-coded.
- **Type 14, `PoiZoomMinMax`** (func9320): two raw bytes, `GetBits(8)` twice -
  `{minZoom, maxZoom}`. The real code then packs these into a 64-bit
  zoom-visibility bitmask (`(-1<<(max+1) ^ -1) & (-1<<min)`, i.e. "set every bit
  from `min` through `max`") - presumably for a fast `isVisibleAtZoom(z)` bit
  test later; a decoder only needs the two raw byte values.
- **Type 15, `DecodeSelectedLocalizedString`** (func9321 - the "Selected"
  variant, chosen at declaration-parse time per §5.2's dispatch note): reads
  **the exact same wire shape as plain `String`** (type 12) - `ReadVarUInt`
  length + raw UTF-8 bytes - then wraps it in a `CLocalizedString`-ish tag using
  the currently-selected language (`ILanguageSelector`, tied to the FRPC
  `lang:[cs,sk,en]` pattern from the earlier `/poiagg` work). Localization
  already happened server-side, baked into this one string, based on the
  request's language list - there is no per-language dictionary encoded for this
  variant. **`DecodeLocalizedString`** (func9322, the *other*, non-"Selected"
  variant - presumably the fallback used when no specific language was picked,
  possibly a real per-language dictionary) has **not** been traced; not
  distinguished on the wire from any real sample checked so far.

All three (plus the already-documented 1-12 from §5.2) are wired up in
`Br4Decoder/AttributeValueDecoder.cs` and tested against real captured tiles.

### 12.3 Text labels — empirical investigation, prompted by real map screenshots

The user identified several distinct label appearances on the real rendered map
(city names, curving road/trail names, spread-out region names, building labels,
contour-line elevation numbers, field names, a repeating river name) and asked
whether these represent different underlying mechanisms. Investigated by decoding
real tiles with attribute values wired up and cross-referencing against what's
visible in the actual mapy.cz app. **Finding: no separate "label" concept exists
in the format at all** - it's the same three geometry kinds (`Point`/`MultiLine`/
`MultiPolygon`) each optionally carrying a `String`/`Localized string` attribute,
with 100% of the visual variety (straight vs curving, color, outline, repeating
along a line) coming from the style catalog (§11) keyed by typeId, not from
anything special in the geometry/attribute encoding itself:

- **City/place names, building POI labels (school abbreviations, church names,
  etc.)** — `Point` + `String`. Directly verified: decoding a real z7 tile
  produced correct real place names (`Karlovy Vary`, `Plzeň`, `PRAHA`, `Liberec`,
  `České Budějovice`, ...) attached to `Point` features, with two consistent
  attribute-hash "slots" observed across many samples - one holding the
  Czech-language name, a second holding a foreign-language name on the same
  cross-border feature (e.g. `Cottbus - Chóśebuz`, `Jelenia Góra`). Address-point
  house numbers were also seen this way (`Point` + numeric-string attribute).
- **River names, road/trail/bike-path names, AND region/mountain-range names —
  all `MultiLine` + `String`, CONFIRMED** (previously "presumed by analogy" for
  roads and "not yet directly decodable" for regions - both closed out once the
  geomKind dispatch bug was fixed, §6.6/§10 item 1). Rendered by the actual
  renderer along the line's own path (no separate "curve" data needed - the
  geometry IS the path); for a region name this means the underlying feature is
  a line drawn along the range's spine, not an area boundary as originally
  guessed - which fits the user's own description ("curves and is extended to
  cover the area") even better than a polygon would.
  - River: a real tile decoded a `MultiLine` feature (typeId matching a river)
    with a `String` attribute `"Labe"`/`"Elbe"`/`"Odra"` depending on the
    segment.
  - Road: `16-36060-22253.br4`, typeId 4665 (`text_nazvy-ulic` - confirmed
    against `map_tourist.xml`, §10 item 2) decoded as `MultiLine` + `String`
    `"Cukrovarská"` / `"U Hřiště"`.
  - Region: `testbr4files/7-68-43.br4`, typeId 1913 decoded as `MultiLine` +
    `String` `"Krušné hory"` / `"Český les"` / `"Erzgebirge"` /
    `"Středočeská pahorkatina"` / `"Bayerischer Wald"` / `"Šumava"` - all real
    Bohemian/Bavarian mountain-range and highland names, all on the same
    typeId, all `MultiLine`. (The earlier byte-offset trace of `"Krkonoše"`
    itself, in a different z7 sample not currently in the corpus, found wire
    `geomKind=2` at that offset - under the OLD, backward documentation that
    number meant `MultiPolygon`; under the corrected mapping (§6.6) wire
    value 2 has always meant `MultiLine`, so that old trace was actually
    already pointing at the right answer.)
- **Contour-line elevation numbers, peak-altitude numbers** — not specifically
  traced, but almost certainly `MultiLine`/`Point` + a numeric attribute (Int32/
  UInt32/VariableInt, types 4/5/9) rather than `String` - same mechanism, just a
  number instead of text, formatted at render time.

### 12.4 The desync bug is broader than first thought — and a false alarm along the way

Wiring up attribute decoding surfaced that the still-unresolved desync bug
(§10 item 1) is **not specific to `MultiLine` geometry** as first suspected - it
also hits `ReadAttributes`, e.g. `ReadVarUInt` for `presentCount` coming back
`1631` when only 5 attributes are declared for that item's type. That's a real,
purely-numeric symptom.

**False alarm, corrected:** an earlier pass through this investigation also
reported `String` attribute values coming back with accented/multi-byte-UTF-8
characters replaced by the Unicode replacement character (e.g. `"Poduli??"`
instead of `"Poduličí"`) as evidence this bug corrupts string content too. That
was wrong - checked by extracting the raw file bytes directly and decoding their
actual Unicode codepoints in Python, bypassing any terminal/console rendering:
the string was byte-for-byte, codepoint-for-codepoint correct
(`P,o,d,u,l,i,U+010D,U+00ED` = exactly `"Poduličí"`). The "corruption" was a
console codepage/rendering artifact from piping decoded Czech text through
certain shells (bash/PowerShell `Select-String`, specifically) while
investigating - not a decode bug. Strings decode correctly whenever an item is
reached at all; **the real bug is narrower than first reported**: it's about
some items' attribute count/index reads coming out wrong (causing a hard,
isolated failure for that one item), not a general "everything after some
point gets corrupted" problem. The Fibonacci table and `DecodeFibonacci`
algorithm itself were both re-verified correct in the course of this
investigation (§3) - correctly so, as it turned out: **the actual cause was
found and fixed** (the geomKind dispatch bug, §6.6/§6.7) - see §10 item 1 for
the full resolution and the confirmed clean re-run of this section's repro case.

### 12.5 Attribute name-hash cracking — the style file supplies its own dictionary

`<textsymbolizer>`/`<shieldsymbolizer>` elements carry their label text as an
attribute-name expression in the element body — `[name]`, `[text1]`, `[text2]`,
`[addr]`, `[cyklotrasy]`, `[name_red]`, etc. There are only **64 distinct names
in the entire `map_tourist.xml`** file. Hashing those 64 names with **FNV-1
32-bit** (not FNV-1a) reproduces real observed `attrHash` values exactly:

| name | FNV-1 hash | observed on |
|---|---|---|
| `addr` | 3740121000 | typeId 3582 / 9128 — house numbers (`"23"`, `"244"`, `"ev.6"`) |
| `text2` | 540730906 | typeId 8617 (`text_TURIST-WINTER-popisy-obycejne`) — `"skatepark"` |

This makes label lookup for anything the style catalog itself names a solved
problem: hash the 64 candidate names once at style-load time, and index a
decoded feature's attribute dictionary directly — no brute-force search needed
for the common case. It also retro-names part of the attribute schema
independent of any particular tile, since the name space is shared across the
whole style file, not derived per-file. Attribute hashes seen in decoded output
that DON'T match any of the 64 (place names, street/area names, road-number
strings — see §10 item 5) belong to attributes the style catalog never
references by name, and still need the brute-force approach.

### 12.6 Line/marker `offset` is often a per-feature linear formula, not a constant

`<linesymbolizer offset="...">` / `<markerssymbolizer offset="...">` is usually a plain
number (e.g. `offset="-2.5"`), but for `hiking-route`/`cycleroute`/`bobove-drahy` (KCT hiking
routes, cycle routes, bobsled-run markers) it is frequently a **linear formula over
per-FEATURE attributes** instead, e.g.:

```
offset="-0.25*cerna_naucna - 0.25*cervena_naucna - 0.25*fialova_naucna - 2.5*hn_nau_level
         - 0.25*modra_naucna - 0.25*oranzova_naucna - 0.25*zelena_naucna - 1.0*zl_posun
         - 0.25*zluta_naucna - 4.75"
```

Grammar: a sum of signed terms, each either a bare constant or `coefficient*varname`
(`varname` always `[A-Za-z_][A-Za-z0-9_]*`, ASCII). The variable names are per-feature
attribute names (hashed with the same FNV-1 32-bit from 12.5 above - no brute-force needed,
the formula text supplies the candidate name directly) - almost certainly counters/flags for
how many *other* routes of each colour/type share this exact line segment, since evaluating
the formula against each feature's own attributes is exactly what makes multiple overlapping
routes on one physical way fan out into parallel offset ribbons instead of stacking on the
centerline (confirmed visually against a real render once implemented - see MapRender's
`OffsetExpression`).

Full observed variable vocabulary (Czech shorthand - colour names cerna/cervena/fialova/
hneda/modra/oranzova/zelena/zluta = black/red/purple/brown/blue/orange/green/yellow;
`_level`/`_naucna_level`/`_mistni_level` = route-rank counters per colour for
waymarked/educational/local routes respectively; abbreviated forms bk/ce/fi/hn/mo/or/ze/zl
prefix the same colours; `posun` = Czech "shift"; `pocet_nau`/`pocet_naucnych` = "count of
educational [routes]"): `bk_level`, `bk_m_level`, `bk_nau_level`, `ce_level`, `ce_m_level`,
`ce_nau_level`, `cerna_level`, `cerna_mistni_level`, `cerna_naucna`, `cerna_naucna_level`,
`cervena_level`, `cervena_mistni_level`, `cervena_naucna`, `cervena_naucna_level`,
`fi_m_level`, `fi_nau_level`, `fialova_level`, `fialova_mistni_level`, `fialova_naucna`,
`fialova_naucna_level`, `hn_m_level`, `hn_nau_level`, `hneda_level`, `hneda_mistni_level`,
`hneda_naucna_level`, `mistni_jednocara_posun`, `mo_level`, `mo_m_level`, `mo_nau_level`,
`modra_level`, `modra_mistni_level`, `modra_naucna`, `modra_naucna_level`, `nau_posun`,
`or_m_level`, `or_nau_level`, `oranzova_level`, `oranzova_mistni_level`, `oranzova_naucna`,
`oranzova_naucna_level`, `pocet_nau`, `pocet_naucnych`, `posun_textu`, `tz_level`,
`vozik_level`, `ze_level`, `ze_m_level`, `ze_nau_level`, `zelena_level`,
`zelena_mistni_level`, `zelena_naucna`, `zelena_naucna_level`, `zl_level`, `zl_m_level`,
`zl_nau_level`, `zl_posun`, `zluta`, `zluta_level`, `zluta_mistni`, `zluta_mistni_level`,
`zluta_naucna`, `zluta_naucna_level`.

A variable absent from a given feature's attribute dictionary contributes 0 to the formula
(natural reading for a "how many other routes overlap here" counter that's zero when never
written). Treating `offset` as always-numeric (silently falling back to 0 on parse failure)
was the original renderer bug: every formula-offset route rendered centered on/stacked under
its road instead of fanned out beside it.
