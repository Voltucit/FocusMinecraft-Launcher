using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Infrastructure.Authentication;
using Entry = FocusMinecraftLauncher.Infrastructure.Authentication.PlayerSkinStore.Entry;

namespace FocusMinecraftLauncher.Features.Accounts.ViewModels;

internal sealed partial class PlayerSkinLibraryViewModel
{
    private sealed class SkinCollection : ObservableCollection<Entry>
    {
        public void Reset(IEnumerable<Entry> entries)
        {
            Items.Clear();
            foreach (var item in entries) Items.Add(item);
            OnPropertyChanged(new(nameof(Count)));
            OnPropertyChanged(new("Item[]"));
            OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
        }
    }

    private const string AllCategories = "全部分类", NoCategory = "未分类";
    private string _category = AllCategories, _editCategory = "", _batchCategory = "";
    private int _sort;
    private bool _managing, _batchConfirming;
    private readonly HashSet<Entry> _marked = [];

    public string[] Categories { get; private set; } = [AllCategories, NoCategory];
    public string Category
    {
        get => _category;
        set { if (value != null && Set(ref _category, value)) RefreshFilter(); }
    }
    public string EditCategory { get => _editCategory; set => Set(ref _editCategory, value); }
    public string BatchCategory { get => _batchCategory; set => Set(ref _batchCategory, value); }
    public int Sort
    {
        get => _sort;
        set { if (value is >= 0 and <= 3 && Set(ref _sort, value)) ApplySort(); }
    }

    private bool MatchesCategory(Entry item) => Category == AllCategories ||
        string.Equals(item.Category, Category == NoCategory ? "" : Category, StringComparison.OrdinalIgnoreCase);

    private static string CheckedCategory(string value)
    {
        var name = value.Trim();
        if (name is AllCategories or NoCategory || name.Length > 30)
            throw new InvalidDataException("请输入其他分类名称，留空可清除分类。");
        return name;
    }

    private void UpdateCategories()
    {
        string[] categories = [AllCategories, NoCategory, .. _items.Select(x => x.Category)
            .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)];
        if (Categories.SequenceEqual(categories)) return;
        Categories = categories;
        Changed(nameof(Categories));
        Category = Categories.FirstOrDefault(c => string.Equals(c, Category, StringComparison.OrdinalIgnoreCase)) ?? AllCategories;
        Changed(nameof(Category));
    }

    private void ApplySort()
    {
        var selection = Selected;
        using (Skins.DeferRefresh())
        {
            Skins.SortDescriptions.Clear();
            var field = Sort switch { 1 => nameof(Entry.Added), 2 => nameof(Entry.LastUsed), 3 => nameof(Entry.Uses), _ => null };
            if (field != null) Skins.SortDescriptions.Add(new(field, ListSortDirection.Descending));
            Skins.SortDescriptions.Add(new(nameof(Entry.Name), ListSortDirection.Ascending));
        }
        if (selection != null && Skins.Contains(selection)) Selected = selection;
        Changed(nameof(SelectLabel));
    }

    private void OpenSourcePage()
    {
        if (Selected?.Info.SourceId is not > 0) return;
        try { Process.Start(new ProcessStartInfo($"https://littleskin.cn/skinlib/show/{Selected.Info.SourceId}") { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        { Notice = _session.NotifyResult("无法打开 LittleSkin，请检查默认浏览器设置。", true); }
    }

    public bool Managing => _managing;
    public string ManageLabel => Managing ? "退出多选" : "多选";
    public bool CanBatch => Managing && CanFilter && _marked.Count > 0;
    public string SelectionLabel => $"已选 {_marked.Count} 张";
    public string SelectLabel => _marked.Count == Skins.Count && _marked.Count > 0 ? "取消全选" : "全选当前结果";
    public string DeleteSummary => $"永久删除选中的 {_marked.Count} 张库内皮肤？已应用的皮肤不受影响。";
    public bool BatchConfirming
    {
        get => _batchConfirming;
        private set
        {
            if (!Set(ref _batchConfirming, value)) return;
            Changed(nameof(CanFilter)); Changed(nameof(CanBatch)); Changed(nameof(DeleteSummary));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public UiCommand ToggleManagement { get; }
    public UiCommand ToggleMark { get; }
    public UiCommand SelectVisible { get; }
    public UiCommand SetBatchCategory { get; }
    public UiCommand SetBatchFavorite { get; }
    public UiCommand AskDeleteBatch { get; }
    public UiCommand CancelDeleteBatch { get; }
    public UiCommand DeleteBatch { get; }
    public UiCommand OpenSource { get; }

    private void SetManaging(bool active)
    {
        _managing = active;
        BatchConfirming = false;
        ClearMarks();
        BatchCategory = "";
        Notice = "";
        Changed(nameof(Managing)); Changed(nameof(ManageLabel)); Changed(nameof(CanBrowse));
    }

    internal void CancelManagement()
    {
        if (IsBusy) return;
        if (BatchConfirming) BatchConfirming = false;
        else SetManaging(false);
    }

    private void Mark(Entry entry)
    {
        if (!_marked.Add(entry)) _marked.Remove(entry);
        entry.Card.Marked = _marked.Contains(entry);
        SelectionChanged();
    }

    private void SelectAllVisible()
    {
        if (_marked.Count == Skins.Count) { ClearMarks(); return; }
        foreach (Entry item in Skins)
        {
            _marked.Add(item);
            item.Card.Marked = true;
        }
        SelectionChanged();
    }

    private void ClearMarks()
    {
        foreach (var item in _marked) item.Card.Marked = false;
        _marked.Clear();
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        Changed(nameof(SelectionLabel)); Changed(nameof(SelectLabel)); Changed(nameof(CanBatch));
        CommandManager.InvalidateRequerySuggested();
    }

    private Task AssignCategoryAsync() => RunAsync("正在更新分类…", async () =>
    {
        var category = CheckedCategory(BatchCategory);
        var snapshot = _marked.ToArray();
        var changes = await Task.Run(() => _store.SetCategories(snapshot, category, _token), _token);
        _token.ThrowIfCancellationRequested();
        FinishBatch("更新分类", snapshot, changes, changes.Count == snapshot.Length ? null : "部分文件已更改或无法读取。");
    });

    private Task ChangeFavoritesAsync(bool favorite) => RunAsync("正在更新收藏…", () =>
        ChangeMarkedAsync(favorite ? "收藏" : "取消收藏", item => _store.SetFavorite(item, favorite)));

    internal Task ExportMarkedAsync(string folder) => RunAsync("正在导出…", () =>
        ChangeMarkedAsync("导出", item => { _store.Export(item, folder); return item; }));

    private Task DeleteMarkedAsync() => RunAsync("正在删除…", async () =>
    {
        try { await ChangeMarkedAsync("删除", item => { _store.Delete(item); return null; }); }
        finally { BatchConfirming = false; }
    });

    private async Task ChangeMarkedAsync(string action, Func<Entry, Entry?> change)
    {
        var snapshot = _marked.ToArray();
        if (snapshot.Length == 0) return;
        var changed = new Dictionary<Entry, Entry?>();
        string? firstFailure = null;
        await Task.Run(() =>
        {
            foreach (var item in snapshot)
            {
                _token.ThrowIfCancellationRequested();
                try { changed[item] = change(item); }
                catch (Exception error) when (PlayerSkinStore.IsImageError(error))
                { firstFailure ??= $"「{item.Name}」{DescribeError(error)}"; }
            }
        }, _token);
        _token.ThrowIfCancellationRequested();
        FinishBatch(action, snapshot, changed, firstFailure);
    }

    private void FinishBatch(string action, Entry[] snapshot, Dictionary<Entry, Entry?> changed, string? firstFailure)
    {
        var selected = Selected;
        ClearMarks();
        if (changed.Any(pair => pair.Key != pair.Value))
        {
            var updated = _items.Select(x => changed.GetValueOrDefault(x, x)).OfType<Entry>().ToArray();
            _items.Reset(updated);
        }
        if (selected != null && changed.GetValueOrDefault(selected, selected) is { } current && Skins.Contains(current))
            Selected = current;
        foreach (var item in snapshot)
            if (!changed.ContainsKey(item) && Skins.Contains(item)) { _marked.Add(item); item.Card.Marked = true; }
        SelectionChanged();
        Notice = $"已{action} {changed.Count} 张皮肤。" +
            (firstFailure == null ? "" : $"{snapshot.Length - changed.Count} 张失败。{firstFailure}");
        _session.NotifyTask(Notice, firstFailure != null);
    }
}
