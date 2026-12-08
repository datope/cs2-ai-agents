using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiTeamHost;

/// <summary>
/// Навмеш карты (data/maps/*/nav_graph.json, экспорт tools/export_nav.py из CS2 .nav v36).
/// A* по областям + "подтягивание" пути (string pulling) внутри коридора, чтобы бот не ходил по центроидам.
/// </summary>
public sealed class NavMesh
{
    private sealed class AreaDto
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("c")] public float[] C { get; set; } = Array.Empty<float>();
        [JsonPropertyName("p")] public float[][] P { get; set; } = Array.Empty<float[]>();
        [JsonPropertyName("n")] public int[] N { get; set; } = Array.Empty<int>();
    }

    private sealed class FileDto
    {
        [JsonPropertyName("areas")] public List<AreaDto> Areas { get; set; } = new();
    }

    private sealed class Area
    {
        public int Id;
        public Vector3 C;
        public Vector3[] P = Array.Empty<Vector3>();
        public int[] N = Array.Empty<int>();       // индексы соседей (в массиве _areas)
        public float MinX, MaxX, MinY, MaxY;
        // плоскость z = a*x + b*y + d (для наклонных областей)
        public float A, B, D;

        public float ZAt(float x, float y) => A * x + B * y + D;

        public bool Contains2D(float x, float y)
        {
            if (x < MinX || x > MaxX || y < MinY || y > MaxY) return false;
            var inside = false;
            for (int i = 0, j = P.Length - 1; i < P.Length; j = i++)
            {
                if ((P[i].Y > y) != (P[j].Y > y) &&
                    x < (P[j].X - P[i].X) * (y - P[i].Y) / (P[j].Y - P[i].Y) + P[i].X)
                    inside = !inside;
            }
            return inside;
        }
    }

    private const float CellSize = 256f;
    private readonly Area[] _areas;
    private readonly Dictionary<long, List<int>> _grid = new();

    public int AreaCount => _areas.Length;

    public NavMesh(string jsonPath)
    {
        var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(jsonPath))
                  ?? throw new InvalidDataException("nav_graph.json пуст");
        var indexById = new Dictionary<int, int>();
        _areas = new Area[dto.Areas.Count];
        for (var i = 0; i < _areas.Length; i++)
        {
            var d = dto.Areas[i];
            var a = new Area
            {
                Id = d.Id,
                C = new Vector3(d.C[0], d.C[1], d.C[2]),
                P = d.P.Select(p => new Vector3(p[0], p[1], p[2])).ToArray(),
            };
            a.MinX = a.P.Min(p => p.X); a.MaxX = a.P.Max(p => p.X);
            a.MinY = a.P.Min(p => p.Y); a.MaxY = a.P.Max(p => p.Y);
            FitPlane(a);
            _areas[i] = a;
            indexById[d.Id] = i;
        }
        for (var i = 0; i < _areas.Length; i++)
            _areas[i].N = dto.Areas[i].N.Where(indexById.ContainsKey).Select(id => indexById[id]).ToArray();

        for (var i = 0; i < _areas.Length; i++)
        {
            var a = _areas[i];
            for (var cx = (int)MathF.Floor(a.MinX / CellSize); cx <= (int)MathF.Floor(a.MaxX / CellSize); cx++)
                for (var cy = (int)MathF.Floor(a.MinY / CellSize); cy <= (int)MathF.Floor(a.MaxY / CellSize); cy++)
                {
                    var key = Key(cx, cy);
                    if (!_grid.TryGetValue(key, out var list)) _grid[key] = list = new();
                    list.Add(i);
                }
        }
    }

    private static long Key(int cx, int cy) => ((long)cx << 32) ^ (uint)cy;

    /// <summary>
    /// Связь «лестница КТ-спавна → шорт». Оба центра в колонне над спавном и перепад больше ступеньки:
    /// это не рампа, а этаж, который навмеш склеивает с полом спавна.
    /// </summary>
    private static bool CtSpawnToShort(Vector3 a, Vector3 b)
    {
        static bool In(Vector3 p) => p.X is > 480f and < 920f && p.Y is > 2050f and < 2560f;
        return In(a) && In(b) && MathF.Abs(a.Z - b.Z) > 40f;
    }

    /// <summary>
    /// Синяя машина на спавне Т. Крыша в навмеше (z≈172–196), корпус ниже. Через объём не ходим:
    /// ни на крышу, ни прямой, которая режет борт.
    /// </summary>
    private static bool InTSpawnTruck(Vector3 p) =>
        p.X is > -1076f and < -958f && p.Y is > -646f and < -390f;

    private static bool CrossesTSpawnTruck(Vector3 a, Vector3 b)
    {
        if (InTSpawnTruck(a) || InTSpawnTruck(b)) return true;
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var steps = Math.Max(1, (int)(MathF.Sqrt(dx * dx + dy * dy) / 24f));
        for (var k = 1; k < steps; k++)
        {
            var t = k / (float)steps;
            if (InTSpawnTruck(new Vector3(a.X + dx * t, a.Y + dy * t, 0f))) return true;
        }
        return false;
    }

    private static void FitPlane(Area a)
    {
        // нормаль по первым трём неколлинеарным углам; вертикальные/вырожденные -> плоская z=centroid
        a.A = a.B = 0; a.D = a.C.Z;
        if (a.P.Length < 3) return;
        var p0 = a.P[0];
        for (var i = 1; i < a.P.Length - 1; i++)
        {
            var n = Vector3.Cross(a.P[i] - p0, a.P[i + 1] - p0);
            if (MathF.Abs(n.Z) < 1e-3f) continue;
            a.A = -n.X / n.Z; a.B = -n.Y / n.Z;
            a.D = p0.Z - a.A * p0.X - a.B * p0.Y;
            return;
        }
    }

    /// <summary>Центры областей навмеша вокруг точки (тот же этаж: |dz| ≤ maxDz) — кандидаты для позиций на посту.</summary>
    public List<Vector3> CentersNear(Vector3 p, float radius, float maxDz)
    {
        var res = new List<Vector3>();
        var r2 = radius * radius;
        foreach (var a in _areas)
        {
            var dx = a.C.X - p.X; var dy = a.C.Y - p.Y;
            if (dx * dx + dy * dy <= r2 && MathF.Abs(a.C.Z - p.Z) <= maxDz) res.Add(a.C);
        }
        return res;
    }

    /// <summary>Область под точкой (учитывая этаж по Z); если точка вне навмеша — ближайший центроид в 300 ед.</summary>
    public int FindArea(Vector3 p)
    {
        var best = -1; var bestDz = float.MaxValue;
        if (_grid.TryGetValue(Key((int)MathF.Floor(p.X / CellSize), (int)MathF.Floor(p.Y / CellSize)), out var list))
            foreach (var i in list)
            {
                var a = _areas[i];
                if (!a.Contains2D(p.X, p.Y)) continue;
                var dz = MathF.Abs(a.ZAt(p.X, p.Y) - p.Z);
                if (dz < bestDz) { bestDz = dz; best = i; }
            }
        if (best >= 0 && bestDz < 120f) return best;

        var bestD = 300f * 300f; best = -1;
        for (var i = 0; i < _areas.Length; i++)
        {
            var d = Vector3.DistanceSquared(_areas[i].C, p);
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    /// <summary>
    /// Прижимает точку к навмешу: (x,y) сохраняем, z = пол области под точкой. offMesh — расстояние до ближайшей области,
    /// если точка вне навмеша (иначе 0); dz — на сколько точка была выше/ниже пола (noclip-полёт).
    /// </summary>
    public (Vector3 snapped, float offMesh, float dz) Snap(Vector3 p)
    {
        var best = -1; var bestDz = float.MaxValue;
        if (_grid.TryGetValue(Key((int)MathF.Floor(p.X / CellSize), (int)MathF.Floor(p.Y / CellSize)), out var list))
            foreach (var i in list)
            {
                var a = _areas[i];
                if (!a.Contains2D(p.X, p.Y)) continue;
                var dz = MathF.Abs(a.ZAt(p.X, p.Y) - p.Z);
                if (dz < bestDz) { bestDz = dz; best = i; }
            }
        if (best >= 0)
        {
            var z = _areas[best].ZAt(p.X, p.Y);
            return (new Vector3(p.X, p.Y, z), 0f, p.Z - z);
        }
        // вне навмеша: ближайшая точка на границе ближайшего полигона (соседние ячейки сетки), чуть внутрь от края
        var cx0 = (int)MathF.Floor(p.X / CellSize); var cy0 = (int)MathF.Floor(p.Y / CellSize);
        var bestD = float.MaxValue; var bestPt = p; var bestArea = -1;
        for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
            {
                if (!_grid.TryGetValue(Key(cx0 + dx, cy0 + dy), out var cell)) continue;
                foreach (var i in cell)
                {
                    var a = _areas[i];
                    for (int k = 0, j = a.P.Length - 1; k < a.P.Length; j = k++)
                    {
                        var q = ClosestOnSegment(p.X, p.Y, a.P[j], a.P[k]);
                        var d = MathF.Sqrt((q.X - p.X) * (q.X - p.X) + (q.Y - p.Y) * (q.Y - p.Y));
                        if (d < bestD) { bestD = d; bestPt = q; bestArea = i; }
                    }
                }
            }
        if (bestArea < 0) return (p, float.MaxValue, 0f);
        var ar = _areas[bestArea];
        var inward = ar.C - bestPt; inward.Z = 0;                       // сдвиг на 2 ед. к центру области
        if (inward.LengthSquared() > 1e-4f) bestPt += Vector3.Normalize(inward) * 2f;
        var sz = ar.ZAt(bestPt.X, bestPt.Y);
        return (new Vector3(bestPt.X, bestPt.Y, sz), bestD, p.Z - sz);
    }

    private static Vector3 ClosestOnSegment(float px, float py, Vector3 a, Vector3 b)
    {
        var dx = b.X - a.X; var dy = b.Y - a.Y;
        var l2 = dx * dx + dy * dy;
        var t = l2 < 1e-6f ? 0f : Math.Clamp(((px - a.X) * dx + (py - a.Y) * dy) / l2, 0f, 1f);
        return new Vector3(a.X + t * dx, a.Y + t * dy, a.Z + t * (b.Z - a.Z));
    }

    /// <summary>
    /// Маршрут от точки до точки: список путевых точек (текущая позиция не включена, последняя — to). null — пути нет.
    /// Если старт вне навмеша (бот на ящике / в спавне), первой точкой идёт ближайший край навмеша.
    /// pull=false — без выпрямления (цепочка центроидов, надёжнее у стен).
    /// </summary>
    public List<Vector3>? FindPath(Vector3 from, Vector3 to, bool pull = true)
    {
        var (snapFrom, offF, _) = Snap(from);
        var prefix = new List<Vector3>();
        var start = from;
        if (offF > 6f && offF < 250f) { prefix.Add(snapFrom); start = snapFrom; }

        var s = FindArea(start); var t = FindArea(to);
        if (s < 0 || t < 0) return null;
        if (s == t) { prefix.Add(to); return prefix; }

        var g = new float[_areas.Length]; Array.Fill(g, float.MaxValue);
        var prev = new int[_areas.Length]; Array.Fill(prev, -1);
        var open = new PriorityQueue<int, float>();
        g[s] = 0; open.Enqueue(s, 0);
        var done = new bool[_areas.Length];
        while (open.TryDequeue(out var cur, out _))
        {
            if (done[cur]) continue;
            done[cur] = true;
            if (cur == t) break;
            foreach (var nb in _areas[cur].N)
            {
                // Лестница у КТ-спавна выводит на шорт, который висит этажом выше. В .nav ступени — обычные соседи,
                // и кратчайший путь со спавна на шорт идёт по ним. Объём — колонна над спавном; по самой площадке
                // шорта (перепад маленький) ходить можно. Лестница шорта со стороны мида в этот объём не входит.
                if (CtSpawnToShort(_areas[cur].C, _areas[nb].C)) continue;
                if (InTSpawnTruck(_areas[nb].C)) continue;
                if (!InTSpawnTruck(_areas[cur].C) && CrossesTSpawnTruck(_areas[cur].C, _areas[nb].C)) continue;

                var dc = Vector3.Distance(_areas[cur].C, _areas[nb].C);
                var step = dc;
                // Крутой подъём (уступ) — не путь: в .nav такие связи идут обычными соседями.
                // Спуск оставляем дешёвым (спрыгнуть можно), подъём — только если он пологий (лестница/рампа).
                var dz = _areas[nb].C.Z - _areas[cur].C.Z;
                if (dz > 45f)
                {
                    var dh = MathF.Sqrt((_areas[nb].C.X - _areas[cur].C.X) * (_areas[nb].C.X - _areas[cur].C.X)
                                      + (_areas[nb].C.Y - _areas[cur].C.Y) * (_areas[nb].C.Y - _areas[cur].C.Y));
                    if (dh < dz * 1.2f) step *= 8f;
                }
                var ng = g[cur] + step;
                if (ng < g[nb])
                {
                    g[nb] = ng; prev[nb] = cur;
                    open.Enqueue(nb, ng + Vector3.Distance(_areas[nb].C, _areas[t].C));
                }
            }
        }
        if (prev[t] < 0) return null;

        var corridor = new List<int> { t };
        while (corridor[^1] != s) corridor.Add(prev[corridor[^1]]);
        corridor.Reverse();

        var raw = new List<Vector3> { start };
        for (var i = 1; i < corridor.Count - 1; i++) raw.Add(_areas[corridor[i]].C);
        raw.Add(to);
        var body = pull ? Pull(raw, new HashSet<int>(corridor)) : raw.Skip(1).ToList();
        prefix.AddRange(body);
        return prefix;
    }

    /// <summary>Выкидывает промежуточные точки, если прямой отрезок целиком идёт по областям коридора.</summary>
    private List<Vector3> Pull(List<Vector3> pts, HashSet<int> corridor)
    {
        var res = new List<Vector3>();
        var i = 0;
        while (i < pts.Count - 1)
        {
            var j = pts.Count - 1;
            while (j > i + 1 && !Walkable(pts[i], pts[j], corridor)) j--;
            res.Add(pts[j]);
            i = j;
        }
        return res;
    }

    private const float Clearance = 18f;   // радиус тела бота ~16: путь должен идти не ближе этого к краю навмеша

    /// <summary>
    /// Дешёвая проверка «между a и b можно пройти по навмешу» без A*: сэмплируем отрезок и требуем, чтобы каждая
    /// точка (и точки вбок на clearance) лежала на навмеше того же этажа. Нужна для перебора кандидатов поста:
    /// раньше на каждого кандидата гонялся полный A* (37 прогонов на b_site x 5 ботов за один кадр -> фризы 0.2-0.45 с).
    /// </summary>
    public bool LineWalkable(Vector3 a, Vector3 b, float clearance = Clearance)
    {
        var d = new Vector2(b.X - a.X, b.Y - a.Y);
        var len = d.Length();
        if (len < 1f) return true;
        var perp = new Vector2(-d.Y, d.X) / len * clearance;
        var steps = Math.Max(2, (int)(len / 24f));
        for (var k = 0; k <= steps; k++)
        {
            var p = Vector3.Lerp(a, b, k / (float)steps);
            if (!OnMesh(p.X, p.Y, p.Z)) return false;
            if (!OnMesh(p.X + perp.X, p.Y + perp.Y, p.Z)) return false;
            if (!OnMesh(p.X - perp.X, p.Y - perp.Y, p.Z)) return false;
        }
        return true;
    }

    /// <summary>Точка лежит на навмеше (та же высота ±40) — без построения пути.</summary>
    public bool OnMesh(float x, float y, float z)
    {
        if (!_grid.TryGetValue(Key((int)MathF.Floor(x / CellSize), (int)MathF.Floor(y / CellSize)), out var list)) return false;
        foreach (var i in list)
        {
            var a = _areas[i];
            if (!a.Contains2D(x, y)) continue;
            if (MathF.Abs(a.ZAt(x, y) - z) < 40f) return true;
        }
        return false;
    }

    private bool InCorridor(float x, float y, float z, HashSet<int> corridor)
    {
        if (_grid.TryGetValue(Key((int)MathF.Floor(x / CellSize), (int)MathF.Floor(y / CellSize)), out var list))
            foreach (var i in list)
            {
                var ar = _areas[i];
                if (!corridor.Contains(i) || !ar.Contains2D(x, y)) continue;
                if (MathF.Abs(ar.ZAt(x, y) - z) < 40f) return true;
            }
        return false;
    }

    private bool Walkable(Vector3 a, Vector3 b, HashSet<int> corridor)
    {
        var d = new Vector2(b.X - a.X, b.Y - a.Y);
        var len = d.Length();
        if (len < 1f) return true;
        if (CrossesTSpawnTruck(a, b)) return false;
        var perp = new Vector2(-d.Y, d.X) / len * Clearance;
        var steps = Math.Max(1, (int)(len / 24f));
        for (var k = 1; k < steps; k++)
        {
            var p = Vector3.Lerp(a, b, k / (float)steps);
            if (!InCorridor(p.X, p.Y, p.Z, corridor)) return false;
            if (!InCorridor(p.X + perp.X, p.Y + perp.Y, p.Z, corridor)) return false;   // запас слева и справа
            if (!InCorridor(p.X - perp.X, p.Y - perp.Y, p.Z, corridor)) return false;
        }
        return true;
    }
}
