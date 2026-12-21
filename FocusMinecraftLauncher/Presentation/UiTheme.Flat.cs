using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace FocusMinecraftLauncher.Presentation;

public static partial class UiTheme
{
    public const string FlatThemeName = "极简";
    public const string DefaultFlatAccent = "#FF3366";
    private static ResourceDictionary? _flatResources;
    private static ResourceDictionary? _flatNightResources;
    private static bool _flatNightMode;
    private static bool _flatApplied;
    private static string _flatAccent = DefaultFlatAccent;

    /// <summary>只接受不透明的六位十六进制颜色，避免透明强调色破坏扁平主题。</summary>
    public static bool TryNormalizeFlatAccent(string? value, out string normalized)
    {
        var text = value?.Trim() ?? "";
        normalized = DefaultFlatAccent;
        if (text.Length != 7 || text[0] != '#' || !uint.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return false;
        normalized = "#" + rgb.ToString("X6", CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>保存当前外观会话的强调色；配置写入仍使用项目原有的外观存储。</summary>
    public static void SetFlatAccent(string value)
    {
        _flatAccent = TryNormalizeFlatAccent(value, out var normalized) ? normalized : DefaultFlatAccent;
        if (_flatApplied) { ApplyFlatAccent(); ApplyAccentResources(); }
    }

    /// <summary>独立切换极简夜间配色；重新应用主题，确保日间资源不残留。</summary>
    public static void SetFlatNightMode(bool enabled)
    {
        _flatNightMode = enabled;
        if (_flatApplied) Apply(FlatThemeName);
    }

    private static void ApplyFlatPreset()
    {
        _flatResources ??= new ResourceDictionary
        { Source = new Uri("pack://application:,,,/FocusMinecraftLauncher;component/Presentation/Resources/MinimalistFlat.xaml") };
        foreach (DictionaryEntry entry in _flatResources)
            Application.Current.Resources[entry.Key] = entry.Value;
        if (_flatNightMode)
        {
            _flatNightResources ??= new ResourceDictionary
            { Source = new Uri("pack://application:,,,/FocusMinecraftLauncher;component/Presentation/Resources/MinimalistFlat.Night.xaml") };
            foreach (DictionaryEntry entry in _flatNightResources) Application.Current.Resources[entry.Key] = entry.Value;
        }
        _flatApplied = true;
        ApplyFlatAccent();
    }

    /// <summary>卸载本预设的覆盖项，已有主题的资源字典保持原样。</summary>
    private static void RemoveFlatPreset()
    {
        Application.Current.Resources["FlatEnabled"] = false;
        if (!_flatApplied || _flatResources == null) return;
        foreach (var key in _flatResources.Keys) Application.Current.Resources.Remove(key);
        _flatApplied = false;
    }

    /// <summary>主按钮使用可读的深色底，焦点框和其他强调标记保留原始配色。</summary>
    private static void ApplyFlatAccent()
    {
        var color = (Color)ColorConverter.ConvertFromString(_flatAccent);
        var luminance = Luminance(color);
        var accent = FrozenBrush(color);
        ApplyPrimaryPalette(color);
        Application.Current.Resources["FlatAccent"] = accent;
        // 焦点色按当前纸色校验；日夜模式均避免自定义强调色与背景融为一体。
        var background = _flatNightMode ? Color.FromRgb(0x11, 0x11, 0x13) : Colors.White;
        var backgroundLuminance = Luminance(background);
        var contrast = (Math.Max(luminance, backgroundLuminance) + .05) / (Math.Min(luminance, backgroundLuminance) + .05);
        Application.Current.Resources["FocusRing"] = contrast >= 3 ? accent : FrozenBrush(_flatNightMode ? Colors.White : Colors.Black);
    }
}
