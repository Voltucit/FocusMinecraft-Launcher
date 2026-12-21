using System.Windows;
using System.Windows.Controls;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal static partial class TileRegistry
{
    internal static IEnumerable<string> GpuNames() => SystemGpu.Enumerate().Select(g => g.Name);

    private static void RegisterSystem()
    {
        void Monitor(HomeTileKind kind, string title, string icon, string metrics, params TileField[] extra)
        {
            static bool Chart(HomeTile t) => t.Get("chart", "折线图") != "数值";
            static bool History(HomeTile t) => t.Get("chart", "折线图") is "折线图" or "面积图";
            Add(kind, title, "系统", icon, 2, 2, c => new SystemMonitorTile(c),
            [
                ..extra,
                new("metric", "监控指标", metrics.Split('|')[0], FieldKind.Choice, metrics),
                new("chart", "显示方式", "折线图", FieldKind.Choice, "数值|进度条|环形进度|折线图|面积图|仪表盘"),
                new("metricLabel", "显示指标名称", "true", FieldKind.Toggle),
                new("monitorDetails", "显示详细数据", "true", FieldKind.Toggle),
                new("showUnit", "显示单位", "true", FieldKind.Toggle),
                new("digits", "小数位数", "1", FieldKind.Number, Max: 3),
                new("samplePeriod", "刷新间隔 (秒)", "1", FieldKind.Number, Min: 1, Max: 300),
                new("historyLength", "历史采样数", "60", FieldKind.Number, Min: 5, Max: 600, When: History),
                new("chartColor", "图表颜色", "#FF10B3A3", FieldKind.Color, When: Chart),
                new("chartStroke", "线宽", "3", FieldKind.Slider, Min: 1, Max: 12, When: Chart),
                new("chartFill", "填充不透明度 (%)", "25", FieldKind.Slider, When: t => t.Get("chart") == "面积图"),
                new("chartMax", "量程上限 (0 为自动)", "0", FieldKind.Number, Max: 1000000, When: Chart),
                new("alertEnabled", "启用警戒值", "false", FieldKind.Toggle),
                new("alertDirection", "警戒条件", "高于或等于", FieldKind.Choice, "高于或等于|低于或等于", When: t => t.Flag("alertEnabled")),
                new("alertAt", "警戒值（按显示单位）", "90", FieldKind.Number, Min: -100, Max: 1000000, When: t => t.Flag("alertEnabled")),
                new("alertColor", "警戒颜色", "#FFFF6946", FieldKind.Color, When: t => t.Flag("alertEnabled"))
            ]);
        }
        var clockUnit = new TileField("frequencyUnit", "频率单位", "GHz", FieldKind.Choice, "MHz|GHz");
        var degrees = new TileField("temperatureUnit", "温度单位", "°C", FieldKind.Choice, "°C|°F");
        var capacity = new TileField("capacityUnit", "容量单位", "GB", FieldKind.Choice, "MB|GB|TB");
        var rate = new TileField("rateUnit", "速度单位", "MB/s", FieldKind.Choice, "KB/s|MB/s|Mbps");
        Monitor(HomeTileKind.Cpu, "CPU 监控", "\uE950", "使用率|频率|温度", clockUnit, degrees);
        Monitor(HomeTileKind.Gpu, "GPU 监控", "\uE7F4", "使用率|显存|总显存|频率|温度",
            new("gpu", "显卡", Kind: FieldKind.Gpu, Private: true), clockUnit, capacity, degrees);
        Monitor(HomeTileKind.Memory, "内存监控", "\uE964", "使用率|已用|剩余|总量", capacity);
        Monitor(HomeTileKind.Network, "网络监控", "\uE968", "下载|上传|累计下载|累计上传",
            new("adapter", "网卡", Kind: FieldKind.Adapter, Private: true), rate, capacity);
        Monitor(HomeTileKind.Disk, "磁盘监控", "\uEDA2", "使用率|已用|剩余|总量|读取|写入",
            new("drive", "盘符", Kind: FieldKind.Drive, Private: true), capacity, rate);
        var zone = new TileField("zone", "时区", Kind: FieldKind.Zone);
        Add(HomeTileKind.Clock, "时钟", "系统", "\uE823", 2, 1, c => new SystemClockTile(c),
            new("clockFace", "样式", "数字", FieldKind.Choice, "数字|模拟"),
            new("clockCycle", "时制", "24 小时", FieldKind.Choice, "24 小时|12 小时"),
            new("seconds", "显示秒数", "true", FieldKind.Toggle), zone,
            new("clockFormat", "自定义格式", When: t => t.Get("clockFace") != "模拟"));
        Add(HomeTileKind.Calendar, "日历", "系统", "\uE787", 3, 3, c => new SystemCalendarTile(c),
            new("calendarMode", "范围", "月历", FieldKind.Choice, "月历|周历"),
            new("dateFormat", "日期格式", "yyyy 年 M 月 d 日"),
            new("weekday", "显示星期", "true", FieldKind.Toggle),
            new("weekStart", "每周第一天", "星期一", FieldKind.Choice, "星期一|星期二|星期三|星期四|星期五|星期六|星期日"),
            new("todayHighlight", "高亮今天", "true", FieldKind.Toggle), zone);
        Add(HomeTileKind.Weather, "天气", "系统", "\uE753", 3, 2, c => new SystemWeatherTile(c),
            new("city", "城市（使用 Open-Meteo）", Private: true), degrees,
            new("weatherIcon", "显示天气图标", "true", FieldKind.Toggle),
            new("humidity", "显示湿度", "true", FieldKind.Toggle),
            new("wind", "显示风速", "true", FieldKind.Toggle),
            new("forecast", "预报天数", "3", FieldKind.Number, Max: 7),
            new("weatherPeriod", "刷新间隔 (分钟)", "30", FieldKind.Number, Min: 10, Max: 1440));
        Add(HomeTileKind.Countdown, "倒计时", "系统", "\uE916", 2, 1, c => new SystemTimeTile(c),
            new("eventName", "事件标题"),
            new("target", "目标日期 (yyyy-MM-dd HH:mm:ss)"),
            new("timeUnit", "时间单位", "自动", FieldKind.Choice, "自动|天|小时|分钟|秒"),
            new("completion", "完成提示", "时间到了"),
            new("repeat", "重复周期", "不重复", FieldKind.Choice, "不重复|每天|每周|每月|每年"));
        Add(HomeTileKind.Uptime, "系统运行时间", "系统", "\uE9D9", 2, 1, c => new SystemTimeTile(c),
            new("uptimeFormat", "时间格式", "完整时长", FieldKind.Choice, "完整时长|数字时钟|单一单位"),
            new("timeUnit", "时间单位", "小时", FieldKind.Choice, "天|小时|分钟|秒", When: t => t.Get("uptimeFormat") == "单一单位"),
            new("digits", "小数位数", "1", FieldKind.Number, Max: 3, When: t => t.Get("uptimeFormat") == "单一单位"),
            new("accuracy", "精度", "秒", FieldKind.Choice, "天|小时|分钟|秒", When: t => t.Get("uptimeFormat") != "单一单位"));
    }
}

internal static class SystemTileText
{
    public static TextBlock Value(HomeTile tile, int size = 24)
    {
        var text = new TextBlock
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold, FontSize = tile.Num("valueSize", size, 12, 128)
        };
        TileTypography.Apply(text, tile, "value");
        if (!tile.Flag("showValue", true)) text.Visibility = Visibility.Collapsed;
        return text;
    }

    public static TextBlock Label(string text = "") => new()
    {
        Text = text, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        FontSize = 12, VerticalAlignment = VerticalAlignment.Center
    };

    public static TimeZoneInfo Zone(HomeTile tile) => tile.Get("zone") is { Length: > 0 } key
        ? TimeZoneInfo.FindSystemTimeZoneById(key) : TimeZoneInfo.Local;

    public static string Format(DateTime date, string format)
    {
        if (format.Length is 0 or > 128) return "请检查日期格式";
        try { return date.ToString(format); }
        catch (FormatException) { return "请检查日期格式"; }
    }
}
