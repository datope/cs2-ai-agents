using System.Diagnostics;
using System.IO;
using System.Windows;

namespace Cs2AiLauncher;

public partial class App : Application
{
    private const string GameInfo = @"C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game\csgo\gameinfo.gi";

    protected override void OnStartup(StartupEventArgs e)
    {
        var elevated = e.Args.Any(a => a.Equals("--elevated", StringComparison.OrdinalIgnoreCase));
        if (!elevated && !CanWriteGameInfo())
        {
            try
            {
                var psi = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                };
                psi.ArgumentList.Add("--elevated");
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Для запуска сервера нужны права администратора: лаунчер должен записать gameinfo.gi в папке CS2.\n\n" + ex.Message,
                    "Нужны права администратора", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }

    private static bool CanWriteGameInfo()
    {
        try
        {
            if (!File.Exists(GameInfo)) return false;
            using var fs = File.Open(GameInfo, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            return true;
        }
        catch { return false; }
    }
}
