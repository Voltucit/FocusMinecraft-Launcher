using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Input;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Infrastructure.Authentication;
using FocusMinecraftLauncher.Preview;
using Entry = FocusMinecraftLauncher.Infrastructure.Authentication.PlayerSkinStore.Entry;
using SkinImage = FocusMinecraftLauncher.Infrastructure.Authentication.OfficialSkinService.SkinImage;

namespace FocusMinecraftLauncher.Features.Accounts.ViewModels;

internal sealed partial class PlayerSkinLibraryViewModel : ObservableObject, IDisposable
{
    private readonly PreviewSession _session;
    private readonly PlayerSkinStore _store;
    private readonly PreviewAccount? _target;
    private readonly string? _initialPath;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private Entry? _selected;
    private SkinImage? _preview;
    private int _selectionVersion;
    private string _notice = "", _query = "", _editName = "";
    private bool _busy, _editing, _deleting, _confirming;

    private readonly SkinCollection _items = [];
    private int _scope;
    private string _filter = "";
    public ListCollectionView Skins { get; }
    internal SkinGalleryState State { get; }
    internal bool RestorePosition => _initialPath == null;
    public string AllLabel => $"全部 {_items.Count}";
    public string FavoritesLabel => $"我的收藏 {_items.Count(item => item.Favorite)}";
    public string EmptyLabel => IsBusy ? "" : Filter.Trim().Length > 0 ? "没有匹配的皮肤"
        : Category != AllCategories ? "当前分类下没有符合条件的皮肤。" : Scope == 1 ? "点击皮肤上的星标，即可加入收藏。" : "拖入 PNG，或输入正版玩家名获取皮肤。";
    public int Scope
    {
        get => _scope;
        set { if (value is 0 or 1 && Set(ref _scope, value)) RefreshFilter(); }
    }
    public string Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value)) RefreshFilter(); }
    }
    public SkinApplication Application { get; }
    public PreviewAccount? DisplayAccount => _target;
    public bool HasTarget => _target != null;
    public bool ShowPreviewHint => !HasTarget && !HasSelection;
    public string PreviewTitle => _look is { } look ? $"试穿「{look.Name}」" : Selected is { } skin ? $"试穿「{skin.Name}」" : HasTarget ? "账号当前皮肤" : "试穿预览";
    public string TargetLabel => _target?.Label ?? "未选择账号";
    public string ApplyLabel => _look is { Outfit: true } ? "应用搭配" : _look != null ? "恢复这张皮肤" : Application.ApplyLabel;
    public string Notice { get => _notice; private set => Set(ref _notice, value); }
    public string Query { get => _query; set => Set(ref _query, value); }
    public string EditName { get => _editName; set => Set(ref _editName, value); }
    public bool IsBusy => _busy;
    public bool CanReturn => !Applying && !(Managing && IsBusy);
    public bool Editing => _editing;
    public bool Confirming => _confirming;
    public bool Deleting => _deleting;
    public bool CanBrowse => CanFilter && !Managing && !WardrobeOpen;
    public bool CanFilter => !_busy && !_editing && !_confirming && !BatchConfirming;
    public bool HasSelection => Selected != null && !WardrobeOpen;
    public bool CanPreview => Preview != null;
    public string PreviewDetails => Preview is { } skin ? $"{Selected?.Model}   {skin.Width} × {skin.Height}" : "";
    public bool CanChooseModel => Preview is { } skin && skin.Width == skin.Height;
    private bool _applying;
    public bool Applying { get => _applying; private set { if (Set(ref _applying, value)) Changed(nameof(CanReturn)); } }
    public string Confirmation => _removeLook is { } removing
        ? removing.Outfit ? $"删除搭配「{removing.Name}」？已应用的外观不受影响。" : $"删除 {removing.Saved.ToLocalTime():yyyy-MM-dd HH:mm:ss} 的换装记录？当前皮肤不受影响。"
        : _deleting ? $"永久删除皮肤库中的「{Selected?.Name}.png」？已应用的皮肤不受影响。"
        : Application.Confirmation(_look?.Name ?? Selected?.Name ?? "", _look);
    public string ConfirmText => Application.ConfirmText;

    public Entry? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            SetMode();
            Preview = null;
            Notice = "";
            var version = ++_selectionVersion;
            if (value != null) _ = LoadPreviewAsync(value, version);
        }
    }

    // 预览只持有选中项的纹理。换装确认前不修改账号或游戏目录。
    public SkinImage? Preview
    {
        get => _preview;
        private set
        {
            if (!Set(ref _preview, value)) return;
            Application.PreviewChanged(value);
            Changed(nameof(PreviewDetails)); Changed(nameof(CanPreview)); Changed(nameof(CanChooseModel)); Changed(nameof(Slim));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool Slim
    {
        get => Preview?.IsSlim == true;
        set { if (Editing && CanChooseModel && Preview is { } skin) Preview = skin with { IsSlim = value }; }
    }

    public UiCommand ToggleFavorite { get; }
    public UiCommand ShowCurrent { get; }
    public UiCommand AddAccountSkin { get; }
    public UiCommand Lookup { get; }
    public UiCommand Edit { get; }
    public UiCommand Save { get; }
    public UiCommand Delete { get; }
    public UiCommand Apply { get; }
    public UiCommand Confirm { get; }
    public UiCommand Cancel { get; }

    internal PlayerSkinLibraryViewModel(PreviewSession session, PreviewAccount? target, string? initialPath = null)
    {
        _session = session;
        _store = session.PlayerSkins;
        State = SkinGalleryState.For(_store);
        _sort = State.Sort;
        if (initialPath == null)
        {
            _scope = State.Scope;
            _filter = State.Filter;
        }
        _target = target;
        Application = new(session, target);
        SetupWardrobe();
        _initialPath = initialPath;
        _token = _lifetime.Token;
        Skins = new ListCollectionView(_items)
        {
            Filter = item => item is Entry entry && (Scope == 0 || entry.Favorite)
                && MatchesCategory(entry) && entry.Name.Contains(Filter.Trim(), StringComparison.OrdinalIgnoreCase)
        };
        ApplySort();
        ToggleManagement = new(_ => SetManaging(!Managing), _ => CanFilter);
        ToggleMark = new(item => Mark((Entry)item!), item => Managing && CanFilter && item is Entry);
        SelectVisible = new(_ => SelectAllVisible(), _ => CanFilter && !Skins.IsEmpty);
        SetBatchCategory = new(async _ => await AssignCategoryAsync(), _ => CanBatch);
        SetBatchFavorite = new(async p => await ChangeFavoritesAsync(p is "add"), _ => CanBatch);
        AskDeleteBatch = new(_ => { Notice = ""; BatchConfirming = true; }, _ => CanBatch);
        CancelDeleteBatch = new(_ => BatchConfirming = false, _ => BatchConfirming && !IsBusy);
        DeleteBatch = new(async _ => await DeleteMarkedAsync(), _ => BatchConfirming && !IsBusy && _marked.Count > 0);
        OpenSource = new(_ => OpenSourcePage(), _ => CanBrowse && Selected?.Info.SourceId > 0);
        ToggleFavorite = new(async item => await ToggleFavoriteAsync((Entry)item!),
            item => CanBrowse && item is Entry);
        ShowCurrent = new(_ => Selected = null, _ => CanBrowse && HasSelection && HasTarget);
        AddAccountSkin = new(async _ => await AddAccountSkinAsync(), _ => CanBrowse && target is { SkinPng: not null, IsSkinLoading: false });
        Lookup = new(async _ => await LookupAsync(), _ => CanBrowse && !string.IsNullOrWhiteSpace(Query));
        Edit = new(_ => { EditName = Selected!.Name; EditCategory = Selected.Category; SetMode(edit: true); }, _ => CanBrowse && CanPreview);
        Save = new(async _ => await SaveAsync(), _ => !_busy && Editing && EditName.Trim().Length > 0);
        Delete = new(_ => SetMode(confirm: true, delete: true), _ => CanBrowse && HasSelection);
        Apply = new(_ => BeginApply(), _ => CanFilter && !Managing && Application.CanApply && (!WardrobeOpen || _look != null));
        Confirm = new(async _ => await ConfirmAsync(), _ => !_busy && Confirming);
        Cancel = new(_ =>
        {
            if (Editing && Selected != null) Slim = Selected.Slim;
            SetMode();
            Notice = "";
        }, _ => !_busy && (Editing || Confirming));
    }

    private void BeginApply()
    {
        if (Application.PrepareApply() is { } error) { Notice = _session.NotifyResult(error, true); return; }
        SetMode(confirm: true);
    }

    private void SetMode(bool edit = false, bool confirm = false, bool delete = false)
    {
        if (confirm) Notice = "";
        else _removeLook = null;
        Changed(nameof(ApplyLabel));
        _editing = edit; _confirming = confirm; _deleting = delete;
        Changed(nameof(Deleting)); Changed(nameof(ShowDetails)); Changed(nameof(ShowActions));
        Changed(nameof(HasSelection)); Changed(nameof(Editing)); Changed(nameof(Confirming));
        Changed(nameof(DisplayAccount)); Changed(nameof(PreviewTitle)); Changed(nameof(ShowPreviewHint));
        Changed(nameof(CanFilter));
        Changed(nameof(Confirmation)); Changed(nameof(ConfirmText)); Changed(nameof(CanBrowse));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RefreshFilter()
    {
        ClearMarks();
        var previous = Selected;
        Skins.Refresh();
        Selected = previous != null && Skins.Contains(previous) ? previous : null;
        Changed(nameof(SelectLabel));
        Changed(nameof(EmptyLabel));
    }

    private void Reveal(Entry entry)
    {
        if (!entry.Favorite) Scope = 0;
        if (!MatchesCategory(entry)) Category = AllCategories;
        if (!entry.Name.Contains(Filter.Trim(), StringComparison.OrdinalIgnoreCase)) Filter = "";
        Selected = entry;
    }

    private Task ToggleFavoriteAsync(Entry entry) => RunAsync("正在更新收藏…", async () =>
    {
        var selected = Selected;
        var index = _items.IndexOf(entry);
        if (index < 0) return;
        var updated = await Task.Run(() => _store.SetFavorite(entry, !entry.Favorite), _token);
        _items[index] = updated;
        if (selected == entry) Selected = Skins.Contains(updated) ? updated : null;
        Notice = _session.NotifyResult(updated.Favorite ? $"已收藏「{updated.Name}」。" : $"已取消收藏「{updated.Name}」，仍可在全部皮肤中找到。");
    });

    private async Task LoadPreviewAsync(Entry entry, int version)
    {
        try
        {
            var skin = await Task.Run(() => PlayerSkinStore.Read(entry.FilePath), _token);
            if (version != _selectionVersion || _token.IsCancellationRequested) return;
            Preview = skin with { IsSlim = entry.Slim, CapePng = _target?.CapePng };
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception error) when (PlayerSkinStore.IsImageError(error))
        {
            if (version == _selectionVersion) Notice = _session.NotifyResult("皮肤已移动或损坏，请重新导入。", true);
        }
    }

    internal Task LoadAsync() => RunAsync("正在读取皮肤库…", async () =>
    {
        var (items, skipped) = await Task.Run(() => _store.Load(_token), _token);
        _token.ThrowIfCancellationRequested();
        _items.Reset(items);
        UpdateCategories();
        if (RestorePosition && Categories.Contains(State.Category)) Category = State.Category;
        var path = _initialPath ?? State.LocalSelection;
        var selection = items.FirstOrDefault(item => string.Equals(item.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (selection != null && Skins.Contains(selection)) Selected = selection;
        if (_initialPath != null && Selected == null) { Notice = _session.NotifyResult("未找到刚添加的皮肤，请检查文件是否已移动。", true); return; }
        Notice = skipped > 0 ? $"有 {skipped} 个文件无法读取，已保留原文件。" : "";
    });

    internal Task ImportAsync(string[] files) => RunAsync("正在导入皮肤…", async () =>
    {
        var imported = new List<Entry>();
        var failed = new List<string>();
        await Task.Run(() =>
        {
            foreach (var path in files)
            {
                _token.ThrowIfCancellationRequested();
                try { imported.Add(_store.Add(Path.GetFileNameWithoutExtension(path), PlayerSkinStore.Read(path))); }
                catch (Exception error) when (PlayerSkinStore.IsImageError(error))
                { failed.Add(Path.GetFileName(path) + " " + DescribeError(error)); }
            }
        }, _token);
        _token.ThrowIfCancellationRequested();
        var count = _items.Count;
        if (imported.Count > 0)
        {
            var paths = _items.ToDictionary(item => item.FilePath, StringComparer.OrdinalIgnoreCase);
            foreach (var item in imported) paths.TryAdd(item.FilePath, item);
            if (paths.Count != count) _items.Reset(paths.Values);
            Reveal(paths[imported[^1].FilePath]);
        }
        Notice = $"新增 {_items.Count - count} 张，已有 {imported.Count - (_items.Count - count)} 张。"
            + (failed.Count > 0 ? $" {failed.Count} 张未导入。{failed[0]}" : "");
        _session.NotifyTask(Notice, failed.Count > 0);
    });

    private Entry AddEntry(Entry entry)
    {
        if (_items.FirstOrDefault(item => string.Equals(item.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase)) is { } existing) return existing;
        _items.Insert(0, entry);
        return entry;
    }

    private Task AddAccountSkinAsync() => RunAsync("正在添加到皮肤库…", async () =>
    {
        if (_target?.SkinPng is not { } png) return;
        var name = _target.Name;
        var slim = _target.IsSlimSkin;
        var entry = await Task.Run(() => _store.Add(name, OfficialSkinService.DecodeSkin(png) with { IsSlim = slim }), _token);
        var count = _items.Count;
        Reveal(AddEntry(entry));
        Notice = _session.NotifyResult(_items.Count == count ? $"「{entry.Name}」已在皮肤库中。" : $"已将「{entry.Name}」添加到皮肤库。");
    });

    private Task LookupAsync() => RunAsync("正在获取公开皮肤…", async () =>
    {
        var (name, skin) = await OfficialSkinService.FetchPublicSkinAsync(Query.Trim(), _token);
        var entry = await Task.Run(() => _store.Add(name, skin), _token);
        Reveal(AddEntry(entry));
        Query = "";
        Notice = _session.NotifyResult($"已将 {name} 的公开皮肤加入皮肤库。");
    });

    private Task SaveAsync() => RunAsync("正在保存…", async () =>
    {
        if (Selected is not { } entry) return;
        string name = EditName;
        bool slim = Slim && CanChooseModel;
        var category = CheckedCategory(EditCategory);
        var edited = await Task.Run(() => _store.Edit(entry, name, slim, category), _token);
        if (edited != entry)
        {
            _items[_items.IndexOf(entry)] = edited;
            Reveal(edited);
        }
        SetMode();
        Notice = _session.NotifyResult("已保存修改。");
    });

    private Task ConfirmAsync() => RunAsync(_deleting ? "正在删除…" : "正在应用皮肤…", async () =>
    {
        if (WardrobeOpen) { await ConfirmLookAsync(); return; }
        if (Selected is not { } entry) return;
        if (_deleting)
        {
            await Task.Run(() => _store.Delete(entry), _token);
            var index = Skins.IndexOf(entry);
            _items.Remove(entry);
            Selected = Skins.Count == 0 ? null : (Entry)Skins.GetItemAt(Math.Min(index, Skins.Count - 1));
            Notice = _session.NotifyResult($"已从皮肤库删除「{entry.Name}.png」。");
        }
        else if (_target != null && Preview != null)
        {
            Applying = true;
            var result = await _session.ApplyLibrarySkinAsync(_target, Preview, confirmedExternal: Application.ConfirmedExternal);
            try
            {
                var used = await Task.Run(() => _store.RecordUse(entry));
                if (!_token.IsCancellationRequested)
                {
                    _items[_items.IndexOf(entry)] = used;
                    Selected = used;
                }
            }
            catch (Exception error) when (PlayerSkinStore.IsImageError(error))
            { result += " 未能保存使用记录。"; }
            Notice = _session.NotifyResult(result);
        }
        SetMode();
    });

    internal Task ExportAsync(string path) => RunAsync("正在导出…", async () =>
    {
        if (Preview?.Png is not { } png) return;
        await Task.Run(() => PlayerSkinStore.WritePng(path, png, overwrite: true, _token), _token);
        Notice = _session.NotifyResult("皮肤已导出。");
    });

    private async Task RunAsync(string status, Func<Task> work)
    {
        if (_busy || _token.IsCancellationRequested) return;
        _busy = true;
        Changed(nameof(EmptyLabel));
        Changed(nameof(IsBusy)); Changed(nameof(CanReturn)); Changed(nameof(CanFilter)); Changed(nameof(CanBatch)); Changed(nameof(CanBrowse)); CommandManager.InvalidateRequerySuggested();
        Notice = status;
        try { await work(); }
        catch (OperationCanceledException) when (_token.IsCancellationRequested && !Applying) { }
        catch (Exception error) when (PlayerSkinStore.IsImageError(error) || error is HttpRequestException or JsonException or OperationCanceledException)
        {
            if (Confirming) SetMode();
            Notice = Applying && _target?.IsOnline == true && error is (HttpRequestException or OperationCanceledException)
                ? "未能确认同步结果，请先刷新账号资料，避免重复上传。"
                : DescribeError(error);
            _session.NotifyTask(Notice, true);
        }
        finally
        {
            Applying = false;
            _busy = false;
            UpdateCategories();
            Changed(nameof(AllLabel)); Changed(nameof(FavoritesLabel)); Changed(nameof(EmptyLabel));
            Changed(nameof(IsBusy)); Changed(nameof(CanReturn)); Changed(nameof(CanFilter)); Changed(nameof(CanBatch)); Changed(nameof(CanBrowse)); CommandManager.InvalidateRequerySuggested();
        }
    }

    private static string DescribeError(Exception error) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "未找到该玩家或皮肤，请检查玩家名或 UUID。",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "请求过于频繁，请稍后再试。",
        HttpRequestException or OperationCanceledException => "无法获取公开皮肤，请检查网络后重试。",
        JsonException => "无法读取官方玩家档案，请稍后重试。",
        UnauthorizedAccessException => "没有文件访问权限，请检查所在目录。",
        InvalidDataException or InvalidOperationException => error.Message,
        IOException => "文件读写失败，请检查文件是否被占用或磁盘空间是否充足。",
        _ => "无法读取这张皮肤，请检查 PNG 格式和尺寸。"
    };

    public void Dispose()
    {
        Application.Dispose();
        State.Filter = Filter;
        State.Scope = Scope;
        State.Sort = Sort;
        State.Category = Category;
        State.LocalSelection = Selected?.FilePath ?? "";
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
