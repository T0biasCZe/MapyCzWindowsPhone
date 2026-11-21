using System;
using System.Collections.Generic;
using MapyCzWpSqliteSpike;
using MapRender.Label;
using MapRender.Raster;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// Persists rendered tiles - PIXELS *and* their label candidates - so a fresh app launch can show a previously-seen area instantly instead of a
    /// blank/background-only screen. A hit skips TileRenderer.Render entirely (labels were added to the file in v2: before that a hit only supplied pixels
    /// and the whole render still had to run to re-derive the labels - ~1.5 s per tile against a 100% pixel-hit rate).
    ///
    /// Storage: one row per tile in the SQLite database rendered_v{FormatVersion}.mcdb (see <see cref="TileDb"/>, 32 KB pages), keyed
    /// "z_x_y_scaleTenths[styleSuffix]". Plain LRU: Get bumps the row's "last used" clock (batched by the store), Put evicts the least recently used rows
    /// once the cap (500 x the user's cache-size multiplier) is exceeded. Before 2026-11-21 this was one file per tile plus an index file; reading one file
    /// from the shared Documents folder cost ~41 ms (broker round trip) against ~0.8 ms for a row of the open database.
    ///
    /// RLE-compressed 24bpp, not raw 32bpp and not PNG/JPEG: TileRenderer's int[] BGRA output is premultiplied over an always-opaque background, so the
    /// alpha byte is dead weight (dropped on save, reconstituted as 255 on load). The remaining 24bpp goes through SimpleRlePixelCodec (a basic pixel-level
    /// PackBits RLE): SpikePageRT's S10/S11 measured RLE read+decode 11.70 ms/file, faster than raw (14.90) AND lossless; JPEG 80% is smaller but its decode
    /// costs more than it saves. The row's payload is laid out as:
    ///
    ///     [0]        byte  format version (FormatVersion below)
    ///     [1..4]     int32 rleByteCount
    ///     [5..]      RLE pixel bytes, exactly rleByteCount of them
    ///     [..end]    LabelCandidateCodec blob (4-byte zero count if the tile had no labels)
    ///
    /// The explicit rleByteCount is mandatory: SimpleRlePixelCodec.Decode would otherwise walk off the end of the pixels into the label blob.
    /// An unrecognised version byte is a miss, so a stale or corrupt row just gets re-rendered and rewritten. Style changes: clear the rendered cache once
    /// from Settings.
    ///
    /// Every public method blocks on file I/O - callers (RendererModule's background render tasks) are already off the UI thread.
    /// </summary>
    internal static class DiskTileCache
    {
        // 500 x multiplier rows (2026-09-10, explicit request): a rendered tile is cheap to regenerate locally from the source cache, a bigger cache just
        // means fewer regenerations.
        private static int MaxDiskTiles { get { return 500 * MapyCzWpClientRT.Core.CacheSizeSettings.Load(); } }

        /// <summary>Bump on any incompatible change to the payload layout described above. v1 was a bare RLE blob, v2 added the header + label blob.</summary>
        private const byte FormatVersion = 6;     // 3: route offsets/dy now count bool and ulong attributes (old tiles have them baked in wrong)

        /// <summary>version byte + int32 rleByteCount.</summary>
        private const int HeaderBytes = 1 + 4;

        /// <summary>"v6": names the database file (rendered_v6.mcdb) and the old file-per-tile folder, so apps built with different library versions keep
        /// their tiles apart instead of overwriting each other's.</summary>
        internal static string VersionFolder { get { return "v" + FormatVersion; } }

        // Batched hit/miss summary - one line every StatsLogEvery lookups rather than one per tile.
        private const int StatsLogEvery = 40;
        private static readonly object _statsLock = new object();
        private static int _statsHits;
        private static int _statsMisses;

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

        // Cumulative per-hit timing (database read vs RLE decode + pixel expand), read by RendererModule's startup summary line.
        private static long _readTicks, _decodeTicks;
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

        /// <summary>Whether the tile is cached (an index lookup in the database, the payload is not read) - so its source data need not be downloaded ahead.</summary>
        public static bool Contains(int z, int x, int y, double scale, string styleSuffix = null)
        {
            TileStore store = TileDb.Get(StoreKind.Rendered);
            return store != null && store.Contains(Key(z, x, y, scale, styleSuffix));
        }

        /// <summary>Tries to load a previously-rendered tile. Returns null on any miss or failure (no such row, unrecognised format version, decode failure) -
        /// callers treat a null exactly like "not cached".
        ///
        /// <paramref name="labels"/> comes back null on a miss. On a hit it is non-null (possibly an empty list, for a tile that rendered no labels) - but the
        /// caller must still tolerate a null-with-pixels result, so that a truncated row degrades to the old pixels-only behaviour instead of silently
        /// dropping every label on that tile.</summary>
        public static int[] TryLoad(int z, int x, int y, double scale, int expectedTileSize,
                                    out List<LabelCandidate> labels, string styleSuffix = null)
        {
            labels = null;
            string key = Key(z, x, y, scale, styleSuffix);
            TileStore store = TileDb.Get(StoreKind.Rendered);
            if (store == null) { RecordLookup(hit: false); return null; }

            try
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                byte[] raw = store.Get(key, 0, true);
                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                System.Threading.Interlocked.Add(ref _readTicks, t1 - t0);
                if (raw == null) { RecordLookup(hit: false); return null; }

                // Header sanity, all treated as a plain miss (the row gets rewritten on the re-render that follows).
                if (raw.Length < HeaderBytes || raw[0] != FormatVersion)
                {
                    store.Delete(key);
                    RecordLookup(hit: false);
                    return null;
                }
                int rleByteCount = BitConverter.ToInt32(raw, 1);
                if (rleByteCount < 0 || HeaderBytes + rleByteCount > raw.Length)
                {
                    store.Delete(key);
                    RecordLookup(hit: false);
                    return null;
                }

                int pixelCount = expectedTileSize * expectedTileSize;
                // Decode throws (caught below) if the pixel count doesn't work out. The offset/count overload is required: the 2-arg one would keep decoding
                // past the pixels and into the label blob.
                byte[] rgb = SimpleRlePixelCodec.Decode(raw, HeaderBytes, rleByteCount, pixelCount);

                // Deliberately NOT inside the same try as the pixels: a label-blob problem shouldn't throw away perfectly good pixels.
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
                    // Reconstitute the dropped alpha byte as 255: always exactly right, never an approximation (see the class comment).
                    pixels[i] = unchecked((int)0xFF000000) | (rgb[p + 2] << 16) | (rgb[p + 1] << 8) | rgb[p];
                }

                System.Threading.Interlocked.Add(ref _decodeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t1);
                RecordLookup(hit: true);
                return pixels;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[DiskTileCache] load failed for " + key + " - " + ex);
                labels = null; // never hand back labels alongside a failed load
                try { store.Delete(key); } catch (Exception) { }
                RecordLookup(hit: false);
                return null;
            }
        }

        /// <summary>Saves a freshly-rendered tile's pixels AND its label candidates, evicting the least recently used rows once the cap is exceeded.
        /// Callers don't wait on this (RenderTileAsync fires it after already queuing the tile's UI-thread display) - it's a pure background optimisation.
        ///
        /// One row for both, not two: separately-keyed rows could drift out of sync (pixels present, labels missing or from an older render). One row is
        /// atomically consistent - a tile is either cached or it isn't.
        ///
        /// <paramref name="labels"/> must be the RAW list straight out of TileRenderer.Render, before LabelModule hands it to LineAssembler - see
        /// LabelCandidateCodec, which relies on that to skip PartVertexStarts. A null list is fine and stores as "no labels".</summary>
        public static void Save(int z, int x, int y, double scale, int[] pixels, List<LabelCandidate> labels, string styleSuffix = null)
        {
            string key = Key(z, x, y, scale, styleSuffix);
            try
            {
                TileStore store = TileDb.Get(StoreKind.Rendered);
                if (store == null) return;

                // 32bpp -> 24bpp (drop the always-255 alpha byte) -> RLE. One pass: B, G, R are the low three bytes of each 0xAARRGGBB int.
                var rgb = new byte[pixels.Length * 3];
                for (int i = 0, o = 0; i < pixels.Length; i++, o += 3)
                {
                    int p = pixels[i];
                    rgb[o] = (byte)p;
                    rgb[o + 1] = (byte)(p >> 8);
                    rgb[o + 2] = (byte)(p >> 16);
                }

                byte[] encoded = SimpleRlePixelCodec.Encode(rgb, pixels.Length);
                byte[] labelBlob = LabelCandidateCodec.Write(labels);

                var payload = new byte[HeaderBytes + encoded.Length + labelBlob.Length];
                payload[0] = FormatVersion;
                BitConverter.GetBytes(encoded.Length).CopyTo(payload, 1);
                Buffer.BlockCopy(encoded, 0, payload, HeaderBytes, encoded.Length);
                Buffer.BlockCopy(labelBlob, 0, payload, HeaderBytes + encoded.Length, labelBlob.Length);

                store.Put(key, 0, DateTime.UtcNow.Ticks, payload, MaxDiskTiles);
            }
            catch
            {
                // Disk cache is a pure optimisation - a failed write just means this tile isn't available for an instant preview next launch.
            }
        }

        /// <summary>Wipes the whole rendered cache (the database file is deleted and recreated, which also gives the disk space back). Called when the user
        /// changes the tile render scale (PHONE-TILE-SCALE-PLAN.md): scale is baked into each key, so old rows would otherwise be unreachable dead weight.</summary>
        public static void ClearAll()
        {
            try
            {
                TileStore store = TileDb.Get(StoreKind.Rendered);
                if (store != null) store.Clear();
            }
            catch
            {
                // Best-effort.
            }
        }

        /// <summary>Entry count + total payload bytes, for the Settings page's cache display (kept in memory by the store, no I/O).</summary>
        public static void GetStats(out int count, out long totalBytes)
        {
            count = 0;
            totalBytes = 0;
            TileStore store = TileDb.Get(StoreKind.Rendered);
            if (store == null) return;
            count = store.Count;
            totalBytes = store.Bytes;
        }
    }
}
