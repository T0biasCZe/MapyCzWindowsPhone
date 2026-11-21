#pragma once

#include "sqlite/sqlite3.h"

namespace SqliteSpike
{
    enum class BackendKind
    {
        Win32,      // CreateFile2 / ReadFile / WriteFile on a path (only works inside the app's own LocalFolder)
        Stream      // Windows.Storage IRandomAccessStream on a StorageFile (works in the Documents library too, via the broker)
    };

    /// <summary>What the next sqlite3_open_v2("spike.db") on the "spikevfs" VFS opens. Set by the bench before opening; single-threaded.</summary>
    struct OpenTarget
    {
        BackendKind kind;
        std::wstring path;                              // Win32: full file path
        Windows::Storage::StorageFolder^ folder;        // Stream: folder ...
        std::wstring name;                              // ... and file name
        bool create;                                    // true: start with an empty file (replace); false: open the existing one
    };

    extern OpenTarget g_target;

    /// <summary>Several databases open at the same time: sqlite3_open_v2(name) opens g_targets[name] when it exists, g_target otherwise.</summary>
    extern std::map<std::string, OpenTarget> g_targets;

    /// <summary>Guards g_targets: held while a store registers its target, and by the VFS while it looks one up (stores open files from several threads).</summary>
    extern std::mutex g_targetsMutex;

    /// <summary>Deletes the file a target points at (best effort).</summary>
    void DeleteTarget(const OpenTarget& target);

    /// <summary>Shuts SQLite down and re-initialises it with real (critical section) mutexes, so connections can be used from different threads
    /// (one thread per connection at a time). Needs SQLITE_THREADSAFE=2. Only valid while no connection is open. Returns the sqlite3_config result.</summary>
    int InstallRealMutexes();

    /// <summary>Deletes the file g_target points at (best effort).</summary>
    void DeleteTarget();

    /// <summary>Deletes the rollback-journal file (<name>.mcjournal in the same folder) of the database opened as <paramref name="dbName"/>, if there is one.</summary>
    void DeleteJournalFor(const std::string& dbName);

    /// <summary>Simulates the process being killed: every open database/journal file is closed behind SQLite's back (all later I/O on them fails), so a
    /// transaction that is in flight is neither committed nor rolled back. The sqlite3 connections that used them must be abandoned, not closed.</summary>
    void KillAllFiles();
}
