using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Accounts.ViewModels;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Accounts.Views;

/// <summary>皮肤库占用账号页的完整内容区，返回时保留账号选择和滚动位置。</summary>
public partial class AccountsPage : UserControl
{
    private readonly TranslateTransform _libraryOffset = new();
    private bool _leaving;
    private double SlideDistance => Math.Clamp(ActualWidth * .1, 64, 128);
    private bool CanAnimate => IsLoaded && IsVisible && UiMotion.Allowed(this);

    public AccountsPage()
    {
        InitializeComponent();
        LibraryHost.RenderTransform = _libraryOffset;
        Unloaded += (_, _) => ResetLibrary();
    }

    private void OpenSkinLibrary(object sender, RoutedEventArgs e)
    {
        if (LibraryHost.Content != null || DataContext is not AccountsViewModel vm) return;
        ShowLocalLibrary(vm);
    }

    private void OpenOnlineSkinLibrary(object sender, RoutedEventArgs e)
    {
        if (LibraryHost.Content != null || DataContext is not AccountsViewModel vm) return;
        var library = new OnlineSkinLibraryViewModel(vm.Session, vm.Selected,
            path => LeaveLibrary(() => ShowLocalLibrary(vm, path)));
        ShowLibrary(new OnlineSkinLibraryPage(library, CloseSkinLibrary));
    }

    private void ShowLocalLibrary(AccountsViewModel vm, string? selectedPath = null)
    {
        var library = new PlayerSkinLibraryViewModel(vm.Session, vm.Selected, selectedPath);
        ShowLibrary(new PlayerSkinLibraryPage(library, CloseSkinLibrary));
    }

    private void ShowLibrary(UserControl page)
    {
        AccountDetails.Visibility = Visibility.Collapsed;
        LibraryHost.Content = page;
        LibraryHost.Visibility = Visibility.Visible;
        if (!CanAnimate) return;

        _libraryOffset.BeginAnimation(TranslateTransform.XProperty, UiMotion.Tween(SlideDistance, 0, UiMotion.Enter));
        LibraryHost.BeginAnimation(OpacityProperty, UiMotion.Tween(.15, 1, UiMotion.Enter));
    }

    private void CloseSkinLibrary() => LeaveLibrary(null);

    private void LeaveLibrary(Action? next)
    {
        if (_leaving || LibraryHost.Content is not IDisposable page) return;
        _leaving = true;

        void Finish()
        {
            // 切到其他页面时 Unloaded 已经清理了旧库，不能再打开下一页或抢回焦点。
            if (!ReferenceEquals(page, LibraryHost.Content)) return;
            ResetLibrary(restoreAccounts: next == null);
            if (next != null) next();
            else if (IsLoaded && IsVisible)
            {
                UiMotion.Arrive(AccountDetails, -SlideDistance / 2);
                (page is OnlineSkinLibraryPage ? OnlineSkinButton : SkinButton).Focus();
            }
        }

        if (!CanAnimate)
        {
            Finish();
            return;
        }

        LibraryHost.IsHitTestVisible = false;
        if (LibraryHost.IsKeyboardFocusWithin) Keyboard.ClearFocus();
        // 返回账号页向右退场，从在线库前往本地库则继续向左。快速返回时从当前帧接续。
        var target = next == null ? SlideDistance : -SlideDistance;
        var slide = UiMotion.Tween(_libraryOffset.X, target, UiMotion.Exit, exiting: true);
        slide.Completed += (_, _) => Finish();
        LibraryHost.BeginAnimation(OpacityProperty, UiMotion.Tween(LibraryHost.Opacity, 0, UiMotion.Exit, exiting: true));
        _libraryOffset.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private void ResetLibrary(bool restoreAccounts = true)
    {
        _libraryOffset.BeginAnimation(TranslateTransform.XProperty, null);
        LibraryHost.BeginAnimation(OpacityProperty, null);
        LibraryHost.Visibility = Visibility.Collapsed;
        (LibraryHost.Content as IDisposable)?.Dispose();
        LibraryHost.Content = null;
        LibraryHost.IsHitTestVisible = true;
        _leaving = false;
        if (restoreAccounts) AccountDetails.Visibility = Visibility.Visible;
    }

    private void ResizePage(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is AccountsViewModel vm) vm.IsCompact = ActualWidth < 830;
    }
}
