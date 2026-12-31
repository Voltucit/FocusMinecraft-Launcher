using System.IO;
using System.Windows.Media;
using FocusMinecraftLauncher.Presentation;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Infrastructure.Runtime;

namespace FocusMinecraftLauncher.Features.Settings.ViewModels;

/// <summary>本地 Wallpaper Engine 壁纸的列表项，缩略图只在显示时解码。</summary>
public sealed class WallpaperChoiceViewModel : ObservableObject
{
    public WallpaperOption Option { get; }
    public string Title => Option.Title;
    public string KindText => Option.Kind switch
    {
        WallpaperKind.Video => "视频",
        WallpaperKind.Web => "Web",
        WallpaperKind.Scene => "场景",
        _ => "图片"
    };
    public string ProjectPath => Option.ProjectPath;
    private ImageSource? _preview;
    private readonly string _previewPath;
    private bool _previewRequested;
    public ImageSource? Preview
    {
        get
        {
            if (!_idle && !_previewRequested)
            {
                _previewRequested = true;
                _ = LoadPreviewAsync(_previewPath);
            }
            return _preview;
        }
    }
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    public WallpaperChoiceViewModel(WallpaperOption option)
    {
        Option = option;
        string preview = option.PreviewPath;
        if (preview.Length == 0 && option.Kind == WallpaperKind.Scene)
            preview = WallpaperFrameCache.FindUsable(option.ProjectPath) ?? "";
        _previewPath = preview;
    }

    private volatile int _generation;
    private bool _idle;

    internal void SetIdle(bool idle)
    {
        if (_idle == idle) return;
        _idle = idle;
        _generation++;
        _preview = null;
        _previewRequested = false;
        Changed(nameof(Preview));
    }

    private async Task LoadPreviewAsync(string path)
    {
        if (path.Length == 0) return;
        var generation = _generation;
        try
        {
            var image = await DecodedImages.DecodeAsync(() =>
            {
                if (generation != _generation) return null;
                var info = new FileInfo(path);
                var key = (path, info.LastWriteTimeUtc.Ticks, info.Length);
                if (DecodedImages.Get<System.Windows.Media.Imaging.BitmapSource>(ImageArea.Wallpaper, key) is { } cached) return cached;
                using var stream = File.OpenRead(path);
                var result = BackgroundImageStore.Decode(stream, 256);
                if (generation == _generation) DecodedImages.Put(ImageArea.Wallpaper, key, result);
                return result;
            });
            if (generation != _generation) return;
            _preview = image;
            Changed(nameof(Preview));
        }
        catch (Exception)
        {
            // 缩略图失败不影响选择壁纸。
        }
    }
}
