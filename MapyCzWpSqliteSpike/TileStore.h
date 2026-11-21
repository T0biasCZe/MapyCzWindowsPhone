#pragma once

namespace MapyCzWpSqliteSpike
{
    /// <summary>
    /// One SQLite database file used as a disk cache of blobs keyed by a string (tiles, POI blocks, icons ...). The file is opened ONCE and kept open
    /// (through a WinRT IRandomAccessStream, so it works in the Documents library, which is the only place two apps can share a file) and is exclusive
    /// while open: a second process that tries to open it gets false from Open (Status says why) and should simply run without that cache.
    ///
    /// Settings that matter (measured on a Lumia 1020, br4-research/PHONE-SHARED-CACHE-PROGRESS.md): rollback journal on disk (journal_mode=TRUNCATE) so a
    /// killed process leaves a consistent file, synchronous=OFF (a durable flush stalls 2-10 s), page size chosen per cache by the caller.
    ///
    /// Eviction is by group: every row belongs to a group (an int chosen by the caller) and <c>Put</c> trims that group to maxEntries rows, oldest
    /// "last used" first. "Last used" is a logical clock bumped by Put and, when asked, by Get (batched, applied with the next commit).
    ///
    /// Writes are batched: Put/Delete run in a transaction that stays open until 16 operations have gathered or Flush/Close is called (the caller calls
    /// Flush from a timer and on suspend), so a commit is paid once per batch. Reads see the uncommitted rows (same connection). A kill loses at most the
    /// open batch (rolled back by SQLite on the next open). A corrupt file (SQLITE_CORRUPT/NOTADB) is deleted and recreated: it is only a cache.
    ///
    /// All methods are thread safe (one internal mutex) and BLOCK on file I/O: call them from background threads only.
    /// </summary>
    public ref class TileStore sealed
    {
    public:
        TileStore();
        virtual ~TileStore();

        /// <param name="folder">where the database file lives (the shared Documents\MapyCzCache folder, or LocalFolder)</param>
        /// <param name="fileName">e.g. "rendered_v6.mcdb" - its extension (and "&lt;name&gt;.mcjournal") must be a declared file type of the app</param>
        /// <param name="pageSize">SQLite page size in bytes, 4096..65536 (only applies to a newly created file)</param>
        /// <param name="cacheKB">size of the SQLite page cache in KB</param>
        /// <returns>false when the file could not be opened (for example another process has it open); Status has the reason</returns>
        bool Open(Windows::Storage::StorageFolder^ folder, Platform::String^ fileName, int pageSize, int cacheKB);

        /// <summary>Commits the open batch and closes the file (releases the exclusive lock). Open can be called again.</summary>
        void Close();

        property bool IsOpen { bool get(); }
        property Platform::String^ Status { Platform::String^ get(); }

        /// <summary>Rows in all groups / payload bytes in all groups.</summary>
        property int Count { int get(); }
        property int64 Bytes { int64 get(); }
        int GroupCount(int group);
        int64 GroupBytes(int group);

        /// <summary>True when a row with this key exists (does not read the payload, does not count as a use).</summary>
        bool Contains(Platform::String^ key);

        /// <summary>The payload, or null when absent or when its fetched-at stamp is below <paramref name="minFetchedAt"/> (0 = any age).
        /// <paramref name="touch"/>: count this read as a use for eviction order.</summary>
        Platform::Array<uint8>^ Get(Platform::String^ key, int64 minFetchedAt, bool touch);

        /// <summary>Inserts or replaces a row, then trims the group to <paramref name="maxEntries"/> rows when that is above 0.</summary>
        void Put(Platform::String^ key, int group, int64 fetchedAt, const Platform::Array<uint8>^ data, int maxEntries);

        /// <summary>Trims a group to <paramref name="maxEntries"/> rows (a lowered cache-size setting).</summary>
        void Trim(int group, int maxEntries);

        void Delete(Platform::String^ key);

        /// <summary>Deletes the whole file and starts an empty one (the fastest way to empty a cache, and it gives the disk space back).</summary>
        void Clear();

        /// <summary>Commits the open batch.</summary>
        void Flush();

    private:
        struct Impl;
        Impl* m;
    };
}
