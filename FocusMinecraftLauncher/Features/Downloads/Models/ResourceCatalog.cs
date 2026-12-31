using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Presentation;
using FMCore.ModsResources;

namespace FocusMinecraftLauncher.Features.Downloads.Models;

/// <summary>FMCore Modrinth 公开接口适配，并转发 CurseForge 镜像接口；模型仅包含真实服务响应，不注入演示条目。</summary>
public sealed class ResourceCatalog : IDisposable
{
    /// <summary>每次取用都按当前设置建客户端，改完下载源不必重启启动器。</summary>
    public ModrinthClient Client => CommunitySource.NewClient();
    public CurseForgeClient CurseForge { get; } = new();
    private readonly Dictionary<string, ResourceProject> _projects = [];
    private readonly HashSet<string> _loaded=[];
    private readonly HashSet<string> _projectLoaded=[];
    private readonly HashSet<string> _completeCurseForgeFiles = [];
    private readonly HashSet<string> _refreshMetadata = [];
    // FMCore 的 TeamMembers 不参与默认 JSON 序列化，需连同正文单独保留。
    private sealed record ProjectInfo(ModrinthProject Project, IReadOnlyList<ModrinthTeamMember> Members);
    private readonly Dictionary<string,Task> _dependencyLoads=[];
    private readonly ConcurrentDictionary<string,Task<ResourceProject>> _detailLoads=[];
    private readonly ConcurrentDictionary<string,Task<ResourceProject>> _projectLoads=[];
    public IReadOnlyCollection<ResourceProject> Projects => _projects.Values;
    public ResourceProject? Find(string id) => _projects.GetValueOrDefault(id);

    // 预热或读缓存时也保留搜索结果，后续可独立补齐介绍和文件列表。
    internal void RememberSearchResult(ResourceProject project)
    {
        _projects.TryAdd(project.Id, project);
        if (!project.Id.StartsWith("cf-", StringComparison.Ordinal)) return;
        // CurseForge 搜索响应包含项目资料以及最新文件。
        if (project.Files.Count > 0 && ReferenceEquals(Find(project.Id), project))
            _projectLoaded.Add(project.Id);
    }
    public static ModrinthResourceType Type(DownloadSection section) => section switch
    { DownloadSection.Modpacks => ModrinthResourceType.Modpack, DownloadSection.Datapacks => ModrinthResourceType.DataPack, DownloadSection.Resourcepacks => ModrinthResourceType.ResourcePack, DownloadSection.Shaders => ModrinthResourceType.Shader, _ => ModrinthResourceType.Mod };
    public static DownloadSection Section(string type) => type switch
    { "modpack" => DownloadSection.Modpacks, "datapack" => DownloadSection.Datapacks, "resourcepack" => DownloadSection.Resourcepacks, "shader" => DownloadSection.Shaders, _ => DownloadSection.Mods };
    public ResourceProject FromHit(ModrinthSearchHit hit, DownloadSection section)
    {
        if (!_refreshMetadata.Contains(hit.ProjectId) && _projects.TryGetValue(hit.ProjectId, out var old)) return old;
        var project = new ResourceProject(hit.ProjectId, section, hit.Title, [], hit.Description, hit.Tags.Select(t => t.DisplayName).ToArray(), hit.Versions.ToArray(),
            hit.Categories.Where(c => c is "fabric" or "forge" or "neoforge" or "quilt" or "iris" or "optifine").ToArray(), hit.Author, "Modrinth", hit.Downloads, DateOnly.FromDateTime(hit.UpdatedAt.Date), null)
        { IconUrl = hit.IconUrl, Slug = hit.Slug };
        _projects[project.Id] = project; return project;
    }
    /// <summary>同一资源的详情和文件列表由卡片展开与详情页共用。</summary>
    public Task<ResourceProject> LoadAsync(string id, CancellationToken token = default)
    {
        var key=Normalize(id);
        if(_projects.TryGetValue(key,out var alias))key=alias.Id;
        if(_projects.TryGetValue(key,out var cached)&&_loaded.Contains(key))return Task.FromResult(cached);
        var load=_detailLoads.GetOrAdd(key,LoadCoreAsync);
        return token.CanBeCanceled?load.WaitAsync(token):load;
    }
    /// <summary>只取项目正文、图库与作者，让详情页首屏先出内容；文件列表由 LoadAsync 并行补齐。</summary>
    public Task<ResourceProject> LoadProjectAsync(string id, CancellationToken token = default)
    {
        var key=Normalize(id);
        if(_projects.TryGetValue(key,out var alias))key=alias.Id;
        if(_projects.TryGetValue(key,out var cached)&&_projectLoaded.Contains(key))return Task.FromResult(cached);
        var load=_projectLoads.GetOrAdd(key,LoadProjectCoreAsync);
        return token.CanBeCanceled?load.WaitAsync(token):load;
    }
    private async Task<ResourceProject> LoadProjectCoreAsync(string key)
    {
        try
        {
            _projects.TryGetValue(key,out var previous);
            if(key.StartsWith("cf-",StringComparison.Ordinal))
            {
                var mod = await ResourceMetadataCache.GetAsync("cf-project-v2:" + key,
                    () => CurseForge.GetModAsync(long.Parse(key[3..], CultureInfo.InvariantCulture), CancellationToken.None),
                    _refreshMetadata.Contains(key));
                var project=FromCurseForge(mod,previous?.Category??DownloadSection.Mods);
                _projectLoaded.Add(key);
                return project;
            }
            var snapshot = await ResourceMetadataCache.GetAsync("project:" + key, async () =>
            {
                var info = await CommunitySource.BrowseAsync((client, ct) => client.GetProjectAsync(key, ct), headStartMs: 1200);
                return new ProjectInfo(info, info.TeamMembers);
            }, _refreshMetadata.Contains(key));
            var detail = snapshot.Project with { TeamMembers = snapshot.Members };
            var result=new ResourceProject(detail.Id, detail.Loaders.Contains("datapack")?DownloadSection.Datapacks:Section(detail.ProjectType), detail.Title, [], detail.Description, detail.Tags.Select(t => t.DisplayName).ToArray(), detail.GameVersions.ToArray(), detail.Loaders.ToArray(),
                string.Join(" / ", detail.Authors.Select(a => a.DisplayName)), "Modrinth", detail.Downloads, DateOnly.FromDateTime(detail.UpdatedAt.Date), null)
            {
                Body = detail.Body, IconUrl = detail.IconUrl, Slug = detail.Slug,
                Gallery = detail.Gallery.Select(g => new ResourceGalleryImage(g.Url, g.OriginalImageUrl)).ToArray()
            };
            // 详情和版本可能并发加载；后完成的详情请求不能把已经补好的文件列表覆盖成空。
            var existing=_projects.GetValueOrDefault(key);
            result.Files=existing?.Files is {Count:>0} files?files:previous?.Files??[];
            _projects[key]=result;
            _projectLoaded.Add(key);
            return result;
        }
        finally{_projectLoads.TryRemove(key,out _);}
    }
    /// <summary>文件列表已就绪，项目正文独立按需加载。</summary>
    public bool IsLoaded(string id)
    {
        var key=Normalize(id);
        if(_projects.TryGetValue(key,out var alias))key=alias.Id;
        return _loaded.Contains(key);
    }
    /// <summary>丢弃详情缓存，让下一次打开重新读取项目与版本；保留已有文件供网络失败时回退。</summary>
    public void Invalidate(string id)
    {
        var key=Normalize(id);
        if(_projects.TryGetValue(key,out var alias))key=alias.Id;
        _loaded.Remove(key);
        _projectLoaded.Remove(key);
        _completeCurseForgeFiles.Remove(key);
        _refreshMetadata.Add(key);
        _detailLoads.TryRemove("all-versions:" + key, out _);
        _detailLoads.TryRemove(key,out _);
        _projectLoads.TryRemove(key,out _);
    }
    private static string Normalize(string id)=>
        id.StartsWith("cf-",StringComparison.Ordinal)
            ?"cf-"+long.Parse(id[3..],CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            :id;
    private async Task<ResourceProject> LoadCoreAsync(string key)
    {
        var id=key;
        try
        {
            if(id.StartsWith("cf-",StringComparison.Ordinal))
                return await LoadCurseForgeAsync(id);
            if(_projects.TryGetValue(id,out var alias))id=alias.Id;
            if(_projects.TryGetValue(id,out var cached)&&_loaded.Contains(id))return cached;
            // 搜索结果已经包含项目类型和名称。展开列表卡片只取文件，详情页另行拉取正文与作者。
            var projectTask = cached is { Source: "Modrinth" } ? Task.FromResult(cached) : LoadProjectAsync(id);
            var versionsTask = ResourceMetadataCache.GetAsync("versions:" + id,
                () => CommunitySource.BrowseAsync((client, ct) => client.GetVersionsAsync(id, cancellationToken: ct)),
                _refreshMetadata.Contains(id), list => list.Count > 0);
            await Task.WhenAll(projectTask, versionsTask);
            // 正文可能先到，始终在最新的项目资料上附加文件。
            var result = _projects.GetValueOrDefault(id) ?? await projectTask;
            var versions = await versionsTask;
            if (versions.Count > 0 || result.Files.Count == 0) AttachFiles(result, versions);
            // 空文件列表不写入已加载缓存，下一次打开或点重试会重新请求版本。
            if (result.Files.Count > 0)
            {
                _loaded.Add(id);
                _refreshMetadata.Remove(id);
            }
            return result;
        }
        finally{_detailLoads.TryRemove(key,out _);}
    }
    private static void AttachFiles(ResourceProject project,IReadOnlyList<ModrinthVersion> versions)
    {
        var files=new List<ResourceFileItem>();
        foreach(var version in versions)
        {
            IReadOnlyList<ResourceDependency>? dependencies=version.Dependencies.Any(d=>d.ProjectId==null&&d.VersionId==null)?null:version.Dependencies.Where(d=>d.DependencyType is "required" or "optional").Select(d=>new ResourceDependency(d.ProjectId??d.VersionId!,d.VersionId??"由兼容版本决定",d.DependencyType=="required",version.GameVersions.ToArray(),string.Join(" / ",version.Loaders),"")).ToArray();
            foreach(var file in SelectInstallable(version.Files))
                files.Add(new(version.Id+":"+file.Filename,version.VersionNumber,file.Filename,version.GameVersions.ToArray(),version.Loaders.Count>0?string.Join(" / ",version.Loaders):null,
                    DateOnly.FromDateTime(version.PublishedAt.Date),file.Size,null,dependencies)
                {
                    DownloadFile = file, CoreVersion = version, ProjectId = project.Id, Section = project.Category,
                    Loaders = version.Loaders.ToArray(), PublishedAt = version.PublishedAt,
                    ReleaseType = version.VersionType?.ToLowerInvariant() switch
                    {
                        "release" => ResourceReleaseType.Release,
                        "beta" => ResourceReleaseType.Beta,
                        "alpha" => ResourceReleaseType.Alpha,
                        _ => ResourceReleaseType.Unknown
                    }
                });
        }
        project.Files=files;
    }

    // ---------------- CurseForge（经 mcimirror 转发，无需官方 Key） ----------------
    public async Task<(IReadOnlyList<ResourceProject> Items, long Total)> SearchCurseForgeAsync(DownloadSection section, string query,
        string? version, string? loader, int offset, int limit, CancellationToken token, int? categoryId = null,
        bool background = false, bool fresh = false)
    {
        var key = string.Join('\x1f', "cf-search-v2", section, query, version, loader, categoryId, offset, limit);
        var page = await ResourceMetadataCache.GetAsync(key,
            () => CurseForge.SearchAsync(section, query, version, loader, offset, limit, token, categoryId, background), fresh);
        if (fresh)
            foreach (var mod in page.Mods) Invalidate("cf-" + mod.Id);
        return (page.Mods.Select(mod => FromCurseForge(mod, section)).ToArray(), page.Total);
    }

    public ResourceProject FromCurseForge(CurseForgeMod mod, DownloadSection section)
    {
        var key = "cf-" + mod.Id;
        if (mod.ClassId == CurseForgeClient.ClassId(DownloadSection.Modpacks)) section = DownloadSection.Modpacks;
        if (_projects.TryGetValue(key, out var existing) && _loaded.Contains(key))
        {
            if (existing.Category == section) return existing;
            Invalidate(key);
        }
        var project = new ResourceProject(key, section, mod.Name, [], mod.Summary, mod.Categories, null, null,
            mod.Author, "CurseForge", mod.Downloads, mod.Updated, null)
        { Files = mod.LatestFiles.Where(Installable).Select(file => FileItem(key, file, section)).ToArray(), IconUrl = mod.Icon, Slug = mod.Slug };
        _projects[key] = project;
        return project;
    }

    /// <summary>打开版本详情时补齐 CurseForge 的所有分页，搜索卡片仍只读取首批。</summary>
    internal Task<ResourceProject> LoadAllVersionsAsync(string id, CancellationToken token)
    {
        if (!id.StartsWith("cf-", StringComparison.Ordinal)) return LoadAsync(id, token);
        if (_completeCurseForgeFiles.Contains(id) && Find(id) is { } cached) return Task.FromResult(cached);
        var key = "all-versions:" + id;
        return _detailLoads.GetOrAdd(key, _ => LoadCompleteCurseForgeAsync(id, key)).WaitAsync(token);
    }

    private async Task<ResourceProject> LoadCompleteCurseForgeAsync(string id, string loadKey)
    {
        try
        {
            var projectTask = LoadProjectAsync(id);
            var filesTask = ResourceMetadataCache.GetAsync("cf-all-versions-v2:" + id,
                () => CurseForge.GetFilesAsync(long.Parse(id[3..], CultureInfo.InvariantCulture), null, null,
                    CancellationToken.None, allPages: true), _refreshMetadata.Contains(id), list => list.Count > 0);
            await Task.WhenAll(projectTask, filesTask);
            var project = Find(id) ?? await projectTask;
            var files = await filesTask;
            project.Files = files.Where(Installable).Select(file => FileItem(id, file, project.Category))
                .Concat(project.Files).DistinctBy(file => file.Id).OrderByDescending(file => file.Date).ToArray();
            _projects[id] = project;
            _loaded.Add(id);
            _completeCurseForgeFiles.Add(id);
            _refreshMetadata.Remove(id);
            return project;
        }
        finally { _detailLoads.TryRemove(loadKey, out _); }
    }

    /// <summary>加载项目资料和首批文件。</summary>
    private async Task<ResourceProject> LoadCurseForgeAsync(string key)
    {
        var id = long.Parse(key[3..], CultureInfo.InvariantCulture);
        var projectTask = LoadProjectAsync(key);
        var filesTask = ResourceMetadataCache.GetAsync("cf-versions-v2:" + key,
            () => CurseForge.GetFilesAsync(id, null, null, CancellationToken.None),
            _refreshMetadata.Contains(key), list => list.Count > 0);
        await Task.WhenAll(projectTask, filesTask);

        if (_completeCurseForgeFiles.Contains(key) && Find(key) is { } complete) return complete;
        var project = await projectTask;
        var files = await filesTask;
        project.Files = files.Where(Installable).Select(file => FileItem(key, file, project.Category)).Concat(project.Files)
            .DistinctBy(file => file.Id).OrderByDescending(file => file.Date).ToArray();
        _projects[key] = project;
        _loaded.Add(key);
        _refreshMetadata.Remove(key);
        return project;
    }

    private static ResourceFileItem FileItem(string projectId, CurseForgeFile file, DownloadSection section)
    {
        var dependencies = file.Dependencies.Where(item => item.Required || item.Optional)
            .Select(item => new ResourceDependency("cf-" + item.ModId, "按目标游戏选择兼容版本", item.Required, file.GameVersions, null, "")).ToArray();
        return new ResourceFileItem("cf:" + file.Id, file.DisplayName.Length > 0 ? file.DisplayName : file.FileName, file.FileName,
            file.GameVersions, file.Loaders.Length > 0 ? string.Join(" / ", file.Loaders) : null, file.Date, file.FileLength,
            file.Downloads, dependencies.Length > 0 ? dependencies : null)
        {
            ProjectId = projectId,
            Loaders = file.Loaders,
            Section = section,
            PublishedAt = file.PublishedAt,
            ReleaseType = file.ReleaseType switch
            {
                1 => ResourceReleaseType.Release,
                2 => ResourceReleaseType.Beta,
                3 => ResourceReleaseType.Alpha,
                _ => ResourceReleaseType.Unknown
            },
            Download = new ResourceDownload(file.FileName, CurseForgeClient.Rewrite(file.DownloadUrl), file.FileLength, file.Sha1),
            CurseForgeDependencies = file.Dependencies
        };
    }

    private static bool Installable(CurseForgeFile file) =>
        !string.IsNullOrWhiteSpace(file.DownloadUrl)
        && !file.FileName.EndsWith(".pom", StringComparison.OrdinalIgnoreCase)
        && !file.FileName.EndsWith(".module", StringComparison.OrdinalIgnoreCase)
        && !file.FileName.EndsWith("-sources.jar", StringComparison.OrdinalIgnoreCase)
        && !file.FileName.EndsWith("-javadoc.jar", StringComparison.OrdinalIgnoreCase);

    /// <summary>同一版本会附带源码、文档等不可加载的附件，装进 mods 会让加载器在启动阶段直接失败。</summary>
    private static IEnumerable<ModrinthFile> SelectInstallable(IReadOnlyList<ModrinthFile> files)
    {
        var usable = files.Where(file =>
            !file.Filename.EndsWith("-sources.jar", StringComparison.OrdinalIgnoreCase)
            && !file.Filename.EndsWith("-javadoc.jar", StringComparison.OrdinalIgnoreCase)
            && !file.Filename.EndsWith(".pom", StringComparison.OrdinalIgnoreCase)
            && !file.Filename.EndsWith(".module", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (usable.Length == 0) return usable;
        // 有主文件时只保留主文件，避免用户在同版本里选到资源包之类的次要附件。
        return usable.Any(file => file.Primary) ? usable.Where(file => file.Primary) : usable;
    }
    public async Task EnsureDependenciesAsync(ResourceFileItem file)
    {
        if(file.ResolvedDependencies!=null)return;
        if(!_dependencyLoads.TryGetValue(file.Id,out var pending))
            _dependencyLoads[file.Id]=pending=file.IsCurseForge?ResolveCurseForgeAsync(file):ResolveDependenciesAsync(file);
        try { await pending; }
        finally { if(pending.IsCompleted)_dependencyLoads.Remove(file.Id); }
    }

    /// <summary>CurseForge 的前置只有项目编号，按编号补查名称，查不到时保留“按目标游戏选择”的占位说明。</summary>
    private async Task ResolveCurseForgeAsync(ResourceFileItem file)
    {
        var dependencies = file.CurseForgeDependencies?.Where(item => item.Required || item.Optional) ?? [];
        async Task<ResourceDependency> ResolveAsync(CurseForgeDependency dependency)
        {
            var key = "cf-" + dependency.ModId;
            try
            {
                // 前置卡片只读取项目资料和图标，打开详情后再读取文件列表。
                var project = await LoadProjectAsync(key);
                project.LoadedImage ??= await RemoteArtwork.LoadAsync(project.IconUrl, 160);
            }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException or IOException or System.Threading.Tasks.TaskCanceledException)
            {
                System.Diagnostics.Trace.TraceWarning("CurseForge 前置信息读取失败：{0}", error.GetType().Name);
            }
            return new(key, "按目标游戏选择兼容版本", dependency.Required, file.GameVersions, null, "");
        }
        // 分批并行，同时保留声明顺序并限制后台查询数量。
        var resolved = new List<ResourceDependency>();
        foreach (var batch in dependencies.Chunk(3))
            resolved.AddRange(await Task.WhenAll(batch.Select(ResolveAsync)));
        file.ResolvedDependencies = resolved;
    }
    private async Task ResolveDependenciesAsync(ResourceFileItem file)
    {
        var dependencies = file.CoreVersion?.Dependencies.Where(d => d.DependencyType is "required" or "optional") ?? [];
        async Task<ResourceDependency?> ResolveAsync(ModrinthDependency dependency)
        {
            var version = dependency.VersionId is not { } versionId ? null :
                await ResourceMetadataCache.GetAsync("version:" + versionId,
                    () => CommunitySource.BrowseAsync((client, ct) => client.GetVersionAsync(versionId, ct)));
            var id = dependency.ProjectId ?? version?.ProjectId;
            if (id is null) return null;
            var project = await LoadProjectAsync(id);
            project.LoadedImage ??= await RemoteArtwork.LoadAsync(project.IconUrl, 160);
            if (dependency.ProjectId is null && dependency.VersionId is { } alias) _projects[alias] = project;
            return new(id, version?.VersionNumber ?? "按目标游戏选择兼容版本", dependency.DependencyType == "required",
                version?.GameVersions.ToArray() ?? project.GameVersions ?? [],
                string.Join(" / ", version?.Loaders ?? project.Environments ?? []),
                version == null ? "安装时选择兼容的文件版本。" : "要求指定的文件版本。");
        }
        var resolved = new List<ResourceDependency>();
        foreach (var batch in dependencies.Chunk(3))
            resolved.AddRange((await Task.WhenAll(batch.Select(ResolveAsync))).OfType<ResourceDependency>());
        file.ResolvedDependencies = resolved;
    }
    public void Dispose() { }
}

public static class RemoteArtwork
{
    private const int DefaultEdge = 480;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 16 * 1024 * 1024 };
    static RemoteArtwork() => Client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Infrastructure.Runtime.CommunitySource.UserAgent);

    private static readonly object CacheGate = new();
    private static readonly Dictionary<(int Width, string Address), Task<ImageSource?>> Pending = [];

    /// <summary>一页列表会同时出现几十张缩略图，单独限流，不跟接口请求抢同一条通道。</summary>
    private static readonly SemaphoreSlim Slots = new(6, 6);
    /// <summary>只接受 HTTPS 图片，后台解码并冻结；按目标宽度缓存，列表用缩略图、详情页才解码大图。</summary>
    public static async Task<ImageSource?> LoadAsync(string? address, CancellationToken token = default) =>
        await LoadAsync(address, DefaultEdge, token);
    public static async Task<ImageSource?> LoadAsync(string? address, int width, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(address)) return null;
        var key = (Width: width, Address: address);
        Task<ImageSource?> load;
        lock (CacheGate)
        {
            if (DecodedImages.Get<BitmapSource>(ImageArea.Community, key) is { } cached) return cached;
            // 带取消令牌的调用保留独立生命周期，列表与详情共用同尺寸的在途请求。
            if (!token.CanBeCanceled && Pending.TryGetValue(key, out var pending)) load = pending;
            else
            {
                if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https") return null;
                load = ReadImageAsync(uri, key, token);
                if (!token.CanBeCanceled) Pending.Add(key, load);
            }
        }
        try { return await load.ConfigureAwait(false); }
        finally
        {
            if (!token.CanBeCanceled)
                lock (CacheGate)
                    if (Pending.GetValueOrDefault(key) == load) Pending.Remove(key);
        }
    }

    private static async Task<ImageSource?> ReadImageAsync(Uri uri, (int Width, string Address) key, CancellationToken token)
    {
        int width = key.Width;
        try
        {
            // 磁盘保存的是原始响应，预览大图可沿用缩略图的文件。内存仍按解码尺寸区分。
            var diskKey = "icon:" + Math.Min(width, DefaultEdge) + "|" + uri.OriginalString;
            var image = await DecodedImages.DecodeAsync(() =>
            {
                var bytes = CommunityCache.ReadBytes(diskKey, TimeSpan.FromDays(7));
                if (bytes is not { Length: > 0 }) return null;
                try { return Decode(bytes, width); }
                catch (Exception error) when (IsInvalidImage(error))
                {
                    CommunityCache.RemoveBytes(diskKey);
                    return null;
                }
            }, token).ConfigureAwait(false);
            if (image == null)
            {
                var bytes = await FetchAsync(uri, token).ConfigureAwait(false);
                image = await DecodedImages.DecodeAsync(() => Decode(bytes, width), token).ConfigureAwait(false);
                if (bytes.Length <= 512 * 1024)
                    _ = Task.Run(() => CommunityCache.WriteBytes(diskKey, bytes));
            }

            token.ThrowIfCancellationRequested();
            DecodedImages.Put(ImageArea.Community, key, image);
            return image;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException || IsInvalidImage(error))
        {
            return null;
        }
    }

    private static BitmapSource Decode(byte[] bytes, int width)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return BackgroundImageStore.Decode(stream, width);
    }

    private static bool IsInvalidImage(Exception error) =>
        error is IOException or NotSupportedException or FormatException;
    /// <summary>排队取一张图，最多六个请求同时在途；第一次失败稍等重试一次。</summary>
    private static async Task<byte[]> FetchAsync(Uri uri, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            await Slots.WaitAsync(token);
            try { return await Client.GetByteArrayAsync(uri, token); }
            catch (Exception error) when (attempt == 0 && !token.IsCancellationRequested
                && (error is HttpRequestException or IOException or TaskCanceledException))
            { }
            finally { Slots.Release(); }
            await Task.Delay(250, token);
        }
    }
}
