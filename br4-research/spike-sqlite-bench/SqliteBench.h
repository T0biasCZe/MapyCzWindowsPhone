#pragma once

namespace MapyCzWpSqliteSpike
{
    /// <summary>One progress / result line from the benchmark (called on the benchmark's own thread).</summary>
    public delegate void SqliteBenchLog(Platform::String^ line);

    /// <summary>
    /// Developer spike: how fast is SQLite as the on-disk tile cache of this app, on the real phone? Runs the same cache-like workload (fill with 5-50 KB
    /// blobs, random reads, in-place overwrites, delete+insert churn, mixed read/write, durable single-row commits, a full integrity scan, close + cold reopen)
    /// against several storage back ends: plain Win32 file I/O in LocalFolder (the fast baseline), a WinRT IRandomAccessStream in LocalFolder, and a WinRT
    /// IRandomAccessStream in the Documents library (the only place two apps can share a file). Blocking, minutes long: call from a background thread.
    /// </summary>
    public ref class SqliteBench sealed
    {
    public:
        SqliteBench();

        /// <param name="localFolder">ApplicationData.Current.LocalFolder</param>
        /// <param name="documentsFolder">a writable folder in the Documents library (the shared cache folder), or null to skip those runs</param>
        /// <param name="log">called with every line as it is produced</param>
        /// <returns>the whole report</returns>
        /// <param name="realFiles">cache files whose bytes are used as the row payloads (read into memory first, up to 56 MB); null or empty = random synthetic bytes</param>
        Platform::String^ Run(Windows::Storage::StorageFolder^ localFolder, Windows::Storage::StorageFolder^ documentsFolder,
                              Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ realFiles, SqliteBenchLog^ log);

        /// <summary>
        /// One database file vs one file per kind of cache, on real data: the same dataset (rendered tiles, source tiles, small POI/sprite files in realistic
        /// proportions) and the same operations (fill, hot-set reads, churn, reads while another thread writes, clear one cache, cold reopen) in three layouts:
        /// a single file with 32 KB pages, a single file with 16 KB pages, and three files (rendered 32 KB, source 16 KB, small 4 KB pages).
        /// Runs in <paramref name="documentsFolder"/> (the LocalFolder when null). The three file lists are the payloads, read into memory first.
        /// </summary>
        Platform::String^ RunSplit(Windows::Storage::StorageFolder^ localFolder, Windows::Storage::StorageFolder^ documentsFolder,
                                   Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ renderedFiles,
                                   Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ sourceFiles,
                                   Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ smallFiles, SqliteBenchLog^ log);

        /// <summary>The database half of the read-speed comparison (per-file reads are measured by the caller): stores the given real files in two databases
        /// (rendered 32 KB pages, source 16 KB pages, journal TRUNCATE) in the Documents folder and in the LocalFolder, reopens them cold and times random reads.</summary>
        Platform::String^ ReadSpeed(Windows::Storage::StorageFolder^ localFolder, Windows::Storage::StorageFolder^ documentsFolder,
                                    Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ renderedFiles,
                                    Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ sourceFiles, SqliteBenchLog^ log);
    };
}
