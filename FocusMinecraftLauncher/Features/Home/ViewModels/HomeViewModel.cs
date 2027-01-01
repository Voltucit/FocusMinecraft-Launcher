using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Collections.Specialized;
using FocusMinecraftLauncher.Features.Home.ViewModels.Instances;
using System.Diagnostics;
using System.Windows.Input;
using FocusMinecraftLauncher.Features.Accounts.ViewModels;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Navigation;
using FocusMinecraftLauncher.Preview;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Infrastructure.Content;

namespace FocusMinecraftLauncher.Features.Home.ViewModels;

/// <summary>组织主页的身份来源、原生菜单与实例选择；共享账号与持久化选择，皮肤、资讯和游戏流程保留现有接入边界。</summary>
public sealed class HomeViewModel : ObservableObject, IDisposable
{
    private readonly Action<bool>? _addAccount;
    private readonly Action? _renameOffline;
    private PreviewAccount[] _menuAccounts = [];
    private string[] _menuAccountNames = [];
    private bool _menuMode;
    private string _notice = "";
    private bool _selecting, _compactHeight, _infoNarrow, _narrowHome;
    private double _launchPanelWidth = 360;
    private double _panelWidth = 328;
    private bool _managing;
    private InstanceWorkspaceViewModel? _workspace;
    private readonly Dictionary<string,InstanceWorkspaceViewModel> _workspaces=[];
    public PreviewSession Session { get; }
    private InstanceSelectionViewModel? _instanceSelection;
    public InstanceSelectionViewModel InstanceSelection => _instanceSelection ??= new(Session, () =>
    {
        IsSelectingInstance = false;
        IsManagingInstance = false;
    });
    public ObservableCollection<AccountMenuEntry> AccountMenu { get; } = [];
    public ObservableCollection<HomeNewsItem> News { get; } = [];
    private readonly CancellationTokenSource _contentLifetime=new();
    public ObservableCollection<HomeNewsItem> LauncherUpdates { get; }=[];
    private bool _newsLoaded, _newsLoading, _launcherUpdatesLoaded, _launcherUpdatesLoading;
    public string LauncherUpdatesStateText {get;private set;}="正在读取启动器更新记录";
    public bool ShowHomeUpdates => Session.ShowLauncherUpdates || Session.ShowGameUpdates;
    public UiCommand OpenLauncherUpdates {get;}
    public string NewsStateText { get; private set; } = "正在加载资讯";
    public string Notice { get => _notice; private set => Set(ref _notice, value); }
    public bool IsSelectingInstance { get => _selecting; set {if(Set(ref _selecting,value))HomeVisibilityChanged();} }
    public bool IsManagingInstance { get=>_managing;private set {if(Set(ref _managing,value))HomeVisibilityChanged();} }
    public bool IsHome=>!IsSelectingInstance&&!IsManagingInstance;
    // 从其他布局拖入皮肤包时，只在主页预览，点击完成后才持久化选择。
    private bool _previewCustomHome;
    internal bool PreviewCustomHome
    {
        get => _previewCustomHome;
        set { if (Set(ref _previewCustomHome, value)) HomeVisibilityChanged(); }
    }
    internal bool CustomHomeFailed { get; private set; }
    private HomeLayout VisibleLayout => CustomHomeFailed ? HomeLayout.Classic :
        PreviewCustomHome || Session.AutomaticHomePlan != null ? HomeLayout.Custom : Session.HomeLayout;

    // 故障回退只改变当前视图，磁盘中的布局和用户的主页选择均保持不变。
    internal void FallbackHome(Exception error)
    {
        Trace.TraceWarning("自定义主页加载失败：{0}", error);
        if (CustomHomeFailed) return;
        CustomHomeFailed = true;
        Session.HomeEditorActive = false;
        _previewCustomHome = false;
        Notice = Session.NotifyResult("自定义主页加载失败，已临时显示经典主页。原配置已保留，可在设置中重新编辑。", true);
        HomeVisibilityChanged();
        LoadSelectedUpdates();
    }

    internal void RetryCustomHome()
    {
        if (!CustomHomeFailed) return;
        CustomHomeFailed = false;
        Notice = "";
        HomeVisibilityChanged();
    }
    public bool ShowPageSurface => !IsHome || VisibleLayout == HomeLayout.Classic;
    public bool IsClassicHome => IsHome && VisibleLayout == HomeLayout.Classic;
    public bool IsMinimalHome => IsHome && VisibleLayout == HomeLayout.Minimal;
    public bool IsCustomHome => IsHome && VisibleLayout == HomeLayout.Custom;
    public bool IsCenteredHome => IsHome && VisibleLayout == HomeLayout.Centered;
    public InstanceWorkspaceViewModel? Workspace { get=>_workspace;private set=>Set(ref _workspace,value); }
    public bool IsCompactHeight { get => _compactHeight; set { if (Set(ref _compactHeight, value)) { Changed(nameof(AvatarSize)); Changed(nameof(SimpleAvatarSize)); Changed(nameof(CenteredFeedbackHeight)); } } }
    public bool IsNarrowHome { get => _narrowHome; set { if (Set(ref _narrowHome, value)) Changed(nameof(SimpleAvatarSize)); } }
    public double LaunchPanelWidth { get => _launchPanelWidth; set => Set(ref _launchPanelWidth, value); }
    public double SimpleAvatarSize => IsCompactHeight || IsNarrowHome ? 64 : 96;
    public double CenteredFeedbackHeight => IsCompactHeight ? 40 : 96;
    public bool IsInfoNarrow { get => _infoNarrow; set => Set(ref _infoNarrow, value); }
    public double PanelWidth { get => _panelWidth; set => Set(ref _panelWidth, value); }
    public double AvatarSize => IsCompactHeight ? (Session.IsLaunching ? 48 : 64) : 96;
    public bool CanChangeIdentity => !Session.IsEditingBlocked && !Session.IsLoading && !Session.IsAuthenticating;
    public bool HasCurrentAccount => Session.CurrentAccount != null;
    public PreviewInstance? DisplayInstance => Session.DisplayInstance;
    public bool HasInstance => DisplayInstance != null;
    public bool CanBrowseInstances => !Session.IsEditingBlocked && !Session.IsAuthenticating
        && (!Session.IsLoading || Session.DisplayInstances.Count != 0);
    public bool NeedsLogin => Session.CurrentAccount is { CanRelogin: true, IsValid: false, IsRestoring: false };
    public string PlayerName => Session.CurrentAccount?.Name ?? (Session.MicrosoftMode ? "添加正版账号" : "创建离线账号");
    public string WelcomeText => Session.CurrentAccount is { } account ? "欢迎回来，" + account.Name : "欢迎使用";
    public string AccountState => Session.CurrentAccount?.CanRelogin == true && !Session.CurrentAccount.IsValid ? Session.CurrentAccount.LoginState : "";
    public string AddAccountText => Session.MicrosoftMode ? "添加正版账号" : "创建离线账号";
    public string PrimaryText => ShowTask
        ? LaunchStage=="已启动" ? "已启动" : LaunchStage.Contains("检查") ? "正在检查" : LaunchStage.Contains("补全") ? "正在补全" : LaunchStage.Contains("启动") ? "正在启动" : "正在准备"
        : !HasInstance ? "安装游戏" : !HasCurrentAccount ? "添加账号" : NeedsLogin ? "重新登录" : "开始游戏";
    public string TargetVersion => DisplayInstance is not { } instance ? "未选择版本"
        : string.IsNullOrWhiteSpace(instance.Loader) || instance.Loader == "原版" ? instance.Version : instance.Version + " / " + instance.ComponentsText;
    public string LaunchSubtitle => HasInstance ? InstanceName : TargetVersion;
    public string LaunchButtonHint => HasInstance ? InstanceName + "\n" + TargetVersion : TargetVersion;
    public string LaunchButtonName => PrimaryText + "，" + LaunchSubtitle;
    public bool ShowAddAccountGuide => !HasCurrentAccount && !HasInstance && CanChangeIdentity;
    public string InstanceName => DisplayInstance?.Name ?? "尚未选择游戏版本";
    public string InstanceVersion => DisplayInstance?.VersionText ?? "";
    public string InstanceLoader => DisplayInstance?.Loader ?? "";
    public bool ShowTask => Session.IsLaunching;
    public string LaunchHint => ShowTask ? "" : Session.IsLoading ? "正在读取游戏" : Session.InstanceError.Length > 0 ? "游戏暂不可用" : !HasCurrentAccount ? "请先添加账号" : NeedsLogin ? "请重新登录后启动" : Session.IsBusy ? "正在处理任务" : IsClassicHome && HasInstance ? "" : "";
    public string LaunchStage => Session.LaunchTask?.Stage ?? "";
    public string LaunchError => Session.LaunchTask?.Error ?? "";
    public string InstanceSettingsHint => HasInstance ? "管理当前游戏" : "请先选择游戏版本";
    public bool CanOpenInstanceSettings => HasInstance && CanChangeIdentity;
    public UiCommand Accounts { get; }
    public UiCommand AddAccount { get; }
    public UiCommand Relogin { get; }
    public UiCommand UseAccount { get; }
    public UiCommand OpenInstances { get; }
    public UiCommand OpenInstanceSettings { get; }
    public UiCommand ReturnHome { get; }
    public UiCommand InstallGame { get; }
    public UiCommand Primary { get; }
    public UiCommand OpenNews { get; }
    public AccountActionsViewModel? AccountActions { get; private set; }
    public UiCommand OpenNewsItem { get; }
    public string LocalSkinStatus => AccountActions?.LocalSkinStatus ?? "";
    public string SkinStatus => Session.CurrentAccount?.SkinMessage ?? "";
    public HomeViewModel(PreviewSession session, Action<bool>? addAccount = null, Action? renameOffline = null)
    {
        Session = session; _addAccount = addAccount;_renameOffline=renameOffline;
        Accounts = new(_ => session.Navigate(MainPage.Accounts));
        AddAccount = new(_ => OpenAccountEditor(), _ => CanChangeIdentity);
        Relogin = new(async _ => { session.Navigate(MainPage.Accounts); await session.ReloginAsync(session.CurrentAccount); }, _ => CanChangeIdentity && NeedsLogin);
        UseAccount = new(p =>
        {
            var account = (PreviewAccount)p!;
            var changed = session.CurrentAccount != account;
            session.CurrentAccount = account;
            account.Refresh();
            Notice = "";
            if (changed && session.CurrentAccount == account) session.NotifyTask($"已切换到 {account.Name}。", false);
        }, p => p is PreviewAccount a && session.Accounts.Contains(a) && CanChangeIdentity);
        OpenInstances = new(_ => { InstanceSelection.Open(); IsManagingInstance=false; IsSelectingInstance = true; }, _ => CanBrowseInstances);
        ReturnHome = new(_ => { IsSelectingInstance=false;IsManagingInstance=false; });
        OpenInstanceSettings=new(_=>OpenWorkspace(),_=>CanOpenInstanceSettings);
        InstallGame = new(_ => session.OpenVersions(), _ => CanChangeIdentity);
        Primary = new(_ =>
        {
            if (!HasInstance) session.OpenVersions();
            else if (NeedsLogin) Relogin.Execute(null);
            else if (!HasCurrentAccount) OpenAccountEditor();
            else session.Launch.Execute(null);
        }, _ => CanChangeIdentity && (!HasInstance || !HasCurrentAccount || NeedsLogin || session.CanLaunch));
        OpenNews = new(_ => OpenExternal("https://www.minecraft.net/en-us/updates"));
        OpenLauncherUpdates = new(_=>OpenExternal("https://github.com/Voltucit/FocusMinecraft-Launcher/releases"));
        OpenNewsItem = new(p => { if (p is HomeNewsItem { HasTarget: true } item) OpenExternal(item.Target!.AbsoluteUri); }, p => p is HomeNewsItem { HasTarget: true });
        session.PropertyChanged += SessionChanged;
        session.Accounts.CollectionChanged += AccountsChanged;
        ObserveLaunch();
        UpdateAccountMenu();
        if (session.HomeLayout == HomeLayout.Custom && session.HomeLayoutReadError is { } error)
            FallbackHome(error);
        UpdateAccountActions();
    }

    private void UpdateAccountActions()
    {
        var account = Session.CurrentAccount;
        if (ReferenceEquals(AccountActions?.Account, account)) return;
        AccountActions = account == null ? null : new(Session, account,
            () => CanChangeIdentity && ReferenceEquals(Session.CurrentAccount, account),
            () => _renameOffline?.Invoke(), (message, error) =>
            {
                if (!ReferenceEquals(Session.CurrentAccount, account)) return;
                if (IsClassicHome) Notice = message;
                Session.NotifyTask(message, error);
            });
        Changed(nameof(AccountActions));
        AccountActions?.EnsureCapesLoaded();
    }

    /// <summary>按实例缓存子页草稿；重新载入后的新实例对象不会误用旧上下文。</summary>
    private void OpenWorkspace()
    {
        if(Session.CurrentInstance is not {} instance)return;
        if(!_workspaces.TryGetValue(Infrastructure.Runtime.InstanceStore.Key(instance.Root,instance.Id),out var workspace)||!ReferenceEquals(workspace.Instance,instance))
        {
            workspace?.Dispose();workspace=new(Session,instance,()=>ReturnHome.Execute(null));_workspaces[Infrastructure.Runtime.InstanceStore.Key(instance.Root,instance.Id)]=workspace;
        }
        Workspace=workspace;IsSelectingInstance=false;IsManagingInstance=true;
    }
    private void AccountsChanged(object? sender,NotifyCollectionChangedEventArgs e)=>UpdateAccountMenu();
    public void Dispose()
    {
        _contentLifetime.Cancel();_contentLifetime.Dispose();
        Session.PropertyChanged-=SessionChanged;Session.Accounts.CollectionChanged-=AccountsChanged;
        if (_observedLaunch != null) _observedLaunch.PropertyChanged -= LaunchProgressChanged;
        _instanceSelection?.Dispose();
        foreach(var workspace in _workspaces.Values)workspace.Dispose();_workspaces.Clear();
    }
    private void OpenAccountEditor()
    {
        if (_addAccount != null) _addAccount(Session.MicrosoftMode);
        else { Session.Navigate(MainPage.Accounts); Notice = "请在账号页添加身份。"; }
    }
    private PreviewTask? _observedLaunch;
    private void ObserveLaunch()
    {
        if (ReferenceEquals(_observedLaunch, Session.LaunchTask)) return;
        if (_observedLaunch != null) _observedLaunch.PropertyChanged -= LaunchProgressChanged;
        _observedLaunch = Session.LaunchTask;
        if (_observedLaunch != null) _observedLaunch.PropertyChanged += LaunchProgressChanged;
    }

    private void LaunchProgressChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != nameof(PreviewTask.Stage)) return;
        Changed(nameof(LaunchStage));
        Changed(nameof(PrimaryText));
        Changed(nameof(LaunchButtonName));
    }

    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PreviewSession.ShowLauncherUpdates) or nameof(PreviewSession.ShowGameUpdates))
            Changed(nameof(ShowHomeUpdates));
        if (e.PropertyName is nameof(PreviewSession.ShowLauncherUpdates) or nameof(PreviewSession.ShowGameUpdates)
            or nameof(PreviewSession.HomeLayout) or nameof(PreviewSession.HomeTiles) or nameof(PreviewSession.AutomaticHomePlan)) LoadSelectedUpdates();
        if (e.PropertyName == nameof(PreviewSession.CurrentAccount)) UpdateAccountActions();
        if (e.PropertyName == nameof(PreviewSession.HomeLayout))
        {
            if (Session.HomeLayout == HomeLayout.Custom && Session.HomeLayoutReadError is { } error)
                FallbackHome(error);
            else RetryCustomHome();
            PreviewCustomHome = false;
            IsSelectingInstance = false;
            IsManagingInstance = false;
        }
        switch (e.PropertyName)
        {
            case nameof(PreviewSession.HomeLayout):
                HomeVisibilityChanged();
                break;
            case nameof(PreviewSession.Accounts):
                UpdateAccountMenu();
                Changed(nameof(HasCurrentAccount)); Changed(nameof(NeedsLogin)); Changed(nameof(PlayerName));
                Changed(nameof(WelcomeText)); Changed(nameof(AccountState)); Changed(nameof(AddAccountText));
                Changed(nameof(LocalSkinStatus)); Changed(nameof(SkinStatus));
                Changed(nameof(ShowAddAccountGuide)); Changed(nameof(LaunchHint));
                Changed(nameof(PrimaryText)); Changed(nameof(LaunchButtonName));
                break;
            case nameof(PreviewSession.DisplayInstances):
            case nameof(PreviewSession.DisplayInstance):
                Changed(nameof(DisplayInstance)); Changed(nameof(HasInstance)); Changed(nameof(InstanceName));
                Changed(nameof(InstanceVersion)); Changed(nameof(InstanceLoader)); Changed(nameof(InstanceSettingsHint));
                Changed(nameof(TargetVersion)); Changed(nameof(LaunchSubtitle)); Changed(nameof(LaunchButtonHint));
                Changed(nameof(PrimaryText)); Changed(nameof(LaunchButtonName)); Changed(nameof(LaunchHint));
                Changed(nameof(ShowAddAccountGuide)); Changed(nameof(CanOpenInstanceSettings)); Changed(nameof(CanBrowseInstances));
                break;
            case nameof(PreviewSession.LaunchTask):
                ObserveLaunch();
                Changed(nameof(LaunchStage)); Changed(nameof(LaunchError));
                break;
            case nameof(PreviewSession.IsLaunching):
                Changed(nameof(ShowTask)); Changed(nameof(AvatarSize)); Changed(nameof(LaunchError));
                Changed(nameof(PrimaryText)); Changed(nameof(LaunchButtonName)); Changed(nameof(LaunchHint));
                break;
            case nameof(PreviewSession.IsEditingBlocked):
            case nameof(PreviewSession.IsLoading):
            case nameof(PreviewSession.IsAuthenticating):
                Changed(nameof(CanChangeIdentity)); Changed(nameof(CanBrowseInstances));
                Changed(nameof(CanOpenInstanceSettings)); Changed(nameof(ShowAddAccountGuide)); Changed(nameof(LaunchHint));
                break;
            case nameof(PreviewSession.IsBusy):
            case nameof(PreviewSession.InstanceError):
                Changed(nameof(LaunchHint));
                break;
        }
    }
    private void HomeVisibilityChanged()
    {
        Changed(nameof(IsHome)); Changed(nameof(ShowPageSurface)); Changed(nameof(IsClassicHome)); Changed(nameof(IsMinimalHome)); Changed(nameof(IsCenteredHome)); Changed(nameof(IsCustomHome));
    }
    /// <summary>只在来源或账号列表改变时重建菜单，任务进度通知不会打断菜单键盘选择。</summary>
    private void UpdateAccountMenu()
    {
        if (AccountMenu.Count > 0 && _menuMode == Session.MicrosoftMode && _menuAccounts.Length == Session.Accounts.Count)
        {
            var unchanged = true;
            for (var i = 0; i < _menuAccounts.Length; i++)
                if (_menuAccounts[i] != Session.Accounts[i] || _menuAccountNames[i] != Session.Accounts[i].Name)
                { unchanged = false; break; }
            if (unchanged) return;
        }
        var accounts = Session.Accounts.ToArray();
        _menuMode = Session.MicrosoftMode; _menuAccounts = accounts;
        _menuAccountNames=accounts.Select(account=>account.Name).ToArray();
        AccountMenu.Clear();
        if (accounts.Length == 0) AccountMenu.Add(new("没有可用账号", null, IsPlaceholder: true));
        foreach (var account in accounts) AccountMenu.Add(new(account.IsMicrosoft ? account.Name : $"{account.Name}（{account.KindLabel}）", UseAccount, account, account));
        AccountMenu.Add(new("", null, IsSeparator: true));
        AccountMenu.Add(new(AddAccountText, AddAccount));
        AccountMenu.Add(new("管理账号", Accounts));
    }
    private bool _contentReady;
    internal void StartContentLoading()
    {
        _contentReady = true;
        LoadSelectedUpdates();
    }

    /// <summary>只在对应记录被选中后读取；已读取内容保持原对象，不因切换显示而丢失展开状态。</summary>
    private void LoadSelectedUpdates()
    {
        if (!_contentReady || _contentLifetime.IsCancellationRequested) return;
        if (VisibleLayout is HomeLayout.Minimal or HomeLayout.Centered) return;
        var auto = Session.AutomaticHomePlan;
        var standard = auto?.Tiles ?? Session.HomeTiles;
        var small = auto == null ? Session.SmallHome : auto.Small;
        var large = auto == null ? Session.LargeHome : auto.Large;
        var tiles = VisibleLayout == HomeLayout.Custom ? HomeTileLayout.Flatten(
            standard.Concat(small?.Tiles ?? []).Concat(large?.Tiles ?? [])) : null;
        if (tiles?.Any(t => t.Kind == HomeTileKind.LauncherNews) ?? Session.ShowLauncherUpdates) _ = LoadLauncherUpdatesAsync();
        if (tiles?.Any(t => t.Kind == HomeTileKind.GameNews) ?? Session.ShowGameUpdates) _ = LoadNewsAsync();
    }
    private async Task LoadNewsAsync()
    {
        if (_newsLoaded || _newsLoading || _contentLifetime.IsCancellationRequested) return;
        _newsLoading = true;
        NewsStateText = "正在加载游戏更新记录"; Changed(nameof(NewsStateText));
        try
        {
            var entries=await HomeContentService.GameUpdatesAsync(_contentLifetime.Token);
            News.Clear();foreach(var entry in entries){var item=ContentItem(entry);News.Add(item);_ = LoadCoverAsync(item,entry.Image);}
            NewsStateText=News.Count==0?"暂无游戏更新":"";
            _newsLoaded = true;
        }
        catch(OperationCanceledException) when(_contentLifetime.IsCancellationRequested){return;}
        catch(Exception error){NewsStateText="游戏更新加载失败，可查看官方更新。";Session.Log("游戏更新："+Infrastructure.Runtime.RuntimeSupport.Error(error));}
        finally { _newsLoading = false; Changed(nameof(NewsStateText)); }
    }
    private async Task LoadLauncherUpdatesAsync()
    {
        if (_launcherUpdatesLoaded || _launcherUpdatesLoading || _contentLifetime.IsCancellationRequested) return;
        _launcherUpdatesLoading = true;
        LauncherUpdatesStateText = "正在读取启动器更新记录"; Changed(nameof(LauncherUpdatesStateText));
        try
        {
            var entries=await HomeContentService.ReleasesAsync(_contentLifetime.Token);
            LauncherUpdates.Clear();foreach(var entry in entries)LauncherUpdates.Add(ContentItem(entry));
            LauncherUpdatesStateText=LauncherUpdates.Count==0?"暂无启动器更新记录":"";
            _launcherUpdatesLoaded = true;
        }
        catch(OperationCanceledException) when(_contentLifetime.IsCancellationRequested){return;}
        catch(Exception error){LauncherUpdatesStateText="启动器更新记录加载失败，可查看发布记录。";Session.Log("启动器更新记录："+Infrastructure.Runtime.RuntimeSupport.Error(error));}
        finally { _launcherUpdatesLoading = false; Changed(nameof(LauncherUpdatesStateText)); }
    }
    private HomeNewsItem ContentItem(HomeContentEntry entry)=>new()
    {Title=entry.Title,Summary=entry.Summary,Updated=entry.Date,Target=entry.Target,Detail=entry.Detail,RequestCancellation=_contentLifetime.Token};
    private async Task LoadCoverAsync(HomeNewsItem item,string? image)
    {
        var cover=await Features.Downloads.Models.RemoteArtwork.LoadAsync(image,_contentLifetime.Token);
        if(!_contentLifetime.IsCancellationRequested)item.Cover=cover;
    }
    private void OpenExternal(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        { Notice = Session.NotifyResult("无法打开浏览器，请检查系统默认浏览器设置。", true); }
    }
}

public sealed record AccountMenuEntry(string Title, ICommand? Command, object? Parameter = null, PreviewAccount? Account = null, bool IsSeparator = false, bool IsPlaceholder = false)
{
    public bool IsAccount => Account != null;
}

/// <summary>显示真实发布内容；官方更新详情在展开时读取，失败保留摘要供用户继续操作。</summary>
public sealed class HomeNewsItem : ObservableObject
{
    private bool _expanded,_bodyLoaded,_loading;
    private string _summary="",_bodyState="";
    private System.Windows.Media.ImageSource? _cover;
    public string Title {get;init;}="";
    public string Summary {get=>_summary;set=>Set(ref _summary,value);}
    public string Updated {get;init;}="";
    public System.Windows.Media.ImageSource? Cover {get=>_cover;set=>Set(ref _cover,value);}
    public Uri? Target {get;init;}
    public Uri? Detail {get;init;}
    public CancellationToken RequestCancellation {get;init;}
    public string BodyState {get=>_bodyState;private set=>Set(ref _bodyState,value);}
    public bool HasTarget=>Target!=null&&HomeContentService.AllowedTarget(Target.AbsoluteUri)!=null;
    public bool IsExpanded {get=>_expanded;set {if(Set(ref _expanded,value)&&value)_ = LoadBodyAsync();}}
    private async Task LoadBodyAsync()
    {
        if(Detail==null||_bodyLoaded||_loading||RequestCancellation.IsCancellationRequested)return;
        _loading=true;BodyState="正在读取更新内容";
        try
        {
            var body=await HomeContentService.UpdateBodyAsync(Detail,RequestCancellation);
            if(body.Length>0)Summary=body;
            _bodyLoaded=true;BodyState=body.Length>0?"":"官方未提供详细内容。";
        }
        catch(OperationCanceledException) when(RequestCancellation.IsCancellationRequested){ }
        catch(Exception){BodyState="更新详情读取失败，收起后可重新展开重试。";}
        finally{_loading=false;}
    }
}
