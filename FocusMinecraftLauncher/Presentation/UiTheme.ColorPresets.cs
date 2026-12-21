using System.Windows;
using System.Windows.Media;

namespace FocusMinecraftLauncher.Presentation;

/// <summary>预设标识保留在各主题的配置里，名称和色样用于展示。</summary>
public sealed record ThemeColorPreset(string Id, string Name, string Color, bool IsDefault = false)
{
    public string Label => IsDefault ? Name + "（默认）" : Name;
    public Brush CheckBrush => UiTheme.ContrastingInk((Color)ColorConverter.ConvertFromString(Color)) == Colors.Black
        ? Brushes.Black : Brushes.White;
    public override string ToString() => Label;
}

public static partial class UiTheme
{
    public const string DefaultGlassAccent = "#7C5CFF";
    private static string _glassAccent = DefaultGlassAccent;
    private static bool _glassApplied;

    // 三套主题使用相同的色系顺序，保留原有预设的标识、颜色和默认项。
    public static IReadOnlyList<ThemeColorPreset> GlassColorPresets { get; } = CreatePresets(GlassThemeName);
    public static IReadOnlyList<ThemeColorPreset> FlatColorPresets { get; } = CreatePresets(FlatThemeName);
    public static IReadOnlyList<ThemeColorPreset> SoftColorPresets { get; } = CreatePresets(SoftThemeName);

    private static ThemeColorPreset[] CreatePresets(string theme)
    {
        var flat = theme == FlatThemeName;
        var soft = theme == SoftThemeName;
        return
        [
            soft ? new("Indigo", "靛紫", DefaultSoftAccent, true)
                : new("Purple", "藤紫", flat ? "#8E4EC6" : DefaultGlassAccent, !flat),
            new("Blue", "海蓝", "#3E63DD"),
            soft ? new("Teal", "湖青", "#12A594") : new("Cyan", "湖青", "#00A2C7"),
            new("Jade", "翠绿", soft ? "#46A758" : "#29A383"),
            new("Amber", "琥珀", "#FFC53D"),
            new("Orange", "蜜橙", "#F76B15"),
            new("Red", "绯红", "#E5484D"),
            new("Rose", "玫红", flat ? DefaultFlatAccent : "#D6409F", flat)
        ];
    }

    internal static ThemeColorPreset ResolveColorPreset(IReadOnlyList<ThemeColorPreset> presets, string id, string legacyColor)
        => presets.FirstOrDefault(preset => preset.Id == id)
            ?? presets.FirstOrDefault(preset => string.Equals(preset.Color, legacyColor.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? presets.First(preset => preset.IsDefault);

    internal static void SetGlassAccent(ThemeColorPreset preset)
    {
        _glassAccent = preset.Color;
        if (!_glassApplied || SystemParameters.HighContrast) return;
        ApplyGlassAccent();
        ApplyAccentResources();
    }

    private static void ApplyGlassAccent()
    {
        var accent = (Color)ColorConverter.ConvertFromString(_glassAccent);
        ApplyPrimaryPalette(accent);
        var resources = Application.Current.Resources;
        resources["AccentText"] = FrozenBrush(Mix(accent, Colors.White, .45));
        resources["FocusRing"] = FrozenBrush(accent);
        resources["SelectionBackground"] = FrozenBrush(Color.FromArgb(0x33, accent.R, accent.G, accent.B));
        resources["NavigationSelectedBackground"] = resources["SelectionBackground"];
    }

    // 主按钮统一使用白字。只按需加深底色，悬停和按下时沿用同一色相。
    private static void ApplyPrimaryPalette(Color accent, double hoverAmount = .08)
    {
        var fill = ReadableShade(accent, Colors.White);
        var resources = Application.Current.Resources;
        resources["PrimaryBackground"] = FrozenBrush(fill);
        resources["PrimaryForeground"] = Brushes.White;
        resources["PrimaryHover"] = FrozenBrush(Mix(fill, Colors.Black, hoverAmount));
        resources["PrimaryPressed"] = FrozenBrush(Mix(fill, Colors.Black, hoverAmount * 2));
    }

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal static Color ContrastingInk(Color color)
    {
        var luminance = Luminance(color);
        return (luminance + .05) / .05 >= 1.05 / (luminance + .05) ? Colors.Black : Colors.White;
    }

    private static Color Mix(Color first, Color second, double amount) => Color.FromRgb(
        (byte)Math.Round(first.R + (second.R - first.R) * amount),
        (byte)Math.Round(first.G + (second.G - first.G) * amount),
        (byte)Math.Round(first.B + (second.B - first.B) * amount));

    private static double Luminance(Color color)
    {
        static double Linear(byte channel)
        { var value = channel / 255d; return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4); }
        return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
    }

    private static Color ReadableShade(Color color, Color background)
    {
        var lighter = Luminance(background) + .05;
        for (var step = 0; step <= 100; step++)
        {
            var shade = Mix(color, Colors.Black, step / 100d);
            if (lighter / (Luminance(shade) + .05) >= 4.5) return shade;
        }
        return Colors.Black;
    }
}
