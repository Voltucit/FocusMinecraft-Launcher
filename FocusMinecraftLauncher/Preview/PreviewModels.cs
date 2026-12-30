using FocusMinecraftLauncher.Common;
using System.Windows.Media;
using FocusMinecraftLauncher.Presentation;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Infrastructure.Runtime;
namespace FocusMinecraftLauncher.Preview;
/// <summary>账户资料与运行时认证结果分离，读取配置不等于 Microsoft 认证成功。</summary>
public sealed class PreviewAccount : ObservableObject
{
    private bool _current, _valid, _restoring;
    private string _loginFailure = "需要重新登录";
    private string _warning = "";
    private ImageSource? _headImage;
    private bool _skinLoading;
    private string _skinMessage = "";
    public byte[]? SkinPng { get; private set; }
    public byte[]? CapePng { get; private set; }
    public bool IsSlimSkin { get; private set; }
    public bool IsSkinLoading => _skinLoading;
    public string SkinMessage => _skinMessage;
    public void SetSkinState(bool loading, string message) { _skinLoading = loading; _skinMessage = message; Refresh(); }
    public void ApplySkin(ImageSource? head, byte[]? png, bool slim = false, byte[]? cape = null)
    { _headImage = head; SkinPng = png; IsSlimSkin = slim; CapePng = cape; Refresh(); }
    public Infrastructure.Authentication.StoredAccount Stored { get; }
    public FMCore.Accounts.IMinecraftAccount? RuntimeAccount { get; private set; }
    public Guid Id => Stored.Id;
    public Guid Uuid => Stored.Uuid;
    public string Name => Stored.Name;
    public string Kind => IsMicrosoft ? "Microsoft 正版账号" : IsLittleSkin ? "LittleSkin 账号" : IsYggdrasil ? "外置账号" : "离线账号";
    /// <summary>账号卡片的类型标记。</summary>
    public string KindLabel => IsMicrosoft ? "正版" : IsLittleSkin ? "LittleSkin" : IsYggdrasil ? "外置" : "离线";
    public bool IsMicrosoft => Stored.Type == "Microsoft";
    public bool IsLittleSkin => Stored.Type == "LittleSkin";
    public bool CanRelogin => IsMicrosoft || IsLittleSkin;
    /// <summary>两种独立的登录入口都使用 Yggdrasil 游戏会话。</summary>
    public bool IsYggdrasil => Stored.Type == "Yggdrasil" || IsLittleSkin;
    /// <summary>需要验证服务的账号都归在“正版/在线”一侧，离线账号单独一栏。</summary>
    public bool IsOnline => IsMicrosoft || IsYggdrasil;
    public bool IsValid => _valid && (RuntimeAccount is not FMCore.Accounts.MicrosoftAccount microsoft || microsoft.ExpiresAt > DateTimeOffset.UtcNow);
    public bool IsRestoring => _restoring;

    internal bool CanReuseMicrosoftSession(DateTimeOffset now) =>
        IsMicrosoft && _valid && !_restoring && _warning.Length == 0
        && RuntimeAccount is FMCore.Accounts.MicrosoftAccount microsoft
        && microsoft.ExpiresAt - now > TimeSpan.FromMinutes(5)
        && Stored.LastAuthenticatedAt is { } verified
        && now - verified >= TimeSpan.Zero && now - verified < TimeSpan.FromMinutes(30);
    public ImageSource? HeadImage { get => _headImage; set => Set(ref _headImage, value); }
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";
    public string LoginState => IsRestoring ? "正在恢复登录" : IsMicrosoft ? IsValid ? "已登录" : _loginFailure : IsYggdrasil ? IsValid ? "已登录" : _loginFailure : IsValid ? "离线账号" : "账户资料不可用";
    /// <summary>状态用于界面着色：active 正常、expired 需要重新登录、offline 离线。</summary>
    public string StatusKey => !IsMicrosoft && !IsYggdrasil ? "offline" : !IsValid ? "expired" : "active";
    public string StatusText => IsRestoring ? "正在校验登录" : StatusKey switch
    {
        "active" => _warning.Length > 0 ? _warning : "已登录",
        "expired" => _loginFailure,
        _ => IsValid ? "离线账号" : "账户资料不可用"
    };
    public string LastLoginText => (IsMicrosoft || IsYggdrasil) && Stored.LastAuthenticatedAt is { } time
        ? "上次登录 " + time.ToLocalTime().ToString("MM-dd HH:mm") : "";
    public bool HasLastLogin => LastLoginText.Length > 0;
    public string UuidText => Uuid == Guid.Empty ? "" : Uuid.ToString("D");
    private bool _default;
    public bool IsDefault { get => _default; internal set { if (Set(ref _default, value)) Changed(nameof(DefaultLabel)); } }
    public string DefaultLabel => IsDefault ? "默认" : "";
    public string Label => Name + "（" + Kind + "）";
    public bool IsCurrent { get => _current; set { if (Set(ref _current, value)) Changed(nameof(CurrentLabel)); } }
    public string CurrentLabel => IsCurrent ? "当前使用" : "";
    public PreviewAccount(Infrastructure.Authentication.StoredAccount stored)
    {
        Stored = stored;
        if (stored.Id == Guid.Empty) stored.Id = Guid.NewGuid();
        if (stored.Type == "Offline")
        {
            var generated = FMCore.Accounts.OfflineAccount.Create(stored.Name);
            if (stored.Uuid == Guid.Empty) stored.Uuid = generated.Uuid;
            RuntimeAccount = generated with { Uuid = stored.Uuid };
            _valid = true;
        }
        _restoring = (IsMicrosoft && stored.ProtectedSession.Length > 0) || (IsYggdrasil && stored.ProtectedYggdrasil.Length > 0);
    }
    public void SetRestoring(bool value) { _restoring = value; Refresh(); }
    /// <summary>仅更新游戏身份，启动器的账号记录 ID 和关联设置保持不变。</summary>
    internal void UpdateOffline(string name, Guid uuid)
    {
        if (IsOnline) throw new InvalidOperationException("只能修改离线账号的游戏身份。");
        if (uuid == Guid.Empty) throw new ArgumentException("UUID 不能为全零。");
        var updated = FMCore.Accounts.OfflineAccount.Create(name) with { Uuid = uuid };
        Stored.Name = updated.Username;
        Stored.Uuid = updated.Uuid;
        RuntimeAccount = updated;
        _valid = true;
        Refresh();
    }
    public void MarkLoginFailure(string message) { _valid = false; _restoring = false; _loginFailure = message; _warning = ""; RuntimeAccount = null; Refresh(); }
    /// <summary>网络或服务暂时不可用：保留登录态与令牌，只在状态行提示，下次再校验。</summary>
    internal void MarkUnverified(string message) { if (!IsMicrosoft && !IsYggdrasil || !_valid) return; _warning = message; Refresh(); }
    public void ApplyMicrosoft(FMCore.Accounts.MicrosoftAccount account, string encryptedCache)
    {
        Stored.Name = account.Username; Stored.Uuid = account.Uuid;
        Stored.ProtectedSession = encryptedCache; Stored.LastAuthenticatedAt = DateTimeOffset.UtcNow;
        RuntimeAccount = account; _valid = true; _restoring = false; _warning = ""; Refresh();
    }
    /// <summary>登录或恢复外置账号后写入名称、验证服务与加密令牌，界面与启动都读这一份。</summary>
    public void ApplyYggdrasil(FMCore.Accounts.YggdrasilAccount account, string encryptedCache)
    {
        Stored.Name = account.Username; Stored.Uuid = account.Uuid;
        Stored.YggdrasilServer = account.ApiRoot.ToString().TrimEnd('/');
        Stored.ProtectedYggdrasil = encryptedCache; Stored.LastAuthenticatedAt = DateTimeOffset.UtcNow;
        RuntimeAccount = account; _valid = true; _restoring = false; _warning = ""; Refresh();
    }
}
/// <summary>从实例进入资源下载时携带的筛选上下文：目标游戏版本与加载器（空串表示不限）。</summary>
public sealed record ResourceFilter(string GameVersion, string Loader);
/// <summary>从已安装 Mod 查看详情时先显示本地名称，版本选择与普通下载页一致。</summary>
public sealed record ResourceDetailRequest(string ProjectId, string? Name = null);
/// <summary>由核心读取的本地实例及启动器显示元数据。</summary>
public sealed class PreviewInstance(string id, string name, string version, string loader, string versionType = "release") : ObservableObject
{
    private string _name = name, _description = "", _category = "";
    private bool _favorite;
    private ImageSource? _icon, _fallbackIcon;
    public string Id { get; } = id;
    public string Name { get => _name; set => Set(ref _name, value); }
    private string _version = version, _metadataIssue = "", _loader = loader;
    public string Version { get => _version; set { if (Set(ref _version, value)) Changed(nameof(VersionText)); } }
    public string MetadataIssue { get => _metadataIssue; set { if (Set(ref _metadataIssue, value)) Changed(nameof(ReadinessText)); } }
    public string ReadinessText => MetadataIssue.Length > 0 ? MetadataIssue : "启动前将检查完整性";
    public string Loader
    {
        get => _loader;
        set
        {
            if (!Set(ref _loader, value)) return;
            Changed(nameof(SupportsMods)); Changed(nameof(DefaultIcon));
            Changed(nameof(ComponentsText)); Changed(nameof(DisplayIcon));
        }
    }
    public string VersionType { get; } = versionType;
    public string Description { get => _description; set => Set(ref _description, value); }
    public string Category { get => _category; set => Set(ref _category, value); }
    public bool IsFavorite { get => _favorite; set => Set(ref _favorite, value); }
    /// <summary>自定义或整合包图标优先；清除后回到当前加载器/版本类型的默认图标。</summary>
    public ImageSource? IconImage { get => _icon; set { if (Set(ref _icon, value)) Changed(nameof(DisplayIcon)); } }
    public ImageSource DefaultIcon => GameVersionIcons.Get(Loader, VersionType);
    public ImageSource? FallbackIconImage { get=>_fallbackIcon;set {if(Set(ref _fallbackIcon,value))Changed(nameof(DisplayIcon));} }
    public ImageSource DisplayIcon => IconImage ?? FallbackIconImage ?? DefaultIcon;
    public string VersionText => "Minecraft " + Version;
    public string Root { get; init; } = "";
    public string DirectoryPath { get; init; } = "";
    public string Folder => DirectoryPath.Length > 0 ? DirectoryPath : System.IO.Path.Combine(Root, "versions", Id);
    private VersionIsolationMode _isolation = VersionIsolationMode.All;
    public VersionIsolationMode IsolationMode
    {
        get => _isolation;
        set
        {
            if (!Set(ref _isolation, Enum.IsDefined(value) ? value : VersionIsolationMode.All)) return;
            Changed(nameof(UsesGameIsolation)); Changed(nameof(GameDirectory)); Changed(nameof(IsolationText)); RefreshOptiFineState();
        }
    }
    public bool UsesGameIsolation => IsolationMode == VersionIsolationMode.All || IsolationMode == VersionIsolationMode.ModdedOnly && SupportsMods;
    public string GameDirectory => UsesGameIsolation ? Folder : Root;
    public string IsolationText => UsesGameIsolation ? "按版本使用独立目录" : "使用共享游戏目录";
    public bool IsEditingContent { get; set; }

    public int? RequiredJava { get; set; }
    internal bool PrefersLegacyJava8 { get; set; }
    public string LoaderVersion { get; set; } = "";
    private string _optiFineVersion="";
    public string OptiFineVersion {get=>_optiFineVersion;private set {if(Set(ref _optiFineVersion,value))Changed(nameof(ComponentsText));}}
    public string ComponentsText=>Loader+(LoaderVersion.Length>0?" "+LoaderVersion:"")+(OptiFineVersion.Length>0?" / OptiFine "+OptiFineVersion:"");
    public void RefreshOptiFineState()
    {
        var component=Options.OptiFineMod;
        OptiFineVersion=component!=null&&System.IO.Path.GetFileName(component.FileName)==component.FileName&&System.IO.File.Exists(System.IO.Path.Combine(GameDirectory,"mods",component.FileName))?component.Edition:"";
    }
    public Infrastructure.Runtime.InstanceOptions Options { get; set; } = new();
    public bool SupportsMods => Loader is "Fabric" or "Forge" or "NeoForge";
    public void LoadIcon(string path)
    {
        var image = new System.Windows.Media.Imaging.BitmapImage();
        image.BeginInit(); image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 128; image.UriSource = new Uri(path); image.EndInit(); image.Freeze(); IconImage = image;
    }
}
public sealed class PreviewVersion(string version, string type) : ObservableObject
{
    private bool _installed;
    public string Version { get; } = version;
    public string Type { get; } = type;
    public ImageSource IconImage => GameVersionIcons.Get("原版", Type);
    public string Label => "Minecraft " + Version;
    public bool IsInstalled { get => _installed; set { if (Set(ref _installed, value)) Changed(nameof(InstallState)); } }
    public string InstallState => IsInstalled ? "已安装" : "可安装";
}
public enum PreviewTaskKind { Launch, Install, Resource, Repair, Import, Export }
/// <summary>真实操作的共享状态；成功只能在对应核心方法成功返回后登记。</summary>
public sealed class PreviewTask(PreviewTaskKind kind, string name, string version) : ObservableObject
{
    // 用于合并同一任务的短时提醒，不让提醒队列持有整个任务。
    internal object NotificationKey { get; } = new();
    public PreviewTaskKind Kind { get; } = kind;
    public string Name { get; } = name;
    public string Version { get; } = version;
    public string Root { get; init; } = "";
    public string InstanceId { get; internal set; } = "";
    internal PendingInstallation? Installation { get; set; }
    internal bool ForgettingInstallation { get; set; }
    public string State { get; set; } = "排队中";
    public string Stage { get; set; } = "等待执行";
    public string Error { get; set; } = "";
    public Infrastructure.Runtime.LauncherError? Failure { get; set; }
    internal PreviewInstance? RecoveryInstance { get; set; }
    internal string? DiagnosticJava { get; set; }
    public bool HasFailure => Failure != null;
    public long Bytes { get; set; }
    public long Total { get; set; }
    public double BytesPerSecond { get; set; }
    public int CompletedFiles { get; set; }
    public int TotalFiles { get; set; }
    internal int? ActiveFiles { get; set; }
    internal int PeakActiveFiles { get; set; }
    internal TimeSpan? RemainingTime { get; set; }
    internal string DownloadSourceSetting { get; set; } = "";
    private int _networkLimit;
    private int _reportedRetries;
    private int _fileRetries;
    private int _queuePosition;
    private int _queueLength;
    private bool _waitingForNetwork;
    internal bool PauseRequested { get; set; }
    internal int QueuePosition => _queuePosition;
    public bool CanMoveEarlier => _queuePosition > 1 && !PauseRequested;
    public bool CanMoveLater => _queuePosition > 0 && _queuePosition < _queueLength && !PauseRequested;
    private CancellationTokenSource? _resourceBatch;
    private TaskCompletionSource? _continueBatch;
    internal bool ResourcePaused => _continueBatch != null;
    public string PauseText => ResourcePaused ? "继续" : "暂停";
    public bool CanPause => ShowDownloadDetails && IsActive && !PauseRequested &&
        (_queuePosition > 0 || _waitingForNetwork || (Kind == PreviewTaskKind.Resource ? _resourceBatch != null : ActiveFiles > 0));
    public string DisplayState => !IsActive ? State : ResourcePaused ? "已暂停" : PauseRequested ? "正在暂停"
        : _queuePosition > 0 ? $"排队中 · 第 {_queuePosition} 位，共 {_queueLength} 项"
        : _waitingForNetwork ? "等待网络恢复，联网后自动继续" : State;

    private int KnownRetries => _reportedRetries + Volatile.Read(ref _fileRetries);
    public string TransferStatus
    {
        get
        {
            if (!ShowDownloadDetails || !IsActive || ResourcePaused || PauseRequested || _queuePosition > 0) return "";
            if (ActiveFiles == null && KnownRetries == 0 && !_waitingForNetwork) return "";
            var active = _waitingForNetwork || ActiveFiles == null ? "—" : ActiveFiles.Value.ToString();
            return $"并发上限 {_networkLimit}    活跃文件 {active}    已知重试 {KnownRetries} 次";
        }
    }

    // 社区资源的下载和文件替换是两个独立步骤。仅中断下载，保留临时目录和已确认的替换计划。
    internal async Task<T> RunResourceBatchAsync<T>(Func<CancellationToken, Task<T>> download, CancellationToken token)
    {
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var batch = CancellationTokenSource.CreateLinkedTokenSource(token);
                _resourceBatch = batch;
                _continueBatch = null;
                Refresh();
                try
                {
                    var result = await download(batch.Token);
                    if (_continueBatch != null) await _continueBatch.Task.WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                    return result;
                }
                catch (OperationCanceledException) when (_continueBatch != null && !token.IsCancellationRequested)
                {
                    await _continueBatch.Task.WaitAsync(token);
                }
            }
        }
        finally
        {
            _resourceBatch = null;
            _continueBatch = null;
            Refresh();
        }
    }

    internal bool ToggleResourcePause()
    {
        if (_resourceBatch == null) return false;
        if (_continueBatch == null)
        {
            _continueBatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Stage = "已下载的资源会保留到本次任务结束。";
            ActiveFiles = 0;
            RemainingTime = null;
            BytesPerSecond = 0;
            _resourceBatch.Cancel();
        }
        else
        {
            Stage = "正在继续下载";
            _continueBatch.TrySetResult();
        }
        Refresh();
        return true;
    }

    internal void SetQueuePosition(int position, int length)
    {
        if (position == _queuePosition && length == _queueLength) return;
        _queuePosition = position;
        _queueLength = length;
        Changed(nameof(DisplayState));
        Changed(nameof(CanPause));
        Changed(nameof(CanMoveEarlier));
        Changed(nameof(CanMoveLater));
        Changed(nameof(TransferStatus));
    }

    internal void UpdateRecovery(DownloadRecovery.Observation observation)
    {
        var waiting = observation.WaitingForNetwork;
        var retries = observation.Retries;
        if (_waitingForNetwork == waiting && _reportedRetries == retries) return;
        _reportedRetries = retries;
        _waitingForNetwork = waiting;
        _networkLimit = FMCore.Downloads.FileDownloader.CurrentNetworkConcurrency;
        Changed(nameof(DisplayState));
        Changed(nameof(CanPause));
        Changed(nameof(TransferStatus));
        Changed(nameof(Speed));
        Changed(nameof(DownloadDetails));
    }

    // 一次写完进度快照再通知绑定，任务状态、按钮与会话都不随下载字节数刷新。
    internal void UpdateProgress(string stage, long bytes, long total, double speed, int completed, int count,
        int? active = null, int peak = 0, TimeSpan? remaining = null)
    {
        var wasIndeterminate = IsIndeterminate;
        var hadBytes = HasBytes;
        var percent = Percent;
        var stageChanged = Stage != stage;
        var transferChanged = Bytes != bytes || Total != total;
        var filesChanged = CompletedFiles != completed || TotalFiles != count;
        var speedChanged = BytesPerSecond != speed;
        var limit = FMCore.Downloads.FileDownloader.CurrentNetworkConcurrency;
        var retries = Volatile.Read(ref _fileRetries);
        var activityChanged = ActiveFiles != active || limit != _networkLimit || _lastFileRetries != retries;
        _lastFileRetries = retries;
        _networkLimit = limit;

        Stage = stage;
        Bytes = bytes;
        Total = total;
        BytesPerSecond = speed;
        CompletedFiles = completed;
        TotalFiles = count;
        ActiveFiles = active;
        PeakActiveFiles = Math.Max(PeakActiveFiles, peak);
        RemainingTime = remaining;

        if (stageChanged) Changed(nameof(Stage));
        if (transferChanged || filesChanged && Kind == PreviewTaskKind.Export) Changed(nameof(DownloadLabel));
        if (speedChanged) Changed(nameof(Speed));
        if (hadBytes != HasBytes) Changed(nameof(HasBytes));
        if (wasIndeterminate != IsIndeterminate) Changed(nameof(IsIndeterminate));
        if (percent != Percent) Changed(nameof(Percent));
        if (wasIndeterminate != IsIndeterminate || Math.Floor(percent) != Math.Floor(Percent))
            Changed(nameof(ProgressLabel));
        if (activityChanged && ShowDownloadDetails)
        {
            Changed(nameof(TransferStatus));
            Changed(nameof(CanPause));
        }
        if (ShowDownloadDetails) Changed(nameof(DownloadDetails));
    }
    private readonly HashSet<string> _downloadHosts = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int>? _attempts;
    private int _lastFileRetries;
    private string _downloadAttempt = "";
    private string _downloadNote = "";

    internal void RecordDownloadHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        lock (_downloadHosts)
            if (_downloadHosts.Count < 10) _downloadHosts.Add(host);
    }

    internal void RecordFileProgress(FMCore.Downloads.DownloadProgress progress)
    {
        lock (_downloadHosts)
        {
            if (_downloadHosts.Count < 10 && !string.IsNullOrWhiteSpace(progress.SourceHost))
                _downloadHosts.Add(progress.SourceHost);
            var file = progress.FilePath;
            var attempt = progress.Attempt;
            if (attempt <= 1)
            {
                _attempts?.Remove(file);
                return;
            }
            // 每个分块都可能报告同一 attempt，只累计新观察到的尝试。
            _attempts ??= new(StringComparer.OrdinalIgnoreCase);
            var previous = _attempts.GetValueOrDefault(file, 1);
            if (attempt <= previous) return;
            _attempts[file] = attempt;
            _fileRetries += attempt - previous;
            _downloadAttempt = $"{System.IO.Path.GetFileName(file)}（第 {attempt} 次下载尝试）";
        }
    }

    internal void RecordDownloadNote(string note)
    {
        lock (_downloadHosts) _downloadNote = note;
    }

    internal void FinishDownload()
    {
        lock (_downloadHosts) _attempts = null;
        PauseRequested = false;
        ActiveFiles = null;
        RemainingTime = null;
        BytesPerSecond = 0;
    }

    internal void ResetDownloadDetails()
    {
        PauseRequested = false;
        _waitingForNetwork = false;
        _lastFileRetries = _fileRetries = _reportedRetries = 0;
        _networkLimit = FMCore.Downloads.FileDownloader.CurrentNetworkConcurrency;
        ActiveFiles = null;
        PeakActiveFiles = 0;
        RemainingTime = null;
        DownloadSourceSetting = "";
        lock (_downloadHosts)
        {
            _downloadHosts.Clear();
            _attempts = null;
            _downloadAttempt = "";
            _downloadNote = "";
        }
    }

    public string DownloadDetails
    {
        get
        {
            var lines = new List<string>();
            if (TotalFiles > 0) lines.Add($"当前阶段已处理 {CompletedFiles} / {TotalFiles} 项");
            if (KnownRetries > 0) lines.Add($"本次已知重试 {KnownRetries} 次（含切换下载源）");
            if (PeakActiveFiles > 0) lines.Add($"本次最多并行处理 {PeakActiveFiles} 个文件");
            if (IsActive && !_waitingForNetwork && RemainingTime is { TotalSeconds: >= 1 } remaining)
                lines.Add(remaining.TotalMinutes < 1
                    ? $"预计还需 {Math.Ceiling(remaining.TotalSeconds)} 秒"
                    : $"预计还需 {Math.Ceiling(remaining.TotalMinutes)} 分钟");
            if (DownloadSourceSetting.Length > 0) lines.Add("下载源设置：" + DownloadSourceSetting);
            lock (_downloadHosts)
            {
                if (_downloadHosts.Count > 0) lines.Add("本次记录的下载源：" + string.Join("、", _downloadHosts));
                if (_downloadAttempt.Length > 0) lines.Add(_downloadAttempt);
                if (_downloadNote.Length > 0) lines.Add(_downloadNote);
            }
            if (HasFailure) lines.Add("失败原因和处理建议见“查看错误详情”。");
            return lines.Count > 0 ? string.Join(Environment.NewLine, lines)
                : IsActive ? "等待当前阶段报告下载数据。" : "此任务暂无下载数据。";
        }
    }
    private bool _runningGame;
    public bool IsRunningGame
    {
        get => _runningGame;
        set
        {
            if (!Set(ref _runningGame, value)) return;
            Changed(nameof(ShowProgress));
            Changed(nameof(IsIndeterminate));
            Changed(nameof(ProgressLabel));
            Changed(nameof(CancelText));
        }
    }
    public bool IsActive => State is "排队中" or "进行中";
    public bool CanRetry => !ForgettingInstallation && (State is "失败" or "已取消" or "待继续" or "已暂停");
    public string RetryText => State switch { "待继续" => "继续安装", "已暂停" => "继续", _ => "重试" };
    public bool CanForgetInstallation => Installation != null && !IsActive && !ForgettingInstallation;
    public bool ShowDownloadDetails => Kind is PreviewTaskKind.Install or PreviewTaskKind.Import or PreviewTaskKind.Resource or PreviewTaskKind.Repair;
    public bool HasBytes => Total > 0 || Bytes > 0;
    /// <summary>游戏进程已启动后只保留运行状态和关闭操作，不再显示启动或下载进度。</summary>
    public bool ShowProgress => IsActive && !IsRunningGame && !ResourcePaused;
    public bool IsIndeterminate => ShowProgress && Total <= 0 && TotalFiles<=0;
    public string CancelText => IsRunningGame ? "关闭游戏" : Kind == PreviewTaskKind.Launch ? "取消启动" : "取消";
    public double Percent => Total > 0 ? Math.Clamp(100d * Bytes / Total, 0, 100) : TotalFiles>0?Math.Clamp(100d*CompletedFiles/TotalFiles,0,100):0;
    public string ProgressLabel => ShowProgress && !IsIndeterminate ? $"{Math.Floor(Percent):0}%" : "";
    public string DownloadLabel
    {
        get
        {
            var transferred = Total > 0 ? $"{RuntimeSupport.FormatSize(Bytes)} / {RuntimeSupport.FormatSize(Total)}" : "";
            if (Kind == PreviewTaskKind.Export && TotalFiles > 0)
            {
                var files = $"{CompletedFiles} / {TotalFiles} 个文件";
                return Total > 0 ? files + "，已处理 " + transferred : files;
            }
            if (Total > 0) return transferred;
            return Bytes > 0 ? "已下载 " + RuntimeSupport.FormatSize(Bytes) : "";
        }
    }
    public string Speed => BytesPerSecond > 0 && IsActive && !_waitingForNetwork && !PauseRequested ? RuntimeSupport.FormatSize(BytesPerSecond) + "/s" : "";
}
