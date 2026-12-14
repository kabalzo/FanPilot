using System.Buffers.Binary;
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

    private readonly string _cs;
    private readonly string _dbPath;
    private readonly ILogger _log;
    private readonly SqliteConnection _w;
    private readonly object _wl = new();
    private readonly Dictionary<string, int> _slotById = new();
    private readonly Dictionary<string, long> _nameIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Accumulator _minute = new(60);
    private readonly Accumulator _hour = new(3600);
    private long _lastRawTs;
    private int _slotCount;

    public HistoryStore(AppPaths paths, ILogger<HistoryStore> log)
    {
        _log = log;
        _dbPath = paths.DbFile;
        _cs = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DbFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 15,
        }.ToString();
        _w = new SqliteConnection(_cs);
        _w.Open();
        Exec(_w, "PRAGMA auto_vacuum=INCREMENTAL;");
        Exec(_w, "PRAGMA journal_mode=WAL;");
        Exec(_w, "PRAGMA synchronous=NORMAL;");
        Exec(_w, "PRAGMA temp_store=MEMORY;");
        MigrateProcTable();
        Exec(_w, Schema);

        using (var cmd = _w.CreateCommand())
        {
            cmd.CommandText = "SELECT slot, id FROM sensor";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var slot = r.GetInt32(0);
                _slotById[r.GetString(1)] = slot;
                _slotCount = Math.Max(_slotCount, slot + 1);
            }
        }
        using (var cmd = _w.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name FROM pname";
            using var r = cmd.ExecuteReader();
            while (r.Read()) _nameIds[r.GetString(1)] = r.GetInt64(0);
        }
        _log.LogInformation("History database ready ({Slots} known sensors) at {Path}", _slotCount, paths.DbFile);
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection OpenRead()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        return c;
    }

    // ------------------------------------------------------------------ writing

    /// <summary>Maps sensors to persistent slots, registering new ones. Returns slot per sensor index.</summary>
    public int[] MapSlots(IReadOnlyList<SensorInfo> sensors)
    {
        lock (_wl)
        {
            var result = new int[sensors.Count];
            using var tx = _w.BeginTransaction();
            for (int i = 0; i < sensors.Count; i++)
            {
                var s = sensors[i];
                if (!_slotById.TryGetValue(s.Id, out var slot))
                {
                    slot = _slotCount++;
                    _slotById[s.Id] = slot;
                }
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
                result[i] = slot;
            }
            tx.Commit();
            return result;
        }
    }

    /// <summary>Called every engine tick with the latest values.</summary>
    public void OnTick(DateTimeOffset now, float?[] values, int[] slots, int logIntervalSec)
    {
        long ts = now.ToUnixTimeSeconds();
        lock (_wl)
        {
            var vec = new float[_slotCount];
            Array.Fill(vec, float.NaN);
            for (int i = 0; i < values.Length && i < slots.Length; i++)
                if (values[i] is float f) vec[slots[i]] = f;

            try
            {
                if (_minute.Add(ts, vec, out var mts) is { } mblob) WriteRow("minute", mts, mblob);
                if (_hour.Add(ts, vec, out var hts) is { } hblob) WriteRow("hour", hts, hblob);
                if (ts - _lastRawTs >= logIntervalSec)
                {
                    WriteRow("raw", ts, MemoryMarshal.AsBytes(vec.AsSpan()));
                    _lastRawTs = ts;
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "History write failed");
            }
        }
    }

    /// <summary>Persist the partially filled minute/hour buckets (on shutdown).</summary>
    public void FlushPartial()
    {
        lock (_wl)
        {
            try
            {
                if (_minute.Flush(out var mts) is { } m) WriteRow("minute", mts, m);
                if (_hour.Flush(out var hts) is { } h) WriteRow("hour", hts, h);
            }
            catch (Exception ex) { _log.LogWarning(ex, "History flush failed"); }
        }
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
            catch (Exception ex) { _log.LogWarning(ex, "Process history write failed"); }
        }
    }

    private static long Hundredths(double percent) => (long)Math.Round(percent * 100);

    /// <summary>Early builds stored process samples as REAL columns with a separate index: convert them in place.</summary>
    private void MigrateProcTable()
    {
        using var check = _w.CreateCommand();
        check.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'proc'";
        if (check.ExecuteScalar() is not string sql || sql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase)) return;
        using var tx = _w.BeginTransaction();
        using var cmd = _w.CreateCommand();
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
            catch (Exception ex) { _log.LogDebug(ex, "pname update failed"); }
        }
    }

    public long InsertEvent(DateTimeOffset ts, string level, string kind, string message, string? sensorId, double? value)
    {
        lock (_wl)
        {
            try
            {
                using var cmd = _w.CreateCommand();
                cmd.CommandText = "INSERT INTO event(ts, level, kind, message, sensor, value) VALUES ($ts, $l, $k, $m, $s, $v) RETURNING id";
                cmd.Parameters.AddWithValue("$ts", ts.ToUnixTimeSeconds());
                cmd.Parameters.AddWithValue("$l", level);
                cmd.Parameters.AddWithValue("$k", kind);
                cmd.Parameters.AddWithValue("$m", message);
                cmd.Parameters.AddWithValue("$s", (object?)sensorId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$v", value is double d && double.IsFinite(d) ? d : DBNull.Value);
                return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Event write failed");
                return -1;
            }
        }
    }

    // ------------------------------------------------------------------ reading

    private static int TierPeriod(string tier, int rawSec) => tier switch { "hour" => 3600, "minute" => 60, _ => rawSec };

    private static string ChooseTier(long from, long to, AppConfig cfg)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long span = Math.Max(1, to - from);
        if (span <= 12 * 3600 && from >= now - cfg.RawRetentionDays * 86400L) return "raw";
        if (span <= 10 * 86400L && from >= now - cfg.MinuteRetentionDays * 86400L) return "minute";
        return "hour";
    }

    private int[] SlotsFor(IReadOnlyList<string> ids)
    {
        lock (_wl) return ids.Select(id => _slotById.TryGetValue(id, out var s) ? s : -1).ToArray();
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
        cmd.Parameters.AddWithValue("$to", to);
        using var r = cmd.ExecuteReader();
        long last = -1;
        byte[] buffer = [];
        while (r.Read())
        {
            var ts = r.GetInt64(0);
            var blob = (byte[])r.GetValue(1);
            onRow(Math.Max(ts, from), RowCodec.Decode(blob, ref buffer), tier != "raw");
            last = ts;
        }
        return last;
    }

    private delegate void RowHandler(long ts, ReadOnlySpan<float> v, bool rollup);

    public HistoryResult Query(IReadOnlyList<string> ids, long from, long to, int points, AppConfig cfg)
    {
        points = Math.Clamp(points, 10, 5000);
        if (to <= from) to = from + 60;
        long span = to - from;
        var tier = ChooseTier(from, to, cfg);
        int tierSec = TierPeriod(tier, cfg.LogIntervalSec);
        long step = Math.Max(tierSec, (long)Math.Ceiling(span / (double)points));
        int nb = (int)(span / step) + 1;
        int ns = ids.Count;
        var slots = SlotsFor(ids);

        var sum = new double[ns * nb];
        var cnt = new int[ns * nb];
        var mn = new float[ns * nb];
        var mx = new float[ns * nb];
        Array.Fill(mn, float.PositiveInfinity);
        Array.Fill(mx, float.NegativeInfinity);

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
                sum[idx] += avg;
                cnt[idx]++;
                if (lo < mn[idx]) mn[idx] = lo;
                if (hi > mx[idx]) mx[idx] = hi;
            }
        }

        using (var con = OpenRead())
        {
            string[] chain = tier switch { "hour" => ["hour", "minute", "raw"], "minute" => ["minute", "raw"], _ => ["raw"] };
            long cursor = from;
            foreach (var t in chain)
            {
                if (cursor > to) break;
                int period = TierPeriod(t, cfg.LogIntervalSec);
                long last = ReadTier(con, t, cursor, to, period, OnRow);
                if (last >= 0) cursor = last + period;
            }
        }

        var times = new List<long>(nb);
        var keep = new List<int>(nb);
        for (int b = 0; b < nb; b++)
        {
            bool any = false;
            for (int s = 0; s < ns && !any; s++) any = cnt[s * nb + b] > 0;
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
                if (cnt[idx] == 0) continue;
                avg[k] = (float)Math.Round(sum[idx] / cnt[idx], 2);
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
        var slots = SlotsFor(ids);
        var tier = ChooseTier(from, to, cfg);
        await w.WriteLineAsync("time," + string.Join(",", headers.Select(CsvEscape)));
        using var con = OpenRead();
        using var cmd = con.CreateCommand();
        cmd.CommandText = $"SELECT ts, v FROM {tier} WHERE ts >= $from AND ts <= $to ORDER BY ts";
        cmd.Parameters.AddWithValue("$from", from);
        cmd.Parameters.AddWithValue("$to", to);
        using var r = await cmd.ExecuteReaderAsync(ct);
        var sb = new StringBuilder();
        bool rollup = tier != "raw";
        byte[] buffer = [];
        while (await r.ReadAsync(ct))
        {
            await w.WriteLineAsync(CsvLine(sb, r.GetInt64(0), RowCodec.Decode((byte[])r.GetValue(1), ref buffer), slots, rollup));
        }
    }

    private static string CsvLine(StringBuilder sb, long unixTs, ReadOnlySpan<float> v, int[] slots, bool rollup)
    {
        sb.Clear();
        var ts = DateTimeOffset.FromUnixTimeSeconds(unixTs).ToLocalTime();
        sb.Append(ts.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        foreach (var slot in slots)
        {
            sb.Append(',');
            int k = rollup ? slot * 3 : slot;
            if (slot >= 0 && k < v.Length && !float.IsNaN(v[k])) sb.Append(v[k].ToString("0.###", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static string CsvEscape(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    public List<ProcAggRow> QueryProcesses(long from, long to, int limit, string sort)
    {
        var order = sort switch { "gpu" => "gpu", "mem" => "mem", "peak" => "cpu_peak", _ => "cpu" };
        using var con = OpenRead();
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
            list.Add(new ProcAggRow(
                r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1),
                Math.Round(r.GetDouble(2), 2), Math.Round(r.IsDBNull(3) ? 0 : r.GetDouble(3), 2),
                Math.Round(r.IsDBNull(4) ? 0 : r.GetDouble(4), 1),
                Math.Round(r.IsDBNull(5) ? 0 : r.GetDouble(5), 2), Math.Round(r.IsDBNull(6) ? 0 : r.GetDouble(6), 2),
                r.IsDBNull(7) ? 1 : r.GetInt32(7), r.GetInt32(8)));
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

    public List<EventRow> QueryEvents(long? sinceId, long? from, long? to, string? minLevel, int limit)
    {
        using var con = OpenRead();
        using var cmd = con.CreateCommand();
        var where = new List<string>();
        if (sinceId is long sid) { where.Add("id > $sid"); cmd.Parameters.AddWithValue("$sid", sid); }
        if (from is long f) { where.Add("ts >= $from"); cmd.Parameters.AddWithValue("$from", f); }
        if (to is long t) { where.Add("ts <= $to"); cmd.Parameters.AddWithValue("$to", t); }
        if (minLevel == "warning") where.Add("level IN ('warning','critical')");
        else if (minLevel == "critical") where.Add("level = 'critical'");
        cmd.CommandText = "SELECT id, ts, level, kind, message, sensor, value FROM event"
                          + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                          + " ORDER BY id DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 5000));
        using var r = cmd.ExecuteReader();
        var list = new List<EventRow>();
        while (r.Read())
            list.Add(new EventRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetDouble(6)));
        return list;
    }

    public long LastEventId()
    {
        using var con = OpenRead();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(id), 0) FROM event";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------ maintenance

    public void Purge(AppConfig cfg)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_wl)
        {
            try
            {
                using var tx = _w.BeginTransaction();
                void Del(string table, int days)
                {
                    using var cmd = _w.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = $"DELETE FROM {table} WHERE ts < $cut";
                    cmd.Parameters.AddWithValue("$cut", now - days * 86400L);
                    cmd.ExecuteNonQuery();
                }
                Del("raw", cfg.RawRetentionDays);
                Del("minute", cfg.MinuteRetentionDays);
                Del("hour", cfg.HourRetentionDays);
                Del("proc", cfg.ProcessRetentionDays);
                Del("event", cfg.EventRetentionDays);
                tx.Commit();
                Exec(_w, "PRAGMA incremental_vacuum(4000);");
                Exec(_w, "PRAGMA wal_checkpoint(PASSIVE);");
            }
            catch (Exception ex) { _log.LogWarning(ex, "History purge failed"); }
        }
    }

    public void DeleteAll()
    {
        lock (_wl)
        {
            using var tx = _w.BeginTransaction();
            foreach (var t in new[] { "raw", "minute", "hour", "proc", "event" })
            {
                using var cmd = _w.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"DELETE FROM {t}";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            Exec(_w, "PRAGMA wal_checkpoint(TRUNCATE);");
            Exec(_w, "VACUUM;");
        }
    }

    public object Stats()
    {
        using var con = OpenRead();
        long Scalar(string sql)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = sql;
            var o = cmd.ExecuteScalar();
            return o is null or DBNull ? 0 : Convert.ToInt64(o, CultureInfo.InvariantCulture);
        }
        long size = 0;
        foreach (var f in new[] { _dbPath, _dbPath + "-wal" })
            if (File.Exists(f)) size += new FileInfo(f).Length;
        return new
        {
            path = _dbPath,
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
        FlushPartial();
        lock (_wl)
        {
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
