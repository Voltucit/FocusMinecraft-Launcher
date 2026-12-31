using System.Windows.Media;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Downloads.Models;

namespace FocusMinecraftLauncher.Features.Downloads.ViewModels;

public sealed class GalleryImageViewModel(ResourceGalleryImage source, int index) : ObservableObject
{
    internal ResourceGalleryImage Source { get; } = source;
    public int Index { get; } = index;
    public int Number => Index + 1;
    public string Title => $"资源图片 {Number}";
    public ImageSource? Thumbnail { get; private set; }
    public string Status { get; private set; } = "加载中";

    internal void ClearThumbnail()
    {
        Thumbnail = null;
        Status = "加载中";
        Changed(nameof(Thumbnail));
        Changed(nameof(Status));
    }

    internal async Task LoadThumbnailAsync(CancellationToken token)
    {
        var image = await RemoteArtwork.LoadAsync(Source.PreviewUrl, token);
        if (token.IsCancellationRequested) return;
        Thumbnail = image;
        Status = image == null ? "缩略图加载失败" : "";
        Changed(nameof(Thumbnail));
        Changed(nameof(Status));
    }
}

/// <summary>页内轮播和放大层共享一张原图。卡片及缩略图导航只使用小图。</summary>
public sealed class GalleryPreviewViewModel : ObservableObject, IDisposable
{
    private const int PreviewEdge = 2560;
    private CancellationTokenSource? _thumbnails, _request;
    private int _index, _viewers, _thumbnailViewers;
    private bool _showCards, _disposed;

    public string Title { get; }
    public IReadOnlyList<GalleryImageViewModel> Items { get; }
    public bool CanNavigate => Items.Count > 1;
    public bool ShowCards { get => _showCards; private set => Set(ref _showCards, value); }
    public string Position => $"{Index + 1} / {Items.Count}";
    public GalleryImageViewModel Current => Items[Index];
    public ImageSource? FullImage { get; private set; }
    public string ErrorMessage { get; private set; } = "";
    public bool IsLoading => FullImage == null && ErrorMessage.Length == 0;
    public UiCommand ToggleView { get; }
    public UiCommand Expand { get; }
    public UiCommand Previous { get; }
    public UiCommand Next { get; }
    public UiCommand Retry { get; }

    public int Index
    {
        get => _index;
        set
        {
            if (_disposed || value < 0 || value >= Items.Count || !Set(ref _index, value)) return;
            Changed(nameof(Current));
            Changed(nameof(Position));
            if (_viewers > 0) _ = LoadAsync();
        }
    }

    internal GalleryPreviewViewModel(string title, ResourceGalleryImage[] images, Action<GalleryPreviewViewModel> expand)
    {
        Title = title;
        Items = images.Select((image, i) => new GalleryImageViewModel(image, i)).ToArray();
        ToggleView = new(_ => ShowCards = !ShowCards);
        Expand = new(parameter =>
        {
            if (parameter is int index) Index = index;
            expand(this);
        });
        Previous = new(_ => Index = (Index + Items.Count - 1) % Items.Count, _ => CanNavigate);
        Next = new(_ => Index = (Index + 1) % Items.Count, _ => CanNavigate);
        Retry = new(parameter =>
        {
            if (!_disposed && _viewers > 0 && ErrorMessage.Length > 0) _ = LoadAsync();
        });
    }

    internal void Attach()
    {
        if (_disposed || ++_viewers != 1) return;
        // 首张原图先于缩略图排队，放大时复用页内已加载的图片。
        _ = LoadAsync();
        AttachThumbnails();
    }

    internal void Detach()
    {
        if (_disposed || --_viewers != 0) return;
        _request?.Cancel();
        SetImage(null, "");
        DetachThumbnails();
    }

    // 卡片、轮播和放大层共享缩略图。最后一个可见视图离开后保留选图位置，释放图片引用。
    internal void AttachThumbnails()
    {
        if (_disposed || ++_thumbnailViewers != 1) return;
        _thumbnails = new();
        int first = Index;
        const int workers = 3;
        for (int offset = 0; offset < Math.Min(workers, Items.Count); offset++)
            _ = LoadStripAsync(offset, _thumbnails.Token);

        async Task LoadStripAsync(int offset, CancellationToken token)
        {
            for (int i = offset; i < Items.Count && !token.IsCancellationRequested; i += workers)
                await Items[(first + i) % Items.Count].LoadThumbnailAsync(token);
        }
    }

    internal void DetachThumbnails()
    {
        if (!_disposed && --_thumbnailViewers == 0) ReleaseThumbnails();
    }

    private void ReleaseThumbnails()
    {
        if (_thumbnails == null) return;
        _thumbnails.Cancel();
        _thumbnails.Dispose();
        _thumbnails = null;
        foreach (var item in Items) item.ClearThumbnail();
    }

    private async Task LoadAsync()
    {
        _request?.Cancel();
        using var request = new CancellationTokenSource();
        _request = request;
        var source = Current.Source;
        SetImage(null, "");
        try
        {
            var image = await RemoteArtwork.LoadAsync(source.OriginalUrl, PreviewEdge, request.Token);
            if (request.IsCancellationRequested) return;
            var fallback = image == null && source.OriginalUrl != source.PreviewUrl;
            if (fallback)
                image = await RemoteArtwork.LoadAsync(source.PreviewUrl, PreviewEdge, request.Token);
            if (request.IsCancellationRequested) return;
            SetImage(image, image == null ? "图片加载失败" : fallback ? "原图加载失败，当前为预览图" : "");
        }
        finally
        {
            if (_request == request) _request = null;
        }
    }

    private void SetImage(ImageSource? image, string error)
    {
        FullImage = image;
        ErrorMessage = error;
        Changed(nameof(FullImage));
        Changed(nameof(ErrorMessage));
        Changed(nameof(IsLoading));
    }

    public void Dispose()
    {
        _disposed = true;
        _request?.Cancel();
        SetImage(null, "");
        ReleaseThumbnails();
    }
}
