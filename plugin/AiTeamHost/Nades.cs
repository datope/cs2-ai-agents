using System.Numerics;
using NumVec = System.Numerics.Vector3;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiTeamHost;

/// <summary>Команда на бросок (приходит от LLM-агента). Два режима: target (просто кинуть в место) и lineup (явные параметры).</summary>
public sealed class NadeCmd
{
    [JsonPropertyName("to")] public string To { get; set; } = "";
    /// <summary>smoke | flash | he | molly | decoy</summary>
    [JsonPropertyName("type")] public string Type { get; set; } = "smoke";
    /// <summary>Куда должна упасть граната (нода карты).</summary>
    [JsonPropertyName("target")] public string? Target { get; set; }
    /// <summary>Откуда бросать (нода). Нет — бросает оттуда, где стоит.</summary>
    [JsonPropertyName("from")] public string? From { get; set; }
    /// <summary>Только сложный режим: явный лайнап. Если заданы yaw/pitch — target игнорируется для наведения.</summary>
    [JsonPropertyName("yaw")] public float? Yaw { get; set; }
    [JsonPropertyName("pitch")] public float? Pitch { get; set; }
    /// <summary>Доворот/наклон в градусах относительно направления на target (нода-ориентир).</summary>
    [JsonPropertyName("turn")] public float? Turn { get; set; }
    [JsonPropertyName("tilt")] public float? Tilt { get; set; }
    /// <summary>full (ЛКМ) | mid (ЛКМ+ПКМ) | short (ПКМ)</summary>
    [JsonPropertyName("power")] public string Power { get; set; } = "full";
    [JsonPropertyName("jump")] public bool Jump { get; set; }
    [JsonPropertyName("run")] public bool Run { get; set; }
    [JsonPropertyName("turn_away")] public bool TurnAway { get; set; } = true;
    /// <summary>Для тестов/отладки: целевая точка координатами (вместо ноды).</summary>
    [JsonPropertyName("tx")] public float? Tx { get; set; }
    [JsonPropertyName("ty")] public float? Ty { get; set; }
    /// <summary>Для тестов: позиция броска координатами (вместо ноды from).</summary>
    [JsonPropertyName("sx")] public float? Sx { get; set; }
    [JsonPropertyName("sy")] public float? Sy { get; set; }
    [JsonPropertyName("sz")] public float? Sz { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }
}

public sealed class NadeJob
{
    public string Id = Guid.NewGuid().ToString("N")[..6];
    public NadeCmd Cmd = new();
    public float Created;
    public string Phase = "move";          // move -> equip -> aim -> throw -> done
    public int Relocations;                // сколько раз подходили ближе, потому что цель была вне дальности броска
    public float PhaseAt;
    public bool Pressed, JumpDone, Released;
    public float PressAt, ReleasedAt;
    public long Token;
    public NumVec? StandPos;
    public NumVec? TargetPos;
    public float UsedYaw, UsedPitch;
    public string Result = "";
}

public sealed class NadeResult
{
    public string Id = "";
    public string Bot = "";
    public string Type = "";
    public NumVec Landed;
    public NumVec? Target;
    public float ErrorUnits = -1;
    public float UsedPitch, UsedYaw;
    public float ThrowDist;
    public string Power = "full";
}

public static class NadeInfo
{
    public static string Designer(string type) => type switch
    {
        "smoke" => "smokegrenade", "flash" => "flashbang", "he" => "hegrenade",
        "molly" => "molotov", "decoy" => "decoy", _ => "smokegrenade",
    };

    /// <summary>defIndex для SwitchBotWeapon. Молотов у CT — incgrenade (48), у T — molotov (46); выбирается по наличию в инвентаре.</summary>
    public static int DefIndex(string designer) => designer switch
    {
        "flashbang" => 43, "hegrenade" => 44, "smokegrenade" => 45, "molotov" => 46, "decoy" => 47, "incgrenade" => 48, _ => 45,
    };

    public static string TypeFromDesigner(string d) => d switch
    {
        "smokegrenade" => "smoke", "flashbang" => "flash", "hegrenade" => "he",
        "molotov" or "incgrenade" => "molly", "decoy" => "decoy", _ => d,
    };

    public static bool IsGrenade(string d) => d is "smokegrenade" or "flashbang" or "hegrenade" or "molotov" or "incgrenade" or "decoy";
}

/// <summary>
/// Калибровка броска: ЭМПИРИЧЕСКИЕ таблицы «pitch -> где граната остановилась» по реальным броскам на сервере
/// (отдельно для каждого типа и силы: "smoke:full", "smoke:mid", "flash:full" ...). Формулы баллистики оказались неточны
/// (отскоки, качение, высота вылета), поэтому дальность берётся интерполяцией по измеренным точкам.
/// Таблица действует для ровного пола; для другого типа/силы без своей таблицы берётся таблица смока той же силы.
/// </summary>
public sealed class NadeCalib
{
    /// <summary>"тип:сила" -> точки [pitch, stop] по возрастанию pitch (дальность убывает с ростом pitch).</summary>
    [JsonPropertyName("tables")] public Dictionary<string, List<double[]>> Tables { get; set; } = new();

    public List<double[]>? Table(string type, string power)
    {
        if (Tables.TryGetValue($"{type}:{power}", out var t) && t.Count >= 3) return t;
        if (Tables.TryGetValue($"smoke:{power}", out var s) && s.Count >= 3) return s;
        return null;
    }

    public (double min, double max)? Range(string type, string power)
    {
        var t = Table(type, power);
        return t is null ? null : (t.Min(p => p[1]), t.Max(p => p[1]));
    }

    /// <summary>Pitch для остановки на dist (линейная интерполяция по таблице). null — вне измеренного диапазона/нет таблицы.</summary>
    public float? SolvePitch(string type, string power, double dist)
    {
        var t = Table(type, power);
        if (t is null) return null;
        for (var i = 0; i + 1 < t.Count; i++)
        {
            double p0 = t[i][0], d0 = t[i][1], p1 = t[i + 1][0], d1 = t[i + 1][1];
            if (d0 >= dist && dist >= d1)
            {
                var k = Math.Abs(d0 - d1) < 1e-6 ? 0 : (d0 - dist) / (d0 - d1);
                return (float)(p0 + (p1 - p0) * k);
            }
        }
        return null;
    }

    /// <summary>Кладёт измерения в таблицу: чистит выбросы (приземлились на другом уровне/упёрлись), делает дальность монотонной.</summary>
    public int SetTable(string type, string power, IEnumerable<(double pitch, double stop)> pts)
    {
        var sorted = pts.OrderBy(p => p.pitch).ToList();
        var outl = new List<double[]>();
        double lastStop = double.MaxValue;
        foreach (var (pitch, stop) in sorted)
        {
            if (stop >= lastStop - 5) continue;          // не убывает с ростом pitch — выброс (отскок/стена)
            outl.Add(new[] { pitch, stop });
            lastStop = stop;
        }
        if (outl.Count >= 3) Tables[$"{type}:{power}"] = outl;
        return outl.Count;
    }
}

public static class NadeModel
{
    public static NadeCalib Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<NadeCalib>(File.ReadAllText(path)) ?? new() : new(); }
        catch { return new(); }
    }

    public static void Save(string path, NadeCalib c) =>
        File.WriteAllText(path, JsonSerializer.Serialize(c, new JsonSerializerOptions { WriteIndented = true }));
}

/// <summary>Активные дымы: блокируют линию взгляда (радиус ~140 ед., ~18 с).</summary>
public static class Smokes
{
    public sealed record Vol(NumVec Pos, float Until, string Node);
    private static readonly List<Vol> _vols = new();
    public const float Radius = 140f;
    public const float Duration = 18f;

    public static IReadOnlyList<Vol> Active(float now)
    {
        lock (_vols) { _vols.RemoveAll(v => v.Until <= now); return _vols.ToList(); }
    }

    public static void Add(NumVec pos, float now, string node)
    {
        lock (_vols) _vols.Add(new Vol(pos, now + Duration, node));
    }

    public static void Clear() { lock (_vols) _vols.Clear(); }

    /// <summary>Пересекает ли отрезок a-b сферу какого-либо дыма.</summary>
    public static bool Blocks(NumVec a, NumVec b, float now)
    {
        var d = b - a; var len2 = d.LengthSquared();
        foreach (var v in Active(now))
        {
            var t = len2 < 1e-3f ? 0f : Math.Clamp(NumVec.Dot(v.Pos - a, d) / len2, 0f, 1f);
            if (NumVec.Distance(a + d * t, v.Pos) < Radius) return true;
        }
        return false;
    }
}
