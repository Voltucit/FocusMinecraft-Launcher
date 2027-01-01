using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Infrastructure.Runtime;

namespace FocusMinecraftLauncher.Features.Settings.ViewModels;

public enum JavaDetectionState { NotStarted, Detecting, Succeeded, Empty, Failed }

/// <summary>用户主动检测时调用核心 JavaReader，保存前只维护当前路径草稿。</summary>
public sealed class JavaDetectionViewModel : ObservableObject
{
    private JavaDetectionState _state;
    private bool _expanded;
    private bool _filterExpanded;
    private bool _hideDuplicateVersions;
    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (!Set(ref _expanded, value) || !value || IsBusy || !_refreshPending || !JavaScanner.HasScanned) return;
            // 游戏启动可能已按需补扫，直接显示这次的新结果。
            _refreshPending = false;
            ShowResults(JavaScanner.Cached);
        }
    }
    public bool IsFilterExpanded
    {
        get => _filterExpanded;
        set { if (Set(ref _filterExpanded, value)) Changed(nameof(FilterToggleText)); }
    }
    public string FilterToggleText => IsFilterExpanded ? "收起选项" : "显示选项";
    public UiCommand ToggleFilter { get; }
    public bool HideDuplicateVersions
    {
        get => _hideDuplicateVersions;
        set
        {
            if (!Set(ref _hideDuplicateVersions, value)) return;
            RefreshVisibleResults();
            Changed(nameof(StatusText));
        }
    }
    public string SelectionText => _selectedPath.Length == 0 ? "自动选择" : Results.FirstOrDefault(item => item.IsSelected) is { } selected ? "Java " + selected.Major + " / " + selected.Version : "自定义 Java";
    public string SelectedPath => _selectedPath;
    private string _error = "", _selectedPath = "", _scanProgress = "";
    private CancellationTokenSource? _detection;
    private readonly BatchCollection<JavaRuntimeOption> _results = [];
    private readonly BatchCollection<JavaRuntimeOption> _visibleResults = [];
    public ObservableCollection<JavaRuntimeOption> Results => _results;
    public ObservableCollection<JavaRuntimeOption> VisibleResults => _visibleResults;
    public JavaDetectionState State
    {
        get => _state;
        set { if (Set(ref _state, value)) { RefreshState(); CommandManager.InvalidateRequerySuggested(); } }
    }
    public string Error { get => _error; set { if (Set(ref _error, value)) Changed(nameof(StatusText)); } }
    public bool IsBusy => State == JavaDetectionState.Detecting;
    public bool HasResults => Results.Count > 0 && State is JavaDetectionState.Succeeded or JavaDetectionState.Detecting;
    public bool HasFailed => State == JavaDetectionState.Failed;
    public string StatusText => State switch
    {
        JavaDetectionState.Detecting => _scanProgress.Length > 0 ? _scanProgress : "正在检测本机 Java…",
        JavaDetectionState.Succeeded when Results.Count > 0 => HideDuplicateVersions
            ? $"检测结果：{VisibleResults.Count} / {Results.Count} 项（已隐藏相同版本）"
            : $"检测结果：{Results.Count} 项",
        JavaDetectionState.Succeeded or JavaDetectionState.Empty => _error.Length > 0 ? _error : "未找到 Java，可浏览选择可执行文件。",
        JavaDetectionState.Failed => string.IsNullOrWhiteSpace(Error) ? "检测失败，请重试或浏览选择 Java。" : "检测失败：" + Error,
        _ => "尚未检测"
    };
    public UiCommand Detect { get; }
    public UiCommand DeepDetect { get; }
    public UiCommand CancelDetect { get; }
    public UiCommand Select { get; }
    public UiCommand SelectAutomatic { get; }
    public UiCommand Install { get; }
    /// <summary>实例页已知所需版本时由外部指定，作为下载对话框的默认选中项。</summary>
    public int? RecommendedMajor { get; set; }
    private bool _installing;
    public bool IsInstalling { get => _installing; private set { if (Set(ref _installing, value)) { Changed(nameof(InstallStatus)); CommandManager.InvalidateRequerySuggested(); } } }
    private double _installProgress;
    public double InstallProgress { get => _installProgress; private set => Set(ref _installProgress, value); }
    private string _installStatus = "";
    public string InstallStatus { get => _installStatus; private set => Set(ref _installStatus, value); }
    private readonly Action<string> _selectPath;
    private readonly Func<bool> _mirror;
    private readonly Action<IReadOnlyList<FMCore.Java.JavaInfo>>? _saveCache;
    private readonly Action<string, bool> _notify;

    public JavaDetectionViewModel(Action<string, bool> notify, Action<string> selectPath, Func<bool>? mirror = null, Action<IReadOnlyList<FMCore.Java.JavaInfo>>? saveCache = null)
    {
        _selectPath = selectPath;
        _notify = notify;
        _mirror = mirror ?? (() => false);
        _saveCache = saveCache;
        Detect = new(async _ => { IsExpanded = true; await RunAsync(false, manual: true); }, _ => !IsBusy);
        ToggleFilter = new(_ => IsFilterExpanded = !IsFilterExpanded);
        DeepDetect = new(async _ =>
        {
            IsExpanded = true;
            if (!Presentation.Dialogs.MessageDialog.Confirm("全盘扫描 Java？",
                    "会遍历所有固定磁盘，可能需要几十秒到几分钟，也可能遇到无权限目录。扫描过程中可以取消。",
                    "开始全盘扫描", "取消", warning: false)) return;
            await RunAsync(true, manual: true);
        }, _ => !IsBusy);
        CancelDetect = new(_ => _detection?.Cancel(), _ => IsBusy);
        Select = new(value => { if (value is JavaRuntimeOption result) { selectPath(result.Path); IsExpanded = false; } },
            value => HasResults && value is JavaRuntimeOption result && !string.IsNullOrWhiteSpace(result.Path));
        SelectAutomatic = new(_ =>
        {
            // 实例页知道目标版本时直接选中匹配项；全局设置没有目标版本，保持自动让每个游戏自行匹配。
            JavaRuntimeOption? best = null;
            if (RecommendedMajor is { } major)
                best = Results.FirstOrDefault(java => java.Major == major)
                    ?? Results.Where(java => java.Major > major).OrderBy(java => java.Major).FirstOrDefault();
            selectPath(best?.Path ?? "");
            IsExpanded = false;
        });
        Install = new(async _ =>
        {
            if (Presentation.Dialogs.JavaDownloadDialog.Ask(RecommendedMajor) is { } major) await InstallAsync(major);
        }, _ => !IsBusy && !IsInstalling);
        Results.CollectionChanged += ResultsChanged;
    }
    /// <summary>下载并安装官方运行时；成功后直接选中它，省去用户再去列表里找。</summary>
    private async Task InstallAsync(int major)
    {
        if (!Infrastructure.Runtime.JavaBootstrap.CanInstall(major))
        {
            InstallStatus = $"启动器不能自动安装 Java {major}，请手动安装后在列表中选择。";
            _notify(InstallStatus, true);
            return;
        }
        IsInstalling = true; InstallProgress = 0; InstallStatus = $"正在下载 Java {major}…";
        try
        {
            var java = await Infrastructure.Runtime.JavaBootstrap.InstallAsync(major, _mirror(), progress => OnUi(() =>
            {
                if (!string.IsNullOrWhiteSpace(progress.Message)) InstallStatus = progress.Message;
                if (progress.Download is { TotalBytes: > 0 } download)
                    InstallProgress = Math.Clamp(download.ProcessedBytes * 100d / download.TotalBytes, 0, 100);
            }), CancellationToken.None);
            OnUi(() => InstallStatus = $"Java {java.Version} 已安装完成。");
            _notify(InstallStatus, false);
            _selectPath(java.Executable);
            await RunAsync(false);
        }
        catch (Exception error)
        {
            OnUi(() => InstallStatus = "下载失败：" + Infrastructure.Runtime.RuntimeSupport.Error(error));
            _notify(InstallStatus, true);
        }
        finally { OnUi(() => IsInstalling = false); }
    }
    /// <summary>下载进度回调来自后台线程，落到界面状态前统一切回 UI 线程。</summary>
    private static void OnUi(Action action)
    {
        if (System.Windows.Application.Current is { } app && !app.Dispatcher.CheckAccess()) app.Dispatcher.Invoke(action);
        else action();
    }
    private bool _refreshPending;

    /// <summary>缓存已经在后台核实过路径。有结果时先开放选择，没有才立即检测。</summary>
    internal void Initialize(CancellationToken lifetime)
    {
        if (State != JavaDetectionState.NotStarted || IsInstalling || lifetime.IsCancellationRequested) return;
        var cached = JavaScanner.Cached;
        if (cached.Count == 0) { _ = RunAsync(false, lifetime: lifetime); return; }
        ShowResults(cached);
        _refreshPending = !JavaScanner.HasScanned;
    }

    internal Task RefreshCacheAsync(CancellationToken lifetime)
    {
        if (!_refreshPending || IsBusy || IsInstalling || lifetime.IsCancellationRequested) return Task.CompletedTask;
        _refreshPending = false;
        if (!JavaScanner.HasScanned) return RunAsync(false, lifetime: lifetime);
        ShowResults(JavaScanner.Cached);
        return Task.CompletedTask;
    }

    private void ShowResults(IReadOnlyList<FMCore.Java.JavaInfo> javas)
    {
        _results.Replace(javas.Select(java => new JavaRuntimeOption(java.MajorVersion, java.Version,
            java.Executable, java.Architecture ?? "架构未提供")).ToArray());
        State = Results.Count > 0 ? JavaDetectionState.Succeeded : JavaDetectionState.Empty;
    }

    private async Task RunAsync(bool deep, bool manual = false, CancellationToken lifetime = default)
    {
        if (IsBusy) return;
        _refreshPending = false;
        _detection?.Dispose();
        _detection = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        State = JavaDetectionState.Detecting; Error = ""; _scanProgress = deep ? "正在全盘扫描 Java…" : "正在检测本机 Java…";
        Changed(nameof(StatusText));
        try
        {
            var progress = new Progress<string>(text => OnUi(() => { _scanProgress = text; Changed(nameof(StatusText)); }));
            var javas = await JavaScanner.GetJavasAsync(deep, progress, _detection.Token);
            if (lifetime.IsCancellationRequested) return;
            ShowResults(javas);
            _saveCache?.Invoke(javas);
            if (manual) _notify(Results.Count == 0 ? "未检测到可用的 Java。" : $"检测完成，找到 {Results.Count} 个 Java。", false);
        }
        catch (OperationCanceledException)
        {
            State = Results.Count > 0 ? JavaDetectionState.Succeeded : JavaDetectionState.Empty;
            Error = "已取消检测。";
        }
        catch (Exception error)
        {
            Error = RuntimeSupport.Error(error);
            State = Results.Count > 0 ? JavaDetectionState.Succeeded : JavaDetectionState.Failed;
            if (manual) _notify(Error, true);
        }
        finally
        {
            _scanProgress = ""; _detection?.Dispose(); _detection = null;
            Changed(nameof(StatusText));
        }
    }

    /// <summary>路径变化时同步列表的当前选择标记，结果列表本身不决定保存时机。</summary>
    public void UpdateSelection(string path)
    {
        _selectedPath = path.Trim();
        foreach (var item in Results) item.IsSelected = string.Equals(item.Path, _selectedPath, StringComparison.OrdinalIgnoreCase);
        Changed(nameof(SelectionText)); Changed(nameof(SelectedPath));
    }
    private void ResultsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    { RefreshVisibleResults(); UpdateSelection(_selectedPath); RefreshState(); CommandManager.InvalidateRequerySuggested(); }
    private void RefreshVisibleResults()
    {
        IEnumerable<JavaRuntimeOption> source = HideDuplicateVersions
            ? Results.GroupBy(java => java.Version, StringComparer.OrdinalIgnoreCase).Select(group => group.First())
            : Results;
        _visibleResults.Replace(source.ToArray());
    }
    private void RefreshState() { Changed(nameof(IsBusy)); Changed(nameof(HasResults)); Changed(nameof(HasFailed)); Changed(nameof(StatusText)); }
}

/// <summary>由实际运行 Java 后返回的版本、路径和架构；显示统一为“Java 大版本 / 具体版本 / 路径”。</summary>
public sealed class JavaRuntimeOption(int major, string version, string path, string architecture) : ObservableObject
{
    private bool _selected;
    public int Major { get; } = major;
    public string Version { get; } = version;
    public string Path { get; } = path;
    public string Architecture { get; } = architecture;
    public string Headline => $"Java {Major} / {Version} / {Path}";
    public bool IsSelected { get => _selected; internal set => Set(ref _selected, value); }
}
