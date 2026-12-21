using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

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
        if (delta == 0 || !GetEnabled(viewer) || !UiMotion.Allowed(viewer) || !viewer.IsVisible ||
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
        private long _lastInput, _lastFrame;
        private double _position, _target, _requested;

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

            _lastInput = Stopwatch.GetTimestamp();
            // 高频滚轮消息只更新目标，保留上一帧的时间基准，避免帧间重置导致停顿。
            if (!_active || Math.Sign(_target - offset) != Math.Sign(step))
            {
                _position = offset;
                _lastFrame = _lastInput;
            }
            _target = next;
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
            if (!UiMotion.Allowed(viewer))
            {
                Stop();
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(_lastFrame, now).TotalMilliseconds;
            var timeLeft = DurationMs - Math.Max(0, Stopwatch.GetElapsedTime(_lastInput, _lastFrame).TotalMilliseconds);
            _lastFrame = now;
            var progress = timeLeft <= 0 ? 1 : Math.Min(1, elapsed / timeLeft);
            var remaining = 1 - progress;
            var target = Math.Min(_target, viewer.ScrollableHeight);
            _position = target + (_position - target) * remaining * remaining * remaining;
            var offset = Math.Clamp(_position, 0, viewer.ScrollableHeight);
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
