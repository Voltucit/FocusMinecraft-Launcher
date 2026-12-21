using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FocusMinecraftLauncher.Features.Home.ViewModels;

namespace FocusMinecraftLauncher.Features.Home.Views;

/// <summary>
/// 头像旁展开的三个账号动作。经典/居中布局用纵向展开（占用真实高度，把头像顶上去），
/// 留白布局用横向展开（从头像右侧滑出）。两种模式都有完整的展开与收起动画。
/// </summary>
public partial class AccountActionsView : UserControl
{
    /// <summary>展开方向。</summary>
    public enum RevealMode { Vertical, Horizontal }

    public AccountActionsView() => InitializeComponent();

    private HomeViewModel? Home => DataContext as HomeViewModel;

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
        menu.PlacementTarget = element;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 4;
        menu.IsOpen = true;
    }

    /// <summary>每次打开菜单都按当前账号重建披风行：旧行先删，避免重复或残留上一账号的披风。</summary>
    private void CapeMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || Home is not { } home) return;
        home.EnsureCapesLoaded();
        foreach (var stale in menu.Items.OfType<MenuItem>().Where(item => Equals(item.Tag, "cape")).ToArray())
            menu.Items.Remove(stale);
        if (menu.Items.OfType<MenuItem>().LastOrDefault(item => item.Name == nameof(RefreshCapesItem)) is not { } refresh) return;
        var index = menu.Items.IndexOf(refresh);
        var style = (Style)FindResource("CapeMenuItem");
        foreach (var choice in home.CapeOptions)
            menu.Items.Insert(index++, new MenuItem { DataContext = choice, Style = style, Tag = "cape" });
    }
}
