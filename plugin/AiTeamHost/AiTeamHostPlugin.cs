using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BotControllerApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API.ValveConstants.Protobuf;
using Microsoft.Extensions.Logging;

namespace AiTeamHost;

public sealed class AiConfig : BasePluginConfig
{
    [JsonPropertyName("BrainUrl")] public string BrainUrl { get; set; } = "ws://127.0.0.1:8765/ws";   // (устарело: теперь у каждого бота свой процесс)
    /// <summary>Каждый бот команды — отдельный процесс-«мозг» со своими запросами к LLM: b1 -> порт BrainBasePort, b2 -> +1 ... b5 -> +4.</summary>
    [JsonPropertyName("BrainBasePort")] public int BrainBasePort { get; set; } = 8771;
    /// <summary>Номер команды для фильтра голосов спектатора (css_voice 1|2|all|off): 1 — T, 2 — CT.</summary>
    [JsonPropertyName("VoiceTag")] public string VoiceTag { get; set; } = "1";
    /// <summary>true — css_aiside не меняет сторону (второй экземпляр плагина, управляющий CT).</summary>
    [JsonPropertyName("LockSide")] public bool LockSide { get; set; } = false;
    [JsonPropertyName("ProjectRoot")] public string ProjectRoot { get; set; } = "";
    [JsonPropertyName("MapDir")] public string MapDir { get; set; } = "data/maps/de_dust2";
    /// <summary>За какую сторону играет LLM-команда: T или CT. Остальные боты остаются нативными.</summary>
    [JsonPropertyName("AiSide")] public string AiSide { get; set; } = "T";
    [JsonPropertyName("SnapshotHz")] public float SnapshotHz { get; set; } = 4f;
    [JsonPropertyName("ArriveRadius")] public float ArriveRadius { get; set; } = 70f;
    [JsonPropertyName("StuckJumpSec")] public float StuckJumpSec { get; set; } = 0.7f;
    [JsonPropertyName("StuckSkipSec")] public float StuckSkipSec { get; set; } = 4f;
    /// <summary>Если бот "крабит" не в ту сторону — знак left инвертирован.</summary>
    [JsonPropertyName("InvertLeft")] public bool InvertLeft { get; set; } = false;
    /// <summary>Дублировать реплики рации текстом в игровой чат (по умолчанию выкл. — есть голос; включить: css_aichat 1).</summary>
    [JsonPropertyName("SayPlanInChat")] public bool SayPlanInChat { get; set; } = false;
    /// <summary>Писать в консоль CS2 (тильда) ошибки LLM и текст рации: css_ailog 0 — выключить.</summary>
    [JsonPropertyName("LogToConsole")] public bool LogToConsole { get; set; } = true;
    /// <summary>Базовый SteamID64 ботов ИИ (b1 = база+1...); 0 — не трогать. Нужен для аватарок (tools/make_avatars.py).</summary>
    [JsonPropertyName("BotSteamBase")] public ulong BotSteamBase { get; set; } = 0UL;   // фейковые SteamID аватарок не заработали (клиент берёт аватар из Steam) — выключено
    /// <summary>Имена ботов ИИ-команды по порядку b1..b5.</summary>
    [JsonPropertyName("BotNames")] public string[] BotNames { get; set; } = { "DS Liang", "DS Li", "DS Wang", "DS Zhang", "DS Liu" };
    /// <summary>Сколько ботов на сервере (2× размер сквада). Лаунчер пишет при старте матча.</summary>
    [JsonPropertyName("BotQuota")] public int BotQuota { get; set; } = 10;
    /// <summary>true — боты только по команде aibots 1 (лаунчер не ставит quota при старте).</summary>
    [JsonPropertyName("ManualBots")] public bool ManualBots { get; set; } = false;
    /// <summary>Файл аватарки в csgo/addons/avatars. У капитана (b1) — AvatarLead.</summary>
    [JsonPropertyName("Avatar")] public string Avatar { get; set; } = "deepseek.png";
    [JsonPropertyName("AvatarLead")] public string AvatarLead { get; set; } = "deepseek_red.png";
    // --- рефлекс боя (человекоподобные параметры) ---
    /// <summary>0 = без дрожания/разброса/tol, 1 = прежний максимум (джиттер 0.3°, tol и bias на полную).</summary>
    [JsonPropertyName("Spread")] public float Spread { get; set; } = 0f;
    /// <summary>0 = мгновенная реакция, 1 = ~280 мс до первого выстрела.</summary>
    [JsonPropertyName("Reaction")] public float Reaction { get; set; } = 0f;
    /// <summary>0 = без эвристики отдачи, 1 = прежний наклон вниз на выстрел очереди.</summary>
    [JsonPropertyName("Recoil")] public float Recoil { get; set; } = 0f;
    [JsonPropertyName("AimTauMs")] public float AimTauMs { get; set; } = 90f;          // сглаживание наведения
    [JsonPropertyName("AimMaxDps")] public float AimMaxDps { get; set; } = 520f;       // макс. угловая скорость, град/с
    /// <summary>Доля перестрелок, где бот на дистанции (>450 ед.) стреляет из приседа.</summary>
    [JsonPropertyName("CrouchFightChance")] public float CrouchFightChance { get; set; } = 0.7f;
}

public sealed class AiTeamHostPlugin : BasePlugin, IPluginConfig<AiConfig>
{
#if CT_BUILD
    public override string ModuleName => "AiTeamHostCT";      // второй экземпляр плагина: команда CT (свои 5 процессов-мозгов)
#else
    public override string ModuleName => "AiTeamHost";
#endif
    public override string ModuleVersion => "0.1.0";
    public override string ModuleAuthor => "cs2-ai";
    public override string ModuleDescription => "LLM-команда (brain) + рефлекс-исполнитель на BotController";

    public AiConfig Config { get; set; } = new();
    public void OnConfigParsed(AiConfig config) => Config = config;

    private static readonly PluginCapability<IBotControllerApi> BcCap = new("botcontroller:api");
    private IBotControllerApi? _bc;
    private readonly Dictionary<string, BrainBridge> _bridges = new();       // b1..b5 -> соединение с процессом этого бота
    private NodeGraph? _graph;
    private NavMesh? _nav;
    private readonly VoiceOut _voice = new();
    private BotRunner? _runner;
    private Reflex? _reflex;
    private readonly TeamKnowledge _know = new();
    private float _lastTickTime;
    private readonly Dictionary<string, float> _lastHeard = new();
    private readonly Dictionary<(int bot, int src, string type), float> _lastSound = new();
    private readonly List<SnapEvent> _events = new();
    private bool _roundOver;
    private string _lastBuy = "full";
    private int _lastPlanRound = -1;
    private string _lastPhase = "-";
    private float _lastSideCheck;
    private string _lastPlanSay = "";
    private int _snapsSent;

    /// <summary>Болванка для voice_1/voice_2: один бот команды, без brain; не снимается SyncBots.</summary>
    public const string VoiceBolvankaId = "v0";
    private int _voiceBolvankaSlot = -1;
    private bool _voiceBolvankaWanted;
    private int _voiceBolvankaSpawnAttempts;
    /// <summary>css_voice_1/2: один бот VoiceTest, без b1–b5 и без snapshot → brain (токены LLM не тратятся).</summary>
    private bool _voiceTestOnly;

    // ---- жизненный цикл --------------------------------------------------

    public override void Load(bool hotReload)
    {
        var mapDir = Path.Combine(Config.ProjectRoot, Config.MapDir.Replace('/', Path.DirectorySeparatorChar));
        try { _graph = new NodeGraph(mapDir); }
        catch (Exception ex) { Logger.LogError("граф не загрузился ({Dir}): {Msg}", mapDir, ex.Message); return; }
        Logger.LogInformation("граф: {N} нод, координат: {P}", _graph.Ids.Count(), _graph.PositionCount);

        var navPath = Path.Combine(mapDir, "nav_graph.json");
        try
        {
            _nav = File.Exists(navPath) ? new NavMesh(navPath) : null;
            Logger.LogInformation(_nav is null ? "навмеш: нет {F} (tools/export_nav.py) — ходим по прямой" : "навмеш: {A} областей", _nav is null ? navPath : _nav.AreaCount);
        }
        catch (Exception ex) { _nav = null; Logger.LogError("навмеш не загрузился: {Msg}", ex.Message); }

        for (var i = 1; i <= 5; i++)
        {
            var id = $"b{i}";
            var br = new BrainBridge($"ws://127.0.0.1:{Config.BrainBasePort + i - 1}/ws");
            br.Log += m => Server.NextFrame(() =>
            {
                Logger.LogInformation("[bridge {Id}] {Msg}", BotName(id), m);
                ConLog($"[AI][{BotName(id)}] {m}");
            });
            br.PlanReceived += (plan, meta) => Server.NextFrame(() => ApplyPlan(plan, meta));
            br.AgentBusyChanged += busy => Server.NextFrame(() =>
            {
                if (_runner is null) return;
                foreach (var bot in _runner.Bots.Values)
                    if (bot.Id == id) { bot.AgentBusy = busy; break; }
            });
            br.VoiceReceived += (vid, packets) => Server.NextFrame(() => _voice.Enqueue(new VoiceUtterance { BotId = vid, Packets = packets }));
            br.Start();
            _bridges[id] = br;
        }

        RegisterListener<Listeners.OnTick>(OnTick);
        RegisterListener<Listeners.OnMapStart>(_ => { _roundOver = false; _lastPlanRound = -1; _appliedIdentity.Clear(); _runner?.ResetTotals(); });
        AddTimer(1f / Math.Max(0.5f, Config.SnapshotHz), SendSnapshot, TimerFlags.REPEAT);
        AddTimer(1f, DevConsoleTick, TimerFlags.REPEAT);
        AddTimer(2f, DefaultOrders, TimerFlags.REPEAT);
    }

    private string _lastSite = "";
    private float _lastTickErr;

    private int _maxRoundsCache = -1; private float _maxRoundsAt = -100f;

    /// <summary>mp_maxrounds (кэш на 5 с).</summary>
    private int MaxRounds()
    {
        if (Server.CurrentTime - _maxRoundsAt < 5f && _maxRoundsCache >= 0) return _maxRoundsCache;
        _maxRoundsAt = Server.CurrentTime;
        try { _maxRoundsCache = ConVar.Find("mp_maxrounds")?.GetPrimitiveValue<int>() ?? 0; } catch { _maxRoundsCache = 0; }
        return _maxRoundsCache;
    }

    /// <summary>Инвентарь бота для контекста LLM: основное/пистолет, гранаты с количеством, C4, кит, патроны в запасе.</summary>
    private static void FillInventory(SnapPlayer sp, CCSPlayerController p, CCSPlayerPawn pawn, CBasePlayerWeapon? active)
    {
        sp.HasKit = p.PawnHasDefuser;
        if (pawn.WeaponServices is not { } ws) return;
        sp.Reserve = active is null ? 0 : Math.Max(0, Weapons.TotalReserve(active, ws));
        foreach (var h in ws.MyWeapons)
        {
            if (h.Value is not { } w) continue;
            var name = w.DesignerName.Replace("weapon_", "");
            if (name == "c4") { sp.HasC4 = true; continue; }
            if (NadeInfo.IsGrenade(name))
            {
                var t = NadeInfo.TypeFromDesigner(name);
                sp.Grenades[t] = sp.Grenades.GetValueOrDefault(t) + Weapons.StackCount(w, ws);
                continue;
            }
            switch (Weapons.Classify(name))
            {
                case WClass.Pistol: sp.Secondary = name; break;
                case WClass.Smg or WClass.Rifle or WClass.Sniper or WClass.Shotgun: sp.Primary = name; break;
            }
        }
    }

    /// <summary>Отладка инвентаря: css_aiinv &lt;b1..b5&gt; — что лежит в MyWeapons (Clip1, ReserveAmmo, стопка).</summary>
    [ConsoleCommand("css_aiinv", "css_aiinv <b1..b5> — инвентарь бота")]
    public void CmdInv(CCSPlayerController? player, CommandInfo cmd)
    {
        SyncBots();
        var id = cmd.ArgCount > 1 ? cmd.GetArg(1) : "b1";
        var bot = _runner?.Bots.Values.FirstOrDefault(b => b.Id == id);
        var ctrl = bot is null ? null : Utilities.GetPlayerFromSlot(bot.Slot);
        var pawn = ctrl?.PlayerPawn.Value;
        if (pawn?.WeaponServices is null) { cmd.ReplyToCommand("[ai] нет бота/пешки"); return; }
        var sb = new System.Text.StringBuilder($"[ai] inv {id}: ");
        foreach (var h in pawn.WeaponServices.MyWeapons)
            if (h.Value is { } w) sb.Append($"{w.DesignerName.Replace("weapon_", "")}(clip={w.Clip1},resArr={Weapons.ReserveOf(w)},ammo={Weapons.AmmoOf(w, pawn.WeaponServices)}) ");
        cmd.ReplyToCommand(sb.ToString());
        var sp = new SnapPlayer();
        FillInventory(sp, ctrl!, pawn, pawn.WeaponServices.ActiveWeapon.Value);
        cmd.ReplyToCommand($"[ai] -> primary={sp.Primary} secondary={sp.Secondary} nades={string.Join(",", sp.Grenades.Select(kv => kv.Key + ":" + kv.Value))} c4={sp.HasC4} kit={sp.HasKit} reserve={sp.Reserve}");
    }

    /// <summary>Сайт, к которому идёт атака: из плана (A/B); для "split" — тот, к которому ближе большинство нод приказов.</summary>
    private string ObjectiveFor(Plan plan)
    {
        var s = plan.Strat.Site ?? "";
        if (s.StartsWith("A", StringComparison.OrdinalIgnoreCase)) return "a_site";
        if (s.StartsWith("B", StringComparison.OrdinalIgnoreCase)) return "b_site";
        var a = _graph?.Pos("a_site"); var b = _graph?.Pos("b_site");
        if (a is null || b is null) return "b_site";
        var va = 0; var vb = 0;
        foreach (var o in plan.Orders)
        {
            if (_graph!.Pos(o.Node) is not { } p) continue;
            if (Vector3.Distance(p, a.Value) < Vector3.Distance(p, b.Value)) va++; else vb++;
        }
        return va > vb ? "a_site" : "b_site";
    }

    /// <summary>Может ли хоть один живой бот ИИ-команды воспринять точку: на виду (до 3000 ед.) или вплотную (до 500).</summary>
    private bool CanPerceive(Vector3 p)
    {
        if (_runner is null) return false;
        foreach (var b in _runner.Bots.Values)
        {
            var c = Utilities.GetPlayerFromSlot(b.Slot);
            if (c is not { PawnIsAlive: true } || c.PlayerPawn.Value?.AbsOrigin is not { } o) continue;
            var bp = new Vector3(o.X, o.Y, o.Z + 64f);
            var d = Vector3.Distance(bp, p);
            if (d < 500f) return true;
            if (d < 3000f && Perception.Clear(Perception.G(bp), Perception.G(p), null!, ignoreSmoke: true)) return true;
        }
        return false;
    }

    /// <summary>
    /// Страховка от «стоят на респе»: если у живого бота нет приказа (LLM не выдал / дубль отброшен / пустой order на брифинге),
    /// через несколько секунд после старта раунда отправляем его на сайт из плана (T — атака, CT — оборона).
    /// </summary>
    private void DefaultOrders()
    {
        if (_voiceTestOnly) return;
        if (_runner is null || _graph is null || _roundOver) return;
        var rules = Rules();
        if (rules is null || rules.WarmupPeriod || rules.FreezePeriod) return;
        var now = Server.CurrentTime;
        if (now - (float)rules.RoundStartTime < 5f) return;
        var side = Config.AiSide.ToUpperInvariant();
        var siteNode = (_lastSite.StartsWith("A", StringComparison.OrdinalIgnoreCase) ? "a_site" : "b_site");
        if (_graph.Pos(siteNode) is null) return;
        // Не сажаем всех пятерых на одну ноду: раньше это были пять "hold b_site" -> куча в радиусе 200 ед. и все
        // смотрят в одну сторону. Раскидываем по сайту и его соседям (аварийный дефолт, когда LLM не ответил).
        var spread = new List<string> { siteNode };
        spread.AddRange(_graph.Neighbors(siteNode).Where(n => _graph.Pos(n) is not null));
        var spreadIdx = 0;
        foreach (var b in _runner.Bots.Values)
        {
            if (b.Order is not null) continue;
            var ctrl = Utilities.GetPlayerFromSlot(b.Slot);
            if (ctrl is not { IsValid: true, PawnIsAlive: true } || ctrl.PlayerPawn.Value?.AbsOrigin is not { } o) continue;
            var node = spread[spreadIdx % spread.Count];
            spreadIdx++;
            var order = new PlanOrder { To = b.Id, Intent = side == "CT" ? "hold" : "push", Node = node, Note = "по умолчанию (приказа не было)" };
            var ok = _runner.Assign(b, order, new Vector3(o.X, o.Y, o.Z), side, now);
            Logger.LogInformation("  DEFAULT-ORDER {Id} {Intent} -> {Node} route={Ok}", BotName(b.Id), order.Intent, order.Node, ok);
        }
    }

    public override void OnAllPluginsLoaded(bool hotReload)
    {
        try { _bc = BcCap.Get(); }
        catch { _bc = null; }
        if (_bc is null)
        {
            Logger.LogError("botcontroller:api недоступен — плагин BotControllerImpl не загружен (meta list / css_plugins list)");
            return;
        }
        Logger.LogInformation("BotController API v{V} подключён", _bc.ApiVersion);
        Logger.LogInformation(NativeAim.Init() ? "NativeAim: SetViewAngles доступен" : "NativeAim: НЕТ — {E}", NativeAim.Error);
        if (_graph is not null)
        {
            _runner = new BotRunner(_bc, _graph, _nav, Config);
            _reflex = new Reflex(_bc, _graph, _runner, _know, Config, e =>
            {
                _events.Add(e);
                if (e.Type.StartsWith("nade")) Logger.LogInformation("[evt] {T} by={B} node={N}: {X}", e.Type, e.By, e.Node, e.Text);
            });
            _reflex.Calib = NadeModel.Load(Path.Combine(Config.ProjectRoot, "data", "nade_calib.json"));
            _reflex.OnNadeResult = OnNadeResult;
            _reflex.Log = m => Logger.LogInformation("{Msg}", m);
            Logger.LogInformation("nade calib: таблицы={T}", string.Join(", ", _reflex.Calib.Tables.Select(kv => $"{kv.Key}({kv.Value.Count})")));
        }
    }

    public override void Unload(bool hotReload)
    {
        _runner?.ReleaseAll();
        foreach (var br in _bridges.Values) br.Dispose();
    }

    // ---- события раунда --------------------------------------------------

    private int _roundSerial;
    private Plan? _captainPlan;
    private float _nextPlanDelivery;

    [GameEventHandler]
    public HookResult OnRoundStart(EventRoundStart ev, GameEventInfo info)
    {
        _roundSerial++;
        _captainPlan = null;
        _nextPlanDelivery = 0;
        _roundOver = false;
        _boughtRound = false;
        _events.Clear();
        _lastSound.Clear();
        _know.Clear();
        Smokes.Clear();
        _reflex?.ResetAll();
        _runner?.ClearOrders();
        MaybeFollowSide(force: true);
        SyncBots();
        AddTimer(3f, () => ApplyBotIdentity(force: true));       // BotHider привязывает аватар к слоту — после рестарта слоты новые
        if (_nativeBots) return HookResult.Continue;
        return HookResult.Continue;
    }

    private readonly Dictionary<int, (string name, string avatar)> _appliedIdentity = new();

    private void ApplyBotIdentity(bool force = false)
    {
        if (_runner is null) return;
        var names = Config.BotNames ?? Array.Empty<string>();
        foreach (var b in _runner.Bots.Values)
        {
            if (Utilities.GetPlayerFromSlot(b.Slot) is null) continue;
            var idx = b.Id.Length > 1 && int.TryParse(b.Id[1..], out var n) ? n - 1 : 0;
            var want = names.Length > 0 ? names[Math.Clamp(idx, 0, names.Length - 1)] : b.Id;
            var name = want.Replace(' ', '-');
            var avatar = b.Id == "b1" ? Config.AvatarLead : Config.Avatar;
            if (string.IsNullOrWhiteSpace(avatar)) avatar = b.Id == "b1" ? "deepseek_red.png" : "deepseek.png";
            if (!force && _appliedIdentity.TryGetValue(b.Slot, out var cur) && cur.name == name && cur.avatar == avatar)
                continue;
            Server.ExecuteCommand($"bh_setname {b.Slot} {name}");
            Server.ExecuteCommand($"bh_setavatar {b.Slot} {avatar}");
            _appliedIdentity[b.Slot] = (name, avatar);
        }
    }

    [GameEventHandler]
    public HookResult OnPlayerConnectFull(EventPlayerConnectFull ev, GameEventInfo info)
    {
        if (ev.Userid is { IsValid: true, IsBot: false })
            AddTimer(1.5f, () => ApplyBotIdentity(force: true));
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnRoundEnd(EventRoundEnd ev, GameEventInfo info)
    {
        _roundOver = true;
        _events.Add(new SnapEvent { Type = "round_end", Text = ev.Winner is 2 or 3 ? (ev.Winner == AiTeamNum ? "you won" : "you lost") : "round draw" });
        _voice.Clear();                       // всё, что не успело сказаться до конца раунда, не должно звучать после
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnBombDropped(EventBombDropped ev, GameEventInfo info)
    {
        var c = ev.Userid;
        _events.Add(new SnapEvent { Type = "bomb_dropped", By = IdOf(c), Node = _graph?.Nearest(PosOf(c)), Text = "bomb dropped" });
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnBombPlanted(EventBombPlanted ev, GameEventInfo info)
    {
        _events.Add(new SnapEvent { Type = "bomb_planted", By = IdOf(ev.Userid), Text = $"site={ev.Site}" });
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnBombDefused(EventBombDefused ev, GameEventInfo info)
    {
        _events.Add(new SnapEvent { Type = "bomb_defused", By = IdOf(ev.Userid) });
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerDeath(EventPlayerDeath ev, GameEventInfo info)
    {
        var victim = ev.Userid; var killer = ev.Attacker;
        var ourVictim = victim is { IsValid: true } && _runner is not null && _runner.Bots.ContainsKey(victim.Slot);
        var ourKiller = killer is { IsValid: true } && _runner is not null && _runner.Bots.ContainsKey(killer.Slot);
        if (ourVictim)
        {
            _runner!.Bots[victim!.Slot].Deaths++;
            _reflex?.Drop(victim!.Slot);
            _events.Add(new SnapEvent { Type = "death", By = IdOf(victim), Text = $"killed by {(IdOf(killer) ?? killer?.PlayerName ?? "?")} with {ev.Weapon}{(ev.Headshot ? " (hs)" : "")}" });
        }
        else if (victim is { IsValid: true })
        {
            _reflex?.OnEnemyKilled(ourKiller ? killer!.Slot : -1, victim.Slot);
            if (victim.Slot == _duelEnemy && _duelStart > 0)
            {
                var mm = _reflex is not null && ourKiller && _reflex.Minds.TryGetValue(killer!.Slot, out var kmind) ? kmind : null;
                Logger.LogInformation("[duel] ENEMY KILLED by {K} in {T:F2}s weapon={W} hs={Hs} shots_total={S}", IdOf(killer) ?? killer?.PlayerName, Server.CurrentTime - _duelStart, ev.Weapon, ev.Headshot, mm?.Shots);
                _duelStart = 0;
            }
            if (ourKiller)
            {
                _runner!.Bots[killer!.Slot].Kills++;
                _events.Add(new SnapEvent { Type = "kill", By = IdOf(killer), Node = _graph?.Nearest(PosOf(victim)), Text = $"{ev.Weapon}{(ev.Headshot ? " (hs)" : "")}" });
            }
        }
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnFootstep(EventPlayerFootstep ev, GameEventInfo info)
    {
        SoundFrom(ev.Userid, "steps");
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnWeaponFireSound(EventWeaponFire ev, GameEventInfo info)
    {
        // Выстрелы не шлём в brain: боты видели бой по contact/kill; звук только шаги/прыжок/перезарядка.
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnWeaponReloadSound(EventWeaponReload ev, GameEventInfo info)
    {
        SoundFrom(ev.Userid, "reload");
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerJumpSound(EventPlayerJump ev, GameEventInfo info)
    {
        SoundFrom(ev.Userid, "jump");
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnGrenadeBounceSound(EventGrenadeBounce ev, GameEventInfo info)
    {
        return HookResult.Continue;
    }

    /// <summary>Реальный звук из события движка -> событие "sound" тем ботам, кто его слышит. Свои/чужие разделены: шлём только врагов.</summary>
    private void SoundFrom(CCSPlayerController? src, string type, string detail = "")
    {
        if (_runner is null || _graph is null) return;
        if (src is not { IsValid: true, TeamNum: > 1 } || src.PlayerPawn.Value is not { } sp || sp.AbsOrigin is not { } so) return;
        var srcSlot = src.Slot;
        var srcPos = new Vector3(so.X, so.Y, so.Z);
        foreach (var b in _runner.Bots.Values)
        {
            var ctrl = Utilities.GetPlayerFromSlot(b.Slot);
            if (ctrl is not { PawnIsAlive: true, TeamNum: > 1 } || ctrl.TeamNum == src.TeamNum) continue;   // только враги
            if (ctrl.PlayerPawn.Value is not { } bp || bp.AbsOrigin is not { } bo) continue;
            var eye = new Vector3(bo.X, bo.Y, bo.Z + 64f);
            var target = srcPos + new Vector3(0, 0, 40f);
            var dist = Vector3.Distance(eye, target);
            var open = Perception.Clear(Perception.G(eye), Perception.G(target), bp, true);
            var (openRange, wallRange) = SoundRange(type);
            if (dist > (open ? openRange : wallRange)) continue;
            var key = (b.Slot, srcSlot, type);
            if (_lastSound.TryGetValue(key, out var last) && Server.CurrentTime - last < 0.85f) continue;
            _lastSound[key] = Server.CurrentTime;

            var yr = bp.EyeAngles.Y * MathF.PI / 180f;
            var dir = srcPos - new Vector3(bo.X, bo.Y, bo.Z);
            dir.Z = 0;
            if (dir.LengthSquared() > 1f) dir = Vector3.Normalize(dir);
            var f = dir.X * MathF.Cos(yr) + dir.Y * MathF.Sin(yr);
            var r = dir.X * -MathF.Sin(yr) + dir.Y * MathF.Cos(yr);
            var bearing = f > 0.6f ? "front" : f < -0.6f ? "behind" : r > 0 ? "right" : "left";
            var node = _graph.Nearest(srcPos) ?? "";
            var what = string.IsNullOrWhiteSpace(detail) ? type : $"{type} {detail}";
            _events.Add(new SnapEvent { Type = "sound", By = b.Id, Node = node, Text = $"enemy {what} {dist:F0}u {bearing}" });
            _know.ReportHeard(srcSlot, srcPos, b.Id, node, Server.CurrentTime, out _);
        }
    }

    private static (float open, float wall) SoundRange(string type) => type switch
    {
        "gunfire" => (3000f, 1800f),
        "silenced shot" => (1400f, 800f),
        "steps" => (1200f, 700f),
        "reload" => (900f, 550f),
        "jump" => (1000f, 600f),
        "grenade bounce" => (1300f, 800f),
        _ => (1000f, 600f),
    };

    [GameEventHandler]
    public HookResult OnPlayerHurt(EventPlayerHurt ev, GameEventInfo info)
    {
        var victim = ev.Userid;
        if (victim is not { IsValid: true } || _runner is null || !_runner.Bots.TryGetValue(victim.Slot, out var vb)) return HookResult.Continue;
        var att = ev.Attacker;
        string dir = "unknown";
        var vp = victim.PlayerPawn.Value; var ap = att?.PlayerPawn.Value;
        if (vp?.AbsOrigin is { } vo && ap?.AbsOrigin is { } ao)
        {
            var (_, yaw) = AimMath.AnglesTo(new Vector3(vo.X, vo.Y, 0), new Vector3(ao.X, ao.Y, 0));
            var rel = AimMath.Norm(yaw - vp.EyeAngles.Y);
            dir = MathF.Abs(rel) < 45 ? "front" : MathF.Abs(rel) > 135 ? "behind" : rel > 0 ? "left" : "right";
        }
        var friendly = att is { IsValid: true } && att.TeamNum == victim.TeamNum;
        if (!friendly && att is { IsValid: true, TeamNum: > 1 } && att.Slot != victim.Slot
            && vp is not null && ap?.AbsOrigin is { } aoo)
            _reflex?.OnUnderFire(victim.Slot, vp, att.Slot, new Vector3(aoo.X, aoo.Y, aoo.Z), Server.CurrentTime, fromDamage: true);
        _events.Add(new SnapEvent { Type = "damage", By = vb.Id, Count = ev.DmgHealth, Text = $"from {dir}{(friendly ? " (friendly)" : "")}" });
        if (friendly && att!.Slot != victim.Slot && ev.DmgHealth >= 15)       // свой задел своего: повод для ругани и минус в «вайб»
            _events.Add(new SnapEvent { Type = "teamhit", By = IdOf(att), Count = ev.DmgHealth, Text = $"задел {vb.Id}" });
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnBulletNearBot(EventBulletImpact ev, GameEventInfo info)
    {
        var shooter = ev.Userid;
        if (_runner is null || _reflex is null || shooter is not { IsValid: true, TeamNum: > 1 }
            || shooter.TeamNum == AiTeamNum || shooter.PlayerPawn.Value?.AbsOrigin is not { } src) return HookResult.Continue;
        var start = new Vector3(src.X, src.Y, src.Z + 64f);
        var end = new Vector3(ev.X, ev.Y, ev.Z);
        var line = end - start; var len2 = line.LengthSquared();
        if (len2 < 1f) return HookResult.Continue;
        foreach (var bot in _runner.Bots.Values)
        {
            var pawn = Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value;
            if (pawn is null || pawn.Health <= 0 || pawn.AbsOrigin is not { } pos) continue;
            var center = new Vector3(pos.X, pos.Y, pos.Z + 40f);
            var along = Vector3.Dot(center - start, line) / len2;
            if (along < 0 || along > 1) continue;
            if (Vector3.DistanceSquared(center, start + line * along) > 55f * 55f) continue;
            if (_reflex.OnUnderFire(bot.Slot, pawn, shooter.Slot, new Vector3(src.X, src.Y, src.Z), Server.CurrentTime))
                _events.Add(new SnapEvent { Type = "under_fire", By = bot.Id, Node = _graph?.Nearest(center), Text = "shots close, shooter not visible" });
        }
        return HookResult.Continue;
    }

    /// <summary>Слух: выстрел врага рядом с кем-то из наших -> событие "shots" (нода, а не точная позиция; не чаще раза в 3 с на ноду).</summary>
    [GameEventHandler]
    public HookResult OnWeaponFire(EventWeaponFire ev, GameEventInfo info)
    {
        var shooter = ev.Userid;
        if (shooter is not { IsValid: true } || _runner is null || _graph is null || shooter.TeamNum == AiTeamNum || shooter.TeamNum < 2) return HookResult.Continue;
        var sp = shooter.PlayerPawn.Value?.AbsOrigin;
        if (sp is null) return HookResult.Continue;
        var spos = new Vector3(sp.X, sp.Y, sp.Z);
        // слышно физически: в открытую до ~1700 ед., сквозь стены только вплотную (~700); положение размыто (±200 ед.), а не точная нода
        string? heardBy = null; var bestD = float.MaxValue;
        foreach (var b in _runner.Bots.Values)
        {
            var bc = Utilities.GetPlayerFromSlot(b.Slot);
            if (bc is not { PawnIsAlive: true } || bc.PlayerPawn.Value?.AbsOrigin is not { } bo) continue;
            var bpos = new Vector3(bo.X, bo.Y, bo.Z);
            var d = Vector3.Distance(spos, bpos);
            if (d >= bestD) continue;
            var open = d < 1700f && Perception.Clear(Perception.G(bpos + new Vector3(0, 0, 64f)), Perception.G(spos + new Vector3(0, 0, 64f)), null!, ignoreSmoke: true);
            if (open || d < 700f) { heardBy = b.Id; bestD = d; }
        }
        if (heardBy is null) return HookResult.Continue;
        var rnd = Random.Shared;
        var fuzzy = spos + new Vector3((float)(rnd.NextDouble() - 0.5) * 400f, (float)(rnd.NextDouble() - 0.5) * 400f, 0);
        var node = _graph.Nearest(fuzzy) ?? "";
        var now = Server.CurrentTime;
        if (_lastHeard.TryGetValue(node, out var t) && now - t < 3f) return HookResult.Continue;
        _lastHeard[node] = now;
        _events.Add(new SnapEvent { Type = "shots", By = heardBy, Node = node, Text = ev.Weapon });
        return HookResult.Continue;
    }

    private void NadeBoom(CCSPlayerController? thrower, string type, float x, float y, float z)
    {
        var at = new Vector3(x, y, z);
        var now = Server.CurrentTime;
        if (type == "smoke")
        {
            var node = _graph?.Nearest(at) ?? "";
            Smokes.Add(at, now, node);
            if (thrower is { IsValid: true } && thrower.TeamNum == AiTeamNum || CanPerceive(at))        // чужой дым знаем, только если он у нас на виду
                _events.Add(new SnapEvent { Type = "smoke", Node = node, Text = "smoke bloomed" });
        }
        if (thrower is { IsValid: true }) _reflex?.OnNadeDetonate(thrower.Slot, type, at, now);
    }

    [GameEventHandler]
    public HookResult OnSmokeDet(EventSmokegrenadeDetonate ev, GameEventInfo info) { NadeBoom(ev.Userid, "smoke", ev.X, ev.Y, ev.Z); return HookResult.Continue; }

    [GameEventHandler]
    public HookResult OnFlashDet(EventFlashbangDetonate ev, GameEventInfo info) { NadeBoom(ev.Userid, "flash", ev.X, ev.Y, ev.Z); return HookResult.Continue; }

    [GameEventHandler]
    public HookResult OnHeDet(EventHegrenadeDetonate ev, GameEventInfo info) { NadeBoom(ev.Userid, "he", ev.X, ev.Y, ev.Z); return HookResult.Continue; }

    [GameEventHandler]
    public HookResult OnMollyDet(EventMolotovDetonate ev, GameEventInfo info) { NadeBoom(ev.Userid, "molly", ev.X, ev.Y, ev.Z); return HookResult.Continue; }

    private static Vector3 PosOf(CCSPlayerController p) =>
        p.PlayerPawn.Value?.AbsOrigin is { } o ? new Vector3(o.X, o.Y, o.Z) : Vector3.Zero;

    // ---- наши боты -------------------------------------------------------

    private int AiTeamNum => Config.AiSide.Equals("CT", StringComparison.OrdinalIgnoreCase) ? 3 : 2;

    /// <summary>Команда перешла на другую сторону (хафтайм/свап) — плагин идёт за своими ботами, а не за хардкодом T.</summary>
    private void MaybeFollowSide(bool force = false)
    {
        if (Config.LockSide || _runner is null || _runner.Bots.Count == 0) return;
        var now = Server.CurrentTime;
        if (!force && now - _lastSideCheck < 1f) return;
        _lastSideCheck = now;
        var first = _runner.Bots.Values.FirstOrDefault();
        var ctrl = first is null ? null : Utilities.GetPlayerFromSlot(first.Slot);
        if (ctrl is not { IsValid: true, TeamNum: > 1 } || ctrl.TeamNum == AiTeamNum) return;
        var side = ctrl.TeamNum == 2 ? "T" : "CT";
        Logger.LogInformation("[side] bots moved to {Side}; following", side);
        _reflex?.ResetAll();
        _runner.ReleaseAll();
        _know.Clear();
        _events.Clear();
        Config.AiSide = side;
        _lastPlanRound = -1;
        SyncBots();
    }

    private static readonly string[] Roles = { "entry", "awper", "support", "rifler", "lurker" };

    private List<CCSPlayerController> AiControllers() =>
        Utilities.GetPlayers()
            .Where(p => p.IsValid && p.IsBot && p.TeamNum == AiTeamNum)
            .OrderBy(p => p.Slot)
            .Take(5)
            .ToList();

    private void SyncBots()
    {
        if (_runner is null) return;
        if (_voiceTestOnly)
        {
            TryBindVoiceBolvanka();
            var keep = new HashSet<int>();
            if (_voiceBolvankaSlot >= 0) keep.Add(_voiceBolvankaSlot);
            foreach (var gone in _runner.Bots.Keys.Where(s => !keep.Contains(s)).ToList())
                _runner.Release(gone);
            return;
        }
        var list = AiControllers();
        var teamBots = _voiceBolvankaWanted && _voiceBolvankaSlot >= 0
            ? list.Where(p => p.Slot != _voiceBolvankaSlot).ToList()
            : list;
        var names = Config.BotNames ?? Array.Empty<string>();
        for (var i = 0; i < teamBots.Count && i < 5; i++)
        {
            var b = _runner.Ensure(teamBots[i].Slot, $"b{i + 1}", Roles[i]);
            if (!_nativeBots && !_boughtRound) _bc?.SetBuySkip(b.Slot);
            if (i < names.Length && !string.IsNullOrWhiteSpace(names[i])) b.Name = names[i];
        }
        var keepSlots = list.Select(p => p.Slot).ToHashSet();
        if (_voiceBolvankaSlot >= 0) keepSlots.Add(_voiceBolvankaSlot);
        foreach (var gone in _runner.Bots.Keys.Where(s => !keepSlots.Contains(s)).ToList())
        {
            _runner.Release(gone);
            _appliedIdentity.Remove(gone);
        }
        TryBindVoiceBolvanka();
        ApplyBotIdentity();
    }

    private string? IdOf(CCSPlayerController? p)
    {
        if (p is null || !p.IsValid || _runner is null) return null;
        return _runner.Bots.TryGetValue(p.Slot, out var b) ? b.Id : null;
    }

    // ---- снапшот → brain -------------------------------------------------

    private void SendSnapshot()
    {
        if (_voiceTestOnly) return;
        if (!_bridges.Values.Any(b => b.Connected) || _graph is null) return;
        if (_runner is null) return;
        if (Utilities.GetPlayers().Count(p => p.IsValid) == 0) return;

        try
        {
            MaybeFollowSide();
            SyncBots();
            var snap = BuildSnapshot();
            _lastPhase = $"{snap.Phase} r{snap.Round} t={snap.Time:F0} alive={snap.Team.Alive}";
            if (_nativeBots)
            {
                var now = Server.CurrentTime;
                var phaseKey = $"{snap.Phase}:{snap.Round}";
                if (phaseKey == _lastNativeSnapPhase && now - _lastNativeSnapAt < 20f)
                {
                    _events.Clear();
                    return;
                }
                _lastNativeSnapPhase = phaseKey;
                _lastNativeSnapAt = now;
            }
            _snapsSent++;
            foreach (var br in _bridges.Values) br.Send("snapshot", snap);        // каждый бот-процесс получает свой экземпляр снапшота
            // Replay to late/reconnected brains; receivers ignore duplicates.
            if (_captainPlan is not null && !_roundOver && Server.CurrentTime >= _nextPlanDelivery)
            {
                _nextPlanDelivery = Server.CurrentTime + 2f;
                foreach (var br in _bridges.Values) br.Send("captain_plan", new { plan = _captainPlan, snapshot = snap }, false);
            }
            _events.Clear();
        }
        catch (Exception ex) { Logger.LogWarning("snapshot failed: {Msg}", ex.Message); }
    }

    private CCSGameRules? Rules() =>
        Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;

    private Snapshot BuildSnapshot()
    {
        var rules = Rules();
        var side = Config.AiSide.ToUpperInvariant();
        var phase = rules is null ? "live"
            : rules.WarmupPeriod ? "warmup"
            : rules.FreezePeriod ? "freeze"
            : _roundOver ? "over" : "live";

        var c4Pos = Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault(c => !c.BombDefused && !c.HasExploded)?.AbsOrigin;
        var elapsed = phase == "live" && rules is not null ? Math.Max(0, Server.CurrentTime - (float)rules.RoundStartTime) : 0f;
        var roundTotal = rules is { RoundTime: > 0 } ? (float)rules.RoundTime : 115f;

        var snap = new Snapshot
        {
            Tick = Server.TickCount,
            RoundSerial = _roundSerial,
            Round = (rules?.TotalRoundsPlayed ?? 0) + 1,
            Phase = phase,
            Time = elapsed,
            TimeLeft = phase == "live" && c4Pos is null && rules is not null ? MathF.Max(0f, roundTotal - elapsed) : null,
            Side = side == "CT" ? "CT" : "T",
        };

        snap.EnemiesAlive = Utilities.GetPlayers().Count(p => p.IsValid && p.PawnIsAlive && p.TeamNum == (AiTeamNum == 3 ? 2 : 3));
        snap.MaxRounds = MaxRounds();
        snap.RoundsLeft = snap.MaxRounds > 0 ? Math.Max(0, snap.MaxRounds - (rules?.TotalRoundsPlayed ?? 0)) : 0;

        foreach (var team in Utilities.FindAllEntitiesByDesignerName<CCSTeam>("cs_team_manager"))
        {
            if (team.TeamNum == 2) snap.Score.T = team.Score;
            if (team.TeamNum == 3) snap.Score.Ct = team.Score;
        }

        // Standard regulation only; do not guess overtime / custom mode results.
        try
        {
            var halves = ConVar.Find("mp_halftime")?.GetPrimitiveValue<bool>() == true;
            var winLimit = ConVar.Find("mp_winlimit")?.GetPrimitiveValue<int>() ?? 0;
            if (halves && snap.MaxRounds > 0 && snap.MaxRounds % 2 == 0 && snap.Round <= snap.MaxRounds && winLimit == 0)
            {
                var half = snap.MaxRounds / 2;
                snap.LastRoundFirstHalf = snap.Round == half;
                var enemy = side == "CT" ? snap.Score.T : snap.Score.Ct;
                snap.LossEndsMatch = enemy >= half;
            }
        }
        catch { /* custom or unknown rules: leave facts unknown */ }

        var carrierId = (string?)null;
        var idx = 0;
        foreach (var p in AiControllers())
        {
            idx++;
            var pawn = p.PlayerPawn.Value;
            NameBot(p, idx);
            _runner!.Bots.TryGetValue(p.Slot, out var st);
            var sp = new SnapPlayer
            {
                Id = $"b{idx}",
                Role = Roles[Math.Min(idx - 1, Roles.Length - 1)],
                Alive = p.PawnIsAlive,
                Money = p.InGameMoneyServices?.Account ?? 0,
                Status = p.PawnIsAlive ? st?.Status ?? "idle" : "dead",
                Task = st?.Task,
                Kills = st?.Kills ?? 0,
                Deaths = st?.Deaths ?? 0,
            };
            if (pawn is not null && p.PawnIsAlive)
            {
                var o = pawn.AbsOrigin!;
                sp.Hp = pawn.Health;
                sp.Armor = pawn.ArmorValue;
                sp.Helmet = pawn.ItemServices is { } its && new CCSPlayer_ItemServices(its.Handle).HasHelmet;
                var wep = pawn.WeaponServices?.ActiveWeapon.Value;
                sp.Weapon = (wep?.DesignerName ?? "").Replace("weapon_", "");
                sp.Ammo = wep?.Clip1 ?? 0;
                FillInventory(sp, p, pawn, wep);
                if (c4Pos is { } cp) sp.BombDist = (int)Vector3.Distance(new Vector3(o.X, o.Y, o.Z), new Vector3(cp.X, cp.Y, cp.Z));
                sp.Pos = new[] { o.X, o.Y, o.Z };
                if (_reflex is not null && _reflex.Minds.TryGetValue(p.Slot, out var mind))
                {
                    sp.Engaged = mind.Engaged;
                    sp.Facing = mind.View.Facing;
                    sp.Nades = (pawn.WeaponServices is { } wsv ? wsv.MyWeapons.Select(h => h.Value?.DesignerName?.Replace("weapon_", "") ?? "") : Enumerable.Empty<string>())
                        .Where(NadeInfo.IsGrenade).Select(NadeInfo.TypeFromDesigner).ToList();
                    sp.NadeQueue = (_runner!.Bots.TryGetValue(p.Slot, out var nb) ? nb.Nades : new Queue<NadeJob>())
                        .Select(j => $"{j.Cmd.Type}->{j.Cmd.Target ?? (j.Cmd.Tx is { } tx ? $"({tx:F0},{j.Cmd.Ty:F0})" : $"{j.Cmd.Yaw:F0}/{j.Cmd.Pitch:F0}")}").ToList();
                    sp.Sees = mind.View.Visible.Select(e => new SnapSeen { Kind = "enemy", Node = e.Node, Dist = (int)e.Dist, Weapon = e.Weapon }).ToList();
                }
                sp.Node = _graph!.Nearest(new Vector3(o.X, o.Y, o.Z)) ?? "";
                if (pawn.WeaponServices!.MyWeapons.Any(w => w.Value?.DesignerName == "weapon_c4")) carrierId = sp.Id;
            }
            snap.Team.Players.Add(sp);
            snap.Team.Money += sp.Money;
            if (sp.Alive) snap.Team.Alive++;
        }

        snap.Bomb.Carrier = carrierId;
        snap.Bomb.State = rules?.BombPlanted == true ? "planted" : carrierId is not null ? "carried" : "none";
        var planted = Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault();
        if (planted?.AbsOrigin is { } po)
        {
            var bp = new Vector3(po.X, po.Y, po.Z);
            snap.Bomb.State = planted.BombDefused ? "defused" : planted.HasExploded ? "exploded" : "planted";
            snap.Bomb.Node = _graph!.Nearest(bp);
            snap.Bomb.Site = planted.BombSite == 0 ? "A" : "B";
            snap.Bomb.Timer = MathF.Max(0f, planted.C4Blow - Server.CurrentTime);
        }
        else if (carrierId is null && snap.Bomb.State == "none")
        {
            // упавшая бомба: C4 лежит на земле без владельца
            var loose = Utilities.FindAllEntitiesByDesignerName<CBasePlayerWeapon>("weapon_c4").FirstOrDefault(w => !w.OwnerEntity.IsValid);
            if (loose?.AbsOrigin is { } lo)
            {
                snap.Bomb.State = "dropped";
                snap.Bomb.Node = _graph!.Nearest(new Vector3(lo.X, lo.Y, lo.Z));
            }
        }
        snap.Knowledge.Contacts = _know.ToSnapshot(Server.CurrentTime);
        snap.Smokes = Smokes.Active(Server.CurrentTime).Where(v => CanPerceive(v.Pos)).Select(v => new SnapSmoke { Node = v.Node, Age = MathF.Round(Server.CurrentTime - (v.Until - Smokes.Duration), 1) }).ToList();
        snap.Events = _events.ToList();
        return snap;
    }

    // ---- план от brain → боты --------------------------------------------

    private void ApplyPlan(Plan plan, string meta)
    {
        if (_runner is null || _bc is null || _graph is null) return;
        if (_roundOver && !meta.Contains("round_end")) return;
        if (plan.RoundSerial != _roundSerial) return; // reject late answers from previous rounds
        var gameRules = Rules();
        if (plan.Update && !_boughtRound && gameRules is not { WarmupPeriod: false, FreezePeriod: false }) return;
        // Late captain plans are accepted during the same live round; never apply them during warmup or after round end.
        if (!plan.Update && gameRules is not { WarmupPeriod: false }) return;
        var speakerCheck = string.IsNullOrEmpty(plan.Speaker) ? "b1" : plan.Speaker;
        if (_runner.Bots.Values.FirstOrDefault(x => x.Id == speakerCheck) is { } spk
            && Utilities.GetPlayerFromSlot(spk.Slot) is { } spkc && !spkc.PawnIsAlive) return;   // мёртвый не приказывает и не говорит
        if (!plan.Update)
        {
            _lastPlanRound = plan.Round;
            _lastBuy = plan.Buy;
        }
        Logger.LogInformation("{Kind} r{R} buy={Buy} strat='{S}' orders={N} meta={Meta}",
            plan.Update ? "LIVE-UPDATE" : "PLAN", plan.Round, plan.Buy, plan.Strat.Name, plan.Orders.Count, meta);
        _lastPlanSay = plan.Say;
        var speakerId = string.IsNullOrEmpty(plan.Speaker) ? "b1" : plan.Speaker;
        // строку [DECIDE] печатаем ПОСЛЕ раздачи приказов: там видно, куда приказ реально переназначен
        // (LLM может сказать hold mid_doors, а плагин отправит бота на ближайшую холд-ноду).

        SyncBots();
        var now = Server.CurrentTime;
        var side = Config.AiSide.ToUpperInvariant();
        var byId = _runner.Bots.Values.ToDictionary(b => b.Id);

        // LLM часто путает, у кого бомба: приказ plant переадресуем настоящему носителю, остальным — hold на той же ноде
        var orders = plan.Orders.ToList();
        foreach (var po in orders.Where(o => o.Intent == "plant").ToList())
        {
            var carrier = byId.Values.FirstOrDefault(x => Utilities.GetPlayerFromSlot(x.Slot) is { PawnIsAlive: true } c && HasC4(c));
            if (carrier is null) { po.Intent = "hold"; continue; }                       // бомбы нет у живых — сажать некому
            if (carrier.Id == po.To) continue;
            po.Intent = "hold";
            if (!orders.Any(o => o.To == carrier.Id && o.Intent == "plant"))
                orders.Add(new PlanOrder { To = carrier.Id, Intent = "plant", Node = po.Node, Watch = po.Watch, Note = "закладка (ты несёшь бомбу)" });
        }

        if (!plan.Update)
        {
            if (!string.IsNullOrEmpty(plan.Strat.Site)) _lastSite = plan.Strat.Site;
            _runner.Objective = ObjectiveFor(plan);
        }
        var swAssign = System.Diagnostics.Stopwatch.StartNew();
        foreach (var order in orders)
        {
            if (!byId.TryGetValue(order.To, out var bot)) continue;
            if (bot.EvadeUntil > now) continue;                       // убегает от бомбы — не возвращаем к ней
            var ctrl = Utilities.GetPlayerFromSlot(bot.Slot);
            var pos = ctrl?.PlayerPawn.Value?.AbsOrigin;
            if (pos is null) continue;
            var ok = _runner.Assign(bot, order, new Vector3(pos.X, pos.Y, pos.Z), side, now);
            var resolved = string.IsNullOrEmpty(bot.TargetNode) || bot.TargetNode == order.Node ? "" : $" resolved={bot.TargetNode}";
            var wpInfo = (bot.Waypoints.Count > 0 ? $" wp={bot.Waypoints.Count} first=({bot.Waypoints[0].X:F0},{bot.Waypoints[0].Y:F0})" : "") + (bot.ViaUsed ? " via=1" : " via=0");
            if (bot.AltRoute) wpInfo += " alt=1";
            if (bot.RampHit) wpInfo += " ramp_fix=1";
            // для спорных нод печатаем срез маршрута: видно, идёт он на восток к A или лезет наверх у спавна
            if (order.Node is "short" or "a_short" && bot.Waypoints.Count > 2)
                wpInfo += " path=" + string.Join(" ", bot.Waypoints.Where((_, i) => i % 4 == 0).Select(w => $"({w.X:F0},{w.Y:F0})"));
            if (bot.Waypoints.Count > 0 && bot.TargetPos is { } tp0 && Vector3.Distance(bot.Waypoints[^1], tp0) > 120f)
                wpInfo += " STALE";       // маршрут не пересобран (приказ повторили) — точки могут быть от прошлого приказа
            Logger.LogInformation("  {Id} {Intent} -> {Node}{Res} route={Ok} status={St} post={Post} look={Look}{Wp}", BotName(bot.Id), order.Intent, order.Node, resolved, ok, bot.Status,
                bot.PostPos is { } pp ? $"({pp.X:F0},{pp.Y:F0})" : "-", bot.Look.Count, wpInfo);
        }
        Logger.LogInformation("  раздача приказов: {N} шт за {Ms} ms", orders.Count, swAssign.ElapsedMilliseconds);

        var ordersTxt = string.Join(", ", orders.Select(o =>
        {
            var to = byId.TryGetValue(o.To, out var bb) && !string.IsNullOrEmpty(bb.TargetNode) && bb.TargetNode != o.Node
                ? $" (цель перенесена на {bb.TargetNode})" : "";
            var watch = o.Intent is "hold" or "hold_bomb" or "save"
                ? $" [watch:{(o.Watch.Count > 0 ? o.Watch[0] : "-")}]" : "";
            return $"{o.Intent}:{o.Node}{to}{watch}";
        }));
        ConLog($"[DECIDE][{(plan.Update ? "live" : "plan")}] {BotName(speakerId)}: {ordersTxt}" +
               (string.IsNullOrWhiteSpace(plan.Say) ? "" : $" | {plan.Say}"));

        foreach (var nc in plan.Nades)
        {
            if (!byId.TryGetValue(nc.To, out var nb) || _reflex is null) continue;
            if (!string.IsNullOrEmpty(nc.Target) && !_graph.Has(nc.Target)) nc.Target = _graph.Ids.FirstOrDefault(i => i == nc.Target) ?? null;
            _reflex.EnqueueNade(nb, nc, now);
            Logger.LogInformation("  {Id} NADE {T} -> {Tgt} from={F} power={P}{J}{R}", BotName(nb.Id), nc.Type, nc.Target, nc.From, nc.Power, nc.Jump ? " jump" : "", nc.Run ? " run" : "");
        }
        if (!plan.Update)
        {
            if (!BuyWindowOpen()) { Logger.LogWarning("captain plan arrived after buy window"); }
            else ApplyBuy(plan.Buy);
            // Even if the purchase window expired, deliver the captain's plan to the team.
            if (!BuyWindowOpen()) _boughtRound = true;
            _captainPlan = plan;
            var snap = BuildSnapshot();
            foreach (var br in _bridges.Values) br.Send("captain_plan", new { plan, snapshot = snap }, false);
        }
        else if (plan.BuyItems.Count > 0 && !string.IsNullOrEmpty(plan.Speaker)
                 && byId.TryGetValue(plan.Speaker, out var buyer) && Utilities.GetPlayerFromSlot(buyer.Slot) is { PawnIsAlive: true } bctrl)
        {
            if (BuyWindowOpen()) BuyBot(bctrl, buyer, "list", AiTeamNum == 3, plan.BuyItems);
            else ConLog($"[AI] {BotName(plan.Speaker)}: buy window closed before decision");
        }
        if (!string.IsNullOrWhiteSpace(plan.Say)) RelayRadio(string.IsNullOrEmpty(plan.Speaker) ? "b1" : plan.Speaker, string.IsNullOrEmpty(plan.To) ? "all" : plan.To, plan.Say, plan.Ask);
        if (Config.SayPlanInChat && !string.IsNullOrWhiteSpace(plan.Say))
            Server.PrintToChatAll(string.IsNullOrEmpty(plan.Speaker)
                ? $" \x04[IGL]\x01 {plan.Say}"
                : $" \x04[{BotName(plan.Speaker)}{(plan.To == "all" ? "" : "→" + BotName(plan.To))}]\x01 {plan.Say}");
    }

    /// <summary>Плагин — хаб рации: реплика одного бота-процесса уходит всем остальным процессам команды (сам говоривший её уже знает).</summary>
    private void RelayRadio(string from, string to, string text, PlanAsk? ask = null)
    {
        var speaker = _runner?.Bots.Values.FirstOrDefault(x => x.Id == from);
        if (speaker is not null && Utilities.GetPlayerFromSlot(speaker.Slot) is { } sc && !sc.PawnIsAlive) return;   // мёртвые не говорят
        ConLog($"[RADIO] {BotName(from)}{(to == "all" ? "" : " -> " + BotName(to))}: {text}");
        var msg = new { from, to, text, ask = ask is null ? null : new { to = ask.To, what = ask.What, where = ask.Where } };
        foreach (var (id, br) in _bridges)
            if (id != from && br.Connected) br.Send("radio", msg, false);
    }

    /// <summary>Строка в консоль CS2 (тильда): в серверную и всем людям на сервере.</summary>
    private void ConLog(string text)
    {
        if (!Config.LogToConsole) return;
        try { Server.PrintToConsole(text); } catch { /* сервер ещё не готов */ }
        try
        {
            foreach (var p in Utilities.GetPlayers())
                if (p is { IsValid: true, IsBot: false, IsHLTV: false })
                    p.PrintToConsole(text);
        }
        catch { /* ignore */ }
    }

    private string BotName(string id)
    {
        var b = _runner?.Bots.Values.FirstOrDefault(x => x.Id == id);
        if (b is not null && !string.IsNullOrWhiteSpace(b.Name)) return b.Name;
        if (b is not null && Utilities.GetPlayerFromSlot(b.Slot) is { PlayerName: { Length: > 0 } name })
            return name;
        var names = Config.BotNames;
        if (names is { Length: > 0 } && id.Length > 1 && int.TryParse(id[1..], out var n) && n >= 1 && n <= names.Length)
            return names[n - 1];
        return id;
    }

    private void ApplyBuy(string buy)
    {
        if (_bc is null || _runner is null) return;
        _boughtRound = true;
        var ct = AiTeamNum == 3;
        foreach (var b in _runner.Bots.Values)
        {
            _bc.SetBuySkip(b.Slot);                         // нативный закуп не используем — покупаем сами (учёт денег, уже имеющегося)
            var ctrl = Utilities.GetPlayerFromSlot(b.Slot);
            if (ctrl is null || !ctrl.IsValid || !ctrl.PawnIsAlive) continue;
            try { BuyBot(ctrl, b, buy, ct); }
            catch (Exception ex) { Logger.LogWarning("закуп {Id}: {Msg}", BotName(b.Id), ex.Message); }
        }
    }

    private bool _boughtRound;

    private static bool HasC4(CCSPlayerController c) =>
        c.PlayerPawn.Value?.WeaponServices?.MyWeapons.Any(h => h.Value?.DesignerName == "weapon_c4") == true;

    // цены CS2
    private static readonly Dictionary<string, int> Prices = new()
    {
        ["ak47"] = 2700, ["m4a1_silencer"] = 2900, ["m4a1"] = 3100, ["awp"] = 4750, ["galilar"] = 1800, ["famas"] = 2050,
        ["mac10"] = 1050, ["mp9"] = 1250, ["p250"] = 300, ["deagle"] = 700, ["tec9"] = 500, ["fiveseven"] = 500,
        ["vest"] = 650, ["vesthelm"] = 1000, ["defuser"] = 400,
        ["flashbang"] = 200, ["smokegrenade"] = 300, ["hegrenade"] = 300, ["molotov"] = 400, ["incgrenade"] = 600,
    };

    /// <summary>Закуп бота по режиму раунда и деньгам: приоритеты, замена оружия на дешевле при нехватке, без дублей уже имеющегося.</summary>
    private bool BuyWindowOpen()
    {
        var rules = Rules();
        return rules is not null && !rules.WarmupPeriod && (rules.FreezePeriod || Server.CurrentTime - (float)rules.RoundStartTime < 25f);
    }

    private static readonly Dictionary<string, string> BuyAlias = new()
    {
        ["smoke"] = "smokegrenade", ["flash"] = "flashbang", ["he"] = "hegrenade", ["nade"] = "hegrenade", ["decoy"] = "decoy",
        ["vest"] = "vest", ["kevlar"] = "vest", ["armor"] = "vesthelm", ["helmet"] = "vesthelm", ["vesthelm"] = "vesthelm",
        ["kit"] = "defuser", ["defuse"] = "defuser", ["defuser"] = "defuser", ["m4"] = "m4a1_silencer", ["m4a4"] = "m4a1", ["usp"] = "",
    };

    private void BuyBot(CCSPlayerController ctrl, BotState b, string mode, bool ct, IReadOnlyList<string>? items = null)
    {
        var money = ctrl.InGameMoneyServices?.Account ?? 0;
        var pawn = ctrl.PlayerPawn.Value;
        if (pawn is null) return;
        var owned = new List<string>();
        if (pawn.WeaponServices is { } ws)
            foreach (var h in ws.MyWeapons)
                if (h.Value is { } w)
                {
                    var wn = w.DesignerName.Replace("weapon_", "");
                    for (var k = 0; k < (NadeInfo.IsGrenade(wn) ? Weapons.StackCount(w, pawn.WeaponServices) : 1); k++) owned.Add(wn);     // стопка из двух флешек = 2, а не 1
                }
        var hasPrimary = owned.Any(n => Weapons.CombatRank(n) >= 45 && Weapons.Classify(n) != WClass.Pistol);
        var hasHelmet = pawn.ItemServices is { } its && new CCSPlayer_ItemServices(its.Handle).HasHelmet;
        var armored = pawn.ArmorValue >= 50;
        var spent = new List<string>();
        var start = money;

        bool Pay(string item, string give)
        {
            if (!Prices.TryGetValue(item, out var cost) || cost > money) return false;
            ctrl.GiveNamedItem(give);
            money -= cost; spent.Add(item);
            return true;
        }
        string WeaponName(string x) => "weapon_" + x;
        int Count(string n) => owned.Count(o => o == n) + spent.Count(s => s == n);

        void Primary(params string[] chain)
        {
            if (hasPrimary) return;
            foreach (var w in chain) if (Pay(w, WeaponName(w))) { hasPrimary = true; return; }
        }
        void Armor(bool helmet)
        {
            if (armored && (hasHelmet || !helmet)) return;
            if (helmet && Prices["vesthelm"] <= money) { Pay("vesthelm", "item_assaultsuit"); armored = hasHelmet = true; }
            else if (!armored && Pay("vest", "item_kevlar")) armored = true;
        }
        void Defuser() { if (ct && !ctrl.PawnHasDefuser) Pay("defuser", "item_defuser"); }
        int Grenades() => owned.Count(NadeInfo.IsGrenade) + spent.Count(NadeInfo.IsGrenade);
        void Util(string n, int want, string? alt = null)
        {
            want = Math.Min(want, n == "flashbang" ? 2 : 1);                      // лимиты CS2: флешек 2, остальных по 1, всего 4
            while (Count(n) + (alt is null ? 0 : Count(alt)) < want && Grenades() < 4 && Pay(n, WeaponName(n))) { }
        }

        var awper = b.Role == "awper";
        if (items is not null)
        {
            // закуп, который выбрал сам агент: покупаем по порядку, пока хватает денег и лимитов; уже имеющееся не дублируем
            foreach (var raw in items)
            {
                var it = raw.ToLowerInvariant().Replace("weapon_", "").Replace("item_", "").Trim();
                it = BuyAlias.TryGetValue(it, out var al) ? al : it;
                if (it is "molly" or "molotov" or "incgrenade" or "inc" or "fire") it = ct ? "incgrenade" : "molotov";
                if (string.IsNullOrEmpty(it)) continue;
                if (it == "vesthelm") Armor(true);
                else if (it == "vest") Armor(false);
                else if (it == "defuser") Defuser();
                else if (NadeInfo.IsGrenade(it)) Util(it, Count(it) + 1);
                else if (Prices.ContainsKey(it))
                {
                    var cls = Weapons.Classify(it);
                    if (cls == WClass.Pistol) { if (!owned.Contains(it)) Pay(it, WeaponName(it)); }
                    else Primary(it);
                }
            }
            mode = "list:" + string.Join(",", items);
        }
        else switch (mode)
        {
            case "full":
                Primary(awper ? new[] { "awp", ct ? "m4a1_silencer" : "ak47", ct ? "famas" : "galilar", ct ? "mp9" : "mac10" }
                              : new[] { ct ? "m4a1_silencer" : "ak47", ct ? "famas" : "galilar", ct ? "mp9" : "mac10" });
                Armor(true); Defuser();
                Util("smokegrenade", 1); Util("flashbang", 2);
                if (b.Slot % 2 == 0) { Util(ct ? "incgrenade" : "molotov", 1); Util("hegrenade", 1); }
                else { Util("hegrenade", 1); Util(ct ? "incgrenade" : "molotov", 1); }
                break;
            case "semi":
            case "force":
                Primary(ct ? new[] { "famas", "mp9" } : new[] { "galilar", "mac10" });
                Armor(false); Defuser();
                Util("flashbang", 1); Util("smokegrenade", 1);
                break;
            case "eco":
                Armor(false); Defuser(); Util("flashbang", 1);
                break;
            case "pistol":
                // пистолетный раунд (800): броня или гранаты + дефузер у CT
                if (ct) { Defuser(); Armor(false); } else Armor(false);
                Util("flashbang", 1); Util("smokegrenade", 1); Util("hegrenade", 1);
                break;
            default: break;   // save
        }
        if (spent.Count > 0)
        {
            ctrl.InGameMoneyServices!.Account = money;
            Utilities.SetStateChanged(ctrl, "CCSPlayerController_InGameMoneyServices", "m_iAccount");
        }
        Logger.LogInformation("BUY {Id} {Mode}: ${Start}->${Left} [{Items}]", BotName(b.Id), mode, start, money, string.Join(",", spent));
    }

    // ---- 64 Гц: рефлекс --------------------------------------------------

    private void OnTick()
    {
        PumpVoice();
        if (_voiceTestOnly || _nativeBots) return;
        if (_runner is null || _reflex is null || _runner.Bots.Count == 0) return;
        var now = Server.CurrentTime;
        var dt = _lastTickTime <= 0f ? 1f / 64f : Math.Clamp(now - _lastTickTime, 1f / 256f, 0.05f);
        _lastTickTime = now;
        foreach (var b in _runner.Bots.Values)
        {
            var ctrl = Utilities.GetPlayerFromSlot(b.Slot);
            var pawn = ctrl?.PlayerPawn.Value;
            if (ctrl is null || pawn is null || !ctrl.PawnIsAlive || pawn.AbsOrigin is null)
            {
                if (b.Status != "dead") { _runner.StopMove(b); b.Status = "dead"; _reflex.Drop(b.Slot); }
                continue;
            }
            try { _reflex.Tick(b, pawn, AiTeamNum, now, dt); }
            catch (Exception ex)
            {
                // сбой одного бота не должен останавливать остальных (раньше исключение обрывало весь цикл -> часть ботов стояла на месте)
                if (now - _lastTickErr > 2f) { _lastTickErr = now; Logger.LogError("Tick {Id}: {Ex}", BotName(b.Id), ex.ToString()); }
            }
        }
    }

    /// <summary>Ники ИИ-ботов: DS Chan, DS Li ... (меняется только если ещё не такое имя).</summary>
    private void NameBot(CCSPlayerController p, int idx)
    {
        // аватарка: SteamID бота -> csgo/avatars/<SteamID64>.png (sv_reliableavatardata 1; файлы делает tools/make_avatars.py)
        if (_steamOverride.TryGetValue($"b{idx}", out var ov))
        {
            if (p.SteamID != ov) { p.SteamID = ov; Utilities.SetStateChanged(p, "CBasePlayerController", "m_steamID"); }
        }
        else if (Config.BotSteamBase > 0)
        {
            var sid = Config.BotSteamBase + (ulong)idx;
            if (p.SteamID != sid) { p.SteamID = sid; Utilities.SetStateChanged(p, "CBasePlayerController", "m_steamID"); }
        }
        var names = Config.BotNames;
        if (names is null || names.Length == 0) return;
        var want = names[Math.Min(idx - 1, names.Length - 1)]?.Replace(' ', '-');
        if (string.IsNullOrWhiteSpace(want) || p.PlayerName == want) return;
        p.PlayerName = want;
        Utilities.SetStateChanged(p, "CBasePlayerController", "m_iszPlayerName");
    }

    private readonly Dictionary<string, ulong> _steamOverride = new();

    /// <summary>Тест аватарок: css_aisteam &lt;b1..b5|all&gt; &lt;SteamID64|0&gt; — выставить боту SteamID (клиент берёт аватар из Steam по нему).</summary>
    [ConsoleCommand("css_aisteam", "css_aisteam <b1|all> <SteamID64|0>")]
    public void CmdSteam(CCSPlayerController? player, CommandInfo cmd)
    {
        if (cmd.ArgCount < 3 || !ulong.TryParse(cmd.GetArg(2), out var id)) { cmd.ReplyToCommand("usage: css_aisteam <b1|all> <SteamID64|0>"); return; }
        var who = cmd.GetArg(1);
        foreach (var k in who == "all" ? new[] { "b1", "b2", "b3", "b4", "b5" } : new[] { who })
        {
            if (id == 0) _steamOverride.Remove(k); else _steamOverride[k] = id;
        }
        cmd.ReplyToCommand($"[ai] steam override: {string.Join(",", _steamOverride.Select(kv => kv.Key + "=" + kv.Value))}");
    }

    [ConsoleCommand("css_aichat", "Дублировать рацию в чат: css_aichat 1|0")]
    public void CmdChat(CCSPlayerController? player, CommandInfo cmd)
    {
        if (cmd.ArgCount > 1) Config.SayPlanInChat = cmd.GetArg(1) is "1" or "on" or "true";
        cmd.ReplyToCommand($"[ai] chat={(Config.SayPlanInChat ? "on" : "off")}");
    }

    [ConsoleCommand("css_ailog", "Ошибки LLM и рация в консоль CS2: css_ailog 1|0")]
    public void CmdAiLog(CCSPlayerController? player, CommandInfo cmd)
    {
        if (cmd.ArgCount > 1) Config.LogToConsole = cmd.GetArg(1) is "1" or "on" or "true";
        cmd.ReplyToCommand($"[ai] console log={(Config.LogToConsole ? "on" : "off")}");
    }

    private bool _nativeBots;
    private string _lastNativeSnapPhase = "";
    private float _lastNativeSnapAt = -100f;

#if !CT_BUILD
    private static bool IsAdmin(CCSPlayerController? player) =>
        player is null || !player.IsBot;

    [ConsoleCommand("css_cmd", "Выполнить команду на сервере: css_cmd <команда>")]
    public void CmdServerExec(CCSPlayerController? player, CommandInfo cmd)
    {
        if (!IsAdmin(player)) { cmd.ReplyToCommand("[ai] нет прав (@css/root)"); return; }
        if (cmd.ArgCount < 2) { cmd.ReplyToCommand("usage: css_cmd <command>"); return; }
        var line = cmd.ArgString.Trim().Trim('"');
        Server.ExecuteCommand(line);
        cmd.ReplyToCommand($"[ai] exec: {line}");
    }

    [ConsoleCommand("css_fast", "Быстрые раунды для теста: css_fast 1|0")]
    public void CmdFastRounds(CCSPlayerController? player, CommandInfo cmd)
    {
        if (!IsAdmin(player)) { cmd.ReplyToCommand("[ai] нет прав (@css/root)"); return; }
        var on = cmd.ArgCount < 2 || cmd.GetArg(1) is "1" or "on" or "true";
        if (on)
            Server.ExecuteCommand("mp_freezetime 0; mp_buytime 0; mp_roundtime 0.25; mp_round_restart_delay 1; mp_halftime_duration 1; sv_cheats 1");
        else
            Server.ExecuteCommand("mp_freezetime 20; mp_buytime 20; mp_roundtime 1.92; mp_round_restart_delay 7; mp_halftime_duration 15; sv_cheats 0");
        cmd.ReplyToCommand($"[ai] fast rounds: {(on ? "ON" : "OFF")}");
    }
#endif

    [ConsoleCommand("css_aibots", "Боты на сервер: css_aibots 1 — AI, css_aibots 2 — нативные + авы/ники/войс, css_aibots 0 — кикнуть")]
    [CommandHelper(minArgs: 1, usage: "css_aibots 1|2|0")]
    public void CmdAiBots(CCSPlayerController? player, CommandInfo cmd) => ReplyAiBots(cmd, cmd.ArgCount > 1 ? cmd.GetArg(1) : "");

    private void ReplyAiBots(CommandInfo cmd, string arg)
    {
        if (arg is "1" or "on" or "true")
        {
            _nativeBots = false;
            if (_runner is not null) { _runner.NativeOnly = false; _runner.ReleaseAll(); }
            SpawnMatchBots();
            cmd.ReplyToCommand($"[ai] aibots ON (quota {Config.BotQuota}), раунд запущен");
            return;
        }
        if (arg is "2" or "native")
        {
            _nativeBots = true;
            _lastNativeSnapPhase = "";
            _lastNativeSnapAt = -100f;
            if (_runner is not null) { _runner.NativeOnly = true; _runner.ReleaseAll(); }
            SpawnMatchBots();
            cmd.ReplyToCommand($"[ai] aibots NATIVE (quota {Config.BotQuota}), нативный AI + авы/ники/войс");
            return;
        }
        if (arg is "0" or "off" or "false")
        {
            _nativeBots = false;
            if (_runner is not null) _runner.NativeOnly = false;
            KickMatchBots();
            cmd.ReplyToCommand("[ai] aibots OFF");
            return;
        }
        cmd.ReplyToCommand("[ai] usage: aibots 1|2|0");
    }

    private void SpawnMatchBots()
    {
        _voiceTestOnly = false;
        _voiceBolvankaWanted = false;
        _voiceBolvankaSlot = -1;
        _appliedIdentity.Clear();
        var q = Math.Max(2, Config.BotQuota);
        Server.ExecuteCommand("bot_kick");
        Server.ExecuteCommand("bot_quota_mode normal");
        Server.ExecuteCommand($"bot_quota {q}");
        Server.ExecuteCommand("mp_warmup_end");
        Server.ExecuteCommand("mp_restartgame 1");
        Logger.LogInformation("[ai] aibots 1 -> quota {Q}", q);
        ConLog($"[AI] aibots 1 — боты на сервере (quota {q})");
    }

    private void KickMatchBots()
    {
        _appliedIdentity.Clear();
        Server.ExecuteCommand("bot_kick");
        Server.ExecuteCommand("bot_quota 0");
        Logger.LogInformation("[ai] aibots 0 -> kick");
        ConLog("[AI] aibots 0 — боты убраны");
    }

    private static bool TryParseAiBots(string line, out string arg)
    {
        arg = "";
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        if (!parts[0].Equals("css_aibots", StringComparison.OrdinalIgnoreCase)
            && !parts[0].Equals("aibots", StringComparison.OrdinalIgnoreCase)) return false;
        arg = parts[1];
        return true;
    }

    private void PumpVoice()
    {
        if (_bc is null || _runner is null || _voice.Pending == 0) return;
        var humans = Utilities.GetPlayers().Where(p => p.IsValid && !p.IsBot && !p.IsHLTV && p.Connected == PlayerConnectedState.Connected)
            .Where(p => ListensTo(p.Slot)).Select(p => p.Slot).ToList();      // фильтр спектатора: чьи голоса слышать
        _voice.Pump(Server.CurrentTime, _bc, id =>
        {
            var b = _runner.Bots.Values.FirstOrDefault(x => x.Id == id);
            if (b is null) return null;
            var c = Utilities.GetPlayerFromSlot(b.Slot);
            if (c is not { IsValid: true }) return null;
            if (!string.Equals(b.Id, VoiceBolvankaId, StringComparison.OrdinalIgnoreCase) && !c.PawnIsAlive) return null;
            return (b.Slot, c.SteamID);
        }, humans);
    }

    private readonly Dictionary<int, string> _listen = new();      // слот человека -> что слушает: all | <метка команды> | off

    private bool ListensTo(int slot)
    {
        if (!_listen.TryGetValue(slot, out var pref) || pref == "all") return true;
        return pref != "off" && string.Equals(pref, Config.VoiceTag, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Кого слушать в войс-чате: css_voice 1 | 2 | all | off (1 — команда T, 2 — команда CT; не зависит от провайдера LLM). Работает из клиентской консоли игрока
    /// (можно повесить на клавиши: bind F5 "css_voice ds"); из серверной консоли — для всех людей.
    /// </summary>
    [ConsoleCommand("css_voice", "Чьи голоса слышать: css_voice 1|2|all|off")]
    public void CmdListen(CCSPlayerController? player, CommandInfo cmd)
    {
        var a = (cmd.ArgCount > 1 ? cmd.GetArg(1) : "all").ToLowerInvariant();
        // команды нумерованные и не привязаны к провайдеру: 1 — первая команда (T), 2 — вторая (CT); так же будет с любыми другими LLM
        a = a switch { "t" or "ds" or "deepseek" => "1", "ct" or "cl" or "claude" => "2", "none" or "mute" => "off", "both" => "all", _ => a };
        if (a is not ("1" or "2" or "all" or "off")) { cmd.ReplyToCommand("css_voice 1|2|all|off  (1 — команда T, 2 — команда CT)"); return; }
        if (player is { IsValid: true }) { _listen[player.Slot] = a; player.PrintToChat($" [voice] слушаешь: {a}"); }
        else foreach (var p in Utilities.GetPlayers().Where(p => p.IsValid && !p.IsBot)) _listen[p.Slot] = a;
        _voice.Clear();
    }

    [ConsoleCommand("css_aivoice", "Состояние голоса ботов в игровом войс-чате")]
    public void CmdVoice(CCSPlayerController? player, CommandInfo cmd)
    {
        var humans = Utilities.GetPlayers().Count(p => p.IsValid && !p.IsBot && !p.IsHLTV);
        cmd.ReplyToCommand($"[ai] voice: BotController.CanSendVoice={_bc?.CanSendVoice()} status={_bc?.GetVoiceStatus()} humans={humans} " +
                           $"queue={_voice.Pending} utterances={_voice.Utterances} sent_msgs={_voice.Messages} errors={_voice.Errors} dropped={_voice.Dropped} last_rc={_voice.LastRc} last_err='{_voice.LastError}' last='{_voice.Last}'");
    }

    private static readonly Regex VoiceTestBotRe = new(@"^b[1-5]$", RegexOptions.IgnoreCase);

#if CT_BUILD
    /// <summary>Piper → VoiceOut, без brain/LLM. Только на плагине CT (AiTeamHostCT).</summary>
    [ConsoleCommand("voice_2", "Тест войс Grok/CT: voice_2 [b1..b5] <текст>")]
    [ConsoleCommand("css_voice_2", "То же: css_voice_2 [b1..b5] <текст>")]
    public void CmdVoiceTest2(CCSPlayerController? player, CommandInfo cmd) => VoiceTestSay(2, player, cmd);
#else
    [ConsoleCommand("voice_1", "Тест войс DeepSeek/T: voice_1 [b1..b5] <текст>")]
    [ConsoleCommand("css_voice_1", "То же: css_voice_1 [b1..b5] <текст>")]
    public void CmdVoiceTest1(CCSPlayerController? player, CommandInfo cmd) => VoiceTestSay(1, player, cmd);
#endif

    private bool TryBindVoiceBolvanka()
    {
        if (_runner is null) return false;
        if (_voiceBolvankaSlot >= 0)
        {
            var c = Utilities.GetPlayerFromSlot(_voiceBolvankaSlot);
            if (c is { IsValid: true, IsBot: true } && c.TeamNum == AiTeamNum)
            {
                _runner.Ensure(_voiceBolvankaSlot, VoiceBolvankaId, "rifler").Name = "VoiceTest";
                return true;
            }
            _voiceBolvankaSlot = -1;
        }
        foreach (var p in Utilities.GetPlayers().Where(p => p.IsValid && p.IsBot && p.TeamNum == AiTeamNum).OrderBy(p => p.Slot))
        {
            if (_runner.Bots.TryGetValue(p.Slot, out var st) && VoiceTestBotRe.IsMatch(st.Id))
                continue;
            _voiceBolvankaSlot = p.Slot;
            _runner.Ensure(p.Slot, VoiceBolvankaId, "rifler").Name = "VoiceTest";
            return true;
        }
        return false;
    }

    private void KickAiTeamBotsForVoiceTest()
    {
        _voiceBolvankaSlot = -1;
        foreach (var p in Utilities.GetPlayers().Where(p => p.IsValid && p.IsBot && p.TeamNum == AiTeamNum).ToList())
            p.Disconnect(NetworkDisconnectionReason.NETWORK_DISCONNECT_KICKED);
    }

    private void EnsureVoiceBolvanka(Action onReady, CommandInfo cmd, string label)
    {
        if (_bc is null || _runner is null)
        {
            cmd.ReplyToCommand("[voice] нет BotController — плагин BotControllerImpl");
            return;
        }
        _voiceTestOnly = true;
        _voiceBolvankaWanted = true;
        ConLog("[AI] voice test — болванка VoiceTest/v0, brain snapshots off");
        if (TryBindVoiceBolvanka())
        {
            foreach (var gone in _runner.Bots.Keys.Where(s => s != _voiceBolvankaSlot).ToList())
                _runner.Release(gone);
            onReady();
            return;
        }
        KickAiTeamBotsForVoiceTest();
        foreach (var s in _runner.Bots.Keys.ToList()) _runner.Release(s);
        if (TryBindVoiceBolvanka())
        {
            onReady();
            return;
        }
        _voiceBolvankaSpawnAttempts = 0;
        cmd.ReplyToCommand($"[voice] {label} — ставлю болванку VoiceTest ({Config.AiSide})…");
        SpawnVoiceBolvanka(onReady, cmd, label);
    }

    private void SpawnVoiceBolvanka(Action onReady, CommandInfo cmd, string label)
    {
        if (_voiceBolvankaSpawnAttempts++ > 12)
        {
            cmd.ReplyToCommand("[voice] болванку не завели — bot_add / bot_quota");
            return;
        }
        var side = AiTeamNum == 3 ? "ct" : "t";
        Server.ExecuteCommand("bot_quota_mode fill");
        Server.ExecuteCommand("bot_quota 1");
        Server.ExecuteCommand($"bot_add_{side}");
        AddTimer(0.4f, () =>
        {
            if (TryBindVoiceBolvanka()) onReady();
            else SpawnVoiceBolvanka(onReady, cmd, label);
        });
    }

    private static void EnsureVoiceConvars()
    {
        Server.ExecuteCommand("sv_voiceenable 1");
        Server.ExecuteCommand("sv_alltalk 1");
        Server.ExecuteCommand("sv_full_alltalk 1");
    }

    private void VoiceTestSay(int team, CCSPlayerController? player, CommandInfo cmd)
    {
        EnsureVoiceConvars();
        if (player is { IsValid: true })
        {
            _listen[player.Slot] = "all";
            player.PrintToChat("[voice] тест: слушаешь all (иначе css_voice 1/off глушит чужую команду)");
        }
        if (cmd.ArgCount < 2)
        {
            cmd.ReplyToCommand($"usage: css_voice_{team} [b1..b5] <текст>  (без LLM: один VoiceTest/v0; матч: css_aibots 1; css_voice all)");
            return;
        }
        var bot = "b1";
        var start = 1;
        if (VoiceTestBotRe.IsMatch(cmd.GetArg(1)))
        {
            bot = cmd.GetArg(1).ToLowerInvariant();
            start = 2;
        }
        if (cmd.ArgCount <= start)
        {
            cmd.ReplyToCommand("[voice] нужен текст");
            return;
        }
        var text = string.Join(' ', Enumerable.Range(start, cmd.ArgCount - start).Select(cmd.GetArg));
        var label = team == 1 ? "DeepSeek/T" : "Grok/CT";
        var py = Path.Combine(Config.ProjectRoot, ".venv", "Scripts", "python.exe");
        if (!File.Exists(py)) py = "python";
        var script = Path.Combine(Config.ProjectRoot, "tools", "voice_speak_once.py");
        if (!File.Exists(script))
        {
            cmd.ReplyToCommand($"[voice] нет {script}");
            return;
        }
        EnsureVoiceBolvanka(() => VoiceTestRunTts(team, bot, text, label, py, script, cmd), cmd, label);
    }

    private void VoiceTestRunTts(int team, string bot, string text, string label, string py, string script, CommandInfo cmd)
    {
        cmd.ReplyToCommand($"[voice] {label} timbre={bot} → {VoiceBolvankaId} slot{_voiceBolvankaSlot}, синтез…");
        _ = Task.Run(() =>
        {
            try
            {
                var stdinJson = JsonSerializer.Serialize(new { team, bot, text }, Json.Opts);
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = py,
                    Arguments = $"-I -X utf8 \"{script}\"",
                    WorkingDirectory = Config.ProjectRoot,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var proc = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("не запустился python");
                proc.StandardInput.Write(stdinJson);
                proc.StandardInput.Close();
                var line = proc.StandardOutput.ReadLine();
                var err = proc.StandardError.ReadToEnd();
                if (!proc.WaitForExit(120_000))
                {
                    try { proc.Kill(); } catch { /* ignore */ }
                    throw new TimeoutException("TTS > 120s");
                }
                if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(line))
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? $"exit {proc.ExitCode}" : err.Trim());

                using var doc = JsonDocument.Parse(line);
                var id = doc.RootElement.GetProperty("id").GetString() ?? bot;
                var packets = new List<byte[]>();
                foreach (var e in doc.RootElement.GetProperty("packets").EnumerateArray())
                    packets.Add(Convert.FromBase64String(e.GetString() ?? ""));
                if (packets.Count == 0) throw new InvalidOperationException("0 opus packets");

                Server.NextFrame(() =>
                {
                    _voice.Enqueue(new VoiceUtterance { BotId = VoiceBolvankaId, Packets = packets });
                    var humans = Utilities.GetPlayers().Count(p => p.IsValid && !p.IsBot && !p.IsHLTV && p.Connected == PlayerConnectedState.Connected);
                    cmd.ReplyToCommand($"[voice] {label} OK {packets.Count} pkt → {VoiceBolvankaId}@slot{_voiceBolvankaSlot} ({id}) humans={humans} bc={_bc?.CanSendVoice()} | css_aivoice");
                    AddTimer(2.5f, () =>
                    {
                        cmd.ReplyToCommand($"[voice] pump: pending={_voice.Pending} sent_msgs={_voice.Messages} errors={_voice.Errors} last_rc={_voice.LastRc} last_err='{_voice.LastError}' humans_hear={_voice.Humans}");
                        if (_voice.Messages == 0 && _voice.Errors == 0 && _voice.Pending > 0)
                            cmd.ReplyToCommand("[voice] кадры не ушли: css_voice all, voice_enable 1, зайди на сервер (не HLTV)");
                    });
                });
            }
            catch (Exception ex)
            {
                Server.NextFrame(() => cmd.ReplyToCommand($"[voice] {label} FAIL: {ex.Message}"));
            }
        });
    }

    // ---- консольные команды (работают и через RCON) ----------------------

    // ---- файловая dev-консоль (RCON недоступен: брандмауэр режет вход на cs2.exe) ----

    private void DevConsoleTick()
    {
        try
        {
            var dir = Path.Combine(Config.ProjectRoot, "logs");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "ai_status.txt"), StatusText());

            var cmdFile = Path.Combine(dir, "ai_cmd.txt");
            if (!File.Exists(cmdFile)) return;
            var lines = File.ReadAllLines(cmdFile);
            File.Delete(cmdFile);
            foreach (var line in lines.Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                Logger.LogInformation("[devcon] > {Cmd}", line);
                if (TryParseAiBots(line, out var abArg))
                {
                    if (abArg is "1" or "on" or "true") SpawnMatchBots();
                    else if (abArg is "0" or "off" or "false") KickMatchBots();
                    else Logger.LogWarning("[devcon] aibots: нужен аргумент 1 или 0");
                    continue;
                }
                Server.ExecuteCommand(line);
            }
        }
        catch (Exception ex) { Logger.LogWarning("devcon: {Msg}", ex.Message); }
    }

    private static string InvInfo(int slot)
    {
        var ws = Utilities.GetPlayerFromSlot(slot)?.PlayerPawn.Value?.WeaponServices;
        return ws is null ? "-" : string.Join(",", ws.MyWeapons.Select(h => h.Value?.DesignerName?.Replace("weapon_", "") ?? "?"));
    }

    private static string FlashDbg(int slot)
    {
        var pw = Utilities.GetPlayerFromSlot(slot)?.PlayerPawn.Value;
        return pw is null ? "-" : $"dur={pw.FlashDuration:F1} alpha={pw.FlashMaxAlpha:F0} until-now={pw.BlindUntilTime - Server.CurrentTime:F1}";
    }

    private static float EngYaw(int slot) => Utilities.GetPlayerFromSlot(slot)?.PlayerPawn.Value?.EyeAngles.Y ?? 0f;

    private string MindInfo(int slot) =>
        _reflex is not null && _reflex.Minds.TryGetValue(slot, out var m)
            ? $" mind={m.State} wep={m.Weapon} sees={m.View.Visible.Count} heard={m.HeardNow} blind={(m.Blind ? "YES" : "no")} inv=[{InvInfo(slot)}] shots={m.Shots} kills={m.Kills} aim=({m.Aim.Pitch:F0},{m.Aim.Yaw:F0}) eng=({EngYaw(slot):F0}) flash=({FlashDbg(slot)})"
            : "";

    private string StatusText()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"time={DateTime.Now:HH:mm:ss} tick={Server.TickCount} map={Server.MapName}");
        sb.AppendLine($"[ai] bridges={string.Join("", _bridges.OrderBy(kv => kv.Key).Select(kv => kv.Value.Connected ? "+" : "-"))} bc={(_bc is null ? "MISSING" : "ok")} graph={_graph?.Ids.Count()} nav={_nav?.AreaCount ?? 0} pos={_graph?.PositionCount} side={Config.AiSide} lastPlanRound={_lastPlanRound} buy={_lastBuy}");
        sb.AppendLine($"[ai] snapshots={_snapsSent} last=({_lastPhase})");
        var contacts = _know.ToSnapshot(Server.CurrentTime);
        if (contacts.Count > 0) sb.AppendLine("[ai] contacts: " + string.Join("; ", contacts.Select(c => $"{c.Node} x{c.Count} {c.Kind} age={c.Age}s conf={c.Confidence}")));
        try
        {
            var pl = Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault();
            var carrierBot = _runner?.Bots.Values.FirstOrDefault(bb => Utilities.GetPlayerFromSlot(bb.Slot)?.PlayerPawn.Value?.WeaponServices?.MyWeapons.Any(h => h.Value?.DesignerName == "weapon_c4") == true);
            var carrier = carrierBot is null ? null : BotName(carrierBot.Id);
            sb.AppendLine($"[ai] bomb: carrier={carrier ?? "-"} planted={(pl is null ? "no" : $"yes site={(pl.BombSite == 0 ? "A" : "B")} left={pl.C4Blow - Server.CurrentTime:F0}s defusing={pl.BeingDefused} defused={pl.BombDefused}")}");
        }
        catch { /* статус не должен падать */ }
        if (_runner is not null)
            foreach (var b in _runner.Bots.Values)
            {
                var wp = b.Waypoints.Count > 0 ? $"({b.Waypoints[0].X:F0},{b.Waypoints[0].Y:F0},{b.Waypoints[0].Z:F0})" : "-";
                var o = Utilities.GetPlayerFromSlot(b.Slot)?.PlayerPawn.Value?.AbsOrigin;
                var at = o is null ? "-" : $"({o.X:F0},{o.Y:F0},{o.Z:F0})";
                var dist = o is null || b.Waypoints.Count == 0 ? "-" : $"{MathF.Sqrt((o.X - b.Waypoints[0].X) * (o.X - b.Waypoints[0].X) + (o.Y - b.Waypoints[0].Y) * (o.Y - b.Waypoints[0].Y)):F0}";
                sb.AppendLine($"  {BotName(b.Id)} slot={b.Slot} role={b.Role} status={b.Status} task={b.Task ?? "-"} at={at} next={wp} d={dist} left={b.Waypoints.Count} stuck={(Server.CurrentTime - b.LastProgressTime):F1}s{MindInfo(b.Slot)}");
            }
        return sb.ToString();
    }

    [ConsoleCommand("css_aistatus", "Состояние AiTeamHost")]
    public void CmdStatus(CCSPlayerController? player, CommandInfo cmd)
    {
        cmd.ReplyToCommand(StatusText());
    }

    [ConsoleCommand("css_aiplan", "Запросить план у brain прямо сейчас")]
    public void CmdPlan(CCSPlayerController? player, CommandInfo cmd)
    {
        if (!_bridges.TryGetValue("b1", out var cap) || !cap.Connected) { cmd.ReplyToCommand("[ai] процесс капитана (b1) не подключён"); return; }
        SyncBots();
        cap.Send("request_plan", BuildSnapshot(), false);
        cmd.ReplyToCommand("[ai] request_plan отправлен");
    }

    [ConsoleCommand("css_aigoto", "css_aigoto <b1..b5> <node> — ручной приказ")]
    public void CmdGoto(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || _graph is null || cmd.ArgCount < 3) { cmd.ReplyToCommand("usage: css_aigoto <b1> <node>"); return; }
        SyncBots();
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        if (bot is null) { cmd.ReplyToCommand($"нет бота {cmd.GetArg(1)}"); return; }
        var node = cmd.GetArg(2);
        if (!_graph.Has(node)) { cmd.ReplyToCommand($"нет ноды {node}"); return; }
        var pos = Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value?.AbsOrigin;
        if (pos is null) { cmd.ReplyToCommand("бот мёртв"); return; }
        var ok = _runner.Assign(bot, new PlanOrder { To = bot.Id, Intent = "goto", Node = node }, new Vector3(pos.X, pos.Y, pos.Z), Config.AiSide.ToUpperInvariant(), Server.CurrentTime);
        cmd.ReplyToCommand($"[ai] {bot.Id} -> {node}: route={(ok ? "ok" : "НЕТ (нет координат нод?)")} status={bot.Status}");
    }

    private readonly List<string> _nodeSkipped = new();
    private string? _lastCaptured;

    private string NextHint()
    {
        var nxt = _graph!.NextMissing(_nodeSkipped);
        return nxt is null ? "всё снято! (css_ainode check)" : $"дальше: {nxt} ({_graph.Callout(nxt)})";
    }

    /// <summary>Записывает позицию игрока в ноду, прижав к полу навмеша. Возвращает сообщение для игрока.</summary>
    private string Capture(string id, CCSPlayerController? src)
    {
        var o = src?.PlayerPawn.Value?.AbsOrigin;
        if (o is null) return "нужен игрок (из консоли сервера укажи slot)";
        var p = new Vector3(o.X, o.Y, o.Z);
        var warn = "";
        if (_nav is not null)
        {
            var (sp, off, dz) = _nav.Snap(p);
            if (off > 100f) return $"{id}: ты вне навмеша ({off:F0} ед. до ближайшей области) — встань на пол и повтори";
            p = sp;                                   // всегда прижимаем к навмешу (вне него — к ближайшему краю)
            if (off > 0f) warn = $" (стоял в {off:F0} ед. от навмеша — подтянута к краю)";
            if (MathF.Abs(dz) > 150f) warn += $" (высота над полом {dz:F0} — проверь этаж)";
        }
        _graph!.SetPosition(id, p.X, p.Y, p.Z);
        _lastCaptured = id;
        _nodeSkipped.Remove(id);
        return $"{id} ({_graph.Callout(id)}) = ({p.X:F0},{p.Y:F0},{p.Z:F0}) {_graph.PositionCount}/{_graph.Ids.Count()}{warn} | {NextHint()}";
    }

    private static CCSPlayerController? PickSource(CCSPlayerController? player, CommandInfo cmd, int slotArg)
    {
        if (cmd.ArgCount > slotArg && int.TryParse(cmd.GetArg(slotArg), out var slot)) return Utilities.GetPlayerFromSlot(slot);
        return player;
    }

    /// <summary>
    /// css_ainode next [slot] | skip | undo [n|id] | log | add &lt;id&gt; [slot] | tp &lt;id&gt; | check | missing | list | reload
    /// В чате: !ainode next
    /// </summary>
    [ConsoleCommand("css_ainode", "Снять/показать координаты чекпойнтов")]
    public void CmdNode(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_graph is null) { cmd.ReplyToCommand("граф не загружен"); return; }
        var sub = cmd.ArgCount > 1 ? cmd.GetArg(1) : "list";
        string reply;
        switch (sub)
        {
            case "add":
                reply = cmd.ArgCount < 3 ? "usage: css_ainode add <id> [slot]"
                    : !_graph.Has(cmd.GetArg(2)) ? $"нет ноды {cmd.GetArg(2)}"
                    : Capture(cmd.GetArg(2), PickSource(player, cmd, 3));
                break;
            case "next":
            {
                var cur = _graph.NextMissing(_nodeSkipped);
                reply = cur is null ? "все ноды сняты или пропущены. " + NextHint() : Capture(cur, PickSource(player, cmd, 2));
                break;
            }
            case "skip":
            {
                var cur = _graph.NextMissing(_nodeSkipped);
                if (cur is not null) _nodeSkipped.Add(cur);
                reply = cur is null ? "нечего пропускать" : $"пропущена {cur}. {NextHint()}";
                break;
            }
            case "undo":
            {
                // !ainode undo        — откатить последнюю
                // !ainode undo 3      — откатить три последние
                // !ainode undo <id>   — убрать конкретную ноду
                var arg = cmd.ArgCount > 2 ? cmd.GetArg(2) : "1";
                if (int.TryParse(arg, out var n))
                {
                    var gone = _graph.Undo(Math.Clamp(n, 1, 40));
                    _lastCaptured = null;
                    reply = gone.Count == 0 ? "нечего отменять"
                        : $"откат {gone.Count}: {string.Join(", ", gone)}. {NextHint()}";
                }
                else
                    reply = _graph.RemovePosition(arg) ? $"убрана {arg}. {NextHint()}" : $"нет снятой ноды {arg}";
                break;
            }
            case "log":
                reply = "порядок съёмки (новейшая справа): " + string.Join(" > ", _graph.Order.TakeLast(12));
                break;
            case "tp":
            {
                var id = cmd.ArgCount > 2 ? cmd.GetArg(2) : "";
                var pos = _graph.Pos(id);
                var pawn = player?.PlayerPawn.Value;
                if (pos is null || pawn is null) { reply = "usage: !ainode tp <id> (нужна снятая нода и игрок)"; break; }
                pawn.Teleport(new CounterStrikeSharp.API.Modules.Utils.Vector(pos.Value.X, pos.Value.Y, pos.Value.Z + 8f), null, null);
                reply = $"телепорт в {id} ({_graph.Callout(id)}) — только для проверки точки";
                break;
            }
            case "check":
            {
                var lines = new List<string>();
                var start = _graph.Pos("t_spawn");
                foreach (var id in _graph.Positions.Keys)
                {
                    var p = _graph.Pos(id)!.Value;
                    if (_nav is null || start is null) break;
                    var (_, off, _) = _nav.Snap(p);
                    var path = _nav.FindPath(start.Value, p);
                    if (off > 0f) lines.Add($"{id}: вне навмеша ({off:F0})");
                    else if (path is null) lines.Add($"{id}: НЕДОСТИЖИМА из t_spawn");
                }
                var missing = _graph.Ids.Where(i => _graph.Pos(i) is null).ToList();
                reply = $"{_graph.PositionCount}/{_graph.Ids.Count()} сняты; проблемы: {(lines.Count == 0 ? "нет" : string.Join("; ", lines))}; без координат: {(missing.Count == 0 ? "нет" : string.Join(",", missing))}";
                break;
            }
            case "missing":
                reply = "без координат: " + string.Join(", ", _graph.Ids.Where(i => _graph.Pos(i) is null));
                break;
            case "reload":
                _graph.LoadPositions();
                reply = $"positions перечитаны: {_graph.PositionCount}";
                break;
            default:
                reply = $"{_graph.PositionCount}/{_graph.Ids.Count()} нод с координатами. {NextHint()}";
                break;
        }
        cmd.ReplyToCommand("[ai] " + reply);
        if (player is { IsValid: true }) player.PrintToCenter(reply);
    }

    /// <summary>Берёт реальные координаты из карты (без выдумывания): среднее по точкам спавна -> t_spawn / ct_spawn.</summary>
    [ConsoleCommand("css_aiseed", "Записать t_spawn/ct_spawn из spawn-энтити карты")]
    public void CmdSeed(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_graph is null) return;
        foreach (var (designer, node) in new[] { ("info_player_terrorist", "t_spawn"), ("info_player_counterterrorist", "ct_spawn") })
        {
            var pts = Utilities.FindAllEntitiesByDesignerName<CBaseEntity>(designer)
                .Select(e => e.AbsOrigin).Where(o => o is not null).ToList();
            if (pts.Count == 0) { cmd.ReplyToCommand($"[ai] {designer}: нет энтити"); continue; }
            var x = pts.Average(o => o!.X); var y = pts.Average(o => o!.Y); var z = pts.Average(o => o!.Z);
            _graph.SetPosition(node, (float)x, (float)y, (float)z);
            cmd.ReplyToCommand($"[ai] {node} = ({x:F0},{y:F0},{z:F0}) из {pts.Count} точек {designer}");
        }
        foreach (var bt in Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("func_bomb_target"))
            cmd.ReplyToCommand($"[ai] func_bomb_target name='{bt.Entity?.Name}' origin={bt.AbsOrigin}");
    }

    /// <summary>M0-проверка: css_aimove &lt;b1&gt; &lt;forward&gt; &lt;left&gt; [ms] — идём ms миллисекунд и логируем смещение относительно взгляда.</summary>
    [ConsoleCommand("css_aimove", "M0: тест StartUsercmdMovement")]
    public void CmdMove(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || _bc is null || cmd.ArgCount < 4) { cmd.ReplyToCommand("usage: css_aimove <b1> <fwd> <left> [ms]"); return; }
        SyncBots();
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        if (bot is null) { cmd.ReplyToCommand("нет такого бота"); return; }
        var f = float.Parse(cmd.GetArg(2), System.Globalization.CultureInfo.InvariantCulture);
        var l = float.Parse(cmd.GetArg(3), System.Globalization.CultureInfo.InvariantCulture);
        var ms = cmd.ArgCount > 4 ? int.Parse(cmd.GetArg(4)) : 1500;
        var pawn = Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value;
        if (pawn?.AbsOrigin is null) { cmd.ReplyToCommand("бот мёртв"); return; }
        bot.Order = null; bot.Waypoints.Clear();       // не мешаем рефлексу
        if (!_runner.EnsurePawn(bot, pawn.Handle)) { cmd.ReplyToCommand("[ai] SetReplayPawn отказал"); return; }
        var p0 = new Vector3(pawn.AbsOrigin.X, pawn.AbsOrigin.Y, pawn.AbsOrigin.Z);
        var yaw = pawn.EyeAngles.Y;
        var token = _bc.StartUsercmdMovement(bot.Slot, f, l);
        Logger.LogInformation("[aimove] {Id} start fwd={F} left={L} yaw={Y:F1} token={T} from=({X:F0},{Yy:F0},{Z:F0})", bot.Id, f, l, yaw, token, p0.X, p0.Y, p0.Z);
        AddTimer(ms / 1000f, () =>
        {
            _bc.CancelUsercmdMovement(bot.Slot, token);
            var o = Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value?.AbsOrigin;
            if (o is null) return;
            var d = new Vector3(o.X, o.Y, o.Z) - p0;
            var r = yaw * MathF.PI / 180f;
            var along = d.X * MathF.Cos(r) + d.Y * MathF.Sin(r);        // + = вперёд по взгляду
            var side = d.X * -MathF.Sin(r) + d.Y * MathF.Cos(r);        // + = влево по взгляду
            Logger.LogInformation("[aimove] {Id} done dist={D:F0} along_view={A:F0} to_left={S:F0} (units, {Ms} ms)", bot.Id, d.Length(), along, side, ms);
        });
        cmd.ReplyToCommand($"[ai] aimove {bot.Id} fwd={f} left={l} {ms}ms");
    }

    /// <summary>Диагностика застревания: хулл-трейс бота в 8 сторон. css_aitrace &lt;b1&gt; [dist] — что и где блокирует.</summary>
    [ConsoleCommand("css_aitrace", "Диагностика: трейс корпуса бота в 8 сторон")]
    public void CmdTrace(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || cmd.ArgCount < 2) { cmd.ReplyToCommand("usage: css_aitrace <b1> [dist]"); return; }
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        var pawn = bot is null ? null : Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value;
        var o = pawn?.AbsOrigin;
        if (pawn is null || o is null) { cmd.ReplyToCommand("нет такого бота / мёртв"); return; }
        var dist = cmd.ArgCount > 2 ? float.Parse(cmd.GetArg(2), System.Globalization.CultureInfo.InvariantCulture) : 80f;
        var opts = new TraceOptions
        {
            InteractsAs = Contents.Player,
            InteractsWith = Contents.Solid | Contents.PlayerClip | Contents.StaticLevel | Contents.WorldGeometry | Contents.PhysicsProp | Contents.Window,
            InteractsExclude = Contents.Empty,
        };
        var mins = new CounterStrikeSharp.API.Modules.Utils.Vector(-16, -16, 0);
        var maxs = new CounterStrikeSharp.API.Modules.Utils.Vector(16, 16, 54);
        var sb = new System.Text.StringBuilder($"[ai] trace {bot!.Id} at=({o.X:F0},{o.Y:F0},{o.Z:F0}) dist={dist}:");
        for (var a = 0; a < 8; a++)
        {
            var r = a * MathF.PI / 4f;
            var start = new CounterStrikeSharp.API.Modules.Utils.Vector(o.X, o.Y, o.Z + 18f);
            var end = new CounterStrikeSharp.API.Modules.Utils.Vector(o.X + MathF.Cos(r) * dist, o.Y + MathF.Sin(r) * dist, o.Z + 18f);
            var t = Trace.TraceHullShape(start, end, mins, maxs, pawn, opts);
            var ent = t.HitEntity();
            sb.Append($"\n   {a * 45,3} deg frac={t.Fraction:F2} hit={(t.DidHit() ? "YES" : "no ")} allsolid={t.IsAllSolid} ent={(ent?.DesignerName ?? "world")} normal=({t.Normal.X:F1},{t.Normal.Y:F1},{t.Normal.Z:F1})");
        }
        foreach (var pl in Utilities.GetPlayers().Where(x => x.IsValid && x.Slot != bot.Slot))
        {
            var po = pl.PlayerPawn.Value?.AbsOrigin;
            if (po is null) continue;
            var dd = MathF.Sqrt((po.X - o.X) * (po.X - o.X) + (po.Y - o.Y) * (po.Y - o.Y));
            if (dd < 160f)
                sb.Append($"\n   NEAR slot={pl.Slot} {pl.PlayerName} team={pl.TeamNum} bot={pl.IsBot} alive={pl.PawnIsAlive} d={dd:F0} at=({po.X:F0},{po.Y:F0},{po.Z:F0}) ours={_runner.Bots.ContainsKey(pl.Slot)}");
        }
        cmd.ReplyToCommand(sb.ToString());
    }

    /// <summary>Спайк прицела: css_aiaim &lt;b1&gt; &lt;yaw&gt; [pitch] | off. Логирует EyeAngles сразу и через 0.5 с.</summary>
    [ConsoleCommand("css_aiaim", "Спайк: принудительные углы обзора бота")]
    public void CmdAim(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || cmd.ArgCount < 3) { cmd.ReplyToCommand("usage: css_aiaim <b1> <yaw|off> [pitch]"); return; }
        SyncBots();
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        var pawn = bot is null ? null : Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value;
        if (bot is null || pawn is null) { cmd.ReplyToCommand("нет такого бота / мёртв"); return; }
        if (cmd.GetArg(2) == "off") { NativeAim.ClearView(bot.Slot); cmd.ReplyToCommand($"[ai] aim off {bot.Id}"); return; }
        var yaw = float.Parse(cmd.GetArg(2), System.Globalization.CultureInfo.InvariantCulture);
        var pitch = cmd.ArgCount > 3 ? float.Parse(cmd.GetArg(3), System.Globalization.CultureInfo.InvariantCulture) : 0f;
        if (!_runner.EnsurePawn(bot, pawn.Handle)) { cmd.ReplyToCommand("[ai] SetReplayPawn отказал"); return; }
        var before = pawn.EyeAngles;
        var ok = NativeAim.SetView(bot.Slot, pitch, yaw);
        Logger.LogInformation("[aim] {Id} set pitch={P} yaw={Y} ok={Ok} before=({B0:F1},{B1:F1}) native={Av} {Err}", bot.Id, pitch, yaw, ok, before.X, before.Y, NativeAim.Available, NativeAim.Error);
        AddTimer(0.5f, () =>
        {
            var p2 = Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value;
            if (p2 is null) return;
            Logger.LogInformation("[aim] {Id} after 0.5s EyeAngles=({X:F1},{Y:F1}) want=({P:F1},{W:F1})", bot.Id, p2.EyeAngles.X, p2.EyeAngles.Y, pitch, yaw);
        });
        cmd.ReplyToCommand($"[ai] aim {bot.Id} pitch={pitch} yaw={yaw} ok={ok}");
    }

    /// <summary>css_aifire &lt;b1&gt; [ms] — зажать IN_ATTACK.</summary>
    [ConsoleCommand("css_aifire", "Спайк: стрельба бота")]
    public void CmdFire(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || _bc is null || cmd.ArgCount < 2) { cmd.ReplyToCommand("usage: css_aifire <b1> [ms]"); return; }
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        if (bot is null) { cmd.ReplyToCommand("нет бота"); return; }
        var ms = cmd.ArgCount > 2 ? int.Parse(cmd.GetArg(2)) : 300;
        var tok = _bc.InjectUsercmd(bot.Slot, 1UL << 0, ms);
        cmd.ReplyToCommand($"[ai] fire {bot.Id} {ms}ms token={tok}");
    }

    /// <summary>
    /// ТЕСТ боя: css_aiduel &lt;b1&gt; [dist] — ставит ближайшего живого CT-бота в прямую видимость перед нашим ботом
    /// (телепорт ТОЛЬКО цели, для эксперимента) и замораживает врагов (bot_stop/bot_dont_shoot). Дальше бот должен убить сам.
    /// </summary>
    [ConsoleCommand("css_aiduel", "Тест: дуэль нашего бота с поставленным врагом")]
    public void CmdDuel(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || cmd.ArgCount < 2) { cmd.ReplyToCommand("usage: css_aiduel <b1> [dist]"); return; }
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        var pawn = bot is null ? null : Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value;
        var o = pawn?.AbsOrigin;
        if (bot is null || pawn is null || o is null) { cmd.ReplyToCommand("нет такого бота / мёртв"); return; }
        var dist = cmd.ArgCount > 2 ? float.Parse(cmd.GetArg(2), System.Globalization.CultureInfo.InvariantCulture) : 700f;
        var enemy = Utilities.GetPlayers().FirstOrDefault(p => p.IsValid && p.IsBot && p.PawnIsAlive && p.TeamNum != AiTeamNum && p.TeamNum >= 2);
        if (enemy is null) { cmd.ReplyToCommand("нет живых врагов"); return; }
        // направление с чистым лучом на dist+50
        var eye = new CounterStrikeSharp.API.Modules.Utils.Vector(o.X, o.Y, o.Z + 64f);
        float? bestYaw = cmd.ArgCount > 3 ? float.Parse(cmd.GetArg(3), System.Globalization.CultureInfo.InvariantCulture) : null;
        for (var a = 0; a < 24 && bestYaw is null; a++)
        {
            var yaw = pawn.EyeAngles.Y + a * 15f; var r = yaw * MathF.PI / 180f;
            var end = new CounterStrikeSharp.API.Modules.Utils.Vector(o.X + MathF.Cos(r) * (dist + 50), o.Y + MathF.Sin(r) * (dist + 50), o.Z + 64f);
            if (Perception.Clear(eye, end, pawn)) bestYaw = yaw;
        }
        if (bestYaw is null) { cmd.ReplyToCommand($"нет свободной линии {dist}u вокруг бота — попробуй меньше dist"); return; }
        var br = bestYaw.Value * MathF.PI / 180f;
        var tp = new CounterStrikeSharp.API.Modules.Utils.Vector(o.X + MathF.Cos(br) * dist, o.Y + MathF.Sin(br) * dist, o.Z + 2f);
        bot.Order = null; bot.Waypoints.Clear(); _runner.StopMove(bot);      // в дуэли бот стоит на месте
        Server.ExecuteCommand("bot_stop 1"); Server.ExecuteCommand("bot_dont_shoot 1");
        enemy.PlayerPawn.Value?.Teleport(tp, null, null);
        if (enemy.PlayerPawn.Value is { } ep) ep.Health = 100;
        _duelStart = Server.CurrentTime; _duelBot = bot.Slot; _duelEnemy = enemy.Slot;
        Logger.LogInformation("[duel] {Id} vs {E} dist={D} yawToEnemy={Y:F0}", bot.Id, enemy.PlayerName, dist, bestYaw);
        cmd.ReplyToCommand($"[ai] duel {bot.Id} vs {enemy.PlayerName} at {dist}u");
    }

    /// <summary>css_aisee &lt;b1&gt; — отладка зрения бота.</summary>
    [ConsoleCommand("css_aisee", "Отладка: что видит бот и почему")]
    public void CmdSee(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || cmd.ArgCount < 2) return;
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        var pawn = bot is null ? null : Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value;
        var o = pawn?.AbsOrigin;
        if (pawn is null || o is null) { cmd.ReplyToCommand("нет бота"); return; }
        var eye = new Vector3(o.X, o.Y, o.Z + Perception.EyeHeight);
        var lines = Perception.Debug(pawn, eye, pawn.EyeAngles.X, pawn.EyeAngles.Y, AiTeamNum);
        cmd.ReplyToCommand($"[ai] see {bot!.Id} view=({pawn.EyeAngles.X:F0},{pawn.EyeAngles.Y:F0}) eye=({eye.X:F0},{eye.Y:F0},{eye.Z:F0})\n   " + string.Join("\n   ", lines.Take(12)));
    }

    private float _duelStart; private int _duelBot = -1, _duelEnemy = -1;

    /// <summary>Ручной приказ с любым intent: css_aiorder &lt;b1&gt; &lt;plant|defuse|goto|hold|push|...&gt; &lt;node&gt;</summary>
    [ConsoleCommand("css_aiorder", "Ручной приказ: css_aiorder <b1> <intent> <node>")]
    public void CmdOrder(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || _graph is null || cmd.ArgCount < 4) { cmd.ReplyToCommand("usage: css_aiorder <b1> <intent> <node>"); return; }
        SyncBots();
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        if (bot is null) { cmd.ReplyToCommand("нет бота"); return; }
        var node = cmd.GetArg(3);
        if (!_graph.Has(node)) { cmd.ReplyToCommand($"нет ноды {node}"); return; }
        var pos = Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value?.AbsOrigin;
        if (pos is null) { cmd.ReplyToCommand("бот мёртв"); return; }
        var order = new PlanOrder { To = bot.Id, Intent = cmd.GetArg(2), Node = node };
        var ok = _runner.Assign(bot, order, new Vector3(pos.X, pos.Y, pos.Z), Config.AiSide.ToUpperInvariant(), Server.CurrentTime);
        cmd.ReplyToCommand($"[ai] {bot.Id} {order.Intent} -> {node}: route={ok} status={bot.Status}");
    }

    /// <summary>Переключить сторону ИИ на лету: css_aiside &lt;T|CT&gt; (боты прежней стороны возвращаются нативному AI).</summary>
    [ConsoleCommand("css_aiside", "Сторона ИИ: css_aiside <T|CT>")]
    public void CmdSide(CCSPlayerController? player, CommandInfo cmd)
    {
        if (cmd.ArgCount < 2 || Config.LockSide) { cmd.ReplyToCommand($"[ai] AiSide={Config.AiSide}{(Config.LockSide ? " (зафиксирована)" : "")}"); return; }
        var side = cmd.GetArg(1).ToUpperInvariant();
        if (side is not ("T" or "CT")) { cmd.ReplyToCommand("T или CT"); return; }
        _reflex?.ResetAll();
        _runner?.ReleaseAll();
        _know.Clear();
        Config.AiSide = side;
        SyncBots();
        cmd.ReplyToCommand($"[ai] AiSide={side}, ботов под контролем: {_runner?.Bots.Count ?? 0}");
    }

    /// <summary>css_ainade &lt;b1&gt; &lt;smoke|flash|he|molly&gt; &lt;targetNode&gt; [fromNode|-] [full|mid|short] [jump] [run]</summary>
    [ConsoleCommand("css_ainade", "Бросок гранаты: css_ainade <b1> <type> <target> [from|-] [power] [jump] [run]")]
    public void CmdNade(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || _reflex is null || cmd.ArgCount < 4) { cmd.ReplyToCommand("usage: css_ainade <b1> <type> <target> [from|-] [power] [jump] [run]"); return; }
        SyncBots();
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        if (bot is null) { cmd.ReplyToCommand("нет бота"); return; }
        var nc = new NadeCmd { To = bot.Id, Type = cmd.GetArg(2), Target = cmd.GetArg(3) };
        if (cmd.ArgCount > 4 && cmd.GetArg(4) != "-") nc.From = cmd.GetArg(4);
        for (var i = 5; i < cmd.ArgCount; i++)
        {
            var a = cmd.GetArg(i);
            if (a is "full" or "mid" or "short") nc.Power = a; else if (a == "jump") nc.Jump = true; else if (a == "run") nc.Run = true;
        }
        _reflex.EnqueueNade(bot, nc, Server.CurrentTime);
        cmd.ReplyToCommand($"[ai] nade {bot.Id}: {nc.Type} -> {nc.Target} from={nc.From ?? "here"} power={nc.Power} jump={nc.Jump} run={nc.Run}");
    }

    /// <summary>Выдать предметы: css_aigive &lt;b1|all&gt; &lt;weapon_xxx|nades&gt; ... (тесты; "nades" = смок + флэш + HE + молотов).</summary>
    [ConsoleCommand("css_aigive", "Выдать предметы ботам: css_aigive <b1|all> <weapon_x|nades>...")]
    public void CmdGive(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || cmd.ArgCount < 3) { cmd.ReplyToCommand("usage: css_aigive <b1|all> <weapon_x|nades>..."); return; }
        SyncBots();
        var who = cmd.GetArg(1);
        var items = new List<string>();
        for (var i = 2; i < cmd.ArgCount; i++)
        {
            var a = cmd.GetArg(i);
            if (a == "nades") items.AddRange(new[] { "weapon_smokegrenade", "weapon_flashbang", "weapon_hegrenade", "weapon_molotov" });
            else items.Add(a.StartsWith("weapon_") ? a : "weapon_" + a);
        }
        var n = 0;
        foreach (var b in _runner.Bots.Values.Where(b => who == "all" || b.Id == who))
        {
            var ctrl = Utilities.GetPlayerFromSlot(b.Slot);
            if (ctrl is null || !ctrl.PawnIsAlive) continue;
            foreach (var it in items) ctrl.GiveNamedItem(it);
            n++;
        }
        cmd.ReplyToCommand($"[ai] выдано {string.Join(",", items)} ботам: {n}");
    }

    /// <summary>Повернуть бота (его желаемый взгляд остаётся, пока нет приказа): css_aiface &lt;b1&gt; &lt;yaw&gt; [pitch]</summary>
    [ConsoleCommand("css_aiface", "Повернуть бота: css_aiface <b1> <yaw> [pitch]")]
    public void CmdFace(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || _reflex is null || cmd.ArgCount < 3) { cmd.ReplyToCommand("usage: css_aiface <b1> <yaw> [pitch]"); return; }
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        if (bot is null || !_reflex.Minds.TryGetValue(bot.Slot, out var m)) { cmd.ReplyToCommand("нет бота"); return; }
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        bot.Order = null; bot.Waypoints.Clear();
        m.Aim.DesiredYaw = float.Parse(cmd.GetArg(2), ci);
        m.Aim.DesiredPitch = cmd.ArgCount > 3 ? float.Parse(cmd.GetArg(3), ci) : 0f;
        cmd.ReplyToCommand($"[ai] {bot.Id} face yaw={m.Aim.DesiredYaw}");
    }

    /// <summary>Тест точности: css_ainadept &lt;b1&gt; &lt;type&gt; &lt;x&gt; &lt;y&gt; [power] — кинуть в точку координатами.</summary>
    [ConsoleCommand("css_ainadept", "Бросок в точку: css_ainadept <b1> <type> <x> <y> [power]")]
    public void CmdNadePt(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || _reflex is null || cmd.ArgCount < 5) { cmd.ReplyToCommand("usage: css_ainadept <b1> <type> <x> <y> [power]"); return; }
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        if (bot is null) { cmd.ReplyToCommand("нет бота"); return; }
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var nc = new NadeCmd { To = bot.Id, Type = cmd.GetArg(2), Tx = float.Parse(cmd.GetArg(3), ci), Ty = float.Parse(cmd.GetArg(4), ci) };
        if (cmd.ArgCount > 5 && cmd.GetArg(5) is "full" or "mid" or "short") nc.Power = cmd.GetArg(5);
        if (cmd.ArgCount > 8) { nc.Sx = float.Parse(cmd.GetArg(6), ci); nc.Sy = float.Parse(cmd.GetArg(7), ci); nc.Sz = float.Parse(cmd.GetArg(8), ci); }
        var ctrl = Utilities.GetPlayerFromSlot(bot.Slot);
        if (ctrl?.PlayerPawn.Value?.WeaponServices?.MyWeapons.Any(h => h.Value?.DesignerName == "weapon_" + NadeInfo.Designer(nc.Type)) != true)
            ctrl?.GiveNamedItem("weapon_" + NadeInfo.Designer(nc.Type));
        _reflex.EnqueueNade(bot, nc, Server.CurrentTime);
        cmd.ReplyToCommand($"[ai] nade-pt {bot.Id}: {nc.Type} -> ({nc.Tx},{nc.Ty}) power={nc.Power}");
    }

    /// <summary>css_ainadeyp &lt;b1&gt; &lt;type&gt; &lt;yaw&gt; &lt;pitch&gt; [power] [jump] [run] — явный лайнап (сложный режим).</summary>
    [ConsoleCommand("css_ainadeyp", "Лайнап: css_ainadeyp <b1> <type> <yaw> <pitch> [power] [jump] [run]")]
    public void CmdNadeYp(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || _reflex is null || cmd.ArgCount < 5) { cmd.ReplyToCommand("usage: css_ainadeyp <b1> <type> <yaw> <pitch> [power] [jump] [run]"); return; }
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        if (bot is null) { cmd.ReplyToCommand("нет бота"); return; }
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var nc = new NadeCmd { To = bot.Id, Type = cmd.GetArg(2), Yaw = float.Parse(cmd.GetArg(3), ci), Pitch = float.Parse(cmd.GetArg(4), ci) };
        for (var i = 5; i < cmd.ArgCount; i++)
        {
            var a = cmd.GetArg(i);
            if (a is "full" or "mid" or "short") nc.Power = a; else if (a == "jump") nc.Jump = true; else if (a == "run") nc.Run = true;
        }
        _reflex.EnqueueNade(bot, nc, Server.CurrentTime);
        cmd.ReplyToCommand($"[ai] lineup {bot.Id}: {nc.Type} yaw={nc.Yaw} pitch={nc.Pitch} power={nc.Power}");
    }

    // ---- калибровка броска: серия смоков по разным pitch, замер места остановки -----------------------------

    private sealed class Cal
    {
        public string BotId = ""; public int Slot; public string Type = "smoke"; public string Power = "full";
        public float Yaw; public Vector3 Stand;
        public Queue<float> Pitches = new();
        public List<(double pitch, double stop)> Results = new();
        public float NextAt; public bool Waiting; public float StartedAt; public float CurPitch;
        public double MaxClear;
        public Vector3? StandTarget; public float? FixedYaw; public bool Walking;
    }
    private Cal? _cal;
    private readonly Queue<(string type, string power)> _calChain = new();

    private static float[] PitchGrid(string power) => power switch
    {
        "short" => new float[] { -45, -35, -25, -15, -5, 5, 15, 25, 35 },
        "mid" => new float[] { -42, -36, -30, -24, -18, -12, -6, 0, 6, 12, 20 },
        _ => new float[] { -36, -33, -30, -27, -24, -21, -18, -15, -12, -9, -6, -3, 0, 3, 6, 9, 12, 15 },
    };

    private string _calBot = "b1";
    private void StartNextCal()
    {
        if (_calChain.Count == 0) return;
        var (type, power) = _calChain.Dequeue();
        Server.ExecuteCommand($"css_aicalnade {_calBot} {type} {power} -2193 -728 125 0");
    }

    /// <summary>Калибровка всех типов подряд: css_aicalall [bot]. Занимает ~15 минут; результат — data/nade_calib.json.</summary>
    [ConsoleCommand("css_aicalall", "Калибровка всех гранат подряд")]
    public void CmdCalAll(CCSPlayerController? player, CommandInfo cmd)
    {
        _calBot = cmd.ArgCount > 1 ? cmd.GetArg(1) : "b1";
        _calChain.Clear();
        var force = cmd.ArgCount > 2 && cmd.GetArg(2) == "force";
        foreach (var x in new[] { ("smoke", "full"), ("smoke", "mid"), ("smoke", "short"), ("flash", "full"), ("molly", "full"), ("he", "full") })
            if (force || _reflex?.Calib.Tables.ContainsKey($"{x.Item1}:{x.Item2}") != true) _calChain.Enqueue(x);
        cmd.ReplyToCommand($"[ai] калибровка: {_calChain.Count} серий, бот {_calBot}");
        StartNextCal();
    }

    private void OnNadeResult(NadeResult r)
    {
        Logger.LogInformation("[nade] {B} {T} {P}: pitch={Pi:F1} yaw={Y:F0} landed=({X:F0},{Yy:F0}) target={Tg} error={E:F0}u throw_dist={D:F0}u",
            r.Bot, r.Type, r.Power, r.UsedPitch, r.UsedYaw, r.Landed.X, r.Landed.Y, r.Target is { } tt ? $"({tt.X:F0},{tt.Y:F0})" : "-", r.ErrorUnits, r.ThrowDist);
        if (_cal is { Waiting: true } c && r.Bot == c.BotId && Math.Abs(r.UsedPitch - c.CurPitch) < 0.01f)
        {
            var d = Math.Sqrt((r.Landed.X - c.Stand.X) * (r.Landed.X - c.Stand.X) + (r.Landed.Y - c.Stand.Y) * (r.Landed.Y - c.Stand.Y));
            if (Math.Abs(r.Landed.Z - c.Stand.Z) <= 25f) c.Results.Add((r.UsedPitch, d));
            else Logger.LogInformation("[cal] выброс: приземлилась на другом уровне (dz={Dz:F0})", r.Landed.Z - c.Stand.Z);
            c.Waiting = false; c.NextAt = Server.CurrentTime + 1.0f;
            Logger.LogInformation("[cal] pitch={P:F1} -> stopped at {D:F0}u (z {Z:F0} vs stand {S:F0})", r.UsedPitch, d, r.Landed.Z, c.Stand.Z);
        }
    }

    [ConsoleCommand("css_aicalnade", "Калибровка: css_aicalnade <b1> [smoke|flash] [power] [x y z yaw]")]
    public void CmdCalNade(CCSPlayerController? player, CommandInfo cmd)
    {
        if (_runner is null || _reflex is null || cmd.ArgCount < 2) { cmd.ReplyToCommand("usage: css_aicalnade <b1> [type] [power]"); return; }
        SyncBots();
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == cmd.GetArg(1));
        var pawn = bot is null ? null : Utilities.GetPlayerFromSlot(bot.Slot)?.PlayerPawn.Value;
        var o = pawn?.AbsOrigin;
        if (bot is null || pawn is null || o is null) { cmd.ReplyToCommand("нет бота / мёртв"); return; }
        var type = cmd.ArgCount > 2 ? cmd.GetArg(2) : "smoke";
        var power = cmd.ArgCount > 3 ? cmd.GetArg(3) : "full";
        Vector3? standTarget = null; float? fixedYaw = null;
        if (cmd.ArgCount > 7)
        {
            var ci0 = System.Globalization.CultureInfo.InvariantCulture;
            standTarget = new Vector3(float.Parse(cmd.GetArg(4), ci0), float.Parse(cmd.GetArg(5), ci0), float.Parse(cmd.GetArg(6), ci0));
            fixedYaw = float.Parse(cmd.GetArg(7), ci0);
        }
        if (standTarget is { } stp)
        {
            bot.Order = null; bot.Waypoints.Clear(); _runner.StopMove(bot); bot.Nades.Clear();
            _runner.GoTo(bot, new Vector3(o.X, o.Y, o.Z), stp, Server.CurrentTime, 14f);
            _cal = new Cal { BotId = bot.Id, Slot = bot.Slot, Type = type, Power = power, StandTarget = stp, FixedYaw = fixedYaw, Walking = true, StartedAt = Server.CurrentTime };
            Logger.LogInformation("[cal] иду на позицию ({X:F0},{Y:F0}) yaw={Y2}", stp.X, stp.Y, fixedYaw);
            cmd.ReplyToCommand($"[ai] калибровка {type}: иду на ({stp.X:F0},{stp.Y:F0}), yaw={fixedYaw}");
            AddTimer(0.4f, CalTick, TimerFlags.REPEAT);
            return;
        }
        // направление с самой длинной свободной линией поверх голов (без потолка/стен на высоте броска)
        var eye = new CounterStrikeSharp.API.Modules.Utils.Vector(o.X, o.Y, o.Z + 100f);
        float bestYaw = 0, bestClear = 0;
        for (var a = 0; a < 36; a++)
        {
            var yaw = a * 10f; var r = yaw * MathF.PI / 180f;
            float clear = 0;
            for (var dist = 150f; dist <= 2000f; dist += 150f)
            {
                var end = new CounterStrikeSharp.API.Modules.Utils.Vector(o.X + MathF.Cos(r) * dist, o.Y + MathF.Sin(r) * dist, o.Z + 100f);
                if (!Perception.Clear(eye, end, pawn, ignoreSmoke: true)) break;
                clear = dist;
            }
            if (clear > bestClear) { bestClear = clear; bestYaw = yaw; }
        }
        bot.Order = null; bot.Waypoints.Clear(); _runner.StopMove(bot); bot.Nades.Clear();
        var c = new Cal { BotId = bot.Id, Slot = bot.Slot, Type = type, Power = power, Yaw = bestYaw, Stand = new Vector3(o.X, o.Y, o.Z), MaxClear = bestClear };
        // pitch'и, чьё ПРЕДСКАЗАННОЕ (первое касание) расстояние укладывается в свободную линию
        foreach (var p in PitchGrid(power)) c.Pitches.Enqueue(p);
        if (c.Pitches.Count < 4) { cmd.ReplyToCommand($"[ai] мало места для калибровки: свободно {bestClear:F0}u по yaw {bestYaw}"); return; }
        _cal = c;
        c.NextAt = Server.CurrentTime;
        Logger.LogInformation("[cal] start: bot={B} type={T} yaw={Y} clear={C:F0}u pitches={N}", c.BotId, type, bestYaw, bestClear, c.Pitches.Count);
        cmd.ReplyToCommand($"[ai] калибровка {type}: yaw={bestYaw} свободно {bestClear:F0}u, бросков {c.Pitches.Count}");
        AddTimer(0.4f, CalTick, TimerFlags.REPEAT);
    }

    private void CalTick()
    {
        var c = _cal;
        if (c is null || _runner is null || _reflex is null) return;
        var now = Server.CurrentTime;
        var ctrl = Utilities.GetPlayerFromSlot(c.Slot);
        var bot = _runner.Bots.Values.FirstOrDefault(b => b.Id == c.BotId);
        if (ctrl is null || !ctrl.PawnIsAlive || bot is null) { _cal = null; return; }
        if (c.Walking)
        {
            var po = ctrl.PlayerPawn.Value?.AbsOrigin;
            if (po is null || c.StandTarget is not { } tgt) { _cal = null; return; }
            var dd = MathF.Sqrt((po.X - tgt.X) * (po.X - tgt.X) + (po.Y - tgt.Y) * (po.Y - tgt.Y));
            if (dd > 22f && now - c.StartedAt < 70f) return;
            // на месте: меряем свободную линию вдоль yaw на двух высотах (голова и верх дуги)
            var ppawn = ctrl.PlayerPawn.Value!;
            c.Walking = false; c.Stand = new Vector3(po.X, po.Y, po.Z); c.Yaw = c.FixedYaw ?? 0f;
            var r = c.Yaw * MathF.PI / 180f; float clear = 0;
            for (var dist = 150f; dist <= 2000f; dist += 150f)
            {
                var okLow = Perception.Clear(new CounterStrikeSharp.API.Modules.Utils.Vector(po.X, po.Y, po.Z + 100f), new CounterStrikeSharp.API.Modules.Utils.Vector(po.X + MathF.Cos(r) * dist, po.Y + MathF.Sin(r) * dist, po.Z + 100f), ppawn, true);
                var okHigh = Perception.Clear(new CounterStrikeSharp.API.Modules.Utils.Vector(po.X, po.Y, po.Z + 100f), new CounterStrikeSharp.API.Modules.Utils.Vector(po.X + MathF.Cos(r) * dist, po.Y + MathF.Sin(r) * dist, po.Z + 300f), ppawn, true);
                if (!okLow || !okHigh) break;
                clear = dist;
            }
            c.MaxClear = clear;
            foreach (var p in PitchGrid(c.Power)) c.Pitches.Enqueue(p);
            Logger.LogInformation("[cal] на месте ({X:F0},{Y:F0},{Z:F0}) yaw={Y2} clear={C:F0}u бросков={N}", c.Stand.X, c.Stand.Y, c.Stand.Z, c.Yaw, clear, c.Pitches.Count);
            if (c.Pitches.Count < 4) { Logger.LogWarning("[cal] мало свободного места"); _cal = null; return; }
            c.NextAt = now;
            return;
        }
        if (c.Waiting)
        {
            if (now - c.StartedAt > 14f) { Logger.LogWarning("[cal] pitch {P} — граната не взорвалась за 14 с, пропуск", c.CurPitch); c.Waiting = false; c.NextAt = now + 0.5f; bot.Nades.Clear(); }
            return;
        }
        if (now < c.NextAt) return;
        if (c.Pitches.Count == 0)
        {
            // выбросы: приземлился на другом уровне или упёрся в конец свободной линии
            var good = c.Results.Where(r => r.stop < c.MaxClear - 60).Select(r => (r.pitch, r.stop)).ToList();
            var kept = _reflex.Calib.SetTable(c.Type, c.Power, good);
            var path = Path.Combine(Config.ProjectRoot, "data", "nade_calib.json");
            NadeModel.Save(path, _reflex.Calib);
            var tbl = _reflex.Calib.Table(c.Type, c.Power);
            Logger.LogInformation("[cal] DONE {T}:{P}: замеров={N} в таблице={K} диапазон {Lo:F0}..{Hi:F0}u -> {Path}", c.Type, c.Power, c.Results.Count, kept,
                tbl?.Min(x => x[1]) ?? 0, tbl?.Max(x => x[1]) ?? 0, path);
            _cal = null;
            if (_calChain.Count > 0) StartNextCal();
            return;
        }
        // выдать гранату (если нет), поставить пол-кость и бросок с явными yaw/pitch
        var designer = "weapon_" + NadeInfo.Designer(c.Type);
        if (ctrl.PlayerPawn.Value?.WeaponServices?.MyWeapons.Any(h => h.Value?.DesignerName == designer) != true) ctrl.GiveNamedItem(designer);
        c.CurPitch = c.Pitches.Dequeue();
        c.StartedAt = now; c.Waiting = true;
        _reflex.EnqueueNade(bot, new NadeCmd { To = c.BotId, Type = c.Type, Yaw = c.Yaw, Pitch = c.CurPitch, Power = c.Power }, now);
        Logger.LogInformation("[cal] бросок pitch={P}", c.CurPitch);
    }

    [ConsoleCommand("css_ailock", "Взять AI-ботов под контроль")]
    public void CmdLock(CCSPlayerController? player, CommandInfo cmd) { SyncBots(); cmd.ReplyToCommand($"[ai] под контролем: {_runner?.Bots.Count ?? 0}"); }

    [ConsoleCommand("css_aiunlock", "Вернуть ботов нативному AI")]
    public void CmdUnlock(CCSPlayerController? player, CommandInfo cmd) { _runner?.ReleaseAll(); cmd.ReplyToCommand("[ai] released"); }
}
