#include "pch.h"
#include "SqliteVfs.h"
#include <thread>
#include <chrono>

// SQLite is built with SQLITE_OS_OTHER=1 (the stock Win32 VFS in 3.54 no longer supports WinRT), so this file IS its operating-system layer: it
// registers one VFS, "spikevfs", whose files are backed by either plain Win32 calls (LocalFolder only) or a WinRT IRandomAccessStream (any folder
// the broker gives us, e.g. the Documents library). The benchmark runs a single connection with locking_mode=EXCLUSIVE, journal_mode=MEMORY and
// temp_store=MEMORY (compile-time), so only the main database file is ever opened: no locks, no journal and no temp files are needed.

using namespace Windows::Storage;
using namespace Windows::Storage::Streams;
using namespace Microsoft::WRL;

namespace SqliteSpike
{
    OpenTarget g_target;
    std::map<std::string, OpenTarget> g_targets;
    std::mutex g_targetsMutex;

    static OpenTarget FindTarget(const char* name)
    {
        std::lock_guard<std::mutex> g(g_targetsMutex);
        std::map<std::string, OpenTarget>::const_iterator it = g_targets.find(name ? name : "");
        return it != g_targets.end() ? it->second : g_target;
    }

    template<typename T> static T Await(Windows::Foundation::IAsyncOperation<T>^ op) { return concurrency::create_task(op).get(); }
    template<typename T, typename P> static T Await(Windows::Foundation::IAsyncOperationWithProgress<T, P>^ op) { return concurrency::create_task(op).get(); }
    static void Await(Windows::Foundation::IAsyncAction^ a) { concurrency::create_task(a).get(); }

    static unsigned char* BufferPtr(IBuffer^ b)
    {
        ComPtr<IUnknown> unk(reinterpret_cast<IUnknown*>(b));
        ComPtr< ::IBufferByteAccess> access;
        unk.As(&access);
        unsigned char* p = nullptr;
        access->Buffer(&p);
        return p;
    }

    class Backend
    {
    public:
        virtual ~Backend() {}
        virtual int Read(sqlite3_int64 offset, void* p, int n) = 0;          // SQLITE_OK, SQLITE_IOERR_SHORT_READ (rest zero-filled) or an error
        virtual int Write(sqlite3_int64 offset, const void* p, int n) = 0;
        virtual int Truncate(sqlite3_int64 size) = 0;
        virtual int Sync() = 0;
        virtual int Size(sqlite3_int64* out) = 0;
        virtual void Kill() = 0;                                              // release the file behind SQLite's back (see KillAllFiles)
    };

    // ---------------------------------------------------------------- Win32

    class Win32Backend : public Backend
    {
    public:
        explicit Win32Backend(HANDLE h) : h_(h) {}
        ~Win32Backend() { if (h_ != INVALID_HANDLE_VALUE) CloseHandle(h_); }

        int Read(sqlite3_int64 offset, void* p, int n) override
        {
            LARGE_INTEGER li; li.QuadPart = offset;
            if (!SetFilePointerEx(h_, li, nullptr, FILE_BEGIN)) return SQLITE_IOERR_READ;
            char* d = static_cast<char*>(p);
            int total = 0;
            while (total < n)
            {
                DWORD got = 0;
                if (!ReadFile(h_, d + total, n - total, &got, nullptr)) return SQLITE_IOERR_READ;
                if (got == 0) break;
                total += got;
            }
            if (total < n) { memset(d + total, 0, n - total); return SQLITE_IOERR_SHORT_READ; }
            return SQLITE_OK;
        }

        int Write(sqlite3_int64 offset, const void* p, int n) override
        {
            LARGE_INTEGER li; li.QuadPart = offset;
            if (!SetFilePointerEx(h_, li, nullptr, FILE_BEGIN)) return SQLITE_IOERR_WRITE;
            const char* s = static_cast<const char*>(p);
            int total = 0;
            while (total < n)
            {
                DWORD wrote = 0;
                if (!WriteFile(h_, s + total, n - total, &wrote, nullptr) || wrote == 0) return SQLITE_IOERR_WRITE;
                total += wrote;
            }
            return SQLITE_OK;
        }

        int Truncate(sqlite3_int64 size) override
        {
            LARGE_INTEGER li; li.QuadPart = size;
            if (!SetFilePointerEx(h_, li, nullptr, FILE_BEGIN) || !SetEndOfFile(h_)) return SQLITE_IOERR_TRUNCATE;
            return SQLITE_OK;
        }

        int Sync() override { return FlushFileBuffers(h_) ? SQLITE_OK : SQLITE_IOERR_FSYNC; }

        void Kill() override { if (h_ != INVALID_HANDLE_VALUE) { CloseHandle(h_); h_ = INVALID_HANDLE_VALUE; } }

        int Size(sqlite3_int64* out) override
        {
            FILE_STANDARD_INFO info;       // GetFileSizeEx is not available to Store apps; this is
            if (!GetFileInformationByHandleEx(h_, FileStandardInfo, &info, sizeof(info))) return SQLITE_IOERR_FSTAT;
            *out = info.EndOfFile.QuadPart;
            return SQLITE_OK;
        }

    private:
        HANDLE h_;
    };

    // ------------------------------------------------------------- WinRT stream

    class StreamBackend : public Backend
    {
    public:
        explicit StreamBackend(IRandomAccessStream^ s)
            : stream_(s), buf_(ref new Windows::Storage::Streams::Buffer(kCapacity))
        {
            ptr_ = BufferPtr(buf_);
            size_ = stream_->Size;
        }

        ~StreamBackend()
        {
            try { delete stream_; } catch (...) { }
            stream_ = nullptr;
        }

        int Read(sqlite3_int64 offset, void* p, int n) override
        {
            try
            {
                if (static_cast<unsigned long long>(offset) >= size_) { memset(p, 0, n); return SQLITE_IOERR_SHORT_READ; }
                char* d = static_cast<char*>(p);
                int total = 0;
                while (total < n)
                {
                    unsigned chunk = static_cast<unsigned>((std::min)(n - total, static_cast<int>(kCapacity)));
                    stream_->Seek(static_cast<unsigned long long>(offset) + total);
                    IBuffer^ r = Await(stream_->ReadAsync(buf_, chunk, InputStreamOptions::None));
                    unsigned got = r->Length;
                    if (got == 0) break;
                    memcpy(d + total, BufferPtr(r), got);
                    total += got;
                }
                if (total < n) { memset(d + total, 0, n - total); return SQLITE_IOERR_SHORT_READ; }
                return SQLITE_OK;
            }
            catch (...) { return SQLITE_IOERR_READ; }
        }

        int Write(sqlite3_int64 offset, const void* p, int n) override
        {
            try
            {
                unsigned long long off = static_cast<unsigned long long>(offset);
                if (off > size_) { stream_->Size = off; size_ = off; }      // a write past the end first extends the file (zero filled)
                const char* s = static_cast<const char*>(p);
                int total = 0;
                while (total < n)
                {
                    unsigned chunk = static_cast<unsigned>((std::min)(n - total, static_cast<int>(kCapacity)));
                    memcpy(ptr_, s + total, chunk);
                    buf_->Length = chunk;
                    stream_->Seek(off + total);
                    unsigned wrote = Await(stream_->WriteAsync(buf_));
                    if (wrote != chunk) return SQLITE_IOERR_WRITE;
                    total += chunk;
                }
                if (off + n > size_) size_ = off + n;
                return SQLITE_OK;
            }
            catch (...) { return SQLITE_IOERR_WRITE; }
        }

        int Truncate(sqlite3_int64 size) override
        {
            try { stream_->Size = static_cast<unsigned long long>(size); size_ = static_cast<unsigned long long>(size); return SQLITE_OK; }
            catch (...) { return SQLITE_IOERR_TRUNCATE; }
        }

        int Sync() override
        {
            try { Await(stream_->FlushAsync()); return SQLITE_OK; }
            catch (...) { return SQLITE_IOERR_FSYNC; }
        }

        int Size(sqlite3_int64* out) override { *out = static_cast<sqlite3_int64>(size_); return SQLITE_OK; }

        void Kill() override { try { delete stream_; } catch (...) { } stream_ = nullptr; }      // later calls throw on the null stream and report an I/O error

    private:
        static const unsigned kCapacity = 131072;       // one WinRT buffer reused for every read and write (the biggest SQLite page is 65536)
        IRandomAccessStream^ stream_;
        Windows::Storage::Streams::Buffer^ buf_;
        unsigned char* ptr_;
        unsigned long long size_;
    };

    // ------------------------------------------------------------------ VFS

    struct SpikeFile
    {
        sqlite3_file base;
        Backend* be;
    };

    static Backend* BE(sqlite3_file* f) { return reinterpret_cast<SpikeFile*>(f)->be; }

    static std::mutex g_openMutex;
    static std::vector<Backend*> g_open;

    static int xClose(sqlite3_file* f)
    {
        SpikeFile* sf = reinterpret_cast<SpikeFile*>(f);
        {
            std::lock_guard<std::mutex> g(g_openMutex);
            g_open.erase(std::remove(g_open.begin(), g_open.end(), sf->be), g_open.end());
        }
        delete sf->be;
        sf->be = nullptr;
        return SQLITE_OK;
    }
    static int xRead(sqlite3_file* f, void* p, int n, sqlite3_int64 off) { return BE(f)->Read(off, p, n); }
    static int xWrite(sqlite3_file* f, const void* p, int n, sqlite3_int64 off) { return BE(f)->Write(off, p, n); }
    static int xTruncate(sqlite3_file* f, sqlite3_int64 size) { return BE(f)->Truncate(size); }
    static int xSync(sqlite3_file* f, int) { return BE(f)->Sync(); }
    static int xFileSize(sqlite3_file* f, sqlite3_int64* out) { return BE(f)->Size(out); }
    static int xLock(sqlite3_file*, int) { return SQLITE_OK; }
    static int xUnlock(sqlite3_file*, int) { return SQLITE_OK; }
    static int xCheckReservedLock(sqlite3_file*, int* res) { *res = 0; return SQLITE_OK; }
    static int xFileControl(sqlite3_file*, int, void*) { return SQLITE_NOTFOUND; }
    static int xSectorSize(sqlite3_file*) { return 4096; }
    static int xDeviceCharacteristics(sqlite3_file*) { return 0; }

    static const sqlite3_io_methods g_methods =
    {
        1, xClose, xRead, xWrite, xTruncate, xSync, xFileSize, xLock, xUnlock, xCheckReservedLock, xFileControl, xSectorSize, xDeviceCharacteristics
    };

    // (g_open, defined above xClose, holds every open file so KillAllFiles() can drop them all at once.)

    // SQLite names the rollback journal "<db>-journal". It lives next to the database as "<db>.mcjournal" (a file type the manifest declares), through
    // the same back end and in the same folder as the database.
    static bool IsJournalName(const char* z, std::string* base)
    {
        size_t n = z ? strlen(z) : 0;
        if (n > 8 && strcmp(z + n - 8, "-journal") == 0) { if (base) *base = std::string(z, n - 8); return true; }
        return false;
    }

    static OpenTarget JournalTarget(const std::string& dbName)
    {
        OpenTarget t = FindTarget(dbName.c_str());
        if (t.kind == BackendKind::Win32) t.path += L".mcjournal"; else t.name += L".mcjournal";
        t.create = false;            // open the existing journal, or create it when there is none
        return t;
    }

    static bool TargetExists(const OpenTarget& t)
    {
        try
        {
            if (t.kind == BackendKind::Win32)
            {
                HANDLE h = CreateFile2(t.path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, OPEN_EXISTING, nullptr);
                if (h == INVALID_HANDLE_VALUE) return false;
                CloseHandle(h);
                return true;
            }
            Await(t.folder->GetFileAsync(ref new Platform::String(t.name.c_str())));
            return true;
        }
        catch (...) { return false; }
    }

    static int xOpen(sqlite3_vfs*, const char* zName, sqlite3_file* f, int flags, int* pOutFlags)
    {
        SpikeFile* sf = reinterpret_cast<SpikeFile*>(f);
        sf->base.pMethods = nullptr;
        sf->be = nullptr;
        if (!(flags & (SQLITE_OPEN_MAIN_DB | SQLITE_OPEN_MAIN_JOURNAL))) return SQLITE_CANTOPEN;     // no wal, super-journal or temp files

        std::string base;
        OpenTarget tg = (flags & SQLITE_OPEN_MAIN_JOURNAL) && IsJournalName(zName, &base) ? JournalTarget(base) : FindTarget(zName);
        try
        {
            if (tg.kind == BackendKind::Win32)
            {
                HANDLE h = CreateFile2(tg.path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, tg.create ? CREATE_ALWAYS : OPEN_ALWAYS, nullptr);
                if (h == INVALID_HANDLE_VALUE) return SQLITE_CANTOPEN;
                sf->be = new Win32Backend(h);
            }
            else
            {
                Platform::String^ name = ref new Platform::String(tg.name.c_str());
                StorageFile^ file = Await(tg.folder->CreateFileAsync(name, tg.create ? CreationCollisionOption::ReplaceExisting : CreationCollisionOption::OpenIfExists));
                IRandomAccessStream^ s = Await(file->OpenAsync(FileAccessMode::ReadWrite));
                sf->be = new StreamBackend(s);
            }
        }
        catch (...) { return SQLITE_CANTOPEN; }

        { std::lock_guard<std::mutex> g(g_openMutex); g_open.push_back(sf->be); }
        sf->base.pMethods = &g_methods;
        if (pOutFlags) *pOutFlags = flags;
        return SQLITE_OK;
    }

    static int xDelete(sqlite3_vfs*, const char* zName, int)
    {
        std::string base;
        if (IsJournalName(zName, &base)) DeleteTarget(JournalTarget(base));
        return SQLITE_OK;
    }

    // Does a hot journal exist? Only journals are ever asked about (there is no wal).
    static int xAccess(sqlite3_vfs*, const char* zName, int, int* res)
    {
        std::string base;
        *res = IsJournalName(zName, &base) && TargetExists(JournalTarget(base)) ? 1 : 0;
        return SQLITE_OK;
    }

    static int xFullPathname(sqlite3_vfs*, const char* name, int nOut, char* out)
    {
        sqlite3_snprintf(nOut, out, "%s", name);
        return SQLITE_OK;
    }

    static int xRandomness(sqlite3_vfs*, int n, char* out)
    {
        LARGE_INTEGER c; QueryPerformanceCounter(&c);
        unsigned long long x = static_cast<unsigned long long>(c.QuadPart) | 1ULL;
        for (int i = 0; i < n; i++) { x ^= x << 13; x ^= x >> 7; x ^= x << 17; out[i] = static_cast<char>(x & 0xff); }
        return n;
    }

    static int xSleep(sqlite3_vfs*, int micros)
    {
        std::this_thread::sleep_for(std::chrono::microseconds(micros));
        return micros;
    }

    static int xCurrentTimeInt64(sqlite3_vfs*, sqlite3_int64* out)
    {
        FILETIME ft; GetSystemTimeAsFileTime(&ft);
        unsigned long long t = (static_cast<unsigned long long>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime;     // 100 ns since 1601-01-01
        *out = 23058135LL * 8640000LL + static_cast<sqlite3_int64>(t / 10000ULL);                                  // julian-day milliseconds
        return SQLITE_OK;
    }

    static int xCurrentTime(sqlite3_vfs* vfs, double* out)
    {
        sqlite3_int64 ms = 0;
        xCurrentTimeInt64(vfs, &ms);
        *out = ms / 86400000.0;
        return SQLITE_OK;
    }

    static int xGetLastError(sqlite3_vfs*, int, char*) { return 0; }

    void DeleteTarget(const OpenTarget& tg)
    {
        try
        {
            if (tg.kind == BackendKind::Win32) DeleteFileW(tg.path.c_str());
            else
            {
                StorageFile^ f = Await(tg.folder->GetFileAsync(ref new Platform::String(tg.name.c_str())));
                Await(f->DeleteAsync());
            }
        }
        catch (...) { }
    }

    void DeleteTarget() { DeleteTarget(g_target); }

    void DeleteJournalFor(const std::string& dbName) { DeleteTarget(JournalTarget(dbName)); }

    void KillAllFiles()
    {
        std::lock_guard<std::mutex> g(g_openMutex);
        for (size_t i = 0; i < g_open.size(); i++) g_open[i]->Kill();
        g_open.clear();
    }
}

// ---- real mutexes: the amalgamation falls back to no-op mutexes under SQLITE_OS_OTHER; they can be replaced before sqlite3_initialize()
struct sqlite3_mutex { CRITICAL_SECTION cs; };

namespace SqliteSpike
{
    static sqlite3_mutex g_staticMutex[16];

    static int mxInit(void)
    {
        for (int i = 0; i < 16; i++) InitializeCriticalSectionEx(&g_staticMutex[i].cs, 0, 0);
        return SQLITE_OK;
    }
    static int mxEnd(void)
    {
        for (int i = 0; i < 16; i++) DeleteCriticalSection(&g_staticMutex[i].cs);
        return SQLITE_OK;
    }
    static sqlite3_mutex* mxAlloc(int id)
    {
        if (id == SQLITE_MUTEX_FAST || id == SQLITE_MUTEX_RECURSIVE)
        {
            sqlite3_mutex* p = new sqlite3_mutex;
            InitializeCriticalSectionEx(&p->cs, 0, 0);       // a critical section is recursive, which satisfies both kinds
            return p;
        }
        int i = id - 2;                                      // SQLITE_MUTEX_STATIC_MAIN == 2
        return (i >= 0 && i < 16) ? &g_staticMutex[i] : nullptr;
    }
    static void mxFree(sqlite3_mutex* p) { DeleteCriticalSection(&p->cs); delete p; }
    static void mxEnter(sqlite3_mutex* p) { EnterCriticalSection(&p->cs); }
    static int mxTry(sqlite3_mutex* p) { return TryEnterCriticalSection(&p->cs) ? SQLITE_OK : SQLITE_BUSY; }
    static void mxLeave(sqlite3_mutex* p) { LeaveCriticalSection(&p->cs); }

    int InstallRealMutexes()
    {
        static sqlite3_mutex_methods methods = { mxInit, mxEnd, mxAlloc, mxFree, mxEnter, mxTry, mxLeave, nullptr, nullptr };
        sqlite3_shutdown();
        return sqlite3_config(SQLITE_CONFIG_MUTEX, &methods);
    }
}

// The hook SQLite calls (SQLITE_OS_OTHER=1) when it initialises: register the VFS as the default one.
extern "C" int sqlite3_os_init(void)
{
    static sqlite3_vfs vfs =
    {
        2, static_cast<int>(sizeof(SqliteSpike::SpikeFile)), 512, nullptr, "spikevfs", nullptr,
        SqliteSpike::xOpen, SqliteSpike::xDelete, SqliteSpike::xAccess, SqliteSpike::xFullPathname,
        nullptr, nullptr, nullptr, nullptr,
        SqliteSpike::xRandomness, SqliteSpike::xSleep, SqliteSpike::xCurrentTime, SqliteSpike::xGetLastError, SqliteSpike::xCurrentTimeInt64
    };
    return sqlite3_vfs_register(&vfs, 1);
}

extern "C" int sqlite3_os_end(void) { return SQLITE_OK; }
