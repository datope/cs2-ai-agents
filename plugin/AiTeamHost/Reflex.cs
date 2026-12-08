using System.Numerics;
using BotControllerApi;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using NumVec = System.Numerics.Vector3;

namespace AiTeamHost;

public enum MoveMode { None, Stop, Strafe, Forward, Evade }

public readonly record struct MoveOverride(MoveMode Mode, float Left = 0f, string? Status = null, float Forward = 0f);

/// <summary>Оружейный класс -> манера стрельбы.</summary>
public enum WClass { Knife, Pistol, Smg, Rifle, Sniper, Shotgun, Grenade, Other }

public static class Weapons
{
    public static WClass Classify(string name)
    {
        name = name.Replace("weapon_", "");
        return name switch
        {
            "knife" or "knife_t" or "bayonet" => WClass.Knife,
            "glock" or "usp_silencer" or "hkp2000" or "p250" or "deagle" or "elite" or "fiveseven" or "tec9" or "cz75a" or "revolver" => WClass.Pistol,
            "mp9" or "mac10" or "mp7" or "mp5sd" or "ump45" or "p90" or "bizon" => WClass.Smg,
            "ak47" or "m4a1" or "m4a1_silencer" or "galilar" or "famas" or "aug" or "sg556" or "m249" or "negev" => WClass.Rifle,
            "awp" or "ssg08" or "scar20" or "g3sg1" => WClass.Sniper,
            "nova" or "xm1014" or "mag7" or "sawedoff" => WClass.Shotgun,
            "hegrenade" or "flashbang" or "smokegrenade" or "molotov" or "incgrenade" or "decoy" or "c4" or "taser" => WClass.Grenade,
            _ => string.IsNullOrEmpty(name) ? WClass.Other : WClass.Other,
        };
    }

    /// <summary>Чем лучше оружие для боя, тем выше число.</summary>
    public static int CombatRank(string name) => Classify(name) switch
    {
        WClass.Sniper => name.Contains("awp") ? 90 : 70,
        WClass.Rifle => 80,
        WClass.Smg => 55,
        WClass.Shotgun => 45,
        WClass.Pistol => name.Contains("deagle") ? 40 : 30,
        WClass.Knife => 5,
        _ => 0,
    };

    public static bool Automatic(string name) => Classify(name) is WClass.Rifle or WClass.Smg;

    /// <summary>Патроны в запасе (вне обоймы).</summary>
    public static int ReserveOf(CBasePlayerWeapon w)
    {
        try { return w.ReserveAmmo[0]; } catch { return 1; }
    }

    /// <summary>Патроны/гранаты этого типа у игрока (CPlayer_WeaponServices.m_iAmmo по типу боеприпаса оружия); -1 — не удалось прочитать.</summary>
    public static int AmmoOf(CBasePlayerWeapon w, CPlayer_WeaponServices? ws)
    {
        try
        {
            var vd = w.GetVData<CBasePlayerWeaponVData>();
            if (vd is null || ws is null) return -1;
            int idx = vd.PrimaryAmmoType;
            return idx is >= 0 and < 32 ? ws.Ammo[idx] : -1;
        }
        catch { return -1; }
    }

    /// <summary>Запас патронов вне обоймы: по m_iAmmo, при неудаче — по m_pReserveAmmo.</summary>
    public static int TotalReserve(CBasePlayerWeapon w, CPlayer_WeaponServices? ws) => ReserveOf(w);    // у оружия — m_pReserveAmmo (m_iAmmo в CS2 живёт только у гранат)

    /// <summary>Сколько гранат в «стопке» (две флешки — один предмет со счётчиком в m_iAmmo): не меньше 1.</summary>
    public static int StackCount(CBasePlayerWeapon w, CPlayer_WeaponServices? ws) => Math.Max(1, AmmoOf(w, ws));
}

/// <summary>Рефлекс-состояние одного бота: прицел, зрение, бой.</summary>
public sealed class BotMind
{
    public AimState Aim = new();
    public BotView View = new();
    public float NextPerceive;

    // бой
    public int TargetSlot = -1;
    public float EngageSince;       // с какого момента видим цель непрерывно
    public float ReactionNeeded;    // сколько ждать до первого выстрела
    public float LastSeen;
    public NumVec LastSeenPos;
    public bool HasLastSeen;
    public float AttackUntil;       // пока "зажата" атака
    public float NextShotAt;        // не раньше этого — следующий выстрел/очередь
    public float BurstEndAt;
    public float NextScopeAt;
    public float ScopeSettledAt;    // когда зум «устоялся»: раньше этого снайпер не стреляет
    public float NextWeaponSwitch;
    public float NextReloadAt;
    public bool Reloading;          // начали перезарядку — не стреляем и не переключаем оружие до конца
    public float ReloadUntil;
    public int ReloadClip;
    public string ReloadWeapon = "";
    public int StrafeDir = 1;
    public float StrafeUntil;
    public bool Engaged;
    public string Weapon = "";
    public int Shots, Kills;
    public int Spray;               // выстрелов в текущей очереди (для компенсации отдачи)
    public float LastPressAt;
    public float NoEnemySince;
    public float PlantUntil; public long PlantToken;
    public float UseUntil; public long UseToken;
    public float NextNudge; public float NextSwitchC4;
    public int PlantFailures;
    public string PlantSite = "", PlantNode = "";
    public int PlantSearchIndex; public NumVec? PlantSearchTarget; public bool PlantRelocate; public float PlantPathDeadline;
    public HashSet<string> FailedPlantNodes = new();
    public float DodgeUntil, NextDodgeAt; public NumVec DodgeStart, DodgeDir, ThreatPos;
    public bool DodgeFromDamage; public int DodgeAttackerSlot = -1;
    public float AlertUntil;        // получили урон: расширенный обзор (быстрый поворот головы)
    public string State = "idle";   // для статуса/отладки
    public Dictionary<int, float> LastHeard = new();   // enemySlot -> когда последний раз слышали
    public NadeJob? Flying;         // брошенная, ещё не взорвавшаяся граната
    public bool Blind;
    public float NextFlashCheck, FlashAvoidUntil, FlashAvoidYaw;
    public string NadeInfo = "";
    public int HeardNow;
    public float BlockedSince;                            // с какого момента свой стоит в створе
    public float NextEvadePlan, NextRetakePlan;
    public bool CrouchFight;                              // в этой перестрелке стреляем из приседа (если из приседа цель видна)
    public bool CrouchOk; public float CrouchCheckAt;
    public bool HadPath;                                  // шёл по маршруту (для события arrived)
    public float EmptySince;                              // с какого момента в бою пустая обойма
    public float CheckUntil, CheckYaw;                    // «чекаем угол»: до какого времени стоим и куда смотрим
    public NumVec CheckedWp; public string CheckedNode = "";   // какой поворот/проход уже проверили (не повторять)
    public float NextDuckAt, LastEngagedEnd, NextCombatLog;
    public string FireWhy = "-";                          // почему сейчас не стреляем (диагностика)
    public float Dwell = 4f;                              // сколько стоять на посту до перебежки дальше
    public float PostSince;                               // когда бот занял пост (0 — ещё идёт)
    public float NextGlance, GlanceUntil; public int GlanceIdx;   // «выглянуть» в соседний сектор и вернуться
    // взгляд на посту: какая точка обзора РЕАЛЬНО видна с этого места (иначе бот смотрел в стену)
    public float NextLookCheck; public NumVec? LookPt;
    // свой напарник в створе: шаг в сторону, чтобы освободить линию огня (раньше просто стояли и ждали)
    public float SideUntil, NextSideAt, BlockEventAt; public int SideDir = 1;
    public float NextAmmoEvent;                            // не спамить событием «кончились патроны»
    public float NextDefuseAnnounce;                       // «рефлекс: иду резать» — не чаще раза в 10 с
    public float NextCanPlant;                             // «я на сайте с бомбой» — не чаще раза в 10 с
    // подбор оружия с земли (рефлекс)
    public float NextPickupCheck, NextPickupPath, NextPickupUse;
}

/// <summary>
/// REFLEX (64 Гц): прицел + стрельба + реакция на врагов. Решает "куда смотреть, когда стрелять, как стрейфиться".
/// Решения "куда идти / что делать" — не здесь (это приказ LLM, BotRunner).
/// </summary>
public sealed class Reflex
{
    private const ulong IN_ATTACK = 1UL << 0;
    private const ulong IN_ATTACK2 = 1UL << 11;
    private const ulong IN_DUCK = 1UL << 2;
    public Action<string>? Log;                                    // диагностика боя -> лог плагина
    private const ulong IN_RELOAD = 1UL << 13;
    private const float SpreadJitterMax = 0.30f;
    private const float SpreadBiasMax = 1.0f;
    private const float ReactionMsMax = 280f;
    private const float RecoilDegMax = 0.45f;
    private const float PistolSmgStrafeMaxDist = 500f;

    private readonly IBotControllerApi _bc;
    private readonly NodeGraph _graph;
    private readonly BotRunner _runner;
    private readonly TeamKnowledge _know;
    private readonly AiConfig _cfg;
    private readonly Action<SnapEvent> _emit;
    private readonly Random _rng = new();
    private bool _bombSoonSent;                                    // событие bomb_soon — один раз за раунд
    private bool _bombFinalSent;                                   // bomb_final — последний звонок
    private bool _roundSoonSent;                                   // «20 с до конца раунда»
    public NadeCalib Calib = new();
    public Action<NadeResult>? OnNadeResult;
    public readonly Dictionary<int, BotMind> Minds = new();

    public Reflex(IBotControllerApi bc, NodeGraph graph, BotRunner runner, TeamKnowledge know, AiConfig cfg, Action<SnapEvent> emit)
    {
        _bc = bc; _graph = graph; _runner = runner; _know = know; _cfg = cfg; _emit = emit;
    }

    public BotMind Mind(int slot)
    {
        if (!Minds.TryGetValue(slot, out var m)) Minds[slot] = m = new BotMind();
        return m;
    }

    public void Drop(int slot)
    {
        if (Minds.Remove(slot)) NativeAim.ClearView(slot);
    }

    /// <summary>Новый раунд: сбросить прицел/цели (углы вернуть движку).</summary>
    public void ResetAll()
    {
        foreach (var s in Minds.Keys.ToList()) NativeAim.ClearView(s);
        Minds.Clear();
        _bombSoonSent = false;
        _roundSoonSent = false;
    }

    /// <summary>Получили урон: резко осматриваемся в сторону стрелявшего (как индикатор урона у игрока).</summary>
    public bool OnUnderFire(int botSlot, CCSPlayerPawn pawn, int attackerSlot, NumVec attackerPos, float now, bool fromDamage = false)
    {
        var m = Mind(botSlot);
        if (pawn.AbsOrigin is not { } o) return false;
        if (m.View.Visible.Any(e => e.Slot == attackerSlot))
        {
            if (!fromDamage) return false;
            // The cached view may still show an attacker who has just moved behind a door.
            var eyeNow = new NumVec(o.X, o.Y, o.Z + Perception.EyeHeight);
            var attackerPawn = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(attackerSlot)?.PlayerPawn.Value;
            if (Perception.Clear(Perception.G(eyeNow), Perception.G(attackerPos + new NumVec(0, 0, 50f)), pawn, false, attackerPawn))
                return false;
        }
        if (now < m.NextDodgeAt)
        {
            if (!fromDamage) return false;
            if (now < m.DodgeUntil && m.DodgeDir.LengthSquared() > 0.01f)
            {
                m.DodgeFromDamage = true;
                m.DodgeAttackerSlot = attackerSlot;
                m.ThreatPos = attackerPos + new NumVec(0, 0, 50f);
                m.AlertUntil = now + 2f;
                return true;
            }
        }
        var pos = new NumVec(o.X, o.Y, o.Z);
        var delta = attackerPos - pos; delta.Z = 0;
        if (delta.LengthSquared() < 1f) return false;
        var left = NumVec.Normalize(new NumVec(-delta.Y, delta.X, 0));
        var eye = pos + new NumVec(0, 0, 48f);
        var leftRoom = Perception.OpenDistance(eye, left, 80f, pawn);
        var rightRoom = Perception.OpenDistance(eye, -left, 80f, pawn);
        var back = -NumVec.Normalize(delta);
        var backRoom = fromDamage && MathF.Max(leftRoom, rightRoom) < 30f ? Perception.OpenDistance(eye, back, 80f, pawn) : 0f;
        m.DodgeDir = MathF.Max(leftRoom, rightRoom) >= 30f ? (leftRoom >= rightRoom ? left : -left)
                     : backRoom >= 30f ? back : NumVec.Zero;
        m.DodgeStart = pos; m.DodgeUntil = now + 0.8f; m.NextDodgeAt = now + 1.5f;
        m.DodgeFromDamage = fromDamage; m.DodgeAttackerSlot = attackerSlot;
        m.ThreatPos = attackerPos + new NumVec(0, 0, 50f);
        m.AlertUntil = now + 2f;
        if (fromDamage)
            Log?.Invoke($"[under_fire] slot={botSlot} hit_by={attackerSlot} clearance left={leftRoom:F0} right={rightRoom:F0} back={backRoom:F0} move={(m.DodgeDir.LengthSquared() > 0.01f ? "yes" : "blocked")}");
        return true;
    }

    /// <summary>Пуля реально пойдёт к цели, а не в стену: трасса вдоль текущего прицела (с ошибкой) до дальности цели.</summary>
    /// <param name="why">"aim" — устаревшая точка прицела/стена, "teammate" — свой стоит в створе.</param>
    private static bool LineOfFire(CCSPlayerPawn pawn, NumVec eye, BotMind mind, Enemy target, NumVec aimTarget, int myTeam, out string why)
    {
        // Точка прицела могла устареть (цель шагнула за укрытие между тиками зрения) — не стреляем в стену.
        var tp = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(target.Slot)?.PlayerPawn.Value;
        if (!Perception.Clear(Perception.G(eye), Perception.G(aimTarget), pawn, false, tp))
        {
            Perception.LastBlock = "aim point blocked";
            why = "aim";
            return false;
        }

        var (p, y) = mind.Aim.Output();
        var pr = p * MathF.PI / 180f; var yr = y * MathF.PI / 180f;
        var dir = new NumVec(MathF.Cos(pr) * MathF.Cos(yr), MathF.Cos(pr) * MathF.Sin(yr), -MathF.Sin(pr));
        var end = eye + dir * (target.Dist + 25f);
        // Стены уже учтены видимостью (трасса до самой цели). Прежняя вторая проверка шла вдоль ПРИЦЕЛА с ошибкой наведения
        // и на дальних дистанциях цепляла косяк/ящик рядом с целью -> «видит врага, но не стреляет». Остался только запрет стрелять через своего.
        if (Perception.TeammateBlocks(Perception.G(eye), Perception.G(end), pawn, myTeam)) { why = "teammate"; return false; }
        why = "";
        return true;
    }

    /// <summary>В какую сторону шагнуть (left=+1/-1), чтобы свой перестал закрывать цель: проверяем реальную линию оттуда.</summary>
    private static int PickSideStep(CCSPlayerPawn pawn, NumVec eye, BotMind mind, Enemy target, int myTeam)
    {
        var (_, yaw) = mind.Aim.Output();
        var yr = yaw * MathF.PI / 180f;
        var left = new NumVec(-MathF.Sin(yr), MathF.Cos(yr), 0f);
        var tp = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(target.Slot)?.PlayerPawn.Value;
        var best = 1; var bestScore = -1f;
        foreach (var s in new[] { 1, -1 })
        {
            var off = eye + left * (s * 90f);
            var lineOk = Perception.Clear(Perception.G(off), Perception.G(target.AimPoint), pawn, false, tp)
                         && !Perception.TeammateBlocks(Perception.G(off), Perception.G(target.AimPoint), pawn, myTeam);
            var space = Perception.OpenDistance(off, left * s, 130f);        // есть ли вообще куда шагнуть
            var score = (lineOk ? 2f : 0f) + (space > 70f ? 1f : 0f);
            if (score > bestScore) { bestScore = score; best = s; }
        }
        return best;
    }

    public void OnEnemyKilled(int botSlot, int enemySlot)
    {
        _know.Kill(enemySlot);
        if (Minds.TryGetValue(botSlot, out var m)) m.Kills++;
        foreach (var mm in Minds.Values) if (mm.TargetSlot == enemySlot) { mm.TargetSlot = -1; mm.HasLastSeen = false; }
    }

    // ---- главный тик ----------------------------------------------------

    public void Tick(BotState b, CCSPlayerPawn pawn, int myTeam, float now, float dt)
    {
        var mind = Mind(b.Slot);
        var o = pawn.AbsOrigin!;
        var pos = new NumVec(o.X, o.Y, o.Z);
        var duck = 0f;
        try { if (pawn.MovementServices is { } mvs) duck = Math.Clamp(new CCSPlayer_MovementServices(mvs.Handle).DuckAmount, 0f, 1f); } catch { }
        var eye = pos + new NumVec(0, 0, Perception.EyeHeight - 18f * duck);      // в приседе глаза ниже — иначе промахи вверх

        if (!_runner.EnsurePawn(b, pawn.Handle)) return;
        if (!mind.Aim.Initialized) mind.Aim.Reset(pawn.EyeAngles.X, pawn.EyeAngles.Y);

        var active = pawn.WeaponServices?.ActiveWeapon.Value;
        mind.Weapon = (active?.DesignerName ?? "").Replace("weapon_", "");
        var wclass = Weapons.Classify(mind.Weapon);
        UpdateReloadState(active, mind, now);

        // 1) зрение (~12 Гц)
        if (now >= mind.NextPerceive)
        {
            mind.NextPerceive = now + 0.08f;
            mind.Blind = now < pawn.BlindUntilTime - 0.35f && pawn.FlashMaxAlpha > 150f;
            var alert = now < mind.AlertUntil;
            mind.View = mind.Blind ? new BotView { UpdatedAt = now } : Perception.Update(pawn, eye, mind.Aim.Pitch, mind.Aim.Yaw, myTeam, _graph, now,
                                          fovYaw: alert ? 180f : 62f, fovPitch: alert ? 90f : 48f);
            // слух теперь приходит реальными звуковыми событиями из плагина и решается LLM, а не рефлексом
            mind.HeardNow = 0;
            foreach (var e in mind.View.Visible)
            {
                _know.Report(e, b.Id, e.Node, now, out var isNew);
                if (isNew)
                    _emit(new SnapEvent { Type = "contact", By = b.Id, Node = e.Node, Count = mind.View.Visible.Count,
                                          Text = $"{e.Weapon} {e.Dist:F0}u" });
            }
        }

        // 1.5) за ~15 с до взрыва один раз сообщаем LLM: решение «держать/дефузить или уходить» — за ней
        BombSoonNotify(b, now);
        RoundSoonNotify(b, now);

        // 2) выбор цели: выбранную цель держим, пока она видна (никаких переключений «на лучшую»)
        Enemy? target = null;
        if (mind.TargetSlot >= 0) target = mind.View.Visible.FirstOrDefault(e => e.Slot == mind.TargetSlot);
        if (target is null && mind.View.Visible.Count > 0) target = mind.View.Visible[0];

        if (target is not null)
        {
            if (mind.TargetSlot != target.Slot || !mind.Engaged)
            {
                var fresh = !mind.Engaged;
                mind.EngageSince = now;
                var react = ReactionMsMax * Math.Clamp(_cfg.Reaction, 0f, 1f) / 1000f * (0.85f + (float)_rng.NextDouble() * 0.35f);
                if (_know.RecentlySeen(target.Slot, now, 5f)) react /= 3f;               // на врага уже есть свежая инфа — реагируем в 3 раза быстрее
                if (target.Dist < 420f) react *= 0.45f;                                  // в упор реагируют быстрее
                if (now - mind.LastEngagedEnd < 1.5f) react *= 0.3f;                      // только что дрались — прицел «горячий»
                if (!fresh) react = Math.Min(react, 0.14f);                               // смена цели посреди боя не обнуляет готовность
                mind.ReactionNeeded = react;
                mind.TargetSlot = target.Slot;
                mind.CrouchFight = _rng.NextDouble() < _cfg.CrouchFightChance;
                mind.BlockedSince = 0;
            }
            mind.Engaged = true;
            mind.LastSeen = now; mind.LastSeenPos = target.AimPoint; mind.HasLastSeen = true;
            mind.NoEnemySince = 0;
        }
        else
        {
            if (mind.NoEnemySince == 0) mind.NoEnemySince = now;
            if (mind.Engaged && now - mind.LastSeen > 0.5f) { mind.Engaged = false; mind.TargetSlot = -1; mind.LastEngagedEnd = now; }
        }

        var ov = new MoveOverride(MoveMode.None);
        var biasNow = 0f;

        // 3) желаемый взгляд и стрельба
        if (target is not null && !KeepDefusing(pawn, now))
        {
            mind.State = "engage";
            // грудь приоритетнее головы; если видна только голова — в неё
            var bodyPt = target.ChestVisible ? target.ChestAim
                       : target.HeadVisible ? target.HeadAim : target.AimPoint;
            var spread = Math.Clamp(_cfg.Spread, 0f, 1f);
            var aimPoint = bodyPt;
            var (dp, dy) = AimMath.AnglesTo(eye, aimPoint);
            // компенсация отдачи (эвристика: чем длиннее очередь, тем сильнее тянем вниз; точный aim punch в CSSharp недоступен)
            if (now - mind.LastPressAt > 0.38f) mind.Spray = 0;
            if (Weapons.Automatic(mind.Weapon)) dp += Math.Min(mind.Spray, 12) * RecoilDegMax * Math.Clamp(_cfg.Recoil, 0f, 1f);
            mind.Aim.DesiredPitch = dp; mind.Aim.DesiredYaw = dy;

            var err = AimMath.Error(mind.Aim.Pitch, mind.Aim.Yaw, dp, dy);
            var tol = Math.Clamp(MathF.Atan2(22f, MathF.Max(60f, target.Dist)) * 180f / MathF.PI, 1.2f, 9f);
            if (mind.Spray > 0) tol *= 1.4f;                                         // уже стреляем — очередь не обрываем из-за микро-ошибки
            var reacted = now - mind.EngageSince >= mind.ReactionNeeded;
            var speed = pawn.AbsVelocity is { } v ? MathF.Sqrt(v.X * v.X + v.Y * v.Y) : 0f;
            // ошибка наведения растёт со своей скоростью, длиной очереди и скоростью цели поперёк прицела
            var tspeed = MathF.Sqrt(target.Vel.X * target.Vel.X + target.Vel.Y * target.Vel.Y);
            biasNow = SpreadBiasMax * spread * (1f + speed / 220f + Math.Min(mind.Spray, 10) * 0.07f + tspeed / 400f);

            CancelTasks(b, mind);                       // перестрелка важнее: бросаем плент/дефуз
            PauseNade(b, mind, now);
            EnsureWeapon(b, pawn, mind, now);
            var clip = active?.Clip1 ?? 0;

            var open = true;
            if (reacted && err < tol && clip > 0)
            {
                open = LineOfFire(pawn, eye, mind, target, bodyPt, myTeam, out var blockWhy);
                if (open) { mind.BlockedSince = 0; mind.SideUntil = 0; }
                else if (blockWhy == "teammate")
                {
                    if (mind.BlockedSince == 0) mind.BlockedSince = now;
                    else if (now - mind.BlockedSince > 0.55f && now >= mind.NextSideAt)
                    {
                        // Свой в створе: раньше бот просто стоял и ждал (в логе — 18 с подряд с врагом в 10 м и пулей,
                        // которая не летит). Теперь делает шаг в сторону, откуда линия открыта, и зовёт LLM развести их.
                        mind.NextSideAt = now + 1.3f;
                        mind.SideDir = PickSideStep(pawn, eye, mind, target, myTeam);
                        mind.SideUntil = now + 0.5f;
                        if (now - mind.BlockEventAt > 4f)
                        {
                            mind.BlockEventAt = now;
                            _emit(new SnapEvent { Type = "teammate_block", By = b.Id, Node = b.Order?.Node, Text = $"{target.Dist:F0}u" });
                        }
                    }
                }
            }

            mind.FireWhy = !reacted ? "react" : wclass is WClass.Knife or WClass.Grenade or WClass.Other ? $"weapon:{mind.Weapon}"
                         : clip <= 0 ? "noammo" : err >= tol ? $"aim {err:F1}>{tol:F1}" : !open ? $"blocked[{Perception.LastBlock}]" : "fire";
            if (wclass is WClass.Knife or WClass.Grenade or WClass.Other) { /* ждём переключения оружия */ }
            else if (clip <= 0)
            {
                // Пусто и в обойме, и в запасе: перезаряжаться нечем, переключаться не на что. Раньше бот в этом
                // состоянии молча стоял в engage (в логе — `noammo`, враг в 966 ед.). Теперь зовём LLM: отходить /
                // сейвить / менять план — его слой, рефлекс только сообщает факт.
                var noAmmoAtAll = active is null || Weapons.TotalReserve(active, pawn.WeaponServices) <= 0;
                if (noAmmoAtAll && now >= mind.NextAmmoEvent)
                {
                    mind.NextAmmoEvent = now + 6f;
                    _emit(new SnapEvent { Type = "out_of_ammo", By = b.Id, Node = b.Order?.Node, Text = mind.Weapon });
                }
                // перезарядка не помогает (нет запаса) больше 2 с — берём другое заряженное оружие, а не стоим с пустым стволом
                if (mind.EmptySince == 0) mind.EmptySince = now;
                if (now - mind.EmptySince > 2.0f && SwitchToLoaded(b, pawn, mind, now)) mind.EmptySince = 0;
                else Reload(b, mind, pawn, now);
            }
            else if (reacted && err < tol && open)
                FireControl(b, mind, wclass, target, pawn, speed, now);
            if (mind.FireWhy != "fire" && now - mind.EngageSince > 1.2f && now - mind.LastPressAt > 1.2f && now >= mind.NextCombatLog)
            {
                mind.NextCombatLog = now + 2.5f;
                Log?.Invoke($"[combat] {(string.IsNullOrEmpty(b.Name) ? b.Id : b.Name)} видит врага d={target.Dist:F0} но не стреляет: {mind.FireWhy} (state={mind.State}, ammo={clip}, wep={mind.Weapon})");
            }

            // Движение в бою. Стрейф — пистолет/ПП только ближе 500 ед. до врага; с винтовкой,
            // снайперкой и дробовиком стоим (контр-стрейф), на дальней дистанции ещё и приседаем.
            // Шаг в сторону ради освобождения линии огня от своего — в любом случае.
            if (now < mind.SideUntil)
            {
                ov = new MoveOverride(MoveMode.Strafe, mind.SideDir);
            }
            else if (wclass is WClass.Pistol or WClass.Smg && target.Dist <= PistolSmgStrafeMaxDist)
            {
                if (now >= mind.StrafeUntil) { mind.StrafeDir = -mind.StrafeDir; mind.StrafeUntil = now + 0.30f + (float)_rng.NextDouble() * 0.35f; }
                ov = new MoveOverride(MoveMode.Strafe, mind.StrafeDir);
            }
            else if (wclass is WClass.Pistol or WClass.Smg)
            {
                ov = new MoveOverride(MoveMode.Stop);
            }
            else
            {
                ov = new MoveOverride(MoveMode.Stop);
                if (mind.CrouchFight && wclass is WClass.Rifle or WClass.Sniper or WClass.Shotgun && now >= mind.NextDuckAt)
                {
                    // приседаем, только если из приседа цель по-прежнему видна (иначе укрытие перед нами закрывает врага —
                    // раньше бот садился за ящик, терял цель и отворачивался)
                    if (now >= mind.CrouchCheckAt)
                    {
                        mind.CrouchCheckAt = now + 0.3f;
                        var low = Perception.G(pos + new NumVec(0, 0, Perception.EyeHeight - 18f));
                        var tp = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(target.Slot)?.PlayerPawn.Value;
                        mind.CrouchOk = Perception.Clear(low, Perception.G(target.AimPoint), pawn, false, tp);
                    }
                    if (mind.CrouchOk)
                    {
                        mind.NextDuckAt = now + 0.25f;
                        _bc.InjectUsercmd(b.Slot, IN_DUCK, 330);
                    }
                }
            }
        }
        else if (mind.HasLastSeen && now - mind.LastSeen < 2.2f)
        {
            // потеряли цель: держим прицел на последнем месте (враг может выглянуть снова) и первую секунду не уходим —
            // раньше через 0.5 с бот отворачивался по маршруту, хотя враг был за углом
            mind.State = "search";
            var (dp, dy) = AimMath.AnglesTo(eye, mind.LastSeenPos);
            mind.Aim.DesiredPitch = dp; mind.Aim.DesiredYaw = dy;
            if (now - mind.LastSeen < 1.0f) ov = new MoveOverride(MoveMode.Stop);
        }
        else
        {
            mind.HasLastSeen = false;
            mind.State = "move";
            if (!NadeTick(b, mind, pawn, pos, eye, now, ref ov) && !TaskTick(b, mind, pawn, pos, eye, now, ref ov)
                && !BombPickupTick(b, mind, pawn, pos, eye, now, ref ov)
                && !PickupTick(b, mind, pawn, pos, eye, now, ref ov))
            {
                // дошёл до цели приказа -> событие "arrived": что делать дальше, решает LLM (раньше тут были хардкод-перебежки)
                if (b.Waypoints.Count > 0) mind.HadPath = true;
                else if (mind.HadPath)
                {
                    mind.HadPath = false;
                    _emit(new SnapEvent { Type = "arrived", By = b.Id, Node = b.Order?.Node, Text = b.Order?.Intent });
                }
                // столкновения с союзниками выключены (mp_solid_teammates 0) — стопкой на одной точке они мешают друг другу стрелять; разъезжаемся
                if (b.Waypoints.Count == 0 && TeammateTooClose(b, pos, pawn.EyeAngles.Y) is { } away) ov = new MoveOverride(MoveMode.Strafe, away);
                DesiredFromOrder(b, mind, pawn, pos, eye, now, myTeam);
                ReadyWeapon(b, pawn, mind, wclass, now);                 // не ходить с гранатой/ножом/бомбой в руках
                MaybeReload(b, pawn, active, mind, now);

                // Закладывать сам рефлекс больше не решает (это решение LLM). Но чтобы она не проморгала момент,
                // рефлекс говорит ей: «я на сайте, бомба у меня, врагов нет — поставить?» (дебаунс 10 с).
                if (now >= mind.NextCanPlant
                    && pawn.InBombZone
                    && pawn.WeaponServices?.MyWeapons.Any(h => h.Value?.DesignerName == "weapon_c4") == true
                    && CounterStrikeSharp.API.Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault() is null
                    && mind.NoEnemySince > 0 && now - mind.NoEnemySince > 1.0f)
                {
                    mind.NextCanPlant = now + 10f;
                    _emit(new SnapEvent { Type = "can_plant", By = b.Id, Node = _graph.Nearest(pos), Text = "могу заложить" });
                }
            }
        }

        // A hit from an unseen shooter can trigger movement even while another enemy is visible.
        if ((target is null || (mind.DodgeFromDamage && target.Slot != mind.DodgeAttackerSlot))
            && now < mind.DodgeUntil && Distance2D(pos, mind.DodgeStart) < 50f)
        {
            if (target is null)
            {
                var (dp, dy) = AimMath.AnglesTo(eye, mind.ThreatPos);
                mind.Aim.DesiredPitch = dp; mind.Aim.DesiredYaw = dy;
            }
            var yaw = pawn.EyeAngles.Y * MathF.PI / 180f;
            var fwd = new NumVec(MathF.Cos(yaw), MathF.Sin(yaw), 0);
            var left = new NumVec(-MathF.Sin(yaw), MathF.Cos(yaw), 0);
            var f = NumVec.Dot(mind.DodgeDir, fwd);
            var l = NumVec.Dot(mind.DodgeDir, left) * (_cfg.InvertLeft ? -1f : 1f);
            ov = new MoveOverride(MoveMode.Evade, l, "under_fire", f);
        }

        // 4) прицел -> движок
        if (!mind.Blind) AvoidFlash(pawn, mind, eye, now);
        var avoidingFlash = now < mind.FlashAvoidUntil;
        if (avoidingFlash) { mind.Aim.DesiredYaw = mind.FlashAvoidYaw; mind.Aim.DesiredPitch = 0f; }
        var tau = avoidingFlash ? 0.04f : target is not null ? _cfg.AimTauMs / 1000f : 0.14f;
        var maxDps = avoidingFlash ? 1200f : target is not null ? _cfg.AimMaxDps : 300f;
        var jitter = 0f;
        mind.Aim.Step(dt, tau, maxDps, jitter);
        mind.Aim.StepBias(dt, 0f);
        var (op, oy) = mind.Aim.Output();
        NativeAim.SetView(b.Slot, op, oy);

        // 5) движение по приказу с учётом боя
        _runner.Tick(b, pos, pawn.EyeAngles.Y, now, pawn.Handle, ov);
    }

    /// <summary>Если живой напарник ближе ~48 ед. — в какую сторону (left = +1/−1) отойти; иначе null.</summary>
    private float? TeammateTooClose(BotState me, NumVec pos, float yawDeg)
    {
        var yr = yawDeg * MathF.PI / 180f;
        var left = new NumVec(-MathF.Sin(yr), MathF.Cos(yr), 0);
        foreach (var o in _runner.Bots.Values)
        {
            if (o == me) continue;
            var c = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(o.Slot);
            if (c is not { PawnIsAlive: true } || c.PlayerPawn.Value?.AbsOrigin is not { } p) continue;
            var rel = new NumVec(p.X - pos.X, p.Y - pos.Y, 0);
            if (rel.LengthSquared() > 48f * 48f || MathF.Abs(p.Z - pos.Z) > 40f) continue;
            // ровно в одной точке — расходимся по номеру слота, чтобы двое не ушли в одну сторону
            var side = rel.LengthSquared() < 4f ? (me.Slot < o.Slot ? 1f : -1f) : (NumVec.Dot(rel, left) > 0 ? -1f : 1f);
            return side;
        }
        return null;
    }

    // ---- бомба: таймер и уведомление LLM ------------------------------------------

    private bool _bombActive; private NumVec _bombPos; private float _bombRem; private float _bombAt = -10f;

    private void RefreshBomb(float now)
    {
        if (now - _bombAt < 0.3f) return;
        _bombAt = now;
        var c4 = CounterStrikeSharp.API.Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault();
        if (c4 is null || c4.BombDefused || c4.HasExploded || c4.AbsOrigin is not { } o) { _bombActive = false; return; }
        _bombActive = true; _bombPos = new NumVec(o.X, o.Y, o.Z); _bombRem = c4.C4Blow - now;
    }

    /// <summary>
    /// За ~15 с до взрыва один раз за раунд сообщаем LLM: «держать/дефузить или уходить» — решает она.
    /// Автопобега и автодефуза больше нет: если LLM не прикажет save/retreat/defuse, бот останется на месте.
    /// </summary>
    private void BombSoonNotify(BotState b, float now)
    {
        RefreshBomb(now);
        if (!_bombActive || _bombSoonSent) return;
        var rem = _bombRem - (now - _bombAt);
        if (rem <= 0f || rem > 15f) return;
        _bombSoonSent = true;
        var isCt = _cfg.AiSide.Equals("CT", StringComparison.OrdinalIgnoreCase);
        _emit(new SnapEvent
        {
            Type = "bomb_soon",
            By = b.Id,
            Node = _graph.Nearest(_bombPos),
            Text = isCt
                ? $"{rem:F0} с до взрыва. Если не разминируете — ВЫ ПРОИГРАЕТЕ раунд: режь провод или уходи."
                : $"{rem:F0} с до взрыва. Если её не разминируют — вы выиграете раунд.",
        });
    }

    /// <summary>За ~20 с до конца обычного таймера раунда (если бомба не поставлена) сообщаем команде.</summary>
    private void RoundSoonNotify(BotState b, float now)
    {
        if (_roundSoonSent || _bombActive) return;
        var rules = CounterStrikeSharp.API.Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;
        if (rules is null || rules.WarmupPeriod || rules.FreezePeriod) return;
        var total = rules.RoundTime > 0 ? (float)rules.RoundTime : 115f;
        var rem = total - (now - (float)rules.RoundStartTime);
        if (rem <= 0f || rem > 20f) return;
        _roundSoonSent = true;
        var isCt = _cfg.AiSide.Equals("CT", StringComparison.OrdinalIgnoreCase);
        _emit(new SnapEvent
        {
            Type = "round_soon",
            By = b.Id,
            Text = isCt
                ? $"{rem:F0}s left in the round. IF TIME RUNS OUT YOU WIN — hold positions, do not feed."
                : $"{rem:F0}s left in the round. IF TIME RUNS OUT YOU LOSE — plant the bomb or kill CT!",
        });
    }

    // ---- гранаты ---------------------------------------------------------------

    public void EnqueueNade(BotState b, NadeCmd cmd, float now)
    {
        var job = new NadeJob { Cmd = cmd, Created = now, PhaseAt = now };
        job.Cmd.Type = cmd.Type.ToLowerInvariant();
        if (job.Cmd.Type is not ("smoke" or "flash" or "he" or "molly" or "decoy")) job.Cmd.Type = "smoke";
        if (job.Cmd.Power is not ("full" or "mid" or "short")) job.Cmd.Power = "full";
        // jump/run меняют баллистику (+вертикальная/горизонтальная скорость игрока): таблицы калиброваны для броска стоя.
        // В режиме "накрыть место" эти флаги игнорируем; они имеют смысл только в явном лайнапе (yaw+pitch).
        if (cmd.Yaw is null || cmd.Pitch is null) { job.Cmd.Jump = false; job.Cmd.Run = false; }
        if (!string.IsNullOrEmpty(cmd.From) && _graph.Pos(cmd.From) is { } sp) job.StandPos = sp;
        if (!string.IsNullOrEmpty(cmd.Target) && _graph.Pos(cmd.Target) is { } tp) job.TargetPos = tp;
        if (cmd.Tx is { } tx && cmd.Ty is { } ty) job.TargetPos = new NumVec(tx, ty, 0f);       // точка координатами (тесты)
        if (cmd.Sx is { } sx && cmd.Sy is { } sy) job.StandPos = new NumVec(sx, sy, cmd.Sz ?? 0f);      // позиция броска координатами (тесты)
        // повтор той же команды (тип+цель+откуда) и переполнение очереди игнорируем
        if (b.Nades.Any(j => j.Cmd.Type == job.Cmd.Type && j.Cmd.Target == job.Cmd.Target && j.Cmd.From == job.Cmd.From
                             && j.Cmd.Yaw == job.Cmd.Yaw && j.Cmd.Pitch == job.Cmd.Pitch && j.Cmd.Tx == job.Cmd.Tx && j.Cmd.Ty == job.Cmd.Ty)) return;
        if (b.Nades.Count >= 3) return;
        b.Nades.Enqueue(job);
    }

    private void FailNade(BotState b, BotMind mind, NadeJob job, string why, float now)
    {
        job.Result = why;
        b.Nades.Dequeue();
        _emit(new SnapEvent { Type = "nade_failed", By = b.Id, Node = job.Cmd.Target, Text = $"{job.Cmd.Type}: {why}" });
        mind.NextWeaponSwitch = 0;                 // вернуть боевое оружие
        BackToOrder(b, now);                       // и вернуть маршрут к цели приказа (его подменил подход к точке броска)
    }

    /// <summary>
    /// Вернуть бота к приказу, ПРИНУДИТЕЛЬНО перестроив маршрут: бросок гранаты и подбор оружия водят бота
    /// через _runner.GoTo и затирают Waypoints. Без force Assign видит «тот же приказ» и не строит путь —
    /// бот остаётся «arrived» в случайной точке карты (так он и стоял посреди мида с приказом push:b_site).
    /// </summary>
    private void BackToOrder(BotState b, float now)
    {
        if (b.Order is not { } o) return;
        var ctrl = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(b.Slot);
        if (ctrl?.PlayerPawn.Value?.AbsOrigin is not { } p) return;
        _runner.Assign(b, o, new NumVec(p.X, p.Y, p.Z), _cfg.AiSide.ToUpperInvariant(), now, force: true);
    }

    /// <summary>Бой прервал подготовку: отпускаем кнопки, после боя начнём с экипировки заново.</summary>
    private void PauseNade(BotState b, BotMind mind, float now)
    {
        if (b.Nades.Count == 0) return;
        var job = b.Nades.Peek();
        if (job.Released || !job.Pressed) return;
        _bc.CancelUsercmdInjection(b.Slot, job.Token);
        job.Pressed = false; job.JumpDone = false; job.Phase = "equip"; job.PhaseAt = now;
    }

    private bool NadeTick(BotState b, BotMind mind, CCSPlayerPawn pawn, NumVec pos, NumVec eye, float now, ref MoveOverride ov)
    {
        if (b.Nades.Count == 0) return false;
        var job = b.Nades.Peek();
        var cmd = job.Cmd;
        // таймаут по фазам: дорога на позицию может занять ~минуту, остальные фазы — секунды
        var limit = job.Phase == "move" ? 45f : 8f;
        if (now - job.PhaseAt > limit || now - job.Created > 130f) { FailNade(b, mind, job, $"timeout в фазе {job.Phase}", now); return false; }

        var designer = NadeInfo.Designer(cmd.Type);
        // у CT "molly" — зажигалка
        if (cmd.Type == "molly" && pawn.WeaponServices?.MyWeapons.Any(h => h.Value?.DesignerName == "weapon_incgrenade") == true) designer = "incgrenade";
        var have = pawn.WeaponServices?.MyWeapons.Any(h => h.Value?.DesignerName == "weapon_" + designer) == true;
        if (!have && !job.Released) { FailNade(b, mind, job, $"нет {designer}", now); return false; }

        switch (job.Phase)
        {
            case "move":
            {
                if (job.StandPos is { } sp && NumVec.Distance(new NumVec(pos.X, pos.Y, 0), new NumVec(sp.X, sp.Y, 0)) > 18f)
                {
                    b.Status = "nade_move";
                    if (Weapons.Classify(mind.Weapon) is WClass.Grenade or WClass.Knife or WClass.Other) EnsureWeapon(b, pawn, mind, now);
                    if (b.Waypoints.Count == 0 || now >= mind.NextNudge) { mind.NextNudge = now + 2.5f; _runner.GoTo(b, pos, sp, now, 12f); }
                    return false;
                }
                job.Phase = "equip"; job.PhaseAt = now;
                return false;
            }
            case "equip":
            {
                ov = new MoveOverride(MoveMode.Stop, 0f, "nade_equip");
                if (mind.Weapon != designer)
                {
                    if (now >= mind.NextWeaponSwitch) { mind.NextWeaponSwitch = now + 0.7f; _bc.SwitchBotWeapon(b.Slot, NadeInfo.DefIndex(designer)); job.PhaseAt = now; }
                    return true;
                }
                if (now - job.PhaseAt > 0.55f) { job.Phase = "aim"; job.PhaseAt = now; }
                return true;
            }
            case "aim":
            {
                ov = new MoveOverride(MoveMode.Stop, 0f, "nade_aim");
                float yaw, pitch;
                var standEye = eye;
                if (cmd.Yaw is { } my && cmd.Pitch is { } mp) { yaw = my; pitch = mp; }
                else if ((cmd.Turn is not null || cmd.Tilt is not null) && job.TargetPos is { } rp)
                {
                    var (bp, by) = AimMath.AnglesTo(standEye, rp);
                    yaw = by + (cmd.Turn ?? 0f);
                    pitch = bp + (cmd.Tilt ?? 0f);
                }
                else if (job.TargetPos is { } tp)
                {
                    var d2 = MathF.Sqrt((tp.X - pos.X) * (tp.X - pos.X) + (tp.Y - pos.Y) * (tp.Y - pos.Y));
                    var p = Calib.SolvePitch(cmd.Type, cmd.Power, d2);
                    if (p is null)
                    {
                        // другая сила броска (ЛКМ / ЛКМ+ПКМ / ПКМ) может достать
                        foreach (var pw in new[] { "full", "mid", "short" })
                            if (pw != cmd.Power && Calib.SolvePitch(cmd.Type, pw, d2) is { } alt) { cmd.Power = pw; p = alt; break; }
                    }
                    if (p is null)
                    {
                        var rg = Calib.Range(cmd.Type, "full");
                        // далеко — подходим ближе по маршруту к цели и бросаем оттуда (раньше бот вставал с гранатой в руках и «тупил»)
                        if (rg is { } r && d2 > r.max && job.Relocations < 2 && _runner.ThrowSpot(pos, tp, (float)r.max * 0.8f) is { } spot)
                        {
                            job.Relocations++; job.StandPos = spot; job.Phase = "move"; job.PhaseAt = now;
                            cmd.Power = "full";
                            mind.NextWeaponSwitch = 0;
                            return false;
                        }
                        FailNade(b, mind, job, rg is null ? $"нет калибровки {cmd.Type}" : $"цель на {d2:F0} ед., бросок достаёт {rg.Value.min:F0}..{rg.Value.max:F0}", now);
                        return true;
                    }
                    yaw = AimMath.AnglesTo(standEye, tp).yaw; pitch = p.Value;
                }
                else { FailNade(b, mind, job, "нет цели и нет yaw/pitch", now); return true; }
                job.UsedYaw = yaw; job.UsedPitch = pitch;
                // Validate the initial throw corridor for every grenade, including manual lineups.
                var fdist = job.TargetPos is { } nadeTarget ? NumVec.Distance(standEye, nadeTarget) : 280f;
                var pathLen = MathF.Min(280f, fdist);
                var pr = pitch * MathF.PI / 180f; var yr = yaw * MathF.PI / 180f;
                var fdir = new NumVec(MathF.Cos(pr) * MathF.Cos(yr), MathF.Cos(pr) * MathF.Sin(yr), -MathF.Sin(pr));
                var fend = standEye + fdir * pathLen;
                if ((cmd.Type == "flash" && job.TargetPos is not null && fdist < 180f)
                    || !Perception.Clear(Perception.G(standEye), Perception.G(fend), pawn, false))
                {
                    FailNade(b, mind, job, "wall/too close", now);
                    return true;
                }
                mind.Aim.DesiredYaw = yaw; mind.Aim.DesiredPitch = pitch;
                var err = AimMath.Error(mind.Aim.Pitch, mind.Aim.Yaw, pitch, yaw);
                if (err < 0.5f && now - job.PhaseAt > 0.35f) { job.Phase = job.Cmd.Run ? "run" : "throw"; job.PhaseAt = now; }
                return true;
            }
            case "run":
            {
                // разбег по направлению взгляда (взгляд уже наведён)
                mind.Aim.DesiredYaw = job.UsedYaw; mind.Aim.DesiredPitch = job.UsedPitch;
                ov = new MoveOverride(MoveMode.Forward, 0f, "nade_run");
                if (now - job.PhaseAt > 0.45f) { job.Phase = "throw"; job.PhaseAt = now; }
                return true;
            }
            case "throw":
            {
                mind.Aim.DesiredYaw = job.UsedYaw; mind.Aim.DesiredPitch = job.UsedPitch;
                ov = job.Cmd.Run ? new MoveOverride(MoveMode.Forward, 0f, "nade_throw") : new MoveOverride(MoveMode.Stop, 0f, "nade_throw");
                const ulong A1 = 1UL << 0, A2 = 1UL << 11, JUMP = 1UL << 1;
                if (!job.Pressed)
                {
                    job.Pressed = true; job.PressAt = now;
                    var mask = cmd.Power switch { "mid" => A1 | A2, "short" => A2, _ => A1 };
                    job.Token = _bc.InjectUsercmd(b.Slot, mask, 900);      // страховка; отпускаем сами через Cancel
                    return true;
                }
                var t = now - job.PressAt;
                if (!job.Released && t >= 0.32f)
                {
                    if (cmd.Jump && !job.JumpDone) { _bc.InjectUsercmd(b.Slot, JUMP, 90); job.JumpDone = true; }   // jumpthrow: прыжок + отпускание одновременно
                    _bc.CancelUsercmdInjection(b.Slot, job.Token);
                    job.Released = true; job.ReleasedAt = now;
                    mind.Flying = job;
                    _emit(new SnapEvent { Type = "nade_thrown", By = b.Id, Node = cmd.Target, Text = $"{cmd.Type} {cmd.Power}{(cmd.Jump ? " jump" : "")}{(cmd.Run ? " run" : "")}" });
                }
                if (job.Released && now - job.ReleasedAt > 0.5f)
                {
                    b.Nades.Dequeue();
                    mind.NextWeaponSwitch = 0;                              // вернуть боевое оружие
                    BackToOrder(b, now);                                    // и маршрут к цели приказа (force)
                }
                return true;
            }
        }
        return false;
    }

    /// <summary>Событие детонации от плагина: привязываем к броску этого бота, считаем ошибку относительно цели.</summary>
    public void OnNadeDetonate(int botSlot, string type, NumVec at, float now)
    {
        if (!Minds.TryGetValue(botSlot, out var m) || m.Flying is null) return;
        var job = m.Flying; m.Flying = null;
        var bot = _runner.Bots.TryGetValue(botSlot, out var bs) ? bs : null;
        var res = new NadeResult
        {
            Id = job.Id, Bot = bot?.Id ?? "?", Type = type, Landed = at, Target = job.TargetPos,
            UsedPitch = job.UsedPitch, UsedYaw = job.UsedYaw, Power = job.Cmd.Power,
            ThrowDist = job.StandPos is { } s ? NumVec.Distance(new NumVec(s.X, s.Y, 0), new NumVec(at.X, at.Y, 0)) : 0f,
        };
        if (job.TargetPos is { } tp) res.ErrorUnits = NumVec.Distance(new NumVec(tp.X, tp.Y, 0), new NumVec(at.X, at.Y, 0));
        OnNadeResult?.Invoke(res);
        _emit(new SnapEvent { Type = "nade_landed", By = bot?.Id, Node = _graph.Nearest(at),
                              Text = $"{type}{(res.ErrorUnits >= 0 ? $" off-target {res.ErrorUnits:F0}u" : "")}" });
    }

    // ---- плент и дефуз -------------------------------------------------------

    /// <summary>
    /// Стоит ли идти резать провод БЕЗ приказа LLM: успеваю с запасом и я — лучший кандидат из живых.
    /// (Дубли не нужны: если кто-то уже режет или успевает ощутимо лучше — уступаем.)
    /// </summary>
    private bool AutoDefuseWanted(BotState b, NumVec pos, CPlantedC4 bomb, float now)
    {
        if (bomb.AbsOrigin is not { } o) return false;
        var bpos = new NumVec(o.X, o.Y, o.Z);
        var rem = bomb.C4Blow - now;
        if (rem <= 0.5f) return false;
        if (b.EvadeUntil > now) return false;                     // LLM велел уходить от бомбы — не лезем

        var ctrl = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(b.Slot);
        var mine = (ctrl?.PawnHasDefuser == true ? 5.2f : 10.2f) + NumVec.Distance(pos, bpos) / 210f;
        if (rem < mine + 0.7f) return false;                      // не успеваю — не бегу зря

        foreach (var other in _runner.Bots.Values)
        {
            if (other.Slot == b.Slot) continue;
            if (other.Order?.Intent == "defuse") return false;     // уже есть назначенный сапёр
            var c2 = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(other.Slot);
            if (c2 is not { PawnIsAlive: true } || c2.PlayerPawn.Value?.AbsOrigin is not { } p2) continue;
            var score2 = (c2.PawnHasDefuser ? 5.2f : 10.2f) + NumVec.Distance(new NumVec(p2.X, p2.Y, p2.Z), bpos) / 210f;
            if (score2 + 0.3f < mine && rem > score2 + 0.7f) return false;   // есть более подходящий и он успевает
        }
        return true;
    }

    private const ulong IN_USE = 1UL << 5;
    private const int DEF_C4 = 49;

    private static CCSGameRules? Rules() =>
        CounterStrikeSharp.API.Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;

    private void CancelTasks(BotState b, BotMind mind)
    {
        if (mind.PlantUntil > 0) { _bc.CancelUsercmdInjection(b.Slot, mind.PlantToken); mind.PlantUntil = 0; }
        if (mind.UseUntil > 0) { _bc.CancelUsercmdInjection(b.Slot, mind.UseToken); mind.UseUntil = 0; }
    }

    /// <summary>Возвращает true, если задача сама управляет взглядом/стоянкой (тогда обычное движение/взгляд не нужны).</summary>
    private bool TaskTick(BotState b, BotMind mind, CCSPlayerPawn pawn, NumVec pos, NumVec eye, float now, ref MoveOverride ov)
    {
        var intent = b.Order?.Intent;
        var rules = Rules();
        var bomb = CounterStrikeSharp.API.Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault();

        // ---- ДЕФУЗ РЕШАЕТ РЕФЛЕКС, а не LLM ----
        // Бомба тикает 40 с, Grok думает 10–12 с — ждать приказ нельзя. Если я CT, бомба заложена, провод никто не
        // режет и я успеваю (с запасом) — иду резать сам. Приказ LLM (defuse/save/retreat) имеет приоритет: если он
        // уже дал defuse, сюда не лезем; если приказал отходить — тоже (см. EvadeUntil/иначе он бы отменил сам себя).
        if (intent is not ("plant" or "defuse") && bomb is { BombDefused: false, HasExploded: false } && pawn.TeamNum == 3
            && AutoDefuseWanted(b, pos, bomb, now))
        {
            intent = "defuse";
            if (now >= mind.NextDefuseAnnounce)
            {
                mind.NextDefuseAnnounce = now + 10f;
                _emit(new SnapEvent { Type = "defuse_start", By = b.Id, Node = _graph.Nearest(pos), Text = "рефлекс: иду резать" });
            }
        }

        if (intent is not ("plant" or "defuse"))
        {
            CancelTasks(b, mind);
            mind.PlantFailures = 0; mind.PlantSearchIndex = 0; mind.PlantSearchTarget = null; mind.PlantRelocate = false; mind.PlantPathDeadline = 0; mind.PlantSite = mind.PlantNode = ""; mind.FailedPlantNodes.Clear();
            return false;
        }
        if (b.NoRoute && intent != "plant") return false;

        // ---------------- плент ----------------
        if (intent == "plant")
        {
            if (rules?.BombPlanted == true || bomb is not null) { b.Status = "planted"; CancelTasks(b, mind); return false; }
            var hasC4 = pawn.WeaponServices?.MyWeapons.Any(h => h.Value?.DesignerName == "weapon_c4") == true;
            if (!hasC4) { b.Status = "no_c4"; return false; }

            if (string.IsNullOrEmpty(mind.PlantSite))
            {
                var orderNode = b.Order?.Node ?? "";
                var a = _graph.Pos("a_site"); var bb = _graph.Pos("b_site");
                mind.PlantSite = orderNode.StartsWith("a_") || orderNode is "goose" or "ninja" ? "a"
                    : orderNode.StartsWith("b_") ? "b"
                    : a is { } ap && bb is { } bposSite && NumVec.Distance(pos, ap) <= NumVec.Distance(pos, bposSite) ? "a" : "b";
                mind.PlantNode = _graph.Kind(orderNode) is "site" or "plant" && _graph.Pos(orderNode) is not null ? orderNode : mind.PlantSite + "_site";
            }
            if (mind.PlantUntil > 0 && now >= mind.PlantUntil)
            {
                mind.PlantUntil = 0;
                mind.PlantFailures++;
            }
            // An unreachable search point is also a failed attempt, not an endless wait.
            if (mind.PlantPathDeadline > 0 && now >= mind.PlantPathDeadline && (!pawn.InBombZone || mind.PlantRelocate))
            {
                mind.PlantPathDeadline = 0;
                mind.PlantFailures++;
                b.Waypoints.Clear();
                mind.NextNudge = 0;
            }
            var searchSpot = mind.PlantSearchTarget ?? _graph.Pos(mind.PlantNode);
            if (!pawn.InBombZone && now >= mind.NextNudge && searchSpot is { } currentSpot
                && NumVec.Distance(pos, currentSpot) <= 45f)
            {
                mind.NextNudge = now + 1f;
                mind.PlantFailures++;
            }
            if (mind.PlantFailures >= 3)
            {
                mind.FailedPlantNodes.Add(mind.PlantNode);
                // Only actual site/plant nodes, never a neighbouring cover or route node.
                var root = _graph.Pos(mind.PlantSite + "_site");
                var next = _graph.Positions.Keys.Where(id => !mind.FailedPlantNodes.Contains(id)
                        && id.StartsWith(mind.PlantSite + "_") && _graph.Kind(id) is "site" or "plant"
                        && root is { } center && _graph.Pos(id) is { } point && NumVec.Distance(center, point) < 650f)
                    .OrderBy(id => NumVec.Distance(pos, _graph.Pos(id)!.Value)).FirstOrDefault();
                if (next is not null)
                {
                    mind.PlantNode = next;
                    if (b.Order is not null) b.Order.Node = next;
                    mind.PlantSearchIndex = 0;
                }
                else
                {
                    // One node or all nodes tried: keep looking around this plant node.
                    mind.PlantSearchIndex++;
                }
                var centerSpot = _graph.Pos(mind.PlantNode);
                if (centerSpot is { } centerPos && mind.PlantSearchIndex > 0)
                {
                    var index = mind.PlantSearchIndex - 1;
                    var radius = 64f * (1 + (index / 8) % 4);
                    var angle = (index % 8) * MathF.PI / 4f;
                    mind.PlantSearchTarget = centerPos + new NumVec(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius, 0f);
                }
                else mind.PlantSearchTarget = centerSpot;
                mind.PlantFailures = 0;
                mind.PlantRelocate = pawn.InBombZone;
                mind.PlantPathDeadline = 0;
                b.Waypoints.Clear(); mind.NextNudge = 0;
            }
            // Search target is a location near the same node, never a new non-plant node.
            if (mind.PlantSearchTarget is { } search && (!pawn.InBombZone || mind.PlantRelocate) && NumVec.Distance(pos, search) > 45f)
            {
                if (b.Waypoints.Count == 0 && now >= mind.NextNudge)
                {
                    mind.NextNudge = now + 1f;
                    mind.PlantPathDeadline = now + 8f;
                    _runner.GoTo(b, pos, search, now, 26f);
                }
                b.Status = "to_plant";
                return false;
            }
            mind.PlantRelocate = false;
            if (pawn.InBombZone) mind.PlantPathDeadline = 0;
            if (!pawn.InBombZone)
            {
                if (b.Waypoints.Count == 0 && now >= mind.NextNudge && searchSpot is { } spot)
                {
                    mind.NextNudge = now + 1f;
                    mind.PlantPathDeadline = now + 8f;
                    _runner.GoTo(b, pos, spot, now, 26f);
                }
                b.Status = "to_plant";
                return false;
            }

            ov = new MoveOverride(MoveMode.Stop, 0f, "planting");
            mind.Aim.DesiredPitch = 30f;                                   // смотрим в пол перед собой
            if (mind.Weapon != "c4")
            {
                b.Status = "equip_c4";
                if (now >= mind.NextSwitchC4) { mind.NextSwitchC4 = now + 0.8f; _bc.SwitchBotWeapon(b.Slot, DEF_C4); }
                return true;
            }
            if (now >= mind.PlantUntil)
            {
                mind.PlantUntil = now + 3.9f;
                mind.PlantToken = _bc.InjectUsercmd(b.Slot, IN_ATTACK, 3900);   // сайт: зажать атаку с C4 ~3.2 с
            }
            b.Status = "planting";
            return true;
        }

        // ---------------- дефуз ----------------
        if (bomb is null || bomb.BombDefused || bomb.HasExploded) { b.Status = bomb?.BombDefused == true ? "defused" : "no_bomb"; CancelTasks(b, mind); return false; }
        var bp = bomb.AbsOrigin;
        if (bp is null) return false;
        var bpos = new NumVec(bp.X, bp.Y, bp.Z);
        var hasKit = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(b.Slot)?.PawnHasDefuser == true;
        var need = hasKit ? 5.2f : 10.2f;
        // Не отказываемся по таймеру: пусть подбежит и попробует, даже если
        // по расчёту не успевает. Отменяет только реальный взрыв/дефуз.

        var dist = NumVec.Distance(pos, bpos);
        if (dist > 52f)
        {
            b.Status = "to_bomb";
            if (b.Waypoints.Count == 0 || now >= mind.NextNudge)
            {
                mind.NextNudge = now + 2.0f;
                _runner.GoTo(b, pos, bpos, now, 24f);
            }
            return false;
        }

        // у бомбы: смотрим на неё и держим USE
        ov = new MoveOverride(MoveMode.Stop, 0f, "defusing");
        var (dp, dy) = AimMath.AnglesTo(eye, bpos);
        mind.Aim.DesiredPitch = dp; mind.Aim.DesiredYaw = dy;
        var err = AimMath.Error(mind.Aim.Pitch, mind.Aim.Yaw, dp, dy);
        if (err < 10f && now >= mind.UseUntil)
        {
            mind.UseUntil = now + need + 0.6f;
            mind.UseToken = _bc.InjectUsercmd(b.Slot, IN_USE, (int)((need + 0.6f) * 1000));
        }
        b.Status = pawn.IsDefusing ? "defusing" : "to_bomb";
        return true;
    }

    // ---- подбор бомбы с земли ------------------------------------------------

    /// <summary>Начатый дефуз важнее мелькнувшего врага: режу провод и до взрыва меньше 12 с — не бросаем.</summary>
    private bool KeepDefusing(CCSPlayerPawn pawn, float now)
    {
        if (!pawn.IsDefusing) return false;
        var planted = CounterStrikeSharp.API.Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault();
        return planted is { BombDefused: false, HasExploded: false } && planted.C4Blow - now < 12f;
    }

    private NumVec? _looseC4; private float _looseC4At = -10f;

    /// <summary>Где лежит выпавшая C4 (кэш 0.5 с). null — бомбы на земле нет.</summary>
    private NumVec? LooseC4(float now)
    {
        if (now - _looseC4At < 0.5f) return _looseC4;
        _looseC4At = now;
        _looseC4 = null;
        foreach (var w in CounterStrikeSharp.API.Utilities.FindAllEntitiesByDesignerName<CBasePlayerWeapon>("weapon_c4"))
        {
            if (!w.IsValid || w.OwnerEntity.IsValid) continue;       // в чьих-то руках
            if (w.AbsOrigin is { } o) { _looseC4 = new NumVec(o.X, o.Y, o.Z); break; }
        }
        return _looseC4;
    }

    /// <summary>
    /// LLM сказала идти на ноду, рядом с которой лежит выпавшая бомба → рефлекс ведёт на САМУ бомбу
    /// (а не на точку поста в 200 ед. от неё) и подбирает её. Решение принимает LLM приказом goto/hold,
    /// здесь только исполнение — как со оружием, только цель задаёт мозг.
    /// </summary>
    private bool BombPickupTick(BotState b, BotMind mind, CCSPlayerPawn pawn, NumVec pos, NumVec eye, float now, ref MoveOverride ov)
    {
        if (b.Order is not { } o) return false;
        if (o.Intent is not ("goto" or "push" or "hold" or "regroup")) return false;
        if (pawn.TeamNum != 2) return false;                          // бомбу может поднять только T (CT у неё просто стоят)
        if (pawn.WeaponServices?.MyWeapons.Any(h => h.Value?.DesignerName == "weapon_c4") == true) return false;
        if (LooseC4(now) is not { } c4) return false;
        if (_graph.Pos(o.Node) is not { } nodePos) return false;
        // LLM решила идти за бомбой: приказ либо указывает на ноду, ближайшую к лежащей C4, либо бомба рядом с ней.
        // (Раньше требовалось ≤320 ед до ноды приказа — LLM часто называет соседнюю ноду, и подбор не включался.)
        var c4Node = _graph.Nearest(c4);
        if (c4Node != o.Node && NumVec.Distance(nodePos, c4) > 600f) return false;

        var d = NumVec.Distance(pos, c4);
        var (dp, dy) = AimMath.AnglesTo(eye, c4 + new NumVec(0, 0, 8f));
        if (d > 42f)
        {
            b.Status = "to_bomb_pickup";
            if (b.Waypoints.Count == 0 || now >= mind.NextPickupPath) { mind.NextPickupPath = now + 1.5f; _runner.GoTo(b, pos, c4, now, 24f); }
            mind.Aim.DesiredPitch = dp; mind.Aim.DesiredYaw = dy;
            return true;
        }

        ov = new MoveOverride(MoveMode.Stop, 0f, "bomb_pickup");
        mind.Aim.DesiredPitch = MathF.Max(dp, 20f);                   // смотрим вниз, на бомбу
        mind.Aim.DesiredYaw = dy;
        b.Status = "bomb_pickup";
        if (now >= mind.NextPickupUse) { mind.NextPickupUse = now + 0.4f; _bc.InjectUsercmd(b.Slot, IN_USE, 120); }
        return true;
    }

    // ---- подбор оружия с земли ------------------------------------------------

    /// <summary>
    /// Рефлекс: если рядом (≤380 ед.) лежит оружие ЛУЧШЕ того, что в руках, — дойти и поднять (IN_USE).
    /// Вызывается только когда врагов не видно (бой, плент/дефуз и гранаты приоритетнее), решение — без LLM.
    /// </summary>
    private bool PickupTick(BotState b, BotMind mind, CCSPlayerPawn pawn, NumVec pos, NumVec eye, float now, ref MoveOverride ov)
    {
        if (now < mind.NextPickupCheck)
            return b.Status is "pickup" or "pickup_move";        // уже идём за оружием — не дёргаем решение
        mind.NextPickupCheck = now + 0.5f;

        var curRank = Weapons.CombatRank(mind.Weapon);
        // оружие в руках ни у кого не «лежит»: собираем хэндлы из инвентарей и позиции живых игроков
        var held = new HashSet<IntPtr>();
        var near = new List<NumVec>();
        foreach (var p in CounterStrikeSharp.API.Utilities.GetPlayers())
        {
            if (p is not { IsValid: true, PawnIsAlive: true }) continue;
            var pp = p.PlayerPawn.Value;
            if (pp?.WeaponServices is not { } pws) continue;
            foreach (var h in pws.MyWeapons) if (h.Value is { } hw) held.Add(hw.Handle);
            if (pp.AbsOrigin is { } po) near.Add(new NumVec(po.X, po.Y, po.Z));
        }

        NumVec? best = null;
        var bestRank = curRank;
        var bestDist = 380f;
        // ВАЖНО: Utilities.GetAllEntities() отдаёт НЕтипизированные CEntityInstance, поэтому `ent is CBasePlayerWeapon`
        // всегда false. Ищем оружие по префиксу designer name — он отдаёт уже типизированные CBasePlayerWeapon.
        foreach (var w in CounterStrikeSharp.API.Utilities.FindAllEntitiesByDesignerName<CBasePlayerWeapon>("weapon_"))
        {
            if (!w.IsValid || held.Contains(w.Handle)) continue;                       // в чьих-то руках (по инвентарям)
            var owner = w.OwnerEntity;                                                 // и по владельцу сущности
            if (owner is { Raw: > 0 and < 0xFFFFFFFFu }) continue;
            var name = w.DesignerName.Replace("weapon_", "");
            if (Weapons.Classify(name) is not (WClass.Pistol or WClass.Smg or WClass.Rifle or WClass.Sniper or WClass.Shotgun)) continue;
            var rank = Weapons.CombatRank(name);
            if (rank <= bestRank) continue;                                            // не лучше текущего
            if (Weapons.ReserveOf(w) <= 0) continue;                                   // пустой ствол не поднимаем
            if (w.AbsOrigin is not { } o) continue;
            var wp = new NumVec(o.X, o.Y, o.Z);
            if (near.Any(pp => NumVec.Distance(pp, wp) < 45f)) continue;                // «лежит» у живого игрока = в руках
            var d = NumVec.Distance(pos, wp);
            if (d >= bestDist) continue;
            if (!Perception.Clear(Perception.G(eye), Perception.G(wp + new NumVec(0, 0, 12f)), pawn, false)) continue;
            best = wp; bestRank = rank; bestDist = d;
        }

        if (best is not { } target)
        {
            if (b.Status is "pickup" or "pickup_move")
            {
                // подобрали (или передумали): вернуть маршрут к цели приказа — GoTo увёл его к оружию
                BackToOrder(b, now);
                b.Status = "moving";
                mind.NextWeaponSwitch = 0;
                EnsureWeapon(b, pawn, mind, now);                 // взять в руки то, что подняли
            }
            return false;
        }

        var (dp, dy) = AimMath.AnglesTo(eye, target + new NumVec(0, 0, 10f));
        mind.Aim.DesiredPitch = dp; mind.Aim.DesiredYaw = dy;

        if (bestDist > 55f)
        {
            b.Status = "pickup_move";
            if (b.Waypoints.Count == 0 || now >= mind.NextPickupPath) { mind.NextPickupPath = now + 2.5f; _runner.GoTo(b, pos, target, now, 30f); }
            return true;
        }

        ov = new MoveOverride(MoveMode.Stop, 0f, "pickup");
        b.Status = "pickup";
        if (now >= mind.NextPickupUse) { mind.NextPickupUse = now + 0.5f; _bc.InjectUsercmd(b.Slot, IN_USE, 150); }
        return true;
    }

    // ---- взгляд вне боя: по ходу движения / на watch-ноды -------------------

    /// <summary>
    /// Куда смотреть вне боя. В пути — вперёд по маршруту. На месте — туда, куда сказала LLM (первая нода watch);
    /// если не сказала — в сторону вероятного врага. Никаких циклов «оглядеться по секторам»: это и было «мотание головой».
    /// </summary>

    /// <summary>Летящая флешка в поле зрения: рефлекс отворачивается, чтобы не ослепнуть.</summary>
    private void AvoidFlash(CCSPlayerPawn pawn, BotMind mind, NumVec eye, float now)
    {
        if (now < mind.FlashAvoidUntil || now < mind.NextFlashCheck) return;
        mind.NextFlashCheck = now + 0.08f;
        foreach (var e in CounterStrikeSharp.API.Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("flashbang_projectile"))
        {
            if (e.AbsOrigin is not { } o) continue;
            // Respect the decision for our own throw; other flashes remain automatic.
            if (mind.Flying is { Cmd.Type: "flash", Cmd.TurnAway: false } own
                && now - own.ReleasedAt < 3f && e.OwnerEntity.Value?.Handle == pawn.Handle) continue;
            var p = new NumVec(o.X, o.Y, o.Z);
            var d = NumVec.Distance(eye, p);
            if (d > 1000f) continue;
            var (_, fy) = AimMath.AnglesTo(eye, p);
            if (MathF.Abs(AimMath.Norm(fy - mind.Aim.Yaw)) > 80f) continue;      // уже смотрит в сторону/спиной
            if (!Perception.Clear(Perception.G(eye), Perception.G(p), pawn, false)) continue;   // за стеной
            var away = AimMath.Norm(fy + 180f);
            mind.FlashAvoidYaw = away;
            mind.FlashAvoidUntil = now + 0.9f;
            return;
        }
    }

    private void DesiredFromOrder(BotState b, BotMind mind, CCSPlayerPawn pawn, NumVec pos, NumVec eye, float now, int myTeam)
    {
        // Точки обзора берём в 3D (пол ноды + ~50 ед.): раньше Z приравнивался к глазам, и наклон ствола всегда
        // получался ноль. Ноды Dust 2 по высоте расходятся до 255 ед. (mid_doors -124 ... b_window +131), поэтому
        // бот с нулевым тангажом смотрел выше/ниже цели — в откос или в стену.
        NumVec At(Vector3 p) => new(p.X, p.Y, p.Z + Perception.EyeHeight);

        NumVec? look = null;
        var forced = b.Order?.Look is { Length: > 0 } lookNode && now < b.LookOnceUntil && _graph.Pos(lookNode) is { } fp
            ? (NumVec?)At(fp) : null;
        if (forced is { } fl) look = fl;
        else if (b.Waypoints.Count > 0)
        {
            var prev = pos;
            var acc = 0f;
            var targetWp = b.Waypoints[^1];
            foreach (var wpt in b.Waypoints)
            {
                var wp = new NumVec(wpt.X, wpt.Y, wpt.Z);
                acc += Distance2D(prev, wp);
                prev = wp;
                if (acc >= 160f) { targetWp = wp; break; }
            }
            look = new NumVec(targetWp.X, targetWp.Y, targetWp.Z + Perception.EyeHeight);
        }
        else if (b.Order is { Watch.Count: > 0 } o && _graph.Pos(o.Watch[0]) is { } w)
            look = At(w);
        else if (b.AgentBusy && b.Waypoints.Count == 0)
        {
            var here = !string.IsNullOrEmpty(b.PostNode) ? b.PostNode : _graph.Nearest(pos);
            if (here is not null)
            {
                if (_graph.OppositeNeighbor(here, b.PrevNode) is { } opp && _graph.Pos(opp) is { } op)
                    look = At(op);
                else
                {
                    foreach (var nb in _graph.Neighbors(here))
                    {
                        if (nb == b.PrevNode || _graph.Pos(nb) is not { } nbp) continue;
                        look = At(nbp);
                        break;
                    }
                }
            }
        }
        else if (b.Look.Count > 0)
        {
            var lp = b.Look[((b.LookShift % b.Look.Count) + b.Look.Count) % b.Look.Count];
            look = At(lp);
        }

        var stationary = b.Waypoints.Count == 0;
        if ((look is null || Distance2D(eye, look.Value) <= 40f) && stationary
            && _graph.Pos(myTeam == 2 ? "ct_spawn" : "t_spawn") is { } spawn)
            look = At(spawn);

        if (look is { } l && Distance2D(eye, l) > 40f)
        {
            if (stationary || forced is not null)
            {
                // На посту: берём ту точку обзора, которую с этого места РЕАЛЬНО видно. Раньше вместо этого
                // искали «самый длинный свободный луч» в ±180° — это давало направление «где дальше нет стены»
                // (часто за спину), а при полностью закрытом обзоре оставляло исходный yaw, то есть нос в стену.
                if (now >= mind.NextLookCheck)
                {
                    mind.NextLookCheck = now + 0.2f;
                    mind.LookPt = PickVisibleLook(b, pawn, eye, l);
                }
                if (mind.LookPt is { } vis) l = vis;
            }
            var (pitch, yaw) = AimMath.AnglesTo(eye, l);
            mind.Aim.DesiredYaw = yaw;
            mind.Aim.DesiredPitch = Math.Clamp(pitch, -25f, 25f);      // небо/пол не нужны, но и «всегда 0» — нет
        }
        else mind.Aim.DesiredPitch = 0f;
    }

    /// <summary>Первая из точек обзора, которая видна с поста (primary -> b.Look -> ближайшая по углу видимая нода -> открытый луч).</summary>
    private NumVec? PickVisibleLook(BotState b, CCSPlayerPawn pawn, NumVec eye, NumVec primary)
    {
        var eyeG = Perception.G(eye);
        var p1 = new NumVec(primary.X, primary.Y, primary.Z);
        if (Perception.Clear(eyeG, Perception.G(p1), pawn, false)) return p1;
        foreach (var lp in b.Look)
        {
            var cand = new NumVec(lp.X, lp.Y, lp.Z + Perception.EyeHeight);
            if (Distance2D(eye, cand) < 120f) continue;
            if (Perception.Clear(eyeG, Perception.G(cand), pawn, false)) return cand;
        }
        var (_, baseYaw) = AimMath.AnglesTo(eye, primary);
        NumVec? bestNode = null; var bestAng = float.MaxValue;
        foreach (var id in _graph.Ids)
        {
            if (_graph.Pos(id) is not { } np) continue;
            var cand = new NumVec(np.X, np.Y, np.Z + Perception.EyeHeight);
            var d = Distance2D(eye, cand);
            if (d < 120f || d > 1200f) continue;
            var (_, cy) = AimMath.AnglesTo(eye, cand);
            var ang = MathF.Abs(AimMath.Norm(cy - baseYaw));
            if (ang >= bestAng) continue;
            if (Perception.Clear(eyeG, Perception.G(cand), pawn, false)) { bestAng = ang; bestNode = cand; }
        }
        if (bestNode is not null) return bestNode;

        NumVec? bestRay = null; var bestRayScore = float.MinValue;
        for (var i = 0; i < 12; i++)
        {
            var yaw = baseYaw + i * 30f;
            var rad = yaw * MathF.PI / 180f;
            var dir = new NumVec(MathF.Cos(rad), MathF.Sin(rad), 0f);
            var open = Perception.OpenDistance(eye, dir, 600f);
            var ang = MathF.Abs(AimMath.Norm(yaw - baseYaw));
            var score = (open >= 160f ? 1000f : open) - ang * 2f;
            if (score > bestRayScore) { bestRayScore = score; bestRay = eye + dir * MathF.Max(120f, open); }
        }
        return bestRay ?? primary;
    }

    /// <summary>Переключиться на любое другое оружие с патронами в обойме (пистолет/второе основное). true — переключились.</summary>
    private bool SwitchToLoaded(BotState b, CCSPlayerPawn pawn, BotMind mind, float now)
    {
        if (mind.Reloading) return false;
        if (pawn.WeaponServices is not { } ws) return false;
        foreach (var h in ws.MyWeapons)
        {
            if (h.Value is not { } w) continue;
            var name = w.DesignerName.Replace("weapon_", "");
            if (name == mind.Weapon || Weapons.Classify(name) is not (WClass.Pistol or WClass.Smg or WClass.Rifle or WClass.Sniper or WClass.Shotgun)) continue;
            if (w.Clip1 <= 0) continue;
            var def = (int)(w.AttributeManager?.Item?.ItemDefinitionIndex ?? 0);
            if (def <= 0) continue;
            _bc.SwitchBotWeapon(b.Slot, def);
            mind.NextWeaponSwitch = now + 1.5f;                      // не переключаться обратно сразу
            return true;
        }
        return false;
    }

    /// <summary>Вне боя в руках должно быть боевое оружие (после гранаты/ножа/C4 — переключиться).</summary>
    private void ReadyWeapon(BotState b, CCSPlayerPawn pawn, BotMind mind, WClass wclass, float now)
    {
        if (b.Nades.Count > 0 || now < mind.PlantUntil || now < mind.UseUntil) return;
        if (wclass is WClass.Grenade or WClass.Knife or WClass.Other) EnsureWeapon(b, pawn, mind, now);
    }

    private static float Distance2D(NumVec a, NumVec b)
    {
        var dx = a.X - b.X; var dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    // ---- оружие ----------------------------------------------------------

    private static int ReserveOf(CBasePlayerWeapon w)
    {
        try { return w.ReserveAmmo[0]; } catch { return 1; }
    }

    private void EnsureWeapon(BotState b, CCSPlayerPawn pawn, BotMind mind, float now)
    {
        if (mind.Reloading || now < mind.NextWeaponSwitch) return;
        var ws = pawn.WeaponServices;
        if (ws is null) return;
        string bestName = ""; var bestRank = -1; int bestDef = -1;
        foreach (var h in ws.MyWeapons)
        {
            var w = h.Value;
            if (w is null) continue;
            var name = w.DesignerName.Replace("weapon_", "");
            var rank = Weapons.CombatRank(name);
            if (rank <= bestRank) continue;
            var def = (int)(w.AttributeManager?.Item?.ItemDefinitionIndex ?? 0);
            if (def <= 0) continue;
            // оружие без патронов (обойма пуста и запаса нет) не выбираем: иначе бот «видит врага» и стоит с пустым стволом
            if (Weapons.Classify(name) is WClass.Pistol or WClass.Smg or WClass.Rifle or WClass.Sniper or WClass.Shotgun
                && w.Clip1 <= 0 && Weapons.TotalReserve(w, ws) <= 0) continue;
            bestRank = rank; bestName = name; bestDef = def;
        }
        var curEmpty = Weapons.Classify(mind.Weapon) is WClass.Pistol or WClass.Smg or WClass.Rifle or WClass.Sniper or WClass.Shotgun
                       && (pawn.WeaponServices?.ActiveWeapon.Value is { } cw) && cw.Clip1 <= 0 && Weapons.TotalReserve(cw, pawn.WeaponServices) <= 0;
        if (bestDef > 0 && bestName != mind.Weapon && (curEmpty || Weapons.CombatRank(mind.Weapon) < bestRank))
        {
            _bc.SwitchBotWeapon(b.Slot, bestDef);
            mind.NextWeaponSwitch = now + 0.35f;
        }
    }

    private void Reload(BotState b, BotMind mind, CCSPlayerPawn pawn, float now)
    {
        if (mind.Reloading || now < mind.NextReloadAt) return;
        if (pawn.WeaponServices?.ActiveWeapon.Value is not { } active || Weapons.TotalReserve(active, pawn.WeaponServices) <= 0) return;
        mind.NextReloadAt = now + 1.0f;
        mind.Reloading = true;
        mind.ReloadWeapon = mind.Weapon;
        mind.ReloadClip = active.Clip1;
        mind.ReloadUntil = now + ReloadDuration(mind.Weapon);
        _bc.InjectUsercmd(b.Slot, IN_RELOAD, 0);
    }

    private static float ReloadDuration(string weapon) => Weapons.Classify(weapon) switch
    {
        WClass.Sniper => 3.9f,
        WClass.Rifle => 3.4f,
        WClass.Smg => 2.8f,
        WClass.Pistol => 2.6f,
        WClass.Shotgun => 3.6f,
        _ => 3.2f,
    };

    private static void UpdateReloadState(CBasePlayerWeapon? active, BotMind mind, float now)
    {
        if (!mind.Reloading) return;
        if (active is null || mind.Weapon != mind.ReloadWeapon || active.Clip1 > mind.ReloadClip || now > mind.ReloadUntil + 3f)
            mind.Reloading = false;
    }

    private void MaybeReload(BotState b, CCSPlayerPawn pawn, CBasePlayerWeapon? active, BotMind mind, float now)
    {
        if (mind.Reloading || active is null || now - mind.NoEnemySince < 1.0f || mind.NoEnemySince == 0) return;
        var wc = Weapons.Classify(mind.Weapon);
        if (wc is WClass.Knife or WClass.Grenade or WClass.Other) return;
        var max = active.GetVData<CCSWeaponBaseVData>()?.MaxClip1 ?? 30;
        if (max > 0 && active.Clip1 < max * 0.35f) Reload(b, mind, pawn, now);
    }

    // ---- огонь -----------------------------------------------------------

    private void FireControl(BotState b, BotMind mind, WClass wclass, Enemy target, CCSPlayerPawn pawn, float speed, float now)
    {
        if (mind.Reloading) return;
        switch (wclass)
        {
            case WClass.Sniper:
            {
                var scoped = pawn.IsScoped;
                if (!scoped && target.Dist > 350f)
                {
                    if (now >= mind.NextScopeAt) { mind.NextScopeAt = now + 0.7f; _bc.InjectUsercmd(b.Slot, IN_ATTACK2, 0); }
                    mind.ScopeSettledAt = 0f;                                  // вышли из зума — сброс
                    return;
                }
                // Только что прицелились: ждём, пока проиграется анимация зума и оружие станет точным.
                // Раньше выстрел шёл сразу после ПКМ (в тот же тик, как IsScoped стал true) — отсюда «стреляют не целясь».
                if (scoped && mind.ScopeSettledAt <= 0f) { mind.ScopeSettledAt = now + 0.45f; return; }
                if (now < mind.ScopeSettledAt) return;
                if (speed > 25f || now < mind.NextShotAt) return;              // снайпер стреляет только с полной остановки
                mind.NextShotAt = now + 1.5f;
                Press(b, mind, 60, now);
                break;
            }
            case WClass.Pistol:
                if (now < mind.NextShotAt) return;
                mind.NextShotAt = now + 0.26f + (float)_rng.NextDouble() * 0.08f;
                Press(b, mind, 45, now);
                break;
            case WClass.Shotgun:
                if (now < mind.NextShotAt) return;
                mind.NextShotAt = now + 0.9f;
                Press(b, mind, 60, now);
                break;
            default:   // винтовка / ПП: очереди по дистанции
            {
                if (now < mind.BurstEndAt) { Press(b, mind, 90, now); return; }
                if (now < mind.NextShotAt) return;
                var burst = target.Dist < 450f ? 0.55f : target.Dist < 900f ? 0.32f : 0.18f;
                mind.BurstEndAt = now + burst;
                mind.NextShotAt = now + burst + 0.18f + (float)_rng.NextDouble() * 0.20f;
                Press(b, mind, 90, now);
                break;
            }
        }
    }

    private void Press(BotState b, BotMind mind, int ms, float now)
    {
        if (now < mind.AttackUntil) return;
        mind.AttackUntil = now + ms / 1000f * 0.9f;
        _bc.InjectUsercmd(b.Slot, IN_ATTACK, ms);
        mind.Shots++;
        mind.LastPressAt = now;
        if (Weapons.Automatic(mind.Weapon)) mind.Spray += Math.Max(1, ms / 70);
    }
}
