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
    private readonly DispatcherTimer _timer = new();
    private readonly List<DownloadNotification> _pending = [];
    private DownloadNotification? _current;
    public static readonly DependencyProperty NotificationProperty = DependencyProperty.Register(nameof(Notification),
        typeof(DownloadNotification), typeof(DownloadNotificationView), new PropertyMetadata(null,
            (target, e) => { if (e.NewValue is DownloadNotification item) ((DownloadNotificationView)target).Enqueue(item); }));
    public DownloadNotification? Notification { get => (DownloadNotification?)GetValue(NotificationProperty); set => SetValue(NotificationProperty, value); }
    private bool _leaving;

    public DownloadNotificationView()
    {
        InitializeComponent();
        Loaded += (_, _) => ShowNext();
        IsVisibleChanged += (_, _) => _timer.IsEnabled = IsVisible && !_leaving && _current != null;
        _timer.Tick += (_, _) =>
        {
            // 阅读时保留提醒，移开后无需再等一轮完整的显示时间。
            if (IsMouseOver || IsKeyboardFocusWithin)
                _timer.Interval = TimeSpan.FromMilliseconds(500);
            else
                HideNotification();
        };
    }

    // 模态窗口在自己的可见区域内展示结果，避免提醒被遮挡或在关闭后重复出现。
    internal string ShowResult(string message, bool error = false)
    {
        ShowResult(new DownloadNotification(message, error));
        return message;
    }

    internal void ShowResult(DownloadNotification item)
    {
        if (IsLoaded && !string.IsNullOrWhiteSpace(item.Message)) Enqueue(item);
    }

    private void Enqueue(DownloadNotification item)
    {
        // 暂停、继续、完成或失败后不再重放该任务的旧进度。不同任务即使同名也独立处理。
        bool ReplacesState(DownloadNotification other) => item.OperationKey != null && !other.IsError &&
            ReferenceEquals(item.OperationKey, other.OperationKey);
        bool Same(DownloadNotification other) => other.Message == item.Message && other.IsError == item.IsError &&
            other.IsInformational == item.IsInformational && ReferenceEquals(other.OperationKey, item.OperationKey);
        if (item.OperationKey != null) _pending.RemoveAll(ReplacesState);
        if (_current != null && ReplacesState(_current) && !_pending.Exists(n => n.IsError))
        {
            ShowNotification(item);
            return;
        }
        if (_current != null && Same(_current))
        {
            ShowNotification(_current.HasDetails && !item.HasDetails ? _current : item);
            return;
        }

        var duplicate = _pending.FindIndex(Same);
        if (duplicate >= 0)
        {
            if (item.HasDetails) _pending[duplicate] = item;
            return;
        }
        // 错误优先，连续操作不覆盖正在阅读的错误详情。限制积压，避免批量下载后长时间弹窗。
        if (item.IsError && _current is { IsError: false } && !IsKeyboardFocusWithin && !IsMouseOver)
        {
            ShowNotification(item);
            return;
        }
        if (_pending.Count == 4)
        {
            var oldestSuccess = _pending.FindIndex(n => !n.IsError);
            if (oldestSuccess < 0 && !item.IsError) return;
            _pending.RemoveAt(Math.Max(0, oldestSuccess));
        }
        // 版本切换需要及时反馈。等当前提醒结束后，先显示错误，再显示最新选择。
        if (item.IsError || item.IsInstanceSwitch) _pending.Insert(_pending.FindLastIndex(n => n.IsError) + 1, item);
        else _pending.Add(item);
        if (_current == null) ShowNext();
    }

    private void ShowNext()
    {
        if (!IsLoaded || _current != null || _pending.Count == 0) return;
        var next = _pending[0];
        _pending.RemoveAt(0);
        ShowNotification(next);
    }

    private void ShowNotification(DownloadNotification item)
    {
        _current = item;
        NoticeBar.DataContext = item;
        _timer.Stop();
        var showing = IsVisible;
        var offset = showing ? Slide.X : 20;
        var opacity = showing ? Opacity : 0;
        _leaving = false;
        NoticeBar.Severity = item.IsError ? InfoBarSeverity.Error :
            item.IsInformational ? InfoBarSeverity.Informational : InfoBarSeverity.Success;
        NoticeBar.IsOpen = true;
        Visibility = Visibility.Visible;
        var animate = UiMotion.Allowed(this);
        // 更新正在展示的消息时只替换内容，淡出中的消息从当前位置返回。
        Slide.BeginAnimation(TranslateTransform.XProperty, animate && offset > 0 ? UiMotion.Tween(offset, 0, 210) : null);
        BeginAnimation(OpacityProperty, animate && opacity < 1 ? UiMotion.Tween(opacity, 1, 160) : null);
        var brief = item.IsInstanceSwitch || item.IsInformational || _pending.Count > 0;
        var seconds = item.IsError ? 5 : brief ? 1.5 : 2;
        _timer.Interval = TimeSpan.FromSeconds(seconds);
        _timer.IsEnabled = IsVisible;
    }

    private void DismissNotification(object sender, RoutedEventArgs e) => HideNotification();

    private void HideNotification()
    {
        if (_leaving || _current == null) return;
        _timer.Stop();
        if (!UiMotion.Allowed(this)) { Stop(); return; }
        _leaving = true;
        var notification = _current;
        var exit = UiMotion.Tween(Opacity, 0, UiMotion.Exit, exiting: true);
        exit.Completed += (_, _) => { if (_leaving && ReferenceEquals(notification, _current)) Stop(); };
        Slide.BeginAnimation(TranslateTransform.XProperty, UiMotion.Tween(Slide.X, 10, UiMotion.Exit, exiting: true));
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

    private void StopNotification(object sender, RoutedEventArgs e) => Clear();

    internal void Clear()
    {
        _pending.Clear();
        Stop();
    }

    private void Stop()
    {
        _leaving = false;
        _timer.Stop();
        _current = null;
        Visibility = Visibility.Collapsed;
        NoticeBar.DataContext = null;
        BeginAnimation(OpacityProperty, null);
        Slide.BeginAnimation(TranslateTransform.XProperty, null);
        // 等当前退场完成后再显示下一条，手动关闭也保留队列。
        if (_pending.Count > 0) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ShowNext));
    }
}
