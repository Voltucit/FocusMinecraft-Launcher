using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Preview;
using FocusMinecraftLauncher.Infrastructure.Authentication;
using SkinImage = FocusMinecraftLauncher.Infrastructure.Authentication.OfficialSkinService.SkinImage;

namespace FocusMinecraftLauncher.Features.Accounts.ViewModels;

internal sealed class OnlineSkinItem(LittleSkinService.Skin skin) : ObservableObject
{
    private BitmapSource? _thumbnail;
    private string _placeholder = "";
    private PlayerSkinStore.Entry? _local;
    public PlayerSkinStore.Entry? Local
    {
        get => _local;
        set { if (Set(ref _local, value)) Changed(nameof(LocalLabel)); }
    }
    public string LocalLabel => Local == null ? "" : Local.Favorite ? "已收藏" : "已添加";
    public bool Loading => Thumbnail == null && Placeholder.Length == 0;
    internal LittleSkinService.Skin Skin => skin;
    public string Name => skin.Name;
    public string Uploader => $"上传者  {skin.Uploader}";
    public string Description => $"{(skin.Slim ? "纤细" : "标准")}{(skin.Hd ? "  高清" : "")}    {skin.Likes:N0} 次收藏";
    public BitmapSource? Thumbnail { get => _thumbnail; set { if (Set(ref _thumbnail, value)) Changed(nameof(Loading)); } }
    public string Placeholder { get => _placeholder; set { if (Set(ref _placeholder, value)) Changed(nameof(Loading)); } }
}

internal sealed class OnlineSkinLibraryViewModel : ObservableObject, IDisposable
{
    private readonly PlayerSkinStore _store;
    private readonly PreviewSession _session;
    private int _resolution, _uploaderId;
    private string _uploader = "";
    private bool _confirming;
    public SkinApplication Application { get; }
    public UiCommand Recommend { get; }
    public UiCommand ByUploader { get; }
    public UiCommand ClearUploader { get; }
    public UiCommand Favorite { get; }
    public UiCommand Use { get; }
    public UiCommand Confirm { get; }
    public UiCommand Cancel { get; }
    public int Resolution
    {
        get => _resolution;
        set { if (value is >= 0 and <= 2 && Set(ref _resolution, value) && _page > 0) _ = BrowseAsync(); }
    }
    public string UploaderFilter => _uploaderId > 0 ? $"上传者  {_uploader}  ×" : "";
    public string FavoriteLabel => Selected?.Local?.Favorite == true ? "取消收藏" : "收藏到本地";
    public string Confirmation => Application.Confirmation(Selected?.Name ?? "");
    public bool Confirming
    {
        get => _confirming;
        private set { Set(ref _confirming, value); Changed(nameof(Confirmation)); Changed(nameof(CanBrowse)); CommandManager.InvalidateRequerySuggested(); }
    }
    public bool CanBrowse => !Saving && !Confirming;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _pageRequest, _previewRequest;
    private static readonly SemaphoreSlim ThumbnailSlots = new(3);
    private readonly Dictionary<OnlineSkinItem, CancellationTokenSource> _requests = [];
    private HashSet<OnlineSkinItem> _visible = [];
    private int _page, _model, _order;
    private bool _hasNext, _loading, _saving, _previewFailed;
    private string _query = "", _keyword = "", _listMessage = "", _previewMessage = "", _notice = "";
    private IReadOnlyList<OnlineSkinItem> _items = [];
    private OnlineSkinItem? _selected;
    private SkinImage? _preview;
    internal SkinGalleryState State { get; }
    private Dictionary<int, PlayerSkinStore.Entry>? _local;
    internal event Action<double>? RestoreOffset;

    public UiCommand Search { get; }
    public UiCommand Previous { get; }
    public UiCommand Next { get; }
    public UiCommand RetryPreview { get; }
    public UiCommand OpenSource { get; }
    public UiCommand Add { get; }
    public string Query { get => _query; set => Set(ref _query, value); }
    public int Model
    {
        get => _model;
        set { if (value is >= 0 and <= 2 && Set(ref _model, value) && _page > 0) _ = BrowseAsync(); }
    }
    public int Order
    {
        get => _order;
        set { if (value is 0 or 1 && Set(ref _order, value) && _page > 0) _ = BrowseAsync(); }
    }
    public IReadOnlyList<OnlineSkinItem> Items { get => _items; private set => Set(ref _items, value); }
    public string PageLabel => $"第 {_page} 页";
    public string ListMessage { get => _listMessage; private set => Set(ref _listMessage, value); }
    public string PreviewMessage { get => _previewMessage; private set => Set(ref _previewMessage, value); }
    public string Notice { get => _notice; private set => Set(ref _notice, value); }
    public bool PreviewFailed { get => _previewFailed; private set => Set(ref _previewFailed, value); }
    public bool Saving { get => _saving; private set { Set(ref _saving, value); Changed(nameof(CanBrowse)); CommandManager.InvalidateRequerySuggested(); } }
    public string AddLabel => Selected?.Local == null ? "添加到皮肤库" : "打开本地库";
    public SkinImage? Preview { get => _preview; private set { if (Set(ref _preview, value)) Application.PreviewChanged(value); } }
    public OnlineSkinItem? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Changed(nameof(AddLabel)); Changed(nameof(FavoriteLabel));
            Notice = "";
            _ = PreviewAsync();
        }
    }

    internal OnlineSkinLibraryViewModel(PreviewSession session, PreviewAccount? target, Action<string> showLocal)
    {
        _session = session;
        _store = session.PlayerSkins;
        Application = new(session, target);
        State = SkinGalleryState.For(_store);
        _resolution = State.Resolution;
        _uploaderId = State.UploaderId;
        _uploader = State.Uploader;
        _query = _keyword = State.Keyword;
        _order = State.Order;
        _model = State.Model;
        Search = new(async _ =>
        {
            State.Remember(Query.Trim());
            await BrowseAsync();
        }, _ => CanBrowse && (!_loading || Query.Trim() != _keyword));
        Recommend = new(async _ => await BrowseAsync(surprise: true), _ => CanBrowse && !_loading);
        ByUploader = new(async _ =>
        {
            _uploaderId = Selected!.Skin.UploaderId;
            _uploader = Selected.Skin.Uploader;
            Changed(nameof(UploaderFilter));
            Query = "";
            await BrowseAsync();
        }, _ => CanBrowse && Selected?.Skin.UploaderId > 0);
        ClearUploader = new(async _ =>
        {
            _uploaderId = 0;
            _uploader = "";
            Changed(nameof(UploaderFilter));
            await BrowseAsync();
        }, _ => CanBrowse && _uploaderId > 0);
        Favorite = new(async _ => await SaveAsync(true), _ => CanBrowse && Selected != null && (Selected.Local != null || Preview != null));
        Use = new(_ =>
        {
            if (Application.PrepareApply() is { } error) { Notice = _session.NotifyResult(error, true); return; }
            Notice = "";
            Confirming = true;
        }, _ => CanBrowse && Application.CanApply);
        Confirm = new(async _ => await ApplyAsync(), _ => Confirming && !Saving && Application.CanApply);
        Cancel = new(_ => Confirming = false, _ => Confirming && !Saving);
        Previous = new(async _ => await BrowseAsync(_page - 1), _ => CanBrowse && !_loading && _page > 1);
        Next = new(async _ => await BrowseAsync(_page + 1), _ => CanBrowse && !_loading && _hasNext);
        RetryPreview = new(async _ => await PreviewAsync(manual: true), _ => PreviewFailed && Selected != null);
        OpenSource = new(_ => OpenSkinPage(), _ => Selected != null);
        Add = new(async _ =>
        {
            if (Selected?.Local is { } saved) showLocal(saved.FilePath);
            else await SaveAsync(false);
        }, _ => CanBrowse && Selected != null && (Preview != null || Selected.Local != null));
    }

    internal Task OpenAsync() => BrowseAsync(State.Page, true);

    private async Task BrowseAsync(int? requestedPage = null, bool restore = false, bool surprise = false)
    {
        if (!CanBrowse || _lifetime.IsCancellationRequested) return;
        _pageRequest?.Cancel();
        _pageRequest?.Dispose();
        _pageRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _pageRequest.Token;
        if (requestedPage == null) _keyword = Query.Trim();
        else Query = _keyword;
        int direction = !restore && requestedPage < _page ? -1 : 1;
        _page = requestedPage ?? 1;
        _hasNext = false;
        _loading = true;
        Selected = null;
        Items = [];
        ListMessage = "正在加载 LittleSkin 皮肤…";
        Changed(nameof(PageLabel));
        CommandManager.InvalidateRequerySuggested();
        try
        {
            Task<LittleSkinService.Page> Fetch(int page) =>
                LittleSkinService.SearchAsync(_keyword, Model, Order == 1, page, _uploaderId, Resolution, token);
            var results = await Fetch(_page);
            token.ThrowIfCancellationRequested();
            if (surprise && results.LastPage > 1)
            {
                _page = Random.Shared.Next(1, Math.Min(results.LastPage, 1_000_000) + 1);
                if (_page > 1) results = await Fetch(_page);
                token.ThrowIfCancellationRequested();
            }
            // 站点按原始结果分页。分辨率在客户端过滤，最多连续跳过三个空页。
            for (int i = 0; i < 3 && Resolution != 0 && results.Items.Count == 0; i++)
            {
                if (direction < 0 ? _page <= 1 : !results.HasNext) break;
                _page += direction;
                results = await Fetch(_page);
                token.ThrowIfCancellationRequested();
            }
            Changed(nameof(PageLabel));
            if (_local == null)
            {
                try { _local = await Task.Run(() => _store.OnlineEntries(token), token); }
                catch (Exception error) when (PlayerSkinStore.IsImageError(error)) { _local = []; }
            }
            if (token.IsCancellationRequested) return;
            _hasNext = results.HasNext;
            var candidates = results.Items.ToArray();
            if (surprise) Random.Shared.Shuffle(candidates);
            Items = candidates.Select(skin => new OnlineSkinItem(skin)
            {
                Local = _local.GetValueOrDefault(skin.Id)
            }).ToArray();
            ListMessage = Items.Count > 0 ? "" : _hasNext || _page > 1 ? "本页没有匹配的皮肤，可以翻页或调整筛选条件。" : "没有找到皮肤，请更换关键词或筛选条件。";
            Selected = (restore ? Items.FirstOrDefault(x => x.Skin.Id == State.OnlineSelection) : null) ?? Items.FirstOrDefault();
            RestoreOffset?.Invoke(restore ? State.OnlineOffset : 0);
        }
        catch (Exception error) when (IsExpected(error))
        {
            if (!token.IsCancellationRequested)
            {
                ListMessage = Explain(error, "皮肤列表加载失败，请重新搜索。");
                if (!restore) _session.NotifyTask(ListMessage, true);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _loading = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    internal void ShowThumbnails(int first, int end)
    {
        if (_pageRequest == null || _pageRequest.IsCancellationRequested) return;
        var next = new HashSet<OnlineSkinItem>();
        for (int index = first; index < Math.Min(end, Items.Count); index++) next.Add(Items[index]);
        foreach (var item in _visible)
        {
            if (next.Contains(item)) continue;
            if (_requests.Remove(item, out var old)) old.Cancel();
            item.Thumbnail = null;
        }
        _visible = next;
        foreach (var item in next)
        {
            if (item.Thumbnail != null || item.Placeholder.Length > 0 || _requests.ContainsKey(item)) continue;
            if (Presentation.DecodedImages.Get<BitmapSource>(Presentation.ImageArea.OnlineSkin, item.Skin.Id) is { } cached) item.Thumbnail = cached;
            else
            {
                var request = CancellationTokenSource.CreateLinkedTokenSource(_pageRequest.Token);
                _requests.Add(item, request);
                _ = LoadThumbnailAsync(item, request);
            }
        }
    }

    private async Task LoadThumbnailAsync(OnlineSkinItem item, CancellationTokenSource request)
    {
        var token = request.Token;
        try
        {
            await ThumbnailSlots.WaitAsync(token);
            try
            {
                var thumbnail = await LittleSkinService.ThumbnailAsync(item.Skin.Id, token);
                if (token.IsCancellationRequested) return;
                item.Thumbnail = thumbnail;
                Presentation.DecodedImages.Put(Presentation.ImageArea.OnlineSkin, item.Skin.Id, thumbnail);
            }
            finally { ThumbnailSlots.Release(); }
        }
        catch (Exception error) when (IsExpected(error))
        {
            if (!token.IsCancellationRequested) item.Placeholder = "点此试穿";
        }
        finally
        {
            if (_requests.GetValueOrDefault(item) == request) _requests.Remove(item);
            request.Dispose();
        }
    }

    private async Task PreviewAsync(bool manual = false)
    {
        _previewRequest?.Cancel();
        _previewRequest?.Dispose();
        _previewRequest = null;
        Preview = null;
        PreviewFailed = false;
        PreviewMessage = "";
        CommandManager.InvalidateRequerySuggested();
        if (Selected is not { } item || _lifetime.IsCancellationRequested) return;
        _previewRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _previewRequest.Token;
        PreviewMessage = "正在加载试穿预览…";
        try
        {
            var skin = await LittleSkinService.GetSkinAsync(item.Skin, token);
            if (token.IsCancellationRequested) return;
            Preview = skin with { CapePng = Application.Account?.CapePng };
            PreviewMessage = "";
        }
        catch (Exception error) when (IsExpected(error))
        {
            if (token.IsCancellationRequested) return;
            PreviewMessage = Explain(error, "暂时无法试穿此皮肤。");
            PreviewFailed = true;
            if (manual) _session.NotifyTask(PreviewMessage, true);
        }
        finally { if (!token.IsCancellationRequested) CommandManager.InvalidateRequerySuggested(); }
    }

    private async Task SaveAsync(bool favorite)
    {
        if (!CanBrowse || Selected is not { } item || _lifetime.IsCancellationRequested) return;
        var token = _lifetime.Token;
        var skin = Preview;
        Saving = true;
        Notice = "正在保存…";
        try
        {
            var previous = item.Local;
            var entry = await Task.Run(() =>
            {
                var name = string.Join("_", item.Name.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
                if (name.Length is 0 or > 80) name = $"LittleSkin {item.Skin.Id}";
                var local = previous ?? _store.Add(name, skin!, item.Skin);
                return favorite ? _store.SetFavorite(local, previous?.Favorite != true) : local;
            }, token);
            if (token.IsCancellationRequested) return;
            UpdateLocal(item, entry);
            Notice = !favorite ? $"已将「{entry.Name}」添加到本地皮肤库。" :
                entry.Favorite ? "已收藏到本地皮肤库。" : "已取消收藏，仍保留在本地皮肤库。";
            _session.NotifyTask(Notice, false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (PlayerSkinStore.IsImageError(error))
        { Notice = _session.NotifyResult("无法保存皮肤，请检查磁盘空间和皮肤库目录的写入权限。", true); }
        finally { Saving = false; }
    }

    private void UpdateLocal(OnlineSkinItem item, PlayerSkinStore.Entry entry)
    {
        _local![item.Skin.Id] = entry;
        item.Local = entry;
        Changed(nameof(AddLabel)); Changed(nameof(FavoriteLabel));
    }

    private async Task ApplyAsync()
    {
        if (!Confirming || Saving || Application.Account is not { } account || Preview is not { } skin || Selected is not { } item) return;
        Saving = true;
        Notice = "正在应用皮肤…";
        try
        {
            var result = await _session.ApplyLibrarySkinAsync(account, skin, confirmedExternal: Application.ConfirmedExternal);
            if (item.Local is { } entry)
            {
                try { UpdateLocal(item, await Task.Run(() => _store.RecordUse(entry))); }
                catch (Exception error) when (PlayerSkinStore.IsImageError(error)) { result += " 未能保存使用记录。"; }
            }
            Notice = _session.NotifyResult(result);
        }
        catch (Exception error) when (IsExpected(error))
        {
            Notice = error is InvalidOperationException or InvalidDataException ? error.Message :
                account.IsOnline ? "未能确认同步结果，请刷新账号资料后再试。" : "无法保存本地皮肤，请检查游戏目录。";
            _session.NotifyTask(Notice, true);
        }
        finally { Confirming = false; Saving = false; }
    }

    private void OpenSkinPage()
    {
        if (Selected == null) return;
        try { Process.Start(new ProcessStartInfo($"https://littleskin.cn/skinlib/show/{Selected.Skin.Id}") { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        { Notice = _session.NotifyResult("无法打开 LittleSkin，请检查默认浏览器设置。", true); }
    }

    private static bool IsExpected(Exception error) => PlayerSkinStore.IsImageError(error) ||
        error is HttpRequestException or OperationCanceledException or JsonException or OverflowException;

    private static string Explain(Exception error, string fallback) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "LittleSkin 请求过于频繁，请稍后重试。",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "皮肤已下架或不可用，请重新搜索。",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => "LittleSkin 暂不允许访问，请稍后重试。",
        OperationCanceledException => "连接 LittleSkin 超时，请重试。",
        HttpRequestException => "无法连接 LittleSkin，请检查网络后重试。",
        InvalidDataException data => data.Message,
        _ => fallback
    };

    public void Dispose()
    {
        Application.Dispose();
        State.UploaderId = _uploaderId;
        State.Uploader = _uploader;
        State.Resolution = _resolution;
        State.Page = Math.Max(1, _page);
        State.Keyword = _keyword;
        State.Model = Model;
        State.Order = Order;
        State.OnlineSelection = Selected?.Skin.Id ?? 0;
        _lifetime.Cancel();
        _previewRequest?.Dispose();
        _pageRequest?.Dispose();
        _lifetime.Dispose();
    }
}
