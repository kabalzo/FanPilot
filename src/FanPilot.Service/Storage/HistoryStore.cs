using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using FanPilot.Service.Config;
using FanPilot.Service.Hardware;
using Microsoft.Data.Sqlite;

namespace FanPilot.Service.Storage;

public sealed record ProcRollup(string Name, double Cpu, double CpuPeak, double MemMb, double Gpu, double GpuPeak, int Instances);

public sealed record ProcAggRow(string Name, string? Description, double Cpu, double CpuPeak, double MemMb, double Gpu, double GpuPeak, int Instances, int Minutes);

public sealed record EventRow(long Id, long Ts, string Level, string Kind, string Message, string? SensorId, double? Value);

public sealed class SeriesData
{
    public required float?[] Avg { get; init; }
    public required float?[] Min { get; init; }
    public required float?[] Max { get; init; }
}

public sealed class HistoryResult
{
    public long From { get; init; }
    public long To { get; init; }
    public long Step { get; init; }
    public string Tier { get; init; } = "raw";
    public required long[] T { get; init; }
    public required Dictionary<string, SeriesData> Series { get; init; }
}

/// <summary>
/// SQLite time-series store. Each row holds one float32 per sensor "slot" (raw tier) or an
/// interleaved avg/min/max triple per slot (minute and hour tiers). Slots are append-only,
/// so older rows simply have shorter blobs.
///
/// Sensor rows and events are written by a thread of their own (<see cref="WriteLoop"/>): the engine only queues them, so a slow
/// disk or a locked database never holds up fan control. If the queue runs full, the newest rows are dropped.
/// </summary>
public sealed class HistoryStore : IDisposable
{
    /// <summary>Process samples, one row per program per minute: CPU/GPU in hundredths of a percent, memory in MB.
    /// Integers keyed by (ts, name) without a rowid take about a third of the space of REAL columns plus an index.</summary>
    private const string ProcColumns = "(ts INTEGER NOT NULL, name_id INTEGER NOT NULL, cpu INTEGER, cpu_max INTEGER, mem INTEGER, gpu INTEGER, gpu_max INTEGER, n INTEGER, PRIMARY KEY(ts, name_id)) WITHOUT ROWID";

    private const string Schema = $"""
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);
        CREATE TABLE IF NOT EXISTS sensor(slot INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, name TEXT, hardware TEXT, hw_type TEXT, type TEXT, unit TEXT);
        CREATE TABLE IF NOT EXISTS raw(ts INTEGER PRIMARY KEY, v BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS minute(ts INTEGER PRIMARY KEY, v BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS hour(ts INTEGER PRIMARY KEY, v BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS pname(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE, descr TEXT, path TEXT);
        CREATE TABLE IF NOT EXISTS proc{ProcColumns};
        CREATE TABLE IF NOT EXISTS event(id INTEGER PRIMARY KEY AUTOINCREMENT, ts INTEGER NOT NULL, level TEXT NOT NULL, kind TEXT NOT NULL, message TEXT NOT NULL, sensor TEXT, value REAL);
        CREATE INDEX IF NOT EXISTS event_ts ON event(ts);
        """;

    private string _cs;
    private readonly string _dbPath;
    private readonly ILogger _log;
    private SqliteConnection _w;
    private readonly object _wl = new();
    private readonly object _slotLock = new();
    private readonly Dictionary<string, int> _slotById = new();
    private readonly Dictionary<string, long> _nameIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Accumulator _minute = new(60);
    private long _lastRawMs, _lastRawTs;
    private int _slotCount;

    private readonly BlockingCollection<Action> _queue = new(2000);
    private readonly Thread _writer;
    /// <summary>
    /// Sensors whose slot is not in the database yet, guarded by <see cref="_slotLock"/>. Rows wait for them: without them the rows
    /// could not be read back, or would later belong to another sensor.
    /// </summary>
    private readonly List<(int Slot, SensorInfo Sensor)> _newSensors = new();

    /// <summary>Process names were deleted, so whoever caches what is stored about them has to start over.</summary>
    public event Action? NamesCleared;

    public HistoryStore(AppPaths paths, ILogger<HistoryStore> log)
    {
        _log = log;
        _dbPath = paths.DbFile;
        _cs = ConnectionString(_dbPath);
        _patience = 2; // the fans are waiting
        try { _w = OpenFile(); }
        catch (Exception ex)
        {
            // Locked, or the disk is full: control the fans anyway and keep the history in memory until the file can be used.
            _log.LogError(ex, "The history database can't be opened; history is kept in memory for now");
            _w = UseMemory();
        }
        finally { _patience = 15; }
        RebuildHours();
        _log.LogInformation("History database ready ({Slots} known sensors) at {Path}", _slotCount, _inMemory ? "memory" : paths.DbFile);
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "FanPilot.History" };
        _writer.Start();
        StartSalvage();
    }

    private SqliteConnection UseMemory()
    {
        SqliteConnection.ClearAllPools();
        _cs = new SqliteConnectionStringBuilder { DataSource = "FanPilotHistory-" + Guid.NewGuid().ToString("n"), Mode = SqliteOpenMode.Memory, Cache = SqliteCacheMode.Shared, DefaultTimeout = 15 }.ToString();
        _inMemory = true;
        var w = Open(_cs);
        _w = w;
        InsertEvent(DateTimeOffset.UtcNow, "warning", "history", "The history database can't be opened, so new history isn't saved for now. FanPilot keeps trying.", null, null);
        return w;
    }

    private static bool IsUnavailable(Exception ex) => ex is SqliteException or IOException or UnauthorizedAccessException || IsNonsense(ex);

    /// <summary>Opens the database file; a damaged one is set aside and replaced by a new one.</summary>
    private SqliteConnection OpenFile()
    {
        var cs = ConnectionString(_dbPath);
        try
        {
            if (_damaged || File.Exists(DamagedMark)) SetAside("it was found damaged while FanPilot was running");
            return Open(cs);
        }
        catch (Exception ex) when (IsDamage(ex) || IsNonsense(ex))
        {
            SetAside(ex.Message);
            return Open(cs);
        }
    }

    private volatile bool _inMemory;
    private int _epoch;
    /// <summary>Changes when another database is in use, whose sensors have other slots: call <see cref="MapSlots"/> again.</summary>
    public int Epoch => Volatile.Read(ref _epoch);

    /// <summary>Goes back to the database file after it could not be opened. Only the events that were kept in memory meanwhile move along.</summary>
    public bool TryUseFile()
    {
        if (!_inMemory) return true;
        lock (_wl)
        {
            if (!_inMemory) return true;
            var memory = _w;
            var memorySlots = new Dictionary<string, int>(_slotById);
            int memoryCount = _slotCount;
            try
            {
                _w = OpenFile();
                KeepEvents(memory);
                _cs = ConnectionString(_dbPath);
                _inMemory = false;
                _minute.Clear();
                Interlocked.Increment(ref _epoch);
            }
            catch (Exception ex) when (IsUnavailable(ex))
            {
                _log.LogDebug(ex, "The history database still can't be opened");
                _w = memory;
                lock (_slotLock)
                {
                    _slotById.Clear();
                    foreach (var (id, slot) in memorySlots) _slotById[id] = slot;
                    _slotCount = memoryCount;
                }
                return false;
            }
            memory.Dispose();
        }
        NamesCleared?.Invoke();
        InsertEvent(DateTimeOffset.UtcNow, "info", "history", "The history database can be used again.", null, null);
        StartSalvage();
        return true;
    }

    private volatile bool _damaged;
    private long _replacedAt = long.MinValue;

    /// <summary>Replaces a database in which damage was found since it was opened. Not at every turn, if a failing disk damages each new one.</summary>
    public void ReplaceDamaged(bool force = false)
    {
        if (!_damaged || _inMemory || (!force && _replacedAt != long.MinValue && Environment.TickCount64 - _replacedAt < 3_600_000)) return;
        StopSalvage();
        lock (_wl)
        {
            _replacedAt = Environment.TickCount64;
            _w.Dispose();
            try { _w = OpenFile(); }
            catch (Exception ex) when (IsUnavailable(ex))
            {
                _log.LogError(ex, "The damaged history database can't be replaced now; history is kept in memory for now");
                _w = UseMemory();
            }
            _minute.Clear();
            Interlocked.Increment(ref _epoch);
        }
        NamesCleared?.Invoke();
        StartSalvage();
    }

    private void StopSalvage()
    {
        _stopSalvage = true;
        _salvageThread?.Join();
        _salvageThread = null;
    }

    private static string ConnectionString(string file) => new SqliteConnectionStringBuilder
    {
        DataSource = file,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Pooling = true,
        DefaultTimeout = 15,
    }.ToString();

    /// <summary>Seconds to wait for a locked database while it is opened.</summary>
    private int _patience = 15;

    private SqliteConnection Open(string cs)
    {
        var w = new SqliteConnection(cs) { DefaultTimeout = _patience };
        try
        {
            w.Open();
            Exec(w, "PRAGMA auto_vacuum=INCREMENTAL;");
            Exec(w, "PRAGMA journal_mode=WAL;");
            Exec(w, "PRAGMA synchronous=NORMAL;");
            Exec(w, "PRAGMA temp_store=MEMORY;");
            MigrateProcTable(w);
            Exec(w, Schema);
            CopyBasics(w);
            lock (_slotLock)
            {
                _slotById.Clear();
                _slotCount = 0;
                _newSensors.Clear();
                using var cmd = w.CreateCommand();
                cmd.CommandText = "SELECT slot, id FROM sensor";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!IsSensor(r)) throw new InvalidDataException("the list of sensors can't be read");
                    var slot = r.GetInt32(0);
                    _slotById[r.GetString(1)] = slot;
                    _slotCount = Math.Max(_slotCount, slot + 1);
                }
            }
            LoadNames(w);
            LoadClock(w);
            NumberEvents(Math.Max(Scalar(w, "SELECT MAX(id) FROM event"), Scalar(w, "SELECT seq FROM sqlite_sequence WHERE name = 'event'")));
            w.DefaultTimeout = 15;
            return w;
        }
        catch { w.Dispose(); throw; }
    }

    private void LoadNames(SqliteConnection w)
    {
        _nameIds.Clear();
        using var cmd = w.CreateCommand();
        cmd.CommandText = "SELECT id, name FROM pname";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!IsName(r)) throw new InvalidDataException("the list of programs can't be read");
            _nameIds[r.GetString(1)] = r.GetInt64(0);
        }
    }

    // ------------------------------------------------------------------ damage and errors

    private string DamagedMark => _dbPath + ".damaged";

    /// <summary>SQLITE_CORRUPT or SQLITE_NOTADB.</summary>
    private static bool IsDamage(Exception ex) => ex is SqliteException { SqliteErrorCode: 11 or 26 };

    /// <summary>Damage that SQLite doesn't notice: a value of the wrong kind, or none, where there is always one.</summary>
    private static bool IsNonsense(Exception ex) =>
        ex is InvalidDataException or InvalidCastException or OverflowException or FormatException || (ex is InvalidOperationException and not ObjectDisposedException);

    /// <summary>The first two columns of a row are a slot and a sensor. A row has a place for every slot, so a wild number must not get through.</summary>
    private static bool IsSensor(SqliteDataReader r) => r.GetValue(0) is long and >= 0 and < 100_000 && r.GetValue(1) is string;

    /// <summary>The first two columns of a row are a number and the name of a program.</summary>
    private static bool IsName(SqliteDataReader r) => r.GetValue(0) is long and > 0 && r.GetValue(1) is string;

    /// <summary>Where the damaged database goes. The same name when the last try moved only some of its files.</summary>
    private string? _aside;

    private void SetAside(string why)
    {
        SqliteConnection.ClearAllPools();
        var aside = _aside ??= _dbPath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        foreach (var end in new[] { "", "-wal", "-shm" })
            for (int i = 0; File.Exists(_dbPath + end); i++)
            {
                try { File.Move(_dbPath + end, aside + end, true); }
                catch (IOException) when (i < 40) { Thread.Sleep(50); SqliteConnection.ClearAllPools(); } // somebody is still reading history
            }
        _aside = null;
        File.Delete(DamagedMark);
        // A failing disk may damage each new one too. The first has the most history, the last ones are the newest.
        foreach (var old in DamagedFiles().GroupBy(n => n.EndsWith("-wal") || n.EndsWith("-shm") ? n[..^4] : n).OrderBy(g => g.Key, StringComparer.Ordinal).Skip(1).SkipLast(2))
            foreach (var file in old)
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogDebug(ex, "{File} could not be deleted", file); }
        _damaged = false;
        if (File.Exists(aside)) _salvage = aside; // not when a retry only found what the last try had left behind
        _replaced = true;
        _log.LogError("The history database is damaged ({Why}); it was renamed to {File} and a new one started", why, aside);
    }

    // ------------------------------------------------------------------ saving what a damaged database still has

    /// <summary>The database that was set aside and whose rows are still to be copied.</summary>
    private string? _salvage;

    private static SqliteConnection OpenAside(string file)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 5 }.ToString());
        c.Open();
        return c;
    }

    /// <summary>A new database took the place of a damaged one, and the user hasn't been told yet.</summary>
    private volatile bool _replaced;
    private volatile bool _stopSalvage;
    private Thread? _salvageThread;
    /// <summary>
    /// The highest number of a program whose name could be copied; null when all were. Samples with higher ones are left out, because those
    /// numbers are given out again.
    /// </summary>
    private long? _savedNames;
    /// <summary>In the new database until everything is copied, so that it goes on after a restart.</summary>
    private const string SalvageKey = "salvage", SalvageNamesKey = "salvage_names";
    private string? _salvaging;

    /// <summary>
    /// What everything else refers to has to be in the new database before anything is written. Without the list of which sensor has which
    /// slot the old rows can't be read, so then there is nothing to save. The rest is copied as far as it can be read.
    /// </summary>
    private void CopyBasics(SqliteConnection w)
    {
        if (_salvage == null)
        {
            // Interrupted the last time?
            using var cmd = w.CreateCommand();
            cmd.CommandText = $"SELECT value FROM meta WHERE key = '{SalvageKey}'";
            if (cmd.ExecuteScalar() is not string name || !name.StartsWith(Path.GetFileName(_dbPath) + ".corrupt-", StringComparison.Ordinal)) return;
            var path = Path.Combine(Path.GetDirectoryName(_dbPath)!, Path.GetFileName(name));
            if (!File.Exists(path)) return;
            _salvage = path;
            _replaced = true;
            cmd.CommandText = $"SELECT value FROM meta WHERE key = '{SalvageNamesKey}'";
            _savedNames = cmd.ExecuteScalar() is string max ? long.Parse(max, CultureInfo.InvariantCulture) : null;
        }
        if (_salvage is not { } file || Scalar(w, "SELECT COUNT(*) FROM sensor") > 0) return;
        _savedNames = null;
        Exec(w, $"INSERT OR REPLACE INTO meta(key, value) VALUES ('{SalvageKey}', '{Path.GetFileName(file)}')");
        SqliteConnection? old = null;
        try
        {
            old = OpenAside(file);
            using var tx = w.BeginTransaction();
            long n = 0;
            Copy(old, w, tx, "SELECT slot, id, name, hardware, hw_type, type, unit FROM sensor", "INSERT OR IGNORE INTO sensor VALUES", ref n, IsSensor);
            tx.Commit();
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            _log.LogWarning(ex, "Nothing can be saved from the damaged history database");
            old?.Dispose();
            _salvage = null;
            Exec(w, $"DELETE FROM meta WHERE key = '{SalvageKey}'");
            return;
        }
        using (old)
        {
            void Try(string what, Action<SqliteTransaction> copy)
            {
                using var tx = w.BeginTransaction();
                try { copy(tx); }
                catch (Exception ex) when (IsDamage(ex) || IsNonsense(ex)) { _log.LogInformation("{Table} is damaged: {Error}", what, ex.Message); if (what == "pname") _savedNames = 0; }
                tx.Commit(); // keep what came before the damage
            }
            long Old(string sql) { try { return Scalar(old, sql); } catch (Exception ex) when (IsDamage(ex) || IsNonsense(ex)) { return 0; } }

            Try("pname", tx => { long n = 0; Copy(old, w, tx, "SELECT id, name, descr, path FROM pname ORDER BY id", "INSERT OR IGNORE INTO pname VALUES", ref n, IsName); });
            if (_savedNames != null)
            {
                _savedNames = Scalar(w, "SELECT MAX(id) FROM pname"); // they are copied in this order
                Exec(w, $"INSERT OR REPLACE INTO meta(key, value) VALUES ('{SalvageNamesKey}', '{_savedNames}')");
            }
            // New events must not get the numbers of the ones still to be copied.
            long Number(string sql) => Old(sql) is > 0 and < 1_000_000_000_000 and var n ? n : 0; // anything else is damage
            long last = Math.Max(Number("SELECT MAX(id) FROM event"), Number("SELECT seq FROM sqlite_sequence WHERE name = 'event'"));
            Exec(w, $"INSERT INTO sqlite_sequence(name, seq) VALUES ('event', {(last > 0 ? last : 10_000_000)})");
            long ok = Old("SELECT value FROM meta WHERE key = 'clock_ok'"), hold = Old("SELECT value FROM meta WHERE key = 'purge_hold_ms'");
            if (ok > 0) Exec(w, $"INSERT OR REPLACE INTO meta(key, value) VALUES ('clock_ok', {ok}), ('purge_hold_ms', {hold})");
        }
    }

    private static void Copy(SqliteConnection from, SqliteConnection to, SqliteTransaction tx, string select, string insert, ref long copied, Func<SqliteDataReader, bool>? wanted = null)
    {
        using var read = from.CreateCommand();
        read.CommandText = select;
        using var r = read.ExecuteReader();
        using var write = to.CreateCommand();
        write.Transaction = tx;
        write.CommandText = insert + " (" + string.Join(",", Enumerable.Range(0, r.FieldCount).Select(i => "$p" + i)) + ")";
        for (int i = 0; i < r.FieldCount; i++) write.Parameters.AddWithValue("$p" + i, DBNull.Value);
        while (r.Read())
        {
            if (wanted?.Invoke(r) == false) continue;
            for (int i = 0; i < r.FieldCount; i++) write.Parameters[i].Value = r.GetValue(i);
            try { copied += write.ExecuteNonQuery(); }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 19 or 20) { /* SQLITE_CONSTRAINT or SQLITE_MISMATCH: a damaged row */ }
        }
    }

    /// <summary>In the background: from each table everything that can still be read.</summary>
    private void StartSalvage()
    {
        if (_inMemory) return;
        var file = _salvage;
        _salvage = null;
        if (file == null)
        {
            if (_replaced) TellReplaced(false);
            return;
        }
        _stopSalvage = false;
        _salvaging = file;
        _salvageThread = new Thread(() =>
        {
            long saved = 0;
            try
            {
                using var old = OpenAside(file);
                foreach (var table in new[] { "hour", "minute", "event", "raw", "proc" })
                {
                    try { SalvageTable(old, table, ref saved); }
                    catch (SqliteException ex) { _log.LogInformation("The rest of {Table} can't be saved: {Error}", table, ex.Message); }
                }
                FillHours();
            }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex) { _log.LogWarning(ex, "Saving rows from the damaged history database stopped early"); }
            try
            {
                lock (_wl)
                {
                    if (_stopSalvage || _queue.IsAddingCompleted) return; // goes on after the restart
                    Exec(_w, $"DELETE FROM meta WHERE key IN ('{SalvageKey}', '{SalvageNamesKey}')");
                    _salvaging = null;
                }
                TellReplaced(saved > 0);
            }
            catch (Exception ex) { _log.LogDebug(ex, "Finishing the copy of the damaged history database"); }
        }) { IsBackground = true, Name = "FanPilot.Salvage", Priority = ThreadPriority.BelowNormal };
        _salvageThread.Start();
    }

    private void TellReplaced(bool kept)
    {
        _replaced = false;
        InsertEvent(DateTimeOffset.UtcNow, "warning", "history", kept
            ? "The history database was damaged and has been replaced. What could still be read of your history was kept; some of it may be missing. The damaged file is deleted after 30 days."
            : "The history database was damaged and has been replaced by a new one. The damaged file is deleted after 30 days.", null, null);
    }

    /// <summary>
    /// Copies what can be read of a table. Nothing in the damaged file is trusted, not even the times and numbers its rows are found by:
    /// a wrong one can end a search early or lead it back. So each range of them is read from both ends. What is left between the two is
    /// halved and tried again. Every step makes the ranges smaller, so this always comes to an end. Times without rows look damaged too when
    /// the page next to them is, so whatever lies next to rows that were found comes first, then the big pieces.
    /// </summary>
    private void SalvageTable(SqliteConnection old, string table, ref long saved)
    {
        long lowest = 946_684_800, highest = 4_102_444_800; // the years 2000 to 2100
        if (table == "event")
        {
            lowest = 1;
            lock (_wl) highest = Scalar(_w, "SELECT seq FROM sqlite_sequence WHERE name = 'event'"); // set by CopyBasics
        }
        long grid = table switch { "hour" => 3600, "minute" => 60, _ => 1 };
        // Halved: how often since the last rows were found.
        var ranges = new PriorityQueue<(long After, long UpTo, int Halved), (int, long)>();
        void Add(long after, long upTo, int halved) { if (upTo > after) ranges.Enqueue((after, upTo, halved), (halved, after - upTo)); }
        if (table == "event") Add(lowest - 1, highest, 0);
        else
        {
            // The last days are searched as closely as the years before them. Nothing should be in the future.
            long end = Math.Clamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 86_400, lowest, highest);
            Add(end, highest, 100);
            for (long days = 4; end >= lowest; days *= 4)
            {
                long start = Math.Max(lowest - 1, end - days * 86_400);
                Add(start, end, 0);
                end = start;
            }
        }
        for (int inVain = 0; inVain < 400_000 && ranges.TryDequeue(out var range, out _);)
        {
            if (_queue.IsAddingCompleted || _stopSalvage) return;
            var (after, upTo, halved) = range;
            var up = ReadRange(old, table, after, upTo, true, grid);
            Save(table, up.Rows, ref saved);
            if (up.More) { Add(up.Last!.Value, upTo, 0); continue; }
            var down = ReadRange(old, table, after, upTo, false, grid);
            Save(table, down.Rows, ref saved);
            if (up.Last == null && down.Last == null)
            {
                if (!up.Damaged && !down.Damaged) continue; // empty
                if (++inVain % 200 == 0) Thread.Sleep(1);
                halved++;
            }
            else halved = 0;
            long from = up.Last ?? after, to = down.Last - 1 ?? upTo;
            if (to - from <= (up.Last == null && down.Last == null ? grid : 0)) continue;
            long middle = from + (to - from) / 2;
            Add(from, middle, halved);
            Add(middle, to, halved);
        }
        if (ranges.Count > 0) _log.LogInformation("Large parts of {Table} can't be read", table);
    }

    /// <summary>Up to about 500 rows from one end of a range. Last: the last one that is certainly right.</summary>
    private (List<object[]> Rows, long? Last, bool More, bool Damaged) ReadRange(SqliteConnection old, string table, long after, long upTo, bool up, long grid)
    {
        var rows = new List<object[]>();
        string key = table == "event" ? "id" : "ts";
        long? last = null;
        int read = 0;
        object[]? held = null;
        long heldKey = 0;
        void Take()
        {
            if (held == null) return;
            last = heldKey;
            read++;
            if (table != "proc" || _savedNames is not { } max || (held[1] is long id && id <= max)) rows.Add(held);
        }
        try
        {
            using var cmd = old.CreateCommand();
            cmd.CommandText = $"SELECT * FROM {table} WHERE {key} > {after} AND {key} <= {upTo} ORDER BY {key} {(up ? "ASC" : "DESC")}";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.GetValue(0) is not long k || k <= after || k > upTo || k % grid != 0) continue; // a damaged row
                if (held != null)
                {
                    // Out of order: one of the two is wrong, and a smaller range will tell which.
                    if (up ? k < heldKey : k > heldKey) return (rows, last, false, true);
                    Take();
                    if (read >= 500 && k != heldKey) return (rows, last, true, false);
                }
                held = new object[r.FieldCount];
                r.GetValues(held);
                heldKey = k;
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode != 1) // SQLITE_ERROR: there is no such table
        {
            Take();
            return (rows, last, false, true);
        }
        Take();
        return (rows, last, false, false);
    }

    private void Save(string table, List<object[]> rows, ref long saved)
    {
        if (rows.Count == 0) return;
        lock (_wl)
        {
            using var tx = _w.BeginTransaction();
            using var write = _w.CreateCommand();
            write.Transaction = tx;
            write.CommandText = $"INSERT OR IGNORE INTO {table} VALUES ({string.Join(",", Enumerable.Range(0, rows[0].Length).Select(i => "$p" + i))})";
            for (int i = 0; i < rows[0].Length; i++) write.Parameters.AddWithValue("$p" + i, DBNull.Value);
            foreach (var row in rows)
            {
                for (int i = 0; i < row.Length; i++) write.Parameters[i].Value = row[i];
                try { saved += write.ExecuteNonQuery(); }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 19 or 20) { /* SQLITE_CONSTRAINT or SQLITE_MISMATCH: a damaged row */ }
            }
            tx.Commit();
        }
        Thread.Sleep(5); // others want to write too
    }

    /// <summary>After saving what was left of a damaged database: the hours that are missing, from their minutes.</summary>
    private void FillHours()
    {
        long oldest, newest;
        lock (_wl) (oldest, newest) = (Scalar(_w, "SELECT MIN(ts) FROM minute"), Scalar(_w, "SELECT MAX(ts) FROM minute"));
        if (newest == 0) return;
        newest = Math.Min(newest, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        for (long h = oldest - oldest % 3600; h <= newest - newest % 3600 - 3600 && !_queue.IsAddingCompleted && !_stopSalvage; h += 3600)
            lock (_wl)
                if (Scalar(_w, $"SELECT COUNT(*) FROM hour WHERE ts = {h}") == 0) RebuildHour(h);
    }

    private readonly Dictionary<string, (long At, int Count)> _failures = new();

    /// <summary>Logs the first failure of a kind in full, then only a line now and then.</summary>
    private void Failed(Exception ex, string what)
    {
        lock (_failures)
        {
            var (at, count) = _failures.GetValueOrDefault(what);
            long now = Environment.TickCount64;
            if (count == 0) _log.LogWarning(ex, "{What} failed", what);
            else if (now - at < 600_000) { _failures[what] = (at, count + 1); return; }
            else _log.LogWarning("{What} keeps failing ({Count} times so far): {Error}", what, count + 1, ex.Message);
            _failures[what] = (now, count + 1);
        }
        if (!IsDamage(ex) || _damaged) return;
        _damaged = true;
        try { File.WriteAllText(DamagedMark, ex.Message); } catch { /* it will be noticed again */ }
        _log.LogError("The history database is damaged. It is replaced shortly.");
    }

    // ------------------------------------------------------------------ writer thread

    private bool _droppedReported;
    /// <summary>The last write failed, for example because the disk is full.</summary>
    private volatile bool _notWritten;

    private void Post(Action write)
    {
        try
        {
            if (_queue.TryAdd(write)) { _droppedReported = false; return; }
            if (!_droppedReported) _log.LogWarning("The history database is too slow or locked; some history is lost");
            _droppedReported = true;
        }
        catch (InvalidOperationException) { /* stopping */ }
    }

    private void WriteLoop()
    {
        foreach (var write in _queue.GetConsumingEnumerable())
        {
            try
            {
                lock (_wl)
                {
                    long before = SQLitePCL.raw.sqlite3_total_changes(_w.Handle);
                    write();
                    SaveEvents();
                    // Most ticks write nothing, which says nothing about the disk.
                    if (SQLitePCL.raw.sqlite3_total_changes(_w.Handle) != before) _notWritten = false;
                }
            }
            catch (Exception ex)
            {
                _notWritten = true;
                Failed(ex, "Writing history");
            }
        }
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() is { } o and not DBNull ? Convert.ToInt64(o, CultureInfo.InvariantCulture) : 0;
    }

    private SqliteConnection OpenRead()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        return c;
    }

    /// <summary>Notices a damaged database also when only reading finds the damage.</summary>
    private T Reading<T>(Func<SqliteConnection, T> read)
    {
        try
        {
            using var con = OpenRead();
            return read(con);
        }
        catch (SqliteException ex) when (IsDamage(ex) && !_inMemory) { Failed(ex, "Reading history"); throw; }
    }

    // ------------------------------------------------------------------ writing

    /// <summary>Maps sensors to persistent slots, registering new ones. Returns slot per sensor index.</summary>
    public int[] MapSlots(IReadOnlyList<SensorInfo> sensors)
    {
        var result = new int[sensors.Count];
        lock (_slotLock)
        {
            for (int i = 0; i < sensors.Count; i++)
            {
                if (!_slotById.TryGetValue(sensors[i].Id, out var slot)) _slotById[sensors[i].Id] = slot = _slotCount++;
                result[i] = slot;
                _newSensors.Add((slot, sensors[i]));
            }
        }
        Post(SaveSensors);
        return result;
    }

    private void SaveSensors()
    {
        List<(int Slot, SensorInfo Sensor)> list;
        lock (_slotLock) list = [.. _newSensors];
        if (list.Count == 0) return;
        using var tx = _w.BeginTransaction();
        foreach (var (slot, s) in list)
        {
            using var cmd = _w.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO sensor(slot, id, name, hardware, hw_type, type, unit) VALUES ($slot, $id, $name, $hw, $hwt, $type, $unit)
                ON CONFLICT(id) DO UPDATE SET name = excluded.name, hardware = excluded.hardware, hw_type = excluded.hw_type
                """;
            cmd.Parameters.AddWithValue("$slot", slot);
            cmd.Parameters.AddWithValue("$id", s.Id);
            cmd.Parameters.AddWithValue("$name", s.Name);
            cmd.Parameters.AddWithValue("$hw", s.HardwareName);
            cmd.Parameters.AddWithValue("$hwt", s.HardwareType);
            cmd.Parameters.AddWithValue("$type", s.Type);
            cmd.Parameters.AddWithValue("$unit", s.Unit);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        lock (_slotLock) _newSensors.RemoveRange(0, list.Count); // only ever added to at the end
    }

    /// <summary>Called every engine tick with the latest values. Only queues them.</summary>
    public void OnTick(DateTimeOffset now, float?[] values, int[] slots, int epoch, AppConfig cfg)
    {
        int log = cfg.LogIntervalSec, poll = cfg.PollIntervalMs;
        Post(() => { if (epoch == _epoch) Record(now, values, slots, log, poll); });
    }

    private void Record(DateTimeOffset now, float?[] values, int[] slots, int logIntervalSec, int pollMs)
    {
        long ts = now.ToUnixTimeSeconds(), ms = now.ToUnixTimeMilliseconds();
        WatchClock(ts);
        int n;
        lock (_slotLock) n = _slotCount;
        var vec = new float[n];
        Array.Fill(vec, float.NaN);
        for (int i = 0; i < values.Length && i < slots.Length; i++)
            if (values[i] is float f) vec[slots[i]] = f;

        var minute = _minute.Add(ts, vec, out var mts);
        SaveSensors();
        if (minute != null)
        {
            WriteMinute(mts, minute);
            // The hour is made from its minutes, so it is complete even when FanPilot was restarted in between.
            long hour = mts - mts % 3600, current = ts - ts % 3600;
            if (hour != current)
            {
                // Including earlier ones that failed.
                for (long h = Math.Max(Math.Min(_hoursDone == 0 ? hour : _hoursDone + 3600, hour), hour - 48 * 3600); h <= hour; h += 3600) { RebuildHour(h); _hoursDone = h; }
            }
        }
        // Some slack, because ticks don't come at exactly the same distance. And the clock may be set back.
        if (ts != _lastRawTs && (ms - _lastRawMs >= logIntervalSec * 1000L - Math.Min(500, pollMs / 2) || ms < _lastRawMs))
        {
            _lastRawMs = ms;
            _lastRawTs = ts;
            WriteRow("raw", ts, MemoryMarshal.AsBytes(vec.AsSpan()));
        }
    }

    /// <summary>Persist the partially filled minute (on shutdown).</summary>
    private void FlushPartial()
    {
        if (_minute.Flush(out var ts) is not { } m) return;
        SaveSensors();
        WriteMinute(ts, m);
        RebuildHour(ts - ts % 3600);
    }

    /// <summary>The newest hour that is known to be complete.</summary>
    private long _hoursDone;

    private void WriteMinute(long ts, byte[] data)
    {
        // There may be a row already: from the run before this one, or because the clock was set back a little.
        if (ReadRow("minute", ts) is { } old)
        {
            var now = MemoryMarshal.Cast<byte, float>(data.AsSpan());
            for (int i = 0; i + 2 < now.Length && i + 2 < old.Length; i += 3)
            {
                if (float.IsNaN(old[i])) continue;
                if (float.IsNaN(now[i])) { now[i] = old[i]; now[i + 1] = old[i + 1]; now[i + 2] = old[i + 2]; continue; }
                now[i] = (now[i] + old[i]) / 2;
                now[i + 1] = Math.Min(now[i + 1], old[i + 1]);
                now[i + 2] = Math.Max(now[i + 2], old[i + 2]);
            }
        }
        WriteRow("minute", ts, data);
    }

    private float[]? ReadRow(string table, long ts)
    {
        using var cmd = _w.CreateCommand();
        cmd.CommandText = $"SELECT v FROM {table} WHERE ts = $ts";
        cmd.Parameters.AddWithValue("$ts", ts);
        byte[] buffer = [];
        return cmd.ExecuteScalar() is byte[] blob ? RowCodec.Decode(blob, ref buffer).ToArray() : null;
    }

    private void RebuildHour(long hour)
    {
        double[] sum = [];
        int[] cnt = [];
        float[] mn = [], mx = [];
        using (var cmd = _w.CreateCommand())
        {
            cmd.CommandText = "SELECT v FROM minute WHERE ts >= $from AND ts < $to";
            cmd.Parameters.AddWithValue("$from", hour);
            cmd.Parameters.AddWithValue("$to", hour + 3600);
            using var r = cmd.ExecuteReader();
            byte[] buffer = [];
            while (r.Read())
            {
                if (r.GetValue(0) is not byte[] blob) continue; // damaged
                var v = RowCodec.Decode(blob, ref buffer);
                int n = v.Length / 3, old = sum.Length;
                if (n > old)
                {
                    Array.Resize(ref sum, n);
                    Array.Resize(ref cnt, n);
                    Array.Resize(ref mn, n);
                    Array.Resize(ref mx, n);
                    Array.Fill(mn, float.PositiveInfinity, old, n - old);
                    Array.Fill(mx, float.NegativeInfinity, old, n - old);
                }
                for (int i = 0; i < n; i++)
                {
                    if (float.IsNaN(v[i * 3])) continue;
                    sum[i] += v[i * 3];
                    cnt[i]++;
                    mn[i] = Math.Min(mn[i], v[i * 3 + 1]);
                    mx[i] = Math.Max(mx[i], v[i * 3 + 2]);
                }
            }
        }
        if (cnt.All(c => c == 0)) return;
        var f = new float[sum.Length * 3];
        for (int i = 0; i < sum.Length; i++)
        {
            f[i * 3] = cnt[i] == 0 ? float.NaN : (float)(sum[i] / cnt[i]);
            f[i * 3 + 1] = cnt[i] == 0 ? float.NaN : mn[i];
            f[i * 3 + 2] = cnt[i] == 0 ? float.NaN : mx[i];
        }
        WriteRow("hour", hour, MemoryMarshal.AsBytes(f.AsSpan()));
    }

    /// <summary>The hours of the last two days once more: after a crash or a write error one may be missing or incomplete.</summary>
    private void RebuildHours()
    {
        try
        {
            long newest = Scalar(_w, "SELECT MAX(ts) FROM minute"), oldest = Scalar(_w, "SELECT MIN(ts) FROM minute");
            if (newest == 0) return;
            newest = Math.Min(newest, DateTimeOffset.UtcNow.ToUnixTimeSeconds()); // rows from a wrong clock
            newest -= newest % 3600;
            // The oldest hour may have lost some of its minutes to the clean-up already; its row is better than what is left.
            long first = oldest % 3600 < 60 ? oldest - oldest % 3600 : oldest - oldest % 3600 + 3600;
            if (ReadRow("hour", oldest - oldest % 3600) == null) first = oldest - oldest % 3600;
            for (long h = Math.Max(first, newest - 48 * 3600); h <= newest; h += 3600) RebuildHour(h);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _hoursDone = newest < now - now % 3600 ? newest : newest - 3600; // later the clean-up may have taken some of its minutes
        }
        catch (Exception ex) { Failed(ex, "Completing the hourly history"); }
    }

    private void WriteRow(string table, long ts, ReadOnlySpan<byte> data)
    {
        using var cmd = _w.CreateCommand();
        cmd.CommandText = $"INSERT OR REPLACE INTO {table}(ts, v) VALUES ($ts, $v)";
        cmd.Parameters.AddWithValue("$ts", ts);
        cmd.Parameters.Add("$v", SqliteType.Blob).Value = RowCodec.Encode(data);
        cmd.ExecuteNonQuery();
    }

    private long EnsureName(string name, SqliteTransaction tx)
    {
        if (_nameIds.TryGetValue(name, out var id)) return id;
        using var cmd = _w.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO pname(name) VALUES ($n) ON CONFLICT(name) DO UPDATE SET name = name RETURNING id";
        cmd.Parameters.AddWithValue("$n", name);
        id = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        _nameIds[name] = id;
        return id;
    }

    public void WriteProcesses(long minuteTs, IReadOnlyCollection<ProcRollup> rows)
    {
        if (rows.Count == 0) return;
        lock (_wl)
        {
            try
            {
                using var tx = _w.BeginTransaction();
                foreach (var r in rows)
                {
                    var nid = EnsureName(r.Name, tx);
                    using var cmd = _w.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT OR REPLACE INTO proc(ts, name_id, cpu, cpu_max, mem, gpu, gpu_max, n) VALUES ($ts, $nid, $cpu, $cpumax, $mem, $gpu, $gpumax, $n)";
                    cmd.Parameters.AddWithValue("$ts", minuteTs);
                    cmd.Parameters.AddWithValue("$nid", nid);
                    cmd.Parameters.AddWithValue("$cpu", Hundredths(r.Cpu));
                    cmd.Parameters.AddWithValue("$cpumax", Hundredths(r.CpuPeak));
                    cmd.Parameters.AddWithValue("$mem", (long)Math.Round(r.MemMb));
                    cmd.Parameters.AddWithValue("$gpu", Hundredths(r.Gpu));
                    cmd.Parameters.AddWithValue("$gpumax", Hundredths(r.GpuPeak));
                    cmd.Parameters.AddWithValue("$n", r.Instances);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch (Exception ex) { _nameIds.Clear(); Failed(ex, "Writing process history"); } // what was not saved has no number
        }
    }

    private static long Hundredths(double percent) => (long)Math.Round(percent * 100);

    /// <summary>Early builds stored process samples as REAL columns with a separate index: convert them in place.</summary>
    private void MigrateProcTable(SqliteConnection w)
    {
        using var check = w.CreateCommand();
        check.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'proc'";
        if (check.ExecuteScalar() is not string sql || sql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase)) return;
        using var tx = w.BeginTransaction();
        using var cmd = w.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            CREATE TABLE proc_new{ProcColumns};
            INSERT OR REPLACE INTO proc_new
                SELECT ts, name_id, CAST(ROUND(cpu * 100) AS INTEGER), CAST(ROUND(cpu_max * 100) AS INTEGER), CAST(ROUND(mem) AS INTEGER),
                       CAST(ROUND(gpu * 100) AS INTEGER), CAST(ROUND(gpu_max * 100) AS INTEGER), n
                FROM proc;
            DROP TABLE proc;
            ALTER TABLE proc_new RENAME TO proc;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
        _log.LogInformation("Converted process history to the compact format");
    }

    public void SetProcessInfo(string name, string? description, string? path)
    {
        lock (_wl)
        {
            try
            {
                using var tx = _w.BeginTransaction();
                var id = EnsureName(name, tx);
                using var cmd = _w.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE pname SET descr = COALESCE($d, descr), path = COALESCE($p, path) WHERE id = $id";
                cmd.Parameters.AddWithValue("$d", (object?)description ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$p", (object?)path ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
                tx.Commit();
            }
            catch (Exception ex) { _nameIds.Clear(); _log.LogDebug(ex, "pname update failed"); }
        }
    }

    /// <summary>
    /// Events that aren't in the database yet, oldest first; also the lock for <see cref="_lastEvent"/>. They can be read from here, so that
    /// an alert is noticed even while nothing can be written.
    /// </summary>
    private readonly List<EventRow> _unsaved = new();
    private long _lastEvent;

    /// <summary>Adds an event to the log.</summary>
    public void InsertEvent(DateTimeOffset ts, string level, string kind, string message, string? sensorId, double? value)
    {
        lock (_unsaved)
        {
            _unsaved.Add(new EventRow(++_lastEvent, ts.ToUnixTimeSeconds(), level, kind, message, sensorId, value is double d && double.IsFinite(d) ? d : null));
            if (_unsaved.Count > 500) _unsaved.RemoveAt(0);
        }
        Post(() => { }); // every write saves them
    }

    private void SaveEvents()
    {
        while (true)
        {
            EventRow e;
            lock (_unsaved)
            {
                if (_unsaved.Count == 0) return;
                e = _unsaved[0];
            }
            using var cmd = _w.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO event(id, ts, level, kind, message, sensor, value) VALUES ($id, $ts, $l, $k, $m, $s, $v)";
            cmd.Parameters.AddWithValue("$id", e.Id);
            cmd.Parameters.AddWithValue("$ts", e.Ts);
            cmd.Parameters.AddWithValue("$l", e.Level);
            cmd.Parameters.AddWithValue("$k", e.Kind);
            cmd.Parameters.AddWithValue("$m", e.Message);
            cmd.Parameters.AddWithValue("$s", (object?)e.SensorId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$v", (object?)e.Value ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            lock (_unsaved) _unsaved.Remove(e);
        }
    }

    /// <summary>Another database is in use, with events up to this number.</summary>
    private void NumberEvents(long last)
    {
        lock (_unsaved)
        {
            _lastEvent = last;
            for (int i = 0; i < _unsaved.Count; i++) _unsaved[i] = _unsaved[i] with { Id = ++_lastEvent };
        }
    }

    /// <summary>Puts the events of the database that was in use until now in front of those that are still to be saved.</summary>
    private void KeepEvents(SqliteConnection old)
    {
        List<EventRow> events;
        try { events = QueryEvents(old, null, null, null, null, null, 500); }
        catch (SqliteException ex) { _log.LogWarning(ex, "Events could not be moved to the history database"); return; }
        events.Reverse(); // oldest first
        lock (_unsaved)
        {
            long last = _lastEvent - _unsaved.Count;
            _unsaved.InsertRange(0, events);
            NumberEvents(last);
        }
    }

    // ------------------------------------------------------------------ reading

    private static int TierPeriod(string tier, int rawSec) => tier switch { "hour" => 3600, "minute" => 60, _ => rawSec };

    /// <summary>
    /// The finest tier that is not too much data for the span and has rows from as early in it as the coarser ones. How far back a tier goes
    /// altogether says nothing: a few rows from a wrong clock can be years older than the rest.
    /// </summary>
    private static string ChooseTier(SqliteConnection con, long from, long to)
    {
        long span = Math.Max(1, to - from);
        long First(string table) => Scalar(con, $"SELECT MIN(ts) FROM {table} WHERE ts >= {from}") is > 0 and var t ? t : long.MaxValue;
        long minute = First("minute"), hour = First("hour");
        if (span <= 12 * 3600 && First("raw") is var raw && raw - 120 <= minute && raw - 3700 <= hour) return "raw";
        if (span <= 10 * 86400L && minute - 3700 <= hour) return "minute";
        return "hour";
    }

    private static string[] Chain(string tier) => tier switch { "hour" => ["hour", "minute", "raw"], "minute" => ["minute", "raw"], _ => ["raw"] };

    // Nothing outside these can have been recorded; also keeps the arithmetic below from overflowing.
    private const long MinTime = 0, MaxTime = 253_402_300_799;

    private static void ClampRange(ref long from, ref long to)
    {
        from = Math.Clamp(from, MinTime, MaxTime - 60);
        to = Math.Clamp(to, MinTime, MaxTime);
        if (to <= from) to = from + 60;
    }

    private int[] SlotsFor(IReadOnlyList<string> ids)
    {
        lock (_slotLock) return ids.Select(id => _slotById.TryGetValue(id, out var s) ? s : -1).ToArray();
    }

    /// <summary>
    /// Reads rows of one tier in [from, to]; returns the last timestamp read (or -1).
    /// The callback receives (ts, values-span, isRollup).
    /// </summary>
    private static long ReadTier(SqliteConnection con, string tier, long from, long to, int period, RowHandler onRow)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = $"SELECT ts, v FROM {tier} WHERE ts > $from AND ts <= $to ORDER BY ts";
        cmd.Parameters.AddWithValue("$from", from - (tier == "raw" ? 1 : period));
        cmd.Parameters.AddWithValue("$to", EndOf(tier, to));
        using var r = cmd.ExecuteReader();
        long last = -1;
        byte[] buffer = [];
        while (r.Read())
        {
            var ts = r.GetInt64(0);
            if (r.GetValue(1) is not byte[] blob) continue; // damaged
            onRow(Math.Max(ts, from), RowCodec.Decode(blob, ref buffer), tier != "raw");
            last = ts;
        }
        return last;
    }

    /// <summary>After a restart the current hour already has a row, but only for its first part: leave it to the finer tiers.</summary>
    private static long EndOf(string tier, long to)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return tier == "hour" ? Math.Min(to, now - now % 3600 - 1) : to;
    }

    private delegate void RowHandler(long ts, ReadOnlySpan<float> v, bool rollup);

    public HistoryResult Query(IReadOnlyList<string> ids, long from, long to, int points, AppConfig cfg) => Reading(con => Query(con, ids, from, to, points, cfg));

    private HistoryResult Query(SqliteConnection con, IReadOnlyList<string> ids, long from, long to, int points, AppConfig cfg)
    {
        points = Math.Clamp(points, 10, 5000);
        ClampRange(ref from, ref to);
        long span = to - from;
        var tier = ChooseTier(con, from, to);
        int tierSec = TierPeriod(tier, cfg.LogIntervalSec);
        long step = Math.Max(tierSec, (long)Math.Ceiling(span / (double)points));
        int nb = (int)(span / step) + 1;
        int ns = ids.Count;
        var slots = SlotsFor(ids);

        var sum = new double[ns * nb];
        var weight = new double[ns * nb]; // seconds each average stands for, because one bucket can mix tiers
        var mn = new float[ns * nb];
        var mx = new float[ns * nb];
        Array.Fill(mn, float.PositiveInfinity);
        Array.Fill(mx, float.NegativeInfinity);

        int period = tierSec;
        void OnRow(long ts, ReadOnlySpan<float> v, bool rollup)
        {
            int b = (int)((ts - from) / step);
            if (b < 0 || b >= nb) return;
            for (int s = 0; s < ns; s++)
            {
                int slot = slots[s];
                if (slot < 0) continue;
                float avg, lo, hi;
                if (rollup)
                {
                    int k = slot * 3;
                    if (k + 2 >= v.Length) continue;
                    avg = v[k]; lo = v[k + 1]; hi = v[k + 2];
                }
                else
                {
                    if (slot >= v.Length) continue;
                    avg = lo = hi = v[slot];
                }
                if (float.IsNaN(avg)) continue;
                int idx = s * nb + b;
                sum[idx] += avg * (double)period;
                weight[idx] += period;
                if (lo < mn[idx]) mn[idx] = lo;
                if (hi > mx[idx]) mx[idx] = hi;
            }
        }

        long cursor = from;
        foreach (var t in Chain(tier))
        {
            if (cursor > to) break;
            period = TierPeriod(t, cfg.LogIntervalSec);
            long last = ReadTier(con, t, cursor, to, period, OnRow);
            if (last >= 0) cursor = last + period;
        }

        var times = new List<long>(nb);
        var keep = new List<int>(nb);
        for (int b = 0; b < nb; b++)
        {
            bool any = false;
            for (int s = 0; s < ns && !any; s++) any = weight[s * nb + b] > 0;
            if (!any) continue;
            keep.Add(b);
            times.Add(Math.Min(to, from + b * step + step / 2));
        }

        var series = new Dictionary<string, SeriesData>(ns);
        for (int s = 0; s < ns; s++)
        {
            var avg = new float?[keep.Count];
            var lo = new float?[keep.Count];
            var hi = new float?[keep.Count];
            for (int k = 0; k < keep.Count; k++)
            {
                int idx = s * nb + keep[k];
                if (weight[idx] == 0) continue;
                avg[k] = (float)Math.Round(sum[idx] / weight[idx], 2);
                lo[k] = (float)Math.Round(mn[idx], 2);
                hi[k] = (float)Math.Round(mx[idx], 2);
            }
            series[ids[s]] = new SeriesData { Avg = avg, Min = lo, Max = hi };
        }

        return new HistoryResult { From = from, To = to, Step = step, Tier = tier, T = times.ToArray(), Series = series };
    }

    /// <summary>Writes a CSV (one column per sensor) for the range, using the finest tier available.</summary>
    public async Task ExportCsvAsync(TextWriter w, IReadOnlyList<string> ids, IReadOnlyList<string> headers, long from, long to, AppConfig cfg, CancellationToken ct)
    {
        try { await ExportAsync(w, ids, headers, from, to, cfg, ct); }
        catch (SqliteException ex) when (IsDamage(ex)) { Failed(ex, "Exporting history"); throw; }
    }

    private async Task ExportAsync(TextWriter w, IReadOnlyList<string> ids, IReadOnlyList<string> headers, long from, long to, AppConfig cfg, CancellationToken ct)
    {
        ClampRange(ref from, ref to);
        var slots = SlotsFor(ids);
        string? head = "time,utc," + string.Join(",", headers.Select(CsvEscape)); // written once the database has answered
        using var con = OpenRead();
        var sb = new StringBuilder();
        byte[] buffer = [];
        long cursor = from;
        // Like the chart: the newest minutes are not in the coarser tiers yet.
        foreach (var tier in Chain(ChooseTier(con, from, to)))
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = $"SELECT ts, v FROM {tier} WHERE ts >= $from AND ts <= $to ORDER BY ts";
            cmd.Parameters.AddWithValue("$from", cursor);
            cmd.Parameters.AddWithValue("$to", EndOf(tier, to));
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                long ts = r.GetInt64(0);
                if (r.GetValue(1) is not byte[] blob) continue; // damaged
                if (head != null) { await w.WriteLineAsync(head); head = null; }
                await w.WriteLineAsync(CsvLine(sb, ts, RowCodec.Decode(blob, ref buffer), slots, tier != "raw"));
                cursor = ts + TierPeriod(tier, cfg.LogIntervalSec);
            }
        }
        if (head != null) await w.WriteLineAsync(head);
    }

    /// <summary>The ones of these sensors that have (or can have) history.</summary>
    public List<string> Known(IEnumerable<string> ids)
    {
        lock (_slotLock) return ids.Where(_slotById.ContainsKey).ToList();
    }

    private static string CsvLine(StringBuilder sb, long unixTs, ReadOnlySpan<float> v, int[] slots, bool rollup)
    {
        sb.Clear();
        // Local time in a form spreadsheets understand, and UTC, which stays unambiguous when the clocks change.
        var ts = DateTimeOffset.FromUnixTimeSeconds(unixTs);
        sb.Append(ts.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        sb.Append(',').Append(ts.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        foreach (var slot in slots)
        {
            sb.Append(',');
            int k = rollup ? slot * 3 : slot;
            if (slot >= 0 && k < v.Length && !float.IsNaN(v[k])) sb.Append(v[k].ToString("0.###", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static string CsvEscape(string s)
    {
        if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s; // a spreadsheet would run it as a formula
        return s.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    public List<ProcAggRow> QueryProcesses(long from, long to, int limit, string sort) => Reading(con => QueryProcesses(con, from, to, limit, sort));

    private static List<ProcAggRow> QueryProcesses(SqliteConnection con, long from, long to, int limit, string sort)
    {
        var order = sort switch { "gpu" => "gpu", "mem" => "mem", "peak" => "cpu_peak", _ => "cpu" };
        using var cmd = con.CreateCommand();
        cmd.CommandText = $"""
            WITH m AS (SELECT MAX(1, COUNT(DISTINCT ts)) AS mins FROM proc WHERE ts >= $from AND ts <= $to)
            SELECT n.name, n.descr,
                   SUM(p.cpu) / 100.0 / m.mins AS cpu, MAX(p.cpu_max) / 100.0 AS cpu_peak, AVG(p.mem) AS mem,
                   SUM(p.gpu) / 100.0 / m.mins AS gpu, MAX(p.gpu_max) / 100.0 AS gpu_peak, MAX(p.n) AS inst, COUNT(*) AS minutes
            FROM proc p JOIN pname n ON n.id = p.name_id, m
            WHERE p.ts >= $from AND p.ts <= $to
            GROUP BY p.name_id
            ORDER BY {order} DESC
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$from", from);
        cmd.Parameters.AddWithValue("$to", to);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        using var r = cmd.ExecuteReader();
        var list = new List<ProcAggRow>();
        while (r.Read())
        {
            if (r.IsDBNull(0) || r.IsDBNull(2)) continue; // damaged
            list.Add(new ProcAggRow(
                r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1),
                Math.Round(r.GetDouble(2), 2), Math.Round(r.IsDBNull(3) ? 0 : r.GetDouble(3), 2),
                Math.Round(r.IsDBNull(4) ? 0 : r.GetDouble(4), 1),
                Math.Round(r.IsDBNull(5) ? 0 : r.GetDouble(5), 2), Math.Round(r.IsDBNull(6) ? 0 : r.GetDouble(6), 2),
                r.IsDBNull(7) ? 1 : (int)Math.Clamp(r.GetInt64(7), 1, 100_000), r.GetInt32(8)));
        }
        return list;
    }

    public string? GetProcessPath(string name)
    {
        using var con = OpenRead();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT path FROM pname WHERE name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        return cmd.ExecuteScalar() as string;
    }

    /// <param name="beforeId">Only events older than this one, for loading the list in pages.</param>
    public List<EventRow> QueryEvents(long? sinceId, long? beforeId, long? from, long? to, string? minLevel, int limit)
    {
        limit = Math.Clamp(limit, 1, 5000);
        List<EventRow> unsaved; // first: one that is saved meanwhile is then in both, not in neither
        lock (_unsaved)
            unsaved = _unsaved.Where(e => !(e.Id <= sinceId || e.Id >= beforeId || e.Ts < from || e.Ts > to)
                && (minLevel is not ("warning" or "critical") || e.Level == "critical" || e.Level == minLevel)).ToList();
        var saved = Reading(con => QueryEvents(con, sinceId, beforeId, from, to, minLevel, limit));
        return unsaved.Count == 0 ? saved : saved.Concat(unsaved).DistinctBy(e => e.Id).OrderByDescending(e => e.Id).Take(limit).ToList();
    }

    private static List<EventRow> QueryEvents(SqliteConnection con, long? sinceId, long? beforeId, long? from, long? to, string? minLevel, int limit)
    {
        using var cmd = con.CreateCommand();
        var where = new List<string>();
        if (sinceId is long sid) { where.Add("id > $sid"); cmd.Parameters.AddWithValue("$sid", sid); }
        if (beforeId is long bid) { where.Add("id < $bid"); cmd.Parameters.AddWithValue("$bid", bid); }
        if (from is long f) { where.Add("ts >= $from"); cmd.Parameters.AddWithValue("$from", f); }
        if (to is long t) { where.Add("ts <= $to"); cmd.Parameters.AddWithValue("$to", t); }
        if (minLevel == "warning") where.Add("level IN ('warning','critical')");
        else if (minLevel == "critical") where.Add("level = 'critical'");
        cmd.CommandText = "SELECT id, ts, level, kind, message, sensor, value FROM event"
                          + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                          + " ORDER BY id DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<EventRow>();
        while (r.Read())
            if (!r.IsDBNull(1) && !r.IsDBNull(2) && !r.IsDBNull(3) && !r.IsDBNull(4)) // damaged otherwise
                list.Add(new EventRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetDouble(6)));
        return list;
    }

    // ------------------------------------------------------------------ maintenance

    private const long Jump = 2 * 86400, HoldMs = 86_400_000;

    /// <summary>The newest time that was not reached by a jump ahead.</summary>
    private long _clockOk;
    /// <summary>For how much longer (ms of running) nothing is deleted.</summary>
    private long _holdLeft;
    private long _watchedAt, _clockSavedAt, _lastTs, _steadyMs;
    /// <summary>The time jumped ahead and is not trusted yet.</summary>
    private bool _ahead;
    private long _namesPruned = long.MinValue;

    private void LoadClock(SqliteConnection w)
    {
        _clockOk = Scalar(w, "SELECT value FROM meta WHERE key = 'clock_ok'");
        _holdLeft = Scalar(w, "SELECT value FROM meta WHERE key = 'purge_hold_ms'");
        if (_clockOk == 0) _clockOk = Scalar(w, "SELECT MAX(ts) FROM raw");
        _watchedAt = 0;
    }

    private void SaveClock()
    {
        _clockSavedAt = Environment.TickCount64;
        Exec(_w, $"INSERT OR REPLACE INTO meta(key, value) VALUES ('clock_ok', {_clockOk}), ('purge_hold_ms', {_holdLeft})");
    }

    /// <summary>
    /// A clock that is wrong by years (an empty mainboard battery, say) would make the whole history look expired. When the time
    /// jumps ahead, deleting waits until FanPilot has run for a day: by then Windows has corrected it, or the PC really was off for
    /// that long. Kept in the database, because a restart must not end the wait. The clock never makes anything be deleted: whether it
    /// was wrong before or is wrong now can't be told apart, and rows with a date in the future do no harm.
    /// </summary>
    private void WatchClock(long ts)
    {
        long up = Environment.TickCount64, passed = _watchedAt == 0 ? 0 : Math.Min(up - _watchedAt, 10_000);
        _watchedAt = up;
        bool save = up - _clockSavedAt > 600_000;
        if (_lastTs != 0 && Math.Abs(ts - _lastTs) > Jump) _hoursDone = 0;
        _lastTs = ts;
        _ahead = _clockOk != 0 && ts - _clockOk > Jump;
        if (_ahead)
        {
            // Goes on counting after a while with a clock that is behind, as in a PC that starts in 2020 every morning.
            _steadyMs = 0;
            if (_holdLeft <= 0) { _holdLeft = HoldMs; save = true; }
            else if ((_holdLeft -= passed) <= 0) { _ahead = false; _holdLeft = 0; _clockOk = ts; save = true; }
        }
        else if (_clockOk - ts > Jump)
        {
            // The trusted time itself was wrong when this one lasts as long.
            if ((_steadyMs += passed) >= HoldMs) { _steadyMs = 0; _clockOk = ts; save = true; }
        }
        else
        {
            _clockOk = Math.Max(_clockOk, ts);
            if (_holdLeft > 0 && (_steadyMs += passed) >= 3_600_000) { _steadyMs = 0; _holdLeft = 0; save = true; }
        }
        if (save) SaveClock();
    }

    /// <summary>Deletes what is older than the settings say. Returns false when nothing was deleted because the clock may be wrong.</summary>
    /// <param name="force">Also when the clock may be wrong.</param>
    /// <param name="quiet">For the hourly run: a failure is only logged, and the next run tries again.</param>
    public bool Purge(AppConfig cfg, bool force = false, bool quiet = true)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool names = false;
        lock (_wl)
        {
            try
            {
                WatchClock(now);
                if (_ahead && !force) return false;
                if (_ahead) { _ahead = false; _holdLeft = 0; _clockOk = now; SaveClock(); }
                using (var tx = _w.BeginTransaction())
                {
                    void Run(string sql, long cut)
                    {
                        using var cmd = _w.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = sql;
                        cmd.Parameters.AddWithValue("$cut", cut);
                        cmd.ExecuteNonQuery();
                    }
                    void Del(string table, int days) => Run($"DELETE FROM {table} WHERE ts < $cut", now - days * 86400L);
                    Del("raw", _inMemory ? 1 : cfg.RawRetentionDays);
                    Del("minute", _inMemory ? 1 : cfg.MinuteRetentionDays);
                    Del("hour", cfg.HourRetentionDays);
                    Del("proc", cfg.ProcessRetentionDays);
                    Del("event", cfg.EventRetentionDays);
                    // Names of programs without any samples left. Reads the whole table, so once a day is enough.
                    // Not while old samples are still being copied: their names would look unused, and the numbers be given out again.
                    names = _salvage == null && _salvaging == null && (Environment.TickCount64 - _namesPruned > 86_400_000 || _namesPruned == long.MinValue);
                    if (names) Run("DELETE FROM pname WHERE $cut = $cut AND id NOT IN (SELECT DISTINCT name_id FROM proc)", 0);
                    tx.Commit();
                }
                if (names) { _namesPruned = Environment.TickCount64; LoadNames(_w); }
                Exec(_w, "PRAGMA incremental_vacuum(4000);");
                Exec(_w, "PRAGMA wal_checkpoint(PASSIVE);");
            }
            catch (Exception ex)
            {
                Failed(ex, "Cleaning up history");
                if (force || !quiet) throw;
                names = false;
            }
        }
        if (names) NamesCleared?.Invoke();
        // Damaged databases that were set aside are history too, and as large.
        foreach (var f in DamagedFiles())
        {
            var day = Path.GetFileName(f)[(Path.GetFileName(_dbPath) + ".corrupt-").Length..].Split('-')[0];
            if (!DateTime.TryParseExact(day, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var made) || DateTime.Now - made < TimeSpan.FromDays(31)) continue;
            if (_salvaging is { } busy && f.StartsWith(busy, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(f); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogDebug(ex, "{File} could not be deleted", f); }
        }
        return true;
    }

    private string[] DamagedFiles() => Directory.GetFiles(Path.GetDirectoryName(_dbPath)!, Path.GetFileName(_dbPath) + ".corrupt-*");

    public void DeleteAll()
    {
        // In a damaged database nothing can be deleted, so a new one takes its place first.
        ReplaceDamaged(force: true);
        try { DeleteEverything(); }
        catch (SqliteException ex) when (IsDamage(ex) && !_inMemory)
        {
            Failed(ex, "Deleting history");
            ReplaceDamaged(force: true);
            DeleteEverything();
        }
    }

    private volatile bool _oldRowsLeft;

    /// <summary>Moves the log into the file and empties it. False when something is still reading the history: SQLite doesn't treat that as an error.</summary>
    private bool TruncateLog()
    {
        using var cmd = _w.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        using var r = cmd.ExecuteReader();
        return r.Read() && r.GetInt64(0) == 0;
    }

    /// <summary>Takes deleted rows out of the files as soon as nothing reads the history any more.</summary>
    public void FinishDeleting()
    {
        if (!_oldRowsLeft) return;
        lock (_wl)
            if (!_inMemory) _oldRowsLeft = !TruncateLog();
    }

    private void DeleteEverything()
    {
        if (!TryUseFile()) throw new InvalidOperationException("The history database can't be opened now, probably because another program is using it. Nothing was deleted. Try again later.");
        // Still copying from a damaged database: that would bring old rows back.
        StopSalvage();
        _replaced = false;
        lock (_wl)
        {
            using (var tx = _w.BeginTransaction())
            {
                foreach (var t in new[] { "raw", "minute", "hour", "proc", "pname", "event" })
                {
                    using var cmd = _w.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = $"DELETE FROM {t}";
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            Exec(_w, $"DELETE FROM meta WHERE key IN ('{SalvageKey}', '{SalvageNamesKey}')");
            _salvaging = null;
            lock (_unsaved) _unsaved.Clear();
            _nameIds.Clear();
            _minute.Clear();
            Exec(_w, "PRAGMA wal_checkpoint(TRUNCATE);");
            Exec(_w, "VACUUM;");
            _oldRowsLeft = !TruncateLog(); // the smaller database is in the log until now, and the old rows still in the file
        }
        NamesCleared?.Invoke();
        // Damaged databases that were set aside are history too.
        var left = new List<string>();
        foreach (var f in DamagedFiles())
            try { File.Delete(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogWarning(ex, "{File} could not be deleted", f); left.Add(Path.GetFileName(f)); }
        if (left.Count > 0) throw new InvalidOperationException($"The history was deleted, except for an older damaged copy that another program is using: {string.Join(", ", left)}. Try again later.");
    }

    public object Stats(bool withPath = true) => Reading(con => Stats(con, withPath));

    private object Stats(SqliteConnection con, bool withPath)
    {
        long Scalar(string sql)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = sql;
            var o = cmd.ExecuteScalar();
            return o is null or DBNull ? 0 : Convert.ToInt64(o, CultureInfo.InvariantCulture);
        }
        long size = 0;
        foreach (var f in DamagedFiles().Concat([_dbPath, _dbPath + "-wal"]))
            if (File.Exists(f)) size += new FileInfo(f).Length;
        return new
        {
            path = withPath ? _dbPath : null,
            saved = !_inMemory && !_notWritten,
            sizeBytes = size,
            sensors = _slotCount,
            raw = new { rows = Scalar("SELECT COUNT(*) FROM raw"), oldest = Scalar("SELECT MIN(ts) FROM raw") },
            minute = new { rows = Scalar("SELECT COUNT(*) FROM minute"), oldest = Scalar("SELECT MIN(ts) FROM minute") },
            hour = new { rows = Scalar("SELECT COUNT(*) FROM hour"), oldest = Scalar("SELECT MIN(ts) FROM hour") },
            processes = new { rows = Scalar("SELECT COUNT(*) FROM proc"), oldest = Scalar("SELECT MIN(ts) FROM proc") },
            events = new { rows = Scalar("SELECT COUNT(*) FROM event") },
        };
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        bool idle = _writer.Join(TimeSpan.FromSeconds(4));
        if (!idle) { _log.LogWarning("The history database is locked; the last rows are lost"); return; }
        lock (_wl)
        {
            try { FlushPartial(); } catch (Exception ex) { Failed(ex, "Writing the last minute"); }
            try { Exec(_w, "PRAGMA wal_checkpoint(TRUNCATE);"); } catch { /* ignore */ }
            _w.Dispose();
        }
        SqliteConnection.ClearAllPools();
    }

    /// <summary>Running avg/min/max per slot for one time bucket.</summary>
    private sealed class Accumulator(int period)
    {
        private long _bucket = -1;
        private double[] _sum = [];
        private int[] _cnt = [];
        private float[] _min = [];
        private float[] _max = [];

        public byte[]? Add(long ts, float[] vec, out long flushed)
        {
            long b = ts - ts % period;
            byte[]? result = null;
            flushed = 0;
            if (_bucket != -1 && b != _bucket)
            {
                result = Build();
                flushed = _bucket;
                Reset(vec.Length);
            }
            if (_bucket == -1) Reset(vec.Length);
            _bucket = b;
            if (vec.Length > _sum.Length) Grow(vec.Length);
            for (int i = 0; i < vec.Length; i++)
            {
                var v = vec[i];
                if (float.IsNaN(v)) continue;
                _sum[i] += v;
                _cnt[i]++;
                if (v < _min[i]) _min[i] = v;
                if (v > _max[i]) _max[i] = v;
            }
            return result;
        }

        public byte[]? Flush(out long bucket)
        {
            bucket = _bucket;
            if (_bucket == -1 || _cnt.All(c => c == 0)) return null;
            return Build();
        }

        public void Clear() => _bucket = -1;

        private byte[] Build()
        {
            var n = _sum.Length;
            var f = new float[n * 3];
            for (int i = 0; i < n; i++)
            {
                if (_cnt[i] == 0) { f[i * 3] = f[i * 3 + 1] = f[i * 3 + 2] = float.NaN; continue; }
                f[i * 3] = (float)(_sum[i] / _cnt[i]);
                f[i * 3 + 1] = _min[i];
                f[i * 3 + 2] = _max[i];
            }
            return MemoryMarshal.AsBytes(f.AsSpan()).ToArray();
        }

        private void Reset(int n)
        {
            _sum = new double[n];
            _cnt = new int[n];
            _min = new float[n];
            _max = new float[n];
            Array.Fill(_min, float.PositiveInfinity);
            Array.Fill(_max, float.NegativeInfinity);
        }

        private void Grow(int n)
        {
            int old = _sum.Length;
            Array.Resize(ref _sum, n);
            Array.Resize(ref _cnt, n);
            Array.Resize(ref _min, n);
            Array.Resize(ref _max, n);
            for (int i = old; i < n; i++) { _min[i] = float.PositiveInfinity; _max[i] = float.NegativeInfinity; }
        }
    }
}

/// <summary>
/// Rows are float32 arrays stored deflate-compressed: about 3x smaller, lossless, and cheap at one
/// row every couple of seconds. Layout: 0x5A, uncompressed length (int32 LE), deflate data, and one
/// padding byte when needed so a compressed row is never a multiple of 4 bytes long. Plain float rows
/// (always a multiple of 4 bytes, written by early versions) are still read as they are.
/// </summary>
internal static class RowCodec
{
    private const byte Magic = 0x5A;
    private const int MaxLength = 16 << 20;

    public static byte[] Encode(ReadOnlySpan<byte> data)
    {
        var ms = new MemoryStream(data.Length / 2 + 16);
        Span<byte> head = stackalloc byte[5];
        head[0] = Magic;
        BinaryPrimitives.WriteInt32LittleEndian(head[1..], data.Length);
        ms.Write(head);
        using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        if (ms.Length % 4 == 0) ms.WriteByte(0);
        return ms.ToArray();
    }

    /// <summary>Decodes a row; the result may live in <paramref name="buffer"/>, so use it before decoding the next row.</summary>
    public static ReadOnlySpan<float> Decode(byte[] blob, ref byte[] buffer)
    {
        if (blob.Length % 4 == 0) return MemoryMarshal.Cast<byte, float>(blob);
        if (blob.Length < 6 || blob[0] != Magic) return [];
        int n = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(1));
        if (n <= 0 || n > MaxLength || n % 4 != 0) return [];
        if (buffer.Length < n) buffer = new byte[Math.Max(n, buffer.Length * 2)];
        try
        {
            using var z = new DeflateStream(new MemoryStream(blob, 5, blob.Length - 5, writable: false), CompressionMode.Decompress);
            z.ReadExactly(buffer, 0, n);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { return []; }
        return MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, n));
    }
}
