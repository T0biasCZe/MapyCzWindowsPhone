using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Storage;
using MapRender.Backpack;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// Baťůžek (backpack) persistence - one flat list of favourites, no separate Home/Work slot.
    /// br4-research (Baťůžek plan, 2026-09-13; corrected same day - the old mapy.cz app didn't
    /// have a Home/Work concept either, "Domov"/"Práce" were just ordinary favourites renamed via
    /// the pencil icon, see BackpackRecord.Title's own doc comment and RenameFavorite below).
    ///
    /// Plain single-file TSV in LocalFolder (not a whole StorageFolder-per-entry cache like
    /// DiskTileCache/PoiIconCache - the whole dataset is tens of entries at most, so "read it all,
    /// rewrite it all" is the right level of complexity, same shape SourceTileDiskCache's own
    /// _index.tsv uses for ITS index, just promoted here to be the actual data file). Encoding/
    /// parsing lives in MapRender.Backpack.BackpackCodec so it's testable from Br4Decoder
    /// ("backpacktest") without any Windows.Storage dependency - this class is only the I/O shell
    /// around it.
    ///
    /// Loaded once per app session into a static in-memory list (EnsureLoaded, same "loaded once,
    /// read synchronously after" shape RTTileStore.BundledSpriteNames uses) - every page that
    /// touches favourites (PlacePage's star, BackpackPage's list, RoutePlanPage's start picker)
    /// shares that ONE list, so starring a place on PlacePage is immediately visible if
    /// BackpackPage is opened right after, with no bus message needed (it's the same static state,
    /// not a cross-module view update).
    ///
    /// Reads/writes block on .AsTask().Result - safe only when called off the UI thread. Every
    /// call site in this app wraps its BackpackStore call in Task.Run/IBackgroundRunner.Run, same
    /// discipline as MapyHttpClient/RTImageDecoder.Decode.
    /// </summary>
    public static class BackpackStore
    {
        private const string FileName = "backpack.tsv";

        private static readonly object _lock = new object();
        private static List<BackpackRecord> _records;

        private static void EnsureLoadedLocked()
        {
            if (_records != null) return;
            _records = new List<BackpackRecord>();
            try
            {
                // Enumerate first, THEN GetFileAsync only if it's actually there - GetFileAsync
                // THROWS on a missing file (same trap DiskTileCache's own doc comment already
                // flags), and on the very first run ever (backpack.tsv genuinely doesn't exist
                // yet) that is EVERY session until the first favourite is saved. Real on-device
                // report (2026-09-13): tapping the ✎ pencil - the first BackpackStore access of
                // the session - broke into the debugger on an AggregateException here, reading as
                // a crash even though the old version's catch below would have handled it fine.
                //
                // TryGetItemAsync would be the one-call fix and IS listed in the reference
                // Windows.winmd's string table, but is NOT actually projected onto StorageFolder
                // on this profile (CS1061 confirmed by trying it) - presumably lives on an
                // interface this profile's C# projection doesn't surface. So this uses the same
                // "check an index before touching the filesystem" fix RTTileStore.BundledSpriteNames
                // already applied for its own missing-file case instead.
                bool exists = false;
                foreach (StorageFile f in ApplicationData.Current.LocalFolder.GetFilesAsync().AsTask().Result)
                {
                    if (string.Equals(f.Name, FileName, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
                }
                if (exists)
                {
                    StorageFile file = ApplicationData.Current.LocalFolder.GetFileAsync(FileName).AsTask().Result;
                    string text = FileIO.ReadTextAsync(file).AsTask().Result;
                    _records = BackpackCodec.DecodeAll(text);
                }
            }
            catch
            {
                // Unreadable/corrupted (not "missing" - TryGetItemAsync already covers that
                // without throwing) - start empty, same graceful-miss contract as every other
                // on-disk index in this app.
            }
        }

        private static void SaveLocked()
        {
            try
            {
                StorageFile file = ApplicationData.Current.LocalFolder
                    .CreateFileAsync(FileName, CreationCollisionOption.ReplaceExisting).AsTask().Result;
                FileIO.WriteTextAsync(file, BackpackCodec.EncodeAll(_records)).AsTask().Wait();
            }
            catch
            {
                // Best-effort, same as DiskTileCache.SaveIndexLocked - a failed write here means
                // the star/pin doesn't survive a restart, not a crash.
            }
        }

        /// <summary>Most-recently-starred first - Add prepends, so list order already IS that
        /// order; no separate timestamp field needed.</summary>
        public static List<BackpackRecord> GetFavorites()
        {
            lock (_lock)
            {
                EnsureLoadedLocked();
                return new List<BackpackRecord>(_records);
            }
        }

        public static bool IsFavorite(string source, long poiId)
        {
            lock (_lock)
            {
                EnsureLoadedLocked();
                return _records.Any(r => r.PoiId == poiId && string.Equals(r.Source, source, System.StringComparison.Ordinal));
            }
        }

        /// <summary>Adds a new favourite at the FRONT of the list (see GetFavorites' own doc
        /// comment) - a no-op if this (Source,PoiId) is already starred, so a double-tap race
        /// can't create a duplicate row.</summary>
        public static void AddFavorite(BackpackRecord record)
        {
            lock (_lock)
            {
                EnsureLoadedLocked();
                bool already = _records.Any(r => r.PoiId == record.PoiId &&
                                                  string.Equals(r.Source, record.Source, System.StringComparison.Ordinal));
                if (already) return;
                _records.Insert(0, record);
                SaveLocked();
            }
        }

        public static void RemoveFavorite(string source, long poiId)
        {
            lock (_lock)
            {
                EnsureLoadedLocked();
                _records.RemoveAll(r => r.PoiId == poiId && string.Equals(r.Source, source, System.StringComparison.Ordinal));
                SaveLocked();
            }
        }

        /// <summary>Overwrites a saved place's DISPLAY TITLE - the pencil icon's whole job on
        /// BackpackPage (2026-09-13 correction: this REPLACES the old separate Home/Work slot
        /// concept - "Domov"/"Práce" are just favourites renamed this way, same as the old mapy.cz
        /// app). Subtitle/Lat/Lon/Source/PoiId are untouched, so the place's own context and
        /// identity survive a rename. No-op if the (Source,PoiId) pair isn't actually saved.</summary>
        public static void RenameFavorite(string source, long poiId, string newTitle)
        {
            lock (_lock)
            {
                EnsureLoadedLocked();
                BackpackRecord record = _records.FirstOrDefault(r => r.PoiId == poiId &&
                    string.Equals(r.Source, source, System.StringComparison.Ordinal));
                if (record == null) return;
                record.Title = newTitle ?? "";
                SaveLocked();
            }
        }
    }
}
