using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Navigation;
using FocusMinecraftLauncher.Features.Home.Models;
namespace FocusMinecraftLauncher.Preview;

/// <summary>共享账号、实例目录、真实任务和持久化设置，页面之间不维护独立的业务缓存。</summary>
public sealed partial class PreviewSession : ObservableObject, IDisposable
{
    private PreviewAccount? _account;
    private PreviewAccount? _lastMicrosoftAccount, _lastOfflineAccount, _defaultAccount;
    private bool _microsoftMode;
    private PreviewInstance? _instance;
    private PreviewTask? _active, _launch;
    internal CancellationToken Lifetime => _lifetime.Token;
    private string _error = "", _theme = Presentation.UiTheme.GlassThemeName;
    private bool _loading, _animations = true;
    private double _glassTransparency = 50;
    private int _tab;
    public ObservableCollection<PreviewAccount> Accounts { get; } = [];
    private readonly BatchCollection<PreviewInstance> _instances = [];
    public ObservableCollection<PreviewInstance> Instances => _instances;

    public ObservableCollection<PreviewVersion> Versions { get; } = [];
    public ObservableCollection<PreviewTask> Tasks { get; } = [];
    public ObservableCollection<string> Logs => _logs;
    public PreviewSettings SavedSettings { get; private set; } = new();
    public event Action<MainPage>? NavigateRequested;
    public PreviewAccount? CurrentAccount
    {
        get => _account;
        set
        {
            if (ReferenceEquals(_account, value)) return;
            if (_account != null) _account.IsCurrent = false;
            Set(ref _account, value);
            if (!IsLaunching) _launch = null;
            if (value != null)
            {
                value.IsCurrent = true;
                if (!_restoringConfiguration && value.IsRestoring) ResumeOtherAccounts();
                _microsoftMode = value.IsOnline;
                if (value.IsOnline) _lastMicrosoftAccount = value; else _lastOfflineAccount = value;
            }
            SignalAccounts(); SaveAccountSelection();
        }
    }
    /// <summary>默认账号排在列表最前，启动器打开时优先进选它。</summary>
    public PreviewAccount? DefaultAccount => _defaultAccount;
    public void SetDefaultAccount(PreviewAccount? account)
    {
        if (account != null && !Accounts.Contains(account)) throw new InvalidOperationException("这个账号已被移除。");
        _defaultAccount = account;
        foreach (var item in Accounts) item.IsDefault = ReferenceEquals(item, account);
        if (account != null && Accounts.IndexOf(account) > 0) Accounts.Move(Accounts.IndexOf(account), 0);
        SaveAccountSelection(); SignalAccounts();
    }
    /// <summary>保存身份来源和各来源选择，不转换或重新创建账号。</summary>
    public bool MicrosoftMode
    {
        get => _microsoftMode;
        set
        {
            if (_microsoftMode == value) return;
            _microsoftMode = value;
            var remembered = value ? _lastMicrosoftAccount : _lastOfflineAccount;
            CurrentAccount = remembered != null && Accounts.Contains(remembered)
                ? remembered : Accounts.FirstOrDefault(a => a.IsOnline == value);
            SignalAccounts(); SaveAccountSelection();
        }
    }
    public bool OfflineMode { get => !MicrosoftMode; set { if (value) MicrosoftMode = false; } }
    public PreviewInstance? CurrentInstance { get => _instance; set { if (Set(ref _instance, value)) { if (!IsLaunching) _launch = null; SignalInstances(); SaveSelectedInstance(); } } }
    public PreviewTask? ActiveTask => Tasks.FirstOrDefault(task=>task.IsActive) ?? _active;
    public PreviewTask? LaunchTask => _launch;
    public bool HasTask => Tasks.Count > 0;
    public bool IsBusy => IsApplyingIsolation || IsRemovingInstance || IsInstallingLauncherUpdate || Tasks.Any(task => task.IsActive);
    /// <summary>下载、安装与补全只是后台写文件，不该锁住换账号、换实例与改设置；只有游戏运行中、删实例、切隔离与装更新才需要独占。</summary>
    public bool IsEditingBlocked => IsApplyingIsolation || IsRemovingInstance || IsInstallingLauncherUpdate || IsLaunching;
    public bool IsLaunching => _launch?.IsActive == true;
    public bool HasInstances => Instances.Count > 0;
    public bool HasAccounts => Accounts.Count > 0;
    public bool IsLoading { get => _loading; private set => Set(ref _loading, value); }
    public string InstanceError { get => _error; set => Set(ref _error, value); }
    // 恢复登录时可以先做本地检查。账号通过验证后才允许补全文件或创建游戏进程。
    public bool CanLaunch => CurrentInstance != null && !IsAuthenticating && !IsBusy && !IsLoading && string.IsNullOrEmpty(InstanceError)
        && CurrentAccount is ({ IsValid: true } or { IsOnline: true, IsRestoring: true, RuntimeAccount: null });
    public bool AnimationsEnabled { get => _animations; set { if (Set(ref _animations, value)) { Changed(nameof(MotionAllowed)); Changed(nameof(DynamicBlurHint)); SaveAppearance(); } } }
    private bool _lowPowerMode;
    public bool LowPowerMode
    {
        get => _lowPowerMode;
        set
        {
            if (!Set(ref _lowPowerMode, value)) return;
            Changed(nameof(DynamicBlurActive));
            Changed(nameof(DynamicBlurHint));
            SaveAppearance();
        }
    }
    public bool GameRunning => LaunchTask?.IsRunningGame == true;
    public bool DynamicBlurActive => DynamicBlurEnabled && !LowPowerMode && !GameRunning;
    private bool _hideBarBackgrounds;
    public bool HideBarBackgrounds
    {
        get => _hideBarBackgrounds;
        set { if (Set(ref _hideBarBackgrounds, value)) SaveAppearance(); }
    }
    public bool MotionAllowed => AnimationsEnabled && System.Windows.SystemParameters.ClientAreaAnimation && !System.Windows.SystemParameters.HighContrast;
    public string Theme
    {
        get => _theme;
        set
        {
            value = Presentation.UiTheme.NormalizeTheme(value);
            if (_theme == value) return;
            _pendingSkinWallpaper = null;
            _theme = value; _glassTransparency = ReadThemeTransparency(value);
            SelectThemeBackground();
            Changed(); Changed(nameof(GlassTransparency));
            Changed(nameof(IsBlurTheme)); Changed(nameof(IsFlatTheme)); Changed(nameof(IsSoftTheme));
            Changed(nameof(DynamicBlurEnabled)); Changed(nameof(DynamicBlurActive));
            RefreshPersonalization();
            SaveAppearance();
        }
    }
    /// <summary>保存当前主题的玻璃透明度，其他主题的定制值分别保留。</summary>
    public double GlassTransparency
    {
        get => _glassTransparency;
        set
        {
            if (Set(ref _glassTransparency, Math.Clamp(value, 0, 100)))
            { Presentation.UiTheme.ApplyGlassTransparency(Theme, _glassTransparency, HasCustomBackgroundImage || HasWallpaper); SaveAppearance(); }
        }
    }
    public int DownloadTab { get => _tab; set => Set(ref _tab, value); }
    private ResourceFilter? _pendingResourceFilter;
    /// <summary>每次从游戏页进入“下载新 Mod”均通知下载页应用条件；读取后清空，供下次入口重新触发。</summary>
    public ResourceFilter? PendingResourceFilter
    { get => _pendingResourceFilter; set => Set(ref _pendingResourceFilter, value); }
    private ResourceDetailRequest? _pendingResourceDetail;
    /// <summary>通知已创建或首次打开的下载页读取指定资源；接收方取出后清空。</summary>
    public ResourceDetailRequest? PendingResourceDetail
    { get => _pendingResourceDetail; set => Set(ref _pendingResourceDetail, value); }
    public UiCommand Launch { get; }
    public UiCommand PauseTask { get; }
    public UiCommand MoveTaskEarlier { get; }
    public UiCommand MoveTaskLater { get; }
    public UiCommand CancelTask { get; }
    public UiCommand RetryTask { get; }
    public UiCommand OpenTasks { get; }
    public UiCommand RefreshInstances { get; }
    public PreviewSession()
    {
        Launch = new(async _ => await BeginLaunchAsync(), _ => CanLaunch);
        PauseTask = new(p => Pause(p as PreviewTask));
        MoveTaskEarlier = new(p => MoveQueuedTask(p as PreviewTask, -1));
        MoveTaskLater = new(p => MoveQueuedTask(p as PreviewTask, 1));
        CancelTask = new(p => Cancel(p as PreviewTask ?? _active), p => (p as PreviewTask ?? _active) is { IsActive: true, PauseRequested: false });
        RetryTask = new(p => Retry(p as PreviewTask), p => p is PreviewTask task && CanRetry(task));
        ShowTaskError = new(p =>
        {
            if (p is PreviewTask { Failure: { } report } task) ShowError(report, task);
        }, p => p is PreviewTask { Failure: not null });
        OpenTasks = new(_ => { DownloadTab = 1; Navigate(MainPage.Downloads); });
        RefreshInstances = new(async _ => await RefreshInstancesAsync(), _ => !IsLoading);
        RestoreConfiguration();
        StartHomeRules();
        RestorePendingInstallations();
    }
    public void Navigate(MainPage page) => NavigateRequested?.Invoke(page);
    public void OpenVersions() { DownloadTab = 0; Navigate(MainPage.Downloads); }
    private const int LogLimit = 1000;
    private readonly LogCollection _logs = new();
    private readonly object _logGate = new();
    private readonly Queue<string> _logBuffer = new();
    private bool _logScheduled;

    public void Log(string text)
    {
        if (_lifetime.IsCancellationRequested) return;
        var line = DateTime.Now.ToString("HH:mm:ss") + "  " + text;
        lock (_logGate)
        {
            if (_logBuffer.Count == LogLimit) _logBuffer.Dequeue();
            _logBuffer.Enqueue(line);
            if (_logScheduled) return;
            _logScheduled = true;
        }
        _ = FlushLogBufferAsync();
    }

    private async Task FlushLogBufferAsync()
    {
        var token = _lifetime.Token;
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        try
        {
            while (true)
            {
                await Task.Delay(100, token).ConfigureAwait(false);
                string[] batch;
                lock (_logGate)
                {
                    batch = _logBuffer.ToArray();
                    _logBuffer.Clear();
                }

                var secrets = await dispatcher.InvokeAsync(
                    () => Accounts.Select(account => account.RuntimeAccount?.AccessToken)
                        .Where(secret => !string.IsNullOrEmpty(secret) && secret != "0").ToArray(),
                    DispatcherPriority.Background, token).Task.ConfigureAwait(false);
                for (var index = 0; index < batch.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var line = batch[index];
                    foreach (var secret in secrets)
                        line = line.Replace(secret!, "[已隐藏令牌]", StringComparison.Ordinal);
                    batch[index] = Infrastructure.Runtime.RuntimeSupport.SafeText(line);
                }
                await dispatcher.InvokeAsync(() => _logs.AddBatch(batch), DispatcherPriority.Background, token)
                    .Task.ConfigureAwait(false);

                lock (_logGate)
                {
                    if (_logBuffer.Count > 0) continue;
                    _logScheduled = false;
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private sealed class LogCollection : ObservableCollection<string>
    {
        public void AddBatch(string[] chronological)
        {
            if (chronological.Length == 1)
            {
                Insert(0, chronological[0]);
                if (Count > LogLimit) RemoveAt(Count - 1);
                return;
            }

            CheckReentrancy();
            var previous = Items.Take(LogLimit - chronological.Length).ToArray();
            Items.Clear();
            for (var index = chronological.Length - 1; index >= 0; index--)
                Items.Add(chronological[index]);
            foreach (var line in previous) Items.Add(line);
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }
    // 选择、导航和进度直接通知。只合并同一轮 UI 操作产生的派生状态，避免触发整棵绑定树。
    [Flags]
    private enum PendingChanges { Accounts = 1, Instances = 2, Tasks = 4, Settings = 8, Availability = 16 }
    private readonly Dispatcher _uiDispatcher = Dispatcher.CurrentDispatcher;
    private PendingChanges _pendingChanges;
    private PreviewTask? _reportedLaunch;
    private bool _reportedBusy, _reportedBlocked, _reportedLaunching, _reportedRunning, _reportedCanLaunch;

    internal void SignalAccounts() => QueueChanges(PendingChanges.Accounts);
    internal void SignalInstances() => QueueChanges(PendingChanges.Instances);
    private void SignalTasks() => QueueChanges(PendingChanges.Tasks);

    private void QueueChanges(PendingChanges changes)
    {
        if (_lifetime.IsCancellationRequested) return;
        if (!_uiDispatcher.CheckAccess())
        {
            _uiDispatcher.InvokeAsync(() => QueueChanges(changes));
            return;
        }
        if (_pendingChanges == 0) _uiDispatcher.InvokeAsync(NotifyChanges, DispatcherPriority.Render);
        _pendingChanges |= changes;
    }

    private void NotifyChanges()
    {
        var changes = _pendingChanges;
        _pendingChanges = 0;
        if (_lifetime.IsCancellationRequested) return;

        if ((changes & PendingChanges.Accounts) != 0)
        {
            Changed(nameof(Accounts)); Changed(nameof(HasAccounts)); Changed(nameof(DefaultAccount));
            Changed(nameof(MicrosoftMode)); Changed(nameof(OfflineMode));
        }
        if ((changes & PendingChanges.Instances) != 0)
        {
            Changed(nameof(DisplayInstance)); Changed(nameof(HasInstances));
        }
        if ((changes & PendingChanges.Settings) != 0) Changed(nameof(SavedSettings));
        if ((changes & PendingChanges.Tasks) != 0)
        {
            Changed(nameof(ActiveTask)); Changed(nameof(HasTask));
        }
        if (!ReferenceEquals(_reportedLaunch, LaunchTask))
        {
            _reportedLaunch = LaunchTask;
            Changed(nameof(LaunchTask));
        }
        Set(ref _reportedBusy, IsBusy, nameof(IsBusy));
        Set(ref _reportedBlocked, IsEditingBlocked, nameof(IsEditingBlocked));
        Set(ref _reportedLaunching, IsLaunching, nameof(IsLaunching));
        if (Set(ref _reportedRunning, GameRunning, nameof(GameRunning)))
        {
            Changed(nameof(DynamicBlurActive));
            Changed(nameof(DynamicBlurHint));
        }
        Set(ref _reportedCanLaunch, CanLaunch, nameof(CanLaunch));
        CommandManager.InvalidateRequerySuggested();
    }
    public void Dispose() { StopHomeRules(); _instanceWatcher?.Dispose(); DisposePersistence(); foreach (var operation in _operations.Where(pair=>!pair.Key.IsRunningGame)) operation.Value.Cancel(); }
}
public sealed class PreviewSettings
{
    public Features.Home.Models.VersionIsolationMode VersionIsolation { get; set; } = Features.Home.Models.VersionIsolationMode.All;
    public string JavaPath { get; set; } = "";
    public string GameDirectory { get; set; } = System.IO.Path.Combine(AppContext.BaseDirectory, ".minecraft");
    public int MemoryMb { get; set; } = 4096;
    /// <summary>首次启动没有配置项时默认按实例 Mod 数量自动分配。</summary>
    public bool AutomaticMemory { get; set; } = true;
    public bool OptimizeMemory { get; set; }
    public string JvmArguments { get; set; } = "";
    /// <summary>垃圾回收器：Auto、G1GC、ZGC 或 None；自动模式使用游戏或 Java 的默认选择。</summary>
    public string GcMode { get; set; } = "Auto";
    /// <summary>外置账号启动所需的 authlib-injector；留空时由启动器下载到自己的目录。</summary>
    public string AuthlibInjectorPath { get; set; } = "";
    public PreviewSettings Copy() => (PreviewSettings)MemberwiseClone();
}
