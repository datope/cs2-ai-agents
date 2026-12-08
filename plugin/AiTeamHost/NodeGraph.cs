using System.Numerics;
using System.Text.Json;

namespace AiTeamHost;

/// <summary>Граф чекпойнтов (data/maps/de_dust2/checkpoints.json) + координаты (positions.json, снимаются !node add).</summary>
public sealed class NodeGraph
{
    private readonly Dictionary<string, List<(string to, float cost)>> _adj = new();
    private readonly Dictionary<string, string> _kind = new();
    public Dictionary<string, float[]> Positions { get; private set; } = new();
    private readonly string _positionsPath;

    public IEnumerable<string> Ids => _adj.Keys;
    public bool Has(string id) => _adj.ContainsKey(id);
    public int PositionCount => Positions.Count;
    public IEnumerable<string> Neighbors(string id) => _adj.TryGetValue(id, out var l) ? l.Select(x => x.to) : Enumerable.Empty<string>();
    public string Kind(string id) => _kind.TryGetValue(id, out var k) ? k : "route";
    private readonly Dictionary<string, string> _callout = new();
    public string Callout(string id) => _callout.TryGetValue(id, out var c) ? c : id;

    /// <summary>Обязательные промежуточные ноды для маршрута К ЭТОЙ ноде ("via" в checkpoints.json).</summary>
    private readonly Dictionary<string, List<string>> _via = new();
    public IReadOnlyList<string> Via(string id) => _via.TryGetValue(id, out var v) ? v : Array.Empty<string>();

    /// <summary>Можно ли стоять (холдить) на этой ноде: в данных карты "hold": false у проходных.</summary>
    private readonly HashSet<string> _noHold = new();
    public bool CanHold(string id) => !_noHold.Contains(id);

    /// <summary>Куда смотреть на этой ноде по умолчанию ("watch" в checkpoints.json).</summary>
    private readonly Dictionary<string, List<string>> _watch = new();
    public IReadOnlyList<string> Watch(string id) => _watch.TryGetValue(id, out var w) ? w : Array.Empty<string>();

    /// <summary>Ближайшая к данной нода, на которой можно стоять.</summary>
    public string? NearestHold(string id)
    {
        if (Pos(id) is not { } p) return null;
        string? best = null; var bestD = float.MaxValue;
        foreach (var (other, q) in Positions)
        {
            if (!CanHold(other) || other == id) continue;
            var d = Vector3.Distance(p, new Vector3(q[0], q[1], q[2]));
            if (d < bestD) { bestD = d; best = other; }
        }
        return best;
    }
    /// <summary>Первая (в порядке файла ~ порядке обхода карты) нода без координат.</summary>
    public string? NextMissing(ICollection<string>? skipped = null) =>
        _adj.Keys.FirstOrDefault(i => !Positions.ContainsKey(i) && (skipped is null || !skipped.Contains(i)));

    /// <summary>Порядок съёмки (последняя снятая — в конце). Хранится рядом с positions.json и переживает перезагрузку плагина.</summary>
    public List<string> Order { get; private set; } = new();
    private string OrderPath => Path.ChangeExtension(_positionsPath, ".order.json");

    private void SaveAll()
    {
        var opts = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(_positionsPath, JsonSerializer.Serialize(Positions, opts));
        File.WriteAllText(OrderPath, JsonSerializer.Serialize(Order));
    }

    public bool RemovePosition(string id)
    {
        if (!Positions.Remove(id)) return false;
        Order.Remove(id);
        SaveAll();
        return true;
    }

    /// <summary>Откатывает n последних снятых нод (t_spawn/ct_spawn из карты не трогаем). Возвращает удалённые id, новейшая первой.</summary>
    public List<string> Undo(int n)
    {
        var removed = new List<string>();
        for (var i = Order.Count - 1; i >= 0 && removed.Count < n; i--)
        {
            var id = Order[i];
            if (id is "t_spawn" or "ct_spawn") continue;
            Positions.Remove(id);
            Order.RemoveAt(i);
            removed.Add(id);
        }
        if (removed.Count > 0) SaveAll();
        return removed;
    }

    public NodeGraph(string mapDir)
    {
        _positionsPath = Path.Combine(mapDir, "positions.json");

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(mapDir, "checkpoints.json")));
        foreach (var n in doc.RootElement.GetProperty("nodes").EnumerateArray())
        {
            var id = n.GetProperty("id").GetString()!;
            _adj.TryAdd(id, new());
            _kind[id] = n.TryGetProperty("kind", out var k) ? k.GetString() ?? "route" : "route";
            _callout[id] = n.TryGetProperty("callout", out var c) ? c.GetString() ?? id : id;
            if (n.TryGetProperty("via", out var v) && v.ValueKind == JsonValueKind.Array)
                _via[id] = v.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToList();
            if (n.TryGetProperty("hold", out var h) && h.ValueKind == JsonValueKind.False) _noHold.Add(id);
            if (n.TryGetProperty("watch", out var w) && w.ValueKind == JsonValueKind.Array)
                _watch[id] = w.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToList();
        }
        foreach (var n in doc.RootElement.GetProperty("nodes").EnumerateArray())
        {
            var id = n.GetProperty("id").GetString()!;
            if (!n.TryGetProperty("neighbors", out var nb)) continue;
            foreach (var e in nb.EnumerateArray())
            {
                var to = e.GetProperty("to").GetString()!;
                var cost = e.TryGetProperty("cost", out var c) ? c.GetSingle() : 1f;
                if (!_adj.ContainsKey(to)) continue;
                AddEdge(id, to, cost);
                AddEdge(to, id, cost);   // рёбра двусторонние, как и в brain/mapdata.py
            }
        }
        LoadPositions();
    }

    private void AddEdge(string a, string b, float cost)
    {
        var list = _adj[a];
        if (list.All(x => x.to != b)) list.Add((b, cost));
    }

    public void LoadPositions()
    {
        Positions = File.Exists(_positionsPath)
            ? JsonSerializer.Deserialize<Dictionary<string, float[]>>(File.ReadAllText(_positionsPath)) ?? new()
            : new();
        Order = File.Exists(OrderPath)
            ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(OrderPath)) ?? new()
            : new();
        Order.RemoveAll(id => !Positions.ContainsKey(id));
        foreach (var id in Positions.Keys) if (!Order.Contains(id)) Order.Add(id);   // порядок файла = порядок съёмки
    }

    public void SetPosition(string id, float x, float y, float z)
    {
        Positions[id] = new[] { x, y, z };
        Order.Remove(id);
        Order.Add(id);
        SaveAll();
    }

    public Vector3? Pos(string id) =>
        Positions.TryGetValue(id, out var p) ? new Vector3(p[0], p[1], p[2]) : null;

    /// <summary>Ближайшая нода с известными координатами (по 2D+Z расстоянию).</summary>
    public string? Nearest(Vector3 pos)
    {
        string? best = null;
        var bestD = float.MaxValue;
        foreach (var (id, p) in Positions)
        {
            var d = Vector3.DistanceSquared(pos, new Vector3(p[0], p[1], p[2]));
            if (d < bestD) { bestD = d; best = id; }
        }
        return best;
    }

    /// <summary>A* по графу чекпойнтов. Стоимость ребра — реальная длина, если есть координаты, иначе cost из json.</summary>
    public List<string>? FindPath(string from, string to)
    {
        if (!Has(from) || !Has(to)) return null;
        if (from == to) return new() { from };

        var open = new PriorityQueue<string, float>();
        var g = new Dictionary<string, float> { [from] = 0 };
        var prev = new Dictionary<string, string>();
        open.Enqueue(from, 0);

        float Heur(string a)
        {
            var pa = Pos(a); var pb = Pos(to);
            return pa.HasValue && pb.HasValue ? Vector3.Distance(pa.Value, pb.Value) * 0.001f : 0f;
        }

        while (open.TryDequeue(out var cur, out _))
        {
            if (cur == to) break;
            foreach (var (nb, cost) in _adj[cur])
            {
                var pc = Pos(cur); var pn = Pos(nb);
                var step = pc.HasValue && pn.HasValue ? Vector3.Distance(pc.Value, pn.Value) * 0.001f : cost;
                var ng = g[cur] + step;
                if (!g.TryGetValue(nb, out var old) || ng < old)
                {
                    g[nb] = ng;
                    prev[nb] = cur;
                    open.Enqueue(nb, ng + Heur(nb));
                }
            }
        }
        if (!prev.ContainsKey(to)) return null;

        var path = new List<string> { to };
        while (path[^1] != from) path.Add(prev[path[^1]]);
        path.Reverse();
        return path;
    }

    /// <summary>Соседняя нода «напротив» направления, откуда пришли (за спиной — откуда зашли).</summary>
    public string? OppositeNeighbor(string node, string prevNode)
    {
        if (string.IsNullOrEmpty(prevNode) || Pos(node) is not { } np || Pos(prevNode) is not { } pp)
            return null;
        var fromPrev = new Vector3(pp.X - np.X, pp.Y - np.Y, 0);
        if (fromPrev.LengthSquared() < 1f) return null;
        fromPrev = Vector3.Normalize(fromPrev);
        var away = -fromPrev;
        string? best = null;
        var bestDot = -2f;
        foreach (var nb in Neighbors(node))
        {
            if (nb == prevNode || Pos(nb) is not { } nbp) continue;
            var toNb = new Vector3(nbp.X - np.X, nbp.Y - np.Y, 0);
            if (toNb.LengthSquared() < 1f) continue;
            toNb = Vector3.Normalize(toNb);
            var dot = Vector3.Dot(toNb, away);
            if (dot > bestDot) { bestDot = dot; best = nb; }
        }
        return best;
    }
}
