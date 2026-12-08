using System.Numerics;

namespace AiTeamHost;

public static class AimMath
{
    public static float Norm(float a)
    {
        a %= 360f;
        if (a > 180f) a -= 360f;
        if (a < -180f) a += 360f;
        return a;
    }

    /// <summary>Углы взгляда из точки from в точку to: pitch + вниз (как в Source), yaw в градусах.</summary>
    public static (float pitch, float yaw) AnglesTo(Vector3 from, Vector3 to)
    {
        var d = to - from;
        var h = MathF.Sqrt(d.X * d.X + d.Y * d.Y);
        return (MathF.Atan2(-d.Z, h) * 180f / MathF.PI, MathF.Atan2(d.Y, d.X) * 180f / MathF.PI);
    }

    /// <summary>Угловая ошибка между двумя направлениями взгляда, градусы.</summary>
    public static float Error(float pitchA, float yawA, float pitchB, float yawB)
    {
        var dy = Norm(yawB - yawA); var dp = pitchB - pitchA;
        return MathF.Sqrt(dy * dy + dp * dp);
    }
}

/// <summary>
/// Человекоподобное наведение: экспоненциальное сглаживание (tau) с ограничением угловой скорости
/// + микро-джиттер. LLM сюда не лезет — это рефлекс.
/// </summary>
public sealed class AimState
{
    public float Pitch, Yaw;
    public bool Initialized;
    public float DesiredPitch, DesiredYaw;
    private float _jitterT;
    private float _jx, _jy;
    private static readonly Random Rng = new();

    public void Reset(float pitch, float yaw)
    {
        Pitch = pitch; Yaw = yaw; DesiredPitch = pitch; DesiredYaw = yaw; Initialized = true;
    }

    /// <param name="tauSec">постоянная времени сглаживания</param>
    /// <param name="maxDegPerSec">предел угловой скорости</param>
    /// <param name="jitterDeg">амплитуда микро-дрожания (при наведении на цель)</param>
    public void Step(float dt, float tauSec, float maxDegPerSec, float jitterDeg)
    {
        var dy = AimMath.Norm(DesiredYaw - Yaw);
        var dp = DesiredPitch - Pitch;
        var k = 1f - MathF.Exp(-dt / MathF.Max(0.005f, tauSec));
        var my = dy * k; var mp = dp * k;
        var lim = maxDegPerSec * dt;
        var len = MathF.Sqrt(my * my + mp * mp);
        if (len > lim && len > 1e-4f) { my *= lim / len; mp *= lim / len; }
        Yaw = AimMath.Norm(Yaw + my);
        Pitch = Math.Clamp(Pitch + mp, -89f, 89f);

        if (jitterDeg > 0f)
        {
            _jitterT -= dt;
            if (_jitterT <= 0f)
            {
                _jitterT = 0.06f + (float)Rng.NextDouble() * 0.08f;
                _jx = ((float)Rng.NextDouble() - 0.5f) * 2f * jitterDeg;
                _jy = ((float)Rng.NextDouble() - 0.5f) * 2f * jitterDeg;
            }
        }
        else { _jx = _jy = 0f; }
    }

    // медленно блуждающая ошибка прицела (человек "ведёт" цель неидеально); сама ошибка не учитывается при решении стрелять -> реальные промахи
    private float _biasT, _tbx, _tby, _bx, _by;

    /// <param name="biasDeg">размах ошибки, градусы (0 — выключено)</param>
    public void StepBias(float dt, float biasDeg)
    {
        if (biasDeg <= 0f) { _bx = _by = _tbx = _tby = 0f; return; }
        _biasT -= dt;
        if (_biasT <= 0f)
        {
            _biasT = 0.18f + (float)Rng.NextDouble() * 0.30f;
            _tbx = Gauss() * biasDeg; _tby = Gauss() * biasDeg * 0.8f;
        }
        var k = 1f - MathF.Exp(-dt / 0.12f);
        _bx += (_tbx - _bx) * k; _by += (_tby - _by) * k;
    }

    private static float Gauss()
    {
        var u1 = 1.0 - Rng.NextDouble(); var u2 = Rng.NextDouble();
        return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
    }

    /// <summary>Итоговые углы, которые уходят в движок (с дрожанием и ошибкой наведения).</summary>
    public (float pitch, float yaw) Output() => (Math.Clamp(Pitch + _jx + _bx, -89f, 89f), AimMath.Norm(Yaw + _jy + _by));

    /// <summary>Направление, куда реально полетит пуля (для проверки линии огня).</summary>
    public (float pitch, float yaw) Current => Output();
}
