using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed class SystemMonitorTile : TileWidget
{
    private readonly TextBlock _value;
    private readonly TextBlock _caption = SystemTileText.Label();
    private readonly TextBlock _details = SystemTileText.Label();
    private readonly MonitorGraph _graph;
    private readonly Brush _plain;
    private readonly Brush _warning;
    private readonly int _precision;
    private IDisposable? _subscription;
    private string[] _supplement = [];

    public SystemMonitorTile(TileContext context) : base(context)
    {
        _value = SystemTileText.Value(Tile);
        _value.Text = "正在采集";
        _plain = new SolidColorBrush(TileResources.Color(Tile.Get("chartColor"), Color.FromRgb(16, 179, 163)));
        _warning = new SolidColorBrush(TileResources.Color(Tile.Get("alertColor"), Color.FromRgb(255, 105, 70)));
        _precision = Tile.Int("digits", 1, 0, 3);
        _graph = new MonitorGraph(Tile) { IsHitTestVisible = false };
        _details.TextWrapping = TextWrapping.NoWrap;
        _details.LineHeight = 18;
        _details.Margin = new Thickness(0, 6, 0, 0);
        _caption.Margin = new Thickness(0, 0, 0, 3);
        _details.Opacity = .85;
        _caption.Opacity = .85;
        Background = Brushes.Transparent;
        ClipToBounds = true;
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new());
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        Children.Add(_graph);
        Children.Add(_caption);
        Children.Add(_value);
        Children.Add(_details);
        SetRow(_details, 3);
        SizeChanged += (_, _) => ArrangeContent();
        ArrangeContent();
    }

    private void ArrangeContent()
    {
        bool hasValue = _value.Visibility == Visibility.Visible;
        bool caption = _caption.Text.Length > 0 && ActualWidth >= 58 && (!hasValue || ActualHeight >= 62);
        double height = Math.Max(0, ActualHeight - (caption ? 22 : 0));
        bool chart = _graph.Mode != "数值" && (!hasValue || height >= 55 && ActualWidth >= 64);
        bool circular = chart && _graph.Mode is "仪表盘" or "环形进度";
        int rows = 0;
        if (!Tile.IsCompact && Tile.Flag("monitorDetails",true) && ActualWidth >= 118)
        {
            double reserved = chart ? 96 : 54;
            rows = Math.Clamp((int)((height - reserved - 6) / 18), 0, Tile.Get("density") == "详细" ? 3 : 2);
        }
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double Measure(TextBlock text, string value, double size) => new FormattedText(value,
            System.Globalization.CultureInfo.CurrentUICulture, text.FlowDirection,
            new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), size, Brushes.Black, dpi).Width;

        // 以完整指标为单位排版，行尾不拆开数值与单位。悬停和读屏仍能获取全部数据。
        var lines = new List<string>(rows);
        if (rows > 0)
        {
            foreach (string part in _supplement)
            {
                if (lines.Count > 0)
                {
                    var next = lines[^1] + "    " + part;
                    if (Measure(_details,next,_details.FontSize) <= ActualWidth - 2)
                    {
                        lines[^1] = next;
                        continue;
                    }
                }
                if (lines.Count == rows) continue;
                if (Measure(_details,part,_details.FontSize) <= ActualWidth - 2) lines.Add(part);
            }
        }
        _details.Text = string.Join('\n', lines);
        _details.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (lines.Count > 0) height -= lines.Count * 18 + 6;
        double width = Math.Max(0, ActualWidth - 2);
        double baseline = Math.Max(1, Measure(_value, _value.Text, 12));
        if (circular && hasValue)
        {
            double inside = Math.Min(width,height) * .8 - Tile.Num("chartStroke",3,1,12) * 2;
            if (inside < baseline) chart = circular = false;
            else width = inside;
        }
        bool overlay = circular || !chart;
        _caption.Visibility = caption ? Visibility.Visible : Visibility.Collapsed;
        _graph.Visibility = chart ? Visibility.Visible : Visibility.Collapsed;
        SetRow(_graph, 2);
        bool first = !overlay && Tile.Flag("valueFirst");
        SetRow(_caption,first ? 1 : 0);
        SetRow(_value, overlay ? 2 : first ? 0 : 1);
        _value.FontSize = Math.Max(12, Math.Min(Tile.Num("valueSize", 24, 12, 128),
            Math.Min(height * (chart ? .38 : .6), Math.Floor(12 * width / baseline))));
    }

    protected override void Resume(CancellationToken token)
    {
        var device = Tile.Kind switch
        {
            HomeTileKind.Disk => Tile.Get("drive"), HomeTileKind.Network => Tile.Get("adapter"),
            HomeTileKind.Gpu => Tile.Get("gpu"), _ => ""
        };
        _subscription = SystemSampler.Subscribe(Tile.Int("samplePeriod", 1, 1, 300), UpdateReading, Tile.Kind, device);
    }

    protected override void Pause()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    private SystemMetric ConvertMetric(SystemMetric measurement)
    {
        (string unit, double factor, double offset) = measurement.Unit switch
        {
            "MHz" when Tile.Get("frequencyUnit", "GHz") == "GHz" => ("GHz", .001, 0d),
            "°C" when Tile.Get("temperatureUnit") == "°F" => ("°F", 1.8, 32d),
            "GB" when Tile.Get("capacityUnit") == "MB" => ("MB", 1024d, 0d),
            "GB" when Tile.Get("capacityUnit") == "TB" => ("TB", 1d / 1024, 0d),
            "B/s" when Tile.Get("rateUnit") == "Mbps" => ("Mbps", 8d / 1000000, 0d),
            "B/s" when Tile.Get("rateUnit") == "KB/s" => ("KB/s", 1d / 1024, 0d),
            "B/s" => ("MB/s", 1d / 1048576, 0d),
            _ => (measurement.Unit, 1d, 0d)
        };
        return new(measurement.Label, measurement.Value * factor + offset, unit, measurement.Maximum * factor + offset);
    }

    private string Format(SystemMetric metric)
    {
        if (metric.Value == null) return "不可用";
        var number = metric.Value.Value.ToString("F" + _precision);
        return Tile.Flag("showUnit", true) ? number + " " + metric.Unit : number;
    }

    private void UpdateReading(SystemReading? reading)
    {
        var metrics = reading?.Metrics.Select(ConvertMetric).ToArray() ?? [];
        string metric = Tile.Get("metric", Tile.Kind == HomeTileKind.Network ? "下载" : "使用率");
        var current = metrics.FirstOrDefault(m => m.Label == metric);
        bool warning = Tile.Flag("alertEnabled") && current.Value is { } number &&
            (Tile.Get("alertDirection") == "低于或等于"
                ? number <= Tile.Num("alertAt", 90, -100, 1000000)
                : number >= Tile.Num("alertAt", 90, -100, 1000000));
        string name = Tile.Kind switch
        {
            HomeTileKind.Cpu => "CPU", HomeTileKind.Gpu => "GPU", HomeTileKind.Memory => "内存",
            HomeTileKind.Disk => reading?.Device ?? "磁盘", _ => "网络"
        };
        string caption = Tile.Flag("metricLabel", true) ? $"{name} {metric}" : "";
        if (!Tile.Flag("showValue", true) && Tile.Flag("showUnit", true) && current.Value.HasValue)
            caption = (caption + " " + current.Unit).Trim();
        if (caption != _caption.Text) _caption.Text = caption;
        _value.Text = Format(current);
        _value.Visibility = Tile.Flag("showValue", true) || !current.Value.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (warning) _value.Foreground = _warning;
        else if (!SystemParameters.HighContrast && Tile.Get("valueColor") is { Length: > 0 } color)
            _value.Foreground = new SolidColorBrush(TileResources.Color(color, Colors.White));
        else _value.ClearValue(TextBlock.ForegroundProperty);
        var lines = metrics.Where(m => m.Label != metric).Select(m => m.Label + " " + Format(m)).ToList();
        if (!string.IsNullOrEmpty(reading?.Device) && name != reading.Device) lines.Add(reading.Device);
        _supplement = lines.ToArray();
        var summary = $"{name} {metric} {_value.Text}\n" + string.Join('\n', lines);
        ToolTip = summary.TrimEnd();
        AutomationProperties.SetName(this, summary);
        _graph.Push(current, warning ? _warning : _plain);
        ArrangeContent();
    }

    private sealed class MonitorGraph(HomeTile tile) : FrameworkElement
    {
        public string Mode { get; } = tile.Get("chart", "折线图");
        private readonly int _length = tile.Int("historyLength", 60, 5, 600);
        private readonly Queue<double?> _samples = new();
        private Brush _brush = Brushes.Transparent;
        private double _limit = 1;
        private double? _current;

        public void Push(SystemMetric metric, Brush brush)
        {
            _brush = brush;
            _current = metric.Value;
            _samples.Enqueue(_current);
            while (_samples.Count > _length) _samples.Dequeue();
            _limit = tile.Num("chartMax", 0, 0, 1000000);
            if (_limit <= 0) _limit = metric.Maximum ?? Math.Max(.001, (_samples.Max() ?? 1) * 1.15);
            if (_limit <= 0) _limit = 1;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_current == null || ActualWidth < 4 || ActualHeight < 4) return;
            double thickness = Math.Min(tile.Num("chartStroke", 3, 1, 12), Math.Min(ActualWidth, ActualHeight) / 4);
            double width = ActualWidth - thickness, height = ActualHeight - thickness;
            double progress = Math.Clamp(_current.Value / _limit, 0, 1);
            var line = new Pen(_brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            dc.PushTransform(new TranslateTransform(thickness / 2, thickness / 2));
            if (Mode == "进度条")
            {
                Point start = new(0, height / 2);
                dc.PushOpacity(.24);
                dc.DrawLine(line, start, new(width, height / 2));
                dc.Pop();
                if (progress > 0) dc.DrawLine(line, start, new(width * progress, height / 2));
            }
            else if (Mode is "环形进度" or "仪表盘")
            {
                double radius = Math.Min(width, height) / 2;
                double start = Mode == "仪表盘" ? .75 * Math.PI : -.5 * Math.PI;
                double extent = Mode == "仪表盘" ? 1.5 * Math.PI : 2 * Math.PI;
                Point At(double angle) => new(width / 2 + radius * Math.Cos(angle), height / 2 + radius * Math.Sin(angle));
                void Arc(double radians)
                {
                    if (radians <= 0) return;
                    if (radians >= 2 * Math.PI)
                    {
                        dc.DrawEllipse(null, line, new(width / 2, height / 2), radius, radius);
                        return;
                    }
                    var shape = new StreamGeometry();
                    using (var writer = shape.Open())
                    {
                        writer.BeginFigure(At(start), false, false);
                        writer.ArcTo(At(start + radians), new(radius, radius), 0, radians > Math.PI, SweepDirection.Clockwise, true, false);
                    }
                    shape.Freeze();
                    dc.DrawGeometry(null, line, shape);
                }
                dc.PushOpacity(.24);
                Arc(extent);
                dc.Pop();
                Arc(progress * extent);
                if (Mode == "仪表盘") dc.DrawEllipse(_brush, null, At(start + progress * extent), thickness, thickness);
            }
            else if (Mode is "折线图" or "面积图")
            {
                var graph = new StreamGeometry();
                using (var path = graph.Open())
                {
                    int i = _length - _samples.Count;
                    Point? last = null;
                    void Close()
                    {
                        if (last.HasValue && Mode == "面积图") path.LineTo(new(last.Value.X, height), false, false);
                        last = null;
                    }
                    foreach (double? sample in _samples)
                    {
                        double x = width * i++ / (_length - 1);
                        if (!sample.HasValue) { Close(); continue; }
                        Point point = new(x, height * (1 - Math.Clamp(sample.Value / _limit, 0, 1)));
                        if (!last.HasValue)
                        {
                            if (Mode == "面积图")
                            {
                                path.BeginFigure(new(x, height), true, true);
                                path.LineTo(point, false, false);
                            }
                            else path.BeginFigure(point, false, false);
                        }
                        else path.LineTo(point, true, true);
                        last = point;
                    }
                    Close();
                }
                graph.Freeze();
                if (Mode == "面积图")
                {
                    dc.PushOpacity(tile.Num("chartFill", 25, 0, 100) / 100);
                    dc.DrawGeometry(_brush, null, graph);
                    dc.Pop();
                }
                dc.DrawGeometry(null, line, graph);
                dc.DrawEllipse(_brush, null, new(width, height * (1 - progress)), thickness / 2, thickness / 2);
            }
            dc.Pop();
        }
    }
}
