#include "pch.h"
#include "SqliteBench.h"
#include "SqliteVfs.h"
#include <stdarg.h>
#include <stdexcept>
#include <chrono>

// One SQLite file vs one file per kind of cache (rendered tiles / source tiles / small POI + sprite files), on real data, through the WinRT-stream VFS.
// Same dataset and same operations for every layout; each database has its own connection and its own mutex (one thread per connection at a time).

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
            char buf[700];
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

    struct St
    {
        size_t n;
        double med, p95, p99, mx, avg;
        St() : n(0), med(0), p95(0), p99(0), mx(0), avg(0) {}
    };

    St Calc(std::vector<double> v)
    {
        St s;
        if (v.empty()) return s;
        std::sort(v.begin(), v.end());
        double sum = 0;
        for (size_t i = 0; i < v.size(); i++) sum += v[i];
        s.n = v.size();
        s.med = v[v.size() / 2];
        s.p95 = v[(std::min)(v.size() - 1, static_cast<size_t>(v.size() * 0.95))];
        s.p99 = v[(std::min)(v.size() - 1, static_cast<size_t>(v.size() * 0.99))];
        s.mx = v.back();
        s.avg = sum / v.size();
        return s;
    }

    std::string Text(const St& s)
    {
        if (s.n == 0) return "n=0";
        char b[200];
        _snprintf_s(b, sizeof(b), _TRUNCATE, "n=%u  median %.2f  p95 %.2f  p99 %.2f  max %.1f  avg %.2f ms", static_cast<unsigned>(s.n), s.med, s.p95, s.p99, s.mx, s.avg);
        return b;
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

    // ---------------------------------------------------------------- data

    const int kKinds = 3;                                  // 0 rendered tiles, 1 source tiles, 2 small files (POI grid, POI icons)
    const char* kKindName[kKinds] = { "rendered", "source  ", "small   " };

    struct Kind
    {
        std::vector<std::vector<unsigned char> > pool;     // real file contents
        size_t poolBytes;
        std::vector<int> alive;                            // row numbers currently in the database
        int nextN;
        Kind() : poolBytes(0), nextN(0) {}

        // The payload of row n: a pool entry picked by a hash (rows are never rewritten, so n alone identifies the content).
        const std::vector<unsigned char>& Entry(int kind, int n) const
        {
            unsigned h = static_cast<unsigned>(n) * 2654435761u + static_cast<unsigned>(kind) * 40503u + 12345u;
            return pool[(h >> 8) % pool.size()];
        }
        double AvgBytes() const { return pool.empty() ? 0.0 : static_cast<double>(poolBytes) / pool.size(); }
    };

    long long KeyOf(int kind, int n) { return static_cast<long long>(kind) * 10000000LL + n; }

    void LoadKind(Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ files, Kind& k, size_t cap, const char* label, Logger& lg)
    {
        if (files == nullptr) { lg.Line("%s: no files given", label); return; }
        double t0 = NowMs();
        unsigned failed = 0;
        for (unsigned i = 0; i < files->Size && k.poolBytes < cap; i++)
        {
            try
            {
                Windows::Storage::Streams::IBuffer^ b = concurrency::create_task(Windows::Storage::FileIO::ReadBufferAsync(files->GetAt(i))).get();
                unsigned n = b->Length;
                if (n == 0 || n > 1048576) continue;
                const unsigned char* src = BufPtr(b);
                k.pool.push_back(std::vector<unsigned char>(src, src + n));
                k.poolBytes += n;
            }
            catch (...) { failed++; }
            if (i % 300 == 299) lg.Line("  loading %s files: %u read, %.1f MB so far (%.0f s)", label, i + 1, k.poolBytes / 1048576.0, (NowMs() - t0) / 1000.0);
        }
        if (k.pool.empty()) { lg.Line("%s: nothing could be read", label); return; }
        std::vector<double> sz;
        for (size_t i = 0; i < k.pool.size(); i++) sz.push_back(k.pool[i].size() / 1024.0);
        std::sort(sz.begin(), sz.end());
        lg.Line("%s pool: %u files, %.1f MB, size KB min %.1f  median %.1f  p90 %.1f  max %.1f (read in %.0f s, %u failed)", label, static_cast<unsigned>(k.pool.size()),
                k.poolBytes / 1048576.0, sz.front(), sz[sz.size() / 2], sz[static_cast<size_t>(sz.size() * 0.9)], sz.back(), (NowMs() - t0) / 1000.0, failed);
    }

    // ---------------------------------------------------------- connection

    class Conn
    {
    public:
        std::string file;
        std::wstring wfile;
        sqlite3* db;
        std::mutex m;
        sqlite3_stmt* sel;
        sqlite3_stmt* ins;
        sqlite3_stmt* del;

        Conn() : db(nullptr), sel(nullptr), ins(nullptr), del(nullptr) {}
        ~Conn() { Close(); }

        void Close()
        {
            if (sel) sqlite3_finalize(sel);
            if (ins) sqlite3_finalize(ins);
            if (del) sqlite3_finalize(del);
            sel = ins = del = nullptr;
            if (db) { sqlite3_close_v2(db); db = nullptr; }
        }

        void Exec(const char* sql)        // not locked: setup, or called by a *L method
        {
            char* err = nullptr;
            if (sqlite3_exec(db, sql, nullptr, nullptr, &err) != SQLITE_OK)
            {
                std::string msg = file + ": " + sql + " -> " + (err ? err : "error");
                sqlite3_free(err);
                throw std::runtime_error(msg);
            }
        }

        void Open(Windows::Storage::StorageFolder^ folder, bool create, int pageSize, int cacheKB, const char* journal)
        {
            OpenTarget t;
            t.kind = BackendKind::Stream;
            t.folder = folder;
            t.name = wfile;
            t.create = create;
            g_targets[file] = t;
            if (sqlite3_open_v2(file.c_str(), &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_NOMUTEX, nullptr) != SQLITE_OK)
                throw std::runtime_error("open failed: " + file);
            char sql[96];
            if (create)
            {
                _snprintf_s(sql, sizeof(sql), _TRUNCATE, "PRAGMA page_size=%d", pageSize);
                Exec(sql);
            }
            _snprintf_s(sql, sizeof(sql), _TRUNCATE, "PRAGMA journal_mode=%s", journal);
            Exec(sql);
            Exec("PRAGMA synchronous=OFF");
            _snprintf_s(sql, sizeof(sql), _TRUNCATE, "PRAGMA cache_size=-%d", cacheKB);
            Exec(sql);
            Exec("PRAGMA locking_mode=EXCLUSIVE");
            if (create) Exec("CREATE TABLE t(k INTEGER PRIMARY KEY, ts INTEGER, d BLOB)");
            Prep(&sel, "SELECT d FROM t WHERE k=?1");
            Prep(&ins, "INSERT INTO t(k,ts,d) VALUES(?1,?2,?3)");
            Prep(&del, "DELETE FROM t WHERE k=?1");
        }

        void Prep(sqlite3_stmt** s, const char* sql)
        {
            if (sqlite3_prepare_v2(db, sql, -1, s, nullptr) != SQLITE_OK) throw std::runtime_error(std::string("prepare failed: ") + sql + " -> " + sqlite3_errmsg(db));
        }

        void ExecL(const char* sql) { std::lock_guard<std::mutex> g(m); Exec(sql); }

        // The connection is lost on purpose (a "killed" process): never touch or close it again.
        void Abandon() { sel = ins = del = nullptr; db = nullptr; }

        std::string TextL(const char* sql)
        {
            std::lock_guard<std::mutex> g(m);
            sqlite3_stmt* s = nullptr;
            Prep(&s, sql);
            std::string r = "(no row)";
            if (sqlite3_step(s) == SQLITE_ROW) { const unsigned char* x = sqlite3_column_text(s, 0); r = x ? reinterpret_cast<const char*>(x) : "(null)"; }
            sqlite3_finalize(s);
            return r;
        }

        long long IntL(const char* sql)
        {
            std::lock_guard<std::mutex> g(m);
            sqlite3_stmt* s = nullptr;
            Prep(&s, sql);
            long long v = sqlite3_step(s) == SQLITE_ROW ? sqlite3_column_int64(s, 0) : -1;
            sqlite3_finalize(s);
            return v;
        }

        void InsertL(long long key, int ts, const unsigned char* p, int n)
        {
            std::lock_guard<std::mutex> g(m);
            sqlite3_bind_int64(ins, 1, key);
            sqlite3_bind_int64(ins, 2, ts);
            sqlite3_bind_blob(ins, 3, p, n, SQLITE_STATIC);
            int rc = sqlite3_step(ins);
            sqlite3_reset(ins);
            if (rc != SQLITE_DONE) throw std::runtime_error(std::string("insert failed: ") + sqlite3_errmsg(db));
        }

        void DeleteL(long long key)
        {
            std::lock_guard<std::mutex> g(m);
            sqlite3_bind_int64(del, 1, key);
            int rc = sqlite3_step(del);
            sqlite3_reset(del);
            if (rc != SQLITE_DONE) throw std::runtime_error(std::string("delete failed: ") + sqlite3_errmsg(db));
        }

        // Latency of one read INCLUDING the wait for this connection's mutex; the content is compared with what was stored.
        double ReadL(long long key, const std::vector<unsigned char>& expect, bool& ok)
        {
            double a = NowMs();
            std::lock_guard<std::mutex> g(m);
            sqlite3_bind_int64(sel, 1, key);
            if (sqlite3_step(sel) != SQLITE_ROW) { sqlite3_reset(sel); ok = false; return NowMs() - a; }
            const unsigned char* p = static_cast<const unsigned char*>(sqlite3_column_blob(sel, 0));
            int n = sqlite3_column_bytes(sel, 0);
            double b = NowMs();
            ok = (n == static_cast<int>(expect.size())) && memcmp(p, &expect[0], n) == 0;
            sqlite3_reset(sel);
            return b - a;
        }
    };

    // ------------------------------------------------------------- layouts

    struct Layout
    {
        std::string label;
        int nDb;
        int dbOf[kKinds];                  // which database file holds each kind
        int page[kKinds];                  // page size of each database
        int cacheKB[kKinds];               // page cache of each database
        const char* files[kKinds];
        const char* journal;               // journal_mode: MEMORY (no file, not crash safe) or TRUNCATE (a .mcjournal file next to the database)
    };

    struct Sum
    {
        std::string label;
        double fillMs, payloadMB, diskMB;
        St rd[kKinds], rdAll, churnCommit, aloneRead, concRead, writerCommit, cold;
        double openAllMs, clearMs, clearDiskMB, deleteMs;
        Sum() : fillMs(0), payloadMB(0), diskMB(0), openAllMs(0), clearMs(0), clearDiskMB(0), deleteMs(0) {}
    };

    int PickKind(std::mt19937& rng, int a, int b)      // a % kind 0, b % kind 1 (cumulative), rest kind 2
    {
        int r = static_cast<int>(rng() % 100);
        return r < a ? 0 : (r < b ? 1 : 2);
    }

    // A row to read: 80 % of the reads go to the hottest 15 % of the rows of that kind.
    int PickRow(const Kind& k, std::mt19937& rng)
    {
        size_t size = k.alive.size();
        size_t hot = (std::max)(static_cast<size_t>(1), size * 15 / 100);
        size_t idx = (rng() % 100 < 80) ? rng() % hot : rng() % size;
        return k.alive[idx];
    }

    // One churn pair: evict a random row of this kind, store a new one (what a tile cache does when it is full).
    void ChurnPair(Conn& c, Kind& k, int kind, std::mt19937& rng)
    {
        size_t idx = rng() % k.alive.size();
        int victim = k.alive[idx];
        k.alive[idx] = k.alive.back();
        k.alive.pop_back();
        c.DeleteL(KeyOf(kind, victim));
        int n = ++k.nextN;
        const std::vector<unsigned char>& e = k.Entry(kind, n);
        c.InsertL(KeyOf(kind, n), n, &e[0], static_cast<int>(e.size()));
        k.alive.push_back(n);
    }

    void RunLayout(const Layout& L, Windows::Storage::StorageFolder^ folder, Kind* kinds, Logger& lg, Sum& sum)
    {
        lg.Line("");
        lg.Line("=== %s", L.label.c_str());
        sum.label = L.label;

        std::vector<std::unique_ptr<Conn> > conns;
        for (int i = 0; i < L.nDb; i++)
        {
            Conn* c = new Conn();
            c->file = L.files[i];
            c->wfile = std::wstring(c->file.begin(), c->file.end());
            conns.push_back(std::unique_ptr<Conn>(c));
        }
        auto C = [&](int kind) -> Conn& { return *conns[L.dbOf[kind]]; };

        // page size / cache of each database = the one of the first kind that lives in it
        int dbPage[kKinds] = { 0, 0, 0 }, dbCache[kKinds] = { 0, 0, 0 };
        for (int k = 0; k < kKinds; k++) { if (dbPage[L.dbOf[k]] == 0) { dbPage[L.dbOf[k]] = L.page[k]; dbCache[L.dbOf[k]] = L.cacheKB[k]; } }

        for (int k = 0; k < kKinds; k++) { kinds[k].alive.clear(); kinds[k].nextN = 0; }
        int bad = 0;
        std::mt19937 rng(20251121);

        // ---- open + create
        double t0 = NowMs();
        for (int i = 0; i < L.nDb; i++) conns[i]->Open(folder, true, dbPage[i], dbCache[i], L.journal);
        lg.Line("create %d database file(s): %.1f ms  (page sizes %d/%d/%d KB, page caches %d/%d/%d KB, journal_mode=%s)", L.nDb, NowMs() - t0,
                dbPage[0] / 1024, dbPage[1] / 1024, dbPage[2] / 1024, dbCache[0], dbCache[1], dbCache[2], L.journal);

        // ---- 1. fill: rendered 60 MB, source 36 MB, small ~1.2 MB (the real proportions), 20 rows per transaction
        {
            const double targetBytes[kKinds] = { 60.0 * 1048576, 36.0 * 1048576, 1.2 * 1048576 };
            const int minRows[kKinds] = { 100, 200, 300 };
            std::vector<double> commits;
            long long payload = 0;
            double start = NowMs();
            for (int kind = 0; kind < kKinds; kind++)
            {
                Kind& k = kinds[kind];
                int rows = (std::max)(minRows[kind], static_cast<int>(targetBytes[kind] / k.AvgBytes()));
                int n = 0;
                while (n < rows)
                {
                    C(kind).ExecL("BEGIN");
                    for (int j = 0; j < 20 && n < rows; j++)
                    {
                        n++;
                        const std::vector<unsigned char>& e = k.Entry(kind, n);
                        C(kind).InsertL(KeyOf(kind, n), n, &e[0], static_cast<int>(e.size()));
                        k.alive.push_back(n);
                        payload += e.size();
                    }
                    double c0 = NowMs();
                    C(kind).ExecL("COMMIT");
                    commits.push_back(NowMs() - c0);
                }
                k.nextN = n;
                lg.Line("  %s: %d rows", kKindName[kind], rows);
            }
            sum.fillMs = NowMs() - start;
            sum.payloadMB = payload / 1048576.0;
            double disk = 0;
            for (int i = 0; i < L.nDb; i++) disk += static_cast<double>(conns[i]->IntL("PRAGMA page_count")) * dbPage[i];
            sum.diskMB = disk / 1048576.0;
            lg.Line("fill: %.1f MB payload -> %.1f MB on disk (+%.1f %%), %.0f ms (%.1f MB/s)", sum.payloadMB, sum.diskMB, (sum.diskMB / sum.payloadMB - 1.0) * 100.0,
                    sum.fillMs, sum.payloadMB / (sum.fillMs / 1000.0));
            lg.Line("  commit of 20 rows: %s", Text(Calc(commits)).c_str());
        }

        // ---- 2. reads, one thread: 40 % rendered, 45 % source, 15 % small; hot set
        {
            std::vector<double> rd[kKinds], all;
            for (int i = 0; i < 2500; i++)
            {
                int kind = PickKind(rng, 40, 85);
                Kind& k = kinds[kind];
                int n = PickRow(k, rng);
                bool ok;
                double ms = C(kind).ReadL(KeyOf(kind, n), k.Entry(kind, n), ok);
                if (!ok) bad++;
                rd[kind].push_back(ms);
                all.push_back(ms);
            }
            sum.rdAll = Calc(all);
            for (int kind = 0; kind < kKinds; kind++) { sum.rd[kind] = Calc(rd[kind]); lg.Line("read %s: %s", kKindName[kind], Text(sum.rd[kind]).c_str()); }
            lg.Line("read all:      %s", Text(sum.rdAll).c_str());
        }

        // ---- 3. churn: 450 evict+store pairs (35 % rendered, 55 % source, 10 % small), 10 pairs per transaction
        {
            std::vector<double> pairMs, commits;
            double diskBefore = 0, diskAfter = 0;
            for (int i = 0; i < L.nDb; i++) diskBefore += static_cast<double>(conns[i]->IntL("PRAGMA page_count")) * dbPage[i];
            for (int done = 0; done < 450; done += 10)
            {
                int kind = PickKind(rng, 35, 90);
                Conn& c = C(kind);
                c.ExecL("BEGIN");
                for (int j = 0; j < 10; j++)
                {
                    double a = NowMs();
                    ChurnPair(c, kinds[kind], kind, rng);
                    pairMs.push_back(NowMs() - a);
                }
                double c0 = NowMs();
                c.ExecL("COMMIT");
                commits.push_back(NowMs() - c0);
            }
            for (int i = 0; i < L.nDb; i++) diskAfter += static_cast<double>(conns[i]->IntL("PRAGMA page_count")) * dbPage[i];
            sum.churnCommit = Calc(commits);
            lg.Line("churn, evict + store a tile:   %s", Text(Calc(pairMs)).c_str());
            lg.Line("  commit of 10 pairs:          %s", Text(sum.churnCommit).c_str());
            lg.Line("  on disk %.1f MB -> %.1f MB", diskBefore / 1048576.0, diskAfter / 1048576.0);
        }

        // ---- 4. reads of rendered tiles while another thread keeps storing source tiles (the downloader): does a commit stall the reader?
        {
            std::vector<double> alone;
            for (int i = 0; i < 400; i++)
            {
                Kind& k = kinds[0];
                int n = PickRow(k, rng);
                bool ok;
                alone.push_back(C(0).ReadL(KeyOf(0, n), k.Entry(0, n), ok));
                if (!ok) bad++;
            }
            sum.aloneRead = Calc(alone);
            lg.Line("rendered reads, nothing else running: %s", Text(sum.aloneRead).c_str());

            std::atomic<bool> done(false);
            std::vector<double> wcommits;
            std::string werr;
            std::thread writer([&]()
            {
                try
                {
                    std::mt19937 wrng(99);
                    Conn& c = C(1);
                    for (int b = 0; b < 30; b++)
                    {
                        c.ExecL("BEGIN");
                        for (int j = 0; j < 10; j++) ChurnPair(c, kinds[1], 1, wrng);
                        double c0 = NowMs();
                        c.ExecL("COMMIT");
                        wcommits.push_back(NowMs() - c0);
                        std::this_thread::sleep_for(std::chrono::milliseconds(60));
                    }
                }
                catch (const std::exception& e) { werr = e.what(); }
                done = true;
            });

            std::vector<double> conc;
            double cs = NowMs();
            while (!done)
            {
                Kind& k = kinds[0];
                int n = PickRow(k, rng);
                bool ok;
                conc.push_back(C(0).ReadL(KeyOf(0, n), k.Entry(0, n), ok));
                if (!ok) bad++;
            }
            double wall = NowMs() - cs;
            writer.join();
            if (!werr.empty()) lg.Line("  writer thread failed: %s", werr.c_str());
            sum.concRead = Calc(conc);
            sum.writerCommit = Calc(wcommits);
            lg.Line("rendered reads WHILE source tiles are being stored: %s", Text(sum.concRead).c_str());
            lg.Line("  (%u reads in %.1f s; the writer made 30 commits of 10 tiles: %s)", static_cast<unsigned>(conc.size()), wall / 1000.0, Text(sum.writerCommit).c_str());
        }

        // ---- 5. close everything, reopen cold, read
        for (int i = 0; i < L.nDb; i++) conns[i]->Close();
        {
            double a = NowMs();
            for (int i = 0; i < L.nDb; i++) conns[i]->Open(folder, false, dbPage[i], dbCache[i], L.journal);
            sum.openAllMs = NowMs() - a;
            lg.Line("close + reopen all %d file(s): %.1f ms", L.nDb, sum.openAllMs);
            std::vector<double> cold;
            for (int i = 0; i < 300; i++)
            {
                int kind = PickKind(rng, 40, 85);
                Kind& k = kinds[kind];
                int n = PickRow(k, rng);
                bool ok;
                cold.push_back(C(kind).ReadL(KeyOf(kind, n), k.Entry(kind, n), ok));
                if (!ok) bad++;
            }
            sum.cold = Calc(cold);
            lg.Line("reads after reopen (cold caches): %s", Text(sum.cold).c_str());
        }

        // ---- 6. "clear the rendered-tile cache"
        {
            double a = NowMs();
            if (L.nDb == 1)
            {
                C(0).ExecL("DELETE FROM t WHERE k >= 0 AND k < 10000000");
                sum.clearMs = NowMs() - a;
                sum.clearDiskMB = static_cast<double>(C(0).IntL("PRAGMA page_count")) * dbPage[0] / 1048576.0;
                lg.Line("clear rendered tiles: %.0f ms; the file is still %.1f MB (freed pages stay inside it)", sum.clearMs, sum.clearDiskMB);
            }
            else
            {
                int db = L.dbOf[0];
                conns[db]->Close();
                DeleteTarget(g_targets[conns[db]->file]);
                sum.clearMs = NowMs() - a;
                sum.clearDiskMB = 0;
                lg.Line("clear rendered tiles: %.0f ms (close + delete its file); 0 MB left for it", sum.clearMs);
            }
        }

        lg.Line("verification: %s", bad == 0 ? "every row read back correctly" : "CORRUPT ROWS FOUND");
        if (bad) lg.Line("  %d reads returned wrong or missing data", bad);

        for (int i = 0; i < L.nDb; i++) conns[i]->Close();
        double d = NowMs();
        for (int i = 0; i < L.nDb; i++) DeleteTarget(g_targets[conns[i]->file]);
        sum.deleteMs = NowMs() - d;
        for (int i = 0; i < L.nDb; i++) DeleteJournalFor(conns[i]->file);
        lg.Line("delete the remaining file(s): %.0f ms", sum.deleteMs);
    }

    // Kill the "process" in the middle of a big transaction and look at what is left: does the database come back as it was before that transaction?
    std::string CrashTest(Windows::Storage::StorageFolder^ folder, const char* journal, Kind& k, Logger& lg)
    {
        lg.Line("");
        lg.Line("=== CRASH TEST, journal_mode=%s: drop the file handles in the middle of a transaction, then reopen", journal);
        std::string file = std::string("sqlcrash_") + journal + ".tile";
        std::string result;
        std::vector<int> committed;
        {
            Conn c;
            c.file = file;
            c.wfile = std::wstring(file.begin(), file.end());
            k.alive.clear();
            k.nextN = 0;
            c.Open(folder, true, 32768, 1024, journal);     // a 1 MB page cache: the transaction below must push dirty pages into the database file before it ends
            int rows = (std::max)(100, static_cast<int>(20.0 * 1048576 / k.AvgBytes()));
            int n = 0;
            while (n < rows)
            {
                c.ExecL("BEGIN");
                for (int j = 0; j < 20 && n < rows; j++)
                {
                    n++;
                    const std::vector<unsigned char>& e = k.Entry(0, n);
                    c.InsertL(KeyOf(0, n), n, &e[0], static_cast<int>(e.size()));
                    k.alive.push_back(n);
                }
                c.ExecL("COMMIT");
            }
            k.nextN = n;
            committed = k.alive;
            lg.Line("committed %d rows (%.1f MB)", rows, rows * k.AvgBytes() / 1048576.0);

            std::mt19937 rng(5);
            c.ExecL("BEGIN");
            for (int i = 0; i < 60; i++) ChurnPair(c, k, 0, rng);          // 60 deletes + 60 inserts, about 11 MB: far more than the page cache
            lg.Line("transaction open: 60 rows evicted + 60 new rows stored, NOT committed. Killing the process now (no commit, no rollback, no close)");
            KillAllFiles();
            c.Abandon();
        }

        Conn r;
        r.file = file;
        r.wfile = std::wstring(file.begin(), file.end());
        try
        {
            double a = NowMs();
            r.Open(folder, false, 32768, 1024, journal);
            std::string check = r.TextL("PRAGMA quick_check");
            long long count = r.IntL("SELECT count(*) FROM t");
            int wrong = 0;
            for (size_t i = 0; i < committed.size(); i++)
            {
                bool ok;
                r.ReadL(KeyOf(0, committed[i]), k.Entry(0, committed[i]), ok);
                if (!ok) wrong++;
            }
            bool recovered = check == "ok" && count == static_cast<long long>(committed.size()) && wrong == 0;
            char b[400];
            _snprintf_s(b, sizeof(b), _TRUNCATE, "%s  (quick_check: %s | rows %lld, expected %u | committed rows wrong or missing: %d | reopen + checks %.0f ms)",
                        recovered ? "RECOVERED, the committed data is intact" : "NOT RECOVERED", check.c_str(), count, static_cast<unsigned>(committed.size()), wrong, NowMs() - a);
            result = b;
        }
        catch (const std::exception& e) { result = std::string("NOT RECOVERED: cannot open or read it after the kill: ") + e.what(); }
        lg.Line("%s", result.c_str());

        r.Close();
        DeleteTarget(g_targets[file]);
        DeleteJournalFor(file);
        return result;
    }
}

Platform::String^ SqliteBench::RunSplit(Windows::Storage::StorageFolder^ localFolder, Windows::Storage::StorageFolder^ documentsFolder,
                                        Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ renderedFiles,
                                        Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ sourceFiles,
                                        Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ smallFiles, SqliteBenchLog^ log)
{
    Logger lg;
    lg.cb = log;
    Windows::Storage::StorageFolder^ folder = documentsFolder != nullptr ? documentsFolder : localFolder;

    int rc = InstallRealMutexes();
    lg.Line("SQLite %s  |  SINGLE FILE vs SPLIT FILES, real data, WinRT stream VFS in %s  |  real mutexes: %s", sqlite3_libversion(),
            documentsFolder != nullptr ? "Documents" : "LocalFolder", rc == SQLITE_OK ? "installed" : "NOT installed (threads unsafe!)");

    Kind kinds[kKinds];
    LoadKind(renderedFiles, kinds[0], 24u * 1024u * 1024u, "rendered", lg);
    LoadKind(sourceFiles, kinds[1], 24u * 1024u * 1024u, "source", lg);
    LoadKind(smallFiles, kinds[2], 4u * 1024u * 1024u, "small", lg);
    for (int k = 0; k < kKinds; k++)
        if (kinds[k].pool.empty()) { lg.Line("no data for kind '%s': cannot run", kKindName[k]); return ref new Platform::String(L"no data"); }

    std::vector<Layout> layouts;
    {
        const char* modes[2] = { "MEMORY", "TRUNCATE" };
        const char* tags[2] = { "m", "t" };
        static char names[2][3][64];            // file names must outlive the layouts
        for (int m = 0; m < 2; m++)
        {
            Layout a;
            a.label = std::string("ONE file, page 32 KB, journal ") + modes[m];
            a.nDb = 1;
            for (int k = 0; k < kKinds; k++) { a.dbOf[k] = 0; a.page[k] = 32768; a.cacheKB[k] = 6144; }
            _snprintf_s(names[m][0], sizeof(names[m][0]), _TRUNCATE, "sqlsplit_one32%s.tile", tags[m]);
            a.files[0] = names[m][0]; a.files[1] = ""; a.files[2] = "";
            a.journal = modes[m];
            layouts.push_back(a);

            Layout b = a;
            b.label = std::string("ONE file, page 16 KB, journal ") + modes[m];
            for (int k = 0; k < kKinds; k++) b.page[k] = 16384;
            _snprintf_s(names[m][1], sizeof(names[m][1]), _TRUNCATE, "sqlsplit_one16%s.tile", tags[m]);
            b.files[0] = names[m][1];
            layouts.push_back(b);

            Layout c;
            c.label = std::string("THREE files (rendered 32 KB / source 16 KB / small 4 KB pages), journal ") + modes[m];
            c.nDb = 3;
            for (int k = 0; k < kKinds; k++) c.dbOf[k] = k;
            c.page[0] = 32768; c.page[1] = 16384; c.page[2] = 4096;
            c.cacheKB[0] = 3072; c.cacheKB[1] = 2048; c.cacheKB[2] = 1024;
            c.files[0] = "sqlsplit_rendered.tile"; c.files[1] = "sqlsplit_source.tile"; c.files[2] = "sqlsplit_small.tile";
            c.journal = modes[m];
            layouts.push_back(c);
        }
    }

    std::vector<Sum> sums(layouts.size());
    for (size_t i = 0; i < layouts.size(); i++)
    {
        try { RunLayout(layouts[i], folder, kinds, lg, sums[i]); }
        catch (const std::exception& e) { lg.Line("FAILED: %s", e.what()); }
        catch (Platform::Exception^ e) { std::wstring w(e->Message->Data()); lg.Line("FAILED (WinRT): %s", std::string(w.begin(), w.end()).c_str()); }
        catch (...) { lg.Line("FAILED (unknown)"); }
        for (int f = 0; f < layouts[i].nDb; f++) { auto it = g_targets.find(layouts[i].files[f]); if (it != g_targets.end()) { DeleteTarget(it->second); DeleteJournalFor(layouts[i].files[f]); } }
    }

    std::string crash[2];
    {
        const char* modes[2] = { "MEMORY", "TRUNCATE" };
        for (int m = 0; m < 2; m++)
        {
            try { crash[m] = CrashTest(folder, modes[m], kinds[0], lg); }
            catch (const std::exception& e) { crash[m] = std::string("FAILED: ") + e.what(); lg.Line("%s", crash[m].c_str()); }
            catch (...) { crash[m] = "FAILED (unknown)"; lg.Line("%s", crash[m].c_str()); }
        }
    }

    lg.Line("");
    lg.Line("######## COMPARISON (same data, same operations; latencies in ms: median / p95 / p99 / max) ########");
    for (size_t i = 0; i < sums.size(); i++)
    {
        const Sum& s = sums[i];
        lg.Line("%s", s.label.c_str());
        lg.Line("   disk: %.1f MB for %.1f MB of data (+%.1f %%); fill %.0f ms; open all %.1f ms; clear rendered %.0f ms (file left: %.1f MB)", s.diskMB, s.payloadMB,
                s.payloadMB > 0 ? (s.diskMB / s.payloadMB - 1.0) * 100.0 : 0.0, s.fillMs, s.openAllMs, s.clearMs, s.clearDiskMB);
        lg.Line("   read rendered %.2f / %.2f / %.2f / %.1f   source %.2f / %.2f / %.2f / %.1f   small %.2f / %.2f / %.2f / %.1f", s.rd[0].med, s.rd[0].p95, s.rd[0].p99, s.rd[0].mx,
                s.rd[1].med, s.rd[1].p95, s.rd[1].p99, s.rd[1].mx, s.rd[2].med, s.rd[2].p95, s.rd[2].p99, s.rd[2].mx);
        lg.Line("   cold read %.2f / %.2f / %.2f / %.1f   commit of 10 evict+store pairs %.1f / %.1f / %.1f / %.1f", s.cold.med, s.cold.p95, s.cold.p99, s.cold.mx,
                s.churnCommit.med, s.churnCommit.p95, s.churnCommit.p99, s.churnCommit.mx);
        lg.Line("   rendered read alone %.2f / %.2f / %.2f / %.1f   WHILE writing source %.2f / %.2f / %.2f / %.1f  (%u reads)", s.aloneRead.med, s.aloneRead.p95, s.aloneRead.p99, s.aloneRead.mx,
                s.concRead.med, s.concRead.p95, s.concRead.p99, s.concRead.mx, static_cast<unsigned>(s.concRead.n));
    }
    lg.Line("CRASH TEST (process killed mid-transaction): journal MEMORY -> %s", crash[0].c_str());
    lg.Line("CRASH TEST (process killed mid-transaction): journal TRUNCATE -> %s", crash[1].c_str());
    lg.Line("done");

    std::wstring w(lg.all.begin(), lg.all.end());
    return ref new Platform::String(w.c_str());
}

// ------------------------------------------------------------------ read speed: the database half of "Documents files vs LocalFolder files vs DB"

namespace
{
    void DbReadSpeed(Windows::Storage::StorageFolder^ folder, const char* where, Kind* k, Logger& lg)
    {
        const char* names[2] = { "readspeed_rendered.tile", "readspeed_source.tile" };
        const int pages[2] = { 32768, 16384 };
        const int cacheKB[2] = { 3072, 2048 };
        const char* label[2] = { "rendered", "source  " };
        Conn c[2];
        for (int i = 0; i < 2; i++)
        {
            c[i].file = names[i];
            c[i].wfile = std::wstring(c[i].file.begin(), c[i].file.end());
            c[i].Open(folder, true, pages[i], cacheKB[i], "TRUNCATE");
            int n = 0;
            while (n < static_cast<int>(k[i].pool.size()))
            {
                c[i].ExecL("BEGIN");
                for (int j = 0; j < 20 && n < static_cast<int>(k[i].pool.size()); j++, n++)
                    c[i].InsertL(KeyOf(i, n), n, &k[i].pool[n][0], static_cast<int>(k[i].pool[n].size()));
                c[i].ExecL("COMMIT");
            }
            c[i].Close();                                   // reopen below: cold page cache, like the first reads after an app start
        }
        for (int i = 0; i < 2; i++)
        {
            double a = NowMs();
            c[i].Open(folder, false, pages[i], cacheKB[i], "TRUNCATE");
            lg.Line("DB in %s: %s database reopened in %.0f ms", where, label[i], NowMs() - a);
            std::mt19937 rng(77 + i);
            for (int pass = 0; pass < 2; pass++)
            {
                std::vector<double> t;
                int wrong = 0;
                int reads = i == 0 ? 400 : 800;
                for (int r = 0; r < reads; r++)
                {
                    int n = static_cast<int>(rng() % k[i].pool.size());
                    bool ok;
                    t.push_back(c[i].ReadL(KeyOf(i, n), k[i].pool[n], ok));
                    if (!ok) wrong++;
                }
                lg.Line("DB in %s, %s, %s: %s%s", where, label[i], pass == 0 ? "cold " : "again", Text(Calc(t)).c_str(), wrong ? "  WRONG DATA!" : "");
            }
            c[i].Close();
            DeleteTarget(g_targets[names[i]]);
            DeleteJournalFor(names[i]);
        }
    }
}

Platform::String^ SqliteBench::ReadSpeed(Windows::Storage::StorageFolder^ localFolder, Windows::Storage::StorageFolder^ documentsFolder,
                                         Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ renderedFiles,
                                         Windows::Foundation::Collections::IVectorView<Windows::Storage::StorageFile^>^ sourceFiles, SqliteBenchLog^ log)
{
    Logger lg;
    lg.cb = log;
    InstallRealMutexes();
    Kind k[2];
    LoadKind(renderedFiles, k[0], 64u * 1024u * 1024u, "rendered", lg);
    LoadKind(sourceFiles, k[1], 64u * 1024u * 1024u, "source", lg);
    if (k[0].pool.empty() || k[1].pool.empty()) { lg.Line("no data"); return ref new Platform::String(L"no data"); }
    struct Where { Windows::Storage::StorageFolder^ f; const char* name; } w[2] = { { documentsFolder, "Documents" }, { localFolder, "LocalFolder (IS)" } };
    for (int i = 0; i < 2; i++)
    {
        if (w[i].f == nullptr) continue;
        try { DbReadSpeed(w[i].f, w[i].name, k, lg); }
        catch (const std::exception& e) { lg.Line("FAILED: %s", e.what()); }
        catch (Platform::Exception^ e) { std::wstring m(e->Message->Data()); lg.Line("FAILED (WinRT): %s", std::string(m.begin(), m.end()).c_str()); }
        catch (...) { lg.Line("FAILED (unknown)"); }
    }
    lg.Line("done");
    std::wstring ws(lg.all.begin(), lg.all.end());
    return ref new Platform::String(ws.c_str());
}
