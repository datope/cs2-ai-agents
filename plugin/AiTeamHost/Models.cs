using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiTeamHost;

// Контракт с brain/schemas.py. Ключи — lower_snake, как в pydantic.

public sealed class SnapScore { [JsonPropertyName("t")] public int T { get; set; } [JsonPropertyName("ct")] public int Ct { get; set; } }

public sealed class SnapBomb
{
    [JsonPropertyName("state")] public string State { get; set; } = "none";
    [JsonPropertyName("carrier")] public string? Carrier { get; set; }
    [JsonPropertyName("site")] public string? Site { get; set; }
    [JsonPropertyName("timer")] public float? Timer { get; set; }
    /// <summary>Где бомба: нода рядом (у упавшей / заложенной).</summary>
    [JsonPropertyName("node")] public string? Node { get; set; }
}

public sealed class SnapSeen
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "enemy";
    [JsonPropertyName("node")] public string Node { get; set; } = "";
    [JsonPropertyName("dist")] public int Dist { get; set; }
    [JsonPropertyName("weapon")] public string Weapon { get; set; } = "";
}

public sealed class SnapPlayer
{
    /// <summary>Враги, которых бот видит ПРЯМО СЕЙЧАС (поле зрения + луч без преград). Не ground truth.</summary>
    [JsonPropertyName("sees")] public List<SnapSeen> Sees { get; set; } = new();
    /// <summary>На какую ноду смотрит бот.</summary>
    [JsonPropertyName("facing")] public string Facing { get; set; } = "";
    [JsonPropertyName("engaged")] public bool Engaged { get; set; }
    [JsonPropertyName("kills")] public int Kills { get; set; }
    /// <summary>Смертей за матч (для табло и оценки «кто руинит»).</summary>
    [JsonPropertyName("deaths")] public int Deaths { get; set; }
    /// <summary>Гранаты в инвентаре: smoke / flash / he / molly / decoy.</summary>
    [JsonPropertyName("nades")] public List<string> Nades { get; set; } = new();
    /// <summary>Уже заказанные, но ещё не брошенные гранаты этого игрока ("smoke->a_cross").</summary>
    [JsonPropertyName("nade_queue")] public List<string> NadeQueue { get; set; } = new();
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "rifler";
    [JsonPropertyName("hp")] public int Hp { get; set; }
    [JsonPropertyName("armor")] public int Armor { get; set; }
    [JsonPropertyName("helmet")] public bool Helmet { get; set; }
    [JsonPropertyName("weapon")] public string Weapon { get; set; } = "";
    [JsonPropertyName("ammo")] public int Ammo { get; set; }
    [JsonPropertyName("money")] public int Money { get; set; }
    [JsonPropertyName("node")] public string Node { get; set; } = "";
    [JsonPropertyName("pos")] public float[]? Pos { get; set; }
    [JsonPropertyName("task")] public string? Task { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "idle";
    [JsonPropertyName("alive")] public bool Alive { get; set; } = true;
    // ---- инвентарь (в CS его видно: закупка, табло, спектатор) ----
    [JsonPropertyName("primary")] public string Primary { get; set; } = "";
    [JsonPropertyName("secondary")] public string Secondary { get; set; } = "";
    /// <summary>Гранаты по типам с количеством: {"smoke":1,"flash":2,"he":1,"molly":0}.</summary>
    [JsonPropertyName("grenades")] public Dictionary<string, int> Grenades { get; set; } = new();
    [JsonPropertyName("has_c4")] public bool HasC4 { get; set; }
    [JsonPropertyName("has_kit")] public bool HasKit { get; set; }
    [JsonPropertyName("reserve")] public int Reserve { get; set; }
    /// <summary>Расстояние до заложенной бомбы (−1 — не заложена).</summary>
    [JsonPropertyName("bomb_dist")] public int BombDist { get; set; } = -1;
}

public sealed class SnapTeam
{
    [JsonPropertyName("money")] public int Money { get; set; }
    [JsonPropertyName("alive")] public int Alive { get; set; }
    [JsonPropertyName("players")] public List<SnapPlayer> Players { get; set; } = new();
}

public sealed class SnapContact
{
    [JsonPropertyName("node")] public string Node { get; set; } = "";
    [JsonPropertyName("count")] public int Count { get; set; } = 1;
    [JsonPropertyName("age")] public float Age { get; set; }
    [JsonPropertyName("confidence")] public float Confidence { get; set; } = 1f;
    [JsonPropertyName("by")] public string? By { get; set; }
    /// <summary>seen — реально видели, heard — только слышали (позиция неточная).</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "seen";
}

public sealed class SnapKnowledge
{
    [JsonPropertyName("contacts")] public List<SnapContact> Contacts { get; set; } = new();
    [JsonPropertyName("control")] public Dictionary<string, string> Control { get; set; } = new();
}

public sealed class SnapEvent
{
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("by")] public string? By { get; set; }
    [JsonPropertyName("node")] public string? Node { get; set; }
    [JsonPropertyName("count")] public int? Count { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
}

public sealed class SnapSmoke
{
    [JsonPropertyName("node")] public string Node { get; set; } = "";
    [JsonPropertyName("age")] public float Age { get; set; }
}

public sealed class Snapshot
{
    [JsonPropertyName("round_serial")] public int RoundSerial { get; set; }
    /// <summary>Активные дымы (видны всем): где и сколько секунд назад появились.</summary>
    [JsonPropertyName("smokes")] public List<SnapSmoke> Smokes { get; set; } = new();
    [JsonPropertyName("tick")] public int Tick { get; set; }
    [JsonPropertyName("round")] public int Round { get; set; } = 1;
    [JsonPropertyName("phase")] public string Phase { get; set; } = "freeze";
    [JsonPropertyName("time")] public float Time { get; set; }
    [JsonPropertyName("time_left")] public float? TimeLeft { get; set; }
    [JsonPropertyName("side")] public string Side { get; set; } = "T";
    [JsonPropertyName("score")] public SnapScore Score { get; set; } = new();
    [JsonPropertyName("bomb")] public SnapBomb Bomb { get; set; } = new();
    [JsonPropertyName("team")] public SnapTeam Team { get; set; } = new();
    [JsonPropertyName("knowledge")] public SnapKnowledge Knowledge { get; set; } = new();
    [JsonPropertyName("events")] public List<SnapEvent> Events { get; set; } = new();
    /// <summary>Сколько врагов живо (в CS это видно на HUD/табло); -1 — неизвестно.</summary>
    [JsonPropertyName("enemies_alive")] public int EnemiesAlive { get; set; } = -1;
    [JsonPropertyName("max_rounds")] public int MaxRounds { get; set; }
    /// <summary>Сколько раундов осталось сыграть, включая текущий.</summary>
    [JsonPropertyName("rounds_left")] public int RoundsLeft { get; set; }
    [JsonPropertyName("last_round_first_half")] public bool? LastRoundFirstHalf { get; set; }
    [JsonPropertyName("loss_ends_match")] public bool? LossEndsMatch { get; set; }
}

public sealed class PlanStrat
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("site")] public string Site { get; set; } = "split";
    [JsonPropertyName("execute_at")] public float? ExecuteAt { get; set; }
    [JsonPropertyName("style")] public string Style { get; set; } = "default";
}

public sealed class PlanOrder
{
    [JsonPropertyName("to")] public string To { get; set; } = "";
    [JsonPropertyName("intent")] public string Intent { get; set; } = "hold";
    [JsonPropertyName("node")] public string Node { get; set; } = "";
    [JsonPropertyName("watch")] public List<string> Watch { get; set; } = new();
    [JsonPropertyName("look")] public string? Look { get; set; }      // форсированный взгляд на ноду
    [JsonPropertyName("deadline")] public float? Deadline { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }
    [JsonPropertyName("constraint")] public string? Constraint { get; set; }
    /// <summary>Тихая ходьба до ноды приказа (медленнее, тише шаги).</summary>
    [JsonPropertyName("walk")] public bool Walk { get; set; }
}

public sealed class Plan
{
    [JsonPropertyName("round_serial")] public int RoundSerial { get; set; }
    [JsonPropertyName("round")] public int Round { get; set; }
    [JsonPropertyName("buy")] public string Buy { get; set; } = "full";
    [JsonPropertyName("strat")] public PlanStrat Strat { get; set; } = new();
    [JsonPropertyName("orders")] public List<PlanOrder> Orders { get; set; } = new();
    [JsonPropertyName("say")] public string Say { get; set; } = "";
    /// <summary>true — корректировка в ходе раунда (audible): закуп не трогаем, меняем только перечисленных.</summary>
    [JsonPropertyName("update")] public bool Update { get; set; }
    /// <summary>Кто говорит (id бота), если это реплика/решение одного агента.</summary>
    [JsonPropertyName("speaker")] public string Speaker { get; set; } = "";
    [JsonPropertyName("to")] public string To { get; set; } = "all";
    /// <summary>Команды на бросок гранат (от агента): рефлекс сам идёт, достаёт, наводится и бросает.</summary>
    [JsonPropertyName("nades")] public List<NadeCmd> Nades { get; set; } = new();
    /// <summary>Просьба конкретному напарнику ("кинь смок на X"): плагин-хаб пересылает её адресату вместе с репликой.</summary>
    [JsonPropertyName("ask")] public PlanAsk? Ask { get; set; }
    /// <summary>Собственный закуп агента (на freeze): список предметов — плагин покупает их этому боту.</summary>
    [JsonPropertyName("buy_items")] public List<string> BuyItems { get; set; } = new();
}

public sealed class PlanAsk
{
    [JsonPropertyName("to")] public string To { get; set; } = "";
    [JsonPropertyName("what")] public string What { get; set; } = "";
    [JsonPropertyName("where")] public string? Where { get; set; }
}

public sealed class Envelope<T>
{
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("data")] public T? Data { get; set; }
}

public static class Json
{
    public static readonly JsonSerializerOptions Opts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
    };
}
