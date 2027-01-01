using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed partial class TileSurface : TileWidget
{
    private readonly Grid _panel = new();
    private readonly Grid _content = new();
    private readonly Border _plate = new();
    private readonly Border _edge = new() { IsHitTestVisible = false };
    private readonly Border _highlight = new() { IsHitTestVisible = false, Opacity = 0 };
    private readonly Grid _clip = new() { ClipToBounds = true };
    private readonly List<(Image Image, string Path)> _images = [];
    private readonly List<(string Name, Grid Element)> _parts = [];
    private FrameworkElement? _widget;
    private Border? _backdrop;
    private readonly Grid _layer = new() { RenderTransformOrigin = new Point(.5,.5) };
    private readonly RotateTransform _rotation = new();
    private (bool Horizontal, bool Compact, bool Tiny)? _arranged;
    private CancellationToken _lifetime;
    private bool _entered;

    public static TextBlock Message(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6), ToolTip = text
    };

    public TileSurface(TileContext context) : base(context)
    {
        DataContext = context.Home;
        Background = Brushes.Transparent;
        _layer.RenderTransform = _rotation;
        Children.Add(_layer);
        _layer.Children.Add(_panel);
        _panel.RenderTransformOrigin = new Point(.5, .5);
        _panel.RenderTransform = new TransformGroup { Children = { _zoom, _lift } };
        _panel.Children.Add(_clip);
        _panel.Children.Add(_edge);
        _panel.Children.Add(_highlight);
        _highlight.SetResourceReference(Border.BackgroundProperty, "ControlHover");
        _clip.Children.Add(_plate);
        _clip.Children.Add(_content);
        _clip.SizeChanged += (_, _) => { ClipCorners(); FitPadding(); };
        _content.SizeChanged += (_, _) => ArrangeParts();
        ApplySurface();
        BuildParts(true);
        ConfigureInput();
        AttachInput();
        CheckState();
        Unloaded += (_, _) => StopConditionClock();
    }

    private FrameworkElement Icon()
    {
        var size = Tile.Num("iconSize", 24, 12, 144);
        var glyph = new TextBlock
        {
            FontFamily = new FontFamily("Segoe MDL2 Assets"), Text = TileRegistry.Get(Tile.Kind).Icon,
            FontSize = size, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
        };
        var brush = new SolidColorBrush(TileResources.Color(Tile.Get("iconColor"), Colors.White));
        if (Tile.Get("iconColor").Length > 0) glyph.Foreground = brush;
        else glyph.SetResourceReference(TextBlock.ForegroundProperty, "AppText");
        var icon = new Grid
        {
            Width = size, Height = size, RenderTransformOrigin = new Point(.5,.5),
            RenderTransform = new RotateTransform(Tile.Num("iconAngle",0,-180,180)), Opacity = Tile.Num("iconAlpha",100,0,100) / 100
        };
        icon.Children.Add(glyph);
        if (!string.IsNullOrWhiteSpace(Tile.Get("iconPath")))
        {
            var image = new Image { Stretch = Stretch.Uniform };
            _images.Add((image, Tile.Get("iconPath")));
            if (Active) _ = LoadAsync(image,Tile.Get("iconPath"),_lifetime);
            icon.Children.Add(image);
            if (Tile.Get("iconColor").Length > 0)
                icon.Children.Add(new Border { Background = brush, OpacityMask = new VisualBrush(image) });
        }
        return icon;
    }

    private void ArrangeParts()
    {
        var t = Tile;
        bool horizontal = t.Get("stack") switch
        {
            "水平" => true, "垂直" or "居中" => false,
            _ => _content.ActualWidth >= 240 && _content.ActualHeight is > 0 and < 120
        };
        // 窄磁贴优先给主内容留出空间，随容器宽高切换次要元素，不缩放控件和字体。
        var width = _content.ActualWidth;
        var height = _content.ActualHeight;
        bool compact = _widget != null && (width < 130 || height < (horizontal ? 52 : 94));
        bool tiny = _widget != null && (width < 86 || height < (horizontal ? 38 : 64));
        if (_arranged == (horizontal, compact, tiny)) return;
        _arranged = (horizontal, compact, tiny);
        _content.ColumnDefinitions.Clear();
        _content.RowDefinitions.Clear();
        bool centered = t.Get("stack") == "居中";
        _content.VerticalAlignment = centered || _widget == null ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        _content.HorizontalAlignment = centered ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        int i = 0;
        string? previous = null;
        foreach (var (name, wrapper) in _parts)
        {
            bool hidden = name == "副标题" ? compact : name == "图标" ? compact : name == "标题" && tiny;
            wrapper.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
            if (hidden) continue;
            bool body = name == "内容";
            var length = body ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            double gap = i == 0 ? 0 : t.Num(name == "图标" || previous == "图标" ? "iconGap" : "gapInner", 6, 0, 48);
            wrapper.Margin = horizontal ? new Thickness(gap,0,0,0) : new Thickness(0,gap,0,0);
            SetColumn(wrapper,horizontal ? i : 0);
            SetRow(wrapper,horizontal ? 0 : i);
            if (horizontal)
                _content.ColumnDefinitions.Add(new ColumnDefinition { Width = !body && name != "图标" ? new GridLength(.6,GridUnitType.Star) : length });
            else _content.RowDefinitions.Add(new RowDefinition { Height = length });
            previous = name;
            i++;
        }
    }

    private void PaintPlate()
    {
        var t = Tile;
        _plate.Background = null;
        _edge.BorderThickness = new Thickness(0);
        _edge.BorderBrush = null;
        if (t.Get("bg") != "图片" || SystemParameters.HighContrast)
        {
            _images.RemoveAll(item => item.Image.Parent == _plate);
            _plate.Child = null;
        }
        static SolidColorBrush BrushFor(string color) => new(TileResources.Color(color,Colors.Transparent));
        double R(string part) => t.Num("round"+part,12,0,96);
        foreach (var part in new[] { _plate, _edge, _highlight })
        {
            if (t.Kind == HomeTileKind.Launch && t.Get("launchShape") is "矩形" or "胶囊") part.CornerRadius = new(0);
            else if (t.Get("corner") == "四角独立") part.CornerRadius = new(R("左上"),R("右上"),R("右下"),R("左下"));
            else if (t.Get("corner") == "统一") part.CornerRadius = new(R(""));
            else part.SetResourceReference(Border.CornerRadiusProperty,"CardCornerRadius");
        }
        double alpha = t.Num("bgAlpha",100-t.BackgroundTransparency,0,100) / 100;
        _plate.Opacity = SystemParameters.HighContrast ? 1 : alpha;
        switch (SystemParameters.HighContrast ? "" : t.Get("bg"))
        {
            case "无": break;
            case "图片":
                var path = t.Get("bgPath");
                if (_plate.Child is not Image image || !_images.Contains((image,path)))
                {
                    _images.RemoveAll(item => item.Image.Parent == _plate);
                    image = new Image();
                    _images.Add((image,path));
                    _plate.Child = image;
                    if (Active) _ = LoadAsync(image,path,_lifetime);
                }
                image.Stretch = t.Get("bgFill") switch
                { "拉伸" => Stretch.Fill, "完整" => Stretch.Uniform, "原始" => Stretch.None, _ => Stretch.UniformToFill };
                break;
            case "主题纯色":
                _plate.SetResourceReference(Border.BackgroundProperty,t.Kind == HomeTileKind.Launch ? "PrimaryBackground" : "AppBackground");
                break;
            case "纯色": _plate.Background = BrushFor(t.Get("bgColor","#FF1C2024")); break;
            case "线性渐变" or "径向渐变":
                GradientBrush brush = t.Get("bg") == "径向渐变" ? new RadialGradientBrush() :
                    new LinearGradientBrush(new GradientStopCollection(), t.Num("bgAngle",45,0,360));
                foreach (var item in t.Get("stops","0 #FF0090FF\n100 #FF12A594").Split('\n').Take(32))
                {
                    var parts = item.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var offset) && double.IsFinite(offset))
                        brush.GradientStops.Add(new(TileResources.Color(parts[1],Colors.Transparent), Math.Clamp(offset/100,0,1)));
                }
                _plate.Background = brush;
                break;
            default:
                _plate.SetResourceReference(Border.BackgroundProperty,t.Kind == HomeTileKind.Launch ? "PrimaryBackground" : "Surface");
                break;
        }
        double B(string part) => t.Num("border"+part,1,0,24);
        if (t.Get("border") is "统一" or "四边独立")
        {
            _edge.BorderBrush = BrushFor(t.Get("borderColor","#80FFFFFF"));
            _edge.BorderThickness = t.Get("border") == "统一" ? new(B("Size")) : new(B("左"),B("上"),B("右"),B("下"));
            _edge.Opacity = t.Num("borderAlpha",100,0,100) / 100;
        }
        else if (t.Get("border") != "无" && t.Get("bg") != "无")
        {
            _edge.SetResourceReference(Border.BorderThicknessProperty,"OutlineThickness");
            _edge.SetResourceReference(Border.BorderBrushProperty,"SubtleBorder");
            _edge.Opacity = alpha;
        }
        if (t.Get("shadow") is "阴影" or "发光")
        {
            var c = TileResources.Color(t.Get("shadowColor","#99000000"),Colors.Black);
            var blur = t.Num("shadowBlur",16,0,64);
            var direction = t.Num("shadowDirection",270,0,360);
            var depth = t.Get("shadow") == "发光" ? 0 : t.Num("shadowDepth",4,0,48);
            if (c.A == 0) _panel.Effect = null;
            else if (_panel.Effect is not DropShadowEffect current || current.Color != c ||
                current.BlurRadius != blur || current.Direction != direction || current.ShadowDepth != depth)
            {
                var shadow = new DropShadowEffect { Color = c, Opacity = c.A / 255d,
                    BlurRadius = blur, Direction = direction, ShadowDepth = depth };
                shadow.Freeze();
                _panel.Effect = shadow;
            }
        }
        else _panel.Effect = null;
    }

    private void ClipCorners()
    {
        double w = _clip.ActualWidth, h = _clip.ActualHeight;
        if (Tile.Kind == HomeTileKind.Launch && Tile.Get("launchShape") == "胶囊")
        {
            double radius = Math.Min(w, h) / 2;
            _plate.CornerRadius = _edge.CornerRadius = _highlight.CornerRadius = new(radius);
            var capsule = new RectangleGeometry(new Rect(0, 0, w, h), radius, radius);
            capsule.Freeze();
            _clip.Clip = capsule;
            return;
        }
        var r = _plate.CornerRadius;
        double Limit(double n) => Math.Min(n, Math.Min(w,h) / 2);
        double a = Limit(r.TopLeft), b = Limit(r.TopRight), c = Limit(r.BottomRight), d = Limit(r.BottomLeft);
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(a,0), true, true);
            ctx.LineTo(new(w-b,0), true,false); ctx.QuadraticBezierTo(new(w,0),new(w,b),true,false);
            ctx.LineTo(new(w,h-c),true,false); ctx.QuadraticBezierTo(new(w,h),new(w-c,h),true,false);
            ctx.LineTo(new(d,h),true,false); ctx.QuadraticBezierTo(new(0,h),new(0,h-d),true,false);
            ctx.LineTo(new(0,a),true,false); ctx.QuadraticBezierTo(new(0,0),new(a,0),true,false);
        }
        g.Freeze();
        _clip.Clip = g;
    }

    protected override void Resume(CancellationToken token)
    {
        TileResources.BeginSurface(Home.Session);
        _lifetime = token;
        if (_backdrop != null) WatchBackdrop();
        foreach (var (image,path) in _images)
            if (image.Source == null) _ = LoadAsync(image,path,token);
        Animate(_entered ? "switchMotion" : "enter");
        _entered = true;
    }

    private async Task LoadAsync(Image image, string path, CancellationToken token)
    {
        try
        {
            if (Context.Preview && !TileResources.Local(path)) return;
            var bitmap = await TileResources.ImageAsync(path,token, edge: image.Parent == _plate ? TileResources.EdgeFor(this) : 256);
            if (token.IsCancellationRequested || !_images.Contains((image,path))) return;
            image.Source = bitmap;
            if (image.Parent is Grid grid && grid.Children[0] is TextBlock glyph) glyph.Visibility = Visibility.Collapsed;

        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_images.Contains((image,path))) return;
            if (_plate.Child == image) image.ToolTip = "请重新选择背景图片";
            else ToolTip = "图标不可用，请重新选择";
        }
    }

    protected override void Pause()
    {
        TileResources.EndSurface();
        CancelInput();
        UnwatchBackdrop();
        if (!IsVisible || !InViewport || !IsLoaded || !ThemeVisuals.GetWindowActive(this))
            foreach (var (image,_) in _images) image.Source = null;
    }

    protected override void Release()
    {
        StopConditionClock();
        foreach (var (image,_) in _images) image.Source = null;
        ReleaseWidget();
    }

    private void ReleaseWidget()
    {
        if (_widget is IDisposable target) target.Dispose();
        if (_widget is UniformGrid grid)
            foreach (var surface in grid.Children.OfType<TileSurface>()) surface.Dispose();
        _widget = null;
    }

    internal static FrameworkElement Create(TileContext context)
    {
        try { return new TileSurface(context); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("组件初始化失败 {0}: {1}", context.Tile.Kind, ex.Message);
            return Message("无法显示" + context.Tile.Title + "，请编辑或恢复默认设置");
        }
    }

    public static FrameworkElement Container(TileContext c)
    {
        var visible = c.Tile.Children;
        if (visible.Length == 0) return Message("请在编辑器中添加子组件");
        var grid = new UniformGrid { Columns = c.Tile.Get("flow") switch { "纵向" => 1, "网格" => c.Tile.Int("columns",2,1,8), _ => visible.Length } };
        foreach (var child in visible)
        {
            var item = Create(c with { Tile = child });
            item.Margin = new Thickness(c.Tile.Num("gap",8,0,48)/2);
            grid.Children.Add(item);
        }
        return grid;
    }

    public static FrameworkElement Line(TileContext context)
    {
        var t = context.Tile;
        var line = new Line { StrokeThickness = t.Num("lineSize",2,1,24), StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, Stroke = new SolidColorBrush(TileResources.Color(t.Get("lineColor","#99FFFFFF"),Colors.White)) };
        if (t.Flag("dashed")) line.StrokeDashArray = new DoubleCollection { 3, 2 };
        var canvas = new Canvas { Children = { line } };
        canvas.SizeChanged += (_,_) =>
        {
            var k = t.Num("lineLength",90,1,100) / 200;
            var dx = t.Get("lineOrientation") == "垂直" ? 0 : k;
            var dy = dx == 0 ? k : 0;
            line.X1 = canvas.ActualWidth * (.5 - dx); line.X2 = canvas.ActualWidth * (.5 + dx);
            line.Y1 = canvas.ActualHeight * (.5 - dy); line.Y2 = canvas.ActualHeight * (.5 + dy);
        };
        return canvas;
    }
}
