using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Downloads.Models;
using FocusMinecraftLauncher.Presentation.Controls;
using Wpf.Ui.Controls;

namespace FocusMinecraftLauncher.Features.Downloads.Views;

/// <summary>复用 WPF UI InfoBar，从右侧滑入；重复提示复用同一控件，卸载时停止计时与动画。</summary>
public partial class DownloadNotificationView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    public static readonly DependencyProperty NotificationProperty = DependencyProperty.Register(nameof(Notification),
        typeof(DownloadNotification), typeof(DownloadNotificationView), new PropertyMetadata(null,
            (target, e) => { if (e.NewValue != null) ((DownloadNotificationView)target).ShowNotification(); }));
    public DownloadNotification? Notification { get => (DownloadNotification?)GetValue(NotificationProperty); set => SetValue(NotificationProperty, value); }
    private bool _leaving;

    public DownloadNotificationView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => { if (!IsMouseOver && !IsKeyboardFocusWithin) HideNotification(); };
    }

    private void ShowNotification()
    {
        if (!IsLoaded || Notification == null) return;
        _timer.Stop();
        var showing = IsVisible;
        var offset = showing ? Slide.X : 20;
        var opacity = showing ? Opacity : 0;
        _leaving = false;
        NoticeBar.Severity = Notification.IsError ? InfoBarSeverity.Error : InfoBarSeverity.Success;
        NoticeBar.IsOpen = true;
        Visibility = Visibility.Visible;
        var animate = UiMotion.Allowed(this);
        // 更新正在展示的消息时只替换内容，淡出中的消息从当前位置返回。
        Slide.BeginAnimation(TranslateTransform.XProperty, animate && offset > 0 ? UiMotion.Tween(offset, 0, 210) : null);
        BeginAnimation(OpacityProperty, animate && opacity < 1 ? UiMotion.Tween(opacity, 1, 160) : null);
        _timer.Interval = TimeSpan.FromSeconds(Notification.IsError ? 15 : 5);
        _timer.Start();
    }

    private void HideNotification()
    {
        _timer.Stop();
        if (!UiMotion.Allowed(this)) { Stop(); return; }
        _leaving = true;
        var notification = Notification;
        var exit = UiMotion.Tween(Opacity, 0, 150, exiting: true);
        exit.Completed += (_, _) => { if (_leaving && ReferenceEquals(notification, Notification)) Stop(); };
        Slide.BeginAnimation(TranslateTransform.XProperty, UiMotion.Tween(Slide.X, 14, 150, exiting: true));
        BeginAnimation(OpacityProperty, exit);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property != ThemeVisuals.MotionAllowedProperty || e.NewValue is not false || Slide == null) return;
        if (_leaving) Stop();
        else
        {
            BeginAnimation(OpacityProperty, null);
            Slide.BeginAnimation(TranslateTransform.XProperty, null);
        }
    }

    private void NoticeVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    { if (e.NewValue is false) Stop(); }
    private void StopNotification(object sender, RoutedEventArgs e) => Stop();
    private void Stop()
    {
        _leaving = false;
        _timer.Stop(); Visibility = Visibility.Collapsed;
        BeginAnimation(OpacityProperty, null); Slide.BeginAnimation(TranslateTransform.XProperty, null);
    }
}
