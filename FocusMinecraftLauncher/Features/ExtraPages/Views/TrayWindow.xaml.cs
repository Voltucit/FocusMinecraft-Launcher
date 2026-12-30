using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.ExtraPages.ViewModels;
using FocusMinecraftLauncher.Presentation.Controls;
using FocusMinecraftLauncher.Presentation.Tray;

namespace FocusMinecraftLauncher.Features.ExtraPages.Views;

/// <summary>无业务初始化的精简窗口。菜单、拖动和托盘手势不触发失焦隐藏。</summary>
public partial class TrayWindow : Window
{
    private readonly TrayViewModel _viewModel;
    private readonly Func<bool> _interactionPending;
    private readonly DispatcherTimer _autoHide;
    private bool _allowClose, _placing;
    private FrameworkElement? _returnFocus;
    private DispatcherOperation? _resize;
    private long _transition;
    private TrayAnchor _anchor;
    private TrayPositioner.Edge _edge;

    internal TrayWindow(TrayViewModel viewModel, Func<bool> interactionPending)
    {
        _viewModel = viewModel;
        _interactionPending = interactionPending;
        _autoHide = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        _autoHide.Tick += CheckOutside;
        InitializeComponent();
    }

    internal void ShowAt(TrayAnchor anchor)
    {
        _anchor = anchor;
        _transition++;
        _autoHide.Stop();
        var wasVisible = IsVisible;
        var opacity = wasVisible ? Opacity : 0;
        var offset = new Vector(RevealOffset.X, RevealOffset.Y);
        IsHitTestVisible = true;
        ResetAnimation();
        _placing = true;
        try
        {
            if (!wasVisible)
            {
                _viewModel.SetVisible(true);
                DataContext = _viewModel;
                _viewModel.PropertyChanged += PickerChanged;
                _viewModel.Feedback += ResultNotice.ShowResult;
                Opacity = 0;
                OverviewScroll.ScrollToTop();
                // 首帧用内容的自然高度，切到目标屏后再按窗口实际 DPI 校正。
                Surface.Measure(new Size(380, double.PositiveInfinity));
            }
            _edge = TrayPositioner.Place(this, anchor, PreferredHeight());
            if (!wasVisible) Show();
            UpdateLayout();
            _edge = TrayPositioner.Place(this, anchor, PreferredHeight(), useWindowDpi: true);
        }
        finally { _placing = false; }
        if (!Activate()) TrayPositioner.ActivateOrFlash(this);
        Opacity = 1;
        if (UiMotion.Allowed(this) && opacity < 1)
        {
            BeginAnimation(OpacityProperty, UiMotion.Tween(opacity, 1, 145));
            Slide(wasVisible ? offset : EdgeOffset(8), default, 210);
        }
    }

    // 只统计可滚动内容的自然高度，不读被窗口高度约束过的视口高度。
    private double PreferredHeight()
    {
        var height = Surface.Margin.Top + Surface.Margin.Bottom + Surface.Padding.Top + Surface.Padding.Bottom
            + PanelHeader.DesiredSize.Height;
        if (_viewModel.ShowingTasks)
        {
            height += AllTasksButton.DesiredSize.Height
                + Math.Min(TaskArea.MaxHeight, Math.Max(1, _viewModel.PanelTasks.Count) * 84d);
        }
        else if (_viewModel.IsPicking)
        {
            // 搜索时按未筛选的条目数留位置，输入过程中搜索框不跟着窗口移动。
            height += SearchBox.DesiredSize.Height + ManageButton.DesiredSize.Height
                + Math.Min(ChoiceArea.MaxHeight, Math.Max(1, _viewModel.ChoiceCount) * 56d);
        }
        else height += OverviewContent.DesiredSize.Height + LaunchFooter.DesiredSize.Height;
        return Math.Clamp(Math.Ceiling(height), 200, 560);
    }

    private void ContentSizeChanged(object sender, SizeChangedEventArgs e) => QueueResize();

    private void QueueResize()
    {
        if (!IsVisible || _allowClose || _placing || _resize != null) return;
        _resize = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _resize = null;
            if (!IsVisible || _allowClose || !IsHitTestVisible) return;
            _placing = true;
            try { _edge = TrayPositioner.Place(this, _anchor, PreferredHeight(), useWindowDpi: true); }
            catch (Win32Exception) { HidePanel(); }
            finally { _placing = false; }
        }));
    }

    private void PickerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsVisible || !_viewModel.IsPicking) return;
        if (e.PropertyName == nameof(TrayViewModel.ChoiceCount) ||
            _viewModel.ShowingTasks && e.PropertyName == nameof(TrayViewModel.PanelTasks)) QueueResize();
        if (e.PropertyName == nameof(TrayViewModel.Choices) && _viewModel.Choices.Count > 0)
            ChoiceList.ScrollIntoView(_viewModel.Choices[0]);
    }

    private void PickerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible || _allowClose) return;
        QueueResize();
        var picking = e.NewValue is true;
        if (picking) _returnFocus = _viewModel.ShowingTasks ? TaskButton : _viewModel.PickingAccounts ? AccountButton : GameButton;
        else OverviewScroll.ScrollToTop();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!IsActive || !IsHitTestVisible || _viewModel.IsPicking != picking) return;
            if (!picking)
            {
                if (_returnFocus?.Focus() != true && !GameButton.Focus()) AccountButton.Focus();
            }
            else if (_viewModel.ShowingTasks)
            {
                if (TaskList.Items.Count > 0) TaskList.ScrollIntoView(TaskList.Items[0]);
                BackButton.Focus();
            }
            else if (SearchBox.IsVisible) SearchBox.Focus();
            else if (!ChoiceList.MoveFocus(new TraversalRequest(FocusNavigationDirection.First))) ManageButton.Focus();
        }));
    }

    private Vector EdgeOffset(double distance) => _edge switch
    {
        TrayPositioner.Edge.Left => new(-distance, 0),
        TrayPositioner.Edge.Right => new(distance, 0),
        TrayPositioner.Edge.Top => new(0, -distance),
        _ => new(0, distance)
    };

    private void Slide(Vector from, Vector to, double duration, bool exiting = false)
    {
        RevealOffset.BeginAnimation(TranslateTransform.XProperty, UiMotion.Tween(from.X, to.X, duration, exiting));
        RevealOffset.BeginAnimation(TranslateTransform.YProperty, UiMotion.Tween(from.Y, to.Y, duration, exiting));
    }

    private void ResetAnimation()
    {
        BeginAnimation(OpacityProperty, null);
        RevealOffset.BeginAnimation(TranslateTransform.XProperty, null);
        RevealOffset.BeginAnimation(TranslateTransform.YProperty, null);
    }

    internal void HidePanel(bool animate = false)
    {
        _autoHide.Stop();
        var transition = ++_transition;
        if (!IsVisible || !animate || !UiMotion.Allowed(this))
        { FinishHide(); return; }
        IsHitTestVisible = false;
        var fade = UiMotion.Tween(Opacity, 0, 120, exiting: true);
        Slide(new(RevealOffset.X, RevealOffset.Y), EdgeOffset(5), 120, exiting: true);
        fade.Completed += (_, _) => { if (transition == _transition) FinishHide(); };
        BeginAnimation(OpacityProperty, fade);
    }

    private void FinishHide()
    {
        if (IsVisible) Hide();
        _autoHide.Stop();
        _resize?.Abort();
        _resize = null;
        _viewModel.Feedback -= ResultNotice.ShowResult;
        ResultNotice.Clear();
        _viewModel.PropertyChanged -= PickerChanged;
        DataContext = null;
        _viewModel.SetVisible(false);
        ResetAnimation();
        Opacity = 1;
        IsHitTestVisible = true;
    }

    private void PanelActivated(object? sender, EventArgs e) => _autoHide.Stop();
    private void PanelDeactivated(object? sender, EventArgs e) { if (!_allowClose && IsHitTestVisible) _autoHide.Start(); }
    private void CheckOutside(object? sender, EventArgs e)
    {
        if (!IsVisible || IsActive) { _autoHide.Stop(); return; }
        if (IsMouseCaptureWithin || _interactionPending() || TrayPositioner.ForegroundIsLauncherPopup()) return;
        HidePanel(true);
    }

    private void PanelKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_viewModel.IsPicking) _viewModel.Back.Execute(null);
            else HidePanel(animate: true);
            e.Handled = true;
        }
        else if (SearchBox.IsKeyboardFocusWithin && _viewModel.Choices.Count > 0)
        {
            if (e.Key == Key.Enter)
            {
                _viewModel.Choose.Execute(_viewModel.Choices[0].Value);
                e.Handled = true;
            }
            else if (e.Key == Key.Down)
                e.Handled = ChoiceList.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        QueueResize();
    }
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_allowClose) return;
        e.Cancel = true;
        Dispatcher.BeginInvoke(new Action(() => HidePanel()));
    }
    internal void CloseForExit()
    {
        _allowClose = true;
        HidePanel();
        _autoHide.Tick -= CheckOutside;
        Close();
    }
}
