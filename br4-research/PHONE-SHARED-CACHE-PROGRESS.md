# Shared tile cache + Silverlight map control - detailed progress log (written 2026-11-21, end of a long session)

Purpose: everything that happened and was learned, so the work can be resumed after a context compaction. The design doc with the decision tables is
`br4-research/PHONE-SHARED-CACHE-PLAN.md` (section "READ FIRST"); memory entries `shared-cache-documents` and `silverlight-port-feasibility`.
**Nothing from this session is committed.** The user commits themselves (identity `t0biascze`, empty email); never commit unasked.

## 1. The two goals behind all of this

1. **Silverlight port of the map renderer.** The ski tracker (GpxSkiTracker, `C:\Users\user\source\repos\GpxSkiTracker`) must log GPS with the phone locked;
   only a Silverlight 8.1 app can (a WinRT app is suspended). The user wants the map as an EMBEDDABLE CONTROL for other Silverlight projects, as a separate
   project `MapyCzWpSilverlight` that reuses the shared projects (not a source fork), and the control must allow the host to render its OWN layers / custom
   models (not just SetTrack/AddMarker).
2. **One shared on-disk cache** (~290-320 MB) in `Documents\MapyCzCache` for the RT app and the Silverlight apps, instead of 2x. Decisions: label language
   always follows the phone (no `MapOptions` language); POI caches shared too; the Silverlight host stops writing the cache when it is minimised, the RT app
   is always suspended in the background anyway.

## 2. Silverlight port feasibility (measured by compiling, nothing run on a device)

- `MapyCzWpClient` (the SL 8.1 project already in the repo) builds clean with all of `MapRender.Shared` (83 files). Probe library with 102 non-XAML app files +
  `MapRender.D3D` against SharpDX 2.6.3 (`C:\Users\user\source\repos\GpxSkiTracker\packages\SharpDX.2.6.3\Bin\DirectX11_1-WP8-ARM`): all 24 SharpDX files compile.
- Gaps: Direct2D/DirectWrite (D2DTileSink, LabelTextureFactory, DirectWriteGlyphRasterizer ~1.2k lines -> C++ component), `SharpDX.D3DCompiler` (ShaderLibrary,
  HillshadeRenderer -> precompile with fxc or native D3DCompile), `System.Collections.Concurrent` (3 files, shim), one `Windows.Security...` call, `Loc.cs`
  (ResourceLoader). ~30k of ~44k lines carry over; 12.7k lines are XAML/UI-bound (Pages 5.5k, Controls 2.6k, MapView/MapSurface 1.7k, Modules 1.8k,
  Terrain3DHost 0.35k -> DrawingSurface content provider).
- Proposed structure: new shared project `MapRender.Engine` (engine code now inside `MapyCzWpClientRT`, ~18.5k lines without UI), consumed by the RT app and by
  `MapyCzWpSilverlight` (class library) + `MapyCzWpSilverlight.Native` (C++/CX: DrawingSurface provider, D2D tile sink, DirectWrite, D3DCompile). Public API:
  `MapyMapControl`, host pushes GPS (`UpdatePosition`), `Configure(MapOptions)` (cache path, style, memory budget).
- Extensibility (user's requirement): make `IRenderLayer`, `GpuContext`, `FrameInfo`, `SceneInfo`, `RenderLayerBase`, `LayerPass` PUBLIC; host adds layers with
  `Map.AddLayer(layer, pass, order)`; `OverlayModel` already supports markers, lines, custom meshes (even skinned) and models. Needed: `OnDeviceCreated/Lost`,
  `Map.Projection` facade, native `D3DCompile` for custom HLSL, thread contract (SL calls the frame from the render thread -> OverlayModel needs a lock/version).
- Not done: none of this is implemented. Suggested order: move engine to `MapRender.Engine` (RT must still build) -> SL library + native skeleton spike (memory,
  fps, DrawingSurface) -> D2D/DirectWrite natives -> control API.

## 3. Cache location: what was built in the RT app (working tree, device-run once)

- `MapyCzWpClientRT/Modules/Renderer/CacheRoot.cs`: location = Documents library (`KnownFolders.DocumentsLibrary` + `MapyCzCache`) -> same folder by path ->
  fallback `LocalFolder` with the old names (`TileCache`, `SourceTileCache`, `PoiCache`, `PoiIconCache`, extensions `.bin`/`.png`). Write probe. `settings.ini`
  (`cacheSizeMultiplier`). `CacheMigration.cs`: background move of the old LocalFolder files into the shared folder (renames `.bin`->`.mcsrc`, `.png`->`.mcicon`).
  `CacheSizeSettings.cs` keeps the multiplier in `settings.ini`.
- Manifest (RT): `documentsLibrary` capability + `windows.fileTypeAssociation` with `.tile .poi .mcsrc .mcicon .tsv .frpc .ini .mcjournal`.
- It RAN on the device: 4006 source + 1999 rendered tiles were migrated. **This interim must be replaced** (see findings: per-file open in Documents = ~57 ms,
  folder enumeration 33-39 s that blocks the broker). Either default back to LocalFolder or replace with the single-file store.

## 4. Findings (Lumia 1020, measured)

**A. Direct file access to Public\Documents is impossible for both app kinds.**
- RT: Win32 `CreateFile2` / `CreateDirectoryW` -> error 5; `NtCreateFile` (ntdll) -> `0xC0000022` STATUS_ACCESS_DENIED (it DID work in LocalFolder, so the call
  itself is fine - the folder's ACL refuses the AppContainer token; no user-mode call can change that). Microsoft documents that `CreateFile2` from a Store app only
  opens LocalFolder / InstalledLocation.
- Silverlight (`MapyCzWpClient` spike S9, `SpikePage.SharedAcl.cs`): `Directory.CreateDirectory(C:\Data\Users\Public\Documents\SharedCache)` ->
  `UnauthorizedAccessException 0x80070005`, even with `documentsLibrary` (+ fileTypeAssociation) in the appx manifest AND `ID_CAP_INTEROPSERVICES` in
  `WMAppManifest.xml`. The planned ACL trick (add S-1-15-2-1 "ALL APPLICATION PACKAGES" with SetNamedSecurityInfoW) was never reached.
- RT file APIs: `System.IO.File/Directory/FileStream(path)` do not exist in the WP8.1 RT profile (compile error). `GetFileSizeEx` is not available to Store apps
  (use `GetFileInformationByHandleEx(FileStandardInfo)`). `kernel32.dll` is not importable, only `api-ms-win-core-*` API sets (Win32 file I/O via those works in
  LocalFolder).
- Silverlight-as-appx: the generated `AppxManifest.xml` is built from `Package.appxmanifest` (WinRT capabilities); the Silverlight `ID_CAP_*` capabilities
  (location, networking, interop) stay in `WMAppManifest.xml` and BOTH files are used (an earlier claim that WMAppManifest is ignored was wrong and corrected).
  `MapyCzWpClient/Package.appxmanifest` had EMPTY `<Capabilities>`; now `internetClientServer`, `documentsLibrary` (+ `.tmp/.tile` file types, required by APPX1627),
  `location` (same as GpxSkiTracker). `ID_CAP_INTEROPSERVICES` is a real WP8.1 capability (8.1 CommonTypes.xsd). Untested restricted candidates in that schema:
  `ID_CAP_OEMPUBLICDIRECTORY`, `ID_CAP_ENTERPRISE_SHARED_DATA` (no local documentation of what they grant; offered a Silverlight spike S10 to try candidate paths).
- Only the WinRT broker (`KnownFolders.DocumentsLibrary` / `StorageFile`) reaches Documents - from RT and from Silverlight 8.1 (Windows.Storage is available there).
- Publisher cache folder does not exist on WP8.1 (Windows 10 only) and is wiped when disk is low - rejected.

**B. The broker's cost is the per-file OPEN, not the bytes.** Once ONE file is open, Documents ~= LocalFolder:
- per-file StorageFile read in Documents ~57 ms (write 68-212 ms, delete 77 ms); one open pack file: read 0.3-0.9 ms, overwrite 0.5 ms, open once 47 ms.
- The broker SERIALISES: while the interim cache's folder reconcile enumerated 4006 files (33 s), an ordinary `GetFileAsync` of another Documents file took 18.8 s
  and a SQLite open 2.4 s. Reads from an already open stream were not blocked. -> never enumerate per-tile folders, open the cache file(s) once and keep them open.
- Durable flush stalls for 2-10 s on EVERY back end (also Win32): `synchronous=FULL` median 6-13 ms, max 2.0/3.7/6.0/6.6/9.9 s. Never flush on a hot path.
- `DataWriter + StoreAsync + FlushAsync` is a bad write path (median 7, p99 226, max 4476 ms); use `IRandomAccessStream.WriteAsync` with a reused `IBuffer` or
  `AsStream(0)`. A second reader thread on the same file only helps 1.11-1.26x (I/O effectively serialised).

**C. SQLite works through a custom VFS** (SQLite 3.54.1 amalgamation; versions >= 3.4x have NO WinRT VFS, so built with `SQLITE_OS_OTHER=1`).
Synthetic 5-50 KB blobs, Documents, WinRT-stream VFS (128 MB; 4 KB run 32 MB):

| page | read one row (median / p95) | file vs data | commit of 40 rows p95 | notes |
|---|---|---|---|---|
| 64 KB | 0.37 / 0.75 ms | +37 % | 82 ms | |
| 32 KB | 0.41 / 0.90 | +18 % | 58 ms | |
| 16 KB | 0.50 / 0.96 | +10.7 % | 31 ms | steadiest commits |
| 4 KB | 1.03 / 2.2 | +3 % | 58 ms | overflow chains: ~0.11 ms per extra page, base ~0.37 ms |

Win32 VFS in LocalFolder (64 KB): read 0.16 ms, but not shareable. WinRT-stream in Documents ~= in LocalFolder (read 0.38 vs 0.43). Freelist reuse works (600
delete+insert pairs grew the file 2.6 %), `quick_check` ok after churn, every read verified. Delete 128 MB file ~130 ms; cold reopen 6 ms (LocalFolder) / ~40 ms (Documents).

**D. REAL cache entry sizes (histogram run)** - my synthetic assumption was wrong:

| cache | entries | total | median | p90 | max |
|---|---|---|---|---|---|
| rendered tiles | 2000 | 183.8 MB | 88 KB | 163 KB | 411 KB (z17 median 62, z14 130) |
| source `vec` | 2629 | 39.4 MB | 11 KB | 33 KB | 115 KB |
| source `vec30` | 661 | 12.0 MB | 15 KB | 37 KB | 111 KB |
| source `elev` | 578 | 54.5 MB | 93 KB | 149 KB | 287 KB |
| source `sym` | 132 | 0.1 MB | 0.5 KB | 2 KB | 12 KB |
| POI icons | 200 | 0.4 MB | 2 KB | 3 KB | 5 KB |
| POI grid | 292 | (histogram bug fixed afterwards: its index 3rd column is fetched-at, not size) | | | |

Rendered + `elev` rows are larger than any SQLite page <= 64 KB -> always overflow pages; `vec`/`sym`/icons are small. Model: read ~ 0.37 ms + ~0.11 ms per extra
page; space waste grows with page size for big rows. Current leaning: 16-32 KB pages; maybe separate files per cache kind (rendered 32 KB / source 16 KB / small 4-8 KB).

**E. Reliability (user's concern, correct):** the benchmark settings are the WEAKEST: `journal_mode=MEMORY` (no journal on disk -> a crash/kill mid-transaction
can corrupt the database, documented SQLite behaviour), `synchronous=OFF`, no WAL, no temp files (`SQLITE_TEMP_STORE=3`), VFS refuses any file except the main db.
Process kill (OOM, crash) is the realistic threat, power loss second. A rollback journal on disk (`journal_mode=TRUNCATE`, file kept and emptied per commit) makes it
crash-safe even with `synchronous=OFF`. Fallback idea: a "dirty" marker flushed once per session, cleared on clean close (crash -> recreate the cache).

## 5. Recommendation so far (NOT yet decided by the user)

One SQLite database (or one per cache kind) in `Documents\MapyCzCache`, opened once through the WinRT-stream VFS, `synchronous=OFF`, journal on disk if the benchmark
shows the cost is acceptable, batched writes on one background writer thread (one transaction per ~20 tiles / ~1 s), no flush on hot paths. Cross-process: ONE OWNER at
a time - the VFS has no locks, so the exclusive `OpenAsync(ReadWrite)` sharing violation is the lock; treat "busy" as "run without disk cache, retry later". RT app: close on
`Suspending`, reopen on `Resuming`; Silverlight host: close when the control is unloaded / app deactivated. The same native source must also be built as a SILVERLIGHT
component (`ApplicationType` `Windows Phone Silverlight`, like GpxSkiTracker's ProbeD2D projects).

## 6. Code state in the working tree (all uncommitted)

Spikes (temporary, to be removed when the decision is made) - Settings > Diagnostika buttons in the RT app:
- `Platform/Win32IoProbe.cs` (Win32 file I/O vs StorageFile, NtCreateFile, public roots), `Platform/PackFileProbe.cs`, `Platform/PackBenchProbe.cs` (128 MB WinRT pack),
  `Platform/SqliteBenchRunner.cs`, `Platform/CacheSizeHistogram.cs` (+ picks real cache files by kind).
- Native project `MapyCzWpSqliteSpike/` (referenced by `MapyCzWpClientRT.csproj` and `HikeMapy.sln`; adds a `Microsoft.VCLibs.120.00.Phone(.Debug)` framework
  dependency; `sqlite/sqlite3.c` is gitignored -> `sqlite/fetch_sqlite.sh`; build output dirs gitignored). ToolsVersion 12.0, `v120_wp81`, C code always optimised,
  `SQLITE_THREADSAFE=2` (+ real critical-section mutexes installed by `InstallRealMutexes()` via `sqlite3_config`, needed for threads).
  - `SqliteVfs.cpp`: our own SQLite OS layer. Two back ends (Win32 `CreateFile2`, WinRT `IRandomAccessStream`), several databases at once (`g_targets` name -> folder/file),
    rollback journal support (`<db>-journal` -> `<db>.mcjournal` in the same folder; `xAccess` checks existence, `xDelete`), `KillAllFiles()` to simulate a killed process.
  - `SqliteBench.cpp`: `Run(local, docs, realFiles, log)` - synthetic or real-data scenarios (page 4-64 KB, Win32 vs stream, LocalFolder vs Documents).
  - `SqliteSplitBench.cpp`: `RunSplit(...)` - ONE file vs THREE files on real data, now in both `journal_mode` MEMORY and TRUNCATE, plus a crash-recovery test.
- Buttons: 'SQLite benchmark - syntetická data', '... reálná data z cache', '1 soubor vs 3 soubory (reálná data)' (the one to run next), 'Histogram velikostí cache'.
- Silverlight `MapyCzWpClient`: SpikePage S9 (`SpikePage.SharedAcl.cs`), `Log()` also writes to the debugger and `Documents\spike_log.txt`; manifest fixed (see 4A).
- `Properties/WMAppManifest.xml` of MapyCzWpClient got `ID_CAP_INTEROPSERVICES` (harmless).

IMPORTANT workflow note: the user deploys from **VS2015** (Release ARM, path `...Release_ARM.user`). The native project and the RT app must be rebuilt THERE; CLI builds
(`"C:\Program Files (x86)\MSBuild\14.0\Bin\MSBuild.exe" <csproj> /t:Build /p:Configuration=Debug|Release /p:Platform=ARM`) only prove it compiles. Once the user ran a stale
build (the 16/32 KB scenarios were missing from `logspike.txt`) - always check the log for the newest scenario names. `obj\ARM\Release\*.exe` is locked while VS runs.

## 7. NEXT STEP: run the combined benchmark and read it

Button **'Spustit - 1 soubor vs 3 soubory (reálná data)'** (loads ~24 MB rendered + ~24 MB source + all small POI files into RAM first, several minutes; then runs
6 layouts = {one file 32 KB, one file 16 KB, three files 32/16/4 KB} x {journal MEMORY, journal TRUNCATE}, then the crash test for both journal modes). It prints a COMPARISON
block at the end. What to read:
1. disk size vs payload (+ %), fill time, cold reopen, 'clear rendered tiles' time (one file: DELETE leaves the file size; three files: delete the file);
2. read latency per kind (median / p95 / p99 / max), cold reads;
3. commit of 10 evict+store pairs: MEMORY vs TRUNCATE = the cost of the on-disk journal (rendered rows are ~90 KB);
4. rendered reads WHILE another thread stores source tiles: does a commit stall readers when everything is one connection (one file) vs separate connections (three files)?
5. CRASH TEST lines: MEMORY expected to be NOT RECOVERED (or at least risky), TRUNCATE expected RECOVERED. If TRUNCATE is not recovered the journal path in the VFS has a bug
   (check `xAccess`/`xOpen` for `.mcjournal`, the manifest declares the type, hot-journal detection).
The earlier 'reálná data z cache' button (page-size sweep 64/32/16/8/4 KB) has not been run either.

Then: pick page size(s), file layout and journal mode; user decides SQLite vs own pack; build the store behind the four caches' current API (`TryLoad`/`Save`/`GetStats`/`ClearAll`,
LRU via a `ts` column, size cap from the setting; drop `_index.tsv`, `CacheSizeLedger`, folder reconcile, `CacheMigration`, or migrate old files into the db once in the background);
owner handling across processes + a two-app test; a Silverlight build of the native component; the Silverlight map control (section 2); finally remove every spike.

## 8. Reference facts (so they need not be rediscovered)

- Build commands and the `errs.py`-style error filtering: MSBuild output is cp1250 (`iconv -f cp1250 -t utf-8`); Python heredocs with Windows paths break on `\U`/`\x` -
  write patch scripts with the Write tool and use `chr(92)` or raw strings; `small` is a macro in Windows headers (`#define small char`) - do not use it as a variable name.
- Toolchain on this machine: VS2013 (v120) + VS2015 (v140) with ARM cross compilers, WP8.1 SDK; WP8.1 WinRT C++ components need `PlatformToolset v120_wp81`, `ApplicationType
  Windows Phone` 8.1, ToolsVersion 12.0 (works inside MSBuild 14). Silverlight C++ components: `ApplicationType Windows Phone Silverlight` (see GpxSkiTracker ProbeD2D).
- Phone paths: LocalFolder = `C:\Data\Users\DefApps\APPDATA\Local\Packages\<pfn>\LocalState`; public documents = `C:\Data\Users\Public\Documents`.
- The user's tracker saves exports to `Documents\GpxSkiTracker` through the Documents library API first and `System.IO.FileStream` only as a fallback; whether the FileStream
  path ever succeeded on a device is UNKNOWN (open question) - S9 says raw System.IO to Public\Documents is denied.
- Memory budget: the RT app has `TerrainMemoryBudget` (textures 48-320, nodes 200-1200); the benchmark pools use up to ~56 MB of RAM.

---

## RESULTS of the combined benchmark (1 file vs 3 files x journal MEMORY/TRUNCATE + crash test) - run on the Lumia 1020, 2026-11-21

Raw log: `logspike_1vs3.txt` (repo root). Dataset: 104.8 MB real cache data (rendered 24 MB pool, source 24 MB pool, small 4 MB pool, cycled), Documents library, WinRT stream VFS.

| layout | disk | rendered read med/p95 | source read | commit 10 evict+store pairs med/p95 | clear rendered | open all |
|---|---|---|---|---|---|---|
| 1 file 32 KB, MEMORY | +9.7 % | 0.68 / 1.68 | 0.29 | 9.3 / 16.7 | 422 ms, file stays 116 MB | 54 ms |
| 1 file 16 KB, MEMORY | +5.3 % | 0.94 / 2.35 | 0.32 | 9.8 / 19.4 | 735 ms, file stays 111 MB | 51 ms |
| 3 files 32/16/4 KB, MEMORY | +6.6 % | 0.71 / 1.80 | 0.31 | 9.8 / 14.8 | 95 ms, 0 MB left | 222 ms |
| 1 file 32 KB, TRUNCATE | +9.7 % | 0.68 / 1.80 | 0.29 | 9.5 / 15.4 | 528 ms | 274 ms (noise) |
| 1 file 16 KB, TRUNCATE | +5.3 % | 0.90 / 2.39 | 0.33 | 10.3 / 20.0 | 776 ms | 102 ms |
| 3 files, TRUNCATE | +6.6 % | 0.72 / 1.74 | 0.30 | 10.4 / 24.4 | 97 ms, 0 MB left | 306 ms |

* CRASH TEST (open transaction, all handles dropped = killed process): journal MEMORY -> NOT RECOVERED (quick_check: btree corruption); journal TRUNCATE -> RECOVERED, 215/215 rows intact, 0 wrong. The user's reliability concern was right; MEMORY is out.
* TRUNCATE costs: commit about the same (9.5 vs 9.3 ms median), but the evict+store statement inside a transaction goes 1.1 -> 3.6 ms (journals the old pages). A batch of 10 pairs ~45 ms instead of ~21 ms, on a background thread: acceptable.
* Reads while another thread writes source tiles: p99 3.7-8 ms, max 12-35 ms in all layouts except one 187 ms outlier (1 file 32 KB MEMORY). Three files did not clearly help reads, but the writer commit was slower with 3 files (16-17 vs 9-10 ms median) - a bit of broker contention.
* Reopen after the simulated crash with a full quick_check: 3.7 s (so do NOT quick_check at every start; on open just run a cheap query and treat SQLITE_CORRUPT/NOTADB as "delete the file and recreate" - it is a cache).
* Biggest real difference: "clear rendered tiles" = 95 ms and the space really returns with 3 files vs 0.4-0.8 s and a file that never shrinks with 1 file. Also independent corruption domains and per-kind size caps.
* Page size: 32 KB reads rendered ~30 % faster than 16 KB (0.68 vs 0.92 ms) at +4.4 % disk; source tiles do not care (median 12 KB rows).

RECOMMENDATION: SQLite, THREE files (rendered 32 KB pages, source 16 KB, small = POI grid + icons 4 KB), journal_mode=TRUNCATE, synchronous=OFF, one owner process (exclusive open), corruption -> delete + recreate the file. Untested variant: 2 files (small rows merged into the 16 KB source file). Power-loss (not process kill) safety is NOT covered by synchronous=OFF; acceptable for a disposable cache.
NEXT: user confirms; then build the store behind the four caches' API (see NEXT STEP above), remove spikes.

---

## IMPLEMENTED 2026-11-21 (end): all four caches now run on SQLite (built, NOT device-tested)

* Native `MapyCzWpSqliteSpike/TileStore.h/.cpp` (public ref class `TileStore`; the bench classes were removed, copies in `br4-research/spike-sqlite-bench/`): one SQLite file opened once
  through the stream VFS; table `t(k TEXT PK, grp, ts, fe, d BLOB)` + index (grp, ts); journal TRUNCATE, synchronous=OFF, exclusive; batched transactions (16 ops or `Flush`, flushed every 2 s by a timer in `TileDb`);
  per-group LRU trim in `Put(maxEntries)`; `Get(key, minFetchedAt, touch)`; `Clear()` deletes + recreates the file; corrupt file -> delete + recreate; open failure (another app owns it) -> `Open` returns false.
* C#: `Modules/Renderer/TileDb.cs` (3 lazily opened stores: `rendered_v6.mcdb` 32 KB pages, `source.mcdb` 16 KB, `poi.mcdb` 4 KB, in `CacheRoot.Root` = Documents\MapyCzCache or LocalFolder; `CloseAll()` on Suspending in App.xaml.cs).
  `DiskTileCache`, `SourceTileDiskCache`, `PoiGridCache`, `PoiIconCache` rewritten on top (same public API). Removed: `_index.tsv` handling, `CacheSizeLedger`, folder reconcile, all spikes (Win32IoProbe, PackFileProbe, PackBenchProbe, SqliteBenchRunner, CacheSizeHistogram, Diagnostika buttons).
* `CacheMigration` now imports the old file-per-tile caches (LocalFolder TileCache/SourceTileCache/PoiCache/PoiIconCache and the interim Documents layout RenderedTiles\v6, SourceTiles, PoiGrid, PoiIcons) into the databases, oldest first, deleting each file; POI grid blocks are dropped, not imported. Flag `CacheDbMigrationDone` in LocalSettings.
* Manifest: `.mcdb` file type added next to `.mcjournal`. `settings.ini` (cache size multiplier) stays in the shared root.
* Still to do: device test (cold start, import progress, two-app exclusivity), the Silverlight build of the native component + map control, remove the Silverlight S9 spike.
