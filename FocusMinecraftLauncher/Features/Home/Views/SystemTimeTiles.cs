using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal abstract class SystemTimeWidget(TileContext context) : TileWidget(context)
{
    private IDisposable? _tick;
    protected abstract void UpdateTime(DateTime now);

    protected override void Resume(CancellationToken token)
    {
        TimeZoneInfo zone;
        try { zone = SystemTileText.Zone(Tile); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            Unavailable("请重新选择时区");
            return;
        }
        _tick = SystemSampler.Subscribe(1, _ => UpdateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone)));
    }

    protected override void Pause()
    {
        _tick?.Dispose();
        _tick = null;
    }
}

internal sealed class SystemClockTile : SystemTimeWidget
{
    private readonly TextBlock _digital;
    private readonly ClockFace? _dial;
    private readonly bool _seconds;
    private readonly bool _half;

    public SystemClockTile(TileContext context) : base(context)
    {
        _seconds = Tile.Flag("seconds", true);
        _half = Tile.Get("clockCycle") == "12 小时";
        _digital = SystemTileText.Value(Tile, 32);
        if (Tile.Get("clockFace") == "模拟")
        {
            _dial = new ClockFace(_seconds, _half) { Margin = new Thickness(2) };
            Children.Add(_dial);
        }
        else
        {
            Children.Add(_digital);
            SizeChanged += (_, _) => SizeDigits();
        }
    }

    private void SizeDigits() => _digital.FontSize = Math.Max(12, Math.Min(Tile.Num("valueSize", 32, 12, 128),
        Math.Min(ActualHeight * .65, ActualWidth / Math.Max(2, _digital.Text.Length * .64))));

    protected override void UpdateTime(DateTime now)
    {
        var defaultFormat = (_half ? "hh:mm" : "HH:mm") + (_seconds ? ":ss" : "") + (_half ? " tt" : "");
        string format = _dial == null ? Tile.Get("clockFormat") : "";
        string text = SystemTileText.Format(now, string.IsNullOrWhiteSpace(format) ? defaultFormat : format);
        if (_digital.Text == text) return;
        AutomationProperties.SetName(this, text);
        ToolTip = text;
        _digital.Text = text;
        if (_dial == null) SizeDigits();
        else _dial.Display(now.TimeOfDay);
    }

    private sealed class ClockFace(bool seconds, bool half) : FrameworkElement
    {
        private TimeSpan _now;
        public void Display(TimeSpan now) { _now = now; InvalidateVisual(); }

        protected override void OnRender(DrawingContext dc)
        {
            Point center = new(ActualWidth / 2, ActualHeight / 2);
            double r = Math.Min(center.X, center.Y) - 2;
            if (r < 5) return;
            Brush ink = TextElement.GetForeground(this);
            var accent = TryFindResource("AccentText") as Brush ?? ink;
            Point At(double turn, double scale)
            {
                var angle = turn * Math.Tau;
                return new(center.X + Math.Sin(angle) * r * scale, center.Y - Math.Cos(angle) * r * scale);
            }
            var tick = new Pen(ink, 1);
            int cycle = half ? 12 : 24;
            for (int i = 0; i < cycle; i++)
                dc.DrawLine(tick, At(i / (double)cycle, i % (cycle / 4) == 0 ? .76 : .89), At(i / (double)cycle, 1));
            dc.DrawLine(new Pen(ink, 3), center, At(_now.TotalHours / cycle, .55));
            dc.DrawLine(new Pen(ink, 2), center, At(_now.TotalMinutes / 60, .79));
            if (seconds) dc.DrawLine(new Pen(accent, 1), center, At(_now.Seconds / 60d, .95));
            dc.DrawEllipse(accent, null, center, 2.5, 2.5);
        }
    }
}

internal sealed class SystemCalendarTile : SystemTimeWidget
{
    private readonly TextBlock _date;
    private readonly UniformGrid _days = new() { Columns = 7 };
    private static readonly string[] Weekdays = ["日", "一", "二", "三", "四", "五", "六"];
    private DateTime _today;
    private bool _month;
    private int _rows;

    public SystemCalendarTile(TileContext context) : base(context)
    {
        _date = SystemTileText.Value(Tile, 16);
        _date.Margin = new Thickness(0, 0, 0, 4);
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new());
        Children.Add(_date);
        Children.Add(_days);
        SetRow(_days, 1);
        SizeChanged += (_, _) => ResizeCalendar();
    }

    protected override void UpdateTime(DateTime now)
    {
        if (_today == now.Date) return;
        _today = now.Date;
        var text = SystemTileText.Format(now, Tile.Get("dateFormat", "yyyy 年 M 月 d 日"));
        if (Tile.Flag("weekday", true)) text += "  星期" + Weekdays[(int)now.DayOfWeek];
        _date.Text = text;
        ToolTip = text;
        ResizeCalendar();
        DrawCalendar();
    }

    private void ResizeCalendar()
    {
        int rows = ActualWidth < 128 || ActualHeight < 54 ? 0
            : ActualHeight < 70 || !Tile.Flag("weekday", true) ? 1 : 2;
        bool month = rows != 0 && Tile.Get("calendarMode") != "周历" && ActualHeight >= 164;
        if (rows == _rows && month == _month) return;
        _rows = rows;
        _month = month;
        _date.VerticalAlignment = rows == 0 ? VerticalAlignment.Center : VerticalAlignment.Top;
        SetRowSpan(_date, rows == 0 ? 2 : 1);
        _days.Visibility = rows > 0 ? Visibility.Visible : Visibility.Collapsed;
        DrawCalendar();
    }

    private void DrawCalendar()
    {
        if (_today == default || _rows == 0) return;
        _days.Children.Clear();
        int start = Array.FindIndex(Weekdays, text => "星期" + text == Tile.Get("weekStart", "星期一"));
        if (start < 0) start = 1;
        if (_rows == 2)
            for (int i = 0; i < 7; i++)
            {
                var label = SystemTileText.Label(Weekdays[(start + i) % 7]);
                label.Opacity = .75;
                _days.Children.Add(label);
            }
        DateTime first = _month ? new DateTime(_today.Year, _today.Month, 1) : _today;
        int offset = ((int)first.DayOfWeek + 7 - start) % 7;
        int count = _month ? 7 * ((offset + DateTime.DaysInMonth(first.Year, first.Month) + 6) / 7) : 7;
        _days.Rows = count / 7 + _rows - 1;
        for (int i = 0; i < count; i++)
        {
            var date = first.AddDays(i - offset);
            var label = SystemTileText.Label(date.Day.ToString());
            if (date == _today && Tile.Flag("todayHighlight", true))
            {
                var marker = new Border { CornerRadius = new(6), Child = label, Margin = new Thickness(1, 0, 1, 0) };
                marker.SetResourceReference(Border.BackgroundProperty, "PrimaryBackground");
                label.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryForeground");
                label.FontWeight = FontWeights.Bold;
                _days.Children.Add(marker);
            }
            else
            {
                if (_month && date.Month != _today.Month) label.Opacity = .52;
                _days.Children.Add(label);
            }
        }
    }
}

internal sealed class SystemTimeTile : SystemTimeWidget
{
    private readonly TextBlock _label = SystemTileText.Label();
    private readonly TextBlock _time;
    private readonly DateTime? _target;

    public SystemTimeTile(TileContext context) : base(context)
    {
        _time = SystemTileText.Value(Tile);
        if (DateTime.TryParseExact(Tile.Get("target").Trim(), ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var target)) _target = target;
        _label.Text = Tile.Get("eventName");
        _label.Visibility = _label.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(_label);
        stack.Children.Insert(Tile.Flag("valueFirst") ? 0 : 1,_time);
        Children.Add(stack);
        SizeChanged += (_, _) => Fit();
    }

    private void Fit()
    {
        if (_label.Text.Length > 0) _label.Visibility = ActualHeight < 40 ? Visibility.Collapsed : Visibility.Visible;
        _time.FontSize = Math.Max(12, Math.Min(Tile.Num("valueSize", 24, 12, 128),
            Math.Min(ActualHeight * .55, ActualWidth / Math.Max(2, _time.Text.Length * .8))));
    }

    protected override void UpdateTime(DateTime now)
    {
        string output;
        if (Tile.Kind == HomeTileKind.Uptime)
        {
            var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
            output = Tile.Get("uptimeFormat") == "单一单位"
                ? Single(uptime, Tile.Get("timeUnit", "小时"), Tile.Int("digits", 1, 0, 3))
                : Duration(uptime, Tile.Get("accuracy", "秒"), Tile.Get("uptimeFormat") == "数字时钟");
        }
        else if (_target is not { } target) output = "请输入目标日期";
        else
        {
            var next = NextDate(target, now, Tile.Get("repeat"));
            output = next <= now ? Tile.Get("completion", "时间到了")
                : Tile.Get("timeUnit", "自动") == "自动" ? Duration((next - now) + TimeSpan.FromSeconds(.9999), "秒", false)
                : Single(next - now, Tile.Get("timeUnit"), null);
        }
        if (_time.Text == output) return;
        _time.Text = output;
        ToolTip = (_label.Text + " " + output).Trim();
        Fit();
    }

    private static string Single(TimeSpan duration, string unit, int? digits)
    {
        double total = unit switch
        {
            "天" => duration.TotalDays, "小时" => duration.TotalHours, "分钟" => duration.TotalMinutes, _ => duration.TotalSeconds
        };
        return (digits.HasValue ? total.ToString("F" + digits) : Math.Ceiling(total).ToString()) + unit;
    }

    private static string Duration(TimeSpan duration, string accuracy, bool digital)
    {
        string value = duration.Days > 0 || accuracy == "天" ? $"{duration.Days}天 " : "";
        if (accuracy == "天") return value.TrimEnd();
        value += digital ? $"{duration.Hours:00}" : $"{duration.Hours}时";
        if (accuracy == "小时") return value;
        value += digital ? $":{duration.Minutes:00}" : $"{duration.Minutes}分";
        if (accuracy == "分钟") return value;
        return value + (digital ? $":{duration.Seconds:00}" : $"{duration.Seconds}秒");
    }

    private static DateTime NextDate(DateTime target, DateTime now, string repeat)
    {
        if (target > now) return target;
        int days = (now.Date - target.Date).Days;
        int months = 12 * (now.Year - target.Year) + now.Month - target.Month;
        // 每月、每年均从原始目标回推，避免闰日及月末逐次偏移。
        DateTime Next(int step) => repeat switch
        {
            "每天" => target.AddDays(days + step),
            "每周" => target.AddDays(7 * (days / 7 + step)),
            "每月" => target.AddMonths(months + step),
            "每年" => target.AddYears(now.Year - target.Year + step),
            _ => target
        };
        var date = Next(0);
        if (date > now && days > 0 && repeat is "每天" or "每周" or "每月" or "每年")
        {
            // 例如每天 23:59:59 到期，跨零点后仍短暂保留完成提示。
            if (repeat == "每天" || repeat == "每周" && days >= 7 || repeat == "每月" && months > 0 ||
                repeat == "每年" && now.Year > target.Year)
            {
                var previous = Next(-1);
                if (now - previous < TimeSpan.FromSeconds(10)) return previous;
            }
        }
        return now - date >= TimeSpan.FromSeconds(10) ? Next(1) : date;
    }
}
