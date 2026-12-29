using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using FocusMinecraftLauncher.Features.Home.Views;
using FocusMinecraftLauncher.Navigation;
using FocusMinecraftLauncher.Presentation;
using FocusMinecraftLauncher.Presentation.Controls;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace FocusMinecraftLauncher;

/// <summary>主窗口协调已有导航、共享应用状态及侧栏动效，不执行业务服务。</summary>
public partial class MainWindow : FluentWindow
{
    private readonly NavigationViewModel _navigation = new();
    private readonly Dictionary<MainPage, UserControl> _pages = [];
    private Features.Settings.ViewModels.SettingsViewModel? _settings;
    private Features.Settings.ViewModels.JavaDetectionViewModel? _javaDetection;
    private Features.Settings.ViewModels.JavaDetectionViewModel JavaDetection => _javaDetection ??= new(
        path => Settings.JavaPath = path, () => Session.FileSource == FMCore.Downloads.DownloadSource.BmclApi,
        javas => _ = Session.SaveJavaScanCacheAsync(javas));
    private Features.Settings.ViewModels.SettingsViewModel Settings => _settings ??= new(Session, EditHomeLayout, JavaDetection);
    private bool _backendInitializationStarted;
    private bool _isExiting,_stoppingBackend,_backendStopped;
    private bool _exitAnimationFinished;
    private CaptionButtonFeedback? _captionFeedback;
    private bool _compactNavigation;
    private bool _expandedBeforeCompact;

    public Preview.PreviewSession Session => _navigation.Session;

    public MainWindow()
    {
        InitializeComponent();
        ((App)Application.Current).Updates.Attach(_navigation.Session);
        AppTitleBar.WndProcInvoked += FixedWindowHitTest;
        UiTheme.Apply(_navigation.Session.Theme, _navigation.Session.GlassTransparency, _navigation.Session.HasCustomBackgroundImage || _navigation.Session.HasWallpaper);
        _navigation.PropertyChanged += NavigationChanged;
        _navigation.Session.NavigateRequested += NavigateTo;
        _navigation.Session.PropertyChanged += SessionChanged;
        SystemParameters.StaticPropertyChanged += SystemPreferenceChanged;
        Application.Current.SessionEnding += SystemSessionEnding;
        DataContext = _navigation;
        UpdateBarBackgrounds();
        IsVisibleChanged += WindowVisibilityChanged;
        _maintenance.Tick += MaintainPages;
        _maintenance.Start();
        UpdateResourcePolicy();
        PresentPage();
    }

    // 仅在启动画面交接时调用，托盘还原和后续导航不重播。
    internal void PlayStartupTransition()
    {
        if (!Session.MotionAllowed || SystemParameters.HighContrast) return;
        var scale = UiMotion.Tween(.985, 1, UiMotion.Enter);
        ExitScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        ExitScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        BeginAnimation(OpacityProperty, UiMotion.Tween(0, 1, UiMotion.Enter));
    }

    private void Wallpaper_OnRenderStateChanged(object? sender, WallpaperRenderEventArgs e)
        => _navigation.Session.ReportWallpaperRenderState(e.Version, e.Error);

    /// <summary>首帧之前按窗口所在显示器的工作区定尺寸，避免 1440×900 顶出小屏幕或超宽屏留白过多。</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        FitWindowToScreen(false);
        InitializeTray();
    }

    /// <summary>换到不同缩放的显示器后，只在窗口超出新工作区时再调整，保留用户自己拖出的大小。</summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        FitWindowToScreen(true);
    }

    /// <summary>上限 1440×900、下限取窗口最小尺寸，四周为任务栏与边框留 24 px。</summary>
    private void FitWindowToScreen(bool onlyWhenOverflowing)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return;
        var information = new MonitorInformation { Size = Marshal.SizeOf<MonitorInformation>() };
        if (!GetMonitorInfo(monitor, ref information)) return;

        // 工作区是物理像素，除以当前 DPI 才是 WPF 的 DIP。
        var dpi = VisualTreeHelper.GetDpi(this);
        var width = (information.Work.Right - information.Work.Left) / dpi.DpiScaleX - 48;
        var height = (information.Work.Bottom - information.Work.Top) / dpi.DpiScaleY - 48;
        if (onlyWhenOverflowing && Width <= width && Height <= height) return;

        Width = Math.Clamp(width, MinWidth, 1440);
        Height = Math.Clamp(height, MinHeight, 900);
    }

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRectangle
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInformation
    {
        public int Size;
        public NativeRectangle Monitor;
        public NativeRectangle Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInformation information);
    /// <summary>保留 6 px 的原生缩放入口，标题栏拖动仍由下面的命中处理负责。</summary>
    protected override void SetWindowChrome()
    {
        base.SetWindowChrome();
        if (WindowChrome.GetWindowChrome(this) is not { } chrome) return;
        var fixedChrome = (WindowChrome)chrome.CloneCurrentValue();
        fixedChrome.ResizeBorderThickness = new Thickness(6);
        WindowChrome.SetWindowChrome(this, fixedChrome);
    }
    /// <summary>标题栏区域按拖动处理，其余位置交回 WindowChrome，让窗口边缘可以拖动缩放。</summary>
    private void FixedWindowHitTest(object? sender, Wpf.Ui.Controls.HwndProcEventArgs e)
    {
        const int wmNcHitTest = 0x0084, htClient = 1, htCaption = 2;
        if (e.Message != wmNcHitTest) return;

        // lParam 为带符号的屏幕像素坐标，PointFromScreen 同时处理负坐标和当前 DPI。
        var coordinates = e.LParam.ToInt64();
        var screenPoint = new Point((short)(coordinates & 0xffff), (short)((coordinates >> 16) & 0xffff));
        if (AppTitleBar.CloseWindowByDoubleClickOnIcon
            && AppTitleBar.Template.FindName("PART_Icon", AppTitleBar) is UIElement icon
            && new Rect(icon.RenderSize).Contains(icon.PointFromScreen(screenPoint))) return;

        // 标题栏按钮在此事件前已由 WPF UI 命中；这里只处理标题栏，窗口边缘留给 WindowChrome 缩放。
        var titlePoint = AppTitleBar.PointFromScreen(screenPoint);
        if (!new Rect(AppTitleBar.RenderSize).Contains(titlePoint)) return;

        e.ReturnValue = (nint)(e.IsMouseOverDetectedHeaderContent ? htClient : htCaption);
        e.Handled = true;
    }
    private void ToggleSidebar(object sender, RoutedEventArgs e) => _navigation.IsExpanded = !_navigation.IsExpanded;

    /// <summary>在控件库完成原生标题栏初始化后，补充按下反馈，不替代其窗口消息处理。</summary>
    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        UiTheme.ApplyWindowMaterial(this, _navigation.Session.Theme, _navigation.Session.HasCustomBackgroundImage || _navigation.Session.HasWallpaper);
        if (_captionFeedback == null && PresentationSource.FromVisual(this) is HwndSource source)
            _captionFeedback = new CaptionButtonFeedback(source, AppTitleBar);
        if (_backendInitializationStarted) return;
        _backendInitializationStarted = true;
        _ = InitializeBackendAsync();
        Dispatcher.InvokeAsync(() =>
        {
            if (Session.Lifetime.IsCancellationRequested) return;
            _ = Session.StartBackgroundLoadingAsync();
            if (_pages[MainPage.Home].DataContext is Features.Home.ViewModels.HomeViewModel home)
                home.StartContentLoading();
        }, System.Windows.Threading.DispatcherPriority.Background);
        _ = WarmCommunityAsync(Session.Lifetime);
    }

    private static async Task WarmCommunityAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            await Features.Downloads.ViewModels.CommunityCatalogViewModel.PrefetchAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceWarning("社区资源预热失败：{0}", error.Message); }
    }

    private async Task InitializeBackendAsync()
    {
        try
        {
            await _navigation.Session.InitializeRuntimeAsync();
            if (Session.Lifetime.IsCancellationRequested) return;
            _ = JavaDetection.DetectOnceAsync();
            await _navigation.Session.RestoreMicrosoftAccountsAsync();
            await _navigation.Session.RestoreYggdrasilAccountsAsync();
            if(((App)Application.Current).RequestedLaunchId is {Length:>0} id)
            {
                var root=((App)Application.Current).RequestedLaunchRoot;
                if(root.Length>0)await _navigation.Session.SelectRootAsync(root);
                _navigation.Session.CurrentInstance=_navigation.Session.Instances.FirstOrDefault(i=>i.Id==id);
                if(_navigation.Session.CanLaunch)_navigation.Session.Launch.Execute(null);
                else _navigation.Session.NotifyTask("无法启动指定版本，请检查账号与游戏。",true);
            }
        }
        catch (OperationCanceledException) when (Session.Lifetime.IsCancellationRequested) { }
        catch(Exception error){_navigation.Session.NotifyTask(Infrastructure.Runtime.RuntimeSupport.Error(error),true);}
    }
    private static bool IsPack(string path)=>System.IO.File.Exists(path)&&(path.EndsWith(".mrpack",StringComparison.OrdinalIgnoreCase)||path.EndsWith(".zip",StringComparison.OrdinalIgnoreCase));
    /// <summary>拖拽目标是内容管理页时让事件继续冒泡，由该页按当前类型把 jar 或 zip 装进实例。</summary>
    private static bool IsContentDrop(object? source, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return false;
        if (files.All(path => path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
            return FindContentPage<Features.Accounts.Views.PlayerSkinLibraryPage>(source) != null;
        return files.All(path => path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            && FindContentPage<Features.Home.Views.Instances.InstanceContentPage>(source) != null;
    }

    private static T? FindContentPage<T>(object? source) where T : DependencyObject
    {
        for(var node=source as DependencyObject;node!=null;)
        {
            if(node is T page)return page;
            node=node is Visual or System.Windows.Media.Media3D.Visual3D?VisualTreeHelper.GetParent(node):LogicalTreeHelper.GetParent(node);
        }
        return null;
    }
    private static bool IsHomeSkin(string path) => path.EndsWith(".fmlskin", StringComparison.OrdinalIgnoreCase);

    private void WindowDragOver(object sender,DragEventArgs e)
    {
        if(!e.Data.GetDataPresent(DataFormats.FileDrop))return;
        if(IsContentDrop(e.OriginalSource,e))return;
        var files=e.Data.GetData(DataFormats.FileDrop) as string[];
        bool allowed = files is { Length: 1 } && (IsHomeSkin(files[0])
            ? !_changingHomeSkin && !HomeSkinPackage.IsImporting
            : IsPack(files[0]) && !Session.IsBusy);
        e.Effects = allowed ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }
    private async void WindowDrop(object sender,DragEventArgs e)
    {
        if(!e.Data.GetDataPresent(DataFormats.FileDrop))return;
        if(IsContentDrop(e.OriginalSource,e))return;
        e.Handled=true;
        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (files is { Length: 1 } && IsHomeSkin(files[0]))
        {
            e.Effects = DragDropEffects.Copy;
            await PreviewHomeSkinAsync(files[0]);
            return;
        }
        if (files is { Length: 1 } && IsPack(files[0]) && !Session.IsBusy)
            await Session.ImportModpackAsync(files[0]);
        else
        {
            e.Effects = DragDropEffects.None;
            Session.NotifyTask("请一次拖入一个 .fmlskin 皮肤包或整合包。Mod、资源包和光影包请拖到对应的管理页。",true);
        }
    }
    /// <summary>贴靠形成窄窗口时收起导航，恢复宽度后还原此前选择，为内容保留空间。</summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (!IsInitialized || Sidebar == null) return;
        var compact = sizeInfo.NewSize.Width < 1000;
        if (compact == _compactNavigation) return;
        _compactNavigation = compact;
        if (compact)
        {
            _expandedBeforeCompact = _navigation.IsExpanded;
            _navigation.IsExpanded = false;
        }
        else _navigation.IsExpanded = _expandedBeforeCompact;
        MenuToggle.IsEnabled = !compact;
    }
    private void EditHomeLayout()
    {
        NavigateTo(MainPage.Home);
        if (PageContent.Content is Features.Home.Views.HomePage home) home.EditLayout();
    }

    private void NavigateTo(MainPage page) => _navigation.SelectedItem = _navigation.Items.First(i => i.Page == page);
    internal void OpenDownloadSettings()
    {
        RestoreFromTray();
        Settings.SelectedTab = 2;
        NavigateTo(MainPage.Settings);
        if (PageContent.Content is Features.Settings.Views.SettingsPage page) page.ScrollToDownloadSettings();
    }
    private void OpenAccountAdder(bool microsoft)
    {
        NavigateTo(MainPage.Accounts);
        if (_pages[MainPage.Accounts].DataContext is Features.Accounts.ViewModels.AccountsViewModel accounts)
            accounts.BeginAdd(microsoft);
    }
    private void OpenOfflineAccountRename()
    {
        NavigateTo(MainPage.Accounts);
        if(_pages[MainPage.Accounts].DataContext is Features.Accounts.ViewModels.AccountsViewModel accounts)
            accounts.BeginRename(_navigation.Session.CurrentAccount);
    }
    private void NavigationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NavigationViewModel.IsExpanded)) AnimateSidebar();
        else if (e.PropertyName == nameof(NavigationViewModel.SelectedItem)) PresentPage();
    }
    private void UpdateBarBackgrounds()
    {
        // 仅影响这两个宿主，保留导航选中态、按钮反馈和标题栏的拖动区域。
        bool hide = Session.HideBarBackgrounds && !SystemParameters.HighContrast;
        ThemeVisuals.SetPageSurfaceVisible(Sidebar, !hide);
        if (hide) AppTitleBar.Background = Brushes.Transparent;
        else AppTitleBar.SetResourceReference(Wpf.Ui.Controls.TitleBar.BackgroundProperty, "TitleBarBackground");
    }

    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(Session.LowPowerMode)
            or nameof(Session.GameRunning) or nameof(Session.LaunchTask)) UpdateResourcePolicy();
        if (e.PropertyName == nameof(Preview.PreviewSession.HideBarBackgrounds)) UpdateBarBackgrounds();
        if (e.PropertyName == nameof(Preview.PreviewSession.AnimationsEnabled) && !_navigation.Session.AnimationsEnabled)
        {
            Sidebar.BeginAnimation(WidthProperty, null); Sidebar.Width = _navigation.IsExpanded ? Sidebar.MaxWidth : Sidebar.MinWidth;
            if (_isExiting) FinishAnimatedClose();
        }
    }
    private void SystemPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SystemParameters.HighContrast) or nameof(SystemParameters.ClientAreaAnimation))) return;
        Dispatcher.InvokeAsync(() =>
        {
            UiTheme.Apply(_navigation.Session.Theme, _navigation.Session.GlassTransparency, _navigation.Session.HasCustomBackgroundImage || _navigation.Session.HasWallpaper); _navigation.Session.Refresh();
            UpdateBarBackgrounds();
            if (!SystemParameters.ClientAreaAnimation)
            {
                Sidebar.BeginAnimation(WidthProperty, null); Sidebar.Width = _navigation.IsExpanded ? Sidebar.MaxWidth : Sidebar.MinWidth;
                if (_isExiting) FinishAnimatedClose();
            }
        });
    }
    /// <summary>从当前宽度衔接下一次侧栏操作，关闭动画后立即呈现完整布局。</summary>
    private void AnimateSidebar()
    {
        var expanded = _navigation.IsExpanded;
        var target = expanded ? Sidebar.MaxWidth : Sidebar.MinWidth;
        var remaining = Math.Abs(Sidebar.Width - target) / (Sidebar.MaxWidth - Sidebar.MinWidth);
        var duration = IsLoaded && IsVisible && UiMotion.Allowed(this)
            ? (expanded ? UiMotion.Enter : UiMotion.Exit) * Math.Sqrt(remaining) : 0;
        UiMotion.Move(Sidebar, WidthProperty, target, duration, !expanded);
    }
    /// <summary>缓存页面及会话；宿主直接绑定主页的表面状态，导航离开后恢复其他页面的面板。</summary>
    private void PresentPage()
    {
        if (_navigation.SelectedItem is not { } selected) return;
        TrackPage(selected.Page);
        if (!_pages.TryGetValue(selected.Page, out var page))
        {
            var session = _navigation.Session;
            _retainedModels.Remove(selected.Page, out var retained);
            page = selected.Page switch
            {
                MainPage.Home => new Features.Home.Views.HomePage { DataContext = new Features.Home.ViewModels.HomeViewModel(session, OpenAccountAdder, OpenOfflineAccountRename) },
                MainPage.Accounts => new Features.Accounts.Views.AccountsPage { DataContext = retained ?? new Features.Accounts.ViewModels.AccountsViewModel(session) },
                MainPage.Downloads => new Features.Downloads.Views.DownloadsPage { DataContext = retained ?? new Features.Downloads.ViewModels.DownloadsViewModel(session) },
                MainPage.Multiplayer => new Features.Multiplayer.Views.MultiplayerPage { DataContext = retained ?? new Features.Multiplayer.ViewModels.MultiplayerViewModel(session) },
                MainPage.Settings => new Features.Settings.Views.SettingsPage { DataContext = Settings },
                MainPage.More => new Features.More.Views.MorePage { DataContext = retained ?? new Features.More.ViewModels.MoreViewModel(session) },
                _ => throw new ArgumentOutOfRangeException(nameof(selected.Page))
            };
            _pages.Add(selected.Page, page);
        }
        PageContent.Content = page;
        // 直接使用当前页面的 ViewModel 作为来源，不从内容模板内部回查附加属性。
        // 重新绑定会释放上一个来源，页面切换不增加事件订阅。
        if (page.DataContext is Features.Home.ViewModels.HomeViewModel home)
            InformationPanel.SetBinding(ThemeVisuals.PageSurfaceVisibleProperty, new Binding(nameof(home.ShowPageSurface))
            { Source = home, Mode = BindingMode.OneWay });
        else
            ThemeVisuals.SetPageSurfaceVisible(InformationPanel, true);
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && e.Key == Key.Escape && _navigation.IsExpanded)
        {
            _navigation.IsExpanded = false;
            if (Sidebar.IsKeyboardFocusWithin) MenuToggle.Focus();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }
    /// <summary>关闭按钮和 Alt+F4 先选择后台或退出；真正退出沿用联机清理、写入等待和退出过渡。</summary>
    private bool _stoppingNetwork;
    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_sessionEnding) return;
        if (e.Cancel)
        {
            if (_isExiting || _exitRequested) RestoreCancelledExit();
            return;
        }
        if (_stoppingNetwork || _stoppingBackend) { e.Cancel = true; return; }
        if (ChooseCloseAction(e)) return;
        var network = ((App)Application.Current).Multiplayer;
        if (network.HasActivity)
        {
            e.Cancel = true;
            if (!_networkExitConfirmed && !Presentation.Dialogs.MessageDialog.Confirm("退出启动器？", NetworkExitMessage(), "退出并关闭", "取消"))
            { RestoreCancelledExit(); return; }
            _stoppingNetwork = true; network.PreventStart(true);
            try
            {
                await network.StopAsync();
                _stoppingNetwork = false;
                QueueClose();
            }
            catch (Exception error)
            {
                _stoppingNetwork = false; RestoreCancelledExit();
                Presentation.Dialogs.MessageDialog.Show("尚未退出联机", error.GetBaseException().Message);
            }
            return;
        }
        network.PreventStart(true);
        if(!_backendStopped && _navigation.Session.HasPendingWrites)
        {
            e.Cancel=true;if(_stoppingBackend)return;_stoppingBackend=true;
            try { await _navigation.Session.StopPendingWritesAsync(); _backendStopped = true; QueueClose(); }
            catch (Exception error)
            {
                RestoreCancelledExit();
                Presentation.Dialogs.MessageDialog.Show("尚未关闭启动器", Infrastructure.Runtime.RuntimeSupport.Error(error));
            }
            finally { _stoppingBackend = false; }
            return;
        }
        if (_exitAnimationFinished || !IsVisible || WindowState == WindowState.Minimized || !_navigation.Session.MotionAllowed)
            return;

        e.Cancel = true;
        if (_isExiting) return;
        _isExiting = true;
        WindowSurface.IsHitTestVisible = false;

        var scale = UiMotion.Tween(1, .985, UiMotion.Exit, exiting: true);
        scale.FillBehavior = FillBehavior.HoldEnd;
        ExitScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        ExitScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);

        var fade = UiMotion.Tween(Opacity, 0, UiMotion.Exit, exiting: true);
        fade.FillBehavior = FillBehavior.HoldEnd;
        fade.Completed += (_, _) => FinishAnimatedClose();
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>过渡完成后只执行一次真正关闭，由原有 OnClosed 释放会话和订阅。</summary>
    private void FinishAnimatedClose()
    {
        if (!_isExiting || _exitAnimationFinished) return;
        _exitAnimationFinished = true;
        Close();
    }

    /// <summary>其他关闭处理取消退出时，恢复界面，避免窗口保持透明或不可操作。</summary>
    private void RestoreCancelledExit()
    {
        _exitRequested = _networkExitConfirmed = false;
        ((App)Application.Current).Multiplayer.PreventStart(false);
        ClearExitAnimations();
        WindowSurface.IsHitTestVisible = true;
        _isExiting = _exitAnimationFinished = false;
    }

    private void ClearExitAnimations()
    {
        BeginAnimation(OpacityProperty, null);
        ExitScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ExitScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    /// <summary>最小化时通过继承属性暂停主题交互动效。</summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateResourcePolicy();
        ThemeVisuals.SetWindowActive(this, WindowState != WindowState.Minimized);
        if (WindowState == WindowState.Minimized && ((App)Application.Current).Configuration.MinimizeToTray) MinimizeToBackground();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_isExiting) e.Handled = true;
        base.OnPreviewKeyDown(e);
    }
    protected override void OnClosed(EventArgs e)
    {
        Application.Current.SessionEnding -= SystemSessionEnding;
        _trayService?.Dispose();
        AppTitleBar.WndProcInvoked -= FixedWindowHitTest;
        _captionFeedback?.Dispose();
        SystemParameters.StaticPropertyChanged -= SystemPreferenceChanged;
        _navigation.PropertyChanged -= NavigationChanged;
        _navigation.Session.NavigateRequested -= NavigateTo;
        _navigation.Session.PropertyChanged -= SessionChanged;
        _maintenance.Stop();
        _maintenance.Tick -= MaintainPages;
        IsVisibleChanged -= WindowVisibilityChanged;
        foreach (var disposable in _pages.Values.Select(page => page.DataContext)
                     .Concat(_retainedModels.Values).OfType<IDisposable>()) disposable.Dispose();
        _navigation.Session.Dispose();
        ClearExitAnimations();
        Sidebar.BeginAnimation(WidthProperty, null);
        base.OnClosed(e);
    }
}
