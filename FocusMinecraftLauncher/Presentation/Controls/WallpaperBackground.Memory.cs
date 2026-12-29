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

    private void UpdateMemoryManagement()
    {
        bool resume = !IsBackgroundHidden && (!GameRunning || (_releasedForBackground && ImageLayer.Source == null));
        if (!IsLoaded || resume || StaticMode)
        {
            _backgroundReleaseTimer.Stop();
            if (IsLoaded && resume && !StaticMode && _releasedForBackground)
            {
                _releasedForBackground = false;
                _appliedKey = "";
                QueueApply();
            }
            return;
        }
        if (!_releasedForBackground && !_backgroundReleaseTimer.IsEnabled
            && (_web != null || VideoLayer.Source != null || _load != null))
            _backgroundReleaseTimer.Start();
    }

    /// <summary>短暂切换只暂停。持续隐藏或游戏运行时先准备静态画面，再释放播放器。</summary>
    private async void ReleaseBackgroundPlayback(object? sender, EventArgs e)
    {
        _backgroundReleaseTimer.Stop();
        if (!IsLoaded || (!IsBackgroundHidden && !GameRunning) || StaticMode || _releasedForBackground
            || (_web == null && VideoLayer.Source == null && _load == null)) return;
        int revision = _revision;
        try
        {
            var frame = await ReadStaticFrameAsync(Kind.Trim().ToLowerInvariant(), SourcePath, PreviewPath,
                ProjectPath, CancellationToken.None);
            if (!IsCurrent(revision, CancellationToken.None) || _releasedForBackground || StaticMode) return;
            // 游戏仍在运行且窗口可见时，没有预览图就保留暂停的原画面。
            if (!IsBackgroundHidden && (!GameRunning || frame == null)) return;
            if (_web == null && VideoLayer.Source == null && _load == null) return;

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
