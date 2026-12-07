using System.Collections.Concurrent;
using System.Text.Json;

namespace Atlas.Services;

public record AgentTool(string Name, string Description);

/// <summary>The drafted receptionist. Instructions here do NOT include the guardrails; those are added when used.</summary>
public class AgentDraft
{
    public string Name { get; set; } = "";
    public string Greeting { get; set; } = "";
    public string Instructions { get; set; } = "";
    public List<AgentTool> Tools { get; set; } = new();
    public bool Offline { get; set; }          // true = example draft, no Gemini key was available
    public string BusinessDescription { get; set; } = "";
}

/// <summary>Everything we remember about one visitor (identified by a cookie). Saved to App_Data/atlas-data.json.</summary>
public class Visitor
{
    public string Id { get; init; } = "";
    public string? Email { get; set; }
    public string? Name { get; set; }
    public string? AuthProvider { get; set; }
    public bool Over18Confirmed { get; set; }
    public double SecondsUsed { get; set; }      // trial audio used (heard + spoken)
    public int CallsMade { get; set; }
    public int BuildsMade { get; set; }
    public AgentDraft? Agent { get; set; }
    public bool Upgraded { get; set; }           // mock only
    public readonly SemaphoreSlim TurnLock = new(1, 1);   // one turn at a time per visitor
}

public class ActiveCall
{
    public string CallId { get; init; } = Guid.NewGuid().ToString("N");
    public string VisitorId { get; init; } = "";
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public double SecondsUsed { get; set; }      // audio used in this call only
    public List<(string Role, string Text)> History { get; } = new();
}

/// <summary>Holds visitors, active calls, and the global limits (concurrency + total minutes).</summary>
public class TrialState
{
    private readonly ConcurrentDictionary<string, Visitor> _visitors = new();
    private readonly ConcurrentDictionary<string, ActiveCall> _calls = new();
    private readonly object _lock = new();
    private double _globalSeconds;

    public double CapSeconds { get; }
    public int MaxConcurrent { get; }
    public double GlobalGuardSeconds { get; }
    public int MaxBuilds { get; }
    public TimeSpan Idle { get; }
    public double SecondsPerUser { get; }     // lifetime talk time per visitor cookie
    public double SecondsPerIp { get; }       // lifetime talk time per client IP
    public int CallsPerUser { get; }          // sanity cap (not the trial itself)
    public int CallsPerIp { get; }
    public int DailyCallsGlobal { get; }      // all visitors together, per UTC day (safety cap)
    private readonly Dictionary<string, int> _counts = new();     // "life|v:<id>" / "life|ip:<ip>" / "yyyyMMdd|all"
    private readonly Dictionary<string, double> _secs = new();    // "sec|v:<id>" / "sec|ip:<ip>"

    private readonly string _dataFile;
    private readonly Db _db;
    private readonly Dictionary<string, string> _lastSaved = new();   // visitor id -> last JSON written to Postgres
    private readonly object _saveLock = new();

    /// <summary>What goes on disk (visitors incl. their agent, plus the global minutes used).</summary>
    private class Snapshot
    {
        public double GlobalSeconds { get; set; }
        public List<VisitorRecord> Visitors { get; set; } = new();
    }
    private class VisitorRecord
    {
        public string Id { get; set; } = "";
        public string? Email { get; set; }
        public string? Name { get; set; }
        public string? AuthProvider { get; set; }
        public bool Over18Confirmed { get; set; }
        public double SecondsUsed { get; set; }
        public int CallsMade { get; set; }
        public int BuildsMade { get; set; }
        public AgentDraft? Agent { get; set; }
        public bool Upgraded { get; set; }
    }

    public TrialState(IConfiguration cfg, IHostEnvironment env, Db db)
    {
        _db = db;
        _dataFile = Path.Combine(env.ContentRootPath, cfg.GetValue("Storage:DataFile", "App_Data/atlas-data.json")!);
        Load();
        SecondsPerUser = Math.Min(cfg.GetValue("Trial:SecondsPerUser", cfg.GetValue("Trial:CapSecondsPerVisitor", 180)), 180);
        SecondsPerIp = Math.Min(cfg.GetValue("Trial:SecondsPerIp", 180), 180);
        CapSeconds = SecondsPerUser;
        MaxConcurrent = cfg.GetValue("Trial:MaxConcurrentCalls", 40);
        GlobalGuardSeconds = cfg.GetValue("Trial:GlobalMinutesGuard", 2500) * 60.0;
        MaxBuilds = cfg.GetValue("Trial:MaxBuildsPerVisitor", 10);
        Idle = TimeSpan.FromSeconds(cfg.GetValue("Trial:CallIdleSeconds", 90));
        CallsPerUser = cfg.GetValue("Trial:CallsPerUser", 10);   // sanity cap, not the trial itself
        CallsPerIp = cfg.GetValue("Trial:CallsPerIp", 10);
        DailyCallsGlobal = cfg.GetValue("Trial:DailyCallsGlobal", 300);
    }

    private static string Today => DateTime.UtcNow.ToString("yyyyMMdd");
    private static string LifeVisitor(string id) => $"life|v:{id}";
    private static string LifeIp(string ip) => $"life|ip:{ip}";
    private static string SecVisitor(string id) => $"sec|v:{id}";
    private static string SecIp(string ip) => $"sec|ip:{ip}";
    private static string DayAll() => $"{Today}|all";

    public int CallsUsed(Visitor v, string ip)
    {
        lock (_lock)
        {
            var byVisitor = Math.Max(v.CallsMade, _counts.GetValueOrDefault(LifeVisitor(v.Id)));
            var byIp = _counts.GetValueOrDefault(LifeIp(ip));
            return Math.Max(byVisitor, byIp);
        }
    }

    public double RemainingSeconds(Visitor v, string ip)
    {
        lock (_lock) return RemainingUnlocked(v, ip);
    }

    public bool TrialUsed(Visitor v, string ip) => RemainingSeconds(v, ip) <= 0;

    private double VisitorSecondsUnlocked(Visitor v) => Math.Max(v.SecondsUsed, _secs.GetValueOrDefault(SecVisitor(v.Id)));
    private double IpSecondsUnlocked(string ip) => _secs.GetValueOrDefault(SecIp(ip));

    private double RemainingUnlocked(Visitor v, string ip)
    {
        var userLeft = SecondsPerUser - VisitorSecondsUnlocked(v);
        var ipLeft = SecondsPerIp - IpSecondsUnlocked(ip);
        return Math.Max(0, Math.Min(userLeft, ipLeft));
    }

    /// <summary>Returns a user-facing message if this visitor/IP is out of free minutes, hit the call sanity cap, or the site hit today's global cap; otherwise null.</summary>
    public string? CheckCallLimit(Visitor v, string ip, out string code)
    {
        lock (_lock)
        {
            if (RemainingUnlocked(v, ip) <= 0)
            {
                code = "trial_used";
                return "You've used your 3 free minutes - buy a plan to keep going";
            }
            var byVisitor = Math.Max(v.CallsMade, _counts.GetValueOrDefault(LifeVisitor(v.Id)));
            var byIp = _counts.GetValueOrDefault(LifeIp(ip));
            if (byVisitor >= CallsPerUser || byIp >= CallsPerIp)
            {
                code = "trial_used";
                return "You've used your 3 free minutes - buy a plan to keep going";
            }
            _counts.TryGetValue(DayAll(), out var all);
            if (all >= DailyCallsGlobal)
            {
                code = "daily_limit";
                return "Test calls are at capacity for today. Please try again tomorrow.";
            }
            code = "";
            return null;
        }
    }

    public void RecordCall(Visitor v, string ip)
    {
        lock (_lock)
        {
            foreach (var k in _counts.Keys.Where(k => k.Length > 8 && k[8] == '|' && k[0] >= '0' && k[0] <= '9' && !k.StartsWith(Today)).ToList())
                _counts.Remove(k);
            var keys = new[] { LifeVisitor(v.Id), LifeIp(ip), DayAll() };
            foreach (var key in keys)
                _counts[key] = _counts.GetValueOrDefault(key) + 1;
            if (_db.Enabled) _db.SaveCounts(keys.Select(k => new KeyValuePair<string, int>(k, _counts[k])));
        }
    }

    private void Load()
    {
        try
        {
            Snapshot? snap;
            if (_db.Enabled)
            {
                var loaded = _db.LoadState();
                if (loaded is null) return;
                snap = new Snapshot { GlobalSeconds = loaded.Value.Global };
                foreach (var j in loaded.Value.Visitors)
                {
                    var rec = JsonSerializer.Deserialize<VisitorRecord>(j);
                    if (rec is not null) { snap.Visitors.Add(rec); _lastSaved[rec.Id] = j; }
                }
                foreach (var kv in _db.LoadCounts()) _counts[kv.Key] = kv.Value;
                foreach (var kv in _db.LoadSeconds()) _secs[kv.Key] = kv.Value;
            }
            else
            {
                if (!File.Exists(_dataFile)) return;
                snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_dataFile));
            }
            if (snap is null) return;
            _globalSeconds = snap.GlobalSeconds;
            foreach (var r in snap.Visitors)
                _visitors[r.Id] = new Visitor
                {
                    Id = r.Id, Email = r.Email, Name = r.Name, AuthProvider = r.AuthProvider, Over18Confirmed = r.Over18Confirmed, SecondsUsed = r.SecondsUsed,
                    CallsMade = r.CallsMade, BuildsMade = r.BuildsMade, Agent = r.Agent, Upgraded = r.Upgraded
                };
            Console.WriteLine($"Loaded {_visitors.Count} visitor(s) from {(_db.Enabled ? "Postgres" : _dataFile)}");
        }
        catch (Exception ex) { Console.WriteLine($"Could not load {_dataFile}: {ex.Message}"); }
    }

    /// <summary>Write everything to disk (temp file, then swap, so a crash never leaves a half-written file).</summary>
    public void Save()
    {
        lock (_saveLock)
        {
            try
            {
                var snap = new Snapshot { GlobalSeconds = GlobalSeconds };
                foreach (var v in _visitors.Values)
                {
                    if (v.Email is null && v.Agent is null && v.SecondsUsed == 0) continue;   // skip empty visitors
                    snap.Visitors.Add(new VisitorRecord
                    {
                        Id = v.Id, Email = v.Email, Name = v.Name, AuthProvider = v.AuthProvider, Over18Confirmed = v.Over18Confirmed, SecondsUsed = v.SecondsUsed,
                        CallsMade = v.CallsMade, BuildsMade = v.BuildsMade, Agent = v.Agent, Upgraded = v.Upgraded
                    });
                }
                if (_db.Enabled)
                {
                    var changed = new List<(string, string?, string)>();
                    foreach (var r in snap.Visitors)
                    {
                        var j = JsonSerializer.Serialize(r);
                        if (_lastSaved.TryGetValue(r.Id, out var prev) && prev == j) continue;
                        changed.Add((r.Id, r.Email, j));
                        _lastSaved[r.Id] = j;
                    }
                    _db.SaveState(snap.GlobalSeconds, changed);
                    return;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(_dataFile)!);
                var tmp = _dataFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, _dataFile, overwrite: true);
            }
            catch (Exception ex) { Console.WriteLine($"Could not save {_dataFile}: {ex.Message}"); }
        }
    }

    public Visitor GetVisitor(string id) => _visitors.GetOrAdd(id, i => new Visitor { Id = i });

    public double GlobalSeconds { get { lock (_lock) return _globalSeconds; } }
    public bool GlobalGuardHit => GlobalSeconds >= GlobalGuardSeconds;

    /// <summary>Meters talk time, clamped to remaining trial seconds so a call cannot exceed the allowance. Returns seconds actually charged (0 if none left or nothing to charge).</summary>
    public double AddUsage(Visitor v, string ip, double seconds, ActiveCall? call = null)
    {
        double charged;
        Dictionary<string, double>? persist = null;
        lock (_lock)
        {
            charged = Math.Min(Math.Max(0, seconds), RemainingUnlocked(v, ip));
            if (charged <= 0) return 0;
            v.SecondsUsed += charged;
            _globalSeconds += charged;
            if (call is not null) call.SecondsUsed += charged;
            _secs[SecVisitor(v.Id)] = VisitorSecondsUnlocked(v);
            _secs[SecIp(ip)] = IpSecondsUnlocked(ip) + charged;
            persist = new Dictionary<string, double>
            {
                [SecVisitor(v.Id)] = _secs[SecVisitor(v.Id)],
                [SecIp(ip)] = _secs[SecIp(ip)]
            };
        }
        if (_db.Enabled && persist is not null) _db.SaveSeconds(persist);
        Save();
        return charged;
    }

    public int ActiveCount { get { Reap(); return _calls.Count; } }

    /// <summary>Try to take a line. Returns null when all lines are busy.</summary>
    public ActiveCall? TryStartCall(Visitor v)
    {
        lock (_lock)
        {
            Reap();
            // one call per visitor: starting a new one ends the old one
            foreach (var old in _calls.Values.Where(c => c.VisitorId == v.Id).ToList()) _calls.TryRemove(old.CallId, out _);
            if (_calls.Count >= MaxConcurrent) return null;
            var call = new ActiveCall { VisitorId = v.Id };
            _calls[call.CallId] = call;
            v.CallsMade++;
            return call;
        }
    }

    public ActiveCall? GetCall(string? callId, string visitorId)
    {
        if (callId is null || !_calls.TryGetValue(callId, out var c) || c.VisitorId != visitorId) return null;
        if (DateTime.UtcNow - c.LastSeenUtc > Idle) { _calls.TryRemove(callId, out _); return null; }
        c.LastSeenUtc = DateTime.UtcNow;
        return c;
    }

    public void EndCall(string? callId, string visitorId)
    {
        if (callId is not null && _calls.TryGetValue(callId, out var c) && c.VisitorId == visitorId)
            _calls.TryRemove(callId, out _);
    }

    private void Reap()
    {
        var cutoff = DateTime.UtcNow - Idle;
        foreach (var c in _calls.Values.Where(c => c.LastSeenUtc < cutoff).ToList()) _calls.TryRemove(c.CallId, out _);
    }
}
