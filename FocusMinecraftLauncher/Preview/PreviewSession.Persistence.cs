using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using FMCore.Accounts;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Infrastructure.Authentication;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FocusMinecraftLauncher.Presentation;

namespace FocusMinecraftLauncher.Preview;

public sealed partial class PreviewSession
{
    private readonly LauncherConfiguration _configuration = ((App)Application.Current).Configuration;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<Guid, (CancellationTokenSource Cancellation, TaskCompletionSource Completion)> _accountAttempts = [];
    private readonly List<JsonNode?> _unreadableAccounts = [];
    private bool _restoringConfiguration = true, _authenticating;
    private string _loginCode = "", _loginProgress = "", _loginError = "", _loginHint = "";
    private Uri? _loginUri;
    private HomeLayout _homeLayout;
    private IReadOnlyList<HomeTile>? _homeTiles;
    private bool _showLauncherUpdates = true, _showGameUpdates = true;
    private static readonly JsonSerializerOptions AccountJson = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal bool ShowModDependencyPrompt => _configuration.ShowModDependencyPrompt;
    public string ConfigurationMessage => _configuration.Status;
    public bool HasConfigurationMessage => ConfigurationMessage.Length > 0;
    public bool IsAuthenticating { get => _authenticating; private set { if (Set(ref _authenticating, value)) QueueChanges(PendingChanges.Availability); } }
    public string LoginCode { get => _loginCode; private set { if (Set(ref _loginCode, value)) QueueChanges(PendingChanges.Availability); } }
    public string LoginProgress { get => _loginProgress; private set => Set(ref _loginProgress, value); }
    public string LoginError { get => _loginError; private set => Set(ref _loginError, value); }
    /// <summary>授权码展示行的说明文字，随复制与打开浏览器的结果变化。</summary>
    public string LoginHint { get => _loginHint; private set => Set(ref _loginHint, value); }
    public Uri? LoginUri { get => _loginUri; private set { if (Set(ref _loginUri, value)) QueueChanges(PendingChanges.Availability); } }
    public HomeLayout HomeLayout
    {
        get => _homeLayout;
        set
        {
            var layout = Enum.IsDefined(value) ? value : HomeLayout.Classic;
            if (Set(ref _homeLayout, layout))
            {
                // 用户在设置中主动切回内置布局后，不再让已隐藏的编辑器阻止自动切换。
                if (layout != HomeLayout.Custom)
                {
                    HomeEditorActive = false;
                    _pendingSkinWallpaper = null;
                }
                Changed(nameof(HomeLayoutName));
                SaveAppearance();
            }
        }
    }

    public string HomeLayoutName => HomeLayout switch { HomeLayout.Minimal => "留白布局", HomeLayout.Centered => "居中启动", HomeLayout.Custom => "自定义布局", _ => "经典布局" };

    private IReadOnlyList<HomeTile>? _defaultTiles;
    public IReadOnlyList<HomeTile> HomeTiles => _homeTiles ?? (_defaultTiles ??= HomeTileLayout.Default(ShowGameUpdates, ShowLauncherUpdates));

    internal int HomeGridDensity { get; private set; } = 1;
    internal Exception? HomeLayoutReadError { get; private set; }
    internal HomeLayoutPlan? SmallHome { get; private set; }
    internal HomeLayoutPlan? LargeHome { get; private set; }
    internal HomeLayoutPlan SavedHomePlan => new(HomeTiles.ToArray(),HomeGridDensity,SmallHome,LargeHome);
    private StartupAnimationMode _startupAnimation;
    public StartupAnimationMode StartupAnimation
    {
        get => _startupAnimation;
        set { if (Set(ref _startupAnimation, value)) SaveAppearance(); }
    }

    private int _homeAnimationFps = 30;
    public int HomeAnimationFps
    {
        get => _homeAnimationFps;
        set
        {
            if (!Set(ref _homeAnimationFps, NormalizeFps(value)) || _restoringConfiguration) return;
            _configuration.ChangeLauncher(root => LauncherConfiguration.Object(root,"appearance")["homeAnimationFps"] = _homeAnimationFps);
        }
    }
    private static int NormalizeFps(int value) => value is 15 or 24 or 30 or 45 or 60 ? value : 30;

    public Task<bool> SaveHomeTilesAsync(IReadOnlyList<HomeTile> tiles, int density = 1) =>
        SaveHomePlanAsync(new(tiles.ToArray(),density,SmallHome,LargeHome));

    internal async Task<bool> SaveHomePlanAsync(HomeLayoutPlan plan)
    {
        _pendingSkinWallpaper = null;
        var snapshot = plan.Tiles.ToArray();
        int density = plan.Density;
        var serialized = JsonSerializer.SerializeToNode(snapshot, JsonSerializerOptions.Web);
        JsonNode? previous = null;
        var backup = plan.Skin == null ? null : CapturePreviousSkin(plan.Skin);
        var oldBackup = _previousSkin;
        _configuration.ChangeLauncher(root =>
        {
            var layouts = LauncherConfiguration.Object(LauncherConfiguration.Object(root, "appearance"), "homeLayouts");
            previous = layouts["Custom"]?.DeepClone();
            if (backup != null) layouts["Previous"] = backup.DeepClone();
            var custom = LauncherConfiguration.Object(layouts, "Custom");
            custom["schema"] = HomeTileLayout.Schema;
            custom["tiles"] = serialized;
            custom["gridDensity"] = density;
            custom["small"] = JsonSerializer.SerializeToNode(plan.Small, JsonSerializerOptions.Web);
            custom["large"] = JsonSerializer.SerializeToNode(plan.Large, JsonSerializerOptions.Web);
        });
        if (!await _configuration.FlushAsync())
        {
            _configuration.ChangeLauncher(root =>
            {
                var layouts = LauncherConfiguration.Object(LauncherConfiguration.Object(root, "appearance"), "homeLayouts");
                if (previous == null) layouts.Remove("Custom");
                else layouts["Custom"] = previous;
                if (backup != null)
                {
                    if (oldBackup == null) layouts.Remove("Previous");
                    else layouts["Previous"] = oldBackup.DeepClone();
                }
            });
            return false;
        }
        if (backup != null)
        {
            _previousSkin = backup;
            Changed(nameof(HasPreviousSkin));
            RemoveUnusedBackground(LauncherConfiguration.Text(oldBackup?["background"]));
        }
        _homeTiles = snapshot;
        HomeGridDensity = density;
        SmallHome = plan.Small;
        LargeHome = plan.Large;
        HomeLayoutReadError = null;
        Changed(nameof(HomeTiles));
        return true;
    }

    /// <summary>主页两类更新记录独立选择并即时保存，不影响账号、实例或启动任务。</summary>
    public bool ShowLauncherUpdates
    {
        get => _showLauncherUpdates;
        set { if (Set(ref _showLauncherUpdates, value)) { _defaultTiles = null; SaveAppearance(); } }
    }
    public bool ShowGameUpdates
    {
        get => _showGameUpdates;
        set { if (Set(ref _showGameUpdates, value)) { _defaultTiles = null; SaveAppearance(); } }
    }

    private static string ThemeKey(string theme) => theme == UiTheme.SoftThemeName ? "SoftUI" : theme == UiTheme.FlatThemeName ? "MinimalistFlat" : "Glass";
    private static string ThemeLabel(string key) => key switch { "SoftUI" => UiTheme.SoftThemeName, "MinimalistFlat" => UiTheme.FlatThemeName, _ => UiTheme.GlassThemeName };
    private double ReadThemeTransparency(string theme)
    {
        var settings = _configuration.ReadNode("appearance", "themes", ThemeKey(theme));
        return Math.Clamp(LauncherConfiguration.Number(settings?["glassTransparency"], 50), 0, 100);
    }

    /// <summary>主窗口构建前恢复配置；Microsoft 条目只恢复资料，认证成功后才标记为可用。</summary>
    private void RestoreConfiguration()
    {
        var root = _configuration.ReadSections("appearance", "global", "selection", "incompleteInstallations");
        _theme = ThemeLabel(LauncherConfiguration.Text(root["appearance"]?["theme"], "Glass"));
        _homeLayout = LauncherConfiguration.Text(root["appearance"]?["homeLayout"]) switch { "Minimal" => HomeLayout.Minimal, "Centered" => HomeLayout.Centered, "Custom" => HomeLayout.Custom, _ => HomeLayout.Classic };
        _homeAnimationFps = NormalizeFps((int)LauncherConfiguration.Number(root["appearance"]?["homeAnimationFps"], 30));
        try
        {
            _previousSkin = root["appearance"]?["homeLayouts"]?["Previous"]?.DeepClone() as JsonObject;
            // 首次使用时默认配置只有一个空对象。已保存的空画布则含有 tiles: []。
            if (root["appearance"]?["homeLayouts"]?["Custom"] is JsonObject { Count: > 0 } customHome)
            {
                var plan = HomeLayoutPlan.ReadNode(customHome);
                _homeTiles = plan.Tiles;
                HomeGridDensity = plan.Density;
                SmallHome = plan.Small;
                LargeHome = plan.Large;
            }
        }
        catch (Exception error)
        {
            // 只回退显示，保留磁盘中的原始布局以便用户恢复。
            HomeLayoutReadError = error;
            Trace.TraceWarning("读取自定义主页失败：{0}",error);
        }
        _showLauncherUpdates = LauncherConfiguration.Boolean(root["appearance"]?["homeContent"]?["showLauncherUpdates"], true);
        _showGameUpdates = LauncherConfiguration.Boolean(root["appearance"]?["homeContent"]?["showGameUpdates"], true);
        _animations = LauncherConfiguration.Boolean(root["appearance"]?["animationsEnabled"], true);
        _lowPowerMode = LauncherConfiguration.Boolean(root["appearance"]?["lowPowerMode"], false);
        _startupAnimation = LauncherConfiguration.ReadStartupAnimation(root["appearance"]);
        _hideBarBackgrounds = LauncherConfiguration.Boolean(root["appearance"]?["hideBarBackgrounds"], false);
        _glassTransparency = Math.Clamp(LauncherConfiguration.Number(root["appearance"]?["themes"]?[ThemeKey(_theme)]?["glassTransparency"], 50), 0, 100);
        RestorePersonalization(root);
        RestoreFlatAppearance(root);
        RestoreSoftAppearance(root);
        SavedSettings = new PreviewSettings
        {
            VersionIsolation = Enum.TryParse<VersionIsolationMode>(LauncherConfiguration.Text(root["global"]?["versionIsolation"]), out var isolation) && Enum.IsDefined(isolation) ? isolation : VersionIsolationMode.All,
            JavaPath = LauncherConfiguration.Text(root["global"]?["javaPath"]),
            GameDirectory = LauncherConfiguration.Text(root["global"]?["gameDirectory"], _configuration.MinecraftDirectory),
            MemoryMb = Math.Max(512, (int)LauncherConfiguration.Number(root["global"]?["memoryMb"], 4096)),
            JvmArguments = LauncherConfiguration.Text(root["global"]?["jvmArguments"]),
            GcMode = LauncherConfiguration.Text(root["global"]?["gcMode"], "Auto"),
            AutomaticMemory = LauncherConfiguration.Boolean(root["global"]?["automaticMemory"], true),
            OptimizeMemory = LauncherConfiguration.Boolean(root["global"]?["optimizeMemory"]),
            AuthlibInjectorPath = LauncherConfiguration.Text(root["global"]?["authlibInjectorPath"])
        };
        RestoreRuntimeConfiguration(root);
        var accountData = _configuration.ReadAccounts();
        if (accountData["accounts"] is JsonArray list)
            foreach (var node in list)
                try
                {
                    if (node?.Deserialize<StoredAccount>(AccountJson) is not { } stored || stored.Type is not ("Offline" or "Microsoft" or "Yggdrasil" or "LittleSkin") || string.IsNullOrWhiteSpace(stored.Name))
                        throw new JsonException("账户资料不完整。");
                    stored.ProtectedSession ??= "";
                    stored.ProtectedYggdrasil ??= "";
                    stored.YggdrasilServer ??= "";
                    if (Accounts.Any(account => account.Id == stored.Id)) throw new JsonException("重复的账户标识。");
                    Accounts.Add(new PreviewAccount(stored));
                }
                catch (Exception error) when (error is JsonException or ArgumentException)
                { _unreadableAccounts.Add(node?.DeepClone()); _configuration.ReportNotice("部分账户资料无法读取，已保留原始条目，请检查账户配置文件。"); }
        PreviewAccount? Find(string key) => Guid.TryParse(LauncherConfiguration.Text(accountData[key]), out var id) ? Accounts.FirstOrDefault(account => account.Id == id) : null;
        _microsoftMode = LauncherConfiguration.Boolean(accountData["microsoftMode"]);
        _lastMicrosoftAccount = Find("lastMicrosoftAccountId") is { IsOnline: true } microsoft ? microsoft : null;
        _lastOfflineAccount = Find("lastOfflineAccountId") is { IsMicrosoft: false, IsYggdrasil: false } offline ? offline : null;
        _defaultAccount = Find("defaultAccountId");
        foreach (var account in Accounts) account.IsDefault = ReferenceEquals(account, _defaultAccount);
        CurrentAccount = _defaultAccount is { } preferred && preferred.IsOnline == _microsoftMode ? preferred
            : Find("currentAccountId") is { } current && current.IsOnline == _microsoftMode ? current
            : (_microsoftMode ? _lastMicrosoftAccount : _lastOfflineAccount) ?? Accounts.FirstOrDefault(account => account.IsOnline == _microsoftMode);
        foreach (var account in Accounts) account.PropertyChanged += AccountChanged;
        Accounts.CollectionChanged += PersistentAccountsChanged;
        _configuration.StatusChanged += ConfigurationChanged;
        _restoringConfiguration = false;
    }

    private void SaveAppearance()
    {
        if (_restoringConfiguration) return;
        _configuration.ChangeLauncher(root =>
        {
            var appearance = LauncherConfiguration.Object(root, "appearance");
            appearance["theme"] = ThemeKey(Theme);
            appearance["homeLayout"] = HomeLayout.ToString();
            appearance["animationsEnabled"] = AnimationsEnabled;
            appearance["lowPowerMode"] = LowPowerMode;
            appearance["startupAnimation"] = StartupAnimation.ToString();
            appearance["hideBarBackgrounds"] = HideBarBackgrounds;
            var homeContent = LauncherConfiguration.Object(appearance, "homeContent");
            homeContent["showLauncherUpdates"] = ShowLauncherUpdates;
            homeContent["showGameUpdates"] = ShowGameUpdates;
            LauncherConfiguration.Object(LauncherConfiguration.Object(appearance, "themes"), ThemeKey(Theme))["glassTransparency"] = GlassTransparency;
        });
    }
    private void SaveSelectedInstance()
    {
        if (!_restoringConfiguration) _configuration.ChangeLauncher(root => SaveInstanceSelection(root));
    }
    private void SaveAccountSelection()
    {
        if (_restoringConfiguration) return;
        var accounts = JsonSerializer.SerializeToNode(Accounts.Select(account => account.Stored).ToArray(), AccountJson)!.AsArray();
        foreach (var unreadable in _unreadableAccounts) accounts.Add(unreadable?.DeepClone());
        _configuration.ChangeAccounts(root =>
        {
            root["accounts"] = accounts;
            root["currentAccountId"] = CurrentAccount?.Id.ToString("D");
            root["defaultAccountId"] = _defaultAccount?.Id.ToString("D");
            root["microsoftMode"] = MicrosoftMode;
            root["lastMicrosoftAccountId"] = _lastMicrosoftAccount?.Id.ToString("D");
            root["lastOfflineAccountId"] = _lastOfflineAccount?.Id.ToString("D");
        });
    }
    private void AccountChanged(object? sender, PropertyChangedEventArgs e) => SignalAccounts();
    private void PersistentAccountsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null) foreach (PreviewAccount account in e.OldItems)
        {
            account.PropertyChanged -= AccountChanged;
            CancelSkinRequest(account.Id);
            if (_accountAttempts.Remove(account.Id, out var attempt)) attempt.Cancellation.Cancel();
        }
        if (e.NewItems != null) foreach (PreviewAccount account in e.NewItems) account.PropertyChanged += AccountChanged;
        if (_lastMicrosoftAccount != null && !Accounts.Contains(_lastMicrosoftAccount)) _lastMicrosoftAccount = null;
        if (_lastOfflineAccount != null && !Accounts.Contains(_lastOfflineAccount)) _lastOfflineAccount = null;
        if (_defaultAccount != null && !Accounts.Contains(_defaultAccount)) _defaultAccount = null;
        if (_account != null && !Accounts.Contains(_account)) CurrentAccount = Accounts.FirstOrDefault(account => account.IsOnline == MicrosoftMode);
        SaveAccountSelection(); SignalAccounts();
    }
    private void ConfigurationChanged() => PostUi(() => { Changed(nameof(ConfigurationMessage)); Changed(nameof(HasConfigurationMessage)); });
    private void PostUi(Action action)
    {
        if (_lifetime.IsCancellationRequested) return;
        Application.Current.Dispatcher.InvokeAsync(() => { if (!_lifetime.IsCancellationRequested) action(); });
    }
    /// <summary>保存全局草稿；隔离方式仅切换读取目录，不迁移文件，写入或游戏任务进行时禁止切换。</summary>
    public async Task<bool> SaveGlobalSettingsAsync(PreviewSettings settings)
    {
        settings.GameDirectory = Infrastructure.Runtime.InstanceStore.NormalizeRoot(settings.GameDirectory);
        var changingIsolation = settings.VersionIsolation != SavedSettings.VersionIsolation;
        var changingRoot = !string.Equals(settings.GameDirectory, SavedSettings.GameDirectory, StringComparison.OrdinalIgnoreCase);
        if (changingIsolation && (IsBusy || Instances.Any(instance => instance.IsEditingContent)))
            throw new InvalidOperationException("请等待游戏和文件操作结束后再更改版本隔离。");
        if (changingIsolation) { _applyingIsolation = true; Changed(nameof(IsApplyingIsolation)); QueueChanges(PendingChanges.Availability); }
        try
        {
            _configuration.ChangeLauncher(root =>
            {
                var global = LauncherConfiguration.Object(root, "global");
                global["javaPath"] = settings.JavaPath; global["memoryMb"] = settings.MemoryMb;
                global["gameDirectory"] = settings.GameDirectory; global["jvmArguments"] = settings.JvmArguments;
                global["gcMode"] = settings.GcMode;
                global["automaticMemory"] = settings.AutomaticMemory; global["optimizeMemory"] = settings.OptimizeMemory;
                global["authlibInjectorPath"] = settings.AuthlibInjectorPath;
                global["versionIsolation"] = settings.VersionIsolation.ToString();
            });
            if (!await _configuration.FlushAsync()) return false;
            SavedSettings = settings.Copy();
            foreach (var instance in Instances) instance.IsolationMode = SavedSettings.VersionIsolation;
            if (changingRoot) await SelectRootAsync(settings.GameDirectory);
            if (changingIsolation)
                foreach (var instance in Instances) NotifyInstanceContentChanged(instance.Root, instance.Id);
            QueueChanges(PendingChanges.Settings | PendingChanges.Instances); return true;
        }
        finally { if (changingIsolation) { _applyingIsolation = false; Changed(nameof(IsApplyingIsolation)); QueueChanges(PendingChanges.Availability); } }
    }

    internal string ValidateOfflineProfile(string name, string uuidText, out Guid uuid, PreviewAccount? editing = null)
    {
        uuid = Guid.Empty;
        if (name.Length is < 3 or > 16 || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '_')))
            return "玩家名称请使用 3–16 位字母、数字或下划线。";
        if (Accounts.Any(other => other != editing && !other.IsOnline && other.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return "这个离线昵称已被其他账号使用。";

        uuidText = uuidText.Trim();
        if (uuidText.Length == 0 && editing == null)
            uuid = OfflineAccount.Create(name).Uuid;
        else if (!Guid.TryParseExact(uuidText, "D", out uuid) && !Guid.TryParseExact(uuidText, "N", out uuid))
            return "UUID 应为 32 位十六进制字符，可使用标准连字符格式。";
        if (uuid == Guid.Empty) return "UUID 不能为全零。";
        var id = uuid;
        if (editing?.Uuid != id && Accounts.Any(other => !other.IsOnline && other.Uuid == id))
            return "这个 UUID 已被其他离线账号使用。";
        return "";
    }

    public PreviewAccount AddOfflineAccount(string name, Guid uuid)
    {
        var account = new PreviewAccount(new StoredAccount { Type = "Offline", Name = name, Uuid = uuid });
        Accounts.Add(account); CurrentAccount = account;
        return account;
    }

    public async Task<bool> UpdateOfflineAccountAsync(PreviewAccount account, string name, Guid uuid)
    {
        if (!Accounts.Contains(account)) throw new InvalidOperationException("这个账号已被移除。");
        if (account.IsOnline) throw new InvalidOperationException("只能修改离线账号的游戏身份。");
        if (IsEditingBlocked || IsLoading || IsAuthenticating) throw new InvalidOperationException("请等待游戏或文件操作结束后再修改账号资料。");
        var error = ValidateOfflineProfile(name, uuid.ToString("D"), out _, account);
        if (error.Length > 0) throw new ArgumentException(error);
        var previousName = account.Name;
        var previousUuid = account.Uuid;
        account.UpdateOffline(name, uuid);
        SaveAccountSelection();
        SignalAccounts();
        if (await _configuration.FlushAsync()) return true;
        account.UpdateOffline(previousName, previousUuid);
        SaveAccountSelection();
        SignalAccounts();
        return false;
    }

    // 首屏只恢复当前角色。用户进入账号页时无需等待后台调度。
    private readonly TaskCompletionSource _otherAccountsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal void ResumeOtherAccounts() => _otherAccountsReady.TrySetResult();

    internal async Task RestoreAccountsAsync()
    {
        try { await Task.WhenAll(RestoreSessionsAsync(), RestoreSkinCacheAsync()); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { NotifyTask(Infrastructure.Runtime.RuntimeSupport.Error(error), true); }
    }

    private async Task RestoreSessionsAsync()
    {
        // 当前账号优先。切换到排队中的账号并点击启动时，启动任务也能直接发起或复用恢复请求。
        foreach (var account in Accounts.Where(a => a.IsOnline).OrderByDescending(a => a == CurrentAccount).ToArray())
        {
            if (account != CurrentAccount && !_otherAccountsReady.Task.IsCompleted)
                await _otherAccountsReady.Task.WaitAsync(_lifetime.Token);
            if (_lifetime.IsCancellationRequested) break;
            if (!Accounts.Contains(account) || account.IsValid) continue;
            var saved = account.IsMicrosoft ? account.Stored.ProtectedSession : account.Stored.ProtectedYggdrasil;
            if (saved.Length == 0) { account.MarkLoginFailure("需要重新登录"); continue; }
            if (!account.IsRestoring) continue;
            try { await RestoreAccountAsync(account); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Trace.TraceWarning("账号未恢复：{0}", error.GetType().Name);
            }
        }
    }

    private Task RestoreAccountAsync(PreviewAccount account) => account.IsMicrosoft
        ? AuthenticateMicrosoftAsync(account, false) : RestoreYggdrasilAccountAsync(account);

    private bool _validatingAccounts;
    /// <summary>进入账号页时静默校验一次：只处理超过半小时未验证的正版账号，不进入交互式设备码流程。</summary>
    public async Task ValidateAccountsAsync()
    {
        ResumeOtherAccounts();
        if (_validatingAccounts || IsAuthenticating || IsBusy) return;
        _validatingAccounts = true;
        try
        {
            foreach (var account in Accounts.Where(account => account.IsMicrosoft && account.Stored.ProtectedSession.Length > 0).ToArray())
            {
                if (_lifetime.IsCancellationRequested) break;
                if (!Accounts.Contains(account)) continue;
                if (account.Stored.LastAuthenticatedAt is { } verified && DateTimeOffset.UtcNow - verified < TimeSpan.FromMinutes(30)) continue;
                await AuthenticateMicrosoftAsync(account, false);
            }
        }
        finally { _validatingAccounts = false; }
    }
    private Task<YggdrasilSessionService.LoginResult> RestoreGameSessionAsync(PreviewAccount account) =>
        RestoreGameSessionAsync(account, _lifetime.Token);

    private static Task<YggdrasilSessionService.LoginResult> RestoreGameSessionAsync(PreviewAccount account, CancellationToken token) =>
        YggdrasilSessionService.RestoreAsync(account.Stored.YggdrasilServer, account.Stored.ProtectedYggdrasil,
            token, account.IsLittleSkin ? account.Uuid : null);

    private async Task RestoreYggdrasilAccountAsync(PreviewAccount account)
    {
        if (_accountAttempts.TryGetValue(account.Id, out var pending))
        {
            await pending.Completion.Task;
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _accountAttempts[account.Id] = (cancellation, completion);
        account.SetRestoring(true);
        try
        {
            var result = await RestoreGameSessionAsync(account, cancellation.Token);
            if (!Accounts.Contains(account) || cancellation.IsCancellationRequested) return;
            if (result.Account is { } runtime)
            {
                account.ApplyYggdrasil(runtime, result.Protected);
                SaveAccountSelection();
                _ = RefreshSkinAsync(account, true);
            }
            else if (result.RequiresLogin) account.MarkLoginFailure("需要重新登录");
            else account.MarkUnverified("暂时无法校验登录");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is HttpRequestException or IOException or System.Text.Json.JsonException)
        {
            Trace.TraceWarning("外置账号未恢复：{0}", error.GetType().Name);
            account.MarkUnverified("暂时无法校验登录");
        }
        catch (Exception error) when (error is InvalidOperationException or UriFormatException)
        {
            account.MarkLoginFailure("需要重新登录");
        }
        finally
        {
            if (_accountAttempts.TryGetValue(account.Id, out var active) && active.Completion == completion)
                _accountAttempts.Remove(account.Id);
            account.SetRestoring(false);
            completion.TrySetResult();
            SignalAccounts();
        }
    }

    /// <summary>交互式登录外置账号：账号名与密码只交给验证服务，不落到本地配置。</summary>
    public async Task<PreviewAccount> LoginYggdrasilAsync(string server, string username, string password)
    {
        if (IsAuthenticating) throw new InvalidOperationException("正在登录，请稍候。");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        BeginLogin("外置账号登录", "正在登录外置账号", cancellation);
        try
        {
            var result = await YggdrasilSessionService.LoginAsync(server, username, password, SelectYggdrasilProfileAsync, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (result.Account is not { } runtime) throw new InvalidOperationException("验证服务没有返回角色。");
            var target = Accounts.FirstOrDefault(account => account.IsYggdrasil && !account.IsLittleSkin && account.Uuid == runtime.Uuid && account.Stored.YggdrasilServer == runtime.ApiRoot.ToString().TrimEnd('/'));
            if (target == null) { target = new PreviewAccount(new StoredAccount { Type = "Yggdrasil", Name = runtime.Username, Uuid = runtime.Uuid }); Accounts.Add(target); }
            target.ApplyYggdrasil(runtime, result.Protected);
            CurrentAccount = target; SaveAccountSelection(); SignalAccounts();
            _ = RefreshSkinAsync(target, true);
            return target;
        }
        finally
        {
            EndLogin(); SignalAccounts();
        }
    }

    /// <summary>角色选择在界面线程弹框，取消时让核心的登录流程一起中止。</summary>
    private Task<Guid> SelectYggdrasilProfileAsync(IReadOnlyList<FMCore.Accounts.YggdrasilProfile> profiles, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        PostUi(() =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested) return;
                var selected = Presentation.Dialogs.YggdrasilProfileDialog.Ask(System.Windows.Application.Current?.MainWindow, profiles);
                if (selected is { } id) completion.TrySetResult(id);
                else completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception error) { completion.TrySetException(error); }
        });
        return completion.Task.WaitAsync(cancellationToken);
    }

    private CancellationTokenSource? _interactiveLogin;
    private string _loginTitle = "";
    public string LoginTitle { get => _loginTitle; private set => Set(ref _loginTitle, value); }

    private void BeginLogin(string title, string progress, CancellationTokenSource cancellation)
    {
        _interactiveLogin = cancellation;
        LoginTitle = title; LoginProgress = progress; LoginError = "";
        LoginCode = ""; LoginUri = null; LoginHint = "";
        IsAuthenticating = true;
    }

    private void EndLogin()
    {
        _interactiveLogin = null;
        IsAuthenticating = false;
        LoginCode = ""; LoginUri = null; LoginHint = ""; LoginProgress = "";
    }

    public void CancelLogin() => _interactiveLogin?.Cancel();
    public Task LoginMicrosoftAsync() => AuthenticateMicrosoftAsync(null, true);

    public Task ReloginAsync(PreviewAccount? account) => account switch
    {
        { IsLittleSkin: true, IsRestoring: false } => LoginLittleSkinAsync(account),
        { IsMicrosoft: true, IsRestoring: false } => AuthenticateMicrosoftAsync(account, true),
        _ => Task.CompletedTask
    };

    private async Task AuthenticateMicrosoftAsync(PreviewAccount? existing, bool interactive)
    {
        if (interactive && IsAuthenticating) return;
        var attemptId = existing?.Id ?? Guid.NewGuid();
        if (_accountAttempts.TryGetValue(attemptId, out var pending))
        {
            if (!interactive) await pending.Completion.Task;
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _accountAttempts[attemptId] = (cancellation, completion);
        if (interactive) BeginLogin("Microsoft 授权", "正在恢复 Microsoft 授权", cancellation);
        existing?.SetRestoring(true);
        try
        {
            var result = await MicrosoftSessionService.AuthenticateAsync(existing?.Stored.ProtectedSession ?? "", interactive,
                code => PostUi(() => PresentLoginCode(code)),
                progress => { if (interactive) PostUi(() => LoginProgress = progress); },
                encrypted => { if (existing != null && !interactive) PostUi(() => { if (Accounts.Contains(existing)) { existing.Stored.ProtectedSession = encrypted; SaveAccountSelection(); } }); },
                cancellation.Token);
            if (existing != null && !Accounts.Contains(existing)) return;
            if (result.Account == null) { existing?.MarkLoginFailure("需要重新登录"); return; }
            if (existing != null && existing.Uuid != Guid.Empty && existing.Uuid != result.Account.Uuid)
                throw new InvalidOperationException("登录的账户与所选账户不一致。");
            var target = existing ?? Accounts.FirstOrDefault(account => account.IsMicrosoft && account.Uuid == result.Account.Uuid);
            if (target == null) { target = new PreviewAccount(new StoredAccount { Type = "Microsoft", Name = result.Account.Username, Uuid = result.Account.Uuid }); Accounts.Add(target); }
            target.ApplyMicrosoft(result.Account, result.ProtectedSession);
            if (interactive) { CurrentAccount = target; LoginProgress = NotifyResult("Microsoft 登录成功"); }
            SaveAccountSelection();
            _ = RefreshSkinAsync(target, true);
        }
        catch (OperationCanceledException)
        { existing?.MarkLoginFailure("需要重新登录"); if (interactive) LoginError = "登录已取消。"; }
        catch (Exception error)
        {
            Trace.TraceWarning("Microsoft 会话未恢复：{0}", error.GetType().Name);
            // 只有明确拒绝（缓存不可解密、账号不一致）才清登录态；网络与服务端临时故障保留令牌，下次再校验。
            var rejected = error is CryptographicException or FormatException or InvalidOperationException;
            var message = rejected
                ? error is InvalidOperationException ? "登录的账户与所选账户不一致，请重新登录。" : "授权缓存无法解密，请重新登录。"
                : error is HttpRequestException ? "无法连接认证服务，请检查网络后重试。"
                : "认证服务暂时不可用，请稍后重试。";
            if (rejected) existing?.MarkLoginFailure(message);
            else existing?.MarkUnverified("暂时无法校验登录");
            if (interactive)
            {
                var report = await ReportErrorAsync(error, "Microsoft 登录", LoginProgress);
                LoginError = report.Summary;
            }
            else Log("验证 Microsoft 账号失败：" + SanitizeError(error.ToString()));
        }
        finally
        {
            if (_accountAttempts.TryGetValue(attemptId, out var active) && active.Completion == completion)
                _accountAttempts.Remove(attemptId);
            completion.TrySetResult();
            existing?.SetRestoring(false);
            if (interactive) EndLogin();
            SignalAccounts();
        }
    }

    /// <summary>设备码一到手就复制并拉起 Edge，用户只需要在浏览器里粘贴一次。</summary>
    private void PresentLoginCode(MicrosoftLoginCode code)
    {
        LoginCode = code.UserCode;
        LoginUri = code.VerificationUri;
        var copied = false;
        try { Clipboard.SetText(code.UserCode); copied = true; }
        catch (ExternalException) { }
        catch (InvalidOperationException) { }
        var opened = OpenVerification(LoginUri);
        LoginHint = (copied, opened) switch
        {
            (true, true) => "授权代码已复制，并已在 Edge 中打开授权页面，直接粘贴即可。",
            (true, false) => "授权代码已复制，请手动打开授权页面后粘贴。",
            (false, true) => "已在 Edge 中打开授权页面，请复制下方代码后粘贴。",
            _ => "请手动复制下方代码，并在浏览器中打开授权页面。"
        };
    }
    /// <summary>优先用 Edge 打开授权页；系统没有 Edge 或协议未注册时退回默认浏览器。</summary>
    private static bool OpenVerification(Uri? uri)
    {
        if (uri is not { Scheme: "https" } target) return false;
        foreach (var start in new[]
        {
            new ProcessStartInfo("microsoft-edge:" + target.AbsoluteUri) { UseShellExecute = true },
            new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true }
        })
        {
            try { Process.Start(start); return true; }
            catch (Win32Exception) { }
            catch (InvalidOperationException) { }
        }
        return false;
    }
    private void DisposePersistence()
    {
        _lifetime.Cancel();
        _configuration.StatusChanged -= ConfigurationChanged;
        Accounts.CollectionChanged -= PersistentAccountsChanged;
        foreach (var account in Accounts) account.PropertyChanged -= AccountChanged;
        foreach (var attempt in _accountAttempts.Values.ToArray()) attempt.Cancellation.Cancel();
    }
}
