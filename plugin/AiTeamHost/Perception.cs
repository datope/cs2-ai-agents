using System.Numerics;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using NumVec = System.Numerics.Vector3;
using GameVec = CounterStrikeSharp.API.Modules.Utils.Vector;

namespace AiTeamHost;

public sealed class Enemy
{
    public int Slot;
    public string Name = "";
    public NumVec Pos;          // origin (ноги)
    public NumVec Vel;
    public NumVec AimPoint;     // куда целиться (голова/грудь/ноги — что реально видно)
    public NumVec HeadAim, ChestAim; // видимая точка конкретного хитбокса
    public NumVec Head, Chest;  // реальные точки с учётом приседа цели
    public bool HeadVisible;
    public bool ChestVisible;   // грудь видна САМА по себе (голова может выглядывать из-за укрытия, а грудь — нет)
    public bool Ducked;
    public float Dist;
    public int Hp;
    public string Weapon = "";
    public string Node = "";
    public float Fov;           // угол до цели от текущего прицела, градусы
}

/// <summary>Что один бот видит прямо сейчас (обновляется ~12 Гц, кэшируется на 64-Гц тики).</summary>
public sealed class BotView
{
    public List<Enemy> Visible = new();
    public float UpdatedAt;
    public string Facing = "";   // на какую нод-точку смотрит
}

/// <summary>Контакт с противником в общем знании команды (туман войны: только то, что реально увидел кто-то из своих).</summary>
public sealed class ContactRec
{
    public int Slot;
    public NumVec Pos;
    public float SeenAt;
    public float PrevSeenAt = -100f;
    public string By = "";
    public string Node = "";
    public string Weapon = "";
    public bool Heard;          // услышан, а не увиден (позиция неточная)
}

public sealed class TeamKnowledge
{
    private readonly Dictionary<int, ContactRec> _byEnemy = new();
    public const float ForgetAfterSec = 25f;

    public ContactRec? Report(Enemy e, string by, string node, float now, out bool isNew)
    {
        isNew = !_byEnemy.TryGetValue(e.Slot, out var c) || now - c.SeenAt > 4f || c.Node != node;
        c ??= new ContactRec { Slot = e.Slot };
        if (c.SeenAt > 0f && !c.Heard && now - c.SeenAt > 0.05f) c.PrevSeenAt = c.SeenAt;
        c.Pos = e.Pos; c.SeenAt = now; c.By = by; c.Node = node; c.Weapon = e.Weapon; c.Heard = false;
        _byEnemy[e.Slot] = c;
        return c;
    }

    /// <summary>Услышали шаги/выстрел: позиция приблизительная. Свежий визуальный контакт не затираем.</summary>
    public void ReportHeard(int enemySlot, NumVec fuzzyPos, string by, string node, float now, out bool isNew)
    {
        isNew = !_byEnemy.TryGetValue(enemySlot, out var c) || now - c.SeenAt > 5f || c.Node != node;
        if (c is { Heard: false } && now - c.SeenAt < 3f) return;     // только что видели — слух не важен
        c ??= new ContactRec { Slot = enemySlot };
        c.Pos = fuzzyPos; c.SeenAt = now; c.By = by; c.Node = node; c.Heard = true;
        _byEnemy[enemySlot] = c;
    }

    public void Kill(int enemySlot) => _byEnemy.Remove(enemySlot);
    public void Clear() => _byEnemy.Clear();

    /// <summary>Был ли враг в прямой видимости кого-то из команды в последние withinSec секунд (до текущего тика).</summary>
    public bool RecentlySeen(int enemySlot, float now, float withinSec = 5f)
    {
        if (!_byEnemy.TryGetValue(enemySlot, out var c) || c.Heard) return false;
        if (c.SeenAt < now && now - c.SeenAt <= withinSec) return true;
        return c.PrevSeenAt > 0f && now - c.PrevSeenAt <= withinSec;
    }

    public IReadOnlyCollection<ContactRec> All => _byEnemy.Values;

    /// <summary>Контакты для LLM: по нодам, с возрастом и уверенностью (падает со временем).</summary>
    public List<SnapContact> ToSnapshot(float now)
    {
        foreach (var k in _byEnemy.Where(kv => now - kv.Value.SeenAt > ForgetAfterSec).Select(kv => kv.Key).ToList())
            _byEnemy.Remove(k);
        return _byEnemy.Values
            .Where(c => c.Node.Length > 0)
            .GroupBy(c => c.Node)
            .Select(g =>
            {
                var newest = g.OrderBy(c => now - c.SeenAt).First();
                var age = now - newest.SeenAt;
                return new SnapContact
                {
                    Node = g.Key,
                    Count = g.Count(),
                    Age = MathF.Round(age, 1),
                    Confidence = MathF.Round(MathF.Max(0.05f, (newest.Heard ? 0.6f : 1f) - age / ForgetAfterSec), 2),
                    By = newest.By,
                    Kind = g.All(c => c.Heard) ? "heard" : "seen",
                };
            })
            .OrderBy(c => c.Age)
            .ToList();
    }
}

public static class Perception
{
    private static readonly TraceOptions LosOpts = new()
    {
        InteractsAs = Contents.Player,
        InteractsWith = Contents.Solid | Contents.StaticLevel | Contents.WorldGeometry | Contents.PhysicsProp,
        InteractsExclude = Contents.Empty,
    };

    private static readonly TraceOptions HitboxOpts = new()
    {
        InteractsAs = Contents.Player,
        InteractsWith = Contents.Solid | Contents.StaticLevel | Contents.WorldGeometry | Contents.PhysicsProp | Contents.Hitbox,
        InteractsExclude = Contents.Empty,
    };

    // A candidate must hit the target's actual hitbox, not merely open air beside it.
    private static bool HitVisible(NumVec eye, NumVec point, CCSPlayerPawn self, CCSPlayerPawn target, out NumVec impact)
    {
        impact = default;
        var delta = point - eye;
        if (delta.LengthSquared() < 1f) return false;
        var end = point + NumVec.Normalize(delta) * 32f;
        if (Smokes.Blocks(eye, point, Server.CurrentTime)) return false;
        var hit = Trace.TraceEndShape(G(eye), G(end), self, HitboxOpts);
        var entity = hit.HitEntity();
        if (!hit.DidHit() || entity is null || entity.Handle != target.Handle || hit.Hitbox() == IntPtr.Zero) return false;
        var hp = hit.EndPos;
        impact = new NumVec(hp.X, hp.Y, hp.Z) + NumVec.Normalize(delta) * 0.5f;
        return true;
    }

    public const float EyeHeight = 64f;

    public static GameVec G(NumVec v) => new(v.X, v.Y, v.Z);

    /// <param name="target">пешка цели: попадание в неё = видим. Попадание в ДРУГОГО игрока обзор не закрывает, но и не открывает —
    /// луч продолжается за ним (раньше любой игрок на линии «открывал» обзор, и через него виделись враги за стеной).</param>
    public static bool Clear(GameVec from, GameVec to, CBaseEntity? ignore, bool ignoreSmoke = false, CBaseEntity? target = null)
    {
        var start = from; var skip = ignore;
        bool open = false;
        for (var i = 0; i < 5; i++)
        {
            var t = Trace.TraceEndShape(start, to, skip, LosOpts);
            if (!t.DidHit() || t.Fraction >= 0.995f) { open = true; break; }
            var he = t.HitEntity();
            if (he is null || he.Handle == IntPtr.Zero || he.DesignerName != "player") break;      // стена/проп — закрыто
            if (ignore is not null && (target is null || he.Handle == target.Handle)) { open = true; break; }              // попали в цель — видим
            if (ignore is null && target is not null && he.Handle == target.Handle) { open = true; break; }
            // на линии стоит другой игрок: идём дальше за ним
            var hp = t.EndPos;
            var dx = to.X - hp.X; var dy = to.Y - hp.Y; var dz = to.Z - hp.Z;
            var len = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (len < 4f) { open = true; break; }
            var k = 10f / len;
            start = new GameVec(hp.X + dx * k, hp.Y + dy * k, hp.Z + dz * k);
            skip = new CBaseEntity(he.Handle);
        }
        if (!open) return false;
        return ignoreSmoke || !Smokes.Blocks(new NumVec(from.X, from.Y, from.Z), new NumVec(to.X, to.Y, to.Z), Server.CurrentTime);   // дым закрывает обзор
    }

    /// <summary>Сколько юнитов луч идёт свободно в направлении dir (до max) — «просматриваемость» позиции.</summary>
    public static float OpenDistance(NumVec from, NumVec dir, float max, CBaseEntity? ignore = null)
    {
        var to = from + dir * max;
        var t = Trace.TraceEndShape(G(from), G(to), ignore, LosOpts);
        return !t.DidHit() ? max : t.Fraction * max;
    }

    /// <summary>Рейкаст в напарника перед ботом: луч из глаз в грудь, первым должен быть именно он; возвращает слот и скорость сближения.</summary>
    public static bool TeammateRay(CCSPlayerPawn self, int mySlot, int myTeam, NumVec eye, NumVec dir, float maxDist,
                                   out int slot, out float closing, out NumVec otherPos)
    {
        slot = -1; closing = 0f; otherPos = default;
        var d = dir; d.Z = 0f;
        if (d.LengthSquared() < 0.001f) return false;
        d = NumVec.Normalize(d);
        var best = float.MaxValue;
        foreach (var p in Utilities.GetPlayers())
        {
            if (!p.IsValid || p.Slot == mySlot || p.TeamNum != myTeam) continue;
            var ep = p.PlayerPawn.Value;
            if (ep?.AbsOrigin is not { } o) continue;
            var chest = new NumVec(o.X, o.Y, o.Z + 48f);
            var to = chest - eye;
            var dist = to.Length();
            if (dist < 1f || dist > maxDist) continue;
            var flat = new NumVec(to.X, to.Y, 0f);
            if (flat.LengthSquared() < 0.001f) continue;
            if (NumVec.Dot(NumVec.Normalize(flat), d) < 0.35f) continue;      // не перед нами
            var tr = Trace.TraceEndShape(G(eye), G(chest), self, LosOpts);
            if (!tr.DidHit() || tr.HitEntity()?.Handle != ep.Handle) continue; // сначала стена — не он
            if (dist < best)
            {
                best = dist;
                slot = p.Slot;
                otherPos = new NumVec(o.X, o.Y, o.Z);
                var v = ep.AbsVelocity;
                closing = v is null ? 0f : -(v.X * d.X + v.Y * d.Y);       // >0 — едет на нас
            }
        }
        return slot >= 0;
    }

    /// <summary>Первым на пути луча оказался свой игрок (стрелять нельзя — попадём в союзника).</summary>
    public static string LastBlock = "";

    public static bool TeammateBlocks(GameVec from, GameVec to, CBaseEntity? ignore, int myTeam)
    {
        var start = from; var skip = ignore;
        for (var i = 0; i < 4; i++)
        {
            var t = Trace.TraceEndShape(start, to, skip, LosOpts);
            if (!t.DidHit()) return false;
            var e = t.HitEntity();
            if (e is null || e.Handle == IntPtr.Zero || e.DesignerName != "player") return false;
            if (new CBaseEntity(e.Handle).TeamNum != myTeam) return false;               // первым стоит враг — стрелять можно
            var hp = t.EndPos;
            var ox = hp.X - from.X; var oy = hp.Y - from.Y; var oz = hp.Z - from.Z;
            if (ox * ox + oy * oy + oz * oz > 36f * 36f)
            {
                LastBlock = $"teammate {e.DesignerName} d={MathF.Sqrt(ox * ox + oy * oy + oz * oz):F0} team={new CBaseEntity(e.Handle).TeamNum}vs{myTeam}";
                return true;                                                              // свой заметно впереди — не стреляем
            }
            // свой «внутри» стрелка (стопка на одной точке): пулю он не закроет — смотрим, что за ним
            var dx = to.X - hp.X; var dy = to.Y - hp.Y; var dz = to.Z - hp.Z;
            var len = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (len < 4f) return false;
            var k = 12f / len;
            start = new GameVec(hp.X + dx * k, hp.Y + dy * k, hp.Z + dz * k);
            skip = new CBaseEntity(e.Handle);
        }
        return false;
    }

    /// <summary>
    /// Обновляет вид бота: враги в поле зрения с прямой видимостью (до головы/груди/ног).
    /// fovYaw/fovPitch — полуширина поля зрения в градусах.
    /// </summary>
    public static BotView Update(CCSPlayerPawn pawn, NumVec eye, float viewPitch, float viewYaw, int myTeam,
                                 NodeGraph graph, float now, float fovYaw = 62f, float fovPitch = 48f, float maxDist = 3800f)
    {
        var view = new BotView { UpdatedAt = now };
        var eyeG = G(eye);

        foreach (var p in Utilities.GetPlayers())
        {
            if (!p.IsValid || !p.PawnIsAlive || p.TeamNum == myTeam || p.TeamNum < 2) continue;
            var ep = p.PlayerPawn.Value;
            var eo = ep?.AbsOrigin;
            if (ep is null || eo is null) continue;

            var pos = new NumVec(eo.X, eo.Y, eo.Z);
            var dist = NumVec.Distance(eye, pos);
            if (dist > maxDist) continue;

            // присед цели: голова опускается с ~62 до ~44, грудь с 44 до ~32 над origin
            var duck = 0f;
            try { if (ep.MovementServices is { } ms) duck = Math.Clamp(new CCSPlayer_MovementServices(ms.Handle).DuckAmount, 0f, 1f); } catch { }

            // поле зрения (по груди цели)
            var chest = pos + new NumVec(0, 0, 44f - 12f * duck);
            var (pitch, yaw) = AimMath.AnglesTo(eye, chest);
            var dyaw = MathF.Abs(AimMath.Norm(yaw - viewYaw));
            var dpit = MathF.Abs(pitch - viewPitch);
            // вплотную (≤ 420 ед.) замечают врага с любой стороны — слух/периферия; иначе только в поле зрения
            if ((dyaw > fovYaw || dpit > fovPitch) && dist > 420f) continue;

            // прямая видимость: голова / грудь / ноги. Пробуем несколько точек хитбокса,
            // чтобы целиться в реально видимую часть, а не в центр за укрытием.
            var head = pos + new NumVec(0, 0, 62f - 18f * duck);
            var feet = pos + new NumVec(0, 0, 10f - 2f * duck);
            bool TryVisible(NumVec[] pts, out NumVec aim)
            {
                foreach (var p in pts)
                    if (HitVisible(eye, p, pawn, ep, out aim)) return true;
                aim = default;
                return false;
            }
            var headVis = TryVisible(new[] { head, head + new NumVec(5, 0, 0), head + new NumVec(-5, 0, 0), head + new NumVec(0, 5, 0), head + new NumVec(0, -5, 0) }, out var headAim);
            var chestVis = TryVisible(new[] { chest, chest + new NumVec(8, 0, 0), chest + new NumVec(-8, 0, 0), chest + new NumVec(0, 8, 0), chest + new NumVec(0, -8, 0), chest + new NumVec(14, 0, 0), chest + new NumVec(-14, 0, 0), chest + new NumVec(0, 14, 0), chest + new NumVec(0, -14, 0) }, out var chestAim);
            var feetVis = TryVisible(new[] { feet, feet + new NumVec(6, 0, 0), feet + new NumVec(-6, 0, 0), feet + new NumVec(0, 6, 0), feet + new NumVec(0, -6, 0) }, out var feetAim);
            // Sample limbs and the outline in a plane facing the observer.
            var horizontal = new NumVec(pos.X - eye.X, pos.Y - eye.Y, 0f);
            var side = horizontal.LengthSquared() > 1f ? NumVec.Normalize(new NumVec(-horizontal.Y, horizontal.X, 0f)) : new NumVec(1, 0, 0);
            var limbPoints = new List<NumVec>();
            foreach (var z in new[] { 52f, 42f, 32f, 22f, 12f })
                foreach (var offset in new[] { -18f, -12f, -6f, 6f, 12f, 18f })
                    limbPoints.Add(pos + side * offset + new NumVec(0, 0, z - duck * MathF.Min(12f, z * 0.2f)));
            var limbVis = !headVis && !chestVis && !feetVis && TryVisible(limbPoints.ToArray(), out feetAim);
            if (!headVis && !chestVis && !feetVis && !limbVis) continue;

            var vel = ep.AbsVelocity;
            view.Visible.Add(new Enemy
            {
                Slot = p.Slot,
                Name = p.PlayerName,
                Pos = pos,
                Vel = vel is null ? NumVec.Zero : new NumVec(vel.X, vel.Y, vel.Z),
                AimPoint = headVis ? headAim : chestVis ? chestAim : feetAim,
                HeadAim = headAim, ChestAim = chestAim,
                Head = head, Chest = chest, ChestVisible = chestVis,
                HeadVisible = headVis,
                Ducked = duck > 0.5f,
                Dist = dist,
                Hp = ep.Health,
                Weapon = (ep.WeaponServices?.ActiveWeapon.Value?.DesignerName ?? "").Replace("weapon_", ""),
                Node = graph.Nearest(pos) ?? "",
                Fov = MathF.Sqrt(dyaw * dyaw + dpit * dpit),
            });
        }
        view.Visible.Sort((a, b) => a.Fov.CompareTo(b.Fov));
        view.Facing = FacingNode(graph, eye, viewYaw);
        return view;
    }

    /// <summary>Отладка зрения: по каждому врагу — поле зрения и результат лучей (с деталями попадания).</summary>
    public static List<string> Debug(CCSPlayerPawn pawn, NumVec eye, float viewPitch, float viewYaw, int myTeam)
    {
        var lines = new List<string>();
        var eyeG = G(eye);
        foreach (var p in Utilities.GetPlayers())
        {
            if (!p.IsValid || p.TeamNum == myTeam || p.TeamNum < 2) continue;
            var ep = p.PlayerPawn.Value; var eo = ep?.AbsOrigin;
            if (ep is null || eo is null) { lines.Add($"{p.PlayerName}: нет пешки"); continue; }
            var pos = new NumVec(eo.X, eo.Y, eo.Z);
            var (pitch, yaw) = AimMath.AnglesTo(eye, pos + new NumVec(0, 0, 44f));
            var line = $"{p.PlayerName} alive={p.PawnIsAlive} d={NumVec.Distance(eye, pos):F0} dyaw={AimMath.Norm(yaw - viewYaw):F0} dpitch={pitch - viewPitch:F0}";
            foreach (var (name, dz) in new[] { ("head", 62f), ("chest", 44f), ("feet", 10f) })
            {
                var t = Trace.TraceEndShape(eyeG, G(pos + new NumVec(0, 0, dz)), pawn, LosOpts);
                var hit = t.HitEntity();
                line += $" | {name}: hit={t.DidHit()} frac={t.Fraction:F3} ent={hit?.DesignerName ?? "-"}";
            }
            var smokeBlocked = Smokes.Blocks(eye, pos + new NumVec(0, 0, 44f), Server.CurrentTime);
            line += $" | smoke_blocks={smokeBlocked} Clear(chest)={Clear(eyeG, G(pos + new NumVec(0, 0, 44f)), pawn)} active_smokes={Smokes.Active(Server.CurrentTime).Count}";
            lines.Add(line);
        }
        return lines;
    }

    /// <summary>Услышанный бот-ушами враг: позиция ПРИБЛИЗИТЕЛЬНАЯ (шум), дистанция/направление известны грубо.</summary>
    public sealed class Heard
    {
        public int Slot;
        public NumVec FuzzyPos;
        public float Dist;
        public string Bearing = "";   // front / left / right / behind
        public bool ThroughWall;
        public string Node = "";
    }

    private static readonly Random HearRng = new();

    /// <summary>
    /// Слух: бегущие враги (скорость &gt; 140 по земле) слышны в ~1100 ед. в открытую и ~600 сквозь стены; шаг/присед/ходьба — тишина.
    /// Точное место не отдаём: шум ±140 ед. и привязка к ближайшей ноде.
    /// </summary>
    public static List<Heard> Listen(CCSPlayerPawn pawn, NumVec eye, float viewYaw, int myTeam, NodeGraph graph,
                                     float openRange = 1100f, float wallRange = 600f, float minSpeed = 140f)
    {
        var res = new List<Heard>();
        var eyeG = G(eye);
        foreach (var p in Utilities.GetPlayers())
        {
            if (!p.IsValid || !p.PawnIsAlive || p.TeamNum == myTeam || p.TeamNum < 2) continue;
            var ep = p.PlayerPawn.Value; var eo = ep?.AbsOrigin; var ev = ep?.AbsVelocity;
            if (ep is null || eo is null || ev is null) continue;
            var speed = MathF.Sqrt(ev.X * ev.X + ev.Y * ev.Y);
            if (speed < minSpeed || MathF.Abs(ev.Z) > 60f) continue;                  // стоит / идёт тихо / в воздухе
            var pos = new NumVec(eo.X, eo.Y, eo.Z);
            var dist = NumVec.Distance(eye, pos);
            if (dist > openRange) continue;
            var open = Clear(eyeG, G(pos + new NumVec(0, 0, 40f)), pawn, false, ep);
            if (!open && dist > wallRange) continue;                                  // стены глушат
            var loud = MathF.Min(1f, speed / 230f);                                   // быстрее — громче
            if (dist > (open ? openRange : wallRange) * (0.55f + 0.45f * loud)) continue;
            var fuzz = new NumVec((float)(HearRng.NextDouble() - 0.5) * 420f, (float)(HearRng.NextDouble() - 0.5) * 420f, 0f);   // слух — не точное место (±210)
            var fuzzy = pos + fuzz;
            var (_, yaw) = AimMath.AnglesTo(eye, pos);
            var rel = AimMath.Norm(yaw - viewYaw);
            res.Add(new Heard
            {
                Slot = p.Slot, FuzzyPos = fuzzy, Dist = dist, ThroughWall = !open,
                Bearing = MathF.Abs(rel) < 45 ? "front" : MathF.Abs(rel) > 135 ? "behind" : rel > 0 ? "left" : "right",
                Node = graph.Nearest(fuzzy) ?? "",
            });
        }
        return res;
    }

    /// <summary>Ближайшая по направлению взгляда нода (±30°, 150..2600 ед.) — "куда смотрит бот".</summary>
    private static string FacingNode(NodeGraph graph, NumVec eye, float viewYaw)
    {
        string best = ""; var bestScore = float.MaxValue;
        foreach (var (id, p) in graph.Positions)
        {
            var d = new NumVec(p[0], p[1], p[2]);
            var dist = MathF.Sqrt((d.X - eye.X) * (d.X - eye.X) + (d.Y - eye.Y) * (d.Y - eye.Y));
            if (dist < 150f || dist > 2600f) continue;
            var (_, yaw) = AimMath.AnglesTo(eye, d);
            var da = MathF.Abs(AimMath.Norm(yaw - viewYaw));
            if (da > 30f) continue;
            var score = da + dist / 400f;
            if (score < bestScore) { bestScore = score; best = id; }
        }
        return best;
    }
}
