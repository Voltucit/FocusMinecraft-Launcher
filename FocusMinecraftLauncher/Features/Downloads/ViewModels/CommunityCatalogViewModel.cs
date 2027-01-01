using System.Collections.ObjectModel;
using System.Threading;
using System.Windows.Input;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Downloads.Models;
using FocusMinecraftLauncher.Infrastructure.Runtime;

namespace FocusMinecraftLauncher.Features.Downloads.ViewModels;

/// <summary>五类资源共享远程查询和服务端分页，每个分类保留独立筛选及滚动状态。</summary>
public sealed class CommunityCatalogViewModel : ObservableObject, IDisposable
{
    private readonly ResourceCatalog _catalog;
    private CancellationTokenSource? _nameLookups;
    private readonly Action<string,bool> _open;
    private readonly Action<string> _reportSearchFailure;
    private readonly Dictionary<string,ResourceEntryViewModel> _entries;
    private readonly Dictionary<string,string> _tagIds=[];
    private readonly Dictionary<string,int> _sourceTagIds=[];
    private string _query="",_source="全部",_tag="全部",_environment="全部",_summary="全部条件",_notice="";
    private bool _searchExpanded=true,_busy,_loaded,_versionsLoaded,_tagsLoaded,_queryFailed,_partialFailure,_updatingFilters;
    private Task? _loadTask,_filterTask,_curseTagsTask;
    private int _page=1,_revision,_pageCount=1;
    private long _total;
    private double _nameFieldWidth=300;
    public const string AllSources="全部";
    private const int PageSize=20;
    public DownloadSection Category { get; }
    public ObservableCollection<ResourceEntryViewModel> PageItems { get; }=[];
    public DownloadScrollPosition Scroll { get; }=new();
    public GameVersionFilterViewModel VersionFilter { get; }
    public string[] Sources { get; }=[AllSources,"Modrinth","CurseForge"];
    public string[] Tags { get; private set; }=["全部"];
    public string[] Environments { get; }
    public bool UsesEnvironment=>Category is DownloadSection.Mods or DownloadSection.Modpacks or DownloadSection.Shaders;
    public string EnvironmentTitle=>Category==DownloadSection.Shaders?"运行环境":"加载器";
    public string Query { get=>_query;set=>Set(ref _query,value); }
    public string Source { get=>_source;set {if(!Set(ref _source,string.IsNullOrWhiteSpace(value)?AllSources:value)||_updatingFilters)return;_page=1;_ = SwitchSourceAsync();} }
    public string Tag { get=>_tag;set=>Set(ref _tag,value??"全部"); }
    public string Environment { get=>_environment;set=>Set(ref _environment,value??"全部"); }
    public bool IsSearchExpanded { get=>_searchExpanded;set {if(Set(ref _searchExpanded,value))Changed(nameof(FilterToggleText));} }
    public string FilterToggleText=>IsSearchExpanded?"收起筛选":"展开筛选";
    public string SearchSummary=>_summary;
    /// <summary>版本清单只在首次进入时拉取一次，五个分类共用，避免每次切分类都等一遍官方接口。</summary>
    private static Task<IReadOnlyList<FMCore.Installer.MinecraftInstallVersion>>? _versions;
    /// <summary>分类标签与列表一样共享正在执行的请求，避免预热未结束时重复拉取。</summary>
    private static readonly Dictionary<string,(DateTime At,Task<FMCore.ModsResources.ModrinthCategory[]> Load)> _tagCache=[];
    private static readonly DownloadSection[] WarmSections=[DownloadSection.Mods,DownloadSection.Modpacks,DownloadSection.Datapacks,DownloadSection.Resourcepacks,DownloadSection.Shaders];
    /// <summary>按来源与精确条件缓存请求；页面可直接复用预热中的任务，也可独立呈现先返回的一方。</summary>
    private static readonly Dictionary<string,(DateTime At,Task<SourcePage> Load)> _queryCache=[];
    private static readonly TimeSpan CacheLifetime=TimeSpan.FromMinutes(10);
    /// <summary>列表页落盘三小时，启动后第一次打开下载页直接有内容，不必再等网络。</summary>
    private static readonly TimeSpan DiskPageLifetime=TimeSpan.FromHours(3);
    private const int CacheLimit=120;
    private sealed record SourcePage(IReadOnlyList<(ResourceProject Project,string? Icon)> Items,long Total);
    private sealed record SourceResult(string Source,SourcePage? Page,string Error);
    public string Notice { get=>_notice;private set=>Set(ref _notice,value); }
    public double NameFieldWidth { get=>_nameFieldWidth;set=>Set(ref _nameFieldWidth,value); }
    public int PageCount=>_pageCount;
    public int Page=>_page;
    public bool IsEmpty=>!_busy&&!_queryFailed&&PageItems.Count==0;
    public string PageText=>_busy?$"第 {_page} 页，正在加载"
        : Category == DownloadSection.Mods && Source == AllSources
            ? $"第 {_page} / {_pageCount} 页，本页 {PageItems.Count} 项"
            : $"第 {_page} / {_pageCount} 页，{(_partialFailure ? "已获取" : "共")} {_total} 项";
    public UiCommand Search { get; }
    public UiCommand Reset { get; }
    public UiCommand Reload { get; }
    public UiCommand ToggleFilters { get; }
    public UiCommand PreviousPage { get; }
    public UiCommand NextPage { get; }
    public CommunityCatalogViewModel(DownloadSection category,ResourceCatalog catalog,Dictionary<string,ResourceEntryViewModel> entries,Action<string,bool> open,
        Action<string> reportSearchFailure)
    {
        Category=category;_catalog=catalog;_entries=entries;_open=open;
        _reportSearchFailure = reportSearchFailure;
        Environments=category==DownloadSection.Shaders?["全部","iris","optifine"]:["全部","fabric","forge","neoforge","quilt"];
        VersionFilter=new([],()=>{if(_updatingFilters)return;_page=1;_ = QueryAsync();});
        Search=new(async _=>{_page=1;await QueryAsync(manual: true);});
        Reset=new(async _=>
        {
            _updatingFilters=true;
            try{Query="";Tag=Environment="全部";VersionFilter.Select("全部");Source=AllSources;}
            finally{_updatingFilters=false;}
            UpdateTags();_page=1;await QueryAsync();
        });
        // 手动刷新不复用旧结果；旧请求即使随后完成，也不会覆盖本次查询。
        Reload=new(async _=>{_page=1;await QueryAsync(fresh: true, manual: true);});
        ToggleFilters=new(_=>IsSearchExpanded=!IsSearchExpanded);
        PreviousPage=new(async _=>{_page--;await QueryAsync(manual: true);},_=>!_busy&&_page>1);
        NextPage=new(async _=>{_page++;await QueryAsync(manual: true);},_=>!_busy&&_page<PageCount);
    }
    /// <summary>列表立即查询，筛选资料在后台独立补齐；再次进入时保留已有列表和滚动位置。</summary>
    public Task EnsureLoadedAsync()
    {
        if(!_loaded){_loaded=true;_loadTask=QueryAsync();}
        if(_filterTask==null||(_filterTask.IsCompleted&&(!_versionsLoaded||!_tagsLoaded)))
            _filterTask=Task.WhenAll(LoadVersionsAsync(),LoadModrinthTagsAsync());
        return _loadTask??Task.CompletedTask;
    }
    private async Task LoadVersionsAsync()
    {
        if(_versionsLoaded)return;
        try
        {
            var versions=await VersionsAsync();
            VersionFilter.UpdateVersions(versions.Where(v=>v.Type=="release").Select(v=>v.Id));
            _versionsLoaded=true;
        }
        catch(Exception error){System.Diagnostics.Trace.TraceWarning("社区版本筛选资料加载失败：{0}",error.GetType().Name);}
    }
    private async Task LoadModrinthTagsAsync()
    {
        if(_tagsLoaded)return;
        try
        {
            foreach(var tag in await TagsAsync(_catalog.Client,Category))_tagIds[tag.DisplayName]=tag.Name;
            _tagsLoaded=true;
            if(Source!="CurseForge")UpdateTags();
        }
        catch(Exception error){System.Diagnostics.Trace.TraceWarning("社区分类资料加载失败：{0}",error.GetType().Name);}
    }
    private static Task<IReadOnlyList<FMCore.Installer.MinecraftInstallVersion>> VersionsAsync()
    {
        var pending=_versions;
        if (pending == null || pending.IsFaulted || pending.IsCanceled)
            _versions = pending = DownloadRecovery.ReadAsync(() => FMCore.Installer.MinecraftInstaller.GetVersionsAsync(), CancellationToken.None);
        return pending;
    }
    /// <summary>后台加载分类标签；失败请求不复用，且不占用全部前台查询名额。</summary>
    private static Task<FMCore.ModsResources.ModrinthCategory[]> TagsAsync(FMCore.ModsResources.ModrinthClient client,DownloadSection section)
    {
        var key=CommunitySource.Current.Name+"|"+section;
        if(_tagCache.TryGetValue(key,out var cached)&&!cached.Load.IsFaulted&&!cached.Load.IsCanceled
            &&(!cached.Load.IsCompleted||DateTime.UtcNow-cached.At<TimeSpan.FromMinutes(30)))return cached.Load;
        var load = ResourceMetadataCache.GetAsync("tags:" + section, () => MirrorGate.RunAsync(async () =>
            (await client.GetCategoriesAsync(ResourceCatalog.Type(section))).ToArray(), background: true));
        _tagCache[key]=(DateTime.UtcNow,load);
        return load;
    }
    /// <summary>两个平台各自低并发预热，避免一边的慢请求阻塞另一边。分类标签放到列表之后。</summary>
    public static async Task PrefetchAsync(CancellationToken token, Func<Task<bool>> allowNext)
    {
        using var catalog = new ResourceCatalog();
        _ = Quiet(VersionsAsync());
        async Task WarmAsync(string source)
        {
            foreach (var section in WarmSections)
            {
                token.ThrowIfCancellationRequested();
                if (!await allowNext()) return;
                await Quiet(SourcePageAsync(catalog, section, source, "", null, null, [], null, 0, PageSize / 2, true));
            }
        }
        await Task.WhenAll(WarmAsync("Modrinth"), WarmAsync("CurseForge"));
        foreach (var section in WarmSections)
        {
            token.ThrowIfCancellationRequested();
            if (!await allowNext()) return;
            await Quiet(TagsAsync(catalog.Client, section));
        }
    }
    /// <summary>观察并发分支的错误，保留独立完成的结果。</summary>
    private static async Task Quiet(Task task)
    {
        try{await task;}
        catch(Exception error)
        {System.Diagnostics.Trace.TraceWarning("社区资源辅助查询失败：{0}",error.GetType().Name);}
    }
    /// <summary>切源立即查询；分类标签在后台更新，不成为显示列表的前置条件。</summary>
    private async Task SwitchSourceAsync()
    {
        Tag="全部";
        UpdateTags();
        if(Source=="CurseForge")_ = UpdateCurseTagsAsync();
        await QueryAsync();
    }
    private void UpdateTags()
    {
        Tags=Source=="CurseForge"?["全部",.._sourceTagIds.Keys]:["全部",.._tagIds.Keys];
        Changed(nameof(Tags));
    }
    private async Task UpdateCurseTagsAsync()
    {
        await EnsureCurseTagsAsync();
        if(Source=="CurseForge")UpdateTags();
    }
    private Task EnsureCurseTagsAsync()
    {
        if(_sourceTagIds.Count>0)return Task.CompletedTask;
        if(_curseTagsTask==null||_curseTagsTask.IsCompleted)_curseTagsTask=LoadCurseTagsAsync();
        return _curseTagsTask;
    }
    private async Task LoadCurseTagsAsync()
    {
        try
        {
            foreach(var category in await _catalog.CurseForge.GetCategoriesAsync(Category,CancellationToken.None,background:true))_sourceTagIds[category.Name]=category.Id;
        }
        catch(Exception error){System.Diagnostics.Trace.TraceWarning("CurseForge 分类资料加载失败：{0}",error.GetType().Name);}
    }
    /// <summary>将游戏入口的条件一次性落到可见控件；版本清单尚未加载时也准确显示所选版本。</summary>
    public void ApplyFilter(string gameVersion, string loader)
    {
        Environment=UsesEnvironment?Environments.FirstOrDefault(item=>item.Equals(loader,StringComparison.OrdinalIgnoreCase))??"全部":"全部";
        var version=string.IsNullOrWhiteSpace(gameVersion)?"全部":gameVersion;
        if(version!="全部")VersionFilter.UpdateVersions(VersionFilter.Series.SelectMany(series=>series.Versions).Select(choice=>choice.Number).Append(version));
        // 版本变化会自动查询；版本未变时补一次查询，让加载器条件也生效。
        if(!VersionFilter.SelectedVersion.Equals(version,StringComparison.OrdinalIgnoreCase)){VersionFilter.Select(version);return;}
        _page=1;_ = QueryAsync();
    }
    /// <summary>两个来源同时查询，逐个呈现返回结果；旧查询只能完成自己的请求，不能覆盖新条件。</summary>
    private async Task QueryAsync(bool fresh = false, bool manual = false)
    {
        var revision=++_revision;
        CancelNameLookups();
        _nameLookups = new CancellationTokenSource();
        var lookupToken = _nameLookups.Token;
        var version=VersionFilter.SelectedVersion;
        var keyword=Query.Trim();
        var tag=Tag;
        var gameVersion=version=="全部"?null:version;
        var loader=!UsesEnvironment||Environment=="全部"?null:Environment;
        var categoryIds=_tagIds.TryGetValue(tag,out var tagName)?new[]{tagName}:Array.Empty<string>();
        var sources=Source==AllSources?new[]{"Modrinth","CurseForge"}:new[]{Source};
        var limit=sources.Length==2?PageSize/2:PageSize;
        var offset=(_page-1)*limit;
        _summary=string.Join(" / ",new[]{Query,gameVersion??"",tag=="全部"?"":tag,loader??""}.Where(value=>value.Length>0));
        if(_summary.Length==0)_summary="全部条件";
        Changed(nameof(SearchSummary));
        _busy=true;_queryFailed=false;_partialFailure=false;_total=0;_pageCount=1;
        // 翻页只显示当前页的结果：清空旧页并回到列表顶部，不再把新页追加到旧内容后面。
        PageItems.Clear();Scroll.Reset();
        Notice="正在加载资源";
        Refresh();CommandManager.InvalidateRequerySuggested();
        var pages = new Dictionary<string, SourcePage>();
        var errors = new List<string>();
        var finished = new HashSet<string>();
        // 两个平台共用一次中文名解析，与原词查询并行。原词有结果时先显示，译名匹配后只替换对应来源。
        var modSearchName = Category == DownloadSection.Mods && WikiNameService.CanResolveModSearch(keyword)
            ? ResolveKeywordAsync(keyword, lookupToken) : null;
        void ShowPage(string source, SourcePage page)
        {
            if (revision != _revision || ReferenceEquals(pages.GetValueOrDefault(source), page)) return;
            pages[source] = page;
            Present(pages.Values.SelectMany(item => item.Items).ToArray(), lookupToken, modSearchName);
        }

        var pending = sources.Select(source => ReceiveAsync(source,
            QuerySourceAsync(source, keyword, gameVersion, loader, tag, categoryIds, offset, limit, revision, fresh, modSearchName, ShowPage))).ToList();
        try
        {
            while(pending.Count>0)
            {
                var completed=await Task.WhenAny(pending);
                var result=await completed;
                pending.Remove(completed);
                if(revision!=_revision)return;
                finished.Add(result.Source);
                if (result.Page is { } page) ShowPage(result.Source, page);
                else errors.Add(result.Source+" 加载失败："+result.Error);
                _total = pages.Values.Sum(page => page.Total);
                _pageCount = pages.Count == 0 ? 1 : pages.Values.Max(page => Pages(page.Total, limit));
                _busy=pending.Count>0;
                _queryFailed=!_busy&&pages.Count==0;
                _partialFailure=errors.Count>0;
                var waiting=_busy?"正在加载 "+string.Join(" / ",sources.Where(source=>!finished.Contains(source))):"";
                Notice=string.Join("；",new[]{waiting,string.Join("；",errors)}.Where(text=>text.Length>0));
                Refresh();CommandManager.InvalidateRequerySuggested();
            }
        }
        catch(Exception error)
        {
            if(revision==_revision){_queryFailed=PageItems.Count==0;Notice=RuntimeSupport.Error(error);}
        }
        finally
        {
            if (revision == _revision)
            {
                _busy = false;
                Refresh();
                CommandManager.InvalidateRequerySuggested();
                // 首次加载、单一来源降级和空结果只保留页内说明。
                if (manual && _queryFailed && PageItems.Count == 0 && !lookupToken.IsCancellationRequested)
                    _reportSearchFailure("未能加载社区资源，请检查网络或切换下载来源。");
            }
        }
    }
    private static async Task<WikiNameService.ModSearchName?> ResolveKeywordAsync(string keyword, CancellationToken token)
    {
        try { return await Task.Run(() => WikiNameService.ResolveModSearchNameAsync(keyword, token), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("模组译名查询失败：{0}", error.GetType().Name);
            return null;
        }
    }

    private async Task<SourcePage> QuerySourceAsync(string source, string keyword, string? version, string? loader,
        string tag, string[] categories, int offset, int limit, int revision, bool fresh,
        Task<WikiNameService.ModSearchName?>? modSearchName, Action<string, SourcePage> showPage)
    {
        int? categoryId = null;
        if (source == "CurseForge")
        {
            if (tag != "全部") await EnsureCurseTagsAsync();
            if (_sourceTagIds.TryGetValue(tag, out var id)) categoryId = id;
            categories = [];
        }

        Task<SourcePage> LoadAsync(string term, int pageOffset) =>
            SourcePageAsync(_catalog, Category, source, term, version, loader, categories, categoryId, pageOffset, limit, fresh: fresh);

        if (modSearchName is null) return await LoadAsync(keyword, offset);

        // 只用首页选定查询词，后续分页保持一致。译名先就绪时，不再串行等待原词请求。
        var originalTask = LoadAsync(keyword, 0);
        bool Literal(SourcePage page) => page.Items.Any(item =>
            WikiNameService.HasLiteralTitleMatch(item.Project.TitleText, keyword));

        static SourcePage Rank(SourcePage page, WikiNameService.ModSearchName name)
        {
            var items = page.Items.OrderByDescending(item => name.MatchesEnglish(item.Project.Name)).ToArray();
            foreach (var (project, _) in items)
                if (project.ChineseName is null && name.MatchesEnglish(project.Name)) project.ChineseName = name.Chinese;
            return new(items, page.Total);
        }

        async Task<SourcePage?> TranslateAsync()
        {
            var name = await modSearchName;
            if (name is null || revision != _revision ||
                (originalTask.IsCompletedSuccessfully && Literal(await originalTask))) return null;
            var page = Rank(await LoadAsync(name.English, 0), name);
            if (offset == 0 && revision == _revision && !originalTask.IsCompleted && page.Items.Count > 0
                && name.MatchesEnglish(page.Items[0].Project.Name)) showPage(source, page);
            return page;
        }

        var translation = TranslateAsync();
        // 原词精确命中优先。提前返回时也要观察已经发出的译名请求。
        await Quiet(originalTask);
        var original = originalTask.IsCompletedSuccessfully ? await originalTask : null;
        if (original is { } first)
        {
            if (revision != _revision || Literal(first))
            {
                _ = Quiet(translation);
                return offset == 0 || revision != _revision ? first : await LoadAsync(keyword, offset);
            }
            if (offset == 0 && first.Items.Count > 0 && !translation.IsCompleted) showPage(source, first);
        }

        try
        {
            if (await translation is { } page && revision == _revision && await modSearchName is { } name
                && (original?.Total == 0 || page.Items.Count > 0 && name.MatchesEnglish(page.Items[0].Project.Name)))
                return offset == 0 ? page : Rank(await LoadAsync(name.English, offset), name);
        }
        catch (Exception error) when (original?.Total > 0)
        {
            System.Diagnostics.Trace.TraceWarning("模组译名补充搜索失败：{0}", error.GetType().Name);
        }
        return offset == 0 || revision != _revision || original is null ? await originalTask : await LoadAsync(keyword, offset);
    }
    /// <summary>观察每个来源的异常，保留可用结果；一个来源失败不被解释成所有来源均无结果。</summary>
    private static async Task<SourceResult> ReceiveAsync(string source,Task<SourcePage> request)
    {
        try{return new(source,await request,"");}
        catch(Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("社区资源 {0} 查询失败：{1}",source,error.GetType().Name);
            return new(source,null,RuntimeSupport.Error(error));
        }
    }
    private static int Pages(long total,int size)=>(int)Math.Max(1,(total+size-1)/size);
    /// <summary>成功结果与在途请求共用缓存键，覆盖来源、类别、分页及所有实际查询条件。</summary>
    private static Task<SourcePage> SourcePageAsync(ResourceCatalog catalog,DownloadSection section,string source,string keyword,
        string? version,string? loader,string[] categories,int? categoryId,int offset,int limit,bool background=false,bool fresh=false)
    {
        var key=string.Join('\x1f',CommunitySource.Current.Name,section,source,keyword,version??"",loader??"",
            string.Join(',',categories.Order(StringComparer.Ordinal)),categoryId?.ToString()??"",offset,limit);
        if(!fresh&&_queryCache.TryGetValue(key,out var cached)&&!cached.Load.IsFaulted&&!cached.Load.IsCanceled
            &&(!cached.Load.IsCompleted||DateTime.UtcNow-cached.At<CacheLifetime))return cached.Load;
        // 仅淘汰已完成项，避免刷新缓存时丢掉正在被页面和预热共同等待的请求。
        if(_queryCache.Count>=CacheLimit)
            foreach(var old in _queryCache.Where(pair=>pair.Value.Load.IsCompleted).OrderBy(pair=>pair.Value.At)
                .Take(_queryCache.Count-CacheLimit+1).Select(pair=>pair.Key).ToArray())_queryCache.Remove(old);
        var load = ReadOrQueryAsync();
        _queryCache[key] = (DateTime.UtcNow, load);
        return load;

        async Task<SourcePage> ReadOrQueryAsync()
        {
            // CurseForge 的原始分页含 latestFiles，可直接复用，避免重启后再单独拉取项目。
            if (source == "CurseForge")
            {
                var result = await catalog.SearchCurseForgeAsync(section, keyword, version, loader, offset, limit,
                    CancellationToken.None, categoryId, background, fresh);
                return new(result.Items.Select(project => (project, project.IconUrl)).ToArray(), result.Total);
            }
            if (!fresh && await Task.Run(() => ReadDisk(key)) is { } disk) return disk;
            var response = await CommunitySource.BrowseAsync((client, token) => client.SearchAsync(new()
                { Query = keyword, ResourceType = ResourceCatalog.Type(section), GameVersion = version, Loader = loader,
                    Categories = categories, Offset = offset, Limit = limit }, token), background);
            if (fresh)
                foreach (var hit in response.Hits) catalog.Invalidate(hit.ProjectId);
            var page = new SourcePage(response.Hits.Select(hit => (catalog.FromHit(hit, section), (string?)hit.IconUrl)).ToArray(), response.TotalHits);
            _ = Task.Run(() => CommunityCache.WriteText("page3:" + key, CachedPageList.Serialize(page.Items, page.Total)));
            return page;
        }
    }
    /// <summary>读回一页列表；结构不对或文件损坏时当作没有缓存。</summary>
    private static SourcePage? ReadDisk(string key)
    {
        // 旧缓存没有项目 slug，无法确认跨平台身份。
        var json=CommunityCache.ReadText("page3:"+key,DiskPageLifetime);
        if(json is null)return null;
        var page=CachedPageList.Deserialize(json);
        return page is null?null:new SourcePage(page.Items.Select(item=>(item.ToProject(),item.IconUrl)).ToArray(),page.Total);
    }
    /// <summary>全部来源下只合并同一项目，名称相同的独立模组继续单独显示。</summary>
    private void Present(IReadOnlyList<(ResourceProject Project, string? Icon)> items, CancellationToken token, Task? keywordLookup)
    {
        var pairs = Category == DownloadSection.Mods && Source == AllSources
            ? CrossPlatformMod.Match(items.Select(item => item.Project))
            : new Dictionary<string, CrossPlatformMod>(StringComparer.Ordinal);
        var seen = new HashSet<string>(Category == DownloadSection.Mods ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var added = new List<ResourceEntryViewModel>();
        var index = 0;
        foreach (var (result, icon) in items)
        {
            _catalog.RememberSearchResult(result);
            var pair = pairs.GetValueOrDefault(result.Id);
            var id = pair?.Id ?? result.Id;
            if (!seen.Add(Category == DownloadSection.Mods ? id : result.Name.Trim())) continue;
            var project = pair is null ? result : pair.Combine(pair.Modrinth, pair.CurseForge) with { Files = [] };
            if (!_entries.TryGetValue(id, out var entry))
            {
                _entries[id] = entry = new(project, _catalog, _open, pair);
                if (pair is not null && PageItems.Any(row => row.IsExpanded
                    && (row.Project.Id == pair.Modrinth.Id || row.Project.Id == pair.CurseForge.Id)))
                    entry.IsExpanded = true;
            }
            else if (entry.Project.ChineseName is null && project.ChineseName is { } chineseName)
            {
                entry.Project.ChineseName = chineseName;
                entry.Refresh();
            }

            var previous = PageItems.IndexOf(entry);
            if (previous < 0)
            {
                PageItems.Insert(index, entry);
                added.Add(entry);
                _ = entry.LoadImageAsync(project.IconUrl ?? icon);
            }
            else if (previous != index) PageItems.Move(previous, index);
            index++;
        }
        while (PageItems.Count > index) PageItems.RemoveAt(PageItems.Count - 1);
        _ = TranslateAsync(added);
        _ = LookupNamesAsync(added.Select(entry => entry.Project).ToArray(), token, keywordLookup);
    }
    /// <summary>中文名要按百科的节奏慢慢查，只在后台补齐，取到一条就替换一行。</summary>
    private async Task LookupNamesAsync(IReadOnlyList<ResourceProject> projects, CancellationToken token, Task? keywordLookup)
    {
        // 百科限制查询间隔，用户的关键词和简称查询优先于列表自动补名。
        if (keywordLookup is not null) await keywordLookup;
        if (token.IsCancellationRequested) return;
        var wanted = projects
            .Where(project => project.ChineseName is null)
            .Select(project => (Key: project.Id, Title: project.Name))
            .DistinctBy(item => item.Key)
            .ToArray();
        if (wanted.Length == 0) return;
        Dictionary<string, string> names;
        try { names = await Task.Run(() => WikiNameService.LookupAsync(wanted, token), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        if (token.IsCancellationRequested) return;
        foreach (var (id, name) in names)
        {
            if (!_entries.TryGetValue(id, out var entry) || entry.Project.ChineseName is not null) continue;
            entry.Project.ChineseName = name;
            entry.Refresh();
        }
    }
    /// <summary>列表先用原文显示，译文到了再逐行替换，不让翻译拖慢首页。</summary>
    private async Task TranslateAsync(IEnumerable<ResourceEntryViewModel> entries)
    {
        var wanted = entries.Where(entry => entry.Project.TranslatedDescription is null).ToArray();
        if (wanted.Length == 0) return;
        var ids = wanted.Select(entry => entry.PrimaryProjectId).ToArray();
        var translations = await Task.Run(() => TranslationService.TranslateAsync(ids));
        foreach (var entry in wanted)
        {
            if (entry.Project.TranslatedDescription is not null
                || !translations.TryGetValue(entry.PrimaryProjectId, out var text)) continue;
            entry.Project.TranslatedDescription = text;
            entry.Refresh();
        }
    }

    private void CancelNameLookups()
    {
        _nameLookups?.Cancel();
        _nameLookups?.Dispose();
        _nameLookups = null;
    }

    public void Dispose()
    {
        _revision++;
        CancelNameLookups();
    }
}

/// <summary>摘要与详情共用文件选择、前置资源和展开状态，避免两处显示互不一致的依赖。</summary>
public sealed class ResourceEntryViewModel : ObservableObject
{
    private readonly ResourceCatalog _catalog;
    private readonly Action<string, bool> _open;
    private readonly CrossPlatformMod? _crossPlatform;
    internal bool IsCrossPlatform => _crossPlatform is not null;
    internal string PrimaryProjectId => _crossPlatform?.Modrinth.Id ?? Project.Id;
    internal string SourceLoadNotice { get; private set; } = "";
    private bool _expanded, _dependenciesExpanded, _loadingDetails;
    private string _dependencyError="";
    private ResourceFileItem? _selectedFile;
    public ResourceProject Project { get; private set; }
    public bool IsExpanded { get => _expanded; set {if(Set(ref _expanded,value)&&value)_ = EnsureExpandedAsync();} }
    public bool IsDependenciesExpanded { get => _dependenciesExpanded; set => Set(ref _dependenciesExpanded, value); }
    public bool HasFiles => Project.Files.Count > 0;
    public ObservableCollection<DependencyViewModel> Dependencies { get; } = [];
    public bool HasDependencies => Dependencies.Count > 0;
    public ResourceFileItem? SelectedFile
    {
        get => _selectedFile;
        set
        {
            if (ReferenceEquals(_selectedFile, value)) return;
            _selectedFile = value;
            if (_expanded) _ = ResolveDependenciesAsync();
            Changed(nameof(SelectedFile));
        }
    }
    public string DependencyStatus => _loadingDetails?"正在读取资源详情":_dependencyError.Length>0?_dependencyError:SelectedFile?.DependencyText ?? "前置信息未提供";
    public UiCommand OpenDetails { get; }
    public UiCommand ChooseVersion { get; }
    public ResourceEntryViewModel(ResourceProject project, ResourceCatalog catalog, Action<string, bool> open)
        : this(project, catalog, open, null) { }

    internal ResourceEntryViewModel(ResourceProject project, ResourceCatalog catalog, Action<string, bool> open,
        CrossPlatformMod? crossPlatform)
    {
        Project = project; _catalog = catalog; _open = open; _crossPlatform = crossPlatform; _selectedFile = project.Files.FirstOrDefault();
        OpenDetails = new(_ => open(project.Id, false)); ChooseVersion = new(_ => open(project.Id, true));
        _dependenciesExpanded = false;
    }

    internal Task<ResourceProject> LoadProjectAsync(CancellationToken token) => _crossPlatform is { } pair
        ? LoadCrossPlatformAsync(pair, false, token) : _catalog.LoadProjectAsync(Project.Id, token);

    internal Task<ResourceProject> LoadVersionsAsync(CancellationToken token = default, Action<ResourceProject>? showAvailable = null) =>
        _crossPlatform is { } pair ? LoadCrossPlatformAsync(pair, true, token, showAvailable)
        : showAvailable is null ? _catalog.LoadAsync(Project.Id, token) : _catalog.LoadAllVersionsAsync(Project.Id, token);

    private async Task<ResourceProject> LoadCrossPlatformAsync(CrossPlatformMod pair, bool loadVersions, CancellationToken token,
        Action<ResourceProject>? showAvailable = null)
    {
        async Task<(ResourceProject Project, Exception? Error)> ReadSourceAsync(ResourceProject source)
        {
            try
            {
                var project = loadVersions ? await _catalog.LoadAllVersionsAsync(source.Id, token)
                    : await _catalog.LoadProjectAsync(source.Id, token);
                return (project, null);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                return (_catalog.Find(source.Id) ?? source, error);
            }
        }

        token.ThrowIfCancellationRequested();
        var requests = pair.Sources.Select(ReadSourceAsync).ToArray();
        if (showAvailable is not null && !HasFiles && !requests.All(task => task.IsCompleted))
        {
            // 搜索摘要里的 latestFiles 已包含实际下载信息，先展示，再并入先到的平台记录。
            void PresentAvailable()
            {
                var modrinth = _catalog.Find(pair.Modrinth.Id) ?? pair.Modrinth;
                var curseForge = _catalog.Find(pair.CurseForge.Id) ?? pair.CurseForge;
                if (!token.IsCancellationRequested && (modrinth.Files.Count > 0 || curseForge.Files.Count > 0))
                    showAvailable(pair.Combine(modrinth, curseForge));
            }
            PresentAvailable();
            var first = await Task.WhenAny(requests);
            if (first.IsCompletedSuccessfully && !requests.All(task => task.IsCompleted)
                && await first is { Error: null, Project.Files.Count: > 0 }) PresentAvailable();
        }
        var sources = await Task.WhenAll(requests);
        var failures = sources.Where(source => source.Error is not null).ToArray();
        if (failures.Length == sources.Length)
            throw new AggregateException("两个平台的模组资料均未能加载。", failures.Select(source => source.Error!));
        // 等待另一平台时正文可能已经补齐，优先使用最新资料。
        var combined = pair.Combine(_catalog.Find(pair.Modrinth.Id) ?? sources[0].Project,
            _catalog.Find(pair.CurseForge.Id) ?? sources[1].Project);
        if (!loadVersions) return combined with { Files = Project.Files };
        SourceLoadNotice = failures.Length == 0 ? "" : $"暂时无法读取 {failures[0].Project.Source} 的版本，已显示可用文件。";
        return combined;
    }
    public void UpdateProject(ResourceProject project)
    {
        var wanted = SelectedFile?.Id;
        project.TranslatedDescription ??= Project.TranslatedDescription;
        project.ChineseName ??= Project.ChineseName;
        project.LoadedImage ??= Project.LoadedImage;
        Project = project;
        SelectedFile = project.Files.FirstOrDefault(file => file.Id == wanted) ?? project.Files.FirstOrDefault();
        Refresh();
        _ = LoadImageAsync(project.IconUrl);
    }

    internal async Task LoadImageAsync(string? url)
    {
        if (Project.LoadedImage is not null || string.IsNullOrEmpty(url)) return;
        var image = await RemoteArtwork.LoadAsync(url, 160);
        if (image is null || Project.LoadedImage is not null) return;
        Project.LoadedImage = image;
        Refresh();
    }
    private async Task EnsureExpandedAsync()
    {
        if(_loadingDetails)return;
        _loadingDetails=true;Changed(nameof(DependencyStatus));
        try
        {
            // CurseForge 的搜索摘要可能已包含部分文件，仍需统一走详情缓存补齐。
            if (!IsCrossPlatform || !HasFiles)
                UpdateProject(await LoadVersionsAsync());
            await ResolveDependenciesAsync();
        }
        catch(Exception error){_dependencyError=FocusMinecraftLauncher.Infrastructure.Runtime.RuntimeSupport.Error(error);}
        finally{_loadingDetails=false;Changed(nameof(DependencyStatus));}
    }
    internal async Task ResolveDependenciesAsync()
    {
        var selected=SelectedFile;_dependencyError="";
        Dependencies.Clear();
        Changed(nameof(HasDependencies));
        Changed(nameof(DependencyStatus));
        try { if(selected!=null) await _catalog.EnsureDependenciesAsync(selected); }
        catch(Exception error)
        {
            if (!ReferenceEquals(selected, SelectedFile)) return;
            _dependencyError="前置资料加载失败，请重新选择文件重试。";
            System.Diagnostics.Trace.TraceWarning("前置资料读取失败：{0}", error.GetType().Name);
        }
        if(!ReferenceEquals(selected,SelectedFile))return;
        Dependencies.Clear();
        foreach (var dependency in selected?.EffectiveDependencies ?? [])
            if (_catalog.Find(dependency.ProjectId) is { } project) Dependencies.Add(new(project, dependency, _open));
        IsDependenciesExpanded = Dependencies.Count <= 2;
        Changed(nameof(HasDependencies)); Changed(nameof(DependencyStatus));
    }
}
