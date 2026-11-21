#include "pch.h"
#include "TileStore.h"
#include "SqliteVfs.h"

using namespace MapyCzWpSqliteSpike;
using namespace SqliteSpike;

namespace
{
    std::once_flag g_mutexOnce;
    int g_mutexRc = SQLITE_OK;

    const int kGroups = 8;              // groups 0..7
    const int kBatch = 16;              // operations per transaction
    const size_t kTouchBatch = 256;     // pending "last used" updates that force a commit

    std::wstring Widen(const std::string& s) { return std::wstring(s.begin(), s.end()); }
    std::string Narrow(const std::wstring& s) { return std::string(s.begin(), s.end()); }

    enum class OpenResult { Ok, Unavailable, Corrupt };
}

struct TileStore::Impl
{
    std::mutex mu;
    Windows::Storage::StorageFolder^ folder;
    std::wstring name;
    std::string nameA;
    int pageSize;
    int cacheKB;

    sqlite3* db;
    sqlite3_stmt* sel;      // SELECT d FROM t WHERE k=?1 AND fe>=?2
    sqlite3_stmt* has;      // SELECT 1 FROM t WHERE k=?1
    sqlite3_stmt* info;     // SELECT grp, length(d) FROM t WHERE k=?1
    sqlite3_stmt* ins;      // INSERT OR REPLACE
    sqlite3_stmt* del;      // DELETE WHERE k=?1
    sqlite3_stmt* touch;    // UPDATE t SET ts=?2 WHERE k=?1

    bool inTx;
    int pending;
    long long clock;
    std::map<std::wstring, long long> touched;
    int gCount[kGroups];
    long long gBytes[kGroups];
    std::wstring status;
    int recreations;
    bool broken;

    Impl() : pageSize(32768), cacheKB(2048), db(nullptr), sel(nullptr), has(nullptr), info(nullptr), ins(nullptr), del(nullptr), touch(nullptr),
             inTx(false), pending(0), clock(0), recreations(0), broken(false)
    {
        ResetCounts();
        status = L"not opened";
    }

    void ResetCounts() { for (int i = 0; i < kGroups; i++) { gCount[i] = 0; gBytes[i] = 0; } }

    // ------------------------------------------------------------------------------------------- plumbing

    void Fin(sqlite3_stmt*& s) { if (s) { sqlite3_finalize(s); s = nullptr; } }

    void CloseDb()
    {
        Fin(sel); Fin(has); Fin(info); Fin(ins); Fin(del); Fin(touch);
        if (db) { sqlite3_close_v2(db); db = nullptr; }
        inTx = false;
        pending = 0;
        touched.clear();
    }

    int Exec(const char* sql)
    {
        char* err = nullptr;
        int rc = sqlite3_exec(db, sql, nullptr, nullptr, &err);
        if (rc != SQLITE_OK)
        {
            status = Widen(std::string(sql) + " -> " + (err ? err : "error") + " (" + std::to_string(rc) + ")");
            sqlite3_free(err);
        }
        return rc;
    }

    bool Prep(sqlite3_stmt** s, const char* sql)
    {
        int rc = sqlite3_prepare_v2(db, sql, -1, s, nullptr);
        if (rc != SQLITE_OK) status = Widen(std::string("prepare: ") + sqlite3_errmsg(db));
        return rc == SQLITE_OK;
    }

    static OpenResult Classify(int rc)
    {
        int p = rc & 0xFF;
        if (p == SQLITE_CORRUPT || p == SQLITE_NOTADB) return OpenResult::Corrupt;
        return OpenResult::Unavailable;
    }

    // Opens (or creates) the database. fresh: replace whatever file is there with an empty one.
    OpenResult OpenDb(bool fresh)
    {
        CloseDb();
        ResetCounts();
        clock = 0;
        {
            std::lock_guard<std::mutex> g(g_targetsMutex);
            OpenTarget t;
            t.kind = BackendKind::Stream;
            t.folder = folder;
            t.name = name;
            t.create = fresh;
            g_targets[nameA] = t;
        }
        int rc = sqlite3_open_v2(nameA.c_str(), &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_NOMUTEX, nullptr);
        if (rc != SQLITE_OK) { status = L"sqlite3_open_v2 failed"; CloseDb(); return OpenResult::Unavailable; }

        char sql[128];
        _snprintf_s(sql, sizeof(sql), _TRUNCATE, "PRAGMA page_size=%d", pageSize);
        const char* setup[4];
        std::string cache = "PRAGMA cache_size=-" + std::to_string(cacheKB);
        setup[0] = sql;
        setup[1] = "PRAGMA journal_mode=TRUNCATE";
        setup[2] = "PRAGMA synchronous=OFF";
        setup[3] = "PRAGMA locking_mode=EXCLUSIVE";
        for (int i = 0; i < 4; i++)
        {
            rc = Exec(setup[i]);
            if (rc != SQLITE_OK) { OpenResult r = Classify(rc); CloseDb(); return r; }
        }
        rc = Exec(cache.c_str());
        if (rc != SQLITE_OK) { OpenResult r = Classify(rc); CloseDb(); return r; }

        rc = Exec("CREATE TABLE IF NOT EXISTS t(k TEXT PRIMARY KEY, grp INTEGER NOT NULL, ts INTEGER NOT NULL, fe INTEGER NOT NULL, d BLOB NOT NULL)");
        if (rc == SQLITE_OK) rc = Exec("CREATE INDEX IF NOT EXISTS t_lru ON t(grp, ts)");
        if (rc != SQLITE_OK) { OpenResult r = Classify(rc); CloseDb(); return r; }

        // Row counts, sizes and the logical clock of what is already in the file (length() of a blob does not read its overflow pages).
        sqlite3_stmt* st = nullptr;
        if (!Prep(&st, "SELECT grp, count(*), coalesce(sum(length(d)),0), max(ts) FROM t GROUP BY grp")) { CloseDb(); return OpenResult::Corrupt; }
        for (;;)
        {
            rc = sqlite3_step(st);
            if (rc != SQLITE_ROW) break;
            int g = sqlite3_column_int(st, 0);
            if (g < 0 || g >= kGroups) g = 0;
            gCount[g] += sqlite3_column_int(st, 1);
            gBytes[g] += sqlite3_column_int64(st, 2);
            long long m = sqlite3_column_int64(st, 3);
            if (m > clock) clock = m;
        }
        sqlite3_finalize(st);
        if (rc != SQLITE_DONE) { status = L"scan failed"; OpenResult r = Classify(rc); CloseDb(); return r; }

        if (!Prep(&sel, "SELECT d FROM t WHERE k=?1 AND fe>=?2") || !Prep(&has, "SELECT 1 FROM t WHERE k=?1") ||
            !Prep(&info, "SELECT grp, length(d) FROM t WHERE k=?1") ||
            !Prep(&ins, "INSERT OR REPLACE INTO t(k,grp,ts,fe,d) VALUES(?1,?2,?3,?4,?5)") ||
            !Prep(&del, "DELETE FROM t WHERE k=?1") || !Prep(&touch, "UPDATE t SET ts=?2 WHERE k=?1"))
        { CloseDb(); return OpenResult::Corrupt; }

        status = L"open";
        return OpenResult::Ok;
    }

    void DeleteFiles()
    {
        OpenTarget t;
        bool have = false;
        {
            std::lock_guard<std::mutex> g(g_targetsMutex);
            std::map<std::string, OpenTarget>::const_iterator it = g_targets.find(nameA);
            if (it != g_targets.end()) { t = it->second; have = true; }
        }
        DeleteJournalFor(nameA);
        if (have) DeleteTarget(t);
    }

    // The file is unusable: delete it and start an empty one. A cache loses nothing it cannot fetch again.
    void RecreateLocked(const wchar_t* why)
    {
        std::wstring reason = why;
        CloseDb();
        if (++recreations > 5) { broken = true; status = L"giving up after repeated corruption: " + reason; return; }
        DeleteFiles();
        if (OpenDb(true) != OpenResult::Ok) { broken = true; status = L"cannot recreate: " + status; return; }
        status = L"recreated (" + reason + L")";
    }

    // A statement failed. Corruption: recreate. Anything else: drop the open batch and recount.
    void Fail(int rc)
    {
        if (Classify(rc) == OpenResult::Corrupt)
        {
            RecreateLocked(L"database corrupt");
            return;
        }
        status = Widen(std::string("sqlite error ") + std::to_string(rc) + ": " + (db ? sqlite3_errmsg(db) : ""));
        if (inTx) { Exec("ROLLBACK"); inTx = false; }
        pending = 0;
        touched.clear();
        // The counters may have moved with rows that were rolled back: recount (the file is open, so this is cheap).
        std::wstring keep = status;
        OpenResult r = OpenDb(false);
        if (r != OpenResult::Ok) { broken = true; }
        else status = keep;
    }

    bool Ready() { return db != nullptr && !broken; }

    void Begin()
    {
        if (!inTx && Exec("BEGIN") == SQLITE_OK) inTx = true;
    }

    void ApplyTouches()
    {
        if (touched.empty()) return;
        Begin();
        for (std::map<std::wstring, long long>::const_iterator it = touched.begin(); it != touched.end(); ++it)
        {
            sqlite3_bind_text16(touch, 1, it->first.c_str(), static_cast<int>(it->first.size() * 2), SQLITE_TRANSIENT);
            sqlite3_bind_int64(touch, 2, it->second);
            sqlite3_step(touch);
            sqlite3_reset(touch);
        }
        touched.clear();
    }

    void Commit()
    {
        ApplyTouches();
        if (inTx)
        {
            int rc = Exec("COMMIT");
            inTx = false;
            pending = 0;
            if (rc != SQLITE_OK) Fail(rc);
        }
    }

    // Looks a key up: the group and size of its row (false when there is none).
    bool Info(const std::wstring& key, int& grp, long long& len)
    {
        sqlite3_bind_text16(info, 1, key.c_str(), static_cast<int>(key.size() * 2), SQLITE_TRANSIENT);
        bool found = false;
        int rc = sqlite3_step(info);
        if (rc == SQLITE_ROW) { grp = sqlite3_column_int(info, 0); len = sqlite3_column_int64(info, 1); found = true; }
        sqlite3_reset(info);
        if (grp < 0 || grp >= kGroups) grp = 0;
        return found;
    }

    void TrimGroup(int group, int maxEntries)
    {
        if (maxEntries <= 0 || gCount[group] <= maxEntries) return;
        ApplyTouches();     // rows that were read recently must not look old
        sqlite3_stmt* st = nullptr;
        if (!Prep(&st, "SELECT k, length(d) FROM t WHERE grp=?1 ORDER BY ts LIMIT ?2")) return;
        sqlite3_bind_int(st, 1, group);
        sqlite3_bind_int(st, 2, gCount[group] - maxEntries);
        std::vector<std::wstring> keys;
        std::vector<long long> lens;
        while (sqlite3_step(st) == SQLITE_ROW)
        {
            const wchar_t* k = static_cast<const wchar_t*>(sqlite3_column_text16(st, 0));
            keys.push_back(k ? k : L"");
            lens.push_back(sqlite3_column_int64(st, 1));
        }
        sqlite3_finalize(st);
        Begin();
        for (size_t i = 0; i < keys.size(); i++)
        {
            sqlite3_bind_text16(del, 1, keys[i].c_str(), static_cast<int>(keys[i].size() * 2), SQLITE_TRANSIENT);
            int rc = sqlite3_step(del);
            sqlite3_reset(del);
            if (rc != SQLITE_DONE) { Fail(rc); return; }
            gCount[group]--;
            gBytes[group] -= lens[i];
            pending++;
        }
    }
};

// ====================================================================================================================================

TileStore::TileStore() : m(new Impl()) { }

TileStore::~TileStore()
{
    Close();
    delete m;
    m = nullptr;
}

bool TileStore::Open(Windows::Storage::StorageFolder^ folder, Platform::String^ fileName, int pageSize, int cacheKB)
{
    std::call_once(g_mutexOnce, [] { g_mutexRc = InstallRealMutexes(); });
    std::lock_guard<std::mutex> g(m->mu);
    if (m->db != nullptr) return true;
    m->folder = folder;
    m->name = fileName->Data();
    m->nameA = Narrow(m->name);
    m->pageSize = pageSize;
    m->cacheKB = cacheKB;
    m->broken = false;
    if (g_mutexRc != SQLITE_OK) { m->status = L"SQLite real mutexes could not be installed"; return false; }

    OpenResult r = m->OpenDb(false);
    if (r == OpenResult::Corrupt)
    {
        m->RecreateLocked(L"database corrupt at open");
        return m->Ready();
    }
    return r == OpenResult::Ok;
}

void TileStore::Close()
{
    std::lock_guard<std::mutex> g(m->mu);
    if (m->db == nullptr) return;
    m->Commit();
    m->CloseDb();
    m->status = L"closed";
}

bool TileStore::IsOpen::get()
{
    std::lock_guard<std::mutex> g(m->mu);
    return m->Ready();
}

Platform::String^ TileStore::Status::get()
{
    std::lock_guard<std::mutex> g(m->mu);
    return ref new Platform::String(m->status.c_str());
}

int TileStore::Count::get()
{
    std::lock_guard<std::mutex> g(m->mu);
    int n = 0;
    for (int i = 0; i < kGroups; i++) n += m->gCount[i];
    return n;
}

int64 TileStore::Bytes::get()
{
    std::lock_guard<std::mutex> g(m->mu);
    long long n = 0;
    for (int i = 0; i < kGroups; i++) n += m->gBytes[i];
    return n;
}

int TileStore::GroupCount(int group)
{
    std::lock_guard<std::mutex> g(m->mu);
    return (group >= 0 && group < kGroups) ? m->gCount[group] : 0;
}

int64 TileStore::GroupBytes(int group)
{
    std::lock_guard<std::mutex> g(m->mu);
    return (group >= 0 && group < kGroups) ? m->gBytes[group] : 0;
}

bool TileStore::Contains(Platform::String^ key)
{
    std::lock_guard<std::mutex> g(m->mu);
    if (!m->Ready()) return false;
    sqlite3_bind_text16(m->has, 1, key->Data(), static_cast<int>(key->Length() * 2), SQLITE_TRANSIENT);
    int rc = sqlite3_step(m->has);
    sqlite3_reset(m->has);
    if (rc != SQLITE_ROW && rc != SQLITE_DONE) { m->Fail(rc); return false; }
    return rc == SQLITE_ROW;
}

Platform::Array<uint8>^ TileStore::Get(Platform::String^ key, int64 minFetchedAt, bool touch)
{
    std::lock_guard<std::mutex> g(m->mu);
    if (!m->Ready()) return nullptr;
    sqlite3_bind_text16(m->sel, 1, key->Data(), static_cast<int>(key->Length() * 2), SQLITE_TRANSIENT);
    sqlite3_bind_int64(m->sel, 2, minFetchedAt);
    int rc = sqlite3_step(m->sel);
    Platform::Array<uint8>^ result = nullptr;
    if (rc == SQLITE_ROW)
    {
        int n = sqlite3_column_bytes(m->sel, 0);
        const void* p = sqlite3_column_blob(m->sel, 0);
        result = ref new Platform::Array<uint8>(static_cast<unsigned int>(n));
        if (n > 0 && p != nullptr) memcpy(result->Data, p, n);
    }
    sqlite3_reset(m->sel);
    if (rc != SQLITE_ROW && rc != SQLITE_DONE) { m->Fail(rc); return nullptr; }
    if (result != nullptr && touch)
    {
        m->touched[std::wstring(key->Data(), key->Length())] = ++m->clock;
        if (m->touched.size() >= kTouchBatch) m->Commit();
    }
    return result;
}

void TileStore::Put(Platform::String^ key, int group, int64 fetchedAt, const Platform::Array<uint8>^ data, int maxEntries)
{
    if (data == nullptr) return;
    std::lock_guard<std::mutex> g(m->mu);
    if (!m->Ready()) return;
    if (group < 0 || group >= kGroups) group = 0;

    std::wstring k(key->Data(), key->Length());
    int oldGrp = 0;
    long long oldLen = 0;
    bool existed = m->Info(k, oldGrp, oldLen);

    m->Begin();
    sqlite3_bind_text16(m->ins, 1, k.c_str(), static_cast<int>(k.size() * 2), SQLITE_TRANSIENT);
    sqlite3_bind_int(m->ins, 2, group);
    sqlite3_bind_int64(m->ins, 3, ++m->clock);
    sqlite3_bind_int64(m->ins, 4, fetchedAt);
    sqlite3_bind_blob(m->ins, 5, data->Data, static_cast<int>(data->Length), SQLITE_STATIC);
    int rc = sqlite3_step(m->ins);
    sqlite3_reset(m->ins);
    if (rc != SQLITE_DONE) { m->Fail(rc); return; }

    if (existed) { m->gCount[oldGrp]--; m->gBytes[oldGrp] -= oldLen; }
    m->gCount[group]++;
    m->gBytes[group] += data->Length;
    m->touched.erase(k);
    m->pending++;
    m->TrimGroup(group, maxEntries);
    if (m->Ready() && m->pending >= kBatch) m->Commit();
}

void TileStore::Trim(int group, int maxEntries)
{
    std::lock_guard<std::mutex> g(m->mu);
    if (!m->Ready() || group < 0 || group >= kGroups) return;
    m->TrimGroup(group, maxEntries);
    if (m->Ready()) m->Commit();
}

void TileStore::Delete(Platform::String^ key)
{
    std::lock_guard<std::mutex> g(m->mu);
    if (!m->Ready()) return;
    std::wstring k(key->Data(), key->Length());
    int grp = 0;
    long long len = 0;
    if (!m->Info(k, grp, len)) return;
    m->Begin();
    sqlite3_bind_text16(m->del, 1, k.c_str(), static_cast<int>(k.size() * 2), SQLITE_TRANSIENT);
    int rc = sqlite3_step(m->del);
    sqlite3_reset(m->del);
    if (rc != SQLITE_DONE) { m->Fail(rc); return; }
    m->gCount[grp]--;
    m->gBytes[grp] -= len;
    m->touched.erase(k);
    m->pending++;
    if (m->pending >= kBatch) m->Commit();
}

void TileStore::Clear()
{
    std::lock_guard<std::mutex> g(m->mu);
    if (m->folder == nullptr) return;           // never opened
    m->CloseDb();                   // drops an open batch: it is being thrown away anyway
    m->DeleteFiles();
    m->recreations = 0;
    m->broken = false;
    if (m->OpenDb(true) != OpenResult::Ok) { m->broken = true; return; }
    m->status = L"cleared";
}

void TileStore::Flush()
{
    std::lock_guard<std::mutex> g(m->mu);
    if (!m->Ready()) return;
    m->Commit();
}
