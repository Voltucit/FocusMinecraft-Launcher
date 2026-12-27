using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FocusMinecraftLauncher.Features.Accounts.ViewModels;

namespace FocusMinecraftLauncher.Features.Home.Views;

/// <summary>
/// 头像旁展开的三个账号动作。经典/居中布局用纵向展开（占用真实高度，把头像顶上去），
/// 留白布局用横向展开（从头像右侧滑出）。两种模式都有完整的展开与收起动画。
/// </summary>
public partial class AccountActionsView : UserControl
{
    /// <summary>展开方向。</summary>
    public enum RevealMode { Vertical, Horizontal }

    private AccountActionsViewModel? _openAppearance;
    private Popup? _popup;

    public AccountActionsView()
    {
        InitializeComponent();
        AppearanceButton.DataContextChanged += (_, _) =>
        {
            CloseMenus();
            RebuildCapes();
        };
        Unloaded += (_, _) => CloseMenus();
    }

    public bool ShowSwitch
    {
        get => SwitchButton.Visibility == Visibility.Visible;
        set
        {
            SwitchButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            Width = value ? 296 : 200;
            if (value) SwitchButton.ClearValue(DataContextProperty);
            else SwitchButton.DataContext = null;
        }
    }

    internal void AttachPopup(Popup popup)
    {
        ActionRow.Margin = new Thickness(0);
        // 子菜单接管鼠标捕获时保留父弹层，操作结束或点击外部时一起收起。
        foreach (var button in new[] { AppearanceButton, ProfileButton, SwitchButton })
        {
            if (button.ContextMenu is not { } menu) continue;
            button.ContextMenuOpening += (_, _) => popup.StaysOpen = true;
            menu.Closed += (_, _) =>
            {
                popup.IsOpen = false;
                popup.StaysOpen = false;
            };
        }
        _popup = popup;
    }

    internal void CloseMenus()
    {
        foreach (var button in new[] { AppearanceButton, ProfileButton, SwitchButton })
            if (button.ContextMenu is { IsOpen: true } menu) menu.IsOpen = false;
        StopObservingCapes();
    }

    public RevealMode Mode
    {
        get => Host.SlideFromLeft ? RevealMode.Horizontal : RevealMode.Vertical;
        set => Host.SlideFromLeft = value == RevealMode.Horizontal;
    }

    public bool IsOpen
    {
        get => Host.IsRevealed;
        set => Host.IsRevealed = value;
    }

    public void Toggle() => IsOpen = !IsOpen;

    private void OpenMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu } element) return;
        if (_popup != null) _popup.StaysOpen = true;
        menu.PlacementTarget = element;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 4;
        menu.IsOpen = true;
    }

    // 披风可能在菜单展开之后才返回。只在菜单可见时跟踪当前目标，避免沿用上个账号的选项。
    private void CapeMenuOpened(object sender, RoutedEventArgs e)
    {
        StopObservingCapes();
        if (AppearanceButton.DataContext is not AccountActionsViewModel actions) return;
        actions.EnsureCapesLoaded();
        _openAppearance = actions;
        actions.PropertyChanged += AppearanceChanged;
        RebuildCapes();
    }

    private void CapeMenuClosed(object sender, RoutedEventArgs e) => StopObservingCapes();

    private void StopObservingCapes()
    {
        if (_openAppearance == null) return;
        _openAppearance.PropertyChanged -= AppearanceChanged;
        _openAppearance = null;
    }

    private void AppearanceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccountActionsViewModel.CapeOptions)) RebuildCapes();
    }

    private void RebuildCapes()
    {
        foreach (var stale in CapeMenu.Items.OfType<MenuItem>().Where(item => Equals(item.Tag, "cape")).ToArray())
            CapeMenu.Items.Remove(stale);
        if (_openAppearance?.Account.IsMicrosoft != true) return;
        var index = CapeMenu.Items.IndexOf(RefreshCapesItem);
        if (index < 0) return;
        var style = (Style)FindResource("CapeMenuItem");
        foreach (var choice in _openAppearance.CapeOptions)
            CapeMenu.Items.Insert(index++, new MenuItem { DataContext = choice, Style = style, Tag = "cape" });
    }
}
