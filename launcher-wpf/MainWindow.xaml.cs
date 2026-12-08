using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Cs2AiLauncher;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly MatchRunner _runner;
    private readonly string _settingsPath;
    private SideOption _leftSide = null!;
    private SideOption _rightSide = null!;
    private CancellationTokenSource? _cts;
    private bool _running;
    private bool _loading;
    private int _squadSize = 5;
    private string _deepseekSide = "T";

    public ObservableCollection<SideOption> SideOptions { get; }

    public SideOption LeftSide
    {
        get => _leftSide;
        set
        {
            if (!ReferenceEquals(_leftSide, value))
            {
                _leftSide = value;
                OnPropertyChanged(nameof(LeftSide));
                UpdateLabels();
            }
        }
    }

    public SideOption RightSide
    {
        get => _rightSide;
        set
        {
            if (!ReferenceEquals(_rightSide, value))
            {
                _rightSide = value;
                OnPropertyChanged(nameof(RightSide));
                UpdateLabels();
            }
        }
    }

    public MainWindow()
    {
        _loading = true;
        InitializeComponent();

        SideOptions = new ObservableCollection<SideOption>
        {
            new("native", "Нативные боты CS2", "CS2 default AI", "BOT", "native.png", "#F5A524"),
            new("deepseek", "DeepSeek (API)", "Liang + Li, Wang, Zhang, Liu", "API", "deepseek.png", "#4D6BFE"),
            new("deepseek-harness", "DeepSeek (Harness)", "dsh headless · новый чат каждый ход", "CLI", "deepseek.png", "#4D6BFE"),
            new("claude", "Claude (Cursor)", "Dario + Daniela, Jared, Jack, Chris", "CLI", "claude.png", "#D97757"),
            new("gpt", "ChatGPT (Codex CLI)", "Sam + Greg, Jakub, Mark, Brad", "CLI", "gpt.png", "#10A37F"),
            new("gemini", "Gemini (Antigravity)", "Sundar + Demis, Jeff, Sanjay, Oriol", "LLM", "gemini.png", "#7C9CFF"),
            new("gemini-cursor", "Gemini (Cursor)", "Sundar + Demis, Jeff, Sanjay, Oriol", "CLI", "gemini.png", "#7C9CFF"),
            new("grok", "Grok", "Elon + Igor, Tony, Greg, Toby", "LLM", "grok.png", "#9AA4B2"),
        };
        _leftSide = SideOptions.First(s => s.Key == "deepseek");
        _rightSide = SideOptions.First(s => s.Key == "native");
        DataContext = this;

        _runner = new MatchRunner();
        _settingsPath = Path.Combine(_runner.RootDir, "state", "launcher-settings.json");
        _runner.Log += s => Dispatcher.BeginInvoke(() => AppendLog(s));
        _runner.Status += s => Dispatcher.BeginInvoke(() => StatusText.Text = s);

        LoadSettings();
        _loading = false;
        UpdateLabels();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private sealed class LauncherSettings
    {
        public string? LeftSide { get; set; }
        public string? RightSide { get; set; }
        public int SquadSize { get; set; } = 5;
        public string Side { get; set; } = "T";
        public double Spread { get; set; }
        public double Reaction { get; set; }
        public double Recoil { get; set; }
        public bool AutoClient { get; set; } = true;
        public bool ManualBots { get; set; }
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            var cfg = JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(_settingsPath));
            if (cfg is null) return;
            if (SideOptions.FirstOrDefault(s => s.Key == cfg.LeftSide && s.Available) is { } ls) _leftSide = ls;
            if (SideOptions.FirstOrDefault(s => s.Key == cfg.RightSide && s.Available) is { } rs) _rightSide = rs;
            OnPropertyChanged(nameof(LeftSide));
            OnPropertyChanged(nameof(RightSide));

            _squadSize = Math.Clamp(cfg.SquadSize, 1, 5);
            foreach (var rb in new[] { Size1, Size2, Size3, Size4, Size5 })
                rb.IsChecked = int.TryParse(rb.Tag?.ToString(), out var n) && n == _squadSize;

            _deepseekSide = string.Equals(cfg.Side, "CT", StringComparison.OrdinalIgnoreCase) ? "CT" : "T";
            SideT.IsChecked = _deepseekSide == "T";
            SideCT.IsChecked = _deepseekSide == "CT";

            SpreadSlider.Value = Math.Clamp(cfg.Spread, 0, 100);
            ReactionSlider.Value = Math.Clamp(cfg.Reaction, 0, 100);
            RecoilSlider.Value = Math.Clamp(cfg.Recoil, 0, 100);
            AutoClient.IsChecked = cfg.AutoClient;
            ManualBots.IsChecked = cfg.ManualBots;
        }
        catch { }
    }

    private void SaveSettings()
    {
        if (_loading || string.IsNullOrEmpty(_settingsPath)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            var cfg = new LauncherSettings
            {
                LeftSide = LeftSide.Key,
                RightSide = RightSide.Key,
                SquadSize = _squadSize,
                Side = _deepseekSide,
                Spread = SpreadSlider.Value,
                Reaction = ReactionSlider.Value,
                Recoil = RecoilSlider.Value,
                AutoClient = AutoClient.IsChecked == true,
                ManualBots = ManualBots.IsChecked == true,
            };
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private void UpdateLabels()
    {
        if (_loading || HeaderSubtitle is null) return;
        HeaderSubtitle.Text = $"{LeftSide.Name}  vs  {RightSide.Name}";
        FormatText.Text = $"{_squadSize}v{_squadSize} ⇄";
        LeftRoleText.Text = _deepseekSide == "T" ? "TEAM A · TERRORISTS" : "TEAM A · COUNTER-TERRORISTS";
        RightRoleText.Text = _deepseekSide == "T" ? "TEAM B · COUNTER-TERRORISTS" : "TEAM B · TERRORISTS";
        SpreadVal.Text = $"{SpreadSlider.Value:0}%";
        ReactionVal.Text = $"{ReactionSlider.Value:0}%";
        RecoilVal.Text = $"{RecoilSlider.Value:0}%";
    }

    private void SwapSides_Click(object sender, RoutedEventArgs e)
    {
        _deepseekSide = _deepseekSide == "T" ? "CT" : "T";
        SideT.IsChecked = _deepseekSide == "T";
        SideCT.IsChecked = _deepseekSide == "CT";
        UpdateLabels();
        SaveSettings();
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) => LogBox.Clear();

    private void AppendLog(string line)
    {
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}\r\n");
        LogBox.ScrollToEnd();
    }

    private void Size_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || !int.TryParse(rb.Tag?.ToString(), out var n)) return;
        _squadSize = n;
        UpdateLabels();
        SaveSettings();
    }

    private void Side_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb) return;
        _deepseekSide = string.Equals(rb.Tag?.ToString(), "CT", StringComparison.OrdinalIgnoreCase) ? "CT" : "T";
        UpdateLabels();
        SaveSettings();
    }

    private void Option_Changed(object sender, RoutedEventArgs e) => SaveSettings();

    private void ReflexSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        SaveSettings();
    }

    private void LeftSideButton_Click(object sender, RoutedEventArgs e)
    {
        LeftList.SelectedItem = LeftSide;
        LeftPopup.IsOpen = true;
    }

    private void RightSideButton_Click(object sender, RoutedEventArgs e)
    {
        RightList.SelectedItem = RightSide;
        RightPopup.IsOpen = true;
    }

    private void LeftList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LeftList.SelectedItem is SideOption option && option.Available)
        {
            LeftSide = option;
            LeftPopup.IsOpen = false;
            SaveSettings();
        }
    }

    private void RightList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RightList.SelectedItem is SideOption option && option.Available)
        {
            RightSide = option;
            RightPopup.IsOpen = false;
            SaveSettings();
        }
    }

    private void CopyConnect_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText("connect 127.0.0.1:27016");
            StatusText.Text = "Скопировано: connect 127.0.0.1:27016";
        }
        catch { }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        var allowed = new[] { "deepseek", "deepseek-harness", "grok", "gemini", "gemini-cursor", "gpt", "claude" };
        var okLeft = allowed.Contains(LeftSide.Key);
        var okRight = RightSide.Key == "native" || allowed.Contains(RightSide.Key);
        if (!okLeft || !okRight)
        {
            MessageBox.Show("Слева — DeepSeek, Grok, Gemini, ChatGPT или Claude, справа — нативные боты или любая из этих команд (mirror).",
                "Скоро", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SaveSettings();
        _running = true;
        _cts = new CancellationTokenSource();
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        HeaderBadge.Text = "RUNNING";
        StatusText.Text = "Подготовка...";
        try
        {
            await _runner.StartAsync(_squadSize, _deepseekSide, LeftSide.Key,
                RightSide.Key == "native" ? LeftSide.Key : RightSide.Key,
                RightSide.Key != "native", AutoClient.IsChecked == true, ManualBots.IsChecked == true,
                (float)(SpreadSlider.Value / 100.0), (float)(ReactionSlider.Value / 100.0), (float)(RecoilSlider.Value / 100.0),
                _cts.Token);
            StatusText.Text = "Матч запущен";
            AppendLog("connect 127.0.0.1:27016");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Остановлено";
            ResetButtons();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка";
            AppendLog("ОШИБКА: " + ex.Message);
            MessageBox.Show(ex.Message, "Ошибка запуска", MessageBoxButton.OK, MessageBoxImage.Error);
            _runner.Stop();
            ResetButtons();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        _runner.Stop();
        _running = false;
        StatusText.Text = "Остановлено";
        AppendLog("остановлено пользователем");
        ResetButtons();
    }

    private void ResetButtons()
    {
        _running = false;
        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        HeaderBadge.Text = "READY";
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) != null) return;
        try { DragMove(); } catch { }
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveSettings();
        try { _cts?.Cancel(); _runner.Stop(); } catch { }
        base.OnClosing(e);
    }
}
