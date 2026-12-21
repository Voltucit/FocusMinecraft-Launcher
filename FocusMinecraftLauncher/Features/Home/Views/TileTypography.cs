using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Documents;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal static class TileTypography
{
    internal static FontFamily? Family(string name) =>
        name.Length is > 0 and <= 160 && name.IndexOfAny(['/', '\\', ':', '#', '@']) < 0 ? new FontFamily(name) : null;

    public static void Apply(TextBlock label, HomeTile tile, string prefix)
    {
        if (tile.Get("alignX") is { Length: > 0 } align)
            label.TextAlignment = align switch { "靠左" => TextAlignment.Left, "靠右" => TextAlignment.Right, _ => TextAlignment.Center };
        if (tile.Get("alignY") is { Length: > 0 } vertical)
            label.VerticalAlignment = vertical switch { "顶部" => VerticalAlignment.Top, "底部" => VerticalAlignment.Bottom, _ => VerticalAlignment.Center };
        if (Family(tile.Get(prefix + "Font")) is { } family) label.FontFamily = family;
        if (tile.Num(prefix + "Size") > 0) label.FontSize = tile.Num(prefix + "Size", 16, 12, 128);
        if (!SystemParameters.HighContrast && tile.Get(prefix + "Color").Length > 0)
            label.Foreground = new SolidColorBrush(TileResources.Color(tile.Get(prefix + "Color"), Colors.White));
    }

    public static FrameworkElement Note(HomeTile tile) => Label(tile, "body", tile.Value.Length == 0 ? "请输入文字" : tile.Value);

    public static FrameworkElement Label(HomeTile t, string key, string text)
    {
        bool body = key == "body";
        bool wrap = t.Flag(key+"Wrap", body);
        string overflow = t.Get(key+"Overflow", "省略");
        var label = new TextBlock
        {
            Text = text, TextAlignment = t.Get("alignX") switch { "靠左" => TextAlignment.Left, "靠右" => TextAlignment.Right, _ => TextAlignment.Center },
            FontSize = body ? t.FontSize : key == "title" ? 16 : 12,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = overflow == "省略" ? TextTrimming.CharacterEllipsis : TextTrimming.None,
            FontWeight = t.Get(key+"Weight", key == "title" ? "半粗" : "常规") switch
            {
                "粗体" => FontWeights.Bold, "半粗" => FontWeights.SemiBold, "细体" => FontWeights.Light, _ => FontWeights.Normal
            },
            FontStyle = t.Flag(key+"Italic") ? FontStyles.Italic : FontStyles.Normal,
            Opacity = t.Num(key+"Alpha",100,0,100) / 100,
            VerticalAlignment = t.Get("alignY") switch { "顶部" => VerticalAlignment.Top, "底部" => VerticalAlignment.Bottom, _ => VerticalAlignment.Center },
            ClipToBounds = true
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, key == "subtitle" ? "MutedText" : body && t.Ink == TileInk.Accent ? "AccentText" : "AppText");
        Apply(label, t, key);
        var leading = t.Num(key+"Leading",0,0,64);
        if (leading > 0) label.LineHeight = label.FontSize * 1.35 + leading;
        var spacing = t.Num(key+"Tracking",0,0,32);
        double stroke = t.Num(key+"Stroke",0,0,8);
        FrameworkElement result = label;
        if (spacing > 0 || stroke > 0)
        {
            result = new StyledLabel(label, spacing, stroke, TileResources.Color(t.Get(key+"Outline"), Colors.Black));
        }
        if (t.Flag(key+"Shadow")) result.Effect = new DropShadowEffect { ShadowDepth = 2, BlurRadius = 4, Opacity = .6 };
        return overflow != "滚动" ? result : new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
            VerticalContentAlignment = label.VerticalAlignment, Content = result
        };
    }

    // 逐字形绘制仅用于带字距或描边的文字。按文本元素分割以保留代理对和组合字符。
    private sealed class StyledLabel : Control
    {
        private readonly string Text;
        private readonly TextAlignment TextAlignment;
        private readonly TextTrimming TextTrimming;
        private readonly TextWrapping TextWrapping;
        private readonly double LineHeight;
        private readonly double _tracking;
        private readonly Pen? _pen;
        public StyledLabel(TextBlock label, double tracking, double stroke, Color color)
        {
            _tracking = tracking;
            if (stroke > 0) _pen = new Pen(new SolidColorBrush(color), stroke) { LineJoin = PenLineJoin.Round };
            Text = label.Text.Length <= 4096 ? label.Text : label.Text[..4096];
            TextAlignment = label.TextAlignment;
            FontSize = label.FontSize;
            FontFamily = label.FontFamily;
            FontWeight = label.FontWeight;
            FontStyle = label.FontStyle;
            TextTrimming = label.TextTrimming;
            TextWrapping = label.TextWrapping;
            LineHeight = label.LineHeight;
            Opacity = label.Opacity;
            VerticalAlignment = label.VerticalAlignment;
            ClipToBounds = true;
            if (label.Foreground is { } brush) Foreground = brush;
            else SetResourceReference(ForegroundProperty, "AppText");
        }

        protected override Size MeasureOverride(Size constraint) => Layout(null, constraint);
        protected override void OnRender(DrawingContext drawingContext) => Layout(drawingContext, RenderSize);

        private Size Layout(DrawingContext? dc, Size bounds)
        {
            double line = double.IsNaN(LineHeight) ? FontSize * 1.4 : LineHeight;
            var face = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            FormattedText Format(string s) => new(s, CultureInfo.CurrentUICulture, FlowDirection, face, FontSize, Foreground ?? Brushes.Black, dpi);
            double x = 0, y = 0, max = 0;
            var row = new List<FormattedText>();
            void Flush()
            {
                double width = Math.Max(0, x - _tracking);
                max = Math.Max(max, width);
                if (dc != null)
                {
                    double pos = Math.Max(0, TextAlignment switch
                    {
                        TextAlignment.Right => bounds.Width - width, TextAlignment.Center => (bounds.Width - width) / 2, _ => 0
                    });
                    foreach (var glyph in row)
                    {
                        var point = new Point(pos, y + (line - glyph.Height) / 2);
                        if (_pen != null) dc.DrawGeometry(null, _pen, glyph.BuildGeometry(point));
                        dc.DrawText(glyph, point);
                        pos += glyph.WidthIncludingTrailingWhitespace + _tracking;
                    }
                }
                y += line;
                row.Clear();
                x = 0;
            }
            var iterator = StringInfo.GetTextElementEnumerator(Text.Replace("\r", ""));
            while (iterator.MoveNext())
            {
                var s = iterator.GetTextElement();
                if (s == "\n") { Flush(); continue; }
                var g = Format(s);
                if (x > 0 && x + g.WidthIncludingTrailingWhitespace > bounds.Width)
                {
                    if (TextWrapping == TextWrapping.NoWrap || y + 2 * line > bounds.Height)
                    {
                        if (TextTrimming != TextTrimming.None)
                        {
                            var end = Format("…");
                            while (row.Count > 0 && x + end.Width > bounds.Width)
                            { x -= row[^1].WidthIncludingTrailingWhitespace + _tracking; row.RemoveAt(row.Count - 1); }
                            row.Add(end);
                            x += end.Width + _tracking;
                        }
                        break;
                    }
                    Flush();
                }
                row.Add(g);
                x += g.WidthIncludingTrailingWhitespace + _tracking;
            }
            Flush();
            return new Size(Math.Min(bounds.Width, max), Math.Min(bounds.Height, y));
        }
    }
}
