using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using System.Net.Sockets;
using Npgsql;

namespace Atlas.Services;

/// <summary>
/// Optional Postgres persistence (Neon). Enabled only when ConnectionStrings:Atlas is set;
/// otherwise Enabled is false and the app keeps using its local JSON files / memory.
/// Every method swallows and logs errors so a database hiccup never takes the site down.
/// </summary>
public class Db
{
    private readonly NpgsqlDataSource? _ds;
    public bool Enabled => _ds is not null;

    private static bool IsTransient(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is NpgsqlException npg && npg.IsTransient) return true;
            if (e is TimeoutException or SocketException or IOException or HttpRequestException) return true;
        }
        return false;
    }

    private void Retry(string name, Action act)
    {
        for (var i = 0; i < 3; i++)
        {
            try { act(); return; }
            catch (Exception ex) when (IsTransient(ex) && i < 2) { Thread.Sleep(200 * (i + 1)); }
            catch (Exception ex) { Console.WriteLine($"DB {name} failed: {ex.GetType().Name}"); return; }
        }
    }

    private T? Retry<T>(string name, Func<T> act, T? fallback)
    {
        Exception? last = null;
        for (var i = 0; i < 3; i++)
        {
            try { return act(); }
            catch (Exception ex) when (IsTransient(ex) && i < 2) { last = ex; Thread.Sleep(200 * (i + 1)); }
            catch (Exception ex) { Console.WriteLine($"DB {name} failed: {ex.GetType().Name}"); return fallback; }
        }
        Console.WriteLine($"DB {name} failed: {last?.GetType().Name}");
        return fallback;
    }

    public Db(IConfiguration cfg)
    {
        var raw = cfg.GetConnectionString("Atlas");
        if (string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            _ds = NpgsqlDataSource.Create(ToNpgsql(raw.Trim()));
            Retry("schema", EnsureSchema);
            Console.WriteLine("Postgres persistence enabled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Postgres unavailable, using local storage: {ex.GetType().Name}");
            _ds = null;
        }
    }

    // Accepts a postgres:// URI (what Neon gives you) or a normal Npgsql connection string.
    private static string ToNpgsql(string raw)
    {
        if (!raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)) return raw;
        var u = new Uri(raw);
        var ui = u.UserInfo.Split(':', 2);
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = u.Host,
            Port = u.Port > 0 ? u.Port : 5432,
            Username = Uri.UnescapeDataString(ui[0]),
            Password = ui.Length > 1 ? Uri.UnescapeDataString(ui[1]) : "",
            Database = u.AbsolutePath.TrimStart('/'),
            SslMode = SslMode.Require,
            MaxPoolSize = 10,
            Timeout = 30,
            CommandTimeout = 30
        };
        return b.ConnectionString;
    }

    private void EnsureSchema()
    {
        Exec(@"
CREATE TABLE IF NOT EXISTS atlas_visitors (id text PRIMARY KEY, email text, data jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
CREATE TABLE IF NOT EXISTS atlas_meta (key text PRIMARY KEY, num double precision NOT NULL);
CREATE TABLE IF NOT EXISTS atlas_daily (key text PRIMARY KEY, n integer NOT NULL);
CREATE TABLE IF NOT EXISTS atlas_callbacks (id text PRIMARY KEY, visitor_id text NOT NULL, created_utc timestamptz NOT NULL, data jsonb NOT NULL);
CREATE INDEX IF NOT EXISTS atlas_callbacks_visitor ON atlas_callbacks (visitor_id);
CREATE TABLE IF NOT EXISTS atlas_dp_keys (id text PRIMARY KEY, xml text NOT NULL, created_at timestamptz NOT NULL DEFAULT now());
CREATE TABLE IF NOT EXISTS atlas_seconds (key text PRIMARY KEY, secs double precision NOT NULL);");
    }

    private void Exec(string sql)
    {
        using var cmd = _ds!.CreateCommand(sql);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Loads the global seconds counter and every visitor as JSON. Returns null on error.</summary>
    public (double Global, List<string> Visitors)? LoadState()
    {
        if (_ds is null) return null;
        try
        {
            double g = 0;
            var list = new List<string>();
            using (var cmd = _ds.CreateCommand("SELECT num FROM atlas_meta WHERE key = 'global_seconds'"))
            {
                var o = cmd.ExecuteScalar();
                if (o is double d) g = d;
            }
            using (var cmd = _ds.CreateCommand("SELECT data::text FROM atlas_visitors"))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) list.Add(r.GetString(0));
            return (g, list);
        }
        catch (Exception ex) { Console.WriteLine($"DB load failed: {ex.GetType().Name}"); return null; }
    }

    public void SaveState(double global, IEnumerable<(string Id, string? Email, string Json)> changed)
    {
        if (_ds is null) return;
        try
        {
            using var conn = _ds.OpenConnection();
            using var tx = conn.BeginTransaction();
            using (var cmd = new NpgsqlCommand("INSERT INTO atlas_meta (key, num) VALUES ('global_seconds', $1) ON CONFLICT (key) DO UPDATE SET num = EXCLUDED.num", conn, tx))
            {
                cmd.Parameters.AddWithValue(global);
                cmd.ExecuteNonQuery();
            }
            foreach (var v in changed)
            {
                using var cmd = new NpgsqlCommand(
                    "INSERT INTO atlas_visitors (id, email, data, updated_at) VALUES ($1, $2, $3::jsonb, now()) " +
                    "ON CONFLICT (id) DO UPDATE SET email = EXCLUDED.email, data = EXCLUDED.data, updated_at = now()", conn, tx);
                cmd.Parameters.AddWithValue(v.Id);
                cmd.Parameters.AddWithValue((object?)v.Email ?? DBNull.Value);
                cmd.Parameters.AddWithValue(v.Json);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch (Exception ex) { Console.WriteLine($"DB save failed: {ex.GetType().Name}"); }
    }

    public Dictionary<string, int> LoadCounts()
    {
        var d = new Dictionary<string, int>();
        if (_ds is null) return d;
        try
        {
            using var cmd = _ds.CreateCommand("SELECT key, n FROM atlas_daily");
            using var r = cmd.ExecuteReader();
            while (r.Read()) d[r.GetString(0)] = r.GetInt32(1);
        }
        catch (Exception ex) { Console.WriteLine($"DB counts load failed: {ex.GetType().Name}"); }
        return d;
    }

    public void SaveCounts(IEnumerable<KeyValuePair<string, int>> changed)
    {
        if (_ds is null) return;
        try
        {
            var today = DateTime.UtcNow.ToString("yyyyMMdd") + "|%";
            using var conn = _ds.OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var kv in changed)
            {
                using var cmd = new NpgsqlCommand("INSERT INTO atlas_daily (key, n) VALUES ($1, $2) ON CONFLICT (key) DO UPDATE SET n = EXCLUDED.n", conn, tx);
                cmd.Parameters.AddWithValue(kv.Key);
                cmd.Parameters.AddWithValue(kv.Value);
                cmd.ExecuteNonQuery();
            }
            using (var del = new NpgsqlCommand("DELETE FROM atlas_daily WHERE key ~ '^[0-9]{8}\\|' AND key NOT LIKE $1", conn, tx))
            {
                del.Parameters.AddWithValue(today);
                del.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch (Exception ex) { Console.WriteLine($"DB counts save failed: {ex.GetType().Name}"); }
    }

    public IReadOnlyCollection<XElement> LoadDpKeys()
    {
        var list = new List<XElement>();
        if (_ds is null) return list;
        try
        {
            using var cmd = _ds.CreateCommand("SELECT xml FROM atlas_dp_keys");
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                try { list.Add(XElement.Parse(r.GetString(0))); }
                catch { }
            }
        }
        catch (Exception ex) { Console.WriteLine($"DB dataprotection load failed: {ex.GetType().Name}"); }
        return list;
    }

    public void StoreDpKey(string id, string xml)
    {
        if (_ds is null) return;
        try
        {
            using var cmd = _ds.CreateCommand("INSERT INTO atlas_dp_keys (id, xml) VALUES ($1, $2) ON CONFLICT (id) DO UPDATE SET xml = EXCLUDED.xml");
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(xml);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Console.WriteLine($"DB dataprotection save failed: {ex.GetType().Name}"); }
    }


    public Dictionary<string, double> LoadSeconds()
    {
        var d = new Dictionary<string, double>();
        if (_ds is null) return d;
        return Retry("seconds load", () =>
        {
            var map = new Dictionary<string, double>();
            using var cmd = _ds!.CreateCommand("SELECT key, secs FROM atlas_seconds");
            using var r = cmd.ExecuteReader();
            while (r.Read()) map[r.GetString(0)] = r.GetDouble(1);
            return map;
        }, d) ?? d;
    }

    public void SaveSeconds(IEnumerable<KeyValuePair<string, double>> changed)
    {
        if (_ds is null) return;
        Retry("seconds save", () =>
        {
            using var conn = _ds!.OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var kv in changed)
            {
                using var cmd = new NpgsqlCommand("INSERT INTO atlas_seconds (key, secs) VALUES ($1, $2) ON CONFLICT (key) DO UPDATE SET secs = EXCLUDED.secs", conn, tx);
                cmd.Parameters.AddWithValue(kv.Key);
                cmd.Parameters.AddWithValue(kv.Value);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        });
    }

    public List<string>? LoadCallbacks()
    {
        if (_ds is null) return null;
        try
        {
            var list = new List<string>();
            using var cmd = _ds.CreateCommand("SELECT data::text FROM atlas_callbacks ORDER BY created_utc");
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }
        catch (Exception ex) { Console.WriteLine($"DB callbacks load failed: {ex.GetType().Name}"); return null; }
    }

    public void AppendCallback(string id, string visitorId, DateTime createdUtc, string json)
    {
        if (_ds is null) return;
        try
        {
            using var cmd = _ds.CreateCommand("INSERT INTO atlas_callbacks (id, visitor_id, created_utc, data) VALUES ($1, $2, $3, $4::jsonb) ON CONFLICT (id) DO NOTHING");
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(visitorId);
            cmd.Parameters.AddWithValue(DateTime.SpecifyKind(createdUtc, DateTimeKind.Utc));
            cmd.Parameters.AddWithValue(json);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Console.WriteLine($"DB callback save failed: {ex.GetType().Name}"); }
    }
}

/// <summary>Stores ASP.NET Data Protection keys in Postgres when Db is enabled.</summary>
public sealed class PostgresXmlRepository : IXmlRepository
{
    private readonly Db _db;
    public PostgresXmlRepository(Db db) => _db = db;
    public IReadOnlyCollection<XElement> GetAllElements() => _db.LoadDpKeys();
    public void StoreElement(XElement element, string? friendlyName) =>
        _db.StoreDpKey(friendlyName ?? Guid.NewGuid().ToString("N"), element.ToString(SaveOptions.DisableFormatting));
}
