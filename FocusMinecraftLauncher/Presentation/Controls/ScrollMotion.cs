using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FocusMinecraftLauncher.Presentation.Controls;

/// <summary>将连续滚轮输入合并到滚动目标。拖动与键盘仍由原生控件处理。</summary>
public static class ScrollMotion
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(ScrollMotion), new PropertyMetadata(false, EnabledChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(WheelAnimation), typeof(ScrollMotion));

    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);

    internal static bool IsAllowed(DependencyObject target) =>
        ThemeVisuals.GetMotionAllowed(target) && SystemParameters.ClientAreaAnimation;

    private static void EnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not ScrollViewer viewer) return;
        if (e.NewValue is true) viewer.PreviewMouseWheel += PreviewWheel;
        else
        {
            viewer.PreviewMouseWheel -= PreviewWheel;
            Cancel(viewer);
            viewer.ClearValue(StateProperty);
        }
    }

    private static void PreviewWheel(object sender, MouseWheelEventArgs e)
    {
        var viewer = (ScrollViewer)sender;
        if (Keyboard.Modifiers != ModifierKeys.None) return;

        var current = e.OriginalSource as DependencyObject;
        while (current != null && current != viewer)
        {
            // 内层滚动容器、输入框和选择控件先处理自己的滚轮。
            if (current is TextBoxBase or ComboBox or Slider ||
                current is ScrollViewer inner && inner.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled)
                return;
            current = current switch
            {
                Visual visual => VisualTreeHelper.GetParent(visual),
                FrameworkContentElement content => content.Parent ?? ContentOperations.GetParent(content),
                _ => null
            };
        }

        if (current == viewer && TryScroll(viewer, e.Delta)) e.Handled = true;
    }

    internal static bool TryScroll(ScrollViewer viewer, int delta)
    {
        if (delta == 0 || !GetEnabled(viewer) || !IsAllowed(viewer) || !viewer.IsVisible ||
            viewer.TemplatedParent is TextBoxBase || viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled ||
            viewer.ScrollableHeight <= 0 || !UsesPixelOffsets(viewer))
            return false;

        var lines = SystemParameters.WheelScrollLines;
        if (lines == 0) return true;
        var distance = lines < 0 ? viewer.ViewportHeight : lines * 16d;
        var step = -delta / (double)Mouse.MouseWheelDeltaForOneLine * distance;
        if (viewer.GetValue(StateProperty) is not WheelAnimation animation)
        {
            animation = new WheelAnimation(viewer);
            viewer.SetValue(StateProperty, animation);
        }
        return animation.Advance(step);
    }

    private static bool UsesPixelOffsets(ScrollViewer viewer)
    {
        if (!viewer.CanContentScroll) return true;
        if (viewer.TemplatedParent is ItemsControl owner && VirtualizingPanel.GetScrollUnit(owner) == ScrollUnit.Pixel)
            return true;
        return viewer.Template?.FindName("PART_ScrollContentPresenter", viewer) is IScrollInfo scroll
            && ReferenceEquals(scroll.ScrollOwner, viewer);
    }

    internal static void Cancel(DependencyObject target)
    {
        if (target.GetValue(StateProperty) is WheelAnimation animation) animation.Stop();
    }

    private sealed class WheelAnimation(ScrollViewer viewer)
    {
        private const double DurationMs = 145;
        private const double OffsetTolerance = 0.5;
        private bool _active;
        private long _started;
        private double _start, _target, _requested;

        internal bool Advance(double step)
        {
            var offset = viewer.VerticalOffset;
            // 同向滚轮累计剩余距离，反向时从当前可见位置立即转向。
            var origin = _active && Math.Sign(_target - offset) == Math.Sign(step) ? _target : offset;
            var next = Math.Clamp(origin + step, 0, viewer.ScrollableHeight);
            if (Math.Abs(next - offset) < 0.01)
            {
                Stop();
                return false;
            }
            if (_active && Math.Abs(next - _target) < 0.01) return true;

            _start = offset;
            _target = next;
            _started = Stopwatch.GetTimestamp();
            if (_active) return true;
            _requested = offset;
            _active = true;
            CompositionTarget.Rendering += Render;
            viewer.Unloaded += Input;
            viewer.IsVisibleChanged += Changed;
            viewer.DataContextChanged += Changed;
            viewer.PreviewMouseDown += Input;
            viewer.PreviewKeyDown += Input;
            viewer.ScrollChanged += ScrollChanged;
            return true;
        }

        private void Render(object? sender, EventArgs e)
        {
            if (!IsAllowed(viewer))
            {
                Stop();
                return;
            }

            var progress = Math.Min(1, Stopwatch.GetElapsedTime(_started).TotalMilliseconds / DurationMs);
            var remaining = 1 - progress;
            var target = Math.Min(_target, viewer.ScrollableHeight);
            var offset = _start + (target - _start) * (1 - remaining * remaining * remaining);
            offset = Math.Clamp(offset, 0, viewer.ScrollableHeight);
            if (progress >= 1 || Math.Abs(offset - _requested) >= OffsetTolerance)
            {
                _requested = offset;
                viewer.ScrollToVerticalOffset(offset);
            }
            if (progress >= 1) Stop();
        }

        private void ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (ReferenceEquals(e.OriginalSource, viewer) && e.VerticalChange != 0
                && Math.Abs(e.VerticalOffset - Math.Clamp(_requested, 0, viewer.ScrollableHeight)) > 1)
                Stop();
        }

        private void Input(object sender, RoutedEventArgs e) => Stop();
        private void Changed(object sender, DependencyPropertyChangedEventArgs e) => Stop();

        internal void Stop()
        {
            if (!_active) return;
            _active = false;
            CompositionTarget.Rendering -= Render;
            viewer.Unloaded -= Input;
            viewer.IsVisibleChanged -= Changed;
            viewer.DataContextChanged -= Changed;
            viewer.PreviewMouseDown -= Input;
            viewer.PreviewKeyDown -= Input;
            viewer.ScrollChanged -= ScrollChanged;
        }
    }
}

/// <summary>在现有主题透明度之间过渡，不改变滑块大小和命中区域。</summary>
public sealed class ScrollThumbChrome : Border
{
    public static readonly DependencyProperty TargetOpacityProperty = DependencyProperty.Register(
        nameof(TargetOpacity), typeof(double), typeof(ScrollThumbChrome),
        new PropertyMetadata(1d, (sender, _) => ((ScrollThumbChrome)sender).Transition()));

    public double TargetOpacity { get => (double)GetValue(TargetOpacityProperty); set => SetValue(TargetOpacityProperty, value); }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ThemeVisuals.MotionAllowedProperty && e.NewValue is false) Transition();
    }

    private void Transition()
    {
        var from = Opacity;
        var target = TargetOpacity;
        BeginAnimation(OpacityProperty, null);
        Opacity = target;
        if (!IsLoaded || !ScrollMotion.IsAllowed(this) || Math.Abs(target - from) < 0.001) return;

        BeginAnimation(OpacityProperty,
            new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(target > from ? 120 : 150))
            {
                DecelerationRatio = 0.7,
                FillBehavior = FillBehavior.Stop
            },
            HandoffBehavior.SnapshotAndReplace);
    }
}
