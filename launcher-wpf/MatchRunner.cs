using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cs2AiLauncher;

public sealed class MatchRunner
{
    private static readonly string Cs2Game =
        Environment.GetEnvironmentVariable("CS2_GAME_DIR") is { Length: > 0 } envDir
            ? envDir
            : @"C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game";
    private const int ServerPort = 27016;

    private readonly string _root;
    private readonly string _logs;
    private string _python;
    private readonly List<Process> _agents = new();
    private Process? _server;
    private readonly object _fileLock = new();

    public string RootDir => _root;
    public event Action<string>? Log;
    public event Action<string>? Status;

    public MatchRunner()
    {
        _root = FindRoot();
        _logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(_logs);
        _python = FindPython(_root);
        try
        {
            var id = WindowsIdentity.GetCurrent();
            D($"user={id.Name} admin={new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator)}");
            foreach (var g in id.Groups) D($"group={g.Value}");
            var gi = Path.Combine(Cs2Game, "csgo", "gameinfo.gi");
            try
            {
                using var fs = File.Open(gi, FileMode.Open, FileAccess.Write, FileShare.None);
                D("probe gameinfo write: OK");
            }
            catch (Exception ex) { D($"probe gameinfo write: {ex.GetType().Name}: {ex.Message}"); }
        }
        catch (Exception ex) { D("identity: " + ex.Message); }
        try { RestoreLaunchOptions(); } catch { }
    }

    public string Root => _root;

    /// <summary>Если прошлый запуск упал и оставил gameinfo в серверном режиме — вернуть клиентский.</summary>
    public void EnsureClientGameInfo()
    {
        try { SetGameInfo("client"); }
        catch (Exception ex) { L("gameinfo reset: " + ex.Message); }
    }

    public async Task StartAsync(int n, string side, string leftProvider, string rightProvider, bool mirror, bool autoClient,
                                 bool manualBots, float spread, float reaction, float recoil, CancellationToken ct)
    {
        if (IsCs2ClientRunning()) throw new InvalidOperationException("CS2 запущен. Закрой клиент — он держит gameinfo.gi.");
        await Task.Run(() =>
        {
            EnsurePythonReady(ct);
            StartMatch(n, side, leftProvider, rightProvider, mirror, autoClient, manualBots, spread, reaction, recoil, ct);
        }, ct);
    }

    public void Stop()
    {
        try { if (_server is { HasExited: false }) _server.Kill(true); } catch { }
        foreach (var a in _agents)
            try { if (!a.HasExited) a.Kill(true); } catch { }
        _agents.Clear();
        _server = null;
        Thread.Sleep(700);
        try { SetGameInfo("client"); } catch { }
        try { RestoreLaunchOptions(); } catch { }
    }

    private void EnsurePythonReady(CancellationToken ct)
    {
        // Если .env ещё не создан — создадим из .env.example, чтобы новичку не ловить лишних ошибок
        var envPath = Path.Combine(_root, ".env");
        var envExample = Path.Combine(_root, ".env.example");
        if (!File.Exists(envPath) && File.Exists(envExample))
        {
            try
            {
                File.Copy(envExample, envPath, false);
                L("создан .env из .env.example (впиши туда свои ключи для API-провайдеров)");
            }
            catch { }
        }

        _python = FindPython(_root);
        if (File.Exists(_python) && HasBrainDeps(_python))
            return;

        var venvPy = Path.Combine(_root, ".venv", "Scripts", "python.exe");
        if (!File.Exists(venvPy))
        {
            var sysPy = FindSystemPython();
            if (string.IsNullOrWhiteSpace(sysPy) || !File.Exists(sysPy))
                throw new FileNotFoundException(
                    "На компьютере не найден Python 3.11+. Установи Python с python.org (с галочкой Add Python to PATH) и перезапусти лаунчер.");

            S("Первый запуск: создаю .venv...");
            L($"первый запуск: создаю виртуальное окружение .venv через {sysPy}...");
            RunTool(sysPy, new[] { "-m", "venv", Path.Combine(_root, ".venv") }, ct);
        }

        if (!File.Exists(venvPy))
            throw new FileNotFoundException("Не удалось создать .venv\\Scripts\\python.exe", venvPy);

        if (!HasBrainDeps(venvPy))
        {
            var req = Path.Combine(_root, "requirements.txt");
            if (!File.Exists(req))
                throw new FileNotFoundException("Не найден requirements.txt", req);

            S("Первый запуск: ставлю зависимости Python (~30–60 с)...");
            L("ставлю Python-зависимости из requirements.txt (один раз при первом запуске)...");
            RunTool(venvPy, new[] { "-m", "pip", "install", "--disable-pip-version-check", "-r", req }, ct);
        }

        _python = venvPy;
        L("Python-окружение готово: " + _python);
    }

    private bool HasBrainDeps(string py)
    {
        try
        {
            var psi = new ProcessStartInfo(py)
            {
                WorkingDirectory = _root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import fastapi, uvicorn, pydantic, httpx, websockets, dotenv, openai, numpy, piper");
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(15000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private void RunTool(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = _root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = new Process { StartInfo = psi };
        var tail = new StringBuilder();
        p.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            D("[setup] " + e.Data);
            if (e.Data.StartsWith("Collecting ", StringComparison.Ordinal) ||
                e.Data.StartsWith("Successfully installed", StringComparison.Ordinal))
                L("  " + e.Data);
        };
        p.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            D("[setup-err] " + e.Data);
            lock (tail) { if (tail.Length < 1200) tail.AppendLine(e.Data); }
        };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        while (!p.WaitForExit(250))
        {
            if (ct.IsCancellationRequested)
            {
                try { p.Kill(true); } catch { }
                ct.ThrowIfCancellationRequested();
            }
        }
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new Exception($"Ошибка настройки Python (код {p.ExitCode}): {tail.ToString().Trim()}");
    }

    private static string? FindSystemPython()
    {
        var envPy = Environment.GetEnvironmentVariable("PYTHON_EXE");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy)) return envPy;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "python.exe");
                if (File.Exists(candidate) && !candidate.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }
            catch { }
        }

        // Стандартные папки установки Python на Windows (даже если не добавлен в PATH)
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new[] { Path.Combine(localApp, "Programs", "Python"), @"C:\" };
        foreach (var r in roots)
        {
            if (!Directory.Exists(r)) continue;
            try
            {
                foreach (var d in Directory.GetDirectories(r, "Python3*").OrderByDescending(x => x))
                {
                    var exe = Path.Combine(d, "python.exe");
                    if (File.Exists(exe)) return exe;
                }
            }
            catch { }
        }

        // Последний шанс: Windows py launcher (`py -3`)
        try
        {
            var psi = new ProcessStartInfo("py")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-3");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import sys; print(sys.executable)");
            using var p = Process.Start(psi);
            if (p != null)
            {
                var outp = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(5000);
                if (p.ExitCode == 0 && File.Exists(outp)) return outp;
            }
        }
        catch { }
        return null;
    }

    private static string FindPython(string root)
    {
        var envPy = Environment.GetEnvironmentVariable("PYTHON_EXE");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy)) return envPy;

        foreach (var rel in new[] { Path.Combine(".venv", "Scripts", "python.exe"), Path.Combine("venv", "Scripts", "python.exe") })
        {
            var candidate = Path.Combine(root, rel);
            if (File.Exists(candidate)) return candidate;
        }
        return FindSystemPython() ?? Path.Combine(root, ".venv", "Scripts", "python.exe");
    }

    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "brain", "main.py")))
                return d.FullName;
        for (var d = new DirectoryInfo(Environment.CurrentDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "brain", "main.py")))
                return d.FullName;
        return Environment.CurrentDirectory;
    }

    private void L(string text) => Log?.Invoke(text);
    private void S(string text) => Status?.Invoke(text);

    // ---- провайдеры: DeepSeek (свой API), Grok (Cursor SDK) и Gemini (Antigravity) ----
    // Сторона жёстко определяет плагин и порты мозгов: T -> AiTeamHost (8771..), CT -> AiTeamHostCT (8781..).
    private static string PluginFor(string side) => side == "T" ? "AiTeamHost" : "AiTeamHostCT";
    private static int PortFor(string side) => side == "T" ? 8771 : 8781;

    /// <summary>PROVIDER для brain.main, TEAM_PROFILE (наборы личностей) и ники ботов для плагина этой стороны.</summary>
    private static (string provider, string profile, string[] names) ProviderPack(string key) => key switch
    {
        "claude" => ("cursor-claude", "claude", new[] { "CD Dario", "CD Daniela", "CD Jared", "CD Jack", "CD Chris" }),
        "gpt" => ("codex", "gpt", new[] { "GPT Sam", "GPT Greg", "GPT Jakub", "GPT Mark", "GPT Brad" }),
        "grok" => ("cursor", "grok", new[] { "XAI Elon", "XAI Igor", "XAI Tony", "XAI Greg", "XAI Toby" }),
        "gemini" => ("antigravity", "gemini", new[] { "GEM Sundar", "GEM Demis", "GEM Jeff", "GEM Sanjay", "GEM Oriol" }),
        "gemini-cursor" => ("cursor-gemini", "gemini", new[] { "GEM Sundar", "GEM Demis", "GEM Jeff", "GEM Sanjay", "GEM Oriol" }),
        "deepseek-harness" => ("deepseek-harness", "deepseek", new[] { "DS Liang", "DS Li", "DS Wang", "DS Zhang", "DS Liu" }),
        _ => ("deepseek", "deepseek", new[] { "DS Liang", "DS Li", "DS Wang", "DS Zhang", "DS Liu" }),
    };

    /// <summary>Имя провайдера для лога.</summary>
    private static string ProviderLabel(string key) => key switch
    {
        "claude" or "cursor-claude" => "Claude (Cursor SDK)",
        "gpt" or "codex" => "ChatGPT (Codex CLI)",
        "grok" => "Grok (Cursor SDK)",
        "gemini" or "antigravity" => "Gemini 4 Hydrogen (Antigravity)",
        "gemini-cursor" or "cursor-gemini" => "Gemini 4 Hydrogen (Cursor SDK)",
        "deepseek-harness" => "DeepSeek (Harness CLI)",
        _ => "DeepSeek (API)",
    };

    private void StartMatch(int n, string side, string leftProvider, string rightProvider, bool mirror, bool autoClient,
                            bool manualBots, float spread, float reaction, float recoil, CancellationToken ct)
    {
        var left = ProviderPack(leftProvider);
        var rightSide = side == "T" ? "CT" : "T";
        var right = ProviderPack(rightProvider);
        S("НЕ ОТКРЫВАЙ CS2 — идёт запуск");
        L($"=== {n} {ProviderLabel(leftProvider)} ({side}) против " +
          $"{(mirror ? n + " " + ProviderLabel(rightProvider) + " (" + rightSide + ")" : n + " нативных ботов")} ===");
        KillExisting();
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watcher = Task.Run(() => WatchClients(watchCts.Token));
        try
        {
            EnsureClientGameInfo();
            ct.ThrowIfCancellationRequested();

            SetGameInfo("server");
            var botQuota = n * 2;
            ConfigureBotNames(side, leftProvider, mirror ? rightSide : null, rightProvider, botQuota, manualBots, spread, reaction, recoil);
            ct.ThrowIfCancellationRequested();

            StartAgents(n, side, PortFor(side), left.provider, left.profile);
            if (mirror) StartAgents(n, rightSide, PortFor(rightSide), right.provider, right.profile);
            WaitHealth(n, PortFor(side), ct);
            if (mirror) WaitHealth(n, PortFor(rightSide), ct);
            ct.ThrowIfCancellationRequested();

            StartServer(ct);
            SetGameInfo("client");

            Thread.Sleep(3000);
            var commands = new List<string>
            {
                "bh_identity_mode 0",
                "sv_alltalk 1", "sv_full_alltalk 1", "sv_talk_enemy_dead 1", "sv_talk_enemy_living 1",
                "mp_forcecamera 0", "mp_autoteambalance 0", "mp_limitteams 0", "mp_solid_teammates 0",
                "mp_freezetime 15",
                "bot_kick",
            };
            if (manualBots)
            {
                commands.Add("bot_quota 0");
                L("боты вручную: в консоли CS2 — css_aibots 1 (старт) или css_aibots 0 (кик)");
            }
            else
            {
                commands.Add("bot_quota_mode normal");
                commands.Add($"bot_quota {botQuota}");
            }
            if (!mirror)
            {
                // вторая сторона — нативные боты: плагин этой стороны выгружаем
                commands.Add($"css_plugins unload {PluginFor(rightSide)}");
            }
            if (!manualBots)
            {
                commands.Add("mp_warmup_end");
                commands.Add("mp_restartgame 1");
            }
            SendServerCommands(commands.ToArray());

            S("Матч запущен");
            // Клиент больше не помеха: снимаем вотчер (он убивает любой cs2, кроме нашего сервера), иначе он
            // прибьёт CS2, которую мы сейчас запускаем. gameinfo к этому моменту уже возвращён в клиентский режим.
            watchCts.Cancel();
            try { watcher.Wait(1500); } catch { }
            if (autoClient) LaunchClient();
            L(manualBots
                ? $"ГОТОВО. connect 127.0.0.1:{ServerPort} · затем css_aibots 1"
                : $"ГОТОВО. В консоли CS2: connect 127.0.0.1:{ServerPort}");
        }
        finally
        {
            watchCts.Cancel();
            try { watcher.Wait(1500); } catch { }
        }
    }

    /// <summary>
    /// Автозаход: открываем steam://connect/&lt;ip:port&gt; — Steam сам запускает CS2 (если не запущен) и подключает к серверу.
    /// </summary>
    private void LaunchClient()
    {
        var addr = $"127.0.0.1:{ServerPort}";
        try
        {
            WriteConnectCfg(addr);
            Process.Start(new ProcessStartInfo
            {
                FileName = $"steam://connect/{addr}",
                UseShellExecute = true,
            });
            L($"автозаход CS2: steam://connect/{addr}");
            S("CS2 запускается и заходит на сервер…");
        }
        catch (Exception ex)
        {
            L("CS2 не запустился: " + ex.Message);
            L($"зайди вручную: connect {addr}");
        }
    }

    private void WriteConnectCfg(string addr)
    {
        var path = Path.Combine(Cs2Game, "csgo", "cfg", "ai_connect.cfg");
        File.WriteAllText(path, $"connect {addr}{Environment.NewLine}", new UTF8Encoding(false));
    }

    private string LaunchOptBackupPath => Path.Combine(_logs, "cs2-launch-options.bak");

    /// <summary>Вписывает +connect в LaunchOptions приложения 730. Старое значение лежит в bak, Stop его возвращает.</summary>
    private void SetConnectLaunchOption(string opt)
    {
        var path = FindLocalConfig();
        if (path is null) throw new FileNotFoundException("localconfig.vdf");
        var text = File.ReadAllText(path);
        if (!TryFindAppBlock(text, "730", out var brace, out var end))
            throw new InvalidDataException("блок apps/730 в localconfig.vdf не найден");

        var body = text.Substring(brace, end - brace + 1);
        var keyAt = body.IndexOf("\"LaunchOptions\"", StringComparison.Ordinal);
        string? previous = null;
        var inserted = keyAt < 0;
        if (!inserted)
        {
            previous = ReadVdfValue(body, keyAt + "\"LaunchOptions\"".Length);
            if (previous != null && previous.Contains("+connect 127.0.0.1:", StringComparison.Ordinal))
            {
                L("в параметрах запуска connect уже есть");
                return;
            }
            var updated = string.IsNullOrWhiteSpace(previous) ? opt : previous + " " + opt;
            body = ReplaceVdfValue(body, keyAt + "\"LaunchOptions\"".Length, updated);
        }
        else
        {
            body = body.Insert(1, $"\n\t\t\t\t\t\t\"LaunchOptions\"\t\t\"{opt}\"");
        }

        text = text.Remove(brace, end - brace + 1).Insert(brace, body);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        File.WriteAllLines(LaunchOptBackupPath, new[] { path, inserted ? "inserted" : "replaced", previous ?? "" });
        L(inserted ? "в параметры запуска CS2 добавлен +connect" : "к параметрам запуска CS2 дописан +connect");
    }

    private void RestoreLaunchOptions()
    {
        try
        {
            var cfg = Path.Combine(Cs2Game, "csgo", "cfg", "ai_connect.cfg");
            if (File.Exists(cfg)) File.Delete(cfg);
        }
        catch { }

        if (!File.Exists(LaunchOptBackupPath)) return;
        var lines = File.ReadAllLines(LaunchOptBackupPath);
        File.Delete(LaunchOptBackupPath);
        if (lines.Length < 2) return;
        var path = lines[0];
        if (!File.Exists(path)) return;
        var text = File.ReadAllText(path);
        if (!TryFindAppBlock(text, "730", out var brace, out var end)) return;
        var body = text.Substring(brace, end - brace + 1);
        var keyAt = body.IndexOf("\"LaunchOptions\"", StringComparison.Ordinal);
        if (keyAt < 0) return;

        if (lines[1] == "inserted")
        {
            var lineStart = body.LastIndexOf('\n', keyAt);
            var lineEnd = body.IndexOf('\n', keyAt);
            if (lineStart >= 0 && lineEnd > lineStart) body = body.Remove(lineStart, lineEnd - lineStart);
        }
        else
        {
            var previous = lines.Length > 2 ? lines[2] : "";
            body = ReplaceVdfValue(body, keyAt + "\"LaunchOptions\"".Length, previous);
        }
        text = text.Remove(brace, end - brace + 1).Insert(brace, body);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        L("параметры запуска CS2 возвращены");
    }

    private static string? FindLocalConfig()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "userdata");
        if (!Directory.Exists(root)) return null;
        string? best = null;
        var bestPlay = 0L;
        foreach (var dir in Directory.GetDirectories(root))
        {
            var cfg = Path.Combine(dir, "config", "localconfig.vdf");
            if (!File.Exists(cfg)) continue;
            var text = File.ReadAllText(cfg);
            if (!TryFindAppBlock(text, "730", out var brace, out var end)) continue;
            var body = text.Substring(brace, Math.Min(end - brace, 800));
            var at = body.IndexOf("\"LastPlayed\"", StringComparison.Ordinal);
            long played = 0;
            if (at >= 0)
            {
                var val = ReadVdfValue(body, at + "\"LastPlayed\"".Length);
                long.TryParse(val, out played);
            }
            if (played >= bestPlay) { bestPlay = played; best = cfg; }
        }
        return best;
    }

    /// <summary>Блок "id" { ... } внутри "apps", тот где есть LastPlayed (не CDN).</summary>
    private static bool TryFindAppBlock(string text, string appId, out int brace, out int end)
    {
        brace = end = -1;
        var apps = text.IndexOf("\"apps\"", StringComparison.Ordinal);
        if (apps < 0) return false;
        var needle = "\"" + appId + "\"";
        var idx = apps;
        while ((idx = text.IndexOf(needle, idx + needle.Length, StringComparison.Ordinal)) >= 0)
        {
            var b = text.IndexOf('{', idx);
            if (b < 0 || b - idx > 32) continue;
            var e = MatchBrace(text, b);
            if (e < 0) continue;
            if (text.Substring(b, e - b).Contains("\"LastPlayed\"", StringComparison.Ordinal))
            {
                brace = b; end = e; return true;
            }
        }
        return false;
    }

    private static int MatchBrace(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}') { depth--; if (depth == 0) return i; }
        }
        return -1;
    }

    private static string? ReadVdfValue(string text, int afterKey)
    {
        var q1 = text.IndexOf('"', afterKey);
        if (q1 < 0) return null;
        var q2 = text.IndexOf('"', q1 + 1);
        if (q2 < 0) return null;
        return text.Substring(q1 + 1, q2 - q1 - 1);
    }

    private static string ReplaceVdfValue(string text, int afterKey, string value)
    {
        var q1 = text.IndexOf('"', afterKey);
        var q2 = q1 < 0 ? -1 : text.IndexOf('"', q1 + 1);
        if (q1 < 0 || q2 < 0) return text;
        return text.Remove(q1 + 1, q2 - q1 - 1).Insert(q1 + 1, value);
    }

    private static string? FindSteam()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (k?.GetValue("SteamExe") is string exe && File.Exists(exe)) return exe;
        }
        catch { }
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            if (k?.GetValue("InstallPath") is string dir)
            {
                var exe = Path.Combine(dir, "steam.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        catch { }
        foreach (var p in new[] { @"C:\Program Files (x86)\Steam\steam.exe", @"C:\Program Files\Steam\steam.exe" })
            if (File.Exists(p)) return p;
        return null;
    }

    private static (string avatar, string avatarLead) AvatarsFor(string key) => key switch
    {
        "claude" => ("claude.png", "claude_captain.png"),
        "gpt" => ("gpt.png", "gpt_captain.png"),
        "grok" => ("grok.png", "grok_red.png"),
        "gemini" or "gemini-cursor" => ("gemini.png", "gemini_red.png"),
        _ => ("deepseek.png", "deepseek_red.png"),
    };

    /// <summary>Перед стартом сервера прописывает ники ботов и аватарки в конфиг того плагина, который будет играть за эту сторону.</summary>
    private void ConfigureBotNames(string side, string leftProvider, string? rightSide, string rightProvider,
                                   int botQuota, bool manualBots, float spread, float reaction, float recoil)
    {
        var leftAv = AvatarsFor(leftProvider);
        WritePluginNames(PluginFor(side), ProviderPack(leftProvider).names, leftAv.avatar, leftAv.avatarLead, botQuota, manualBots, spread, reaction, recoil);
        if (rightSide is not null)
        {
            var rightAv = AvatarsFor(rightProvider);
            WritePluginNames(PluginFor(rightSide), ProviderPack(rightProvider).names, rightAv.avatar, rightAv.avatarLead, botQuota, manualBots, spread, reaction, recoil);
        }
    }

    private void WritePluginNames(string plugin, string[] names, string avatar, string avatarLead, int botQuota, bool manualBots,
                                  float spread, float reaction, float recoil)
    {
        try
        {
            var dir = Path.Combine(Cs2Game, "csgo", "addons", "counterstrikesharp", "configs", "plugins", plugin);
            Directory.CreateDirectory(dir);
            var cfg = Path.Combine(dir, plugin + ".json");
            JsonObject obj;
            if (File.Exists(cfg))
                obj = JsonNode.Parse(File.ReadAllText(cfg))?.AsObject() ?? new JsonObject();
            else
                obj = new JsonObject { ["ConfigVersion"] = 1 };
            obj["ProjectRoot"] = _root;
            var arr = new JsonArray();
            foreach (var name in names) arr.Add(name);
            obj["BotNames"] = arr;
            obj["Avatar"] = avatar;
            obj["AvatarLead"] = avatarLead;
            obj["BotQuota"] = botQuota;
            obj["ManualBots"] = manualBots;
            obj["Spread"] = Math.Clamp(spread, 0f, 1f);
            obj["Reaction"] = Math.Clamp(reaction, 0f, 1f);
            obj["Recoil"] = Math.Clamp(recoil, 0f, 1f);
            obj.Remove("HeadshotChance");
            obj.Remove("AimJitterDeg");
            obj.Remove("AimBiasDeg");
            obj.Remove("ReactionMs");
            obj.Remove("RecoilDegPerShot");
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                obj.WriteTo(writer);
            }
            File.WriteAllBytes(cfg, ms.ToArray());
            D($"WritePluginNames({plugin}): ok names=[{string.Join(",", names)}] avatar={avatar}/{avatarLead}");
            L($"конфиг {plugin}: рефлекс spread={spread:P0} react={reaction:P0} recoil={recoil:P0}");
        }
        catch (Exception ex) { D($"WritePluginNames({plugin}) ERR: {ex}"); L($"конфиг {plugin}: {ex.Message}"); }
    }

    /// <summary>Если CS2 открывают во время старта — закрываем, иначе клиент поймает серверный gameinfo и упадёт.</summary>
    private void WatchClients(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("cs2"))
                {
                    if (_server != null && p.Id == _server.Id) continue;
                    try
                    {
                        p.Kill(true);
                        L("CS2 был открыт во время старта — закрыл. Запусти после «Матч запущен».");
                    }
                    catch { }
                }
            }
            catch { }
            try { Task.Delay(250, ct).Wait(ct); } catch { return; }
        }
    }

    private void SetGameInfo(string mode)
    {
        var gi = Path.Combine(Cs2Game, "csgo", "gameinfo.gi");
        var bak = gi + ".bak-before-metamod";
        D($"SetGameInfo({mode}) gi={gi} bak={bak} giExists={File.Exists(gi)} bakExists={File.Exists(bak)}");
        if (!File.Exists(bak))
        {
            if (File.ReadAllText(gi).Contains("csgo/addons/metamod"))
                throw new Exception("gameinfo.gi уже пропатчен, а чистого бэкапа нет");
            File.Copy(gi, bak, true);
        }

        if (mode == "client")
        {
            CopyWithRetry(bak, gi);
            L("gameinfo -> client");
            return;
        }

        var text = File.ReadAllText(bak);
        var patched = Regex.Replace(text,
            @"(\r?\n)(\s*)(Game_LowViolence\s+csgo_lv[^\r\n]*)(\r?\n)",
            "$1$2$3$4$2Game\t\t\t\tcsgo/addons/metamod$4");
        if (patched == text) throw new Exception("Game_LowViolence line not found in gameinfo.gi");
        WriteWithRetry(gi, patched);
        L("gameinfo -> server");
    }

    private void CopyWithRetry(string from, string to)
    {
        for (var i = 0; i < 40; i++)
        {
            try { File.Copy(from, to, true); D($"copy ok after {i}"); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                D($"copy attempt {i}: {ex.GetType().Name}: {ex.Message}");
                Thread.Sleep(250);
            }
        }
        throw new IOException($"не удалось записать {to} (файл занят)");
    }

    private void WriteWithRetry(string path, string text)
    {
        for (var i = 0; i < 40; i++)
        {
            try { File.WriteAllText(path, text, new UTF8Encoding(false)); D($"write ok after {i}"); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                D($"write attempt {i}: {ex.GetType().Name}: {ex.Message}");
                Thread.Sleep(250);
            }
        }
        throw new IOException($"не удалось записать {path} (файл занят)");
    }

    private void D(string text)
    {
        try { File.AppendAllText(Path.Combine(_logs, "launcher-debug.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {text}{Environment.NewLine}", Encoding.UTF8); }
        catch { }
    }

    private void StartAgents(int n, string side, int basePort, string provider, string profile)
    {
        L($"запускаю {n} агентов {ProviderLabel(provider)} ({side}, порты {basePort}..{basePort + n - 1})...");
        for (var i = 1; i <= n; i++)
        {
            var psi = new ProcessStartInfo(_python)
            {
                WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-X"); psi.ArgumentList.Add("utf8");
            psi.ArgumentList.Add("-m"); psi.ArgumentList.Add("uvicorn");
            psi.ArgumentList.Add("brain.main:app");
            psi.ArgumentList.Add("--host"); psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("--port"); psi.ArgumentList.Add((basePort + i - 1).ToString());
            psi.Environment["AGENT_ID"] = $"b{i}";
            psi.Environment["TEAM_SIDE"] = side;
            psi.Environment["TEAM_PROFILE"] = profile;
            psi.Environment["PROVIDER"] = provider;
            psi.Environment["VOICE"] = "on";
            psi.Environment["VOICE_OUT"] = "game";

            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var tag = $"{side}_b{i}";
            p.OutputDataReceived += (_, e) => { if (e.Data != null) AppendFile($"agent_{tag}.out", e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) AppendFile($"agent_{tag}.err", e.Data); };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _agents.Add(p);
        }
    }

    private void WaitHealth(int n, int basePort, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (var i = 1; i <= n; i++)
        {
            var ok = false;
            for (var t = 0; t < 40 && !ok; t++)
            {
                ct.ThrowIfCancellationRequested();
                try { ok = http.GetStringAsync($"http://127.0.0.1:{basePort + i - 1}/health").GetAwaiter().GetResult().Contains("\"ok\":true"); }
                catch { Thread.Sleep(250); }
            }
            L($"b{i}: {(ok ? "агент жив" : "не ответил, продолжаю")}");
        }
    }

    private void StartServer(CancellationToken ct)
    {
        L("запускаю dedicated server...");
        var exe = Path.Combine(Cs2Game, "bin", "win64", "cs2.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("cs2.exe не найден", exe);

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in new[]
                 {
                     "-dedicated", "-insecure", "-allow_third_party_software", "-condebug", "-usercon",
                     "+exec", "ai.cfg", "+map", "de_dust2", "-port", ServerPort.ToString(), "+rcon_password", "aipass",
                 })
            psi.ArgumentList.Add(a);

        _server = new Process { StartInfo = psi, EnableRaisingEvents = true };
        File.WriteAllText(Path.Combine(_logs, "ds_now.out"), "");
        File.WriteAllText(Path.Combine(_logs, "ds_now.err"), "");
        _server.OutputDataReceived += (_, e) => { if (e.Data != null) AppendFile("ds_now.out", e.Data); };
        _server.ErrorDataReceived += (_, e) => { if (e.Data != null) AppendFile("ds_now.err", e.Data); };
        _server.Start();
        _server.BeginOutputReadLine();
        _server.BeginErrorReadLine();

        var err = Path.Combine(_logs, "ds_now.err");
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_server.HasExited) throw new Exception($"сервер завершился, код {_server.ExitCode}");
            try
            {
                if (File.Exists(err) && File.ReadAllText(err).Contains("CounterStrikeSharp.API Loaded Successfully"))
                    break;
            }
            catch (IOException) { }
            Thread.Sleep(500);
        }
        if (DateTime.UtcNow >= deadline) throw new Exception("CSSharp не загрузился за 90 с");
        L("сервер поднят, CSSharp загружен");
    }

    private void SendServerCommands(params string[] commands)
    {
        L("настраиваю матч...");
        var path = Path.Combine(_logs, "ai_cmd.txt");
        try { File.Delete(path); } catch { }
        File.WriteAllText(path, string.Join(Environment.NewLine, commands) + Environment.NewLine, new UTF8Encoding(false));
        for (var i = 0; i < 80; i++)
        {
            if (!File.Exists(path)) { L("команды приняты"); return; }
            Thread.Sleep(250);
        }
        L("ВНИМАНИЕ: сервер не забрал команды за 20 с");
    }

    private void AppendFile(string name, string line)
    {
        try
        {
            lock (_fileLock)
                File.AppendAllText(Path.Combine(_logs, name), line + Environment.NewLine, Encoding.UTF8);
        }
        catch { }
    }

    private static bool IsCs2ClientRunning()
    {
        var outp = RunPowerShell(
            "$c=Get-CimInstance Win32_Process -Filter \"Name='cs2.exe'\" | Where-Object { $_.CommandLine -notmatch '-dedicated' }; if($c){'1'}else{'0'}");
        return outp.Trim() == "1";
    }

    private void KillExisting()
    {
        L("чищу прошлые процессы...");
        RunPowerShell(
            "Get-CimInstance Win32_Process -Filter \"Name='python.exe'\" | Where-Object { $_.CommandLine -match 'brain\\.main' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue };" +
            "Get-CimInstance Win32_Process -Filter \"Name='cs2.exe'\" | Where-Object { $_.CommandLine -match '-dedicated' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }");
        Thread.Sleep(1500);
    }

    private static string RunPowerShell(string command)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy"); psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command"); psi.ArgumentList.Add(command);

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        return stdout;
    }
}
