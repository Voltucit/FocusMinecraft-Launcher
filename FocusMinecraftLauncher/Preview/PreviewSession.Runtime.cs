using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using FMCore.Downloads;
using FMCore.Installer;
using FMCore.Launch;
using FMCore.Logger;
using FMCore.Modsloader;
using FMCore.Versions;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FocusMinecraftLauncher.Infrastructure.Runtime;

namespace FocusMinecraftLauncher.Preview;

public sealed partial class PreviewSession
{
    private readonly Dictionary<PreviewTask, CancellationTokenSource> _operations = [];
    private readonly Dictionary<PreviewTask,Task> _executions = [];
    private readonly Dictionary<PreviewTask, Func<PreviewTask, CancellationToken, Task>> _retryOperations = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PreviewTask, string> _taskStages = new();
    private readonly Dictionary<string, InstallationWriter> _rootWriters = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _incomplete = new(StringComparer.OrdinalIgnoreCase);
    private int _refreshRevision;
    private bool _instanceRefreshPending;
    private Task? _instanceRefreshTask;
    private string _selectedRoot = "", _restoreId = "";
    private InstanceDirectoryWatcher? _instanceWatcher;
    private InstanceStore.VersionIndex? _versionIndex;
    private ObservableCollection<PreviewInstance>? _cachedInstances;
    private PreviewInstance? _cachedSelection;

    // 缓存只给主页和选择列表预览，安装、启动、修改设置始终使用核对过的 Instances。
    internal ObservableCollection<PreviewInstance> DisplayInstances => _cachedInstances ?? Instances;
    internal PreviewInstance? DisplayInstance => _cachedSelection ?? CurrentInstance;

    private async Task RestoreVersionIndexAsync(string root)
    {
        var revision = _refreshRevision;
        var index = new InstanceStore.VersionIndex(root);
        var preview = await Task.Run(index.Restore, _lifetime.Token);
        if (_lifetime.IsCancellationRequested || revision != _refreshRevision
            || !string.Equals(root, SelectedRoot, StringComparison.OrdinalIgnoreCase)) return;
        _versionIndex = index;
        ShowCachedInstances(preview.Length > 0 ? preview : null);
    }

    private void ShowCachedInstances(PreviewInstance[]? preview)
    {
        if (preview == null && _cachedInstances == null && _cachedSelection == null) return;
        _cachedInstances = preview == null ? null : new(preview.Where(item => !_incomplete.Contains(InstanceStore.Key(item.Root, item.Id))));
        _cachedSelection = _cachedInstances?.FirstOrDefault(item => item.Id == _restoreId) ?? _cachedInstances?.FirstOrDefault();
        Changed(nameof(DisplayInstances));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }
    public string SelectedRoot => _selectedRoot;
    private bool _applyingIsolation;
    public bool IsApplyingIsolation => _applyingIsolation;
    /// <summary>实例文件发生变化后通知已打开的管理页；目录和实例标识共同确定通知范围。</summary>
    public event Action<string, string>? InstanceContentChanged;
    public void NotifyInstanceContentChanged(string root, string id)
    {
        InstanceContentChanged?.Invoke(root, id);
        SignalInstances();
    }
    private Features.Downloads.Models.DownloadNotification? _globalNotification;
    public Features.Downloads.Models.DownloadNotification? GlobalNotification { get=>_globalNotification;private set=>Set(ref _globalNotification,value); }
    public void NotifyTask(string message, bool error)
    {
        if (!string.IsNullOrWhiteSpace(message) && !_lifetime.IsCancellationRequested)
            GlobalNotification = new(message, error);
    }

    internal void NotifyInstanceSwitched(PreviewInstance instance)
    {
        if (CurrentInstance == instance && !_lifetime.IsCancellationRequested)
            GlobalNotification = Features.Downloads.Models.DownloadNotification.ForInstanceSwitch(instance.Name);
    }

    private void NotifyTaskState(PreviewTask task, string message, bool final = false)
    {
        if (!_lifetime.IsCancellationRequested)
            GlobalNotification = new(message, false) { OperationKey = task.NotificationKey, IsInformational = !final };
    }

    // 显式操作的结果同时保留在原页面。进度、自动保存和输入校验仍只更新页面。
    public string NotifyResult(string message, bool error = false)
    {
        NotifyTask(message, error);
        return message;
    }
    public IReadOnlyList<string> GameFolders => (_configuration.ReadNode("gameFolders") as JsonArray)?.Select(n => LauncherConfiguration.Text(n)).Where(s => s.Length > 0).ToArray() ?? [];
    public DownloadSource FileSource
    {
        get
        {
            var selected = _configuration.ReadText("downloads", "fileDownloadSource");
            return selected is "" or "自动选择" ? DownloadSource.Automatic : IsMirrorSource(selected) ? DownloadSource.BmclApi : DownloadSource.Official;
        }
    }
    /// <summary>仅用于支持选源的加载器列表查询；原版列表暂沿用核心的官方源入口。</summary>
    public DownloadSource MetadataSource
    {
        get
        {
            var source = _configuration.ReadText("downloads", "versionListSource");
            return source == "自动选择" ? DownloadSource.Automatic : IsMirrorSource(source) ? DownloadSource.BmclApi : DownloadSource.Official;
        }
    }
    private static bool IsMirrorSource(string value)=>value.Contains("BMCLAPI")||value.StartsWith("优先使用镜像");
    public int DownloadConcurrency => DownloadRecovery.BatchConcurrency;

    private void RestoreRuntimeConfiguration(JsonObject root)
    {
        _selectedRoot = LauncherConfiguration.Text(root["selection"]?["root"], SavedSettings.GameDirectory);
        _restoreId = LauncherConfiguration.Text(root["selection"]?["instanceId"]);
        foreach (var item in root["incompleteInstallations"] as JsonArray ?? []) _incomplete.Add(LauncherConfiguration.Text(item));
    }
    private void SaveInstanceSelection(JsonObject root)
    {
        var selection = LauncherConfiguration.Object(root, "selection");
        selection["instanceId"] = CurrentInstance?.Id;
        selection["root"] = SelectedRoot;
    }
    public async Task SelectRootAsync(string root)
    {
        root = InstanceStore.NormalizeRoot(root);
        // 不在这里清空实例列表：先保留旧条目，等新目录扫描完成后由刷新逻辑逐条替换，
        // 避免切换文件夹时列表瞬间清空、页面出现空白帧。
        if (!string.Equals(root, SelectedRoot, StringComparison.OrdinalIgnoreCase))
        { ShowCachedInstances(null); _selectedRoot = root; _restoreId = ""; CurrentInstance = null; Changed(nameof(SelectedRoot)); SaveSelectedInstance(); }
        await EnsureResourceLinksAsync(root);
        StartInstanceWatcher();
        await RefreshInstancesAsync();
    }

    /// <summary>当前根目录单独指定的 assets / libraries；为空时检查同级的常见分离目录。</summary>
    public string ResourceAssetsDirectory => ReadResourceLink(SelectedRoot, "assets");
    public string ResourceLibrariesDirectory => ReadResourceLink(SelectedRoot, "libraries");

    public async Task SaveResourceDirectoriesAsync(string assets, string libraries)
    {
        string root = InstanceStore.NormalizeRoot(SelectedRoot);
        assets = ValidateResourceDirectory(assets, "assets");
        libraries = ValidateResourceDirectory(libraries, "libraries");
        _configuration.ChangeLauncher(document =>
        {
            var links = LauncherConfiguration.Object(document, "resourceLinks");
            var item = LauncherConfiguration.Object(links, root);
            item["assets"] = assets;
            item["libraries"] = libraries;
        });
        if (!await _configuration.FlushAsync()) throw new IOException("无法保存资源目录设置。");
        await EnsureResourceLinksAsync(root);
        Changed(nameof(ResourceAssetsDirectory)); Changed(nameof(ResourceLibrariesDirectory));
    }

    private static string ValidateResourceDirectory(string path, string kind)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        path = Path.GetFullPath(path.Trim());
        if (path.Any(character => character == '"' || char.IsControl(character)))
            throw new ArgumentException($"{kind} 目录路径包含无效字符。");
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"所选 {kind} 目录不存在。");
        return path;
    }

    private string ReadResourceLink(string root, string kind)
    {
        if (string.IsNullOrWhiteSpace(root)) return "";
        root = InstanceStore.NormalizeRoot(root);
        return LauncherConfiguration.Text(_configuration.ReadNode("resourceLinks", root, kind)).Trim();
    }

    /// <summary>把分离的 assets/libraries 以目录联接挂到游戏根目录；已存在的目录不覆盖。</summary>
    public async Task EnsureResourceLinksAsync(string root)
    {
        root = InstanceStore.NormalizeRoot(root);
        foreach (var kind in new[] { "assets", "libraries" })
        {
            string link = Path.Combine(root, kind);
            if (Directory.Exists(link) || File.Exists(link)) continue;
            var configured = ReadResourceLink(root, kind);
            string target = configured.Length > 0 ? configured : FindSiblingResource(root, kind);
            if (target.Length == 0 || !Directory.Exists(target)) continue;
            try
            {
                Directory.CreateDirectory(root);
                using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                if (process == null) throw new IOException("无法创建资源目录联接。");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(timeout.Token);
                if (process.ExitCode != 0 && !Directory.Exists(link))
                    throw new IOException("无法创建资源目录联接。");
                Log($"已关联 {kind}：{target}");
            }
            catch (Exception error)
            {
                Log($"关联 {kind} 目录失败：{RuntimeSupport.Error(error)}");
            }
        }
    }

    private static string FindSiblingResource(string root, string kind)
    {
        string parent = Path.GetDirectoryName(root) ?? "";
        string[] candidates =
        [
            Path.Combine(root, kind),
            Path.Combine(parent, kind),
            Path.Combine(parent, ".minecraft", kind),
            Path.Combine(Path.GetDirectoryName(parent) ?? "", kind)
        ];
        return candidates.FirstOrDefault(path => path.Length > 0 && Directory.Exists(path) && !string.Equals(Path.GetFullPath(path), Path.Combine(root, kind), StringComparison.OrdinalIgnoreCase)) ?? "";
    }
    public void RememberFolder(string path)
    {
        path = InstanceStore.NormalizeRoot(path);
        _configuration.ChangeLauncher(root =>
        {
            var list = root["gameFolders"] as JsonArray ?? new JsonArray();
            if (!list.Any(item => string.Equals(LauncherConfiguration.Text(item), path, StringComparison.OrdinalIgnoreCase))) list.Add(path);
            if (list.Parent == null) root["gameFolders"] = list;
        });
    }
    /// <summary>忘记用户添加过的父目录；只移除记录，不触碰磁盘上的文件。</summary>
    public void ForgetFolder(string path)
    {
        var full = Path.GetFullPath(path);
        _configuration.ChangeLauncher(root =>
        {
            if (root["gameFolders"] is not JsonArray list) return;
            foreach (var item in list.Where(item => string.Equals(LauncherConfiguration.Text(item), full, StringComparison.OrdinalIgnoreCase)).ToArray()) list.Remove(item);
        });
    }
    /// <summary>重新查询同一份实例目录；修订号阻止较早查询覆盖用户刚切换的目录，安装中的实例不提前登记。</summary>
    public Task RefreshInstancesAsync()
    {
        _instanceRefreshPending = true;
        ++_refreshRevision;
        if (_instanceRefreshTask is { IsCompleted: false }) return _instanceRefreshTask;
        return _instanceRefreshTask = RefreshInstancesCoreAsync();
    }
    private async Task RefreshInstancesCoreAsync()
    {
        InstanceError = "";
        if (!IsLoading) { IsLoading = true; SignalInstances(); }
        try
        {
            while (_instanceRefreshPending && !_lifetime.IsCancellationRequested)
            {
                _instanceRefreshPending = false;
                var revision = _refreshRevision;
                var root = SelectedRoot;
                InstanceError = "";
                try
                {
                    bool Stale() => revision != _refreshRevision || !string.Equals(root, SelectedRoot, StringComparison.OrdinalIgnoreCase);
                    if (_versionIndex == null || !string.Equals(_versionIndex.Root, Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
                        await RestoreVersionIndexAsync(root);
                    if (_lifetime.IsCancellationRequested) return;
                    if (Stale() || _versionIndex is not { } index) continue;
                    var preferred = _restoreId;
                    IProgress<PreviewInstance>? preview = preferred.Length == 0 ? null : new Progress<PreviewInstance>(item =>
                    {
                        if (_lifetime.IsCancellationRequested || Stale() || !IsLoading || _restoreId != item.Id
                            || _incomplete.Contains(InstanceStore.Key(root, item.Id))) return;
                        _cachedSelection = item;
                        Changed(nameof(DisplayInstance));
                    });
                    var found = await Task.Run(() => index.ScanAsync(_lifetime.Token, preferred, preview), _lifetime.Token);
                    if (_lifetime.IsCancellationRequested) return;
                    if (Stale()) continue;
                    ApplyScannedInstances(root, found);
                    ShowCachedInstances(null);
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    if (revision == _refreshRevision && string.Equals(root, SelectedRoot, StringComparison.OrdinalIgnoreCase))
                    { InstanceError = RuntimeSupport.Error(error); Log("读取游戏：" + InstanceError); }
                }
            }
        }
        finally { ShowCachedInstances(null); IsLoading = false; SignalInstances(); }
    }

    private void ApplyScannedInstances(string root, IReadOnlyList<PreviewInstance> found)
    {
        var wanted = CurrentInstance?.Id ?? _restoreId;
        var previous = Instances.ToDictionary(item => item.DirectoryPath, StringComparer.OrdinalIgnoreCase);
        var items = new List<PreviewInstance>(found.Count);
        foreach (var item in found)
        {
            if (_incomplete.Contains(InstanceStore.Key(root, item.Id))) continue;
            // 与之前相同的实例保留对象引用，避免丢失已打开的设置页和编辑状态。
            if (previous.TryGetValue(item.DirectoryPath, out var existing) && existing.Id == item.Id
                && string.Equals(existing.Root, item.Root, StringComparison.OrdinalIgnoreCase)
                && existing.VersionType == item.VersionType && existing.Version == item.Version
                && existing.Loader == item.Loader && existing.LoaderVersion == item.LoaderVersion)
            {
                if (!ReferenceEquals(existing, item))
                {
                    existing.Name = item.Name; existing.Description = item.Description; existing.Category = item.Category;
                    existing.RequiredJava = item.RequiredJava; existing.MetadataIssue = item.MetadataIssue;
                    existing.PrefersLegacyJava8 = item.PrefersLegacyJava8;
                    existing.IsFavorite = item.IsFavorite; existing.Options = item.Options;
                    existing.IconImage = item.IconImage; existing.FallbackIconImage = item.FallbackIconImage;
                }
                existing.IsolationMode = SavedSettings.VersionIsolation;
                existing.RefreshOptiFineState();
                items.Add(existing);
            }
            else
            {
                item.IsolationMode = SavedSettings.VersionIsolation;
                items.Add(item);
            }
        }
        _instances.Replace(items);
        CurrentInstance = items.FirstOrDefault(i => i.Id == wanted) ?? items.FirstOrDefault();
        _restoreId = "";
    }

    public async Task<string> InitializeRuntimeAsync(string requestedId = "", string requestedRoot = "")
    {
        IsLoading = true;
        SignalInstances();
        try
        {
            var java = Task.Run(LoadJavaScanCache, _lifetime.Token);
            string startupRoot;
            if (requestedId.Length > 0) _restoreId = requestedId;
            if (requestedId.Length > 0 && requestedRoot.Length > 0)
            {
                // 快捷方式直接核对目标目录，避免先扫上次的目录再切换、重复建立监听。
                var original = SelectedRoot;
                startupRoot = await Task.Run(() => InstanceStore.NormalizeRoot(requestedRoot), _lifetime.Token);
                _lifetime.Token.ThrowIfCancellationRequested();
                if (SelectedRoot == original)
                {
                    _selectedRoot = startupRoot;
                    Changed(nameof(SelectedRoot));
                    await Task.Run(() => EnsureResourceLinksAsync(startupRoot), _lifetime.Token);
                }
            }
            else
            {
                await ResolveStartupDirectoriesAsync();
                startupRoot = SelectedRoot;
            }
            _lifetime.Token.ThrowIfCancellationRequested();
            StartInstanceWatcher();
            await Task.WhenAll(RefreshInstancesAsync(), java);
            return startupRoot;
        }
        finally
        {
            if (IsLoading && _instanceRefreshTask is not { IsCompleted: false })
            {
                ShowCachedInstances(null);
                IsLoading = false;
                SignalInstances();
            }
        }
    }

    /// <summary>恢复上次扫描到的 Java，重启后自动选择仍能使用全盘扫描结果。</summary>
    private void LoadJavaScanCache()
    {
        if (_configuration.ReadNode("global", "javaScanCache") is not JsonArray values) return;
        List<FMCore.Java.JavaInfo> javas = [];
        foreach (JsonNode? item in values)
        {
            if (item is not JsonObject) continue;
            string path = LauncherConfiguration.Text(item["path"]);
            int major = (int)LauncherConfiguration.Number(item["major"], 0);
            if (path.Length == 0 || major <= 0) continue;
            javas.Add(new(path, LauncherConfiguration.Text(item?["version"]), major, LauncherConfiguration.Text(item?["architecture"])));
        }
        JavaScanner.LoadCached(javas);
    }

    /// <summary>保存扫描结果供下次启动复用；只写路径和版本摘要，不写命令或其他敏感信息。</summary>
    public async Task SaveJavaScanCacheAsync(IReadOnlyList<FMCore.Java.JavaInfo> javas)
    {
        try
        {
            // 磁盘探测不阻塞界面，较早的检测结果不能覆盖用户刚安装的 Java。
            var values = await Task.Run(() =>
            {
                JsonArray snapshot = [];
                foreach (var java in javas.DistinctBy(java => java.Executable, StringComparer.OrdinalIgnoreCase)
                             .Where(java => File.Exists(java.Executable)).Take(256))
                    snapshot.Add(new JsonObject
                    {
                        ["path"] = java.Executable,
                        ["version"] = java.Version,
                        ["major"] = java.MajorVersion,
                        ["architecture"] = java.Architecture
                    });
                return snapshot;
            });
            if (!ReferenceEquals(javas, JavaScanner.Cached) || _lifetime.IsCancellationRequested
                || JsonNode.DeepEquals(values, _configuration.ReadNode("global", "javaScanCache"))) return;
            _configuration.ChangeLauncher(root => LauncherConfiguration.Object(root, "global")["javaScanCache"] = values);
            if (!await _configuration.FlushAsync()) Log("Java 扫描结果未能保存。");
        }
        catch (Exception error) { Log("保存 Java 扫描结果失败：" + RuntimeSupport.Error(error)); }
    }

    private void StartInstanceWatcher()
    {
        _instanceWatcher?.Dispose();
        _instanceWatcher = null;
        if (_selectedRoot.Length == 0 || !Directory.Exists(_selectedRoot)) return;
        try
        {
            _instanceWatcher = new InstanceDirectoryWatcher(_selectedRoot, () =>
            {
                Application.Current?.Dispatcher.BeginInvoke(async () =>
                {
                    if (_lifetime.IsCancellationRequested) return;
                    await RefreshInstancesAsync();
                });
            });
        }
        catch (Exception error)
        {
            Log("监听游戏目录失败：" + RuntimeSupport.Error(error));
        }
    }

    /// <summary>把实际下载与文件检查进度调度至 UI；进度百分比不改变任务终态。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PreviewTask,long> _progressTimes = new();
    public void Report(PreviewTask task, string stage, DownloadBatchProgress? batch = null, DownloadProgress? file = null,
        (int Completed, int Total)? files = null)
    {
        stage = RuntimeSupport.UseCommonSizeUnits(stage);
        // 诊断阶段不受进度节流和 UI 调度延迟影响；批量下载不能把最近进度文件认作失败文件。
        var stageChanged = !_taskStages.TryGetValue(task, out var lastStage) || lastStage != stage;
        _taskStages[task] = stage;
        if (file != null) task.RecordFileProgress(file);
        var now=Environment.TickCount64;
        var batchComplete = batch is { ActiveFiles: 0 } && batch.CompletedFiles == batch.TotalFiles;
        if (!(stageChanged && batch == null && file == null) && !batchComplete
            && _progressTimes.TryGetValue(task, out var last) && now - last < 100) return;
        _progressTimes[task]=now;
        PostUi(() =>
        {
            if (!task.IsActive || task.ResourcePaused || task.PauseRequested || !_taskStages.TryGetValue(task, out var currentStage) || currentStage != stage) return;
            int? active = batch is { PeakActiveFiles: > 0 } ? batch.ActiveFiles
                : file == null ? null
                : file.AlreadyPresent || file.TotalBytes > 0 && file.DownloadedBytes >= file.TotalBytes ? 0 : 1;
            task.UpdateProgress(stage,
                batch?.ProcessedBytes ?? file?.DownloadedBytes ?? 0,
                batch?.TotalBytes ?? file?.TotalBytes ?? 0,
                batch?.BytesPerSecond ?? file?.BytesPerSecond ?? 0,
                files?.Completed ?? batch?.CompletedFiles ?? (file is { AlreadyPresent: true } ? 1 : 0),
                files?.Total ?? batch?.TotalFiles ?? (file != null ? 1 : 0),
                active, batch?.PeakActiveFiles ?? active ?? 0, batch?.RemainingTime ?? file?.RemainingTime);
        });
    }
    public PreviewTask Enqueue(PreviewTaskKind kind, string name, string version, string root, string instanceId, Func<PreviewTask, CancellationToken, Task> run)
        => EnqueueCore(kind, name, version, root, instanceId, run, null);

    private PreviewTask EnqueueCore(PreviewTaskKind kind, string name, string version, string root, string instanceId,
        Func<PreviewTask, CancellationToken, Task> run, PendingInstallation? installation)
    {
        if (_cleaningStorage && installation != null) throw new InvalidOperationException("正在清理整合包缓存，请稍后重试。");
        if (IsInstallingLauncherUpdate) throw new InvalidOperationException("正在安装启动器更新，请稍后重试。");
        if (IsRemovingInstance) throw new InvalidOperationException("正在删除游戏，请稍后重试。");
        if (IsApplyingIsolation) throw new InvalidOperationException("正在应用版本隔离设置，请稍后重试。");
        var item = new PreviewTask(kind, name, version) { Root = root, InstanceId = instanceId, Installation = installation };
        _retryOperations[item] = run; Tasks.Insert(0, item); _active = item;
        if (kind is PreviewTaskKind.Install or PreviewTaskKind.Resource or PreviewTaskKind.Import)
            NotifyTaskState(item, $"「{name}」已加入下载列表。");
        _executions[item] = ExecuteAsync(item, run); SignalTasks(); return item;
    }
    /// <summary>等待共享任务的执行和清理结束；调用方读取任务终态，不把进度事件当作完成。</summary>
    public Task WaitForTaskAsync(PreviewTask task) => _executions.TryGetValue(task,out var execution) ? execution : Task.CompletedTask;
    private async Task ExecuteAsync(PreviewTask task, Func<PreviewTask, CancellationToken, Task> run, JavaNotFoundException? configureJava = null)
    {
        if (_operations.ContainsKey(task)) return;
        using var cancellation = task.Kind == PreviewTaskKind.Launch ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _operations[task] = cancellation;
        var previousFailure = task.Failure;
        var previousStage = task.Stage;
        task.ResetDownloadDetails();
        if (previousFailure is { Reason.Length: > 0 }) task.RecordDownloadNote("上次未能完成：" + previousFailure.Reason);
        task.State = "进行中"; task.Error = ""; task.Failure = null; task.Stage = "正在准备"; _taskStages[task] = task.Stage; task.Bytes = task.Total = 0;task.CompletedFiles=task.TotalFiles=0; task.Refresh(); SignalTasks();
        var retryAfterJavaGuide = false;
        using var recovery = task.ShowDownloadDetails ? new DownloadRecovery.Observation(update => PostUi(() =>
        {
            if (_operations.TryGetValue(task, out var current) && current == cancellation && !current.IsCancellationRequested)
                task.UpdateRecovery(update);
        })) : null;
        try
        {
            if (configureJava != null)
            {
                Report(task, "配置 Java");
                if (!await GuideJavaAsync(configureJava, task, cancellation.Token, retrying: true))
                {
                    if (task.Failure == null && previousFailure != null)
                    {
                        task.State = "失败";
                        task.Stage = previousStage;
                        task.Error = previousFailure.Summary;
                        task.Failure = previousFailure;
                    }
                    return;
                }
                cancellation.Token.ThrowIfCancellationRequested();
            }
            if (task.Installation != null)
            {
                Report(task, "保存安装记录");
                await SaveInstallationQueueAsync();
                cancellation.Token.ThrowIfCancellationRequested();
            }
            await run(task, cancellation.Token);
            // 如果暂停恰好赶上最后一次提交，正常返回的任务已经完成。
            if (!task.PauseRequested) cancellation.Token.ThrowIfCancellationRequested();
            task.State = "已完成";
            if (!task.IsRunningGame) task.Stage = "已完成";
            var completed = task.Kind switch
            {
                PreviewTaskKind.Launch when task.IsRunningGame => $"「{task.Name}」已正常退出。",
                PreviewTaskKind.Install => $"已安装「{task.Name}」。",
                PreviewTaskKind.Resource when task.Name == SkinLoaderTask => "已安装 CustomSkinLoader。",
                PreviewTaskKind.Resource => $"「{task.Name}」下载完成。",
                PreviewTaskKind.Import => $"已导入整合包「{task.InstanceId}」。",
                PreviewTaskKind.Repair => $"{task.Name}完成。",
                PreviewTaskKind.Export => $"已导出整合包「{task.Name}」。",
                _ => null
            };
            if (completed != null) NotifyTaskState(task, completed, final: true);
        }
        catch (OperationCanceledException error) when (cancellation.IsCancellationRequested || error is UserCanceledOperationException)
        {
            task.State = task.PauseRequested ? "已暂停" : "已取消";
            task.Stage = task.PauseRequested
                ? "继续时会重新检查文件，未完成的文件需要重新下载。"
                : "已取消";
            if (task.PauseRequested && task.Installation != null) UpdateInstallationQueue();
            if (!task.IsRunningGame) NotifyTaskState(task, $"{task.State}「{task.Name}」。");
            else NotifyTaskState(task, $"已结束「{task.Name}」的启动任务。");
        }
        catch (JavaNotFoundException error)
        {
            await SetTaskFailureAsync(task, error, notify: configureJava != null);
            if (configureJava == null) retryAfterJavaGuide = await GuideJavaAsync(error, task, cancellation.Token);
            task.Refresh();
        }
        catch (Exception error)
        {
            await SetTaskFailureAsync(task, error);
        }
        finally
        {
            if (recovery != null) task.UpdateRecovery(recovery);
            task.FinishDownload();
            _operations.Remove(task);
            _progressTimes.TryRemove(task, out _);
            _taskStages.TryRemove(task, out _);
            task.IsRunningGame = false;
            task.Refresh(); Log(task.Name + "：" + task.State); SignalTasks();
            if (task.Kind is PreviewTaskKind.Resource or PreviewTaskKind.Repair or PreviewTaskKind.Import or PreviewTaskKind.Install)
                NotifyInstanceContentChanged(task.Root, task.InstanceId);
            if (retryAfterJavaGuide && task.Kind == PreviewTaskKind.Launch)
                PostUi(() => _ = BeginLaunchAsync());
        }
    }
    public bool HasPendingWrites=>IsRemovingInstance || _operations.Any(pair=>!pair.Key.IsRunningGame);
    /// <summary>退出时等待下载和安装取消清理、回收站操作完成；已运行的 Java 进程继续运行。</summary>
    public async Task StopPendingWritesAsync()
    {
        var removal = _instanceRemoval;
        var pending=_operations.Where(pair=>!pair.Key.IsRunningGame).ToArray();
        foreach(var pair in pending){pair.Value.Cancel();pair.Key.Stage=pair.Key.Installation != null ? "正在停止安装" : "正在取消";pair.Key.Refresh();}
        await Task.WhenAll(pending.Where(pair=>_executions.ContainsKey(pair.Key)).Select(pair=>_executions[pair.Key]));
        // 回收站操作开始后不强制中断；退出前等待它完成，失败由删除入口反馈。
        if (removal != null)
            try { await removal; }
            catch (Exception error) { Log("等待删除游戏结束：" + RuntimeSupport.Error(error)); }
    }
    private void MoveQueuedTask(PreviewTask? task, int delta)
    {
        if (task is { QueuePosition: > 0 } && _rootWriters.TryGetValue(task.Root, out var writer))
        {
            var before = task.QueuePosition;
            writer.Move(task, delta);
            if (task.QueuePosition != before)
                NotifyTaskState(task, $"「{task.Name}」已移至队列第 {task.QueuePosition} 位。");
        }
    }

    // 核心没有挂起流的接口。仅在可重放的下载和排队期间停止，等原任务清理完才允许继续。
    private void Pause(PreviewTask? task)
    {
        if (task is not { CanPause: true } || !_operations.TryGetValue(task, out var cancellation)
            || cancellation.IsCancellationRequested) return;
        var resuming = task.ResourcePaused;
        if (task.ToggleResourcePause())
        {
            NotifyTaskState(task, resuming ? $"正在继续下载「{task.Name}」。" : $"已暂停「{task.Name}」。");
            return;
        }
        task.PauseRequested = true;
        task.Refresh();
        cancellation.Cancel();
    }

    private void Cancel(PreviewTask? task)
    {
        if (task == null || !_operations.TryGetValue(task, out var cancellation)) return;
        if (task.IsRunningGame && !Presentation.Dialogs.MessageDialog.Confirm("关闭游戏",
            $"将强制关闭“{task.Name}”，未保存的进度可能丢失。", "关闭游戏", "继续游戏")) return;
        // 模态确认期间游戏可能自行退出；重新取得仍存活的操作，避免取消已释放的会话。
        if (!task.IsActive || !_operations.TryGetValue(task, out cancellation) || cancellation.IsCancellationRequested) return;
        cancellation.Cancel(); task.Stage = task.IsRunningGame ? "正在关闭游戏" : "正在取消"; task.Refresh();
    }
    private bool CanRetry(PreviewTask task)
    {
        if (!task.CanRetry || !_retryOperations.ContainsKey(task) || _operations.ContainsKey(task)
            || IsInstallingLauncherUpdate || IsRemovingInstance || IsApplyingIsolation
            || (_cleaningStorage && task.Installation != null)) return false;
        return task.InstanceId.Length == 0 || !Tasks.Any(other => other != task && other.IsActive
            && string.Equals(InstanceStore.Key(other.Root, other.InstanceId), InstanceStore.Key(task.Root, task.InstanceId), StringComparison.OrdinalIgnoreCase));
    }

    private void Retry(PreviewTask? task, JavaNotFoundException? configureJava = null)
    {
        if (task == null || !CanRetry(task)) return;
        var run = _retryOperations[task];
        if(task.Kind==PreviewTaskKind.Launch)
        {
            if(!CanLaunch||CurrentInstance==null||CurrentAccount==null)
            {NotifyTask("请先选择可用账号与游戏版本后重试。",true);return;}
            if(!string.Equals(InstanceStore.Key(task.Root,task.InstanceId),InstanceStore.Key(CurrentInstance.Root,CurrentInstance.Id),StringComparison.OrdinalIgnoreCase))
            {NotifyTask("请先选择这个任务对应的游戏版本后重试。",true);return;}
            var instance=CurrentInstance;var account=CurrentAccount;
            run=(item,token)=>RunLaunchAsync(instance,account,item,token);
            _retryOperations[task]=run;_launch=task;
        }
        var wasPaused = task.State == "已暂停";
        _executions[task] = ExecuteAsync(task, run, configureJava);
        if (task.IsActive && configureJava == null)
            NotifyTaskState(task, wasPaused ? $"正在继续「{task.Name}」。" : $"正在重试「{task.Name}」。");
    }
    private async Task SetIncompleteAsync(string root, string id, bool incomplete, PreviewTask? completedTask = null)
    {
        var key = InstanceStore.Key(root, id);
        if (incomplete) _incomplete.Add(key); else _incomplete.Remove(key);
        if (completedTask == null) { await SaveInstallationQueueAsync(); return; }
        var installation = completedTask.Installation;
        completedTask.Installation = null;
        try
        {
            await SaveInstallationQueueAsync();
        }
        catch
        {
            completedTask.Installation = installation;
            _incomplete.Add(key);
            UpdateInstallationQueue();
            throw;
        }
    }
    /// <summary>同根目录安装串行，其他目录可以同时安装；只在核心安装成功并保存来源后刷新对应目录。</summary>
    public PreviewTask InstallGame(string name, string game, string loader, string loaderVersion, string optifine)
    {
        var root = SelectedRoot;
        if (IsInstallationTargetReserved(root, name)) throw new InvalidOperationException("这个版本已有安装任务，请在任务记录中继续。");
        var plan = new PendingInstallation
        {
            Origin = InstallationOrigin.Game, Name = name, Root = root, TargetId = name,
            Game = game, Loader = loader, LoaderVersion = loaderVersion, OptiFine = optifine,
            Isolation = SavedSettings.VersionIsolation
        };
        ValidateInstallationTarget(plan);
        return EnqueueInstallation(plan);
    }

    private async Task RunGameInstallationAsync(PendingInstallation plan, PreviewTask task, CancellationToken token)
    {
        var (root, name, game, loader, loaderVersion, optifine) =
            (plan.Root, plan.TargetId, plan.Game, plan.Loader, plan.LoaderVersion, plan.OptiFine);
        task.DownloadSourceSetting = FileSource.Name;
        if (!_rootWriters.TryGetValue(root, out var writer)) _rootWriters[root] = writer = new();
        Report(task, "等待游戏目录可用");
        await writer.WaitAsync(task, token);
        var baseExisted = File.Exists(Path.Combine(root, "versions", game, game + ".json"));
        try
        {
            ValidateInstallationTarget(plan);
            await SetIncompleteAsync(root, name, true);
            await InstallComponentsAsync(root, name, game, loader, loaderVersion, optifine, task, token);
            await RemoveAutoInstalledBaseAsync(root, game, name, baseExisted);
            if (!baseExisted && !string.Equals(name, game, StringComparison.OrdinalIgnoreCase)) MarkDependencyVersion(root, game);
            token.ThrowIfCancellationRequested();
            var instance = new PreviewInstance(name, name, game, loader) { Root = root, IsolationMode = SavedSettings.VersionIsolation };
            var options = InstanceStore.Read(instance); options.Name = name; options.Source = "Minecraft";
            await InstanceStore.SaveAsync(instance, options);
            token.ThrowIfCancellationRequested();
            await SetIncompleteAsync(root, name, false, task);
            if (string.Equals(root, SelectedRoot, StringComparison.OrdinalIgnoreCase)) await RefreshInstancesAsync();
        }
        finally
        {
            if (!baseExisted && !string.Equals(name, game, StringComparison.OrdinalIgnoreCase)) MarkDependencyVersion(root, game);
            writer.Release();
        }
    }
    /// <summary>加载器安装器自动补装的原版父版本只作为依赖保留，不在游戏列表中显示。</summary>
    private static void MarkDependencyVersion(string root, string id)
    {
        try
        {
            var directory = Path.Combine(root, "versions", id);
            if (!File.Exists(Path.Combine(directory, id + ".json"))) return;
            Directory.CreateDirectory(directory);
            var marker = Path.Combine(directory, InstanceStore.DependencyMarker);
            if (!File.Exists(marker)) File.WriteAllText(marker, "");
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("标记原版依赖失败：{0}", error.GetType().Name);
        }
    }
    /// <summary>确认没有其他版本继承后，删除本次自动补装的原版父版本；失败时保留并标记为依赖。</summary>
    private static async Task RemoveAutoInstalledBaseAsync(string root, string game, string name, bool baseExisted)
    {
        if (string.Equals(name, game, StringComparison.OrdinalIgnoreCase)) return;
        var versionsRoot = Path.GetFullPath(Path.Combine(root, "versions"));
        var directory = Path.GetFullPath(Path.Combine(versionsRoot, game));
        if (!Directory.Exists(directory)) return;
        if (!string.Equals(Path.GetDirectoryName(directory), versionsRoot, StringComparison.OrdinalIgnoreCase)) return;
        if (File.Exists(Path.Combine(directory, InstanceStore.FileName))) return;
        // 旧版本留下的标记也可以清理；没有标记且非本次安装创建的原版目录不碰。
        if (baseExisted && !File.Exists(Path.Combine(directory, InstanceStore.DependencyMarker))) return;
        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
            // 版本目录里出现用户数据时不删除，退化为隐藏，避免把玩过的原版目录清掉。
            foreach (var folder in new[] { "mods", "saves", "config", "resourcepacks", "shaderpacks", "logs", "crash-reports" })
                if (Directory.Exists(Path.Combine(directory, folder))) return;
            if (File.Exists(Path.Combine(directory, "options.txt"))) return;
            var reader = new FMCore.Versions.MinecraftVersionReader();
            var versions = await reader.GetVersionsAsync(root, CancellationToken.None);
            foreach (var version in versions)
            {
                if (string.Equals(version.Id, game, StringComparison.Ordinal)) continue;
                var chain = reader.GetInheritanceChain(version, versions);
                if (chain.Any(item => string.Equals(item.Id, game, StringComparison.Ordinal))) return;
            }
            Directory.Delete(directory, true);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("清理自动补装的原版失败：{0}", error.GetType().Name);
            MarkDependencyVersion(root, game);
        }
    }
    private Task InstallVanillaAsync(string game, string root, int threads, DownloadSource source, PreviewTask task, CancellationToken token) =>
        DownloadRecovery.BatchAsync(threads, count =>
            new MinecraftInstaller(game, root, count) { Source = source }
                .InstallAsync(p => Report(task, p.Message, p.Download), token), token, message => Report(task, message));

    // 只在核心明确处于下载阶段时重试。处理器执行、补丁应用、写入实例等阶段不能重放。
    private Task InstallJavaLoaderAsync(string loader, string game, string version, string root, string java, string name,
        int threads, DownloadSource source, PreviewTask task, CancellationToken token)
    {
        var downloading = false;
        return DownloadRecovery.BatchAsync(threads, async count =>
        {
            switch (loader)
            {
                case "Forge":
                    await new ForgeInstaller(game, version, root, java, name, count) { Source = source, RemoveCreatedBaseVersion = true }
                        .InstallAsync(p =>
                        {
                            downloading = p.Stage is ForgeInstallStage.DownloadingInstaller or ForgeInstallStage.PreparingBaseGame
                                or ForgeInstallStage.DownloadingLibraries;
                            Report(task, p.Message, p.Download, p.InstallerDownload);
                        }, token);
                    break;
                case "NeoForge":
                    await new NeoForgeInstaller(game, version, root, java, name, count) { Source = source, RemoveCreatedBaseVersion = true }
                        .InstallAsync(p =>
                        {
                            downloading = p.Stage is NeoForgeInstallStage.DownloadingInstaller or NeoForgeInstallStage.PreparingBaseGame
                                or NeoForgeInstallStage.DownloadingLibraries;
                            Report(task, p.Message, p.Download, p.InstallerDownload);
                        }, token);
                    break;
                case "OptiFine":
                    await new OptiFineOnlineInstaller(game, version, root, java, name, count) { RemoveCreatedBaseVersion = true }
                        .InstallAsync(p =>
                        {
                            downloading = p.Stage is OptiFineInstallStage.ReadingVersions or OptiFineInstallStage.DownloadingInstaller
                                or OptiFineInstallStage.PreparingBaseGame;
                            Report(task, p.Message, p.Download, p.InstallerDownload);
                        }, token);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(loader));
            }
            return true;
        }, token, message => Report(task, message), () => downloading);
    }

    private async Task InstallComponentsAsync(string root, string name, string game, string loader, string loaderVersion, string optifine, PreviewTask task, CancellationToken token, InstanceOptions? installationSettings = null, IReadOnlyList<string>? bundledJava = null, bool packIncludesFabricApi = false)
    {
                Report(task, "读取游戏安装设置");
                var source = FileSource; var threads = DownloadConcurrency;
                var javaSettings = installationSettings ?? InstanceStore.Read(new PreviewInstance(name, name, game, loader) { Root = root });
                OptiFineInstallVersion? optiFineMod=null;
                if(loader=="Forge"&&optifine.Length>0)
                {
                    Report(task, "检查 Forge 与 OptiFine 兼容性");
                    var versions=await DownloadRecovery.ReadAsync(() => OptiFineOnlineInstaller.GetVersionsAsync(game,token), token);
                    optiFineMod=versions.SingleOrDefault(v=>v.Edition==optifine)??throw new InvalidOperationException("未找到所选 OptiFine 版本。");
                    await OptiFineForgeIntegration.CheckCombinationAsync(optiFineMod,loaderVersion,token);
                }
                string? java = null;
                var deferredLoader = false;
                if (loader is "Forge" or "NeoForge" || optifine.Length > 0)
                {
                    Report(task, "安装 Minecraft 基础文件");
                    await InstallVanillaAsync(game, root, threads, source, task, token);
                    var baseInstance=new PreviewInstance(game,game,game,"原版"){Root=root,IsolationMode=SavedSettings.VersionIsolation};
                    Report(task, "检测安装所需的 Java");
                    try { java = await ResolveInstallerJavaAsync(baseInstance, javaSettings, bundledJava, task, token); }
                    catch (JavaNotFoundException error)
                    {
                        deferredLoader = true;
                        Log(error.Message + "先导入文件，启动时再安装" + loader + "。");
                        NotifyTask("未检测到 Java，已先导入游戏文件；启动时会提示安装 " + loader + "。", true);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        deferredLoader = true;
                        Log("已取消 Java 下载，先导入文件，启动时再安装" + loader + "。");
                        NotifyTask("已取消 Java 下载，游戏文件会先导入；启动时可再安装 " + loader + "。", true);
                    }
                }
                Report(task, "安装 " + loader);
                if (loader == "Fabric")
                {
                    var downloading = false;
                    await DownloadRecovery.BatchAsync(threads, count =>
                        new FabricInstaller(game, loaderVersion, root, name, count) { Source = source, RemoveCreatedBaseVersion = true }
                            .InstallAsync(p =>
                            {
                                downloading = p.Stage is FabricInstallStage.ReadingMetadata or FabricInstallStage.InstallingBaseGame;
                                Report(task, p.Message, p.Download);
                            }, token), token, message => Report(task, message), () => downloading);
                    // 整合包自带 Fabric API 时使用作者指定的版本，避免额外查询和重复安装。
                    if (!packIncludesFabricApi)
                    {
                        try { await InstallFabricApiAsync(root, name, game, task, token); }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            Log("Fabric API 自动安装失败：" + RuntimeSupport.Error(error));
                            Report(task, "Fabric API 自动安装失败，可稍后从下载页安装");
                        }
                    }
                }
                else if (loader == "Forge")
                {
                    if (java != null)
                    {
                        await InstallJavaLoaderAsync("Forge", game, loaderVersion, root, java, name, threads, source, task, token);
                        if(optiFineMod!=null)
                        {
                            token.ThrowIfCancellationRequested();
                            var instance=new PreviewInstance(name,name,game,"Forge"){Root=root,IsolationMode=SavedSettings.VersionIsolation};
                            ModpackArchive.EnsureInstanceWritePath(instance);
                            var component=await OptiFineForgeIntegration.InstallAsync(optiFineMod,loaderVersion,instance.GameDirectory,p=>Report(task,"下载 OptiFine（BMCLAPI）",file:p),token);
                            var options=InstanceStore.Read(instance);options.OptiFineMod=component;
                            await InstanceStore.SaveAsync(instance,options);
                            Log("Forge 与 OptiFine 接入完成："+game+" / "+loaderVersion+" / "+component.Edition);
                        }
                    }
                }
                else if (loader == "NeoForge")
                {
                    if (java != null)
                        await InstallJavaLoaderAsync("NeoForge", game, loaderVersion, root, java, name, threads, source, task, token);
                }
                else if (optifine.Length > 0)
                {
                    if (java != null)
                        await InstallJavaLoaderAsync("OptiFine", game, optifine, root, java, name, threads, source, task, token);
                }
                else
                {
                    await InstallVanillaAsync(game, root, threads, source, task, token);
                    if (name != game)
                    {
                        var directory = Path.Combine(root, "versions", name); Directory.CreateDirectory(directory);
                        // 创建安装声明后交给核心展开为独立版本，不在启动器内合并版本配置。
                        var version=await new FMCore.Versions.MinecraftVersionReader().GetVersionAsync(game,root,token);
                        var temporary=Path.Combine(directory,".fmlauncher-"+Guid.NewGuid().ToString("N")+".tmp");
                        try
                        {
                            await File.WriteAllTextAsync(temporary,new JsonObject{["id"]=name,["inheritsFrom"]=game,["type"]=version.VersionType??"release"}.ToJsonString(),token);
                            token.ThrowIfCancellationRequested();
                            var profile=Path.Combine(directory,name+".json");
                            if(File.Exists(profile))
                            {
                                var existing=System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(profile,token));
                                var recorded=InstanceStore.Read(new PreviewInstance(name,name,game,"原版"){Root=root});
                                if(existing?["id"]?.GetValue<string>()!=name ||
                                    (existing?["inheritsFrom"]?.GetValue<string>()!=game &&
                                     !(existing?["inheritsFrom"]==null && recorded.GameVersion==game)))
                                    throw new IOException("已有版本声明与本次安装不同，未覆盖。");
                            }
                            else File.Move(temporary,profile,false);
                        }
                        finally{if(File.Exists(temporary))File.Delete(temporary);}
                    }
                }
                var installed=new PreviewInstance(name,name,game,loader){Root=root,IsolationMode=SavedSettings.VersionIsolation};
                if (deferredLoader)
                {
                    await CreatePendingVersionShellAsync(root, name, game, token);
                    Report(task, "已导入文件，启动时安装 " + loader);
                }
                // 原版与 Fabric 安装不需要 Java；Java 解析留到真正启动时。Forge/NeoForge 安装器本身仍需 Java。
                await InstanceStore.UpdateAsync(installed,options=>
                {
                    options.GameVersion=game;
                    if (deferredLoader)
                    {
                        options.PendingLoader=loader;
                        options.PendingLoaderVersion=loaderVersion;
                        options.PendingOptiFine=optifine;
                    }
                });
                if(loader is "" or "原版" && optifine.Length==0 && name!=game)
                {
                    Report(task,"生成独立游戏版本");
                    await new FMCore.Versions.MinecraftVersionConverter(name,root).MakeIndependentAsync(token);
                }
                // 核心安装器默认使用独立工作目录；共享模式还需将旧版资源映射到实际启动目录。
                if(!installed.UsesGameIsolation)await CheckAndCompleteFilesAsync(installed,task,token);
    }
    /// <summary>启动阶段用已确认的 Java 补装导入时延后的加载器，成功后清除待安装标记。</summary>
    private async Task InstallPendingLoaderAsync(PreviewInstance instance, InstanceOptions options, string javaPath, PreviewTask task, CancellationToken token)
    {
        string game = options.GameVersion.Length > 0 ? options.GameVersion : instance.Version;
        string loader = options.PendingLoader;
        Report(task, "安装 " + loader);
        if (loader == "Forge")
        {
            await InstallJavaLoaderAsync("Forge", game, options.PendingLoaderVersion, instance.Root, javaPath, instance.Id,
                DownloadConcurrency, FileSource, task, token);
            if (options.PendingOptiFine.Length > 0)
            {
                var optiFineVersions = await DownloadRecovery.ReadAsync(() => OptiFineOnlineInstaller.GetVersionsAsync(game, token), token);
                var optiFine = optiFineVersions.SingleOrDefault(v => v.Edition == options.PendingOptiFine)
                    ?? throw new InvalidOperationException("未找到所选 OptiFine 版本。");
                await OptiFineForgeIntegration.CheckCombinationAsync(optiFine, options.PendingLoaderVersion, token);
                var component = await OptiFineForgeIntegration.InstallAsync(optiFine, options.PendingLoaderVersion, instance.GameDirectory,
                    p => Report(task, "下载 OptiFine（BMCLAPI）", file: p), token);
                options = await InstanceStore.UpdateAsync(instance, value => value.OptiFineMod = component);
                instance.Options = options;
            }
        }
        else if (loader == "NeoForge")
            await InstallJavaLoaderAsync("NeoForge", game, options.PendingLoaderVersion, instance.Root, javaPath, instance.Id,
                DownloadConcurrency, FileSource, task, token);
        else if (options.PendingOptiFine.Length > 0)
            await InstallJavaLoaderAsync("OptiFine", game, options.PendingOptiFine, instance.Root, javaPath, instance.Id,
                DownloadConcurrency, FileSource, task, token);

        options = await InstanceStore.UpdateAsync(instance, value =>
        {
            value.PendingLoader = "";
            value.PendingLoaderVersion = "";
            value.PendingOptiFine = "";
        });
        instance.Options = options;
        var versions = await new MinecraftVersionReader().GetVersionsAsync(instance.Root, token);
        var version = versions.SingleOrDefault(item => item.Id == instance.Id);
        if (version != null)
        {
            var updated = await InstanceStore.ReadVersionAsync(version, versions, instance.Root, token);
            instance.Version = updated.Version;
            instance.Loader = updated.Loader;
            instance.LoaderVersion = updated.LoaderVersion;
            instance.RequiredJava = updated.RequiredJava;
            instance.PrefersLegacyJava8 = updated.PrefersLegacyJava8;
            instance.Options = updated.Options;
        }
    }

    /// <summary>缺少 Java 时先建立一个继承原版的占位版本，让导入的实例可见并在启动阶段补装加载器。</summary>
    private static async Task CreatePendingVersionShellAsync(string root, string name, string game, CancellationToken token)
    {
        if (string.Equals(name, game, StringComparison.OrdinalIgnoreCase)) return;
        var directory = ModpackArchive.SafePath(root, "versions/" + name);
        Directory.CreateDirectory(directory);
        var profile = Path.Combine(directory, name + ".json");
        if (File.Exists(profile)) return;
        var temporary = Path.Combine(directory, ".fmlauncher-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, new JsonObject { ["id"] = name, ["inheritsFrom"] = game, ["type"] = "release" }.ToJsonString(), token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, profile, false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    /// <summary>Fabric 安装完成后自动装 Fabric API；只取与当前游戏和 fabric 加载器匹配的最新版本。</summary>
    private async Task InstallFabricApiAsync(string root, string name, string game, PreviewTask task, CancellationToken token)
    {
        var instance = new PreviewInstance(name, name, game, "Fabric") { Root = root, IsolationMode = SavedSettings.VersionIsolation };
        ModpackArchive.EnsureInstanceWritePath(instance);
        var client = CommunitySource.NewClient();
        Report(task, "查询 Fabric API");
        var versions = await DownloadRecovery.ReadAsync(() => client.GetVersionsAsync("fabric-api", game, "fabric", token), token);
        var version = versions.FirstOrDefault(item => item.Files.Count > 0);
        var file = version?.PrimaryFile ?? version?.Files.FirstOrDefault();
        if (version is null || file is null)
        {
            Report(task, "当前游戏版本没有兼容的 Fabric API");
            return;
        }
        Report(task, "安装 Fabric API " + version.VersionNumber);
        var plan = await ResourceFileInstaller.PlanAsync(instance,
            [new ResourceInstallFile("mods/" + file.Filename, "P7dR8mSH", version.Id, "Fabric API", file)], token);
        await ResourceFileInstaller.ApplyAsync(instance, plan, client, _configuration.ConfigDirectory,
            (stage, progress) => Report(task, stage, progress), token, DownloadConcurrency, task.RecordDownloadHost);
    }
    private Task BeginLaunchAsync()
    {
        if (!CanLaunch || CurrentInstance is not { } instance || CurrentAccount is not { } account) return Task.CompletedTask;
        _launch = Enqueue(PreviewTaskKind.Launch, instance.Name, instance.Version, instance.Root, instance.Id,
            (task,token)=>RunLaunchAsync(instance,account,task,token));
        SignalTasks();return Task.CompletedTask;
    }
    private sealed record LaunchInputs(InstanceOptions Settings, IReadOnlyList<FMCore.Java.JavaInfo> Java,
        System.Runtime.InteropServices.Architecture Architecture, int? ModCount);

    // 登录与只读检查可以重叠。单独取消本次等待，不取消账号页和启动器共用的登录请求。
    private async Task<LaunchInputs> PrepareLaunchAsync(PreviewInstance instance, PreviewAccount account,
        PreviewSettings global, PreviewTask task, LaunchTiming timing, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var token = stop.Token;
        token.ThrowIfCancellationRequested();
        async Task CancelOnFailureAsync(Task operation)
        {
            try { await operation; }
            catch { stop.Cancel(); throw; }
        }

        async Task VerifyAccountAsync()
        {
            if ((account.IsMicrosoft && !account.CanReuseMicrosoftSession(DateTimeOffset.UtcNow))
                || (account.IsYggdrasil && account.IsRestoring && account.RuntimeAccount == null))
                await RestoreAccountAsync(account).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            RequireLaunchAccount(account);
        }

        var verification = CancelOnFailureAsync(VerifyAccountAsync());
        async Task WaitForAccountAsync()
        {
            if (!verification.IsCompleted)
            {
                timing.Enter("等待账号验证");
                Report(task, "等待账号验证");
            }
            await verification;
            token.ThrowIfCancellationRequested();
            RequireLaunchAccount(account);
        }

        var local = PrepareLocalLaunchAsync(instance, global, task, timing, WaitForAccountAsync, token);
        try { await Task.WhenAll(verification, CancelOnFailureAsync(local)); }
        catch when (verification.IsFaulted)
        {
            // 本地检查也在报告进度，避免把账号错误归到最后一个文件上。
            Report(task, "验证账号");
            throw;
        }
        cancellation.ThrowIfCancellationRequested();
        return await local;
    }

    private FMCore.Accounts.IMinecraftAccount RequireLaunchAccount(PreviewAccount account)
    {
        if (!ReferenceEquals(account, CurrentAccount) || !Accounts.Contains(account))
            throw new InvalidOperationException("所选账号已变更，请重新启动游戏。");
        if (!account.IsValid || account.RuntimeAccount == null)
            throw new InvalidOperationException("账号验证未通过，请检查网络或重新登录。");
        return account.RuntimeAccount;
    }

    private async Task<LaunchInputs> PrepareLocalLaunchAsync(PreviewInstance instance, PreviewSettings global,
        PreviewTask task, LaunchTiming timing, Func<Task> waitForAccount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Report(task, "读取启动设置");
        var settings = await Task.Run(() => InstanceStore.Read(instance), token);
        var requiredJava = instance.RequiredJava;
        var prefersLegacyJava8 = instance.PrefersLegacyJava8;
        timing.Enter("Java 与资源目录检测");
        Report(task, "检测 Java 与资源目录");
        var javaScan = ReadLaunchJavaAsync(instance, settings, global, token);
        var directories = Task.Run(() =>
        {
            var ready = Directory.Exists(Path.Combine(instance.Root, "assets")) &&
                        Directory.Exists(Path.Combine(instance.Root, "libraries"));
            var automatic = settings.GlobalMemory ? global.AutomaticMemory : settings.AutomaticMemory;
            int? mods = automatic && settings.PendingLoader.Length == 0 ? RuntimeSupport.ModCount(instance) : null;
            return (ready, mods);
        }, token);
        await Task.WhenAll(javaScan, directories);
        token.ThrowIfCancellationRequested();
        var (linksReady, modCount) = await directories;
        var javaCandidates = await ResolveJavaAsync(instance, settings, global, await javaScan, task, token,
            beforePrompt: waitForAccount);
        if (javaCandidates.Count == 0)
            throw new JavaNotFoundException(instance, instance.RequiredJava, instance.RequiredJava is { } missingJava
                ? $"未检测到 Java {missingJava} 或更高版本。"
                : "未检测到可用的 Java。");
        task.DiagnosticJava = "首选候选：" + DiagnosticBundle.DescribeJava(javaCandidates[0]);
        token.ThrowIfCancellationRequested();
        if (settings.PendingLoader.Length > 0)
        {
            await waitForAccount();
            timing.Enter("补装加载器");
            // Java 下载可能刚写入实例设置。仅在需要补装时重新读取，避免覆盖新设置。
            var pendingOptions = InstanceStore.Read(instance);
            if (pendingOptions.PendingLoader.Length > 0)
                await InstallPendingLoaderAsync(instance, pendingOptions, javaCandidates[0].Executable, task, token);
            settings = InstanceStore.Read(instance);
        }
        if (!linksReady)
        {
            await waitForAccount();
            timing.Enter("资源目录");
            Report(task, "准备共享资源目录");
            await EnsureResourceLinksAsync(instance.Root);
        }
        token.ThrowIfCancellationRequested();
        timing.Enter("文件检查");
        Report(task, "检查游戏文件与配置");
        var architecture = RuntimeSupport.GetJavaArchitecture(javaCandidates[0]);
        await EnsureFilesAsync(instance, task, token, architecture, () => timing.Enter("文件补全"), waitForAccount);
        await waitForAccount();
        // 补装加载器或恢复父版本后，Java 要求可能变化。架构变化时仍由启动准备阶段补查。
        if (requiredJava != instance.RequiredJava || prefersLegacyJava8 != instance.PrefersLegacyJava8)
        {
            timing.Enter("复查 Java");
            var candidates = await ReadLaunchJavaAsync(instance, settings, global, token);
            javaCandidates = await ResolveJavaAsync(instance, settings, global, candidates, task, token);
            task.DiagnosticJava = javaCandidates.Count > 0 ? "首选候选：" + DiagnosticBundle.DescribeJava(javaCandidates[0]) : null;
        }
        return new(settings, javaCandidates, architecture, modCount);
    }

    private async Task<IReadOnlyList<FMCore.Java.JavaInfo>> ReadLaunchJavaAsync(
        PreviewInstance instance, InstanceOptions settings, PreviewSettings global, CancellationToken token)
    {
        try
        {
            var previous = JavaScanner.Cached;
            var result = await Task.Run(() => RuntimeSupport.ReadLaunchJavaCandidatesAsync(instance, settings, global, token), token);
            // 快捷启动可能先于后台补扫找到新版本，异步保存供下次冷启动使用。
            var current = JavaScanner.Cached;
            if (!ReferenceEquals(previous, current) && JavaScanner.HasScanned) _ = SaveJavaScanCacheAsync(current);
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new JavaNotFoundException(instance, instance.RequiredJava,
                "配置的 Java 无法使用，请在设置中重新选择 Java 或切换为自动选择。", error);
        }
    }

    /// <summary>开始及重试都明确传入当前确认的账户与实例，不复用失败任务捕获的旧账户。</summary>
    private async Task RunLaunchAsync(PreviewInstance instance, PreviewAccount account, PreviewTask task, CancellationToken token)
    {
            var timing = new LaunchTiming("启动设置");
            task.RecoveryInstance = instance;
            task.DiagnosticJava = null;
            var global = SavedSettings.Copy();
            var (settings, javaCandidates, initialArchitecture, modCount) =
                await PrepareLaunchAsync(instance, account, global, task, timing, token);
            var checkedArchitectures = new HashSet<System.Runtime.InteropServices.Architecture> { initialArchitecture };
            // 缺少匹配版本时使用更高版本的 Java 兜底；这类兜底启动失败要额外弹框说明原因。
            var fallbackJava = instance.RequiredJava is { } required && javaCandidates.Count > 0 && javaCandidates[0].MajorVersion > required;
            // 启动前自动备份：失败只写日志，不阻断启动。
            if (settings.AutoBackup)
            {
                try
                {
                    if (await Task.Run(() => GameBackupService.IsBackupDue(instance), token))
                    {
                        timing.Enter("自动备份");
                        Report(task, "自动备份");
                        var progress = new Progress<string>(text => Report(task, text));
                        await Task.Run(async () =>
                        {
                            await GameBackupService.CreateAsync(instance, "启动前自动备份", true, progress, token);
                            GameBackupService.Prune(instance, settings.BackupRetention);
                        }, token);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Log("自动备份失败：" + RuntimeSupport.Error(error));
                    NotifyTask("启动前自动备份失败，游戏将继续启动。请检查备份目录和剩余空间。", true);
                }
            }
            timing.Enter("启动准备");
            Report(task, "检查启动配置");
            IReadOnlyList<string> unknownPlaceholders = [];
            try
            {
            // 自动分配仍以此刻实际可用的物理内存为准，不预估后台回收量。
            if (settings.GlobalMemory ? global.OptimizeMemory : settings.OptimizeMemory)
                await RuntimeSupport.ReclaimBeforeLaunchAsync(token);
            var selectedLauncher = await RuntimeSupport.SelectCheckedLauncherAsync(instance, RequireLaunchAccount(account), settings, global,
                token, javaCandidates, async java =>
                {
                    var architecture = RuntimeSupport.GetJavaArchitecture(java);
                    if (!checkedArchitectures.Add(architecture)) return;
                    timing.Enter("补查游戏文件");
                    Report(task, "检查游戏文件与配置");
                    await EnsureFilesAsync(instance, task, token, architecture);
                    timing.Enter("启动准备");
                    Report(task, "检查启动配置");
                }, modCount);
            var launcher = selectedLauncher.Launcher;
            if (javaCandidates.FirstOrDefault(java => string.Equals(java.Executable, selectedLauncher.JavaPath, StringComparison.OrdinalIgnoreCase)) is { } selectedJava)
                task.DiagnosticJava = "实际使用：" + DiagnosticBundle.DescribeJava(selectedJava);
            unknownPlaceholders = selectedLauncher.UnknownPlaceholders;
            if (unknownPlaceholders.Count > 0)
                Log("版本包含未解析占位符：" + string.Join("、", unknownPlaceholders));
            token.ThrowIfCancellationRequested();
            RequireLaunchAccount(account);
            var launchStarted = DateTime.UtcNow;
            var output = new Queue<string>();
            var outputLock = new object();
            void CaptureOutput(string line)
            {
                lock (outputLock)
                {
                    // 输出回调可能来自工作线程；在生成报告时统一于界面线程脱敏，避免枚举正在变化的账号集合。
                    output.Enqueue(line);
                    while (output.Count > 500) output.Dequeue();
                }
                Log(line);
            }
            timing.Enter("创建进程");
            Report(task, "创建游戏进程");
            using var play = new PlaySession(this, instance);
            var code = await launcher.LaunchAsync(p =>
            {
                if (p.Stage == LaunchStage.JavaStarted)
                {
                    play.Start();
                    var sample = timing.Finish();
                    PostUi(() => SaveLaunchTiming(instance, sample));
                }
                _taskStages[task] = p.Stage == LaunchStage.JavaStarted ? "游戏运行" : p.Stage == LaunchStage.GameExited ? "游戏退出" : "启动游戏进程";
                PostUi(() =>
            {
                if (!task.IsActive) return;
                task.Stage = p.Stage == LaunchStage.JavaStarted ? "已启动" : p.Stage == LaunchStage.GameExited ? "游戏已退出" : "启动中";
                if (p.Stage == LaunchStage.JavaStarted && !task.IsRunningGame)
                    NotifyTaskState(task, $"已启动「{instance.Name}」游戏进程。", final: true);
                task.IsRunningGame = p.Stage == LaunchStage.JavaStarted || task.IsRunningGame;
                task.Total = task.Bytes = 0; task.BytesPerSecond = 0; task.CompletedFiles = task.TotalFiles = 0;
                task.Refresh(); SignalTasks();
            });
            }, CaptureOutput, CaptureOutput, token);
            play.Stop();
            token.ThrowIfCancellationRequested();
            if (code != 0)
            {
                string captured;
                lock (outputLock) captured = string.Join(Environment.NewLine, output);
                var crash = await GameLogs.DescribeExitAsync(instance, code, launchStarted, captured, token);
                throw crash;
            }
            task.Stage = "游戏已退出";
            }
            catch (Exception error) when (unknownPlaceholders.Count > 0 && error is not OperationCanceledException)
            {
                string names = string.Join("、", unknownPlaceholders);
                bool openFolder = Presentation.Dialogs.MessageDialog.Confirm("启动失败：未解析占位符",
                    $"版本包含未解析的启动参数占位符：\n\n{names}\n\n可在当前实例的“启动设置 → 高级参数 → 占位符覆盖”中填写，或直接修改版本 JSON。\n\n{RuntimeSupport.Error(error)}",
                    "打开版本目录", "关闭", warning: false);
                if (openFolder)
                {
                    try { RuntimeSupport.OpenFolder(instance.Folder); }
                    catch (Exception openError) { Log("打开版本目录失败：" + RuntimeSupport.Error(openError)); }
                }
                throw new InvalidOperationException("版本包含未解析占位符：" + names + "。请填写占位符覆盖或修改版本 JSON。", error);
            }
            catch (Exception error) when (fallbackJava && unknownPlaceholders.Count == 0 && error is not OperationCanceledException)
            {
                var used = javaCandidates[0].MajorVersion;
                Presentation.Dialogs.MessageDialog.Show("游戏启动失败",
                    $"没有找到与游戏匹配的 Java {instance.RequiredJava}，已改用 Java {used} 启动，但这次启动没有成功。\n\n{RuntimeSupport.Error(error)}");
                throw;
            }
    }
    /// <summary>安装或启动缺少所需 Java 时，让用户下载官方运行时、使用更高版本或取消当前操作。</summary>
    private async Task<IReadOnlyList<FMCore.Java.JavaInfo>> ResolveJavaAsync(PreviewInstance instance, InstanceOptions settings, PreviewSettings global, IReadOnlyList<FMCore.Java.JavaInfo> candidates, PreviewTask task, CancellationToken token, bool installing = false, Func<Task>? beforePrompt = null)
    {
        // 手动指定过 Java 就尊重用户选择；不会因为版本不匹配就擅自下载。
        var manual = settings.GlobalJava ? global.JavaPath : settings.JavaPath;
        if (!string.IsNullOrWhiteSpace(manual)) return candidates;
        var required = instance.RequiredJava;
        if ((required == null && candidates.Count > 0) || candidates.Any(java => java.MajorVersion == required)) return candidates;

        if (beforePrompt != null) await beforePrompt();
        token.ThrowIfCancellationRequested();
        var higher = candidates.Where(java => required.HasValue && java.MajorVersion > required.Value).OrderBy(java => java.MajorVersion).FirstOrDefault();
        var canDownload = !required.HasValue || JavaBootstrap.CanInstall(required.Value);
        if (higher is null && !canDownload)
            throw new JavaNotFoundException(instance, required, required.HasValue
                ? $"未检测到 Java {required} 或更高版本。"
                : "未检测到可用的 Java。");

        var choice = Presentation.Dialogs.JavaRuntimeDialog.Ask(required, higher?.MajorVersion, canDownload, installing);
        if (choice == Presentation.Dialogs.JavaRuntimeChoice.Cancel) throw new UserCanceledOperationException(installing ? "已取消安装。" : "已取消启动。");
        if (choice == Presentation.Dialogs.JavaRuntimeChoice.Download)
        {
            var major = required ?? Presentation.Dialogs.JavaDownloadDialog.Ask(null);
            if (major == null) throw new UserCanceledOperationException(installing ? "已取消安装。" : "已取消启动。");
            Report(task, $"下载 Java {major}");
            var installed = await JavaBootstrap.InstallAsync(major.Value, FileSource == DownloadSource.BmclApi, progress => ReportJavaInstall(task, progress), token);
            JavaScanner.Remember(installed);
            try { await SaveJavaPathAsync(instance, installed.Executable); }
            catch (Exception error) { Log("保存新安装的 Java 路径失败：" + RuntimeSupport.Error(error)); }
            await SaveJavaScanCacheAsync(JavaScanner.Cached);
            return [installed, .. candidates];
        }
        return [higher!, .. candidates.Where(java => !ReferenceEquals(java, higher))];
    }
    /// <summary>显式区分用户关闭选择框和网络内部超时；不改变安装阶段原有的 Java 延后策略。</summary>
    private sealed class UserCanceledOperationException(string message) : OperationCanceledException(message) { }

    /// <summary>把核心的 Java 下载进度映射到启动任务上，让任务记录显示百分比与速度。</summary>
    private void ReportJavaInstall(PreviewTask task, FMCore.Java.JavaInstallProgress progress)
        => Report(task, progress.Message, progress.Download);
}
