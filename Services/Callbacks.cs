using System.Text.Json;
namespace Atlas.Services;

public class CallbackRequest
{
    public string Id { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string VisitorId { get; set; } = "";
    public string? AgentName { get; set; }
    public string? Business { get; set; }
    public string Name { get; set; } = "";
    public string Phone { get; set; } = "";
    public string? Email { get; set; }
}

/// <summary>Local-only callback requests in App_Data/callbacks.json. Nothing is emailed, texted, or dialed.</summary>
public class CallbackStore
{
    public const int MaxPerVisitor = 5;
    private readonly string _file;
    private readonly object _lock = new();
    private List<CallbackRequest> _items = new();

    private readonly Db _db;

    public CallbackStore(IHostEnvironment env, Db db)
    {
        _db = db;
        _file = Path.Combine(env.ContentRootPath, "App_Data", "callbacks.json");
        Load();
    }

    private void Load()
    {
        try
        {
            if (_db.Enabled)
            {
                var rows = _db.LoadCallbacks();
                if (rows is not null)
                    _items = rows.Select(j => JsonSerializer.Deserialize<CallbackRequest>(j)).Where(c => c is not null).Select(c => c!).ToList();
                return;
            }
            if (!File.Exists(_file)) return;
            var list = JsonSerializer.Deserialize<List<CallbackRequest>>(File.ReadAllText(_file));
            if (list is not null) _items = list;
        }
        catch (Exception ex) { Console.WriteLine($"Could not load {_file}: {ex.Message}"); }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_items, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _file, overwrite: true);
    }

    public IReadOnlyList<CallbackRequest> ForVisitor(string visitorId)
    {
        lock (_lock)
            return _items.Where(c => c.VisitorId == visitorId).OrderByDescending(c => c.CreatedUtc).ToList();
    }

    public int CountFor(string visitorId)
    {
        lock (_lock) return _items.Count(c => c.VisitorId == visitorId);
    }

    public void Append(CallbackRequest req)
    {
        lock (_lock)
        {
            _items.Add(req);
            if (_db.Enabled) _db.AppendCallback(req.Id, req.VisitorId, req.CreatedUtc, JsonSerializer.Serialize(req));
            else Save();
        }
    }
}
