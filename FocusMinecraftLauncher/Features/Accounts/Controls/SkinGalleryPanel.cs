using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace FocusMinecraftLauncher.Features.Accounts.Controls;

/// <summary>按像素滚动的等高卡片。容器和缩略图共用可见范围，前后各多保留一行。</summary>
public sealed class SkinGalleryPanel : VirtualizingPanel, IScrollInfo
{
    public double CardWidth { get; set; } = 124;
    public double RowHeight { get; set; } = 218;
    public int First { get; private set; }
    public int End { get; private set; }
    public static readonly RoutedEvent RangeChangedEvent = EventManager.RegisterRoutedEvent(
        nameof(RangeChanged), RoutingStrategy.Direct, typeof(RoutedEventHandler), typeof(SkinGalleryPanel));
    public event RoutedEventHandler RangeChanged
    {
        add => AddHandler(RangeChangedEvent, value);
        remove => RemoveHandler(RangeChangedEvent, value);
    }
    private int _columns = 1;
    private bool _itemsChanged = true, _pending;
    private int? _bringIntoView;

    public SkinGalleryPanel()
    {
        Loaded += (_, _) =>
        {
            if (!_pending) RaiseEvent(new RoutedEventArgs(RangeChangedEvent));
        };
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        var count = owner?.Items.Count ?? 0;
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : CardWidth;
        var height = double.IsFinite(availableSize.Height) ? availableSize.Height : RowHeight;
        var columns = Math.Max(1, (int)(width / CardWidth));
        var extent = Math.Ceiling((double)count / columns) * RowHeight;
        var changed = width != ViewportWidth || height != ViewportHeight || extent != ExtentHeight;
        ViewportWidth = width;
        ViewportHeight = height;
        ExtentHeight = extent;
        _columns = columns;
        var offset = _bringIntoView is int index && index < count ? OffsetFor(index) : VerticalOffset;
        _bringIntoView = null;
        var clamped = Math.Clamp(offset, 0, Math.Max(0, extent - height));
        changed |= clamped != VerticalOffset;
        VerticalOffset = clamped;
        if (changed) ScrollOwner?.InvalidateScrollInfo();

        int first = Math.Max(0, (int)(clamped / RowHeight) - 1) * columns;
        int end = Math.Min(count, ((int)Math.Ceiling((clamped + height) / RowHeight) + 1) * columns);
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            var item = generator.IndexFromGeneratorPosition(position);
            if (item >= first && item < end) continue;
            if (generator is IRecyclingItemContainerGenerator pool) pool.Recycle(position, 1);
            else generator.Remove(position, 1);
            RemoveInternalChildRange(i, 1);
        }

        if (first < end)
        {
            var position = generator.GeneratorPositionFromIndex(first);
            using (generator.StartAt(position, GeneratorDirection.Forward, true))
            {
                var cell = new Size(width / columns, RowHeight);
                for (int item = first; item < end; item++)
                {
                    var child = (UIElement)generator.GenerateNext(out bool created);
                    if (created || VisualTreeHelper.GetParent(child) != this)
                    {
                        InsertInternalChild(item - first, child);
                        generator.PrepareItemContainer(child);
                    }
                    child.Measure(cell);
                }
            }
        }

        if (_itemsChanged || first != First || end != End)
        {
            First = first;
            End = end;
            _itemsChanged = false;
            if (!_pending)
            {
                _pending = true;
                Dispatcher.InvokeAsync(() =>
                {
                    _pending = false;
                    if (IsLoaded) RaiseEvent(new RoutedEventArgs(RangeChangedEvent));
                }, DispatcherPriority.Loaded);
            }
        }
        return new Size(width, Math.Min(extent, height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = finalSize.Width / _columns;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = First + i;
            InternalChildren[i].Arrange(new Rect(index % _columns * width,
                index / _columns * RowHeight - VerticalOffset, width, RowHeight));
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move
            && args.ItemUICount > 0)
        {
            var position = args.Action == NotifyCollectionChangedAction.Move ? args.OldPosition : args.Position;
            RemoveInternalChildRange(position.Index, args.ItemUICount);
        }
        _itemsChanged = true;
        InvalidateMeasure();
    }

    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => ViewportWidth;
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset => 0;
    public double VerticalOffset { get; private set; }
    public ScrollViewer? ScrollOwner { get; set; }

    public void SetVerticalOffset(double offset)
    {
        if (double.IsNaN(offset)) return;
        var top = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (top == VerticalOffset) return;
        VerticalOffset = top;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    private double OffsetFor(int index)
    {
        var top = index / _columns * RowHeight;
        if (top < VerticalOffset) return top;
        return Math.Max(VerticalOffset, top + Math.Min(RowHeight, ViewportHeight) - ViewportHeight);
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0) return;
        _bringIntoView = index;
        InvalidateMeasure();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual == this || !IsAncestorOf(visual) || rectangle.IsEmpty) return Rect.Empty;
        var area = visual.TransformToAncestor(this).TransformBounds(rectangle);
        var old = VerticalOffset;
        if (area.Top < 0) SetVerticalOffset(old + area.Top);
        else if (area.Bottom > ViewportHeight) SetVerticalOffset(old + area.Bottom - ViewportHeight);
        area.Offset(0, old - VerticalOffset);
        return Rect.Intersect(area, new Rect(0, 0, ViewportWidth, ViewportHeight));
    }

    public void LineUp() => SetVerticalOffset(VerticalOffset - 32);
    public void LineDown() => SetVerticalOffset(VerticalOffset + 32);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - 96);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + 96);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void PageLeft() { }
    public void PageRight() { }
}
