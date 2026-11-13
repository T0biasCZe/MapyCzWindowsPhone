using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Windows.Storage;
using MapRender.Label;
using MapRender.Raster;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// Persists rendered tiles - PIXELS *and* their label candidates - to
    /// Windows.Storage.ApplicationData.LocalFolder\TileCache, so a fresh app launch can show a
    /// previously-seen area instantly instead of a blank/background-only screen.
    ///
    /// Labels were added to this file in v2 (2026-09-11, br4-research/PHONE-LABEL-DISK-CACHE-PLAN.md)
    /// and that is the whole point of the cache now. Before it, a hit only supplied pixels, so
    /// RendererModule still had to run TileRenderer.Render in full just to re-derive the labels -
    /// source .br4 fetch (possibly a live HTTP GET), Br4 parse, feature grouping, a whole
    /// raster-background fetch/PNG-decode/blit that was then thrown away, and the entire feature
    /// walk - measured at ~1.5s per tile against a 100% pixel-hit rate, i.e. the cache was saving
    /// almost nothing. With the labels stored too, a hit skips Render entirely.
    ///
    /// Deliberately simpler than tilecachelogic.md's frequency+recency hybrid: this is a
    /// single-device on-disk cache with its own dedicated folder (not a shared localStorage
    /// budget under memory pressure from other browser tabs), so plain LRU - tracked via a small
    /// in-memory index of last-used ticks, NOT file mtimes (rewriting a tile's pixel bytes just
    /// to bump a timestamp on every pan-back would be real, pointless flash wear) - is enough to
    /// keep the on-disk tile count capped.
    ///
    /// RLE-compressed 24bpp, not raw 32bpp and not PNG/JPEG: TileRenderer's int[] BGRA output is
    /// premultiplied over an always-opaque background (PixelBuffer.Clear/BlendPixel's "src over
    /// premultiplied-dst" math forces every final pixel's alpha to 255, always - see PixelBuffer
    /// for the proof), so the alpha byte is dead weight, dropped here on both save and load
    /// (Save packs to 24bpp before writing; TryLoad reconstitutes alpha=255 after reading).
    /// The remaining 24bpp is then run through SimpleRlePixelCodec (MapRender.Shared/Raster - a
    /// deliberately basic pixel-level PackBits RLE) rather than a real image codec: SpikePageRT's
    /// S10/S11 spikes measured real numbers on-device before this was chosen over PNG/JPEG -
    /// JPEG 80% compresses smaller (4.3% of raw vs RLE's 12.9%) but its own decode CPU cost more
    /// than erases the disk-read saving (S11: JPEG read+decode 16.15ms/file, SLOWER than reading
    /// raw uncompressed at 14.90ms; RLE read+decode 11.70ms/file, faster than raw AND lossless).
    /// Each file is named "z_x_y_scaleTenths.tile" and laid out as:
    ///
    ///     [0]        byte  format version (FormatVersion below)
    ///     [1..4]     int32 rleByteCount
    ///     [5..]      RLE pixel bytes, exactly rleByteCount of them
    ///     [..end]    LabelCandidateCodec blob (4-byte zero count if the tile had no labels)
    ///
    /// The explicit rleByteCount is mandatory, not defensive padding: SimpleRlePixelCodec's
    /// original Decode runs `while (i &lt; encoded.Length)`, so without a length it would walk
    /// straight off the end of the pixels and start interpreting the label blob as pixel records.
    /// Hence the offset/count Decode overload this calls.
    ///
    /// No migration path and none needed: an unrecognised version byte is treated as a miss, so
    /// the pre-v2 files already on a device simply miss once, get re-rendered, and get rewritten
    /// in the new format - the same self-healing-cache-miss contract this class has always had
    /// for a corrupt or stale-format file. That contract is also why the file has no style
    /// version in it: style.xml is bundled static content that cannot change at runtime (see
    /// PHONE-LABEL-DISK-CACHE-PLAN.md's "Style staleness" section), and if it ever does change,
    /// clearing the rendered-tile cache once from Settings is the whole fix.
    ///
    /// Every public method blocks synchronously on its WinRT async calls - every caller
    /// (RendererModule.RenderTileAsync's background body, via IBackgroundRunner.Run) is already
    /// off the UI thread, so this is safe and keeps call sites plain-Action-simple instead of
    /// threading async/await through code that doesn't otherwise use it.
    /// </summary>
    internal static class DiskTileCache
    {
        // Raised back to 500 (2026-09-10, explicit request) - RLE-compressed tiles are small on
        // disk (SimpleRlePixelCodec: ~12.9% of raw, see this class's own doc comment), so even
        // 500 of them costs comparatively little space; a rendered pixel tile IS still cheap to
        // regenerate locally if evicted (SourceTileDiskCache keeps the raw source bytes too, no
        // network round trip needed) - this just means fewer regenerations happen at all.
        private static int MaxDiskTiles { get { return 500 * MapyCzWpClientRT.Core.CacheSizeSettings.Load(); } }
        private const string FolderName = "TileCache";
        private const string IndexFileName = "_index.tsv";

        /// <summary>Bump on any incompatible change to the on-disk layout described above.
        /// v1 was a bare RLE blob with no header at all; v2 added the header + label blob.
        /// Old files aren't recognisable as v1 (their first byte is just an RLE header byte,
        /// which can be anything), so version checking is necessarily "is it exactly the
        /// current version?" - anything else is a miss.</summary>
        private const byte FormatVersion = 4;     // 3: route offsets/dy now count bool and ulong attributes (old tiles have them baked in wrong)

        /// <summary>version byte + int32 rleByteCount.</summary>
        private const int HeaderBytes = 1 + 4;

        private static readonly object _lock = new object();
        private static StorageFolder _folder;
        private static Dictionary<string, long> _index; // key -> last-used ticks (UTC)
        private static bool _indexDirty;

        // Byte size of every entry, persisted as the index file's third column - see
        // CacheSizeLedger for why. Guarded by _lock, like _index.
        private static readonly CacheSizeLedger _sizes = new CacheSizeLedger();

        // Keys with a read currently in flight (outside _lock, mid-file-I/O) - EvictIfNeededLocked
        // skips these. Without this, TryLoad's own LRU bump only happens AFTER a successful read
        // (see its own comment), so while a read is in progress that entry's timestamp is still
        // stale and it's a prime eviction candidate - Save() running concurrently on another
        // render thread could delete the very file TryLoad is mid-read on. Caught a real symptom
        // of exactly this (2026-09-11): a burst of AggregateExceptions plus tiles from a previous
        // session falling back to a full re-render, right after raising MaxDiskTiles - a bigger
        // on-disk working set means more previously-cached ("old" by LRU) tiles are simultaneously
        // being read on a cold app launch, which is exactly when this race is most likely to fire.
        private static readonly HashSet<string> _reading = new HashSet<string>();

        // See Save's throttle comment.
        private const int IndexWriteEvery = 16;
        private static int _savesSinceIndexWrite;

        // Batched hit/miss summary - one line every StatsLogEvery lookups rather than one line
        // per tile (the whole point of asking for this at all: this cache alone easily sees
        // dozens of TryLoad calls per pan/zoom, and a line each would just be a different flavor
        // of the exact log spam the "disable perf logging" request was about). Counted, not
        // timed - see RecordLookup's own comment for why.
        private const int StatsLogEvery = 40;
        private static readonly object _statsLock = new object();
        private static int _statsHits;
        private static int _statsMisses;

        /// <summary>Call exactly once per TryLoad outcome (hit or miss, any reason). Flushes a
        /// single "[DiskTileCache] N/M hit" summary line once StatsLogEvery lookups have
        /// accumulated since the last flush, then resets - so the log gets a periodic pulse on
        /// how well the cache is actually doing, never a running commentary on every tile.</summary>
        private static void RecordLookup(bool hit)
        {
            int hits, misses;
            lock (_statsLock)
            {
                if (hit) _statsHits++; else _statsMisses++;
                int total = _statsHits + _statsMisses;
                if (total < StatsLogEvery) return;
                hits = _statsHits;
                misses = _statsMisses;
                _statsHits = 0;
                _statsMisses = 0;
            }
            System.Diagnostics.Debug.WriteLine("[DiskTileCache] " + hits + "/" + (hits + misses) + " hit (last " + (hits + misses) + " lookups)");
        }

        // Cumulative per-hit timing (file read vs RLE decode + pixel expand), read by RendererModule's
        // startup summary line to show where a cache-hit tile spends its time.
        private static long _readTicks, _decodeTicks;
        private static int _missLogged;
        public static void GetHitTiming(out double readMs, out double decodeMs)
        {
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            readMs = System.Threading.Interlocked.Read(ref _readTicks) * f;
            decodeMs = System.Threading.Interlocked.Read(ref _decodeTicks) * f;
        }

        private static string Key(int z, int x, int y, double scale, string styleSuffix)
        {
            int scaleTenths = (int)Math.Round(scale * 10);
            // The style id goes last, and tourist (the original style) has none, so its existing entries stay valid.
            return z + "_" + x + "_" + y + "_" + scaleTenths + (styleSuffix ?? MapRender_StyleSuffix());
        }

        private static string MapRender_StyleSuffix() { return MapyCzWpClientRT.Core.MapStyleSettings.Current.Suffix; }

        private static StorageFolder Folder
        {
            get
            {
                if (_folder == null)
                {
                    _folder = ApplicationData.Current.LocalFolder
                        .CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists)
                        .AsTask().Result;
                }
                return _folder;
            }
        }

        /// <summary>Builds the in-memory key set ONCE per app session, and builds it from an
        /// actual folder enumeration rather than trusting the index file alone. That makes
        /// _index authoritative for "is this tile on disk?", which is what lets TryLoad answer a
        /// miss without touching the file system at all - see its own comment for why that
        /// matters so much here. The index file only supplies the LRU timestamps; a key present
        /// on disk but missing from it (index lost to a crash, or written by an older build)
        /// just starts out with a fresh timestamp instead of being orphaned forever.</summary>
        private static void EnsureIndexLoadedLocked()
        {
            if (_index != null) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _index = new Dictionary<string, long>();

            try
            {
                var file = Folder.GetFileAsync(IndexFileName).AsTask().Result;
                string text = FileIO.ReadTextAsync(file).AsTask().Result;
                foreach (var line in text.Split('\n'))
                {
                    // key \t last-used-ticks [\t size-bytes]. The size column was added
                    // 2026-11-12; two-column lines from older builds still load, their size is
                    // measured once by BackfillSizes.
                    var parts = line.Trim().Split('\t');
                    long ticks, size;
                    if (parts.Length >= 2 && long.TryParse(parts[1], out ticks))
                    {
                        _index[parts[0]] = ticks;
                        if (parts.Length >= 3 && long.TryParse(parts[2], out size)) _sizes.Set(parts[0], size);
                    }
                }
            }
            catch
            {
                // No index yet (first run) or unreadable - the background reconcile fills it from
                // the folder, so the worst case is a few early misses that simply re-render.
            }

            System.Diagnostics.Debug.WriteLine("[DiskTileCache] index file read: " + _index.Count + " entries in " +
                                               sw.ElapsedMilliseconds + " ms; folder reconcile continues in background");
            StartReconcile();
        }

        /// <summary>The slow part, moved OFF the lock (same fix SourceTileDiskCache got): enumerating the
        /// whole cache folder with Folder.GetFilesAsync takes ~14 s for ~1000 files on the Lumia 1020, and
        /// it used to run inside the lock on the first lookup, so every map tile waited for it - the
        /// ~20 s of blank map after launch even though every tile was cached. Now lookups use the saved
        /// index file immediately; this pass only adopts files the index does not know about and drops
        /// entries whose file is gone. Only entries stamped before the pass began may be dropped, so a
        /// tile saved or touched mid-pass is never mistaken for a stale one.</summary>
        private static void StartReconcile()
        {
            long startedTicks = DateTime.UtcNow.Ticks;
            System.Threading.Tasks.Task.Run(async () =>
            {
                // Not during the initial map load: the enumeration is heavy file-system work (5+ s here,
                // 11+ s for the source cache) that competes with the tile reads for the same flash and CPU.
                // Nothing needs it urgently - it only repairs an index that is already right in practice.
                // Awaited, NOT .Wait(): blocking a pool thread for 30 s is exactly the starvation this avoids.
                await System.Threading.Tasks.Task.Delay(30000);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var onDisk = new HashSet<string>();
                try
                {
                    foreach (var f in Folder.GetFilesAsync().AsTask().Result)
                    {
                        if (f.Name == IndexFileName) continue;
                        if (!f.Name.EndsWith(".tile", StringComparison.OrdinalIgnoreCase)) continue;
                        onDisk.Add(f.Name.Substring(0, f.Name.Length - ".tile".Length));
                    }
                }
                catch
                {
                    return;   // keep the index file's view: correct-but-imperfect
                }
                long enumerateMs = sw.ElapsedMilliseconds;

                int added = 0, removed = 0;
                lock (_lock)
                {
                    foreach (var key in onDisk)
                    {
                        if (_index.ContainsKey(key)) continue;
                        _index[key] = startedTicks;
                        added++;
                    }
                    var stale = new List<string>();
                    foreach (var kv in _index)
                        if (kv.Value < startedTicks && !onDisk.Contains(kv.Key)) stale.Add(kv.Key);
                    foreach (var key in stale) { _index.Remove(key); _sizes.Remove(key); removed++; }
                    if (added > 0 || removed > 0) _indexDirty = true;
                }

                System.Diagnostics.Debug.WriteLine("[DiskTileCache] background reconcile: " + onDisk.Count + " files on disk, enumerated in " +
                                                   enumerateMs + " ms; +" + added + " orphans, -" + removed + " stale");
                BackfillSizes();
            });
        }

        /// <summary>Measures, ONCE, the size of every indexed entry that has none on record, then
        /// persists the index so it never has to be measured again. Background thread, file I/O
        /// outside the lock - this is the slow per-file property read the Settings page used to
        /// do on every visit (while holding this cache's lock), now paid once per install.</summary>
        private static void BackfillSizes()
        {
            List<string> unknown;
            lock (_lock)
            {
                unknown = new List<string>();
                foreach (var key in _index.Keys) if (!_sizes.Contains(key)) unknown.Add(key);
            }
            if (unknown.Count == 0) return;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var measured = new Dictionary<string, long>();
            foreach (var key in unknown)
            {
                try
                {
                    var file = Folder.GetFileAsync(key + ".tile").AsTask().Result;
                    measured[key] = (long)file.GetBasicPropertiesAsync().AsTask().Result.Size;
                }
                catch
                {
                    // Evicted or missing since the snapshot - nothing to record.
                }
            }

            lock (_lock)
            {
                foreach (var kv in measured)
                    if (_index.ContainsKey(kv.Key) && !_sizes.Contains(kv.Key)) _sizes.Set(kv.Key, kv.Value);
                _indexDirty = true;
                SaveIndexLocked();
            }
            System.Diagnostics.Debug.WriteLine("[DiskTileCache] size backfill: measured " + measured.Count + "/" + unknown.Count +
                                               " entries in " + sw.ElapsedMilliseconds + " ms (one-off)");
        }

        private static void SaveIndexLocked()
        {
            if (!_indexDirty) return;
            try
            {
                var sb = new System.Text.StringBuilder();
                foreach (var kv in _index)
                {
                    sb.Append(kv.Key).Append('\t').Append(kv.Value);
                    long size;
                    if (_sizes.TryGet(kv.Key, out size)) sb.Append('\t').Append(size);
                    sb.Append('\n');
                }
                var file = Folder.CreateFileAsync(IndexFileName, CreationCollisionOption.ReplaceExisting).AsTask().Result;
                FileIO.WriteTextAsync(file, sb.ToString()).AsTask().Wait();
                _indexDirty = false;
            }
            catch
            {
                // Best-effort - a stale/unwritten index just means slightly worse eviction
                // choices next launch, not corruption (pixel files are independent of it).
            }
        }

        /// <summary>Tries to load a previously-rendered tile from disk. Returns null on any miss
        /// or failure (no such file yet, unrecognised format version, decode failure, I/O error) -
        /// callers already treat a null exactly like "not cached", so this never needs to
        /// distinguish why.
        ///
        /// <paramref name="labels"/> comes back null on a miss. On a hit it is non-null (possibly
        /// an empty list, for a tile that genuinely rendered no labels) - but the caller must
        /// still tolerate a null-with-pixels result rather than assuming otherwise, so that a
        /// truncated or half-written file degrades to the old pixels-only behaviour instead of
        /// silently dropping every label on that tile.</summary>
        public static int[] TryLoad(int z, int x, int y, double scale, int expectedTileSize,
                                    out List<LabelCandidate> labels, string styleSuffix = null)
        {
            labels = null;
            string key = Key(z, x, y, scale, styleSuffix);

            // Miss check FIRST, against the in-memory index, with no file system call. This is
            // not a micro-optimization: StorageFolder.GetFileAsync THROWS on a missing file, and
            // a thrown+caught exception per miss is brutally expensive on this platform (with a
            // debugger attached especially). The first build of this cache did exactly that and
            // showed up as ~29 extra first-chance AggregateExceptions in l1020perflog11.txt -
            // one per tile - on top of every tile still being re-rendered anyway.
            lock (_lock)
            {
                EnsureIndexLoadedLocked();
                if (!_index.ContainsKey(key))
                {
                    if (_missLogged < 12)
                    {
                        _missLogged++;
                        // Why did it miss? Same tile cached at ANOTHER scale (settings changed), or not cached at all.
                        string prefix = key.Substring(0, key.LastIndexOf('_') + 1);
                        string other = null;
                        foreach (var k in _index.Keys) if (k.StartsWith(prefix, StringComparison.Ordinal)) { other = k; break; }
                        System.Diagnostics.Debug.WriteLine("[DiskTileCache] MISS " + key + " (index " + _index.Count + " entries, cap " + MaxDiskTiles +
                                                           "; same tile at another scale: " + (other ?? "none") + ")");
                    }
                    RecordLookup(hit: false);
                    return null;
                }
                _reading.Add(key); // see this field's own doc comment - protects the file from a concurrent Save()'s eviction while this read is in flight
            }

            try
            {
                // Deliberately OUTSIDE the lock: each tile has its own file, so concurrent reads
                // can't collide, and holding a single global lock across a flash read would
                // serialize the render threads against each other for no reason.
                byte[] raw;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                var file = Folder.GetFileAsync(key + ".tile").AsTask().Result;
                using (var stream = file.OpenReadAsync().AsTask().Result)
                using (var reader = new BinaryReader(stream.AsStreamForRead()))
                    raw = reader.ReadBytes((int)stream.Size);
                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                System.Threading.Interlocked.Add(ref _readTicks, t1 - t0);

                // Header sanity, all treated as a plain miss (the file gets rewritten on the
                // re-render that follows). A pre-v2 file lands here and is rejected on the
                // version byte, which is exactly the intended self-healing path.
                if (raw.Length < HeaderBytes || raw[0] != FormatVersion)
                {
                    lock (_lock) { _index.Remove(key); _sizes.Remove(key); }
                    RecordLookup(hit: false);
                    return null;
                }
                int rleByteCount = BitConverter.ToInt32(raw, 1);
                if (rleByteCount < 0 || HeaderBytes + rleByteCount > raw.Length)
                {
                    lock (_lock) { _index.Remove(key); _sizes.Remove(key); }
                    RecordLookup(hit: false);
                    return null;
                }

                int pixelCount = expectedTileSize * expectedTileSize;
                // Decode throws (caught below) if the pixel count doesn't work out - the same
                // "corrupt/stale-format file -> treat as a miss" contract this cache has always
                // had, just enforced by the codec now instead of a fixed-length pre-check. The
                // offset/count overload is required here: the 2-arg one would keep decoding past
                // the pixels and into the label blob (see this class's own format comment).
                byte[] rgb = SimpleRlePixelCodec.Decode(raw, HeaderBytes, rleByteCount, pixelCount);

                // Deliberately NOT inside the same try as the pixels: a label-blob problem
                // shouldn't throw away perfectly good pixels. Worst case the caller gets a
                // pixels-only hit and re-derives the labels the slow way, which is exactly the
                // pre-v2 behaviour rather than a regression.
                int labelOffset = HeaderBytes + rleByteCount;
                try
                {
                    labels = LabelCandidateCodec.Read(raw, labelOffset, raw.Length - labelOffset);
                }
                catch (Exception labelEx)
                {
                    System.Diagnostics.Debug.WriteLine("[DiskTileCache] label decode failed for " + key + " - " + labelEx.Message);
                    labels = null;
                }

                var pixels = new int[pixelCount];
                for (int i = 0; i < pixelCount; i++)
                {
                    int p = i * 3;
                    // Reconstitute the dropped alpha byte as 255 - see this class's own doc
                    // comment for why that's always exactly right, never an approximation.
                    pixels[i] = unchecked((int)0xFF000000) | (rgb[p + 2] << 16) | (rgb[p + 1] << 8) | rgb[p];
                }

                System.Threading.Interlocked.Add(ref _decodeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t1);
                lock (_lock)
                {
                    _index[key] = DateTime.UtcNow.Ticks;
                    _indexDirty = true;
                }
                RecordLookup(hit: true);
                return pixels;
            }
            catch (Exception ex)
            {
                // Logged with the real exception now (2026-09-11) - a bare debugger first-chance
                // "AggregateException" notice carries no detail (FileNotFound from a genuine miss
                // race vs. an actual decode/corruption failure look identical there). Index said
                // the file was there but reading/decoding it failed either way - drop the entry so
                // the next lookup misses cheaply instead of throwing here again.
                System.Diagnostics.Debug.WriteLine("[DiskTileCache] load failed for " + key + " - " + ex);
                labels = null; // never hand back labels alongside a failed load
                lock (_lock) { _index.Remove(key); _sizes.Remove(key); }
                RecordLookup(hit: false);
                return null;
            }
            finally
            {
                lock (_lock) { _reading.Remove(key); }
            }
        }

        /// <summary>Saves a freshly-rendered tile's pixels AND its label candidates to disk,
        /// evicting the least-recently-used disk entries once the cap is exceeded. Callers don't
        /// wait on this (RenderTileAsync fires it after already queuing the tile's UI-thread
        /// display) - it's a pure background optimization, never on the critical path to a tile
        /// showing up.
        ///
        /// One file for both, not two: separately-keyed files could drift out of sync (pixels
        /// present, labels missing or from an older render), which is a whole class of
        /// half-cached-tile bug. One file is atomically consistent - a tile is either cached or
        /// it isn't.
        ///
        /// <paramref name="labels"/> must be the RAW list straight out of TileRenderer.Render,
        /// before LabelModule hands it to LineAssembler - see LabelCandidateCodec, which relies
        /// on that to skip PartVertexStarts. A null list is fine and stores as "no labels".</summary>
        public static void Save(int z, int x, int y, double scale, int[] pixels, List<LabelCandidate> labels, string styleSuffix = null)
        {
            string key = Key(z, x, y, scale, styleSuffix);
            try
            {
                // 32bpp -> 24bpp (drop the always-255 alpha byte) -> RLE. Same packing S10/S11's
                // spike helper used, kept in sync deliberately - see this class's own doc comment.
                var bgra = new byte[pixels.Length * 4];
                Buffer.BlockCopy(pixels, 0, bgra, 0, bgra.Length);

                var rgb = new byte[pixels.Length * 3];
                for (int i = 0; i < pixels.Length; i++)
                {
                    rgb[i * 3] = bgra[i * 4];
                    rgb[i * 3 + 1] = bgra[i * 4 + 1];
                    rgb[i * 3 + 2] = bgra[i * 4 + 2];
                }

                byte[] encoded = SimpleRlePixelCodec.Encode(rgb, pixels.Length);
                byte[] labelBlob = LabelCandidateCodec.Write(labels);

                // File write outside the lock, same reasoning as TryLoad's read - distinct
                // filenames, no collision, and no reason to stall the other render thread.
                var file = Folder.CreateFileAsync(key + ".tile", CreationCollisionOption.ReplaceExisting).AsTask().Result;
                using (var stream = file.OpenAsync(FileAccessMode.ReadWrite).AsTask().Result)
                using (var writer = new BinaryWriter(stream.AsStreamForWrite()))
                {
                    writer.Write(FormatVersion);
                    writer.Write(encoded.Length);
                    writer.Write(encoded);
                    writer.Write(labelBlob);
                    writer.Flush();
                }

                lock (_lock)
                {
                    EnsureIndexLoadedLocked();
                    _index[key] = DateTime.UtcNow.Ticks;
                    _sizes.Set(key, HeaderBytes + encoded.Length + labelBlob.Length);   // exactly what was written above
                    _indexDirty = true;
                    EvictIfNeededLocked();

                    // Index rewrite is throttled rather than done per tile: it's pure LRU
                    // bookkeeping, and EnsureIndexLoadedLocked rebuilds the key set from the
                    // folder anyway, so losing the newest few timestamps to a kill costs only
                    // eviction accuracy, never correctness or a re-render.
                    if (++_savesSinceIndexWrite >= IndexWriteEvery)
                    {
                        _savesSinceIndexWrite = 0;
                        SaveIndexLocked();
                    }
                }
            }
            catch
            {
                // Disk cache is a pure optimization - a failed write just means this tile isn't
                // available for an instant-preview next launch, nothing more.
            }
        }

        /// <summary>Wipes the whole disk cache. Called when the user changes the tile render
        /// scale (PHONE-TILE-SCALE-PLAN.md): every file on disk was saved at the OLD scale, and
        /// scale is baked into each key's filename, so old files would just become permanently
        /// unreachable dead weight rather than naturally getting evicted/reused under the new
        /// scale's own keys.</summary>
        public static void ClearAll()
        {
            try
            {
                lock (_lock)
                {
                    var files = Folder.GetFilesAsync().AsTask().Result;
                    foreach (var f in files)
                        f.DeleteAsync().AsTask().Wait();
                    _index = new Dictionary<string, long>();
                    _sizes.Clear();
                    _indexDirty = false;
                }
            }
            catch
            {
                // Best-effort - worst case, old-scale files linger unreachable on disk.
            }
        }

        /// <summary>Entry count + total bytes, for the Settings page's cache display. Answered
        /// from the in-memory index and size ledger - no file-system access at all. It used to
        /// walk every file reading each one's properties (~40 s for a full cache) WHILE HOLDING
        /// this cache's lock, stalling the 2D map's tile lookups for as long as Settings had just
        /// been opened - see CacheSizeLedger. Exact once every entry's size is on record; right
        /// after upgrading from an older index it briefly estimates the not-yet-measured ones.</summary>
        public static void GetStats(out int count, out long totalBytes)
        {
            lock (_lock)
            {
                EnsureIndexLoadedLocked();
                count = _index.Count;
                totalBytes = _sizes.EstimateTotal(_index.Count);
            }
        }

        private static void EvictIfNeededLocked()
        {
            if (_index.Count <= MaxDiskTiles) return;
            // Never pick a key a concurrent TryLoad is currently mid-read on - see _reading's own
            // doc comment. If every over-the-cap entry happens to be in flight, this evicts fewer
            // than needed for one round; the next Save() call tries again, which is fine (the cap
            // is already a soft/best-effort budget, not a hard limit).
            var oldest = _index.Where(kv => !_reading.Contains(kv.Key))
                                .OrderBy(kv => kv.Value)
                                .Take(_index.Count - MaxDiskTiles)
                                .Select(kv => kv.Key)
                                .ToList();
            foreach (var key in oldest)
            {
                try
                {
                    var file = Folder.GetFileAsync(key + ".tile").AsTask().Result;
                    file.DeleteAsync().AsTask().Wait();
                }
                catch
                {
                    // Already gone, or a transient I/O error - either way drop it from the index
                    // below so it isn't retried forever.
                }
                _index.Remove(key);
                _sizes.Remove(key);
            }
        }
    }
}
