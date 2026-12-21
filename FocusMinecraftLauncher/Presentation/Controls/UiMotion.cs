using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FocusMinecraftLauncher.Presentation.Controls;

/// <summary>只在状态切换时创建短动画。最终状态保留在基值里，反向操作从当前画面接续。</summary>
public static class UiMotion
{
    internal const int Press = 85, Hover = 120, Release = 155, Enter = 250, Exit = 200;
    internal static readonly CubicEase Arrival = Curve(EasingMode.EaseOut);
    private static readonly CubicEase Departure = Curve(EasingMode.EaseIn);

    private static CubicEase Curve(EasingMode mode)
    {
        var curve = new CubicEase { EasingMode = mode };
        curve.Freeze();
        return curve;
    }

    internal static bool Allowed(DependencyObject element) =>
        ThemeVisuals.GetMotionAllowed(element) && ThemeVisuals.GetWindowActive(element) && SystemParameters.ClientAreaAnimation;

    internal static DoubleAnimation Tween(double from, double to, double ms, bool exiting = false) =>
        new(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = exiting ? Departure : Arrival,
            FillBehavior = FillBehavior.Stop
        };

    internal static void Move<T>(T target, DependencyProperty property, double value, double ms, bool exiting = false)
        where T : DependencyObject, IAnimatable
    {
        var from = (double)target.GetValue(property);
        if (ms > 0 && (double)target.GetAnimationBaseValue(property) == value) return;
        target.SetValue(property, value);
        target.BeginAnimation(property, ms > 0 && double.IsFinite(from) && Math.Abs(value - from) > .0001
            ? Tween(from, value, ms, exiting) : null);
    }

    // 同一宿主内切换页面时只动内容区，忽略初次加载和相同页面的数据刷新。
    public static readonly DependencyProperty RouteProperty = DependencyProperty.RegisterAttached(
        "Route", typeof(object), typeof(UiMotion), new PropertyMetadata(null, RouteChanged));
    public static void SetRoute(DependencyObject target, object? value) => target.SetValue(RouteProperty, value);
    public static object? GetRoute(DependencyObject target) => target.GetValue(RouteProperty);

    private static void RouteChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement { IsLoaded: true, IsVisible: true } host ||
            e.OldValue == null || e.NewValue == null || Equals(e.OldValue, e.NewValue)) return;
        double direction = (e.OldValue, e.NewValue) switch
        {
            (int before, int after) => Math.Sign(after - before),
            (_, true) => -1,
            _ => 1
        };
        // 纵向菜单驱动内容区，横向标签驱动选项卡的内容呈现器。
        Arrive(host, 8 * direction, vertical: host is System.Windows.Controls.ContentControl && e.NewValue is int);
    }

    internal static void Arrive(FrameworkElement host, double distance = 6, bool vertical = false)
    {
        if (!Allowed(host)) return;
        // 连续切页时保持当前亮度，避免反复闪白。位移仅作用于专用内容宿主。
        var opacity = host.Opacity;
        host.BeginAnimation(UIElement.OpacityProperty, Tween(opacity < 1 ? opacity : .55, 1, 155));
        if (host.RenderTransform == Transform.Identity) host.RenderTransform = new TranslateTransform();
        if (host.RenderTransform is not TranslateTransform { IsFrozen: false } offset) return;
        var axis = vertical ? TranslateTransform.YProperty : TranslateTransform.XProperty;
        var current = (double)offset.GetValue(axis);
        offset.BeginAnimation(axis, Tween(Math.Abs(current) > .1 ? current : distance, 0, 205));
    }

    internal static void PrepareDialog(Window dialog)
    {
        // 独立窗口不会继承主窗口的附加属性。创建 HWND 时 Owner 已确定，首帧之前同步动效设置。
        dialog.SourceInitialized += (_, _) =>
        {
            if ((dialog.Owner ?? Application.Current?.MainWindow) is { } owner && owner != dialog)
                dialog.SetBinding(ThemeVisuals.MotionAllowedProperty, new Binding
                {
                    Source = owner, Path = new PropertyPath("(0)", ThemeVisuals.MotionAllowedProperty), Mode = BindingMode.OneWay
                });
        };
        dialog.Loaded += (_, _) =>
        {
            if (dialog.Content is FrameworkElement surface) ShowOverlay(surface);
        };
    }

    internal static void ShowOverlay(FrameworkElement surface)
    {
        surface.BeginAnimation(UIElement.OpacityProperty, null);
        if (Allowed(surface)) surface.BeginAnimation(UIElement.OpacityProperty, Tween(.15, 1, 175));
    }

    // 由原生 IsPressed 触发，鼠标捕获丢失、空格键和取消按压都沿用 ButtonBase 的状态。
    public static readonly DependencyProperty PressedProperty = DependencyProperty.RegisterAttached(
        "Pressed", typeof(bool), typeof(UiMotion), new PropertyMetadata(false, PressChanged));
    public static void SetPressed(DependencyObject target, bool value) => target.SetValue(PressedProperty, value);
    public static bool GetPressed(DependencyObject target) => (bool)target.GetValue(PressedProperty);
    private static readonly DependencyProperty PressScaleProperty = DependencyProperty.RegisterAttached(
        "PressScale", typeof(ScaleTransform), typeof(UiMotion));

    private static void PressChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not ButtonBase button) return;
        SoftMotion.RefreshPress(button);
        var scale = (ScaleTransform?)button.GetValue(PressScaleProperty);
        var animate = button.IsLoaded && button.IsVisible && button.IsEnabled && Allowed(button);
        var down = animate && e.NewValue is true;
        if (scale == null)
        {
            if (!down || button.RenderTransform != Transform.Identity) return;
            scale = new ScaleTransform();
            button.SetValue(PressScaleProperty, scale);
            button.RenderTransformOrigin = new Point(.5, .5);
            button.RenderTransform = scale;
        }
        // 宽按钮每侧最多向内移动 1.5 DIP。
        var value = down ? 1 - Math.Min(.025, 3 / Math.Max(1, button.ActualWidth)) : 1;
        var duration = !animate ? 0 : down ? Press : Release;
        Move(scale, ScaleTransform.ScaleXProperty, value, duration);
        Move(scale, ScaleTransform.ScaleYProperty, value, duration);
    }

    internal static void StopFeedback(DependencyObject target)
    {
        if (target.GetValue(PressScaleProperty) is ScaleTransform scale)
        {
            Move(scale, ScaleTransform.ScaleXProperty, 1, 0);
            Move(scale, ScaleTransform.ScaleYProperty, 1, 0);
        }
        if (target is System.Windows.Controls.ScrollViewer) ScrollMotion.Cancel(target);
        if (target is FrameworkElement host && GetRoute(host) != null)
        {
            host.BeginAnimation(UIElement.OpacityProperty, null);
            if (host.RenderTransform is TranslateTransform { IsFrozen: false } offset)
            {
                offset.BeginAnimation(TranslateTransform.XProperty, null);
                offset.BeginAnimation(TranslateTransform.YProperty, null);
            }
        }
    }
}
