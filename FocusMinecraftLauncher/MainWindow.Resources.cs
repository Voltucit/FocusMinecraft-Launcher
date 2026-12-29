using System.Windows;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Accounts.ViewModels;
using FocusMinecraftLauncher.Features.Downloads.ViewModels;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Features.Home.Views;
using FocusMinecraftLauncher.Navigation;
using FocusMinecraftLauncher.Presentation;

namespace FocusMinecraftLauncher;

public partial class MainWindow
{
    private readonly DispatcherTimer _maintenance = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromSeconds(30) };
    private readonly Dictionary<MainPage, long> _leftAt = [];
    private readonly Dictionary<MainPage, object> _retainedModels = [];
    private MainPage? _presentedPage;
    private (bool LowPower, bool Playing, bool Hidden)? _resourcePolicy;

    private void WindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateResourcePolicy();

    private void UpdateResourcePolicy()
    {
        var hidden = !IsVisible || WindowState == WindowState.Minimized;
        var policy = (Session.LowPowerMode, Session.GameRunning, hidden);
        if (_resourcePolicy == policy) return;
        _resourcePolicy = policy;
        DecodedImages.SetPolicy(Session.LowPowerMode, Session.GameRunning, hidden);
        SystemSampler.SetPower(Session.LowPowerMode, Session.GameRunning);
        TilePulse.UpdateRate();
    }

    private void TrackPage(MainPage next)
    {
        if (_presentedPage == next) return;
        if (_presentedPage is { } previous) _leftAt[previous] = Environment.TickCount64;
        _presentedPage = next;
        _leftAt.Remove(next);
        if (next == MainPage.Settings && _settings != null)
            foreach (var choice in _settings.VisibleWallpapers) choice.SetIdle(false);
    }

    private void MaintainPages(object? sender, EventArgs e)
    {
        DecodedImages.Maintain();
        if (_leftAt.Count == 0) return;
        var cutoff = Environment.TickCount64 - (Session.LowPowerMode || Session.GameRunning ? 60_000 : 300_000);
        foreach (var (key, left) in _leftAt.ToArray())
        {
            if (left > cutoff || key == _presentedPage || !_pages.TryGetValue(key, out var page)) continue;
            // 保留主页编辑现场和设置草稿。其他页面仅回收脱离视觉树的视图，继续复用原会话。
            switch (key)
            {
                case MainPage.Home:
                    DecodedImages.Trim(ImageArea.Home);
                    DecodedImages.Trim(ImageArea.PackIcon);
                    break;
                case MainPage.Settings:
                    if (_settings != null)
                        foreach (var choice in _settings.VisibleWallpapers) choice.SetIdle(true);
                    DecodedImages.Trim(ImageArea.Wallpaper);
                    break;
                default:
                    if (page.IsLoaded) continue;
                    if (page.DataContext is AccountsViewModel accounts)
                    {
                        if (Session.IsAuthenticating || accounts.IsRenaming || accounts.ConfirmRemove) continue;
                        DecodedImages.Trim(ImageArea.LocalSkin);
                        DecodedImages.Trim(ImageArea.OnlineSkin);
                    }
                    if (page.DataContext is DownloadsViewModel downloads)
                    {
                        if (downloads.IsOverlayOpen) continue;
                        downloads.TrimIdleResources();
                        DecodedImages.Trim(ImageArea.Community);
                    }
                    _retainedModels[key] = page.DataContext;
                    _pages.Remove(key);
                    break;
            }
            _leftAt.Remove(key);
        }
    }
}
