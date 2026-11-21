#include "pch.h"
#include "SqliteBench.h"
#include "SqliteVfs.h"
#include <stdarg.h>
#include <stdexcept>

using namespace MapyCzWpSqliteSpike;
using namespace SqliteSpike;

namespace
{
    double NowMs()
    {
        static double inv = 0.0;
        LARGE_INTEGER c;
        if (inv == 0.0) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); inv = 1000.0 / static_cast<double>(f.QuadPart); }
        QueryPerformanceCounter(&c);
        return static_cast<double>(c.QuadPart) * inv;
    }

    struct Logger
    {
        SqliteBenchLog^ cb;
        std::string all;

        void Line(const char* fmt, ...)
        {
            char buf[600];
            va_list ap;
            va_start(ap, fmt);
            _vsnprintf_s(buf, sizeof(buf), _TRUNCATE, fmt, ap);
            va_end(ap);
            all += buf;
            all += "\n";
            if (cb != nullptr)
            {
                try
                {
                    std::string s(buf);
                    std::wstring w(s.begin(), s.end());
                    cb->Invoke(ref new Platform::String(w.c_str()));
                }
                catch (...) { }
            }
        }
    };

    std::string Stat(std::vector<double>& v)
    {
        if (v.empty()) return "n=0";
        std::sort(v.begin(), v.end());
        double sum = 0;
        for (size_t i = 0; i < v.size(); i++) sum += v[i];
        size_t n = v.size();
        char b[220];
        _snprintf_s(b, sizeof(b), _TRUNCATE, "n=%u  median %.2f  p95 %.2f  p99 %.2f  max %.1f  avg %.2f ms",
                    static_cast<unsigned>(n), v[n / 2], v[(std::min)(n - 1, static_cast<size_t>(n * 0.95))],
                    v[(std::min)(n - 1, static_cast<size_t>(n * 0.99))], v[n - 1], sum / n);
        return b;
    }

    // Content of a row: derived from (key, generation) so a read can be verified without keeping the data.
    unsigned Seed(int key, int gen) { return static_cast<unsigned>(key) * 2654435761u + static_cast<unsigned>(gen) * 40503u + 12345u; }

    void FillPayload(unsigned char* buf, int len, int key, int gen)
    {
        unsigned seed = Seed(key, gen);
        int nw = len / 4;
        unsigned* w = reinterpret_cast<unsigned*>(buf);
        for (int i = 0; i < nw; i++) w[i] = (seed + static_cast<unsigned>(i)) * 2246822519u;
        for (int i = nw * 4; i < len; i++) buf[i] = static_cast<unsigned char>(seed + i);
    }

    bool Verify(const unsigned char* p, int len, int key, int gen)
    {
        unsigned seed = Seed(key, gen);
        int nw = len / 4;
        if (nw < 1) return true;
        int idx[3] = { 0, nw / 2, nw - 1 };
        for (int k = 0; k < 3; k++)
        {
            unsigned v;
            memcpy(&v, p + idx[k] * 4, 4);
            if (v != (seed + static_cast<unsigned>(idx[k])) * 2246822519u) return false;
        }
        return true;
    }

    // ---- real tile data: files from the app's own caches, read once into memory and used as the row payloads
    struct Pool
    {
        std::vector<std::vector<unsigned char> > e;
        size_t total;
        Pool() : total(0) {}
        const std::vector<unsigned char>& At(int key, int gen) const { return e[(Seed(key, gen) >> 8) % e.size()]; }
    };

    struct Pl { const unsigned char* p; int len; };

    // A new row for <key>: a random pool entry (real data) or random bytes of 5-50 KB (synthetic).
    Pl NewRow(int key, std::mt19937& rng, std::vector<unsigned char>& buf, const Pool* pool)
    {
        Pl r;
        if (pool) { const std::vector<unsigned char>& en = pool->At(key, 0); r.p = &en[0]; r.len = static_cast<int>(en.size()); return r; }
        r.len = 5 * 1024 + static_cast<int>(rng() % (45 * 1024 + 1));
        FillPayload(&buf[0], r.len, key, 0);
        r.p = &buf[0];
        return r;
    }

    // New content for an existing row: another pool entry (any size) or the same-length synthetic bytes.
    Pl Rewrite(int key, int gen, int curLen, std::vector<unsigned char>& buf, const Pool* pool)
    {
        Pl r;
        if (pool) { const std::vector<unsigned char>& en = pool->At(key, gen); r.p = &en[0]; r.len = static_cast<int>(en.size()); return r; }
        FillPayload(&buf[0], curLen, key, gen);
        r.p = &buf[0];
        r.len = curLen;
        return r;
    }

    bool Check(const unsigned char* p, int n, int key, int gen, const Pool* pool)
    {
        if (pool) { const std::vector<unsigned char>& en = pool->At(key, gen); return n == static_cast<int>(en.size()) && memcmp(p, &en[0], n) == 0; }
        return Verify(p, n, key, gen);
    }

    unsigned char* BufPtr(Windows::Storage::Streams::IBuffer^ b)
    {
        Microsoft::WRL::ComPtr<IUnknown> unk(reinterpret_cast<IUnknown*>(b));
        Microsoft::WRL::ComPtr<Windows::Storage::Streams::IBufferByteAccess> access;
        unk.As(&access);
        unsigned char* p = nullptr;
        access->Buffer(&p);
        return p;
    }

    void LoadPool(Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ files, Pool& pool, Logger& lg)
    {
        const size_t cap = 56u * 1024u * 1024u;
        double t0 = NowMs();
        unsigned failed = 0;
        for (unsigned i = 0; i < files->Size && pool.total < cap; i++)
        {
            try
            {
                Windows::Storage::Streams::IBuffer^ b = concurrency::create_task(Windows::Storage::FileIO::ReadBufferAsync(files->GetAt(i))).get();
                unsigned n = b->Length;
                if (n == 0 || n > 1048576) continue;
                const unsigned char* src = BufPtr(b);
                pool.e.push_back(std::vector<unsigned char>(src, src + n));
                pool.total += n;
            }
            catch (...) { failed++; }
            if (i % 300 == 299) lg.Line("  loading real files: %u read, %.1f MB so far (%.0f s)", i + 1, pool.total / 1048576.0, (NowMs() - t0) / 1000.0);
        }
        if (pool.e.empty()) return;
        std::vector<double> sz;
        for (size_t i = 0; i < pool.e.size(); i++) sz.push_back(pool.e[i].size() / 1024.0);
        std::sort(sz.begin(), sz.end());
        lg.Line("real data pool: %u files, %.1f MB, size KB min %.1f  median %.1f  p90 %.1f  max %.1f (read in %.0f s, %u failed)",
                static_cast<unsigned>(pool.e.size()), pool.total / 1048576.0, sz.front(), sz[sz.size() / 2], sz[static_cast<size_t>(sz.size() * 0.9)], sz.back(), (NowMs() - t0) / 1000.0, failed);
    }

    class Stmt
    {
    public:
        Stmt(sqlite3* db, const char* sql) : s_(nullptr)
        {
            if (sqlite3_prepare_v2(db, sql, -1, &s_, nullptr) != SQLITE_OK)
                throw std::runtime_error(std::string("prepare failed: ") + sql + " -> " + sqlite3_errmsg(db));
        }
        ~Stmt() { if (s_) sqlite3_finalize(s_); }
        operator sqlite3_stmt*() const { return s_; }
    private:
        Stmt(const Stmt&);
        Stmt& operator=(const Stmt&);
        sqlite3_stmt* s_;
    };

    class Db
    {
    public:
        Db() : h_(nullptr) {}
        ~Db() { Close(); }

        void Open()
        {
            int rc = sqlite3_open_v2("spike.db", &h_, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, nullptr);
            if (rc != SQLITE_OK) { std::string m = std::string("open failed: ") + (h_ ? sqlite3_errmsg(h_) : "?"); Close(); throw std::runtime_error(m); }
        }

        void Close() { if (h_) { sqlite3_close_v2(h_); h_ = nullptr; } }

        void Exec(const char* sql)
        {
            char* err = nullptr;
            int rc = sqlite3_exec(h_, sql, nullptr, nullptr, &err);
            if (rc != SQLITE_OK)
            {
                std::string m = std::string(sql) + " -> " + (err ? err : "error");
                sqlite3_free(err);
                throw std::runtime_error(m);
            }
        }

        long long Int(const char* sql)
        {
            Stmt s(h_, sql);
            return sqlite3_step(s) == SQLITE_ROW ? sqlite3_column_int64(s, 0) : -1;
        }

        std::string Text(const char* sql)
        {
            Stmt s(h_, sql);
            if (sqlite3_step(s) != SQLITE_ROW) return "(no row)";
            const unsigned char* t = sqlite3_column_text(s, 0);
            return t ? reinterpret_cast<const char*>(t) : "(null)";
        }

        sqlite3* h() const { return h_; }
    private:
        sqlite3* h_;
    };

    struct Scenario
    {
        std::string label;
        BackendKind kind;
        Windows::Storage::StorageFolder^ folder;
        std::wstring name;          // Stream: file name in folder
        std::wstring path;          // Win32: full path
        int pageSize;
        int sizeMB;
        bool real;
    };

    void Step(sqlite3_stmt* s, sqlite3* db, const char* what)
    {
        int rc = sqlite3_step(s);
        if (rc != SQLITE_DONE && rc != SQLITE_ROW)
            throw std::runtime_error(std::string(what) + " step failed: " + sqlite3_errmsg(db) + " (rc " + std::to_string(static_cast<long long>(rc)) + ")");
    }

    void RunScenario(const Scenario& sc, Logger& lg, const Pool* pool)
    {
        lg.Line("");
        lg.Line("=== %s", sc.label.c_str());

        g_target.kind = sc.kind;
        g_target.folder = sc.folder;
        g_target.name = sc.name;
        g_target.path = sc.path;
        g_target.create = true;

        const bool lowPage = sc.pageSize <= 4096;
        const int nRead = lowPage ? 600 : 1500, nOver = lowPage ? 200 : 400, nChurn = lowPage ? 200 : 600, nMixed = lowPage ? 600 : 1500, nSync = 30, nCold = lowPage ? 100 : 300;
        const int kBatch = 20;

        std::mt19937 rng(20251121);
        std::vector<unsigned char> buf(50 * 1024 + 64);      // scratch for synthetic rows
        std::vector<int> lens(1, 0), gens(1, 0), alive;
        char sql[160];
        int key = 0;
        int bad = 0;

        Db db;
        double t0 = NowMs();
        db.Open();
        _snprintf_s(sql, sizeof(sql), _TRUNCATE, "PRAGMA page_size=%d", sc.pageSize);
        db.Exec(sql);
        db.Exec("PRAGMA journal_mode=MEMORY");
        db.Exec("PRAGMA synchronous=OFF");
        db.Exec("PRAGMA cache_size=-4096");
        db.Exec("PRAGMA locking_mode=EXCLUSIVE");
        db.Exec("CREATE TABLE t(k INTEGER PRIMARY KEY, ts INTEGER, d BLOB)");
        lg.Line("open + create table: %.1f ms; page size %lld, cache 4 MB", NowMs() - t0, db.Int("PRAGMA page_size"));

        {
            Stmt ins(db.h(), "INSERT INTO t(k,ts,d) VALUES(?1,?2,?3)");
            Stmt sel(db.h(), "SELECT d FROM t WHERE k=?1");
            Stmt upd(db.h(), "UPDATE t SET d=?1, ts=?2 WHERE k=?3");
            Stmt del(db.h(), "DELETE FROM t WHERE k=?1");

            // ---- 1. fill: batches of 40 rows per transaction until the payload reaches the target size
            {
                long long target = static_cast<long long>(sc.sizeMB) * 1024 * 1024, bytes = 0;
                std::vector<double> insMs, commitMs;
                double start = NowMs();
                while (bytes < target)
                {
                    db.Exec("BEGIN");
                    for (int j = 0; j < 40 && bytes < target; j++)
                    {
                        key++;
                        Pl pl = NewRow(key, rng, buf, pool);
                        int len = pl.len;
                        double a = NowMs();
                        sqlite3_bind_int64(ins, 1, key);
                        sqlite3_bind_int64(ins, 2, key);
                        sqlite3_bind_blob(ins, 3, pl.p, len, SQLITE_STATIC);
                        Step(ins, db.h(), "insert");
                        sqlite3_reset(ins);
                        insMs.push_back(NowMs() - a);
                        lens.push_back(len); gens.push_back(0); alive.push_back(key);
                        bytes += len;
                    }
                    double c = NowMs();
                    db.Exec("COMMIT");
                    commitMs.push_back(NowMs() - c);
                }
                double wall = NowMs() - start;
                long long pages = db.Int("PRAGMA page_count");
                lg.Line("fill: %d rows, %.1f MB payload, db file %.1f MB, %.0f ms total (%.1f MB/s, includes payload generation)",
                        key, bytes / 1048576.0, pages * sc.pageSize / 1048576.0, wall, (bytes / 1048576.0) / (wall / 1000.0));
                lg.Line("  insert statement (in a transaction): %s", Stat(insMs).c_str());
                lg.Line("  commit of 40 rows (~1 MB):           %s", Stat(commitMs).c_str());
            }

            // ---- 2. random reads
            {
                std::vector<double> rd;
                for (int i = 0; i < nRead; i++)
                {
                    int k = alive[rng() % alive.size()];
                    double a = NowMs();
                    sqlite3_bind_int64(sel, 1, k);
                    if (sqlite3_step(sel) != SQLITE_ROW) throw std::runtime_error("read: row missing");
                    const unsigned char* p = static_cast<const unsigned char*>(sqlite3_column_blob(sel, 0));
                    int n = sqlite3_column_bytes(sel, 0);
                    double b = NowMs();
                    if (n != lens[k] || !Check(p, n, k, gens[k], pool)) bad++;
                    sqlite3_reset(sel);
                    rd.push_back(b - a);
                }
                lg.Line("random read of one row (5-50 KB):    %s", Stat(rd).c_str());
            }

            // ---- 3. overwrite in place (same length), batches of 20 per transaction
            {
                std::vector<double> op, commit;
                for (int done = 0; done < nOver; done += kBatch)
                {
                    db.Exec("BEGIN");
                    for (int j = 0; j < kBatch; j++)
                    {
                        int k = alive[rng() % alive.size()];
                        gens[k]++;
                        Pl pl = Rewrite(k, gens[k], lens[k], buf, pool);
                        lens[k] = pl.len;
                        double a = NowMs();
                        sqlite3_bind_blob(upd, 1, pl.p, pl.len, SQLITE_STATIC);
                        sqlite3_bind_int64(upd, 2, done + j);
                        sqlite3_bind_int64(upd, 3, k);
                        Step(upd, db.h(), "update");
                        sqlite3_reset(upd);
                        op.push_back(NowMs() - a);
                    }
                    double c = NowMs();
                    db.Exec("COMMIT");
                    commit.push_back(NowMs() - c);
                }
                lg.Line("overwrite row in place (UPDATE):     %s", Stat(op).c_str());
                lg.Line("  commit of 20 overwrites:           %s", Stat(commit).c_str());
            }

            // ---- 4. churn: delete a random row and insert a new one of a different size (what cache eviction does)
            {
                long long pagesBefore = db.Int("PRAGMA page_count");
                std::vector<double> pair, commit;
                for (int done = 0; done < nChurn; done += kBatch)
                {
                    db.Exec("BEGIN");
                    for (int j = 0; j < kBatch; j++)
                    {
                        size_t idx = rng() % alive.size();
                        int victim = alive[idx];
                        alive[idx] = alive.back();
                        alive.pop_back();
                        key++;
                        Pl pl = NewRow(key, rng, buf, pool);
                        int len = pl.len;
                        double a = NowMs();
                        sqlite3_bind_int64(del, 1, victim);
                        Step(del, db.h(), "delete");
                        sqlite3_reset(del);
                        sqlite3_bind_int64(ins, 1, key);
                        sqlite3_bind_int64(ins, 2, key);
                        sqlite3_bind_blob(ins, 3, pl.p, len, SQLITE_STATIC);
                        Step(ins, db.h(), "insert");
                        sqlite3_reset(ins);
                        pair.push_back(NowMs() - a);
                        lens.push_back(len); gens.push_back(0); alive.push_back(key);
                    }
                    double c = NowMs();
                    db.Exec("COMMIT");
                    commit.push_back(NowMs() - c);
                }
                long long pagesAfter = db.Int("PRAGMA page_count");
                lg.Line("churn, delete + insert of a new row: %s", Stat(pair).c_str());
                lg.Line("  commit of 20 pairs:                %s", Stat(commit).c_str());
                lg.Line("  db file %.1f MB -> %.1f MB after %d pairs (freelist %lld pages)", pagesBefore * sc.pageSize / 1048576.0,
                        pagesAfter * sc.pageSize / 1048576.0, nChurn, db.Int("PRAGMA freelist_count"));
            }

            // ---- 5. mixed: 80 % reads, 20 % single-row overwrites, each in its own transaction (worst case for writes)
            {
                std::vector<double> rd, wr;
                for (int i = 0; i < nMixed; i++)
                {
                    int k = alive[rng() % alive.size()];
                    if (rng() % 5 == 0)
                    {
                        gens[k]++;
                        Pl pl = Rewrite(k, gens[k], lens[k], buf, pool);
                        lens[k] = pl.len;
                        double a = NowMs();
                        sqlite3_bind_blob(upd, 1, pl.p, pl.len, SQLITE_STATIC);
                        sqlite3_bind_int64(upd, 2, i);
                        sqlite3_bind_int64(upd, 3, k);
                        Step(upd, db.h(), "update");
                        sqlite3_reset(upd);
                        wr.push_back(NowMs() - a);
                    }
                    else
                    {
                        double a = NowMs();
                        sqlite3_bind_int64(sel, 1, k);
                        if (sqlite3_step(sel) != SQLITE_ROW) throw std::runtime_error("mixed read: row missing");
                        const unsigned char* p = static_cast<const unsigned char*>(sqlite3_column_blob(sel, 0));
                        int n = sqlite3_column_bytes(sel, 0);
                        double b = NowMs();
                        if (n != lens[k] || !Check(p, n, k, gens[k], pool)) bad++;
                        sqlite3_reset(sel);
                        rd.push_back(b - a);
                    }
                }
                lg.Line("mixed 80/20, reads:                  %s", Stat(rd).c_str());
                lg.Line("mixed 80/20, autocommit overwrites:  %s", Stat(wr).c_str());
            }

            // ---- 6. durable single-row commits (synchronous=FULL: every commit flushes the file)
            {
                db.Exec("PRAGMA synchronous=FULL");
                std::vector<double> wr;
                for (int i = 0; i < nSync; i++)
                {
                    int k = alive[rng() % alive.size()];
                    gens[k]++;
                    Pl pl = Rewrite(k, gens[k], lens[k], buf, pool);
                    lens[k] = pl.len;
                    double a = NowMs();
                    sqlite3_bind_blob(upd, 1, pl.p, pl.len, SQLITE_STATIC);
                    sqlite3_bind_int64(upd, 2, i);
                    sqlite3_bind_int64(upd, 3, k);
                    Step(upd, db.h(), "update");
                    sqlite3_reset(upd);
                    wr.push_back(NowMs() - a);
                }
                db.Exec("PRAGMA synchronous=OFF");
                lg.Line("durable commit (synchronous=FULL):   %s", Stat(wr).c_str());
            }
        }   // statements finalised here

        // ---- 7. integrity scan: reads every page once; "ok" proves the file survived all the churn
        {
            double a = NowMs();
            std::string r = db.Text("PRAGMA quick_check");
            double ms = NowMs() - a;
            long long pages = db.Int("PRAGMA page_count");
            lg.Line("quick_check: %s in %.0f ms (%.1f MB/s over %.1f MB)", r.c_str(), ms, (pages * sc.pageSize / 1048576.0) / (ms / 1000.0), pages * sc.pageSize / 1048576.0);
        }

        // ---- 8. close, reopen cold, read
        db.Close();
        g_target.create = false;
        {
            double a = NowMs();
            Db db2;
            db2.Open();
            db2.Exec("PRAGMA synchronous=OFF");
            db2.Exec("PRAGMA cache_size=-4096");
            db2.Exec("PRAGMA locking_mode=EXCLUSIVE");
            db2.Int("SELECT count(*) FROM t WHERE k=1");      // first access: reads the header and the root page
            lg.Line("close + reopen + first query: %.1f ms", NowMs() - a);
            Stmt sel(db2.h(), "SELECT d FROM t WHERE k=?1");
            std::vector<double> rd;
            for (int i = 0; i < nCold; i++)
            {
                int k = alive[rng() % alive.size()];
                double t = NowMs();
                sqlite3_bind_int64(sel, 1, k);
                if (sqlite3_step(sel) != SQLITE_ROW) throw std::runtime_error("cold read: row missing");
                const unsigned char* p = static_cast<const unsigned char*>(sqlite3_column_blob(sel, 0));
                int n = sqlite3_column_bytes(sel, 0);
                double b = NowMs();
                if (n != lens[k] || !Check(p, n, k, gens[k], pool)) bad++;
                sqlite3_reset(sel);
                rd.push_back(b - t);
            }
            lg.Line("random reads after reopen (cold):    %s", Stat(rd).c_str());
        }
        lg.Line("verification: %s", bad == 0 ? "all rows read back correctly" : "CORRUPT ROWS FOUND");
        if (bad != 0) lg.Line("  %d rows had wrong content", bad);

        double d = NowMs();
        DeleteTarget();
        lg.Line("delete the file: %.0f ms", NowMs() - d);
    }

    Scenario Make(const char* label, BackendKind kind, Windows::Storage::StorageFolder^ folder, const wchar_t* name, const std::wstring& path, int page, int mb, bool real = false)
    {
        Scenario s;
        s.label = label;
        s.kind = kind;
        s.folder = folder;
        s.name = name;
        s.path = path;
        s.pageSize = page;
        s.sizeMB = mb;
        s.real = real;
        return s;
    }
}

SqliteBench::SqliteBench() { }

Platform::String^ SqliteBench::Run(Windows::Storage::StorageFolder^ localFolder, Windows::Storage::StorageFolder^ documentsFolder,
                                   Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ realFiles, SqliteBenchLog^ log)
{
    Logger lg;
    lg.cb = log;

    Pool pool;
    const bool useReal = realFiles != nullptr && realFiles->Size > 0;
    if (useReal) LoadPool(realFiles, pool, lg);
    const bool real = useReal && !pool.e.empty();
    const Pool* poolPtr = real ? &pool : nullptr;

    lg.Line("SQLite %s  |  data: %s  |  integer key, journal=MEMORY, 4 MB page cache, one connection", sqlite3_libversion(),
            real ? "REAL tile files from the app's caches (reused cyclically)" : "synthetic random bytes, 5-50 KB");

    std::vector<Scenario> list;
    std::wstring localPath(localFolder->Path->Data());
    const int big = real ? 64 : 128;
    if (real)
    {
        list.push_back(Make("Win32 file I/O  |  LocalFolder  |  page 16 KB  |  64 MB  | real data", BackendKind::Win32, nullptr, L"", localPath + L"\\sqlbench_w16.db", 16384, big, true));
        if (documentsFolder != nullptr)
        {
            list.push_back(Make("WinRT stream    |  Documents    |  page 64 KB  |  64 MB  | real data", BackendKind::Stream, documentsFolder, L"sqlbench_d64.tile", L"", 65536, big, true));
            list.push_back(Make("WinRT stream    |  Documents    |  page 32 KB  |  64 MB  | real data", BackendKind::Stream, documentsFolder, L"sqlbench_d32.tile", L"", 32768, big, true));
            list.push_back(Make("WinRT stream    |  Documents    |  page 16 KB  |  64 MB  | real data", BackendKind::Stream, documentsFolder, L"sqlbench_d16.tile", L"", 16384, big, true));
            list.push_back(Make("WinRT stream    |  Documents    |  page 8 KB   |  64 MB  | real data", BackendKind::Stream, documentsFolder, L"sqlbench_d8.tile", L"", 8192, big, true));
            list.push_back(Make("WinRT stream    |  Documents    |  page 4 KB   |  32 MB  | real data", BackendKind::Stream, documentsFolder, L"sqlbench_d4.tile", L"", 4096, 32, true));
        }
        else lg.Line("(no Documents folder given: the Documents runs are skipped)");
    }
    else
    {
        list.push_back(Make("Win32 file I/O  |  LocalFolder  |  page 64 KB  |  128 MB", BackendKind::Win32, nullptr, L"", localPath + L"\\sqlbench_w64.db", 65536, big));
        list.push_back(Make("WinRT stream    |  LocalFolder  |  page 64 KB  |  128 MB", BackendKind::Stream, localFolder, L"sqlbench_s64.db", L"", 65536, big));
        if (documentsFolder != nullptr)
        {
            list.push_back(Make("WinRT stream    |  Documents    |  page 64 KB  |  128 MB", BackendKind::Stream, documentsFolder, L"sqlbench_d64.tile", L"", 65536, big));
            list.push_back(Make("WinRT stream    |  Documents    |  page 32 KB  |  128 MB", BackendKind::Stream, documentsFolder, L"sqlbench_d32.tile", L"", 32768, big));
            list.push_back(Make("WinRT stream    |  Documents    |  page 16 KB  |  128 MB", BackendKind::Stream, documentsFolder, L"sqlbench_d16.tile", L"", 16384, big));
            list.push_back(Make("WinRT stream    |  Documents    |  page 4 KB   |  32 MB (overflow-page chains)", BackendKind::Stream, documentsFolder, L"sqlbench_d4.tile", L"", 4096, 32));
        }
        else lg.Line("(no Documents folder given: the Documents runs are skipped)");
        list.push_back(Make("Win32 file I/O  |  LocalFolder  |  page 4 KB   |  32 MB", BackendKind::Win32, nullptr, L"", localPath + L"\\sqlbench_w4.db", 4096, 32));
    }

    for (size_t i = 0; i < list.size(); i++)
    {
        try { RunScenario(list[i], lg, poolPtr); }
        catch (const std::exception& e) { lg.Line("FAILED: %s", e.what()); DeleteTarget(); }
        catch (Platform::Exception^ e) { std::wstring w(e->Message->Data()); lg.Line("FAILED (WinRT): %s", std::string(w.begin(), w.end()).c_str()); DeleteTarget(); }
        catch (...) { lg.Line("FAILED (unknown)"); DeleteTarget(); }
    }
    lg.Line("");
    lg.Line("done");

    std::wstring w(lg.all.begin(), lg.all.end());
    return ref new Platform::String(w.c_str());
}
