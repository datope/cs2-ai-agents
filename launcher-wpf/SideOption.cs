using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Cs2AiLauncher;

public sealed class SideOption
{
    public string Key { get; }
    public string Name { get; }
    public string Subtitle { get; }
    public string Kind { get; }
    public bool Available { get; }
    public bool Soon => !Available;
    public ImageSource Logo { get; }
    public Brush Accent { get; }

    public SideOption(string key, string name, string subtitle, string kind, string asset, string accent, bool available = true)
    {
        Key = key;
        Name = name;
        Subtitle = subtitle;
        Kind = kind;
        Available = available;
        Logo = Load(asset);
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(accent));
        brush.Freeze();
        Accent = brush;
    }

    private static ImageSource Load(string asset)
    {
        var img = new BitmapImage(new Uri($"pack://application:,,,/Assets/{asset}", UriKind.Absolute));
        img.Freeze();
        return img;
    }
}
