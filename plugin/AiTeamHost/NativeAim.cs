using System.Runtime.InteropServices;
using CounterStrikeSharp.API;

namespace AiTeamHost;

/// <summary>
/// Прямой вызов патченого экспорта BotController (patches/botcontroller-view-angles.patch):
///   int  BotController_SetViewAngles(int slot, float pitch, float yaw)
///   void BotController_ClearViewAngles(int slot)
/// Управляемый API BotController углов не знает, поэтому идём в нативную DLL напрямую (модуль уже загружен Metamod'ом).
/// </summary>
public static unsafe class NativeAim
{
    private static delegate* unmanaged[Cdecl]<int, float, float, int> _set;
    private static delegate* unmanaged[Cdecl]<int, void> _clear;

    public static bool Available => _set != null;
    public static string Error { get; private set; } = "";

    public static bool Init()
    {
        try
        {
            var path = Path.Combine(Server.GameDirectory, "csgo", "addons", "BotController", "bin", "win64", "BotController.dll");
            var handle = NativeLibrary.Load(path);          // уже загружена -> тот же модуль
            if (!NativeLibrary.TryGetExport(handle, "BotController_SetViewAngles", out var s) ||
                !NativeLibrary.TryGetExport(handle, "BotController_ClearViewAngles", out var c))
            {
                Error = "в BotController.dll нет экспорта SetViewAngles (нужна пересборка с патчем)";
                return false;
            }
            _set = (delegate* unmanaged[Cdecl]<int, float, float, int>)s;
            _clear = (delegate* unmanaged[Cdecl]<int, void>)c;
            return true;
        }
        catch (Exception ex) { Error = ex.Message; return false; }
    }

    /// <summary>pitch: + вниз, -вверх; yaw: градусы. true — принято.</summary>
    public static bool SetView(int slot, float pitch, float yaw) => _set != null && _set(slot, pitch, yaw) == 0;

    public static void ClearView(int slot) { if (_clear != null) _clear(slot); }
}
