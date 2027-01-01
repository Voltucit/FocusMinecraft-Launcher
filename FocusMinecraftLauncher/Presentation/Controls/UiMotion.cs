using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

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
        ThemeVisuals.GetMotionAllowed(element) && ThemeVisuals.GetWindowActive(element)
        && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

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

    // 内联确认、编辑和授权面板只在出现时过渡，收起立即释放焦点和布局空间。
    public static readonly DependencyProperty RevealProperty = DependencyProperty.RegisterAttached(
        "Reveal", typeof(bool), typeof(UiMotion), new PropertyMetadata(false, (sender, e) =>
        {
            if (sender is not FrameworkElement panel) return;
            if (e.NewValue is true) panel.IsVisibleChanged += RevealChanged;
            else panel.IsVisibleChanged -= RevealChanged;
        }));
    public static bool GetReveal(DependencyObject target) => (bool)target.GetValue(RevealProperty);
    public static void SetReveal(DependencyObject target, bool value) => target.SetValue(RevealProperty, value);

    private static void RevealChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement { IsLoaded: true } panel || e.NewValue is not true) return;
        if (panel is ButtonBase) ShowOverlay(panel);
        else Arrive(panel, 5, vertical: true);
    }

    private static readonly DependencyProperty RouteMotionProperty = DependencyProperty.RegisterAttached(
        "RouteMotion", typeof(RouteMotion), typeof(UiMotion));

    private static void RouteChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement { IsLoaded: true, IsVisible: true } host ||
            e.OldValue == null || Equals(e.OldValue, e.NewValue) || !Allowed(host)) return;
        if (host.GetValue(RouteMotionProperty) is not RouteMotion motion)
        {
            motion = new RouteMotion(host);
            host.SetValue(RouteMotionProperty, motion);
        }
        motion.Schedule(e.OldValue);
    }

    // 保留即时导航，只在绘制前过渡到最后一次选择。同帧来回切换时无需重新淡入。
    private sealed class RouteMotion(FrameworkElement host)
    {
        private object? _from;
        private long _lastStart;
        private DispatcherOperation? _pending;

        public void Schedule(object from)
        {
            if (_pending != null) return;
            _from = from;
            _pending = host.Dispatcher.InvokeAsync(Apply, DispatcherPriority.Render);
        }

        public void Cancel()
        {
            _pending?.Abort();
            _pending = null;
            _from = null;
            _lastStart = 0;
        }

        private void Apply()
        {
            var from = _from;
            _pending = null;
            _from = null;
            var to = GetRoute(host);
            if (!host.IsLoaded || !host.IsVisible || to == null || Equals(from, to) || !Allowed(host)) return;
            var direction = (from, to) switch
            {
                (int before, int after) => after.CompareTo(before),
                (_, true) => -1,
                _ => 1
            };
            var now = Environment.TickCount64;
            bool interrupted = _lastStart != 0 && now - _lastStart < 205;
            _lastStart = now;
            Arrive(host, 8 * direction, vertical: host is ContentControl && to is int, interrupted: interrupted);
        }
    }

    internal static void Arrive(FrameworkElement host, double distance = 6, bool vertical = false, bool interrupted = false)
    {
        if (!Allowed(host)) return;
        // 连续切页时保持当前亮度，避免反复闪白。位移仅作用于专用内容宿主。
        var target = (double)host.GetAnimationBaseValue(UIElement.OpacityProperty);
        var opacity = interrupted || host.Opacity < target ? host.Opacity : target * .55;
        host.BeginAnimation(UIElement.OpacityProperty, Math.Abs(opacity - target) < .001
            ? null : Tween(opacity, target, interrupted ? 90 : 155));
        if (host.RenderTransform == Transform.Identity) host.RenderTransform = new TranslateTransform();
        if (host.RenderTransform is not TranslateTransform { IsFrozen: false } offset) return;
        var axis = vertical ? TranslateTransform.YProperty : TranslateTransform.XProperty;
        var current = (double)offset.GetValue(axis);
        var start = interrupted || Math.Abs(current) > .1 ? current : distance;
        offset.BeginAnimation(axis, Math.Abs(start) < .1 ? null : Tween(start, 0, interrupted ? 125 : 205));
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
            if (dialog.Content is FrameworkElement surface) Arrive(surface, vertical: true);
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

    // 类处理器也覆盖动态创建的控件。只在交互时分配变换，不给每个列表项注册监听器。
    internal static void RegisterInteractions()
    {
        foreach (var type in new[] { typeof(ButtonBase), typeof(TabItem), typeof(ComboBox) })
        {
            EventManager.RegisterClassHandler(type, Mouse.MouseEnterEvent, new MouseEventHandler(HoverChanged));
            EventManager.RegisterClassHandler(type, Mouse.MouseLeaveEvent, new MouseEventHandler(HoverChanged));
        }
        EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent, new RoutedEventHandler(Clicked), true);
        EventManager.RegisterClassHandler(typeof(Thumb), Thumb.DragStartedEvent,
            new DragStartedEventHandler((sender, _) => DragThumb((Thumb)sender, true)), true);
        EventManager.RegisterClassHandler(typeof(Thumb), Thumb.DragCompletedEvent,
            new DragCompletedEventHandler((sender, _) => DragThumb((Thumb)sender, false)), true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler(MenuOpened));
        foreach (var type in new[] { typeof(TextBoxBase), typeof(PasswordBox), typeof(ComboBox), typeof(ListBoxItem),
                     typeof(TabItem), typeof(TreeViewItem), typeof(MenuItem), typeof(Slider) })
            EventManager.RegisterClassHandler(type, Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(Focused), true);
    }

    private static void MenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu && Allowed(menu.PlacementTarget ?? menu)) Arrive(menu, -4, vertical: true);
    }

    private static void Focused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not Control control || !ReferenceEquals(e.NewFocus, control) || !CanAnimate(control)
            || SoftMotion.GetEnabled(control) || control.Opacity != 1) return;
        control.BeginAnimation(UIElement.OpacityProperty, Tween(.82, 1, Release));
    }

    private static bool CanAnimate(Control control) =>
        control.IsLoaded && control.IsVisible && control.IsEnabled && Allowed(control);

    private static ScaleTransform? FeedbackScale(Control control)
    {
        if (control.GetValue(PressScaleProperty) is ScaleTransform scale)
            return ReferenceEquals(control.RenderTransform, scale) ? scale : null;
        // 保留编辑器拖拽、磁贴和自定义模板自己的变换。
        if (control.RenderTransform != Transform.Identity ||
            control.ReadLocalValue(UIElement.RenderTransformProperty) != DependencyProperty.UnsetValue) return null;
        scale = new ScaleTransform();
        control.SetValue(PressScaleProperty, scale);
        control.RenderTransformOrigin = new Point(.5, .5);
        control.RenderTransform = scale;
        return scale;
    }

    private static void DragThumb(Thumb thumb, bool dragging)
    {
        if (thumb.TemplatedParent is not Slider || (dragging && !CanAnimate(thumb))) return;
        SetScale(thumb, dragging ? 1.16 : 1, !CanAnimate(thumb) ? 0 : dragging ? Hover : Release);
    }

    private static void HoverChanged(object sender, MouseEventArgs e)
    {
        if (sender is not Control control || control is RepeatButton || SoftMotion.GetEnabled(control)
            || control.TemplatedParent is ComboBox or Slider or ScrollBar || GetPressed(control)) return;
        UpdateScale(control, false);
    }

    private static void PressChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not ButtonBase button) return;
        SoftMotion.RefreshPress(button);
        UpdateScale(button, e.NewValue is true);
    }

    private static void UpdateScale(Control control, bool down)
    {
        var animate = CanAnimate(control);
        var hover = animate && control.IsMouseOver && !SoftMotion.GetEnabled(control);
        var span = Math.Max(1, Math.Max(control.ActualWidth, control.ActualHeight));
        var value = animate && down ? 1 - Math.Min(.025, 3 / span) : hover ? 1 + Math.Min(.012, 1.6 / span) : 1;
        SetScale(control, value, !animate ? 0 : down ? Press : hover ? Hover : Release);
    }

    private static void SetScale(Control control, double value, int duration)
    {
        if (value == 1 && control.GetValue(PressScaleProperty) == null) return;
        if (FeedbackScale(control) is not { } scale) return;
        Move(scale, ScaleTransform.ScaleXProperty, value, duration);
        Move(scale, ScaleTransform.ScaleYProperty, value, duration);
    }

    private static void Clicked(object sender, RoutedEventArgs e)
    {
        // 独立模板、单选按钮和键盘直接激活可能没有 IsPressed 过渡。
        if (sender is not ButtonBase button || !ReferenceEquals(e.OriginalSource, button) || button is RepeatButton
            || button.TemplatedParent is ComboBox or Slider or ScrollBar || !CanAnimate(button) || GetPressed(button)
            || FeedbackScale(button) is not { } scale) return;
        // FillBehavior.Stop 结束后仍可能保留动画时钟，只跳过实际进行中的按压和回弹。
        if (Math.Abs(scale.ScaleX - (double)scale.GetAnimationBaseValue(ScaleTransform.ScaleXProperty)) > .001) return;
        var from = 1 - Math.Min(.022, 3 / Math.Max(1, button.ActualWidth));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, Tween(from, scale.ScaleX, Release));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, Tween(from, scale.ScaleY, Release));
    }

    internal static void StopFeedback(DependencyObject target)
    {
        if (target.GetValue(PressScaleProperty) is ScaleTransform scale)
        {
            Move(scale, ScaleTransform.ScaleXProperty, 1, 0);
            Move(scale, ScaleTransform.ScaleYProperty, 1, 0);
        }
        if (target is System.Windows.Controls.ScrollViewer) ScrollMotion.Cancel(target);
        if (target.GetValue(RouteMotionProperty) is RouteMotion motion) motion.Cancel();
        if (target is FrameworkElement host && (GetRoute(host) != null || GetReveal(host)))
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
