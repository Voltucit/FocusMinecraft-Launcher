using System.Windows;
using System.Windows.Controls;

namespace FocusMinecraftLauncher.Presentation.Controls;

/// <summary>保留按钮的自然宽度，按行均分剩余空间，键盘顺序与声明顺序一致。</summary>
public sealed class DialogActionsPanel : Panel
{
    private const double Gap = 10;

    // 排列时复用测量阶段的分行，避免 DPI 取整后临时多出没有预留高度的一行。
    private readonly List<(int End, int Count, double Width, double Height)> _rows = [];

    protected override Size MeasureOverride(Size availableSize)
    {
        _rows.Clear();
        var children = InternalChildren;
        int count = 0;
        double width = 0, height = 0, widest = 0, total = 0;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            child.Measure(availableSize);
            if (child.Visibility == Visibility.Collapsed) continue;

            var size = child.DesiredSize;
            if (count > 0 && width + Gap + size.Width > availableSize.Width)
            {
                _rows.Add((i, count, width, height));
                widest = Math.Max(widest, width);
                total += height + Gap;
                count = 0;
                width = height = 0;
            }
            if (count > 0) width += Gap;
            width += size.Width;
            height = Math.Max(height, size.Height);
            count++;
        }
        if (count > 0) _rows.Add((children.Count, count, width, height));
        return new Size(Math.Max(widest, width), total + height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var children = InternalChildren;
        int index = 0;
        double y = 0;
        foreach (var row in _rows)
        {
            var extra = (finalSize.Width - row.Width) / row.Count;
            double x = 0;
            while (index < row.End)
            {
                var child = children[index++];
                if (child.Visibility == Visibility.Collapsed) continue;
                var width = Math.Max(0, child.DesiredSize.Width + extra);
                child.Arrange(new Rect(x, y, width, row.Height));
                x += width + Gap;
            }
            y += row.Height + Gap;
        }
        return finalSize;
    }
}
