# Shared tile cache in `\Documents\MapyCzCache\` (Silverlight host + embeddable map control)

Status (2026-11-21): device benchmarks done, store NOT built; see READ FIRST. Part of the Silverlight port (see SILVERLIGHT-DIRECTX.md and memory `silverlight-port-feasibility`).

## READ FIRST: state after the device benchmarks (2026-11-21) - everything below this section is history

**Detailed progress log of the whole session: `br4-research/PHONE-SHARED-CACHE-PROGRESS.md` (read that first after a compaction). Latest additions not repeated below: reliability analysis (journal_mode=MEMORY is not crash safe), rollback-journal support in the VFS (`.mcjournal`, declared in the RT manifest), crash-recovery test, and the combined 'ONE file vs THREE files x journal MEMORY/TRUNCATE' benchmark - built, NOT run yet.**

### Where the code stands (all uncommitted, working tree)

- **RT app caches are file-per-tile in `Documents\MapyCzCache` right now** (`Modules/Renderer/CacheRoot.cs` + `CacheMigration.cs`, manifest
  `documentsLibrary` + file types `.tile .poi .mcsrc .mcicon .tsv .frpc .ini`). Ran on the device: migration moved 4006 source + 1999 rendered tiles.
  **This interim must not stay**: a per-file open in Documents costs ~57 ms and the folder reconcile takes 33-39 s and blocks the broker for every
  other file operation (see findings). Either switch `CacheRoot` back to LocalFolder by default or replace it with the single-file store.
- **Spikes, temporary, remove when done:** Settings > Diagnostika buttons `Platform/Win32IoProbe.cs`, `PackFileProbe.cs`, `PackBenchProbe.cs`,
  `SqliteBenchRunner.cs`; native project `MapyCzWpSqliteSpike/` (SQLite 3.54.1 + own VFS, referenced by the RT csproj and the .sln - this adds a
  `Microsoft.VCLibs.120.00.Phone(.Debug)` framework dependency; `sqlite/sqlite3.c` is gitignored, `sqlite/fetch_sqlite.sh` restores it).
  Silverlight `MapyCzWpClient`: SpikePage S9 (`SpikePage.SharedAcl.cs`), Log() also to the debugger and `Documents\spike_log.txt`.
- **Fixed for real in `MapyCzWpClient`:** its `Package.appxmanifest` had EMPTY `<Capabilities>`; now `internetClientServer`, `documentsLibrary`
  (+ `windows.fileTypeAssociation` .tmp/.tile, required by APPX1627), `location`. CORRECTION: `WMAppManifest.xml` capabilities ARE used - the shipped AppxManifest only carries
  the WinRT ones, the Silverlight runtime takes `ID_CAP_*` (location, networking, interop) from WMAppManifest. `ID_CAP_INTEROPSERVICES` is a real WP8.1
  WMAppManifest capability (8.1 CommonTypes.xsd). The measurement stands: with it declared, `System.IO` to Public\Documents was still denied.
  Untested restricted candidates in the same 8.1 schema: `ID_CAP_OEMPUBLICDIRECTORY`, `ID_CAP_ENTERPRISE_SHARED_DATA` (probably need a capability-unlocked phone).

### Findings (Lumia 1020, measured)

**Direct file access to a shared folder is impossible for both app kinds.** RT: Win32 `CreateFile2`/`CreateDirectory` and `NtCreateFile` on
`C:\Data\Users\Public\...` -> access denied (error 5 / 0xC0000022 = ACL, not an API check). Silverlight: `System.IO.Directory.CreateDirectory` ->
0x80070005 even with documentsLibrary in the appx manifest AND ID_CAP_INTEROPSERVICES in WMAppManifest.
Only the WinRT broker (`KnownFolders.DocumentsLibrary` / StorageFile) reaches Documents - from RT and from Silverlight 8.1 alike.

**The broker's cost is the per-file OPEN, not the bytes.** Once ONE big file is open, Documents is as fast as LocalFolder:

| ms per op (median / p95 / max)        | file-per-tile, Documents | one open file, Documents | one open file, LocalFolder | Win32, LocalFolder |
|---------------------------------------|--------------------------|--------------------------|----------------------------|--------------------|
| read one 5-50 KB record (managed pack, AsStream(0) Seek+Read) | 57-60 (avg) | 0.3 / 0.6 / 2.3 | 0.5 / 1.1 / 41.9 | 0.42 (16 KB files) |
| SQLite row read, page 64 KB, WinRT-stream VFS | - | 0.38 / 2.3 / 26.6 (0.37 / 0.72 / 1.8 cold, no contention) | 0.57 / 1.1 / 34.6 | 0.15 / 0.45 / 1.7 |
| SQLite row read, page 4 KB (overflow chains) | - | 1.02 / 2.1 / 14.9 | - | 0.26 / 0.51 / 1.4 |
| overwrite in place (pack, no flush)   | 68-212 (write) | 0.5 / 0.9 / 2.8 | 0.6 / 1.3 / 12.9 | - |
| SQLite delete+insert pair (churn) + commit per 20 | - | 1.8 + 27.8/20 = ~3.2 per tile | 1.9 + 28.4/20 | 0.9 + 12.4/20 |

- Fill rate: managed pack Documents 42 MB/s; SQLite Win32 86 MB/s, stream LocalFolder 48 MB/s, stream Documents 34 MB/s (contended), 4 KB pages 26 MB/s.
- **The broker serialises.** While the interim file-per-tile cache's background reconcile enumerated Documents (4006 files in 33 s), a plain
  `GetFileAsync` of another Documents file took **18.8 s** and SQLite open+create 2.4 s; reads from an ALREADY OPEN stream were not blocked.
  -> Never enumerate per-tile folders; open the one cache file once at start and keep it open.
- **Durable flush stalls for seconds**, on every back end incl. Win32: `synchronous=FULL` commit median 6-13 ms but max 2.0 / 3.7 / 6.0 / 6.6 / 9.9 s.
  -> Never flush on a hot path. Cache = rebuildable: `synchronous=OFF`, flush at most on suspend / rarely, from a background thread; on corruption
  delete and recreate. (The managed pack bench's "Flush every write 0.5 ms" did not really flush: `AsStream(0).Flush()` apparently does not hit the disk.)
- `DataWriter` + `StoreAsync` + `FlushAsync` is a bad write path (median 7 ms, p99 226 ms, max 4.5 s). Use `IRandomAccessStream.WriteAsync` with one
  reused `IBuffer` (as the SQLite VFS does) or `AsStream(0)`.
- Second reader thread on the same file: only 1.11-1.26x. I/O is effectively serialised; one I/O thread is enough.
- SQLite page size trade-off (5-50 KB blobs): **64 KB pages = one read per row but the file is 37 % bigger than the payload** (128 MB -> 174.9 MB);
  **4 KB pages = 3 % overhead but reads ~2.7x slower in Documents** (1.02 vs 0.38 ms) and commits ~3x slower. 16/32 KB not measured yet.
- Freelist reuse works: 600 delete+insert pairs grew the file only 2.6 % (64 KB) / 1.2 % (4 KB). `quick_check` ok after all churn; every read verified.
- Deleting a 128 MB file: 110-160 ms. Cold reopen of the SQLite file: 6 ms LocalFolder, ~40 ms Documents.

### Real cache entry sizes (histogram run 2026-11-21) - CHANGES the page-size question

My synthetic bench assumed 5-50 KB rows. The real caches are different:

| cache | entries | total | median | p90 | max |
|---|---|---|---|---|---|
| rendered tiles (RLE pixels + labels) | 2000 | 183.8 MB | **88 KB** (mean 94) | 163 KB | 411 KB |
| source tiles `vec` (br4) | 2629 | 39.4 MB | 11 KB | 33 KB | 115 KB |
| source tiles `vec30` | 661 | 12.0 MB | 15 KB | 37 KB | 111 KB |
| source tiles `elev` (terrain) | 578 | 54.5 MB | **93 KB** | 149 KB | 287 KB |
| source tiles `sym` (sprites) | 132 | 0.1 MB | 0.5 KB | 2 KB | 12 KB |
| POI icons | 200 | 0.4 MB | 2 KB | 3 KB | 5 KB |
| POI grid | 292 | not measured (histogram bug fixed afterwards) | | | |

Rendered tiles shrink with zoom (z17 median 62 KB ... z14 130 KB); they are 63 % of the ~290 MB. So a rendered-tile row (and an `elev` row) is
LARGER than any SQLite page <= 64 KB: it always needs overflow pages (1 extra page at 64 KB, ~6 at 16 KB), while `vec`/`sym`/icons are small.
Synthetic 5-50 KB results by page size (Documents, stream VFS): 64 KB read 0.37 ms / file +37 %; 32 KB 0.41 ms / +18 %; **16 KB 0.50 ms / +10.7 %**;
4 KB 1.03 ms / +3 %. 16 KB was also the steadiest for commits (p95 31 ms vs 58-82 ms). -> Probably two files or tables: big rows (rendered, elev)
on 64 KB pages, small rows (vec, vec30, sym, POI) on 8-16 KB pages. The real-data bench ('realna data z cache' button) decides; NOT run yet.

### Recommendation (not yet decided by the user)

**One SQLite file in `Documents\MapyCzCache`, opened through the WinRT-stream VFS from `MapyCzWpSqliteSpike`, shared by the RT app and the
Silverlight hosts.** It reads as fast as a hand-made pack (~0.4 ms), and gives the index, free-space reuse, eviction (`DELETE ... ORDER BY ts`)
and integrity for free, at ~3 ms of background write per replaced tile. A hand-made append-only pack would write ~5x cheaper but needs its own
index, allocator/compaction and crash handling - only worth it if SQLite's write cost shows up in practice.
- `synchronous=OFF`, `journal_mode=MEMORY` (no side files in the Documents library), batched writes (one transaction per ~20 tiles / ~1 s) on one
  background writer; reads on the same connection behind a lock.
- **Cross-process = one owner at a time.** The VFS has no locks, so two processes must never have the file open together. `OpenAsync(ReadWrite)`
  fails with a sharing violation while another process holds it -> treat that as "cache busy": run without the disk cache and retry later. RT app:
  close on `Suspending`, reopen on `Resuming` (RT apps are always suspended in the background). Silverlight hosts: close when the map control is
  unloaded / the app is `Deactivated` (the tracker keeps running for GPS but then writes nothing to the cache - user's decision).
- The same native source must also be built as a **Silverlight** component (`ApplicationType` `Windows Phone Silverlight`, like GpxSkiTracker's
  ProbeD2D) for the embeddable map control; the WinRT-stream VFS works there because Windows.Storage is available to Silverlight 8.1.
- Rendered tiles, source tiles, POI grid and POI icons can be tables in the same file (or one file per kind if a busy writer for one kind should not
  block the others). Settings (`cacheSizeMultiplier`) can be a table too.

### Next steps

0. (built 2026-11-21, not yet run) Settings > Diagnostika now has: 'Histogram velikosti cache (do konzole)' (`Platform/CacheSizeHistogram.cs`, log lines `cache sizes:`; sizes from the caches' `_index.tsv`) and 'SQLite benchmark - realna data z cache' (loads ~48 MB of real rendered + source tile files into RAM, then runs 64/32/16/8/4 KB pages in Documents + Win32 16 KB baseline). The earlier synthetic run (logspike.txt) used random 5-50 KB blobs and had NO 16/32 KB pages (stale build). Must be built in VS2015 (native project included).
1. Re-run the SQLite bench with 16 KB and 32 KB pages (space overhead vs read cost); pick the page size.
2. User decision: SQLite vs own pack.
3. Build the store behind the four caches' current API (`TryLoad` / `Save` / `GetStats` / `ClearAll`), LRU by a `ts` column, size cap from the setting.
   Drop `_index.tsv`, `CacheSizeLedger`, folder reconcile and `CacheMigration` (or migrate the old LocalFolder/Documents files into the DB once, in the
   background, then delete them).
4. Owner handling across processes (above) + tests with two apps.
5. Silverlight build of the native component; embed in the map control.
6. Remove the spikes (Diagnostika buttons, PackBench/PackFile/Win32Io probes, SL S9) and, if SQLite is not chosen, the `MapyCzWpSqliteSpike` reference.

## Device spike results (Lumia 1020, 2026-11-21) — DECIDES the design: pack files, not file-per-tile

Two spikes behind Settings > Diagnostika (`Platform/Win32IoProbe.cs`, `Platform/PackFileProbe.cs`; temporary, to be removed). 200 x 16 KB files.

**Win32 file I/O (P/Invoke to api-ms-win-core-file-*.dll):**
- LocalFolder: write 1.2 ms/file, read 0.42, enumerate 0.09, rename 0.97, delete 0.95 — 8–75x faster than StorageFile. Everything works, MoveFileExW too.
- StorageFile for comparison (LocalFolder): write 13.7, read 3.8, enumerate 7.7, delete 69.2 ms/file.
- Documents\MapyCzCache: Win32 `CreateFile2` write and `CreateDirectory` -> **Win32 error 5 (access denied)**. StorageFile works but write 68–212 ms/file (212 under reconcile contention), read 57–60, delete 76–80.
- Public path `C:\Data\Users\Public\Documents\...` by Win32: CreateDirectory error 5.

**Pack file (one file opened once, N reads at offsets):** THE ANSWER.
- Documents, reads from one open `IRandomAccessStream`: GetInputStreamAt+DataReader 2.82 ms/read, Seek+ReadAsync 1.32, **AsStreamForRead+Seek+Read 0.91**, two threads at once 1.48. Open once 47 ms (GetFileAsync 29 + OpenAsync 18). Write whole 3.2 MB pack 106 ms.
- LocalFolder same: 0.78–1.28 ms/read.
- So a packed read in Documents is **~0.9 ms vs ~57 ms per individual StorageFile** — ~60x. The cost was the per-file open, exactly as predicted. `AsStreamForRead` is fastest and matches the existing BinaryReader code.

**Direct Documents write cannot be unlocked from the RT app.** `NtCreateFile` (ntdll, lower than CreateFile2 — works for LocalFolder: read+write+readback all ok) returns **NTSTATUS 0xC0000022 (STATUS_ACCESS_DENIED)** on Documents for both read and write. That is the object's security descriptor refusing the AppContainer token, not an API restriction — so no user-mode call routes around it. Would require changing the token (no WP8.1 WinRT manifest capability does this) or the folder ACL (an out-of-app tool on a FULLY-unlocked phone, per-package-SID, brittle, may be reset). Not worth it.

**Silverlight S9 (MapyCzWpClient, 2026-11-21): raw `System.IO` to `C:\Data\Users\Public\...` is DENIED too.** `Directory.CreateDirectory` -> `UnauthorizedAccessException 0x80070005`, with `documentsLibrary` + `windows.fileTypeAssociation` in the SHIPPED AppxManifest.xml. Finding on the way: this project type packages as a real .appx whose manifest is generated from `Package.appxmanifest`; `WMAppManifest.xml` capabilities (incl. `ID_CAP_INTEROPSERVICES`) are NOT copied into it (checked on GpxSkiTracker's built manifest too) and the appx schema has no interop capability. So the ACL idea (S-1-15-2-1 via SetNamedSecurityInfoW) was never reached. Both RT and Silverlight must therefore use the WinRT broker (`Windows.Storage` works from Silverlight 8.1, as the spike page already uses other Windows.* APIs). Open question: whether the tracker's own FileStream write to Public\Documents ever succeeded on a device.

**SQLite spike (2026-11-21, built AND run - results in READ FIRST):** `MapyCzWpSqliteSpike/` = SQLite 3.54.1 amalgamation + `SqliteVfs.cpp` as a native WinRT component (v120_wp81, ToolsVersion 12.0; `sqlite3.c` not in git, run `sqlite/fetch_sqlite.sh`). SQLite >= 3.4x has NO WinRT VFS (`SQLITE_OS_WINRT` is gone), so it is built with `SQLITE_OS_OTHER=1` and our own VFS with two back ends: Win32 `CreateFile2` (LocalFolder only) and a WinRT `IRandomAccessStream` (any broker folder, incl. Documents). Button: Settings > Diagnostika > 'SQLite benchmark' (log lines `sqlite bench:`). Runs 128 MB of 5-50 KB blobs at page 64 KB on Win32/LocalFolder, stream/LocalFolder, stream/Documents, plus 4 KB pages (overflow chains) on Documents and Win32: fill, random read, overwrite, delete+insert churn, mixed 80/20, durable commit, quick_check, cold reopen. Adds a VCLibs framework dependency to the RT app - remove the ProjectReference when done. Concurrency: one exclusive connection only.

**Earlier decision (superseded by READ FIRST):** pack format. Silverlight hosts (ID_CAP_INTEROPSERVICES) write to Documents directly with System.IO (fast). The RT app reads packs via WinRT (~1 ms/read) and writes whole packs through the broker (batched, ~100 ms per pack). File-per-tile in Documents is abandoned (57 ms/read + multi-second folder enumeration). See "Pack format" section below. The file-per-tile work already landed (status below) becomes the fallback/interim; the pack store supersedes it.

## Status 2026-11-21: first step built in the RT app (builds + packages clean, NOT run on a device)

Done differently from the phases below because the RT profile has no `System.IO.File`/`FileStream` (verified by compiling a probe): the RT app reaches
`Documents\MapyCzCache` through WinRT. New: `Modules/Renderer/CacheRoot.cs` (location: Documents library -> same folder by path -> fallback to the old
LocalFolder names/extensions; write probe; `settings.ini` read/write), `CacheMigration.cs` (background, low priority, resumable move of
TileCache/SourceTileCache/PoiCache/PoiIconCache from LocalFolder, renaming `.bin`->`.mcsrc` and `.png`->`.mcicon`, deleting an emptied old folder,
then `ResetAfterMigration()` of the owning cache so its reconcile adopts the files), the four caches now ask `CacheRoot.GetFolder(...)`,
`CacheSizeSettings` keeps the multiplier in `settings.ini` (LocalSettings is the seed/fallback), manifest: `documentsLibrary` capability + file
types `.tile .poi .mcsrc .mcicon .tsv .frpc .ini`, `App.OnLaunched` starts the migration.
Known gaps: migrated entries lose recency/fetched-at (the reconcile gives them "now"); settings.ini is read once per session; no UI text yet; the
`System.IO` store, atomic writes and per-process index from the phases below are not done (Silverlight host). Needs a device run to confirm the
Documents library accepts the folder from an RT app.

## Goal

Every Silverlight app that embeds the map control keeps its disk caches in one public folder, so they share them:
`C:\Data\Users\Public\Documents\MapyCzCache\` (reachable with `System.IO` once the host manifest has `ID_CAP_INTEROPSERVICES`; per the ski-tracker
experiment `documentsLibrary` and file-type declarations are NOT needed for plain `FileStream`).

What goes there: source tiles (`.br4`, terrain/elevation, raster layers, sprites), rendered tiles (pixels + label candidates), the POI caches (POI
grid blocks and POI icons), their indexes, and the cache-size setting. Everything else (backpack, route, reviews, account/sharing data, crash logs)
stays private in the app's LocalFolder.
**Never put tokens or account data in the shared folder** - any app with the capability can read it.

## Current state (checked in code)

- `Modules/Renderer/DiskTileCache.cs` (rendered, `TileCache\`, `z_x_y_scaleTenths[+style].tile`, header byte `FormatVersion = 6`, cap 500 x multiplier) and
  `SourceTileDiskCache.cs` (`SourceTileCache\`, `kind_z_x_y.bin`, cap 1000 x multiplier, kinds include `elev`, `sym_*`, `rl:*`).
- Both: flat folder, `StorageFolder`/`StorageFile` with `.AsTask().Result` (two blocking WinRT calls per hit), in-memory index
  (`key -> ticks`) persisted to `_index.tsv` every 16 saves, background reconcile (folder scan), LRU by index ticks (not mtime, on purpose: wear),
  `_reading` set so eviction never deletes a file mid-read, sizes in `CacheSizeLedger` (WinRT size queries cost ~40 ms/file, hence the ledger).
- The source cache's freshness (`maxAgeTicks`) is the index's fetched-at tick.
- Size setting: `Core/CacheSizeSettings.cs`, `ApplicationData.LocalSettings["CacheSizeMultiplier"]`, values 1/2/4/8, default 4.
- The code base has no `System.IO.File`/`Directory`/`FileStream(path)` use at all: the WP8.1 **RT** profile does not have them, so only the **Silverlight**
  host can use the shared folder. The RT app keeps the LocalFolder implementation.
- Already helpful: the contract "the index is a hint, the file is the truth" (a missing file is a miss and drops the index entry) is exactly what
  sharing needs.

## Design

### 1. Storage seam (`ICacheFileStore`, in MapRender.Engine, shared)

Small synchronous interface the two caches use instead of `StorageFolder`:
`Open(subfolder)`, then per folder: `bool TryRead(name, out byte[] bytes)` (or stream), `void WriteAtomic(name, byte[] bytes)`, `void Delete(name)`,
`IEnumerable<(name,size,lastWriteUtc)> List()`, `void Touch(name)`, `Settings read/write` (small key=value text file).
Two implementations:
- `SystemIoCacheFileStore` (Silverlight host library): plain `System.IO` on an absolute path.
- `WinRtCacheFileStore` (RT app, and Silverlight fallback): the current `ApplicationData.LocalFolder` code moved behind the interface, unchanged behaviour.

Selection is in `MapOptions` (host passes it to the control): `CacheLocation = Auto | Shared | Private`, optional `CacheRoot` override.
`Auto` = try the shared folder (create dir, write+read+delete a probe file); on any failure (no interop capability, folder not writable) log it and use
the private LocalFolder store. The control exposes `Map.CacheInfo` (which store is in use, path, why) for host diagnostics.

### 2. Layout

```
\Documents\MapyCzCache\
    README.txt                  one line: tile cache of Mapy.cz map apps, safe to delete
    settings.ini                cacheSizeMultiplier=4
    SourceTiles\                kind_z_x_y.bin        (server bytes, independent of any library version)
    RenderedTiles\v6\           z_x_y_scaleTenths[style].tile   (FormatVersion in the PATH)
    PoiGrid\                    zoom_blockX_blockY_mapset.poi
    PoiIcons\                   iconId_scale.png + catalog file
```

- **Version in the path** for rendered tiles: two apps with different library versions must not overwrite each other's files back and forth
  (today a version mismatch = miss = rewrite). Old `v5` etc. folders are trimmed by the normal eviction (oldest mtime first) or by a one-off
  "delete other versions" sweep.
- Anything else that changes the pixels must be in the key. Today: z/x/y, scale, style suffix. Label language stays out of the key by decision
  (2026-11-21): it always follows the phone, so every app on the phone has the same one; `MapOptions` gets no language option.
- File names must stay valid Win32 names (`rl:` path keys: check how they are sanitised today and keep that).

### 3. Index and recency without a shared index file

- No shared `_index.tsv` (two writers, last one wins, stale counts). The index lives only in memory per process and is rebuilt from `List()`
  at start (System.IO `FileInfo` gives name, size, mtime for thousands of files in one pass - this also retires the 40 ms/file size problem and
  most of `CacheSizeLedger` for this store).
- Source-tile freshness = file `LastWriteTimeUtc` (equals fetched-at, since a file is only written on fetch).
- LRU recency: initial value = mtime. To keep "recently used" meaningful across restarts without per-hit writes, `Touch` (set mtime) at most **once per
  tile per session**, on first hit, from the low-priority worker. Cost: one metadata write per distinct tile per session; acceptable vs. the flash-wear
  concern that made the old code avoid mtime writes.

### 4. Concurrency between processes (two apps, e.g. tracker in background + another app in front)

- Writes are atomic: write `name.<guid>.tmp`, then `File.Move` to the final name (SL `Move` does not overwrite: if the target appeared meanwhile,
  delete the temp, because content for a key is deterministic). Readers never see a partial file. `*.tmp` files are ignored by `List()` and swept
  when older than an hour.
- A file deleted by another process between index check and open = ordinary miss (existing code path).
- Eviction may be run by any process; the cap counts ALL files in the folder, so the limit is for the shared cache as a whole. Deleting an already
  deleted file is swallowed. Within one process `_lock` and `_reading` stay as they are.
- Two processes rendering the same tile at once is harmless (identical output, first move wins).

### 5. Cache-size setting

`settings.ini` (atomic write, re-read at most every ~30 s or when its mtime changes, and on every eviction check). `CacheSizeSettings.Load/Save` get
the same signature but delegate to the active store (LocalSettings when private). Semantics shown in the UI: "limit is shared with all apps using this
cache". `ClearAll` in shared mode needs a confirmation that says other apps lose their cache too.

### 6. Host requirements (go into the control's README checklist)

- `WMAppManifest.xml`: `ID_CAP_INTEROPSERVICES` (the tracker already has it). Without it the control silently falls back to the private cache.
- `ID_CAP_INTEROPSERVICES` is accepted by the (now shut down) Store, so distribution is not a constraint. The fallback to the private cache is still
  needed for hosts that do not declare the capability.

## Pack format (chosen after the device spike)

One shared cache held in a few large append-only pack files plus a small index, instead of thousands of per-tile files. Why: in Documents a per-tile
open is ~57 ms; a read from an already-open pack is ~0.9 ms. Packs also kill the multi-second folder enumeration (status section shows 31–41 s for the
current caches) and make age-eviction cheap.

Layout in the shared root (`Documents\MapyCzCache\`), one set per cache kind (`src`, `tiles`, `poi`, `poiicon`):
```
<kind>/
    <kind>-000.pak  <kind>-001.pak ...   append-only blobs, target ~16 MB each, declared type .pak
    <kind>.idx                           the index (declared type, e.g. .idx)
```

- **Writing:** append the bytes to the current (newest, not-yet-full) pack, add an index record `key -> (packNo, offset, length, writtenUtc, flags)`. When a
  pack passes the target size, start the next. Variable-length: a tile is stored at its own length, the next tile begins right after — no fixed slots, so a
  10 KB and a 50 KB tile both fit with no waste between them. The last tile may overshoot the target; fine.
- **Reading:** look the key up in the in-memory index, read `length` bytes at `offset` from the pack (kept open, per the spike: `AsStreamForRead` + Seek +
  Read on a cloned stream, or an independent `GetInputStreamAt` per read for concurrency). Keep the few most-recently-used pack streams open (LRU of
  handles). Silverlight does the same with `FileStream`/`Seek`.
- **Index:** per-kind, append-only on disk (new records appended; a key rewritten gets a new record that shadows the old by higher offset/sequence). Loaded
  into memory at start by reading the whole index file once (one open, sequential) — no folder enumeration. A reader with an open index re-reads only the
  bytes appended since its last known length to pick up another process's writes. On load, later records win.
- **Dead space & eviction:** dead bytes (a tile overwritten by a newer record, or expired by age — source tiles, 7-day POI) stay until their whole pack is
  dropped, so waste is bounded by ~one pack (≤16 MB, ~5% of a 320 MB cache). Eviction drops the OLDEST pack: first copy its still-live, still-wanted tiles
  (recent LRU) forward to the current pack and repoint the index, then delete the old pack and compact its index records away. Most tiles in the oldest pack
  are from places the user has left, so the copy-forward volume is small. Caps counted in bytes (sum of pack sizes) against the size setting.
- **Cross-process:** only one writer per kind at a time (hold the current pack open exclusively, or a lock file); a second process that cannot get the
  writer lock just doesn't persist its freshly-fetched tiles that moment (it still renders them) — it is only a cache. Readers open packs shared-read and
  treat published packs as immutable; the append-only index means a reader never sees a half-written record (write the blob+flush, THEN append the index
  record). Eviction (drop/compact) is the risky op across processes — gate it behind the writer lock so only the lock holder evicts.
- **Format sanity:** each pack starts with a small header (magic + format version); the index names its pack files and format version. A version bump = new
  `<kind>-v2` set, old set trimmed. Keys stay the same as today (z/x/y/scale/style for tiles; kind/z/x/y for source; zoom/block/mapset for POI).

Build order for the pack store: (a) `IPackStore` with the index + append + read-at-offset + open-handle LRU, behind `ICacheFileStore` so the four caches
don't change; (b) WinRT impl (RT app) and System.IO impl (Silverlight) sharing the format; (c) eviction/copy-forward; (d) cross-process writer lock +
two-app test. Keep the file-per-tile `WinRtCacheFileStore` as the interim/fallback until the pack store is device-proven.

## Phases (file-per-tile — now the INTERIM path; the pack store above supersedes it)

0. **Device spike (Silverlight, Lumia 1020)** - small test in the existing spike host: create the folder, write/read/Move/Delete/Enumerate, 6000 small
   files; measure vs the StorageFile path (hit read time is in the existing `DiskTileCache` timing line), enumeration time, and what the Files app / USB
   shows. Also run two apps against the folder at once. Decides whether anything below needs rethinking.
1. **Extract `ICacheFileStore` + `WinRtCacheFileStore`**, move both caches onto it, no behaviour change. Verifiable on the RT app with the existing
   hit/miss and timing log lines. Can ride along with the move into MapRender.Engine.
2. **`SystemIoCacheFileStore`** + atomic writes + enumeration-based reconcile + version-in-path + mtime recency + `Touch`. (The WinRT store keeps its
   index file and ledger; the System.IO store does not need them.)
3. **Settings file**, `MapOptions.CacheLocation/CacheRoot`, `Auto` probe + fallback, `Map.CacheInfo`, Settings page wording (shared warning, location).
4. **Two-app test** (tracker + another host): shared hits, eviction, clear, version coexistence, one app without the capability.

## Open points

- RT app: stays private. Whether an RT manifest can get an equivalent capability, and whether `System.IO` is truly absent there, is unverified (no
  use in the code base; confirm when phase 1 is built).
- Hard-coded `C:\Data\Users\Public\Documents` (from the tracker); allow override via `CacheRoot`.
- Thousands of tiles are visible to the user in Documents (MTP/Files). If that is annoying: fewer, bigger files (pack per data tile block) - not
  planned.
- POI caches are shared too (decision 2026-11-21). `PoiGridCache`: `PoiCache\`, key zoom/block/mapset, `.poi`, max age 7 days, 300 entries.
  `PoiIconCache`: `PoiIconCache\`, key iconId+scale, `.png` plus a catalog file, 200 entries. Same shape as the tile caches (own `_index.tsv`,
  LocalFolder, `.AsTask().Result`), so they move onto `ICacheFileStore` in phase 1 and follow the same rules: atomic writes, in-memory index from
  `List()`, age = mtime. In the shared folder they become `PoiGrid\` and `PoiIcons\`. Their caps are fixed counts today (not multiplied by the size
  setting); keep that, counted over all files in the folder. The icon catalog is one file rewritten as a whole: needs the atomic write, and
  last-writer-wins is fine (it is re-fetchable). If the `.poi` format has a version, put it in the folder name like the rendered tiles
  (check when implementing).
- Eviction fairness: an app with a bigger multiplier simply wins (the setting is shared, so this should not occur; revisit if per-app settings appear).
