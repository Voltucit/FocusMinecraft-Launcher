using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FocusMinecraftLauncher.Infrastructure.Runtime;

namespace FocusMinecraftLauncher.Presentation.Controls;

public partial class WallpaperBackground
{
    private readonly DispatcherTimer _backgroundReleaseTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromSeconds(15) };
    private bool _releasedForBackground;
    private bool IsBackgroundHidden => !IsVisible || _owner?.WindowState == WindowState.Minimized;

    private bool CanReleaseBackground => IsLoaded && (IsBackgroundHidden
        ? ImageLayer.Source != null || VideoLayer.Source != null || _web != null || _load != null
        : GameRunning && !StaticMode && !_releasedForBackground && (VideoLayer.Source != null || _web != null));

    private void UpdateMemoryManagement()
    {
        if (IsLoaded && !IsBackgroundHidden && _releasedForBackground &&
            (!GameRunning || ImageLayer.Source == null || StaticMode))
        {
            _releasedForBackground = false;
            _appliedKey = "";
            QueueApply();
        }
        if (!CanReleaseBackground) _backgroundReleaseTimer.Stop();
        else if (!_backgroundReleaseTimer.IsEnabled) _backgroundReleaseTimer.Start();
    }

    /// <summary>短暂切换只暂停。持续隐藏时不保留大图，游戏运行且窗口可见时保留静态画面。</summary>
    private async void ReleaseBackgroundPlayback(object? sender, EventArgs e)
    {
        _backgroundReleaseTimer.Stop();
        if (!CanReleaseBackground) return;
        int revision = _revision;
        try
        {
            // 托盘和最小化状态无需再为即将释放的壁纸解码一张预览图。
            var frame = IsBackgroundHidden ? null :
                await ReadStaticFrameAsync(Kind.Trim().ToLowerInvariant(), SourcePath, PreviewPath,
                    ProjectPath, CancellationToken.None);
            if (!IsCurrent(revision, CancellationToken.None) || !CanReleaseBackground) return;
            if (IsBackgroundHidden) frame = null;
            else if (frame == null) return;

            _releasedForBackground = true;
            ++_revision;
            _load?.Cancel();
            _appliedKey = "";
            ImageLayer.Source = frame;
            ImageLayer.Visibility = frame == null ? Visibility.Collapsed : Visibility.Visible;
            ApplyBlur();
            VideoLayer.Close(); VideoLayer.Source = null; VideoLayer.Visibility = Visibility.Collapsed;
            await ReleaseWebAsync();
        }
        catch (Exception error)
        { WallpaperDiagnostics.Write("后台释放壁纸：" + error); }
    }

    /// <summary>静态模式只读现成的图片和缓存帧，缺少预览时也不启动浏览器或视频解码器。</summary>
    private static async Task<BitmapSource?> ReadStaticFrameAsync(string kind, string source, string preview,
        string project, CancellationToken token)
    {
        foreach (var path in (kind == "image" ? new[] { source, preview } : new[] { preview }).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var frame = await DecodeImageAsync(path, token);
            if (frame != null) return frame;
        }
        if (kind == "scene" && !string.IsNullOrWhiteSpace(project))
        {
            var cached = await Task.Run(() => WallpaperFrameCache.FindUsable(project), token);
            if (cached != null) return await DecodeImageAsync(cached, token);
        }
        return null;
    }
}
