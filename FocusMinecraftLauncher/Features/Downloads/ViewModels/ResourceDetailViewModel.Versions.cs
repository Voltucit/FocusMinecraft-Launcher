using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Downloads.Models;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Features.Downloads.ViewModels;

public sealed record ResourceVersionChoice(string Key, string Title, int Count = 0);

public sealed class ResourceFileRowViewModel : ObservableObject
{
    private readonly ResourceDetailViewModel _owner;
    public ResourceFileItem File { get; }
    public bool IsRecommended { get; }
    public bool IsSelected => ReferenceEquals(_owner.SelectedFile, File);
    public string SourceText => File.IsCurseForge ? "CurseForge" : "Modrinth";
    public string FileExtension => System.IO.Path.GetExtension(File.FileName);
    public string FileNameStem => File.FileName[..^FileExtension.Length];
    public string Compatibility => File.GameVersions.Length == 0 ? "兼容版本未提供" : "Minecraft " + ResourceText.FullVersions(File.GameVersions);
    public string ReleaseText => File.ReleaseType switch
    {
        ResourceReleaseType.Release => "正式版",
        ResourceReleaseType.Beta => "测试版 Beta",
        ResourceReleaseType.Alpha => "测试版 Alpha",
        _ => "类型未知"
    };
    public bool HasDependencyDetails => File.EffectiveDependencies?.Count > 0
        || File.CoreVersion?.Dependencies.Any(dependency => dependency.DependencyType is "required" or "optional") == true;
    public string PublishedText => File.PublishedAt is null ? "日期未提供" : File.DateText;
    public UiCommand Select { get; }
    public UiCommand ViewDependencies { get; }
    public UiCommand DownloadPreview { get; }

    public ResourceFileRowViewModel(ResourceDetailViewModel owner, ResourceFileItem file, bool recommended, Action<ResourceFileItem> preview)
    {
        _owner = owner;
        File = file;
        IsRecommended = recommended;
        Select = new(_ => owner.SelectFile(file));
        ViewDependencies = new(_ => { owner.SelectFile(file); owner.SelectedTab = 3; });
        DownloadPreview = new(_ => { owner.SelectFile(file); preview(file); });
    }
}

public sealed partial class ResourceDetailViewModel
{
    private bool _updatingVersions;
    private bool _versionsReady;
    private bool _hideTesting;
    // null 跟随最新版本，空字符串表示用户选择了整个系列。
    private string? _requestedSeries;
    private string? _requestedVersion;
    private string? _chosenFileId;
    private string _loader = "";
    private ResourceVersionChoice? _series;
    private ResourceVersionChoice? _version;
    private readonly Dictionary<string, List<ResourceFileItem>> _seriesFiles = [];

    public IReadOnlyList<ResourceVersionChoice> Series { get; private set; } = [];
    public IReadOnlyList<ResourceVersionChoice> Versions { get; private set; } = [];
    public IReadOnlyList<ResourceVersionChoice> Loaders { get; private set; } = [];
    public IReadOnlyList<ResourceFileRowViewModel> VisibleFiles { get; private set; } = [];
    public string GameVersion => _version?.Key ?? _requestedVersion ?? "";
    public string FileCountText => VisibleFiles.Count > 0 ? $"{VisibleFiles.Count} 个文件" : "";
    public string SelectedLoader => _loader;
    public bool ShowLoaders => Loaders.Count > 2 || _loader.Length > 0;
    public string EmptyMessage => VisibleFiles.Count > 0 || IsLoading ? ""
        : !HasFiles ? "暂无可下载的文件"
        : HideTesting ? "没有匹配的文件，可取消隐藏测试版或调整筛选。" : "没有匹配的文件，请调整游戏版本或加载器。";
    public bool CanResetFilters => HasFiles && VisibleFiles.Count == 0 && !IsLoading;
    public UiCommand ResetFilters { get; }

    public bool HideTesting
    {
        get => _hideTesting;
        set
        {
            if (_updatingVersions || !Set(ref _hideTesting, value)) return;
            _chosenFileId = null;
            RebuildVersions();
        }
    }

    public ResourceVersionChoice? CurrentLoader
    {
        get => Loaders.FirstOrDefault(item => item.Key.Equals(_loader, StringComparison.OrdinalIgnoreCase));
        set
        {
            if (_updatingVersions || value == null || value == CurrentLoader) return;
            _loader = value.Key;
            _chosenFileId = null;
            RebuildVersions();
        }
    }

    public ResourceVersionChoice? CurrentSeries
    {
        get => _series;
        set
        {
            if (_updatingVersions || value == null || value == _series) return;
            _requestedSeries = value.Key;
            _requestedVersion = null;
            _chosenFileId = null;
            UpdateSelection(rebuildSeries: false);
        }
    }

    public ResourceVersionChoice? CurrentVersion
    {
        get => _version;
        set
        {
            if (_updatingVersions || value == null || value == _version) return;
            _requestedSeries = _series?.Key;
            _requestedVersion = value.Key;
            _chosenFileId = null;
            UpdateSelection(rebuildSeries: false);
        }
    }

    public void ApplyFilter(ResourceFilter? filter)
    {
        ClearNotice();
        _loader = Project.UsesEnvironment && filter?.Loader is { Length: > 0 } loader && loader != "全部" ? loader : "";
        _requestedVersion = filter?.GameVersion is { Length: > 0 } version && version != "全部" ? version : null;
        _requestedSeries = _requestedVersion == null ? null : MinecraftVersionOrder.Series(_requestedVersion);
        _chosenFileId = null;
        _version = null;
        _series = null;
        _versionsReady = false;
        if (SelectedTab is 2 or 3) RebuildVersions();
    }

    internal void SelectFile(ResourceFileItem file)
    {
        _chosenFileId = file.Id;
        if (VisibleFiles.Any(row => ReferenceEquals(row.File, file)))
        {
            // 用户点过文件后，较迟到达的另一平台不能更换当前游戏版本。
            _requestedSeries = _series?.Key;
            _requestedVersion = GameVersion;
            Entry.SelectedFile = file;
            return;
        }

        // 用户也可以在前置资源页选择其他系列的文件。
        if (!MatchesLoader(file)) _loader = "";
        _requestedVersion = file.GameVersions.OrderDescending(MinecraftVersionOrder.Instance).FirstOrDefault();
        _requestedSeries = _requestedVersion == null ? "未提供" : MinecraftVersionOrder.Series(_requestedVersion);
        RebuildVersions();
    }

    private void RebuildVersions(bool resetScroll = true) => UpdateSelection(true, resetScroll);

    private void UpdateSelection(bool rebuildSeries, bool resetScroll = true)
    {
        _updatingVersions = true;
        var previous = Entry.SelectedFile;
        try
        {
            _versionsReady = true;
            if (rebuildSeries) BuildSeries();
            var seriesChanged = rebuildSeries || _series?.Key != _requestedSeries;
            if (seriesChanged)
            {
                _series = Series.FirstOrDefault(item => item.Key == _requestedSeries) ?? Series.FirstOrDefault();
                BuildVersions();
            }
            _version = Versions.FirstOrDefault(item => item.Key.Equals(_requestedVersion, StringComparison.OrdinalIgnoreCase))
                ?? Versions.FirstOrDefault(item => Version.TryParse(item.Key, out _)) ?? Versions.FirstOrDefault();
            BuildFileRows();

            if (rebuildSeries)
            {
                Changed(nameof(Loaders));
                Changed(nameof(CurrentLoader));
                Changed(nameof(ShowLoaders));
                Changed(nameof(Series));
                Changed(nameof(AvailableFiles));
            }
            if (seriesChanged)
            {
                Changed(nameof(CurrentSeries));
                Changed(nameof(Versions));
            }
            Changed(nameof(CurrentVersion));
            Changed(nameof(GameVersion));
            Changed(nameof(VisibleFiles));
            Changed(nameof(FileCountText));
            Changed(nameof(SelectedFile));
            Changed(nameof(EmptyMessage));
            Changed(nameof(CanResetFilters));
            RefreshDependencies();
        }
        finally { _updatingVersions = false; }
        if (resetScroll) FileScroll.Reset();
        if (SelectedTab == 3 && !Entry.IsExpanded && (rebuildSeries || !ReferenceEquals(previous, Entry.SelectedFile)))
            _ = Entry.ResolveDependenciesAsync();
    }

    private void BuildSeries()
    {
        if (!Project.UsesEnvironment) _loader = "";
        var loaders = Project.Files.SelectMany(FileLoaders).Append(_loader)
            .Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(LoaderOrder).ThenBy(LoaderTitle, StringComparer.OrdinalIgnoreCase);
        Loaders = Project.UsesEnvironment
            ? [new("", Project.Category == DownloadSection.Shaders ? "全部环境" : "全部加载器"),
               .. loaders.Select(key => new ResourceVersionChoice(key, LoaderTitle(key)))]
            : [];
        // 一个文件可以属于多个系列，但同一系列中的多个补丁版本只计一次。
        _seriesFiles.Clear();
        foreach (var file in AvailableFiles.Where(MatchesLoader))
        {
            foreach (var series in FileSeries(file))
            {
                if (!_seriesFiles.TryGetValue(series, out var group)) _seriesFiles.Add(series, group = []);
                group.Add(file);
            }
        }
        // 精确的实例筛选无匹配时保留原条件，避免把不兼容的文件推荐给用户。
        if (_requestedSeries != null) _seriesFiles.TryAdd(_requestedSeries, []);
        Series = _seriesFiles.OrderByDescending(pair => pair.Key, MinecraftVersionOrder.Instance)
            .Select(pair => new ResourceVersionChoice(pair.Key, pair.Key switch
            {
                "其他" => "其他版本",
                "未提供" => "未标注版本",
                _ => pair.Key + " 系列"
            }, pair.Value.Count)).ToArray();
    }

    private void BuildVersions()
    {
        if (_series == null)
        {
            Versions = [];
            return;
        }

        var numbers = _seriesFiles[_series.Key].SelectMany(file => file.GameVersions)
            .Where(number => MinecraftVersionOrder.Series(number) == _series.Key)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderDescending(MinecraftVersionOrder.Instance).ToList();
        if (_requestedVersion is { Length: > 0 } exact && !numbers.Contains(exact, StringComparer.OrdinalIgnoreCase))
            numbers.Insert(0, exact);
        var versions = numbers.Select(number => new ResourceVersionChoice(number, number)).ToList();
        if (versions.Count != 1)
            versions.Insert(0, new("", _series.Key == "未提供" ? "版本未提供" : "整个系列"));
        Versions = versions;
    }

    private void BuildFileRows()
    {
        IReadOnlyList<ResourceFileItem> files = _series == null ? [] : _seriesFiles[_series.Key];
        var matching = files.Where(file => GameVersion.Length == 0
                || file.GameVersions.Contains(GameVersion, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(file => file.PublishedAt).ThenBy(file => file.FileName, StringComparer.OrdinalIgnoreCase).ToList();
        // 只提升最新一份正式版，其余文件保持发布时间倒序。未知类型仍可下载。
        var index = matching.FindIndex(file => file.ReleaseType == ResourceReleaseType.Release);
        if (index > 0)
        {
            var recommended = matching[index];
            matching.RemoveAt(index);
            matching.Insert(0, recommended);
        }
        VisibleFiles = matching.Select((file, i) => new ResourceFileRowViewModel(this, file, i == 0 && index >= 0, _preview)).ToArray();
        Entry.SelectedFile = matching.FirstOrDefault(file => file.Id == _chosenFileId) ?? matching.FirstOrDefault();
    }

    private static IEnumerable<string> FileSeries(ResourceFileItem file) =>
        file.GameVersions.Select(MinecraftVersionOrder.Series).Distinct().DefaultIfEmpty("未提供");

    private bool MatchesLoader(ResourceFileItem file) => SelectedLoader.Length == 0
        || FileLoaders(file).Contains(SelectedLoader, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> FileLoaders(ResourceFileItem file) => file.Loaders.Length > 0 ? file.Loaders
        : file.Environment?.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
    private static int LoaderOrder(string loader) => loader.ToLowerInvariant() switch
    { "fabric" => 0, "forge" => 1, "neoforge" => 2, "quilt" => 3, "iris" => 4, "optifine" => 5, _ => 6 };
    private static string LoaderTitle(string loader) => loader.ToLowerInvariant() switch
    { "fabric" => "Fabric", "forge" => "Forge", "neoforge" => "NeoForge", "quilt" => "Quilt", "iris" => "Iris", "optifine" => "OptiFine", "liteloader" => "LiteLoader", _ => loader };
}
