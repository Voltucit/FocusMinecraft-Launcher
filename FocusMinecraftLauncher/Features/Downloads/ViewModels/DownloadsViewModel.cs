using System.ComponentModel;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Downloads.Models;
using FocusMinecraftLauncher.Preview;
namespace FocusMinecraftLauncher.Features.Downloads.ViewModels;

/// <summary>下载导航、真实资源及任务状态的页面协调。</summary>
public sealed class DownloadsViewModel : ObservableObject, IDisposable
{
    private readonly ResourceCatalog _catalog = new();
    private readonly Dictionary<DownloadSection, CommunityCatalogViewModel> _categories = [];
    private readonly Dictionary<string, ResourceEntryViewModel> _entries;
    private readonly Dictionary<string, ResourceDetailViewModel> _details = [];
    private readonly Dictionary<string, VanillaInstallViewModel> _installations = [];
    private readonly Stack<ResourceDetailViewModel> _detailTrail = [];
    private DownloadSection _section, _lastBrowse;
    private ResourceDetailViewModel? _detail;
    private VanillaInstallViewModel? _installation;
    private DownloadPreviewViewModel? _preview;
    private GalleryPreviewViewModel? _imagePreview;
    private bool _compact, _syncing,_disposed;
    private int _navigationRevision;
    private readonly CancellationTokenSource _lifetime = new();
    private string _state = "正常";
    private bool _isTargetPickerOpen;
    private IReadOnlyList<PreviewInstance> _targetChoices = [];
    private PreviewInstance? _selectedTarget;
    private string? _directDownloadFileName;
    private TaskCompletionSource<PreviewInstance?>? _targetSelection;
    public PreviewSession Session { get; }
    private VanillaCatalogViewModel? _vanilla;
    private TaskHistoryViewModel? _tasks;
    private bool _loadingVanilla;
    public VanillaCatalogViewModel Vanilla => _vanilla ??= new(OpenInstallation);
    public TaskHistoryViewModel Tasks => _tasks ??= new(Session, () => SetSection(_lastBrowse));
    public IReadOnlyList<DownloadNavigation> Navigation { get; } =
    [new(DownloadSection.Vanilla,"原版游戏"),new(null,"社区资源"),new(DownloadSection.Mods,"Mod"),new(DownloadSection.Modpacks,"整合包"),new(DownloadSection.Datapacks,"数据包"),new(DownloadSection.Resourcepacks,"资源包"),new(DownloadSection.Shaders,"光影包")];
    public IEnumerable<DownloadNavigation> NavigationChoices => Navigation.Where(item => !item.IsHeading);
    public DownloadNavigation? SelectedNavigation { get => Navigation.FirstOrDefault(item => item.Section == _section); set { if (value?.Section is { } section) SetSection(section); } }
    public object ActivePage => (object?)_detail ?? (object?)_installation ?? (_section == DownloadSection.Vanilla ? (object)Vanilla : _section == DownloadSection.Tasks ? Tasks : Category(_section));
    public bool IsCompact { get => _compact; set => Set(ref _compact, value); }
    public string DisplayState { get => _state; set { if (Set(ref _state,value)) RefreshRoute(); } }
    public bool CanChangeDisplayState => _detail == null && _installation == null && _section != DownloadSection.Tasks;
    public bool ShowPage => !CanChangeDisplayState || DisplayState == "正常";
    public bool ShowState => !ShowPage;
    public string StateTitle => DisplayState switch { "加载中" => "正在加载版本列表", "空结果" => "没有匹配的内容", _ => "版本列表读取失败" };
    public string StateDescription => _loadError;
    private string _loadError = "";
    public bool IsOverlayOpen => Preview != null || IsImageOpen || IsTargetPickerOpen;
    public bool IsPreviewOpen => Preview != null;
    public bool IsImageOpen => ImagePreview != null;
    public bool IsTargetPickerOpen { get => _isTargetPickerOpen; private set { if(Set(ref _isTargetPickerOpen,value)) OverlayChanged(); } }
    public IReadOnlyList<PreviewInstance> TargetChoices { get => _targetChoices; private set => Set(ref _targetChoices,value); }
    public PreviewInstance? SelectedTarget { get => _selectedTarget; set { if(Set(ref _selectedTarget,value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    public string? DirectDownloadFileName
    {
        get => _directDownloadFileName;
        private set { if (Set(ref _directDownloadFileName, value)) Changed(nameof(ConfirmTargetText)); }
    }
    public string ConfirmTargetText => DirectDownloadFileName is null ? "使用此游戏" : "确认下载";
    public bool CanInteract => !IsOverlayOpen;
    public DownloadPreviewViewModel? Preview { get => _preview; private set { if(Set(ref _preview,value)) OverlayChanged(); } }
    public GalleryPreviewViewModel? ImagePreview
    {
        get => _imagePreview;
        // 轮播与放大层共享选中位置和原图，图库由详情页负责释放。
        private set { if (Set(ref _imagePreview, value)) OverlayChanged(); }
    }
    public UiCommand ShowTasks { get; }
    public UiCommand CloseOverlay { get; }
    public UiCommand Escape { get; }
    public UiCommand NormalState { get; }
    public UiCommand ConfirmTarget { get; }
    public UiCommand CancelTarget { get; }
    public DownloadsViewModel(PreviewSession session)
    {
        Session = session;
        _entries = [];
        _section = Enum.IsDefined((DownloadSection)session.DownloadTab) ? (DownloadSection)session.DownloadTab : DownloadSection.Vanilla;
        _lastBrowse = _section == DownloadSection.Tasks ? DownloadSection.Vanilla : _section;
        ShowTasks = new(_ => SetSection(DownloadSection.Tasks)); NormalState = new(async _ => await LoadVanillaAsync());
        CloseOverlay = new(_ => { ImagePreview = null; Preview = null; CancelTargetSelection(); });
        Escape = new(_ => { if(IsTargetPickerOpen) CancelTargetSelection(); else if(IsOverlayOpen) CloseOverlay.Execute(null); else if(_detail != null) BackFromDetail(); else if(_installation != null) ReturnToVanilla(); });
        ConfirmTarget = new(_ => CompleteTarget(true), _ => SelectedTarget != null);
        CancelTarget = new(_ => CompleteTarget(false));
        session.PropertyChanged += SessionChanged;
        if (!OpenPendingResource()) LoadSection();
    }

    private CommunityCatalogViewModel Category(DownloadSection section)
    {
        if (!_categories.TryGetValue(section, out var category))
            _categories[section] = category = new(section, _catalog, _entries, OpenResource, message =>
            {
                if (!_disposed && _section == section && _detail == null) Session.NotifyTask(message, true);
            });
        return category;
    }

    private void LoadSection()
    {
        if (_section == DownloadSection.Vanilla)
        {
            if (_loadingVanilla) DisplayState = "加载中";
            else if (Vanilla.Groups.Count == 0) _ = LoadVanillaAsync();
        }
        else if (_section != DownloadSection.Tasks) _ = EnterCategoryAsync(Category(_section));
    }
    private void SessionChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(PreviewSession.PendingResourceDetail)){OpenPendingResource();return;}
        if(e.PropertyName==nameof(PreviewSession.PendingResourceFilter))
        {
            // 同一分类再次进入也要消费新的入口条件，不能依赖 DownloadTab 的值发生变化。
            if(Session.PendingResourceFilter!=null)SetSection(DownloadSection.Mods);
            return;
        }
        if(!_syncing && e.PropertyName == nameof(PreviewSession.DownloadTab)) SetSection(Enum.IsDefined((DownloadSection)Session.DownloadTab) ? (DownloadSection)Session.DownloadTab : DownloadSection.Vanilla);
    }
    /// <summary>查看已安装文件的资源详情时不沿用实例条件。</summary>
    private bool OpenPendingResource()
    {
        if(_disposed||Session.PendingResourceDetail is not {} request)return false;
        Session.PendingResourceDetail=null;Session.PendingResourceFilter=null;
        SetSection(DownloadSection.Mods);
        if(_details.Remove(request.ProjectId,out var previous))previous.Dispose();
        OpenResource(request.ProjectId,false,null,request.Name);
        return true;
    }
    private void SetSection(DownloadSection section)
    {
        _navigationRevision++;
        if(section != DownloadSection.Tasks) _lastBrowse = section;
        ImagePreview = null;
        _section = section; _detail = null; _installation = null; _detailTrail.Clear(); _state = "正常";
        _syncing = true; Session.DownloadTab = (int)section; _syncing = false;
        Changed(nameof(SelectedNavigation)); RefreshRoute();
        LoadSection();
    }
    /// <summary>添加新 Mod 的入口条件先同步到列表控件，再加载资料；后续用户选择不被旧条件覆盖。</summary>
    private async Task EnterCategoryAsync(CommunityCatalogViewModel category)
    {
        if(category.Category==DownloadSection.Mods&&Session.PendingResourceFilter is {} pending)
        {
            Session.PendingResourceFilter=null;
            category.ApplyFilter(pending.GameVersion,pending.Loader);
        }
        await category.EnsureLoadedAsync();
    }
    private void OpenInstallation(GameVersionItem game)
    {
        _navigationRevision++;
        if(!_installations.TryGetValue(game.Id,out var vm)) _installations[game.Id] = vm = new(game,ReturnToVanilla,EnqueueInstallation,Session);
        _installation = vm; _ = vm.RetryFailedQueriesAsync(Session); RefreshRoute();
    }
    private void ReturnToVanilla() { _navigationRevision++; _installation = null; _state = "正常"; RefreshRoute(); }
    /// <summary>捕获安装选择并加入真实任务，返回列表后提示；失败通过全局通知显示。</summary>
    private void EnqueueInstallation(VanillaInstallViewModel configuration)
    {
        try { Tasks.Enqueue(configuration); ReturnToVanilla(); }
        catch(Exception error){Session.NotifyTask(Infrastructure.Runtime.RuntimeSupport.Error(error),true);}
    }
    /// <summary>普通列表与前置资源跳转沿用当前可见的条件，不读取上一次管理页跳转的临时条件。</summary>
    private ResourceFilter? VisibleResourceFilter()
    {
        if(_detail is {} detail)return new(detail.GameVersion,detail.SelectedLoader);
        if(_categories.TryGetValue(_section,out var category))return new(category.VersionFilter.IsAllSelected?"":category.VersionFilter.SelectedVersion,
            category.UsesEnvironment&&category.Environment!="全部"?category.Environment:"");
        return null;
    }
    private void OpenGallery(GalleryPreviewViewModel gallery)
    {
        if (!_disposed && !IsOverlayOpen && _detail?.Gallery == gallery) ImagePreview = gallery;
    }

    private void OpenResource(string id,bool versions)=>OpenResource(id,versions,VisibleResourceFilter());
    /// <summary>详情页先出结果再补数据：点击时只用已有或占位的项目建页面，部分来源暂不可用时，保留已加载的内容。</summary>
    private async void OpenResource(string id,bool versions,ResourceFilter? filter,string? name=null)
    {
        var revision=++_navigationRevision;
        var entry=EnsureEntry(id,name);
        // 允许重试已完成的空列表，保留展开卡片时已经发出的同一项目请求。
        if (!entry.IsCrossPlatform && _catalog.IsLoaded(id) && _catalog.Find(id) is { Files.Count: 0 })
            _catalog.Invalidate(id);
        try
        {
            Preview=null;
            if(_detail!=null&&_detail.Project.Id!=id)_detailTrail.Push(_detail);
            if(!_details.TryGetValue(id,out var vm))
                _details[id]=vm=new ResourceDetailViewModel(Session,entry,BackFromDetail,async file=>await OpenDownloadConfirmationAsync(entry,file),OpenGallery,filter,()=>OpenResource(id,false,VisibleResourceFilter(),name));
            else vm.ApplyFilter(filter);
            _detail=vm;if(versions)vm.SelectedTab=2;RefreshRoute();
            TrimDetailCache();
            vm.BeginLoading();
            vm.ClearNotice();
            // 已有搜索摘要的项目不必等待正文和作者就能选择版本。
            var previewCount = entry.HasFiles ? entry.Project.Files.Count : 0;
            void ShowAvailable(ResourceProject available)
            {
                if (_disposed || revision != _navigationRevision || available.Files.Count <= previewCount) return;
                if (previewCount == 0 && filter is not null && !available.Files.Any(file =>
                    (filter.GameVersion is "" or "全部" || file.GameVersions.Contains(filter.GameVersion, StringComparer.OrdinalIgnoreCase))
                    && (filter.Loader is "" or "全部" || file.Loaders.Contains(filter.Loader, StringComparer.OrdinalIgnoreCase))))
                    return;

                previewCount = available.Files.Count;
                entry.UpdateProject(available);
            }
            var introduction = entry.LoadProjectAsync(_lifetime.Token);
            var versionsTask = entry.LoadVersionsAsync(_lifetime.Token, ShowAvailable);
            var first = await Task.WhenAny(introduction, versionsTask);
            if (!_disposed && revision == _navigationRevision && first.IsCompletedSuccessfully)
            {
                if (!versionsTask.IsCompleted)
                {
                    var intro = await introduction;
                    entry.UpdateProject(intro.Files.Count < previewCount ? intro with { Files = entry.Project.Files } : intro);
                }
                else if (!introduction.IsCompleted) ShowAvailable(await versionsTask);
                vm.ReportLoading(50);
            }
            try { await Task.WhenAll(introduction, versionsTask); }
            catch
            {
                if (versionsTask.IsCompletedSuccessfully) ShowAvailable(await versionsTask);
                throw;
            }
            if (_disposed || revision != _navigationRevision) return;
            var full = await versionsTask;
            var info = await introduction;
            if (full.Body.Length == 0 && info.Body.Length > 0)
                full = info with { Files = full.Files, GameVersions = full.GameVersions, Environments = full.Environments };
            entry.UpdateProject(full);
            if(full.Files.Count==0)Session.Log("资源文件列表为空 ["+id+"; "+Infrastructure.Runtime.CommunitySource.Current.Name+"; UA="+Infrastructure.Runtime.CommunitySource.UserAgent+"]");
            vm.FinishLoading();
            if (entry.SourceLoadNotice.Length > 0) vm.ShowNotice(entry.SourceLoadNotice, true);
            else vm.ClearNotice();
        }
        catch(Exception error)
        {
            if(_disposed||revision!=_navigationRevision)return;
            Session.Log("读取资源详情失败 ["+id+"; "+Infrastructure.Runtime.CommunitySource.Current.Name+"; UA="+Infrastructure.Runtime.CommunitySource.UserAgent+"]："+Infrastructure.Runtime.RuntimeSupport.SafeText(error.ToString()));
            _details.TryGetValue(id,out var failed);
            failed?.StopLoading();
            var report = await Session.ReportErrorAsync(error, "读取资源详情", "读取项目介绍或版本列表", "项目：" + id + "\n资源服务：" + Infrastructure.Runtime.CommunitySource.Current.Name);
            failed?.ShowNotice(report.Summary,true);
        }
    }
    /// <summary>没有缓存过的项目先用名称做一个占位条目，让详情页立刻有标题可显示。</summary>
    private ResourceEntryViewModel EnsureEntry(string id,string? name)
    {
        if(_entries.TryGetValue(id,out var existing))return existing;
        var placeholder=new ResourceProject(id,DownloadSection.Mods,string.IsNullOrWhiteSpace(name)?id:name,[],"",[],null,null,null,null,null,null,null);
        existing=new(placeholder,_catalog,OpenResource);
        _entries[id]=existing;
        return existing;
    }
    /// <summary>关闭 Mod 二次确认时，在目标选择框中确认下载。前置下载由独立设置控制。</summary>
    private async Task OpenDownloadConfirmationAsync(ResourceEntryViewModel entry,ResourceFileItem file)
    {
        var revision=_navigationRevision;
        try
        {
            PreviewInstance? target = null;
            var skipConfirmation = !file.IsModpack && file.Section == DownloadSection.Mods && !Session.ShowModDependencyPrompt;
            if (!file.IsModpack)
            {
                target = await ChooseTargetAsync(entry.Project, file, skipConfirmation);
                if (target == null || _disposed || revision != _navigationRevision) return;
                if (!skipConfirmation)
                {
                    // 仅下载所选 Mod 时，前置列表供查阅，资料查询失败也可以继续。
                    if (Session.ShouldDownloadDependencies(file)) await _catalog.EnsureDependenciesAsync(file);
                    else await entry.ResolveDependenciesAsync();
                }
            }
            // 补齐分页可能重建同一文件对象，用平台文件标识核对用户选择。
            if (_disposed || revision != _navigationRevision || entry.SelectedFile?.Id != file.Id) return;
            if (skipConfirmation)
            {
                try { Session.DownloadResource(file, target); }
                catch (Exception error)
                {
                    Session.NotifyResult(Infrastructure.Runtime.RuntimeSupport.Error(error), true);
                    return;
                }
                ClosePreviewAndNavigate(entry.Project.Category);
                return;
            }
            Preview = DownloadPreviewViewModel.Resource(entry.Project, file, target, Session, _catalog,
                OpenResource, () => ClosePreviewAndNavigate(entry.Project.Category));
        }
        catch(Exception error){if(!_disposed&&revision==_navigationRevision)await Session.ReportErrorAsync(error,"准备资源下载","读取前置与下载确认");}
    }
    /// <summary>缩放弹入的目标选择框只列出当前已安装且与文件兼容的实例。</summary>
    private async Task<PreviewInstance?> ChooseTargetAsync(ResourceProject project, ResourceFileItem file, bool skipConfirmation)
    {
        var choices=Session.Instances.Where(item=>DownloadPreviewViewModel.Compatible(file,project.Category,item)).ToArray();
        if(choices.Length==0){Session.NotifyTask("没有与这个文件兼容的已安装游戏实例。",true);return null;}
        DirectDownloadFileName = skipConfirmation ? file.FileName : null;
        TargetChoices=choices;
        SelectedTarget=(Session.CurrentInstance is { } current&&choices.Contains(current))?current:choices[0];
        var completion=new TaskCompletionSource<PreviewInstance?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _targetSelection=completion;
        IsTargetPickerOpen=true;
        try{return await completion.Task;}
        finally
        {
            IsTargetPickerOpen=false;
            _targetSelection=null;
            DirectDownloadFileName = null;
            TargetChoices=[];
            SelectedTarget=null;
        }
    }
    private void CompleteTarget(bool confirm)
    {
        if(_targetSelection is {} completion)completion.TrySetResult(confirm?SelectedTarget:null);
    }
    private void CancelTargetSelection()=>_targetSelection?.TrySetResult(null);
    /// <summary>确认下载后关闭弹层并回到对应的资源分类列表。</summary>
    private void ClosePreviewAndNavigate(DownloadSection section)
    {
        Preview=null;
        SetSection(section);
    }
    private async Task LoadVanillaAsync()
    {
        if (_loadingVanilla) return;
        _loadingVanilla = true;
        if(_section==DownloadSection.Vanilla)DisplayState="加载中";
        try { await Vanilla.LoadAsync(_lifetime.Token);if(_section==DownloadSection.Vanilla)DisplayState="正常"; }
        catch(OperationCanceledException) when(_lifetime.IsCancellationRequested) { }
        catch(Exception error){_loadError=(await Session.ReportErrorAsync(error,"读取游戏版本","获取 Minecraft 版本列表")).Summary;if(_section==DownloadSection.Vanilla)DisplayState="失败";}
        finally { _loadingVanilla = false; }
    }
    private void BackFromDetail() { _navigationRevision++; _detail = _detailTrail.TryPop(out var previous) ? previous : null; RefreshRoute(); }
    internal void TrimIdleResources()
    {
        TrimDetailCache(0);
        // 搜索历史和项目目录可能各自留有图片。保留用户返回后立即可见的项目及其前置。
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _categories.Values.SelectMany(category => category.PageItems)
                     .Concat(_details.Values.Select(detail => detail.Entry))
                     .Concat(_entries.Values.Where(item => item.IsExpanded)))
        {
            keep.Add(entry.Project.Id);
            foreach (var dependency in entry.Dependencies) keep.Add(dependency.Project.Id);
        }

        foreach (var project in _catalog.Projects.Concat(_entries.Values.Select(entry => entry.Project)))
            if (!keep.Contains(project.Id) && !string.IsNullOrEmpty(project.IconUrl))
                project.LoadedImage = null;
    }

    /// <summary>只保留最近打开的详情，避免长期浏览后把每个项目的文件分组都留在内存里。</summary>
    private void TrimDetailCache(int limit = 12)
    {
        if(_details.Count<=limit)return;
        var keep=new HashSet<string>(_detailTrail.Select(item=>item.Project.Id),StringComparer.Ordinal);
        if(_detail!=null)keep.Add(_detail.Project.Id);
        foreach(var pair in _details.Where(pair=>!keep.Contains(pair.Key)).Take(_details.Count-limit).ToArray())
        {
            pair.Value.Dispose();
            _details.Remove(pair.Key);
        }
    }
    private void RefreshRoute() { Changed(nameof(ActivePage)); Changed(nameof(CanChangeDisplayState)); Changed(nameof(ShowPage)); Changed(nameof(ShowState)); Changed(nameof(StateTitle)); Changed(nameof(StateDescription)); Changed(nameof(DisplayState)); }
    private void OverlayChanged() { Changed(nameof(IsOverlayOpen)); Changed(nameof(IsPreviewOpen)); Changed(nameof(IsImageOpen)); Changed(nameof(CanInteract)); }
    public void Dispose()
    {
        _disposed = true;
        ImagePreview = null;
        _navigationRevision++;
        CancelTargetSelection();
        _lifetime.Cancel();
        Session.PropertyChanged -= SessionChanged;
        foreach (var category in _categories.Values) category.Dispose();
        _catalog.Dispose();
        _tasks?.Dispose();
        foreach (var detail in _details.Values) detail.Dispose();
    }
}
/// <summary>用户确认目标后才加入资源下载任务，前置资源与所选文件绑定。</summary>
public sealed class DownloadPreviewViewModel : ObservableObject
{
    private PreviewInstance? _instance;
    public PreviewSession Session { get; }
    public string Title { get; }
    public string Summary { get; }
    public string Message { get; private set; }
    private bool _submitted;
    private readonly Action? _completed;
    public UiCommand Confirm { get; }
    public string DependencyStatus { get; }
    public bool SelectInstance { get; }
    public bool HasDependencies => Dependencies.Count > 0;
    public IReadOnlyList<DependencyViewModel> Dependencies { get; }
    public PreviewInstance? SelectedInstance { get => _instance; set { if(Set(ref _instance,value)) { Changed(nameof(InstanceText)); Changed(nameof(TargetPath)); } } }
    public string InstanceText => SelectedInstance?.Name ?? (SelectInstance ? "未选择游戏" : "整合包将导入为新实例");
    public string TargetPath => SelectedInstance?.GameDirectory ?? "";
    private DownloadPreviewViewModel(string title,string summary,PreviewSession session,ResourceFileItem? file,PreviewInstance? target,ResourceCatalog? catalog,Action<string,bool>? open,Action? completed)
    {
        Title = title; Summary = summary; Session = session; SelectInstance = file is { IsModpack: false };
        _instance = target; _completed = completed;
        Message = file != null && !session.ShouldDownloadDependencies(file)
            ? "仅下载所选 Mod。请自行安装缺少的必需前置。"
            : "必需前置资源会一同下载，可选资源请按需另行选择。";
        DependencyStatus = file?.DependencyText ?? "";
        Dependencies = file?.EffectiveDependencies?.Select(dependency => catalog?.Find(dependency.ProjectId) is { } project ? new DependencyViewModel(project,dependency,open!) : null).OfType<DependencyViewModel>().ToArray() ?? [];
        Confirm=new(_=>
        {
            try
            {
                if (file == null) return;
                session.DownloadResource(file, SelectedInstance);
                _submitted = true;
                System.Windows.Input.CommandManager.InvalidateRequerySuggested();
                Message = "已加入下载列表";
                Changed(nameof(Message));
                _completed?.Invoke();
            }
            catch(Exception error){Message=session.NotifyResult(Infrastructure.Runtime.RuntimeSupport.Error(error), true);Changed(nameof(Message));}
        },_=>!_submitted&&file!=null&&(!SelectInstance||SelectedInstance!=null));
    }
    public static DownloadPreviewViewModel Resource(ResourceProject project, ResourceFileItem file, PreviewInstance? target,
        PreviewSession session, ResourceCatalog catalog, Action<string, bool> open, Action? completed)
        => new("确认下载", project.Name + "\n" + file.FileName + "\n" + file.CompatibilityText
            + (file.Environment == null ? "" : " / " + file.Environment) + "\n" + file.SizeText,
            session, file, target, catalog, open, completed);
    internal static bool Compatible(ResourceFileItem? file,DownloadSection category,PreviewInstance instance)
    {
        if(file is null)return true;
        if(!file.GameVersions.Contains(instance.Version,StringComparer.OrdinalIgnoreCase))return false;
        return category != DownloadSection.Mods || file.Loaders.Length == 0 || file.Loaders.Contains(instance.Loader,StringComparer.OrdinalIgnoreCase);
    }
}
