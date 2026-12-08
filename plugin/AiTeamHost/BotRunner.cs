using System.Numerics;
using BotControllerApi;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;

namespace AiTeamHost;

/// <summary>Состояние одного AI-бота: текущий приказ, путевые точки, токен движения.</summary>
public sealed class BotState
{
    public int Slot;
    public string Id = "";
    public string Name = "";                 // имя из конфига (XAI Elon), в логах вместо b1
    public string Role = "rifler";
    public int Kills;                        // за матч (табло)
    public int Deaths;                       // за матч (табло)
    public PlanOrder? Order;
    public List<Vector3> Waypoints = new();  // путь по навмешу до цели (последняя точка — сама цель)
    public List<Vector3> NodePath = new();   // цепочка нод маршрута (для взгляда при движении)
    public long MoveToken;                   // токен StartUsercmdMovement
    public long WalkShiftToken;              // InjectUsercmd(IN_SPEED) пока walk на приказе
    public string Status = "idle";
    public bool NoRoute;                     // маршрут построить не удалось
    public IntPtr RegisteredPawn;            // пешка, зарегистрированная в BotController
    public Queue<NadeJob> Nades = new();     // очередь бросков гранат (от LLM-агента)
    public Vector3 LastPos;
    public float LastProgressTime;
    public float StuckSince = -1;
    public Vector3? TargetPos;               // куда идём (для перепланирования)
    public string TargetNode = "";
    public bool ViaUsed;                     // маршрут построен через via-цепочку нод
    public bool AltRoute;                    // включён альтернативный маршрут КТ->шорт (в обход лестницы у спавна)
    public bool RampHit;                     // маршрут залезал на площадку с лестницей у спавна (и был исправлен)           // к какой ноде идём (для via-цепочки при перепланировании)
    public int Replans;                      // сколько раз перестраивали маршрут на этом приказе
    public float? ArriveOverride;            // радиус прибытия для текущей цели (у бомбы — меньше)
    public float LastJump;
    public int BlockPhase;        // 0 нет, 1 вбок, 2 вперёд, 3 назад+реплан
    public float BlockUntil;
    public int BlockSide = 1;
    public float LookOnceUntil;  // одноразовый форсированный поворот (LLM сказал "посмотри туда"), не удержание
    public string PrevNode = "";  // откуда пришли при последней перебежке (не возвращаться пинг-понгом)
    public float EvadeUntil;      // уходим от бомбы до этого времени (приказы LLM игнорируем)
    public float WiggleUntil, NextWiggle; public float WiggleDir = 1f;   // выход из заклинивания: шаг назад + вбок
    public float NextObstacleProbe;
    public List<(Vector3 point, float expires)> FailedDetours = new();
    public List<Vector3> DetourPoints = new();
    public float NextRampReplan;      // не прыгать в длинный пандус, а перестраивать маршрут
    public float DuckAt;          // когда после прыжка зажать присед (крауч-джамп)
    public int JumpN;
    public float ActionUntil;                // пока идёт plant/defuse — не двигаемся
    public Vector3? PostPos;                 // своя позиция на ноде (бойцы одной ноды рассредоточены)
    public string PostNode = "";
    public List<Vector3> Look = new();       // куда смотреть на посту: watch / направление на врага / соседние ноды
    public int LookShift;                    // у каждого бойца на ноде свой «основной» сектор
    public bool AgentBusy;                     // мозг ждёт ответ LLM — смотрим на соседнюю ноду
    public string? Task => Order is null ? null : $"{Order.Intent}:{Order.Node}";
}

/// <summary>
/// REFLEX-слой (минимум M1): ведёт бота ногами по навмешу к ноде из приказа. LLM сюда не лезет.
/// Движение — через StartUsercmdMovement (forward/left относительно ТЕКУЩЕГО взгляда),
/// поэтому поворачивать камеру не нужно: идём "крабом", пока нет инжекта углов.
/// </summary>
public sealed class BotRunner
{
    private const ulong IN_JUMP = 1UL << 1;
    private const ulong IN_DUCK = 1UL << 2;
    private const ulong IN_USE = 1UL << 5;
    private const ulong IN_SPEED = 1UL << 16;   // зажатый Shift — тихая ходьба в CS2
    private const float WaypointRadius = 36f;

    private readonly IBotControllerApi _bc;
    private readonly NodeGraph _graph;
    private readonly NavMesh? _nav;
    private readonly AiConfig _cfg;
    private float _rulesAt = -10f;
    private bool _frozen;
    public readonly Dictionary<int, BotState> Bots = new();
    public bool NativeOnly;

    public BotRunner(IBotControllerApi bc, NodeGraph graph, NavMesh? nav, AiConfig cfg)
    {
        _bc = bc; _graph = graph; _nav = nav; _cfg = cfg;
    }

    public BotState Ensure(int slot, string id, string role)
    {
        if (!Bots.TryGetValue(slot, out var b))
        {
            b = new BotState { Slot = slot };
            Bots[slot] = b;
            if (!NativeOnly) _bc.Lock(slot, LockKind.All);          // нативный AI выключен, физика живёт
        }
        b.Id = id; b.Role = role;
        return b;
    }

    public void Release(int slot)
    {
        if (Bots.Remove(slot, out var b)) StopMove(b);
        _bc.Unlock(slot, LockKind.All);
    }

    public void ReleaseAll()
    {
        foreach (var s in Bots.Keys.ToList()) Release(s);
    }

    /// <summary>Новая карта: обнулить табло K/D.</summary>
    public void ResetTotals()
    {
        foreach (var b in Bots.Values) { b.Kills = 0; b.Deaths = 0; }
    }

    public void ClearOrders()
    {
        foreach (var b in Bots.Values) { b.Order = null; b.Waypoints.Clear(); StopMove(b); SetWalkShift(b, false); b.Status = "idle"; b.PostPos = null; b.PostNode = ""; b.Look.Clear(); b.LookOnceUntil = 0f; b.BlockPhase = 0; b.BlockUntil = 0f; }
    }

    // ---- приказы ---------------------------------------------------------

    /// <summary>Сайт, к которому идёт атака (a_site/b_site) — ставит плагин по плану. Нода-приказ — ориентир, бот продолжает движение к цели.</summary>
    public string Objective = "b_site";

    public bool Assign(BotState b, PlanOrder order, Vector3 pos, string side, float now, bool force = false)
    {
        // тот же приказ повторили (LLM подтверждает) — не сбрасываем прогресс и не возвращаем бота обратно на ноду.
        // force = true: маршрут нужно перестроить обязательно (граната/подбор увели бота в сторону, а Waypoints
        // остались от них — иначе бот «дошёл» до чужой точки и стоял там с приказом push:b_site).
        if (!force && b.Order is { } cur && cur.Intent == order.Intent && cur.Node == order.Node && b.Status is not ("no_route" or "no_pos" or "stuck" or "idle"))
        {
            cur.Watch = order.Watch; cur.Note = order.Note; cur.Look = order.Look; cur.Walk = order.Walk;
            SetWalkShift(b, order.Walk);
            b.LookOnceUntil = string.IsNullOrWhiteSpace(order.Look) ? 0f : now + 0.35f;
            return true;
        }
        b.Order = order;
        SetWalkShift(b, order.Walk);
        b.BlockPhase = 0;
        b.BlockUntil = 0f;
        b.LookOnceUntil = string.IsNullOrWhiteSpace(order.Look) ? 0f : now + 0.35f;
        b.StuckSince = -1;
        b.LastPos = pos;
        b.LastProgressTime = now;
        b.ActionUntil = 0;
        b.Waypoints = new();
        b.DetourPoints.Clear();
        b.Replans = 0;
        b.ArriveOverride = null;
        b.ViaUsed = false;
        b.AltRoute = false;
        b.RampHit = false;

        var target = ResolveTarget(order, side, pos);
        if (_graph.Nearest(pos) is { } fromNode && target is { } tgt && fromNode != tgt)
            b.PrevNode = fromNode;
        var targetPos = target is null ? null : _graph.Pos(target);
        if (targetPos is null)
        {
            b.NoRoute = true;
            b.Status = "no_pos";                   // у целевой ноды нет координат (css_ainode next)
            return false;
        }

        var dest = targetPos.Value;
        if (order.Intent is "goto" or "push" or "hold" or "hold_bomb" or "regroup" && target is not null)
        {
            if (b.PostNode != target || b.PostPos is null)
            {
                ComputeLook(b, order, target, side);
                b.PostPos = PickPost(b, target, dest);
                b.PostNode = target;
            }
            else RefreshLook(b, order, target, side);
            dest = b.PostPos!.Value;
            if (Dist2D(dest, targetPos.Value) > 1f) b.ArriveOverride = 30f;     // до своей точки доходим вплотную
        }
        else { b.Look.Clear(); b.PostPos = null; b.PostNode = ""; }

        b.TargetPos = dest;
        b.TargetNode = target ?? "";
        List<Vector3>? path;
        if (_nav is not null)
            path = BuildPath(pos, dest, target, targetPos.Value, b);
        else
            path = new() { dest };      // без навмеша — прямая

        b.NoRoute = path is null;
        b.Waypoints = path ?? new();
        b.Status = b.NoRoute ? "no_route" : "moving";
        return !b.NoRoute;
    }

    /// <summary>
    /// Путь до точки приказа. Если у целевой ноды в checkpoints.json задано "via" (например, шорт
    /// надо брать через ct_ramp -> a_ramp -> a_site -> a_default, а не лезть наверх у спавна), строим путь
    /// по сегментам через эти ноды. Близко к цели (≤900) или уже прошли точку — идём напрямую.
    /// </summary>
    private List<Vector3>? BuildPath(Vector3 from, Vector3 dest, string? targetNode, Vector3 targetPos, BotState b)
    {
        b.NodePath.Clear();
        var direct = _nav!.FindPath(from, dest);
        if (targetNode is null) { b.NodePath.Add(dest); return direct; }

        // via в checkpoints у шорта — обход для КТ (через рампу на A). Со стороны T шорт берётся по графу,
        // иначе Т со спавна тоже гонят через КТ. Лестницу над КТ-спавном режет сам навмеш (CtSpawnToShort).
        var shortTarget = targetNode is "short" or "a_short";
        var startNode = _graph.Nearest(from);
        var fromCtSide = startNode is "ct_spawn" or "ct_ramp";
        var via = shortTarget
            ? (fromCtSide ? (IReadOnlyList<string>)new List<string> { "ct_ramp", "a_ramp", "a_default" } : Array.Empty<string>())
            : _graph.Via(targetNode);
        b.AltRoute = shortTarget && fromCtSide;

        // Маршрут — ВСЕГДА по графу нод: A* по связям чекпойнтов, навмеш только между соседними нодами.
        // Ноды-«направления взгляда» (lower_tunnels у a_short, a_ramp у short) в связях не участвуют,
        // поэтому в маршрут они не попадают — только как цель взгляда при холде.
        List<string> chain;
        if (via.Count > 0) chain = via.ToList();
        else if (startNode is { } sn && _graph.FindPath(sn, targetNode) is { Count: > 2 } np)
            chain = np.Skip(1).Take(Math.Min(np.Count - 2, 10)).ToList();   // без стартовой и конечной ноды
        else { b.NodePath.Add(dest); return direct; }                       // уже на месте / одна нода

        if (chain.Count == 0) { b.NodePath.Add(dest); return direct; }
        if (Vector3.Distance(from, targetPos) < 250f && !b.AltRoute && via.Count == 0) { b.NodePath.Add(dest); return direct; }

        var waypoints = new List<Vector3>();
        var cur = from;
        foreach (var id in chain)
        {
            if (_graph.Pos(id) is not { } vp) continue;
            if (Vector3.Distance(cur, vp) < 300f) { cur = vp; continue; } // эту точку уже прошли
            if (_nav.FindPath(cur, vp) is not { } seg) continue;          // недостижима — пропускаем
            waypoints.AddRange(seg);
            b.NodePath.Add(vp);
            cur = vp;
        }
        if (waypoints.Count == 0) { b.NodePath.Add(dest); return direct; }
        b.ViaUsed = true;
        b.NodePath.Add(dest);
        if (_nav.FindPath(cur, dest) is not { } last) return waypoints;
        waypoints.AddRange(last);
        return waypoints;
    }

    /// <summary>
    /// Ноды — маршрутные ориентиры, а не места стоянки. Простояв на посту короткое время, бот сам идёт дальше:
    /// T — по графу к сайту атаки (а на сайте — обходит соседние точки зоны), CT — перемещается между соседними нодами у своей позиции.
    /// </summary>
    public bool RoamNext(BotState b, Vector3 pos, string side, float now)
    {
        var cur = !string.IsNullOrEmpty(b.PostNode) ? b.PostNode : _graph.Nearest(pos);
        if (cur is null) return false;
        var rng = Random.Shared;
        string? next = null;
        var nbs = _graph.Neighbors(cur).Where(n => _graph.Pos(n) is not null && n != b.PrevNode).ToList();
        if (side != "CT")
        {
            if (cur != Objective)
            {
                var path = _graph.FindPath(cur, Objective);
                if (path is { Count: > 1 }) next = path.Count > 2 && rng.NextDouble() < 0.3 ? path[2] : path[1];
            }
            if (next is null && nbs.Count > 0) next = nbs[rng.Next(nbs.Count)];
        }
        else
        {
            var hold = b.Order?.Node;
            var holdPos = hold is null ? null : _graph.Pos(hold);
            var near = nbs.Where(n => holdPos is null || Vector3.Distance(_graph.Pos(n)!.Value, holdPos.Value) < 600f).ToList();
            if (near.Count > 0) next = near[rng.Next(near.Count)];
            else if (hold is not null && hold != cur) next = hold;
        }
        if (next is null || _graph.Pos(next) is not { } np) return false;
        b.PrevNode = cur;
        ComputeLook(b, new PlanOrder { To = b.Id, Node = next }, next, side);
        b.PostPos = PickPost(b, next, np);
        b.PostNode = next;
        return GoTo(b, pos, b.PostPos.Value, now, 30f);
    }

    // ---- пост на ноде: куда смотреть и где встать ------------------------------

    /// <summary>Точки обзора на посту: watch из приказа; иначе направление на спавн врага; затем соседние ноды (вторичные сектора).</summary>
    private void ComputeLook(BotState b, PlanOrder order, string node, string side)
    {
        var ids = new List<string>();
        foreach (var w in order.Watch) if (w != node && _graph.Pos(w) is not null && !ids.Contains(w)) ids.Add(w);
        if (ids.Count == 0 && !string.IsNullOrEmpty(b.PrevNode))
        {
            var opp = _graph.OppositeNeighbor(node, b.PrevNode);
            if (opp is not null && opp != node && _graph.Pos(opp) is not null && !ids.Contains(opp))
                ids.Add(opp);
        }
        // LLM не дала направление — берём прописанные в данных карты направления для этой ноды
        if (ids.Count == 0)
            foreach (var w in _graph.Watch(node)) if (w != node && _graph.Pos(w) is not null && !ids.Contains(w)) ids.Add(w);
        if (ids.Count == 0)
        {
            var path = _graph.FindPath(node, side == "CT" ? "t_spawn" : "ct_spawn");
            if (path is { Count: > 1 } && _graph.Pos(path[1]) is not null) ids.Add(path[1]);
        }
        foreach (var nb in _graph.Neighbors(node)) if (!ids.Contains(nb) && _graph.Pos(nb) is not null) ids.Add(nb);
        b.Look = ids.Take(4).Select(id => _graph.Pos(id)!.Value).ToList();
    }

    private void RefreshLook(BotState b, PlanOrder order, string node, string side)
    {
        if (order.Watch.Count > 0 || b.Look.Count == 0) ComputeLook(b, order, node, side);
    }

    /// <summary>
    /// Выбор позиции в зоне ноды: не ближе 70 ед. к уже занявшим пост, с хорошим обзором в свою сторону
    /// (не лицом в стену) и недалеко от самой ноды. Центры областей навмеша в радиусе 200 — кандидаты.
    /// </summary>
    /// <summary>
    /// Сколько вероятных подходов врага перекрыто из точки: больше — безопаснее стоять.
    /// Учитываем ближайшие ноды вокруг позиции, кроме той, куда сами смотрим.
    /// </summary>
    private float CoverScore(BotState b, Vector3 c, string node, Vector3 nodePos)
    {
        var threats = new List<Vector3>();
        foreach (var id in _graph.Ids)
        {
            if (id == node || _graph.Pos(id) is not { } p) continue;
            if (Dist2D(p, nodePos) > 1400f) continue;
            if (b.Look.Any(l => Dist2D(l, p) < 120f)) continue;
            threats.Add(p);
        }
        var blocked = 0;
        foreach (var t in threats.OrderBy(p => Dist2D(p, nodePos)).Take(3))
            if (!Perception.Clear(Perception.G(c + new Vector3(0, 0, 64f)), Perception.G(t + new Vector3(0, 0, 44f)), null, true))
                blocked++;
        return blocked;
    }

    private Vector3 PickPost(BotState b, string node, Vector3 nodePos)
    {
        var others = Bots.Values.Where(o => o != b && o.PostPos.HasValue && o.PostNode == node).ToList();
        b.LookShift = others.Count;
        if (_nav is null) return nodePos;

        // Кандидаты: центр ноды + центры областей навмеша в 200 ед. Досягаемость проверяем ДЕШЁВОЙ выборкой по
        // навмешу (LineWalkable), а не полным A*: раньше на каждого кандидата гонялся FindPath, это давало
        // 37 прогонов A* на b_site x 5 ботов в одном кадре и фризы сервера 0.2-0.45 с при раздаче приказов.
        var near = _nav.CentersNear(nodePos, 200f, 45f)
            .Where(c => Dist2D(c, nodePos) >= 25f)
            .OrderBy(c => Dist2D(c, nodePos))
            .Take(12);
        var cands = new List<Vector3> { nodePos };
        foreach (var c in near)
        {
            if (!_nav.LineWalkable(nodePos, c)) continue;
            if (!_nav.LineWalkable(c, nodePos)) continue;
            cands.Add(c);
        }

        Vector3? lookPt = b.Look.Count > 0 ? b.Look[b.LookShift % b.Look.Count] : null;
        var eyeOf = (Vector3 c) => c + new Vector3(0, 0, 64f);
        bool SeesWatch(Vector3 c) => lookPt is { } lp && Perception.Clear(Perception.G(eyeOf(c)), Perception.G(lp + new Vector3(0, 0, 64f)), null, true);

        // 1) черновой скор: место должно быть своим, недалеко от ноды и — главное — РЕАЛЬНО видеть точку обзора.
        //    Раньше видимость была штрафом (CoverScore награждал «ничего не видно»), из-за этого боты вставали
        //    носом в стену.
        var scored = new List<(Vector3 pos, float score)>();
        var anyVisible = false;
        foreach (var c in cands)
        {
            var minOther = others.Count == 0 ? 180f : others.Min(o => Dist2D(c, o.PostPos!.Value));
            if (minOther < 70f) continue;
            var vis = SeesWatch(c);
            if (vis) anyVisible = true;
            var score = MathF.Min(minOther, 180f) * 0.6f - Dist2D(c, nodePos) * 0.4f + (vis ? 400f : 0f);
            scored.Add((c, score));
        }
        // Если с самой ноды направление холда не простреливается (например, яма/за укрытием) — ищем ближайшую точку сдвинуться (до 550 ед.), откуда оно видно
        if (!anyVisible && lookPt is not null)
        {
            var allOthers = Bots.Values.Where(o => o != b && o.PostPos.HasValue).ToList();
            Vector3? shiftBest = null; var shiftScore = float.MinValue;
            foreach (var c in _nav.CentersNear(nodePos, 550f, 55f).OrderBy(c => Dist2D(c, nodePos)).Take(24))
            {
                if (!SeesWatch(c)) continue;
                var minOther = allOthers.Count == 0 ? 180f : allOthers.Min(o => Dist2D(c, o.PostPos!.Value));
                if (minOther < 70f) continue;
                if (_nav.FindPath(nodePos, c) is null) continue;
                var sc = MathF.Min(minOther, 180f) * 0.5f - Dist2D(c, nodePos) * 0.6f;
                if (sc > shiftScore) { shiftScore = sc; shiftBest = c; }
            }
            if (shiftBest is { } sb) return sb;
        }
        if (scored.Count == 0) return nodePos;

        // 2) укрытие и обзор — только как тай-брейк среди лучших четырёх (иначе перекос в «за ящик»)
        var top = scored.OrderByDescending(s => s.score).Take(4).ToList();
        var best = top[0].pos; var bestScore = float.MinValue;
        foreach (var (c, prelim) in top)
        {
            var score = prelim + CoverScore(b, c, node, nodePos) * 3f;
            if (lookPt is { } lp)
            {
                var d = new Vector3(lp.X - c.X, lp.Y - c.Y, 0);
                if (d.LengthSquared() > 25f) score += Perception.OpenDistance(eyeOf(c), Vector3.Normalize(d), 700f) * 0.05f;
            }
            if (score > bestScore) { bestScore = score; best = c; }
        }
        return best;
    }

    /// <summary>
    /// Пост-плент (T): позиция вокруг заложенной бомбы — на дистанции 420–1150 ед., С ОБЗОРОМ на бомбу, не рядом с уже занятыми
    /// (≥90 ед.), поближе к боту. Так бомбу защищают, а не разбегаются и не стоят где попало.
    /// </summary>
    public Vector3? PickGuardPost(BotState b, Vector3 bomb, Vector3 pos)
    {
        if (_nav is null) return null;
        var others = Bots.Values.Where(o => o != b && o.PostPos.HasValue && o.PostNode == "__guard").ToList();
        Vector3? best = null; var bestScore = float.MinValue;
        foreach (var c in _nav.CentersNear(bomb, 1150f, 110f))
        {
            var d = Dist2D(c, bomb);
            if (d < 420f) continue;
            var minOther = others.Count == 0 ? 220f : others.Min(o => Dist2D(c, o.PostPos!.Value));
            if (minOther < 90f) continue;
            if (!Perception.Clear(Perception.G(c + new Vector3(0, 0, 64f)), Perception.G(bomb + new Vector3(0, 0, 20f)), null, true)) continue;   // видно бомбу
            var score = -Dist2D(c, pos) * 0.6f + MathF.Min(minOther, 220f) * 0.5f - MathF.Abs(d - 800f) * 0.2f;
            score += CoverScore(b, c, "__guard", bomb) * 8f;                   // укрытие от подходов к бомбе
            if (score > bestScore) { bestScore = score; best = c; }
        }
        return best;
    }

    /// <summary>Идти к произвольной точке по навмешу (подход к бомбе / в зону закладки), не меняя приказ.</summary>
    /// <summary>Точка на маршруте к цели, откуда до неё не дальше want (для броска гранаты издалека). null — пути нет.</summary>
    public Vector3? ThrowSpot(Vector3 from, Vector3 target, float want)
    {
        if (_nav is null) return null;
        var path = _nav.FindPath(from, target);
        if (path is null || path.Count == 0) return null;
        var prev = from;
        foreach (var w in path)
        {
            if (Dist2D(w, target) <= want)
            {
                // точнее: точка на отрезке prev->w, где расстояние до цели примерно want
                for (var t = 0f; t <= 1f; t += 0.1f)
                {
                    var q = Vector3.Lerp(prev, w, t);
                    if (Dist2D(q, target) <= want) return q;
                }
                return w;
            }
            prev = w;
        }
        return null;
    }

    public bool GoTo(BotState b, Vector3 pos, Vector3 target, float now, float? arrive = null)
    {
        b.Order ??= new PlanOrder { To = b.Id, Intent = "goto", Node = "" };   // без приказа исполнитель не двигается
        b.TargetPos = target;
        b.DetourPoints.Clear();
        b.ArriveOverride = arrive;
        b.StuckSince = -1; b.LastPos = pos; b.LastProgressTime = now; b.Replans = 0;
        var path = _nav?.FindPath(pos, target) ?? new() { target };
        b.NoRoute = path is null;
        b.Waypoints = path ?? new();
        return !b.NoRoute;
    }

    /// <summary>
    /// Куда реально идти по приказу. save/retreat больше НЕ «беги на спавн»: LLM сама выбирает ноду,
    /// где безопасно отсидеться (это как hold, со своим направлением взгляда).
    /// Для save сохраняем выбранную моделью ноду; другие приказы могут переноситься на ближайшую холд-ноду.
    /// </summary>
    private string? ResolveTarget(PlanOrder o, string side, Vector3 from)
    {
        var node = _graph.Has(o.Node) ? o.Node : null;
        if (node is null) return null;
        // Сейв выполняем именно в выбранном месте, даже если нода помечена проходной.
        if (o.Intent == "save") return node;
        // Остальные приказы на проходной ноде (двери, проход, спавн) переносим на ближайшую холд-ноду:
        // иначе бот встаёт ровно в дверном проёме и смотрит оттуда. plant/defuse не трогаем — им нужна своя нода.
        if (o.Intent is "goto" or "hold" or "push" or "save" or "retreat" or "regroup" && !_graph.CanHold(node))
            return _graph.NearestHold(node) ?? node;
        return node;
    }

    // ---- тик (64 Гц) -----------------------------------------------------

    /// <summary>BotController принимает usercmd только для зарегистрированной пешки (иначе все вызовы -> -1).</summary>
    public bool EnsurePawn(BotState b, IntPtr pawn)
    {
        if (pawn == IntPtr.Zero) return false;
        if (b.RegisteredPawn == pawn) return true;
        StopMove(b);                                    // токены старой пешки недействительны
        b.RegisteredPawn = _bc.SetReplayPawn(b.Slot, pawn) ? pawn : IntPtr.Zero;
        return b.RegisteredPawn != IntPtr.Zero;
    }

    public void Tick(BotState b, Vector3 pos, float yawDeg, float now, IntPtr pawn, MoveOverride ov = default)
    {
        if (!EnsurePawn(b, pawn)) { b.Status = "no_pawn"; return; }

        // вторая половина крауч-джампа: присед в воздухе поднимает ноги над препятствием (до ~66 ед. вместо ~57)
        if (b.DuckAt > 0f && now >= b.DuckAt) { b.DuckAt = 0f; _bc.InjectUsercmd(b.Slot, IN_DUCK, 420); }

        // бой: рефлекс перехватывает движение (стоим / стрейфим); таймер застревания не копится
        if (ov.Mode == MoveMode.Stop) { StopMove(b); b.LastProgressTime = now; b.StuckSince = -1; b.Status = ov.Status ?? "fighting"; return; }
        if (ov.Mode == MoveMode.Forward)
        {
            b.LastProgressTime = now; b.StuckSince = -1; b.Status = ov.Status ?? "running";
            if (b.MoveToken == 0) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, 1f, 0f);
            else if (!_bc.UpdateUsercmdMovement(b.Slot, b.MoveToken, 1f, 0f)) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, 1f, 0f);
            return;
        }
        if (ov.Mode == MoveMode.Evade)
        {
            b.LastProgressTime = now; b.StuckSince = -1; b.Status = ov.Status ?? "under_fire";
            if (b.MoveToken == 0) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, ov.Forward, ov.Left);
            else if (!_bc.UpdateUsercmdMovement(b.Slot, b.MoveToken, ov.Forward, ov.Left))
                b.MoveToken = _bc.StartUsercmdMovement(b.Slot, ov.Forward, ov.Left);
            return;
        }
        if (ov.Mode == MoveMode.Strafe)
        {
            b.LastProgressTime = now; b.StuckSince = -1; b.Status = "fighting";
            if (b.MoveToken == 0) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, 0f, ov.Left);
            else if (!_bc.UpdateUsercmdMovement(b.Slot, b.MoveToken, 0f, ov.Left)) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, 0f, ov.Left);
            return;
        }

        if (b.Order is null) { if (b.MoveToken != 0) StopMove(b); return; }

        // прогресс / застревание. На фризе игра и так не пускает — таймер не копим, иначе до старта раунда
        // бот сменит ноду приказа просто потому что стоял.
        if (Dist2D(pos, b.LastPos) > 24f || RoundFrozen(now)) { b.LastPos = pos; b.LastProgressTime = now; b.StuckSince = -1; }

        if (now < b.ActionUntil) { StopMove(b); return; }   // plant/defuse в процессе
        if (b.NoRoute) { StopMove(b); return; }             // статус no_pos/no_route виден Cortex

        while (b.NodePath.Count > 1 && Reached(pos, b.NodePath[0], 130f))
            b.NodePath.RemoveAt(0);

        if (b.Waypoints.Count == 0)
        {
            StopMove(b);
            FinishOrder(b, now);
            return;
        }

        var wp = b.Waypoints[0];
        var last = b.Waypoints.Count == 1;
        // 2D-радиус съедал точку на шорте, пока бот стоял этажом ниже (шорт над КТ-спавном).
        var detourPoint = b.DetourPoints.Contains(wp);
        if (Reached(pos, wp, detourPoint ? 12f : last ? (b.ArriveOverride ?? _cfg.ArriveRadius) : WaypointRadius))
        {
            if (detourPoint) b.DetourPoints.Remove(wp);
            b.Waypoints.RemoveAt(0);
            return;
        }

        // застряли: прыжок -> перепланирование от текущей позиции (с прижатием к навмешу) -> без выпрямления.
        // Путевые точки вслепую НЕ пропускаем: бот стоит на месте, а список бы "доедал" до конца.
        var stuckFor = now - b.LastProgressTime;
        var toWp = Vector2.Normalize(new Vector2(wp.X - pos.X, wp.Y - pos.Y));
        /* Teammate collision is disabled; bots can pass through each other.
        if (TeammateInFront(b, pos, toWp, 70f, out _, out var sideDir, out var closing))
        {
            // один имеет приоритет: младший по слоту идёт, старший объезжает
            if (b.BlockPhase == 0)
            {
                b.BlockSide = sideDir;
                b.BlockPhase = closing > 25f ? 3 : 1;      // на нас едет — сразу назад; стоит — сначала вбок
                b.BlockUntil = now + (b.BlockPhase == 3 ? 0.55f : 0.5f);
            }
            if (b.BlockPhase == 1)
            {
                MoveLocal(b, 0.15f, b.BlockSide);
                b.Status = "avoid_side";
                if (now >= b.BlockUntil) { b.BlockPhase = 2; b.BlockUntil = now + 0.35f; }
                return;
            }
            if (b.BlockPhase == 2)
            {
                MoveLocal(b, 0.45f, 0f);
                b.Status = "avoid_forward";
                if (now >= b.BlockUntil) { b.BlockPhase = 3; b.BlockUntil = now + 0.55f; }
                return;
            }
            if (b.BlockPhase == 3)
            {
                MoveLocal(b, -0.55f, b.BlockSide);
                b.Status = "avoid_back";
                if (now >= b.BlockUntil) { ReplanRoute(b, pos, now); b.BlockPhase = 0; }
                return;
            }
        }
        else if (b.BlockPhase == 3)
        {
            MoveLocal(b, -0.55f, b.BlockSide);
            b.Status = "avoid_back";
            if (now >= b.BlockUntil) { ReplanRoute(b, pos, now); b.BlockPhase = 0; }
            return;
        }
        else b.BlockPhase = 0;
        */

        // A local hull-tested detour preserves the original route and remembers failed sides.
        if (stuckFor > 0.8f && now >= b.NextObstacleProbe)
        {
            b.NextObstacleProbe = now + 1.5f;
            if (TryObstacleDetour(b, pos, toWp, now)) return;
        }

        // упёрлись: если следующая точка заметно выше и близко (ящик/уступ) — сразу крауч-джамп; иначе через 0.8 с чередуем прыжок и крауч-джамп.
        // НО длинный подъём (пандус навмеша, «шорт из КТ») прыжком не берётся: бот будет прыгать в него бесконечно.
        // В этом случае не прыгаем, а перестраиваем маршрут (другой коридор/без выпрямления пути).
        var dz = wp.Z - pos.Z;
        var dhToWp = Dist2D(pos, wp);
        var farRamp = dz > 25f && dhToWp > 90f;
        if (farRamp && stuckFor > 0.8f && now >= b.NextRampReplan)
        {
            b.NextRampReplan = now + 2.5f;
            b.Replans++;
            ReplanRoute(b, pos, now);
            b.Status = "ramp_replan";
            return;
        }
        if (!farRamp && now - b.LastJump > 0.9f && ((stuckFor > 0.3f && dz > 36f) || stuckFor > 0.8f))
        {
            b.LastJump = now; b.JumpN++;
            _bc.InjectUsercmd(b.Slot, IN_JUMP, 120);
            if (dz > 36f || b.JumpN % 2 == 0) b.DuckAt = now + 0.12f;
        }
        // Несколько секунд без горизонтального сдвига (окно над B, стена, чужая высота) — цель меняем,
        // а не перестраиваем тот же маршрут. Иначе бот стоит и бесконечно репланит одну и ту же ноду.
        if (stuckFor > 3f && RetargetStuck(b, pos, now)) return;

        // долго заклинило — короткий шаг назад и вбок (потом снова идём к точке)
        if (b.Replans >= 1 && stuckFor > 1.5f && now > b.NextWiggle) { b.NextWiggle = now + 4f; b.WiggleUntil = now + 0.6f; b.WiggleDir = -b.WiggleDir; }
        if (now < b.WiggleUntil)
        {
            var wf = -0.7f; var wl = b.WiggleDir;
            if (b.MoveToken == 0) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, wf, wl);
            else if (!_bc.UpdateUsercmdMovement(b.Slot, b.MoveToken, wf, wl)) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, wf, wl);
            return;
        }

        var dir = Vector2.Normalize(new Vector2(wp.X - pos.X, wp.Y - pos.Y));
        // dir = AvoidTeammates(b, pos, dir); // teammates have no collision
        var yaw = yawDeg * MathF.PI / 180f;
        var fwd = new Vector2(MathF.Cos(yaw), MathF.Sin(yaw));
        var left = new Vector2(-MathF.Sin(yaw), MathF.Cos(yaw));
        var f = Vector2.Dot(dir, fwd);
        var l = Vector2.Dot(dir, left) * (_cfg.InvertLeft ? -1f : 1f);

        if (b.MoveToken == 0) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, f, l);
        else if (!_bc.UpdateUsercmdMovement(b.Slot, b.MoveToken, f, l)) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, f, l);

        if (b.Status != "stuck" || now - b.LastProgressTime < 0.2f) b.Status = b.Order?.Walk == true ? "walking" : "moving";
    }

    private static readonly TraceOptions ObstacleTrace = new()
    {
        InteractsAs = Contents.Player,
        InteractsWith = Contents.Solid | Contents.PlayerClip | Contents.StaticLevel | Contents.WorldGeometry | Contents.PhysicsProp | Contents.Window,
        InteractsExclude = Contents.Empty,
    };

    private bool TryObstacleDetour(BotState b, Vector3 pos, Vector2 dir, float now)
    {
        if (_nav is null || dir.LengthSquared() < 0.9f) return false;
        // Drop unfinished detour points before trying the other side.
        if (b.DetourPoints.Count > 0)
        {
            b.Waypoints.RemoveAll(w => b.DetourPoints.Contains(w));
            b.DetourPoints.Clear();
            if (b.Waypoints.Count == 0) return false;
            var target = b.Waypoints[0] - pos;
            if (target.X * target.X + target.Y * target.Y < 1f) return false;
            dir = Vector2.Normalize(new Vector2(target.X, target.Y));
        }
        var pawn = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(b.Slot)?.PlayerPawn.Value;
        if (pawn is null) return false;
        bool ClearHull(Vector3 from, Vector3 to)
        {
            var offset = new Vector3(0, 0, 4);
            var trace = Trace.TraceHullShape(Perception.G(from + offset), Perception.G(to + offset),
                new CounterStrikeSharp.API.Modules.Utils.Vector(-16, -16, 0),
                new CounterStrikeSharp.API.Modules.Utils.Vector(16, 16, 54), pawn, ObstacleTrace);
            // Teammates do not collide in this match.
            var hit = trace.HitEntity();
            return !trace.DidHit() || trace.Fraction > 0.98f || (hit is not null && hit.Handle != IntPtr.Zero && hit.DesignerName == "player");
        }
        var forward = new Vector3(dir.X, dir.Y, 0);
        if (ClearHull(pos, pos + forward * 70f)) return false;
        b.FailedDetours.RemoveAll(x => x.expires <= now);
        var side = new Vector3(-dir.Y, dir.X, 0);
        var candidates = new List<(Vector3? back, Vector3 side, Vector3 ahead, float cost)>();
        foreach (var backDist in new[] { 0f, 48f })
        foreach (var sign in new[] { 1f, -1f })
        foreach (var lateral in new[] { 64f, 96f, 144f })
        foreach (var distance in new[] { 80f, 128f })
        {
            var rawBack = pos - forward * backDist;
            var (backPt, backOff, backDz) = _nav.Snap(rawBack);
            if (backOff > 12f || MathF.Abs(backDz) > 32f) continue;
            if (backDist > 0 && (!_nav.LineWalkable(pos, backPt) || !ClearHull(pos, backPt))) continue;
            var rawSide = backPt + side * sign * lateral;
            var rawAhead = rawSide + forward * (distance + backDist);
            var (sidePt, sideOff, sideDz) = _nav.Snap(rawSide);
            var (aheadPt, aheadOff, aheadDz) = _nav.Snap(rawAhead);
            if (sideOff > 12f || aheadOff > 12f || MathF.Abs(sideDz) > 32f || MathF.Abs(aheadDz) > 32f) continue;
            if (b.FailedDetours.Any(x => Dist2D(x.point, aheadPt) < 50f)) continue;
            if (!_nav.LineWalkable(backPt, sidePt) || !_nav.LineWalkable(sidePt, aheadPt)) continue;
            if (!ClearHull(backPt, sidePt) || !ClearHull(sidePt, aheadPt)) continue;
            candidates.Add((backDist > 0 ? backPt : null, sidePt, aheadPt, lateral + backDist - distance * 0.25f));
        }
        if (candidates.Count == 0) return false;
        var best = candidates.OrderBy(x => x.cost).First();
        b.FailedDetours.Add((best.ahead, now + 30f));
        b.Waypoints.Insert(0, best.ahead);
        b.Waypoints.Insert(0, best.side);
        if (best.back is { } back) b.Waypoints.Insert(0, back);
        b.DetourPoints.Clear();
        if (best.back is { } backPoint) b.DetourPoints.Add(backPoint);
        b.DetourPoints.Add(best.side); b.DetourPoints.Add(best.ahead);
        b.LastPos = pos; b.LastProgressTime = now;
        b.Status = "obstacle_detour";
        return true;
    }

    private bool TeammateInFront(BotState b, Vector3 pos, Vector2 dir, float maxDist, out int otherSlot, out int side, out float closing)
    {
        otherSlot = -1; side = 1; closing = 0f;
        var ctrl = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(b.Slot);
        var pawn = ctrl?.PlayerPawn.Value;
        if (pawn is null || ctrl is null) return false;
        if (!Perception.TeammateRay(pawn, b.Slot, ctrl.TeamNum, new Vector3(pos.X, pos.Y, pos.Z + 64f),
                                    new Vector3(dir.X, dir.Y, 0f), maxDist, out otherSlot, out closing, out var otherPos))
            return false;
        if (closing < -25f) return false;                 // он уезжает от нас — не мешает
        if (otherSlot >= b.Slot) return false;            // младший по слоту имеет приоритет
        var dx = otherPos.X - pos.X; var dy = otherPos.Y - pos.Y;
        var cross = dir.X * dy - dir.Y * dx;
        side = cross > 0f ? -1 : 1;
        return true;
    }

    private bool TeammateAhead(BotState b, Vector3 pos, Vector2 dir, float maxDist)
    {
        var ctrl = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(b.Slot);
        var pawn = ctrl?.PlayerPawn.Value;
        if (pawn is null || ctrl is null) return false;
        return Perception.TeammateRay(pawn, b.Slot, ctrl.TeamNum, new Vector3(pos.X, pos.Y, pos.Z + 64f),
                                      new Vector3(dir.X, dir.Y, 0f), maxDist, out _, out var closing, out _) && closing > -25f;
    }

    private void MoveLocal(BotState b, float f, float l)
    {
        if (b.MoveToken == 0) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, f, l);
        else if (!_bc.UpdateUsercmdMovement(b.Slot, b.MoveToken, f, l)) b.MoveToken = _bc.StartUsercmdMovement(b.Slot, f, l);
    }

    /// <summary>
    /// Стоим на месте: берём другую соседнюю ноду, по возможности на том же этаже.
    /// Так бот уходит с «окна», если подъём не едется, вместо того чтобы упираться в стену.
    /// </summary>
    private bool RetargetStuck(BotState b, Vector3 pos, float now)
    {
        if (b.Order is null || b.Order.Intent == "save" || string.IsNullOrEmpty(b.Order.Node) || _graph.Pos(b.Order.Node) is null) return false;
        var failed = b.Order.Node;
        var here = _graph.Nearest(pos) ?? failed;
        var pool = _graph.Neighbors(here).Where(n => n != failed && n != b.PrevNode && _graph.Pos(n) is not null).ToList();
        if (pool.Count == 0)
            pool = _graph.Neighbors(failed).Where(n => n != failed && _graph.Pos(n) is not null).ToList();
        if (pool.Count == 0) return false;

        var sameFloor = pool.Where(n => MathF.Abs(_graph.Pos(n)!.Value.Z - pos.Z) < 80f).ToList();
        var pickFrom = sameFloor.Count > 0 ? sameFloor : pool;
        var next = pickFrom[Random.Shared.Next(pickFrom.Count)];
        b.PrevNode = failed;
        var side = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(b.Slot)?.TeamNum == 3 ? "CT" : "T";
        var intent = b.Order.Intent is "hold" or "save" or "retreat" or "regroup" ? b.Order.Intent : "goto";
        Assign(b, new PlanOrder { To = b.Id, Intent = intent, Node = next, Watch = b.Order.Watch }, pos, side, now, force: true);
        b.Status = "stuck_retarget";
        return true;
    }

    private void ReplanRoute(BotState b, Vector3 pos, float now)
    {
        if (_nav is null || b.TargetPos is not { } tgt) return;
        b.Replans++;
        // Перепланирование тоже должно уважать via-цепочку: раньше оно звало FindPath напрямую и бот,
        // застряв один раз, снова уходил по короткому, но «неправильному» маршруту (шорт через рампы у спавна).
        var path = BuildPath(pos, tgt, string.IsNullOrEmpty(b.TargetNode) ? null : b.TargetNode,
                             _graph.Pos(b.TargetNode) ?? tgt, b);
        if (path is { Count: > 0 }) { b.Waypoints = path; b.DetourPoints.Clear(); }
        b.LastProgressTime = now;
        b.Status = "moving";
    }

    private Vector2 AvoidTeammates(BotState b, Vector3 pos, Vector2 dir)
    {
        var eye = new Vector3(pos.X, pos.Y, pos.Z + 64f);
        var steer = Vector2.Zero;
        foreach (var o in Bots.Values)
        {
            if (ReferenceEquals(o, b)) continue;
            if (CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(o.Slot)?.PlayerPawn.Value is not { } op || op.AbsOrigin is not { } oo) continue;
            var dx = oo.X - pos.X; var dy = oo.Y - pos.Y;
            var dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist < 1f || dist > 110f) continue;
            var d = new Vector2(dx, dy) / dist;
            if (Vector2.Dot(d, dir) < 0.2f) continue;                 // он сзади/сбоку — не мешает
            var left = new Vector2(-dir.Y, dir.X);
            var right = new Vector2(dir.Y, -dir.X);
            var cross = dir.X * d.Y - dir.Y * d.X;
            var prefer = cross > 0f ? right : left;                   // уходим в сторону от напарника
            var alt = -prefer;
            var openPrefer = Perception.OpenDistance(eye, new Vector3(prefer.X, prefer.Y, 0f), 100f);
            var openAlt = Perception.OpenDistance(eye, new Vector3(alt.X, alt.Y, 0f), 100f);
            var side = openPrefer > 35f ? prefer : openAlt > 35f ? alt : prefer;
            steer += side * ((110f - dist) / 110f);
        }
        if (steer.LengthSquared() < 0.001f) return dir;
        var blended = Vector2.Normalize(dir + steer * 1.2f);
        if (Perception.OpenDistance(eye, new Vector3(blended.X, blended.Y, 0f), 100f) < 25f) return dir;
        return blended;
    }

    private void FinishOrder(BotState b, float now)
    {
        var o = b.Order!;
        switch (o.Intent)
        {
            case "plant":
            case "defuse":
                if (b.Status is not ("planted" or "defused" or "no_bomb" or "too_late" or "no_c4" or "seek_zone")) b.Status = "at_site";            // дальше работает Reflex.TaskTick: C4 + атака / подход к бомбе + USE
                break;
            case "hold":
            case "hold_bomb":
                b.Status = "holding";
                break;
            default: b.Status = "arrived"; break;
        }
        // приказ не сбрасываем: статус holding/arrived виден Cortex в snapshot
    }

    public void StopMove(BotState b)
    {
        if (b.MoveToken != 0) { _bc.CancelUsercmdMovement(b.Slot, b.MoveToken); b.MoveToken = 0; }
    }

    /// <summary>walk в приказе = зажатый Shift (IN_SPEED), как у игрока.</summary>
    private void SetWalkShift(BotState b, bool on)
    {
        if (on)
        {
            if (b.WalkShiftToken == 0)
                b.WalkShiftToken = _bc.InjectUsercmd(b.Slot, IN_SPEED, 600_000);
        }
        else if (b.WalkShiftToken != 0)
        {
            _bc.CancelUsercmdInjection(b.Slot, b.WalkShiftToken);
            b.WalkShiftToken = 0;
        }
    }

    private bool RoundFrozen(float now)
    {
        if (now - _rulesAt < 0.5f) return _frozen;
        _rulesAt = now;
        var rules = CounterStrikeSharp.API.Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;
        _frozen = rules is not null && (rules.WarmupPeriod || rules.FreezePeriod);
        return _frozen;
    }

    /// <summary>Точка взята, только если бот на том же этаже. Иначе шорт над спавном считается «уже пройденным».</summary>
    private static bool Reached(Vector3 pos, Vector3 wp, float radius) =>
        MathF.Abs(pos.Z - wp.Z) <= 72f && Dist2D(pos, wp) <= radius;

    private static float Dist2D(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X; var dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}
