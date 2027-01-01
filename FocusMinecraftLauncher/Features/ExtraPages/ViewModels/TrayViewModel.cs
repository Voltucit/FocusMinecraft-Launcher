using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Downloads.Models;
using FocusMinecraftLauncher.Navigation;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Features.ExtraPages.ViewModels;

/// <summary>只投影现有会话；不创建核心、账号服务或新的启动/下载任务。</summary>
public sealed class TrayViewModel : ObservableObject, IDisposable
{
    public PreviewSession Session { get; }
    internal event Action<DownloadNotification>? Feedback;
    public PreviewInstance? CurrentGame => Session.CurrentInstance;
    public bool HasCurrentGame => CurrentGame != null;
    public ObservableCollection<PreviewInstance> QuickGames { get; } = [];
    public bool HasQuickGames => QuickGames.Count > 0 && !Session.IsEditingBlocked;
    public string QuickGamesTitle { get; private set; } = "快速切换";

    private enum Picker { None, Accounts, Games, Tasks }
    private Picker _picker;
    private string _search = "";
    public sealed record Choice(object Value, bool IsCurrent);
    public IReadOnlyList<Choice> Choices { get; private set; } = [];
    public bool IsPicking => _picker != Picker.None;
    public bool PickingAccounts => _picker == Picker.Accounts;
    public bool ShowingTasks => _picker == Picker.Tasks;
    public string PickerTitle => ShowingTasks ? "任务" : PickingAccounts ? "切换账号" : "切换版本";
    public string SearchHint => PickingAccounts ? "搜索玩家名称" : "搜索名称、版本或加载器";
    public int ChoiceCount { get; private set; }
    public bool ShowSearch => _picker == Picker.Games || PickingAccounts && (ChoiceCount > 5 || _search.Length > 0);
    public string EmptyText => !IsPicking || ShowingTasks || Choices.Count != 0 ? ""
        : ChoiceCount == 0 ? PickingAccounts ? "还没有账号" : "当前目录中没有游戏版本"
        : PickingAccounts ? "没有匹配的账号" : "没有匹配的版本";
    public string Search
    {
        get => _search;
        set { if (Set(ref _search, value)) UpdateChoices(); }
    }
    private bool CanSwitch => !Session.IsEditingBlocked && !Session.IsLoading && !Session.IsAuthenticating;

    private bool Running { get; set; }
    public string RuntimeStatus => Running ? "游戏运行中" : Session.IsLaunching ? "正在启动游戏"
        : Session.IsLoading ? "正在读取游戏" : SummaryTask?.IsActive == true ? "正在处理任务" : "";
    public string LaunchText => Running ? "游戏运行中" : Session.IsLaunching ? "正在启动" : "启动游戏";
    private string _folderError = "";
    public string LaunchHint => _folderError.Length > 0 ? _folderError : Session.IsLoading ? "正在读取游戏"
        : !HasCurrentGame ? Session.HasInstances ? "请选择游戏版本" : "请在完整启动器中安装游戏"
        : Session.CurrentAccount == null ? "请在完整启动器中添加账号"
        : Session.CurrentAccount.IsRestoring ? "正在恢复登录"
        : !Session.CurrentAccount.IsValid ? "请在完整启动器中重新登录"
        : Session.InstanceError.Length > 0 ? Session.InstanceError
        : !Running && !Session.IsLaunching && Session.IsBusy ? "等待当前任务结束后即可启动" : "";
    public IReadOnlyList<PreviewTask> PanelTasks { get; private set; } = [];
    public PreviewTask? SummaryTask => PanelTasks.FirstOrDefault();
    public bool HasSummaryTask => PanelTasks.Count != 0;
    private int FailureCount { get; set; }
    public bool HasFailures => FailureCount > 0;
    public string TaskEntryText => HasFailures ? $"任务（{FailureCount} 项失败）"
        : PanelTasks.Count > 1 ? $"查看任务（{PanelTasks.Count}）" : "查看任务";
    public string TaskDetail => SummaryTask is not { } task ? "" : task.State == "失败" ? task.Error : task.Stage;
    public string TransferText => SummaryTask is not { } task ? "" : string.Join("  ", new[] { task.DownloadLabel, task.Speed }.Where(text => text.Length > 0));
    public UiCommand LaunchGame { get; }
    public UiCommand PickAccounts { get; }
    public UiCommand PickGames { get; }
    public UiCommand Choose { get; }
    public UiCommand Back { get; }
    public UiCommand ManageAccounts { get; }
    public UiCommand RestoreMainWindow { get; }
    public UiCommand OpenSettings { get; }
    public UiCommand ShowPanelTasks { get; }
    public UiCommand CancelTask { get; }
    public UiCommand ShowTaskError { get; }
    public UiCommand OpenTasks { get; }
    public UiCommand OpenGameFolder { get; }
    public UiCommand Exit { get; }
    private readonly Dictionary<PreviewTask, (string State, bool Running)> _observedTasks = [];
    private PreviewInstance? _observedGame;
    private PreviewAccount? _observedAccount;
    private bool _observing, _disposed;

    public TrayViewModel(PreviewSession session, Action restore, Action exit)
    {
        Session = session;
        RestoreMainWindow = new(_ => restore());
        OpenSettings = new(_ => { restore(); session.Navigate(MainPage.Settings); });
        ShowPanelTasks = new(_ => SetPicker(Picker.Tasks));
        CancelTask = new(item => session.CancelTask.Execute(item),
            item => item is PreviewTask { IsActive: true, IsRunningGame: false, Kind: not PreviewTaskKind.Launch } task
                && PanelTasks.Contains(task) && session.CancelTask.CanExecute(item));
        ShowTaskError = new(item =>
        {
            restore();
            session.ShowTaskError.Execute(item);
        }, item => item is PreviewTask task && PanelTasks.Contains(task) && session.ShowTaskError.CanExecute(task));
        OpenTasks = new(_ => { restore(); session.OpenTasks.Execute(null); });
        Exit = new(_ => exit());
        LaunchGame = new(_ => session.Launch.Execute(null), _ => session.Launch.CanExecute(null));
        ManageAccounts = new(_ => { restore(); session.Navigate(MainPage.Accounts); });
        PickAccounts = new(_ => SetPicker(Picker.Accounts), _ => CanSwitch);
        PickGames = new(_ => SetPicker(Picker.Games), _ => CanSwitch && session.HasInstances);
        Back = new(_ => SetPicker(Picker.None));
        Choose = new(item =>
        {
            if (item is PreviewAccount account && session.CurrentAccount != account)
            {
                session.CurrentAccount = account;
                if (session.CurrentAccount == account) Feedback?.Invoke(new($"已切换到账号「{account.Name}」。", false));
            }
            else if (item is PreviewInstance game && session.CurrentInstance != game)
            {
                session.CurrentInstance = game;
                if (session.CurrentInstance == game) Feedback?.Invoke(DownloadNotification.ForInstanceSwitch(game.Name));
            }
            SetPicker(Picker.None);
        }, item => CanSwitch && item switch
        {
            PreviewAccount account => session.Accounts.Contains(account),
            PreviewInstance game => session.Instances.Contains(game),
            _ => false
        });
        OpenGameFolder = new(_ =>
        {
            if (CurrentGame is not { } game) return;
            try { RuntimeSupport.OpenFolder(game.GameDirectory); _folderError = ""; }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
            {
                _folderError = "无法打开游戏目录：" + RuntimeSupport.Error(error);
                Feedback?.Invoke(new(_folderError, true));
            }
            Changed(nameof(LaunchHint));
        }, _ => HasCurrentGame);
    }

    private void SetPicker(Picker picker)
    {
        if (_picker == picker) return;
        _picker = picker;
        _search = "";
        UpdateChoices();
        Refresh();
    }

    private void UpdateChoices()
    {
        // 使用现有对象的轻量列表，避免筛选影响主窗口的集合视图。
        var previousCount = ChoiceCount;
        ChoiceCount = PickingAccounts ? Session.Accounts.Count : _picker == Picker.Games ? Session.Instances.Count : 0;
        var query = _search.Trim();
        bool Matches(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
        Choices = _picker switch
        {
            Picker.Accounts => Session.Accounts.Where(account => Matches(account.Name))
                .Select(account => new Choice(account, account == Session.CurrentAccount)).ToArray(),
            Picker.Games => Session.Instances.Where(game => Matches(game.Name) || Matches(game.Id)
                    || Matches(game.Version) || Matches(game.ComponentsText))
                .OrderByDescending(game => game.IsFavorite)
                .Select(game => new Choice(game, game == CurrentGame)).ToArray(),
            _ => []
        };
        Changed(nameof(Choices));
        Changed(nameof(EmptyText));
        Changed(nameof(ShowSearch));
        if (ChoiceCount != previousCount) Changed(nameof(ChoiceCount));
    }

    public void SetVisible(bool visible)
    {
        if (_disposed || _observing == visible) return;
        _observing = visible;
        if (visible)
        {
            Session.PropertyChanged += SessionChanged;
            Session.Accounts.CollectionChanged += AccountsChanged;
            Session.Instances.CollectionChanged += InstancesChanged;
            Session.Tasks.CollectionChanged += TasksChanged;
            foreach (var task in Session.Tasks) Observe(task);
            UpdateTasks();
            RefreshState();
        }
        else StopObserving();
    }

    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(_observedGame, CurrentGame) || !ReferenceEquals(_observedAccount, Session.CurrentAccount)) RefreshState();
        else if (e.PropertyName is nameof(PreviewSession.IsLoading) or nameof(PreviewSession.InstanceError)
            or nameof(PreviewSession.IsEditingBlocked) or nameof(PreviewSession.IsBusy) or nameof(PreviewSession.IsLaunching)
            or nameof(PreviewSession.IsAuthenticating) or nameof(PreviewSession.Accounts))
        {
            // 任务进度由 TaskChanged 直接处理，只有状态切换需要更新操作区。
            Changed(nameof(RuntimeStatus));
            Changed(nameof(LaunchHint));
            Changed(nameof(LaunchText));
            Changed(nameof(HasQuickGames));
        }
    }
    private void AccountsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (PickingAccounts) UpdateChoices();
    }
    private void InstancesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_picker == Picker.Games) UpdateChoices();
        RefreshState();
    }
    private void Observe(PreviewTask task)
    {
        if (_observedTasks.TryAdd(task, (task.State, task.IsRunningGame))) task.PropertyChanged += TaskChanged;
    }
    private void TasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            StopObservingTasks();
            foreach (var task in Session.Tasks) Observe(task);
        }
        else
        {
            if (e.OldItems != null)
                foreach (PreviewTask task in e.OldItems)
                    if (_observedTasks.Remove(task)) task.PropertyChanged -= TaskChanged;
            if (e.NewItems != null)
                foreach (PreviewTask task in e.NewItems) Observe(task);
        }
        UpdateTasks();
        RefreshState();
    }

    private void TaskChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not PreviewTask task || !_observedTasks.TryGetValue(task, out var previous)) return;
        if (previous != (task.State, task.IsRunningGame))
        {
            _observedTasks[task] = (task.State, task.IsRunningGame);
            UpdateTasks();
            Refresh();
        }
        else if (task == SummaryTask)
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(PreviewTask.Stage))
                Changed(nameof(TaskDetail));
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(PreviewTask.DownloadLabel) or nameof(PreviewTask.Speed))
                Changed(nameof(TransferText));
        }
    }

    private void UpdateTasks()
    {
        // 仅在增删任务或切换状态时重排，任务行直接绑定原任务的进度。
        Running = Session.Tasks.Any(task => task.IsRunningGame && task.IsActive);
        var tasks = Session.Tasks.Where(task => task.IsActive && !task.IsRunningGame)
            .Concat(Session.Tasks.Where(task => task.State == "失败")).ToArray();
        FailureCount = tasks.Count(task => task.State == "失败");
        if (PanelTasks.SequenceEqual(tasks)) return;
        PanelTasks = tasks;
        Changed(nameof(PanelTasks));
    }

    private void ItemChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void RefreshState()
    {
        if (!_observing) return;
        if (!ReferenceEquals(_observedGame, CurrentGame))
        {
            if (_observedGame != null) _observedGame.PropertyChanged -= ItemChanged;
            _folderError = "";
            _observedGame = CurrentGame;
            if (_observedGame != null) _observedGame.PropertyChanged += ItemChanged;
            if (_picker == Picker.Games) UpdateChoices();
        }
        if (!ReferenceEquals(_observedAccount, Session.CurrentAccount))
        {
            if (_observedAccount != null) _observedAccount.PropertyChanged -= ItemChanged;
            _observedAccount = Session.CurrentAccount;
            if (_observedAccount != null) _observedAccount.PropertyChanged += ItemChanged;
            if (PickingAccounts) UpdateChoices();
        }
        var recent = Session.Tasks.Where(task => task.Kind == PreviewTaskKind.Launch)
            .Select(task => Session.Instances.FirstOrDefault(game => game.Id.Equals(task.InstanceId, StringComparison.OrdinalIgnoreCase)
                && game.Root.Equals(task.Root, StringComparison.OrdinalIgnoreCase)))
            .OfType<PreviewInstance>().Where(game => !ReferenceEquals(game, CurrentGame)).Distinct().Take(3).ToArray();
        var others = Session.Instances.Where(game => game != CurrentGame);
        var favorites = others.Where(game => game.IsFavorite).Take(3).ToArray();
        // 给最近启动的其他版本留一位，当前版本不会在下方重复出现。
        var games = favorites.Take(2).Concat(recent).Concat(favorites.Skip(2)).Distinct().Take(3).ToArray();
        QuickGamesTitle = favorites.Length > 0 ? "常用版本" : recent.Length > 0 ? "最近启动" : "快速切换";
        if (games.Length == 0) games = others.Take(3).ToArray();
        if (!QuickGames.SequenceEqual(games))
        { QuickGames.Clear(); foreach (var game in games) QuickGames.Add(game); }
        Refresh();
    }

    public void Dispose()
    {
        if (_disposed) return;
        SetVisible(false);
        _disposed = true;
    }

    private void StopObserving()
    {
        Session.PropertyChanged -= SessionChanged;
        Session.Accounts.CollectionChanged -= AccountsChanged;
        Session.Instances.CollectionChanged -= InstancesChanged;
        Session.Tasks.CollectionChanged -= TasksChanged;
        StopObservingTasks();
        PanelTasks = [];
        _folderError = "";
        SetPicker(Picker.None);
        if (_observedGame != null) _observedGame.PropertyChanged -= ItemChanged;
        if (_observedAccount != null) _observedAccount.PropertyChanged -= ItemChanged;
        _observedGame = null;
        _observedAccount = null;
    }

    private void StopObservingTasks()
    {
        foreach (var task in _observedTasks.Keys) task.PropertyChanged -= TaskChanged;
        _observedTasks.Clear();
    }
}
