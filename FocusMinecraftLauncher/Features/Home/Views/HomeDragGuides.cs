using System.Windows;
using System.Windows.Media;

namespace FocusMinecraftLauncher.Features.Home.Views;

// 只替换一个视觉对象的绘图指令。移动参考线和多选框不会改变画布的控件树或触发布局。
public sealed class HomeDragGuides : FrameworkElement
{
    private readonly DrawingVisual _drawing = new();

    public HomeDragGuides() => AddVisualChild(_drawing);

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) =>
        index == 0 ? _drawing : throw new ArgumentOutOfRangeException(nameof(index));

    internal void Clear() => _drawing.RenderOpen().Close();

    internal void Draw(ReadOnlySpan<Rect> boxes, bool valid, double unitX = 1, double unitY = 1,
        double? guideX = null, double? guideY = null)
    {
        using var dc = _drawing.RenderOpen();
        var accent = (Brush)FindResource("FocusRing");
        if (guideX != null || guideY != null)
        {
            var line = new Pen(accent, 1.5);
            if (guideX is { } x) dc.DrawLine(line, new(x * unitX, 0), new(x * unitX, ActualHeight));
            if (guideY is { } y) dc.DrawLine(line, new(0, y * unitY), new(ActualWidth, y * unitY));
        }
        var outline = new Pen(valid ? accent : (Brush)FindResource("ErrorText"), 2);
        var fill = (Brush)FindResource("SelectionBackground");
        var radius = ((CornerRadius)FindResource("Radius6")).TopLeft;
        foreach (var box in boxes)
        {
            var rect = new Rect(box.X * unitX + 1, box.Y * unitY + 1,
                Math.Max(0, box.Width * unitX - 2), Math.Max(0, box.Height * unitY - 2));
            dc.DrawRoundedRectangle(fill, outline, rect, radius, radius);
        }
    }
}
