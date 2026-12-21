using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed class SystemWeatherTile : TileWidget
{
    private readonly TextBlock _value;
    private readonly TextBlock _city = SystemTileText.Label();
    private readonly TextBlock _details = SystemTileText.Label();
    private readonly StackPanel _days = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer _forecast;
    private readonly TextBlock _credit = SystemTileText.Label();
    private IDisposable? _tick;
    private string _condition = "";
    private long _refreshAt;

    public SystemWeatherTile(TileContext context) : base(context)
    {
        Margin = new Thickness(5, 2, 5, 2);
        ClipToBounds = true;
        _value = SystemTileText.Value(Tile);
        // 天气描述和图标始终可见，数值开关仅控制温度。
        _value.Visibility = Visibility.Visible;
        _value.Text = "正在获取天气";
        _forecast = new ScrollViewer
        {
            Content = _days, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 4), MaxHeight = 58
        };
        _credit.Margin = new Thickness(0, 3, 0, 0);
        _credit.Visibility = Visibility.Collapsed;
        _credit.ToolTip = "Open-Meteo 天气数据，GeoNames 地名，CC BY 4.0。天气代码已翻译，温度已取整。";
        Link("Open-Meteo", "https://open-meteo.com/");
        Link("GeoNames", "https://www.geonames.org/");
        Link("CC BY 4.0", "https://creativecommons.org/licenses/by/4.0/");
        var panel = new Grid { VerticalAlignment = VerticalAlignment.Center };
        foreach (var part in new FrameworkElement[] { _city, _value, _details, _forecast, _credit })
        {
            SetRow(part, panel.RowDefinitions.Count);
            panel.RowDefinitions.Add(new() { Height = part == _value ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            panel.Children.Add(part);
        }
        Children.Add(panel);
        SizeChanged += (_, _) => Fit();
        Fit();
    }

    private void Link(string label, string url)
    {
        var link = new Hyperlink(new Run(label));
        link.SetResourceReference(TextElement.ForegroundProperty, "AppText");
        link.Click += (_, e) =>
        {
            e.Handled = true;
            if (!Active || Context.Preview || !IsHitTestVisible) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception) { Home.Session.NotifyTask("无法打开来源页面，请检查默认浏览器。", true); }
        };
        if (_credit.Inlines.Count != 0) _credit.Inlines.Add(new Run("   "));
        _credit.Inlines.Add(link);
    }

    private void Fit()
    {
        bool compact = ActualHeight < 104 || Tile.IsCompact;
        _city.Visibility = _city.Text.Length > 0 && ActualHeight >= 65 ? Visibility.Visible : Visibility.Collapsed;
        _details.Visibility = !compact && _details.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _forecast.Visibility = !compact && _days.Children.Count != 0 && ActualHeight >= 148 ? Visibility.Visible : Visibility.Collapsed;
        _value.FontSize = Math.Max(12, Math.Min(Tile.Num("valueSize", 24, 12, 128),
            Math.Min(ActualHeight * .32, ActualWidth / Math.Max(3, _value.Text.Length * .85))));
    }

    protected override void Resume(CancellationToken token)
    {
        var city = Tile.Get("city").Trim();
        if (city.Length is < 2 or > 80)
        {
            _value.Text = "请在组件设置中填写城市";
            Fit();
            return;
        }
        if (Context.Preview)
        {
            // 编辑时不向外发送尚未保存的城市或输入法中间文本。
            if (Reports.TryGetValue(city, out var cached)) Display(cached.Report);
            else _value.Text = city + "  保存后获取天气";
            Fit();
            return;
        }
        _tick = SystemSampler.Subscribe(1, ignored =>
        {
            if (Environment.TickCount64 < _refreshAt) return;
            _refreshAt = Environment.TickCount64 + Tile.Int("weatherPeriod", 30, 10, 1440) * 60_000L;
            _ = RefreshAsync(city, token);
        });
    }

    protected override void Pause()
    {
        _tick?.Dispose();
        _tick = null;
        if (_condition.Length == 0) _refreshAt = 0;
    }

    private async Task RefreshAsync(string city, CancellationToken token)
    {
        try
        {
            var report = await ReadAsync(city, token);
            if (token.IsCancellationRequested) return;
            if (report != null) Display(report);
            else ShowError("未找到城市，请尝试其他名称");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) ShowError("天气暂不可用");
        }
    }

    private void ShowError(string text)
    {
        if (_condition.Length == 0) _value.Text = text;
        else _value.Text = _condition + "  刷新失败";
        Fit();
    }

    private static string Describe(int? code, bool icon)
    {
        var (symbol, name) = code switch
        {
            0 => ("☀", "晴"), 1 => ("☀", "大部晴朗"), 2 => ("⛅", "多云"), 3 => ("☁", "阴"),
            45 or 48 => ("🌫", "雾"), 51 or 53 or 55 => ("🌦", "毛毛雨"),
            56 or 57 or 66 or 67 => ("🌧", "冻雨"), 61 => ("☂", "小雨"), 63 => ("☂", "中雨"), 65 => ("☂", "大雨"),
            71 or 73 or 75 or 77 => ("❄", "雪"), 80 or 81 or 82 => ("🌦", "阵雨"), 85 or 86 => ("❄", "阵雪"),
            95 => ("⛈", "雷雨"), 96 or 99 => ("⛈", "雷雨伴冰雹"), _ => ("", "天气未知")
        };
        return icon && symbol != "" ? symbol + " " + name : name;
    }

    private void Display(WeatherReport report)
    {
        bool fahrenheit = Tile.Get("temperatureUnit") == "°F";
        string Temperature(double? temp) => temp is double v ? (fahrenheit ? v * 1.8 + 32 : v).ToString("F0") + (fahrenheit ? "°F" : "°C") : "不可用";
        var details = new List<string>();
        if (Tile.Flag("humidity", true)) details.Add("湿度 " + (report.Humidity is { } h ? $"{h:F0}%" : "不可用"));
        if (Tile.Flag("wind", true)) details.Add("风速 " + (report.Wind is { } w ? $"{w:F1} km/h" : "不可用"));
        bool icon = Tile.Flag("weatherIcon", true);
        _city.Text = report.Location;
        _condition = Describe(report.Code, icon) + (Tile.Flag("showValue", true) ? "  " + Temperature(report.Temperature) : "");
        _value.Text = _condition;
        _details.Text = string.Join("    ", details);
        _credit.Visibility = Visibility.Visible;
        _days.Children.Clear();
        var summary = new List<string> { report.Location + "  " + _condition, _details.Text };
        foreach (var day in report.Days.Take(Tile.Int("forecast", 3, 0, 7)))
        {
            var name = day.Date.ToString("M/d", CultureInfo.InvariantCulture) + " " + Describe(day.Code, icon);
            string temp = Temperature(day.Min) + " / " + Temperature(day.Max);
            _days.Children.Add(new StackPanel
            {
                Margin = new Thickness(5, 0, 5, 0),
                Children = { SystemTileText.Label(name), SystemTileText.Label(temp) }
            });
            summary.Add(name + "  " + temp);
        }
        ToolTip = string.Join("\n", summary.Where(s => !string.IsNullOrEmpty(s)));
        AutomationProperties.SetName(this, (string)ToolTip);
        Fit();
    }

    private sealed record WeatherDay(DateTime Date, int? Code, double? Min, double? Max);
    private sealed record WeatherReport(string Location, int? Code, double? Temperature, double? Humidity, double? Wind, WeatherDay[] Days);

    // 共用同一城市的原始公制数据。最近一次完成的请求也供编辑器做无网络预览。
    private static readonly Dictionary<string, (long Expiry, WeatherReport Report)> Reports = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 8).Select(_ => new SemaphoreSlim(1)).ToArray();

    private static async Task<WeatherReport?> ReadAsync(string city, CancellationToken token)
    {
        var gate = Gates[StringComparer.OrdinalIgnoreCase.GetHashCode(city) & 7];
        await gate.WaitAsync(token);
        try
        {
            if (Reports.TryGetValue(city, out var old) && old.Expiry > Environment.TickCount64) return old.Report;
            var report = await Task.Run(() => FetchAsync(city, token), token);
            token.ThrowIfCancellationRequested();
            if (report == null) return null;
            if (Reports.Count >= 24) Reports.Remove(Reports.MinBy(p => p.Value.Expiry).Key);
            Reports[city] = (Environment.TickCount64 + 300_000, report);
            return report;
        }
        finally { gate.Release(); }
    }

    private static async Task<WeatherReport?> FetchAsync(string city, CancellationToken token)
    {
        var search = "https://geocoding-api.open-meteo.com/v1/search?count=1&language=zh&name=" + Uri.EscapeDataString(city);
        using var location = JsonDocument.Parse(await TileResources.TextAsync(search, token));
        if (!location.RootElement.TryGetProperty("results", out var matches) || matches.GetArrayLength() == 0) return null;
        var place = matches[0];
        var name = place.GetProperty("name").GetString() ?? city;
        if (place.TryGetProperty("admin1", out var state) && state.GetString() is { Length: > 0 } region && region != name)
            name = region + "  " + name;
        var lat = place.GetProperty("latitude").GetDouble();
        var lon = place.GetProperty("longitude").GetDouble();
        string url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}") +
            "&timezone=auto&forecast_days=7&wind_speed_unit=kmh&temperature_unit=celsius" +
            "&current=temperature_2m,relative_humidity_2m,weather_code,wind_speed_10m" +
            "&daily=weather_code,temperature_2m_min,temperature_2m_max";
        using var data = JsonDocument.Parse(await TileResources.TextAsync(url, token));
        var current = data.RootElement.GetProperty("current");
        var days = new List<WeatherDay>();
        if (data.RootElement.TryGetProperty("daily", out var daily) && daily.TryGetProperty("time", out var dates))
        {
            for (int i = 0; i < Math.Min(7, dates.GetArrayLength()); i++)
            {
                if (!DateTime.TryParseExact(dates[i].GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
                days.Add(new(date, (int?)Number(daily, "weather_code", i), Number(daily, "temperature_2m_min", i),
                    Number(daily, "temperature_2m_max", i)));
            }
        }
        return new(name, (int?)Number(current, "weather_code"), Number(current, "temperature_2m"),
            Number(current, "relative_humidity_2m"), Number(current, "wind_speed_10m"), days.ToArray());
    }

    private static double? Number(JsonElement json, string key, int index = -1)
    {
        if (!json.TryGetProperty(key, out var item)) return null;
        if (index >= 0)
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() <= index) return null;
            item = item[index];
        }
        return item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;
    }
}
