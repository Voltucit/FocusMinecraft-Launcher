using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;
using System.Windows;
using FMCore.Downloads;
using FMCore.ModsResources;
using FocusMinecraftLauncher.Features.Downloads.Models;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Presentation.Dialogs;

namespace FocusMinecraftLauncher.Preview;

public sealed partial class PreviewSession
{
    internal bool ShouldDownloadDependencies(ResourceFileItem file) =>
        file.IsModpack || file.Section != DownloadSection.Mods || _configuration.AutoDownloadRequiredModDependencies;

    /// <summary>直接下载与二次确认共用此入口，入队时确定是否递归下载必需前置。</summary>
    public void DownloadResource(ResourceFileItem file, PreviewInstance? instance)
    {
        if (file.IsCurseForge)
        {
            DownloadCurseForgeResource(file, instance);
            return;
        }
        if (file.DownloadFile == null || file.CoreVersion == null) throw new InvalidOperationException("这个文件没有可用下载信息。");
        var pack = file.IsModpack;
        if (!pack && instance == null) throw new InvalidOperationException("请先选择目标游戏。");
        if (!pack && !file.GameVersions.Contains(instance!.Version)) throw new InvalidOperationException("所选文件不支持目标 Minecraft 版本，请选择其他文件。");
        if (pack)
        {
            if (instance != null) EnsureResourceTargetIdle(instance);
            QueueOnlinePack(file, instance?.Root ?? SelectedRoot, file.CoreVersion.Id, InstallationOrigin.Modrinth);
            return;
        }
        QueueModrinthResource(instance!, file.FileName, string.Join(" / ", file.GameVersions),
            (_, _) => Task.FromResult((file.CoreVersion!, file.DownloadFile!)), ShouldDownloadDependencies(file));
    }

    private void EnsureResourceTargetIdle(PreviewInstance instance)
    {
        var key = InstanceStore.Key(instance.Root, instance.Id);
        if (Tasks.Any(t => t.IsActive && string.Equals(InstanceStore.Key(t.Root, t.InstanceId), key, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("目标游戏正在运行或处理其他任务。");
    }

    private PreviewTask QueueModrinthResource(PreviewInstance selected, string taskName, string detail,
        Func<ModrinthClient, CancellationToken, Task<(ModrinthVersion Version, ModrinthFile File)>> selectFile,
        bool includeRequiredDependencies = true)
    {
        EnsureResourceTargetIdle(selected);
        return Enqueue(PreviewTaskKind.Resource, taskName, detail, selected.Root, selected.Id, async (task, token) =>
        {
            task.DownloadSourceSetting = CommunitySource.Current.Name;
            var client = Infrastructure.Runtime.CommunitySource.NewClient();
            ModpackArchive.EnsureInstanceWritePath(selected);
            var choice = await selectFile(client, token);
            var options = InstanceStore.Read(selected);
            var visited = new HashSet<string>();
            var projectVersions = new Dictionary<string, string>(StringComparer.Ordinal);
            var installs = new List<(ModrinthProject Project, ModrinthVersion Version, ModrinthFile File)>();
            async Task ResolveAsync(ModrinthVersion version, ModrinthFile? preferred = null)
            {
                token.ThrowIfCancellationRequested();
                if (!visited.Add(version.Id)) return;
                if(projectVersions.TryGetValue(version.ProjectId,out var chosen)&&chosen!=version.Id)
                    throw new InvalidDataException("前置资源要求同一项目的不同版本，请调整资源版本后重试。");
                projectVersions[version.ProjectId]=version.Id;
                if (!version.GameVersions.Contains(selected.Version)) throw new InvalidDataException("前置资源 " + version.Name + " 与目标游戏版本不兼容。");
                var project = await DownloadRecovery.ReadAsync(() => client.GetProjectAsync(version.ProjectId, token), token);
                if(project.ClientSide=="unsupported")throw new InvalidDataException(project.Title+"不支持客户端环境。");
                if (project.ProjectType == "mod" && !version.Loaders.Contains("datapack"))
                {
                    if (!selected.SupportsMods || !version.Loaders.Contains(selected.Loader.ToLowerInvariant())) throw new InvalidDataException(project.Title + " 与当前加载器不兼容。");
                }
                foreach(var incompatible in version.Dependencies.Where(d=>d.DependencyType=="incompatible"))
                {
                    var conflict=options.ResourcesFor(selected).FirstOrDefault(pair=>!pair.Key.EndsWith(".disabled",StringComparison.OrdinalIgnoreCase)
                        && File.Exists(ModpackArchive.SafePath(selected.GameDirectory,pair.Key))
                        && (incompatible.VersionId!=null?pair.Value.VersionId==incompatible.VersionId:pair.Value.ProjectId==incompatible.ProjectId));
                    if(conflict.Value!=null)throw new InvalidDataException(project.Title+" 与已安装资源 "+conflict.Value.Name+" 不兼容，请先在 Mod 管理中处理。");
                }
                var required = includeRequiredDependencies
                    ? version.Dependencies.Where(d => d.DependencyType == "required")
                    : [];
                foreach (var dependency in required)
                {
                    ModrinthVersion dependencyVersion;
                    if (dependency.VersionId != null) dependencyVersion = await DownloadRecovery.ReadAsync(() => client.GetVersionAsync(dependency.VersionId, token), token);
                    else if (dependency.ProjectId != null)
                    {
                        var dependencyProject = await DownloadRecovery.ReadAsync(() => client.GetProjectAsync(dependency.ProjectId, token), token);
                        var dependencyLoader = dependencyProject.ProjectType=="datapack"||dependencyProject.Loaders.Contains("datapack")&&version.Loaders.Contains("datapack")
                            ? "datapack" : dependencyProject.ProjectType=="mod"&&selected.SupportsMods ? selected.Loader.ToLowerInvariant() : null;
                        ModrinthVersion? reusable=null;
                        if(projectVersions.TryGetValue(dependency.ProjectId,out var planned))reusable=await DownloadRecovery.ReadAsync(() => client.GetVersionAsync(planned,token), token);
                        else
                        {
                            var installed=options.ResourcesFor(selected).Where(pair=>pair.Value.ProjectId==dependency.ProjectId&&pair.Value.VersionId.Length>0&&!pair.Key.EndsWith(".disabled",StringComparison.OrdinalIgnoreCase)
                                &&File.Exists(ModpackArchive.SafePath(selected.GameDirectory,pair.Key))).Select(pair=>pair.Value.VersionId).Distinct().ToArray();
                            if(installed.Length==1)
                            {
                                try{reusable=await DownloadRecovery.ReadAsync(() => client.GetVersionAsync(installed[0],token), token);}
                                catch(System.Net.Http.HttpRequestException error) when(error.StatusCode==System.Net.HttpStatusCode.NotFound){Log("原前置版本已不在资源服务中，重新选择兼容版本。");}
                            }
                        }
                        if(reusable!=null&&reusable.GameVersions.Contains(selected.Version)&&(dependencyLoader==null||reusable.Loaders.Contains(dependencyLoader)))dependencyVersion=reusable;
                        else
                        {
                            var candidates = await DownloadRecovery.ReadAsync(() => client.GetVersionsAsync(dependency.ProjectId, selected.Version, dependencyLoader, token), token);
                            dependencyVersion = candidates.FirstOrDefault() ?? throw new InvalidDataException("没有适用于当前版本的必需前置资源：" + dependency.ProjectId);
                        }
                    }
                    else throw new InvalidDataException("前置资源只提供文件名，无法确定应下载的文件：" + dependency.FileName);
                    await ResolveAsync(dependencyVersion);
                }
                installs.Add((project, version, preferred ?? version.PrimaryFile ?? throw new InvalidDataException("资源没有可下载文件。")));
            }
            await ResolveAsync(choice.Version, choice.File);
            foreach(var item in installs)
                foreach(var conflict in item.Version.Dependencies.Where(dependency=>dependency.DependencyType=="incompatible"))
                    if(conflict.VersionId!=null?installs.Any(other=>other.Version.Id==conflict.VersionId):conflict.ProjectId!=null&&projectVersions.ContainsKey(conflict.ProjectId))
                        throw new InvalidDataException(item.Project.Title+" 与所选的其他前置资源不兼容。");
            string? datapackFolder = null;
            if (installs.Any(i => i.Project.ProjectType == "datapack" || i.Version.Loaders.Contains("datapack")))
            {
                var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择目标存档文件夹", InitialDirectory = Path.Combine(selected.GameDirectory, "saves") };
                if (dialog.ShowDialog(Application.Current.MainWindow) != true) {Cancel(task); throw new OperationCanceledException(token); }
                var saves = Path.GetFullPath(Path.Combine(selected.GameDirectory, "saves")) + Path.DirectorySeparatorChar;
                if (!Path.GetFullPath(dialog.FolderName).StartsWith(saves, StringComparison.OrdinalIgnoreCase)||!File.Exists(Path.Combine(dialog.FolderName,"level.dat"))) throw new InvalidOperationException("请选择当前游戏 saves 内的存档文件夹。");
                datapackFolder = Path.Combine(dialog.FolderName, "datapacks");
            }
            var files=new List<ResourceInstallFile>();
            var format = _configuration.ReadText("downloads", "fileNameFormat", "原文件名");
            foreach (var item in installs)
            {
                var directory = item.Version.Loaders.Contains("datapack") || item.Project.ProjectType == "datapack" ? datapackFolder!
                    : Path.Combine(selected.GameDirectory, item.Project.ProjectType switch { "resourcepack" => "resourcepacks", "shader" => "shaderpacks", _ => "mods" });
                var name = format switch { "资源名称 + 版本号" => item.Project.Title + "-" + item.Version.VersionNumber + Path.GetExtension(item.File.Filename), "译名 + 原文件名" or "资源名称 + 原文件名" => "[" + item.Project.Title + "] " + item.File.Filename, _ => item.File.Filename };
                name = string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
                _ = ModpackArchive.SafePath(selected.GameDirectory,Path.GetRelativePath(selected.GameDirectory,Path.Combine(directory,name)));
                var destination = ModpackArchive.SafePath(directory, name);
                var relative = Path.GetRelativePath(selected.GameDirectory, destination).Replace('\\', '/');
                files.Add(new(relative,item.Project.Id,item.Version.Id,item.Project.Title,item.File));
            }
            var plan=await ResourceFileInstaller.PlanAsync(selected,files,token);
            if(plan.Replacements.Count>0)
            {
                var names=string.Join("\n",plan.Replacements.Take(10).Select(item=>Path.GetFileName(item.RelativePath)));
                if (!MessageDialog.Confirm("更换资源版本",
                        $"将替换 {plan.Replacements.Count} 个旧资源文件，旧文件会保留备份。\n\n{names}\n\n是否继续？",
                        "确认替换", "取消", warning: false))
                {Cancel(task);token.ThrowIfCancellationRequested();}
            }
            await ResourceFileInstaller.ApplyAsync(selected,plan,client,_configuration.ConfigDirectory,
                (stage,progress)=>Report(task,stage,progress),token,DownloadConcurrency,task.RecordDownloadHost,task);
        });
    }

    /// <summary>CurseForge 文件走镜像直链：必需前置按工程编号递归补齐，已存在的同名文件不覆盖。</summary>
    public void DownloadCurseForgeResource(ResourceFileItem file, PreviewInstance? instance)
    {
        if(file.Download==null)throw new InvalidOperationException("这个文件没有可用下载信息。");
        if (file.IsModpack)
        {
            // 队列中的版本号会用作目录名，不能包含界面标识的 cf: 前缀。
            QueueOnlinePack(file, instance?.Root ?? SelectedRoot, file.CurseForgeFileId, InstallationOrigin.CurseForge);
            return;
        }
        if (instance == null) throw new InvalidOperationException("请先选择目标游戏。");
        if (!file.GameVersions.Contains(instance.Version)) throw new InvalidOperationException("所选文件不支持目标 Minecraft 版本，请选择其他文件。");
        if (file.Section == DownloadSection.Mods && file.Loaders.Length > 0 && !file.Loaders.Contains(instance.Loader, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("所选文件不支持目标加载器，请选择其他文件。");
        EnsureResourceTargetIdle(instance);
        var includeRequiredDependencies = ShouldDownloadDependencies(file);
        var root = instance.Root;
        var targetId = instance.Id;
        if(Tasks.Any(t=>t.IsActive&&t.Kind==PreviewTaskKind.Resource&&t.Name==file.FileName&&t.Root==root&&t.InstanceId==targetId))throw new InvalidOperationException("这个文件已加入下载列表。");
        Enqueue(PreviewTaskKind.Resource, file.FileName, string.Join(" / ", file.GameVersions), root, targetId, async (task, token) =>
        {
            task.DownloadSourceSetting = CommunitySource.Current.Name;
            var selected=instance!;ModpackArchive.EnsureInstanceWritePath(selected);
            var client=new CurseForgeClient();
            var pending=new Queue<ResourceFileItem>();pending.Enqueue(file);
            var visited=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var downloads = new List<DownloadRequest>();
            var dependencyChoices = new Dictionary<long, CurseForgeFile>();
            Report(task, includeRequiredDependencies ? "解析资源与必需前置" : "解析资源");
            while(pending.Count>0)
            {
                token.ThrowIfCancellationRequested();
                var item=pending.Dequeue();
                if(!visited.Add(item.FileName))continue;
                var relative=CurseForgeFolder(item.Section)+"/"+item.FileName;
                var destination=ModpackArchive.SafePath(selected.GameDirectory,relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                downloads.Add(CurseForgeRequest(item, destination));
                if (!includeRequiredDependencies) continue;
                foreach(var dependency in item.CurseForgeDependencies?.Where(item=>item.Required)??[])
                {
                    if (!dependencyChoices.TryGetValue(dependency.ModId, out var best))
                    {
                        var candidates=await client.GetFilesAsync(dependency.ModId,selected.Version,selected.Loader,token);
                        best=candidates.Where(candidate=>candidate.Sha1 is {Length:40}&&!candidate.FileName.EndsWith(".pom",StringComparison.OrdinalIgnoreCase)&&!candidate.FileName.EndsWith(".module",StringComparison.OrdinalIgnoreCase)).OrderByDescending(candidate=>candidate.Date).FirstOrDefault();
                        if(best==null)throw new InvalidDataException($"前置资源 {dependency.ModId} 在 {selected.Version} / {selected.Loader} 没有可用文件。");
                        dependencyChoices[dependency.ModId] = best;
                    }
                    pending.Enqueue(CurseForgeItem(dependency.ModId,best,item.Section));
                }
            }
            var downloadStage = downloads.Count > 1 ? "下载资源与必需前置" : "下载资源";
            var completedDownloads = await task.RunResourceBatchAsync(ct =>
                DownloadRecovery.BatchAsync(DownloadConcurrency, threads =>
                    FileDownloader.DownloadManyAsync(downloads, threads, p => Report(task, downloadStage, p), ct),
                    ct, message => Report(task, message)), token);
            foreach (var result in completedDownloads) task.RecordDownloadHost(result.SourceHost);
        });
    }
    private static DownloadRequest CurseForgeRequest(ResourceFileItem file, string destination)
    {
        _ = long.TryParse(file.CurseForgeFileId, out var fileId);
        var download = file.Download ?? throw new InvalidDataException("资源没有下载信息。");
        var urls = CurseForgeClient.DownloadUrls(fileId, file.FileName, download.Url);
        if (urls.Length == 0) throw new InvalidDataException("资源没有可用的下载地址。");
        return new DownloadRequest { Url = urls[0], FallbackUrls = urls.Skip(1).ToArray(), FilePath = destination,
            Size = download.Size, Sha1 = download.Sha1 ?? "", UseSourcePerformance = CommunitySource.Current.AutomaticSelection,
            HeadersTimeout = TimeSpan.FromSeconds(30), IdleTimeout = TimeSpan.FromSeconds(45), Timeout = TimeSpan.FromHours(1) };
    }
    private static string CurseForgeFolder(DownloadSection section)=>section switch
    {
        DownloadSection.Shaders=>"shaderpacks",
        DownloadSection.Resourcepacks=>"resourcepacks",
        DownloadSection.Datapacks=>"datapacks",
        _=>"mods"
    };
    private static ResourceFileItem CurseForgeItem(long modId,CurseForgeFile file,DownloadSection section)=>new("cf:"+file.Id,file.DisplayName.Length>0?file.DisplayName:file.FileName,file.FileName,file.GameVersions,
        file.Loaders.Length>0?string.Join(" / ",file.Loaders):null,file.Date,file.FileLength,file.Downloads,null)
        {ProjectId="cf-"+modId,Section=section,Loaders=file.Loaders,Download=new ResourceDownload(file.FileName,CurseForgeClient.Rewrite(file.DownloadUrl),file.FileLength,file.Sha1),CurseForgeDependencies=file.Dependencies};
    private sealed record PackImportRequest(PackManifest Manifest, string Root, string InstanceName)
    {
        public Dictionary<string, string> ManualSources { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>文件选择和主窗口拖放共用校验及确认；安装失败不登记为可用实例。</summary>
    public async Task ImportModpackAsync(string path)
    {
        var root=SelectedRoot;
        try
        {
            var request=await PrepareModpackImportAsync(path,root,_lifetime.Token);
            if(request==null)return;
            EnqueueInstallation(new PendingInstallation
            {
                Origin = InstallationOrigin.LocalPack, Name = request.Manifest.Name, Game = request.Manifest.Minecraft,
                Root = root, TargetId = request.InstanceName, ArchivePath = Path.GetFullPath(path),
                Isolation = SavedSettings.VersionIsolation
            });
        }
        catch(OperationCanceledException) when(_lifetime.IsCancellationRequested) { }
        catch(Exception error){await ReportErrorAsync(error,"导入整合包","读取整合包与安装确认","整合包文件："+path);}
    }
    private async Task<PackImportRequest?> PrepareModpackImportAsync(string path, string root, CancellationToken token)
    {
        var manifest = await Task.Run(() => ModpackArchive.ReadPreview(path), token);
        token.ThrowIfCancellationRequested();
        var name = AvailablePackInstanceName(root, manifest.Name);
        var dialog = new PackImportDialog(manifest, name, manifest.OptionalResourceCount) { Owner = Application.Current.MainWindow };
        return dialog.ShowDialog() == true ? new PackImportRequest(manifest, root, name) : null;
    }

    private string AvailablePackInstanceName(string root, string packName)
    {
        var name = string.Join("_", packName.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
        if (name.Length == 0) name = "Modpack";
        if (name.Length > 80) name = name[..80].TrimEnd('.', ' ');
        _ = ModpackArchive.SafePath(root, "versions/" + name);
        var original = name;
        var suffix = 1;
        while (Directory.Exists(Path.Combine(root, "versions", name)) || IsInstallationTargetReserved(root, name))
            name = original + "-" + suffix++;
        return name;
    }
    /// <summary>在线下载与本地拖拽共用完整安装步骤；同一在线任务包含安装、取消和重试，不提前报告完成。</summary>
    private async Task InstallModpackAsync(IReadOnlyDictionary<string, ZipArchiveEntry> overrides, PackImportRequest request,
        PreviewTask task, CancellationToken token, Task<BitmapSource?> sourceIcon, LaunchTiming timing)
    {
        var manifest = request.Manifest;
        var root = request.Root;
        var instanceName = request.InstanceName;
        if (manifest.PendingCurseForgeFiles.Count > 0)
        {
            timing.Enter("解析 CurseForge 资源");
            Report(task, "解析整合包资源信息");
            // 在线任务（含恢复的队列）有确切的整合包版本，普通本地 ZIP 不能通过名称推断。
            (long ProjectId, long FileId)? packIds = task.Installation is { Origin: InstallationOrigin.CurseForge } pack
                ? pack.GetCurseForgeIds() : null;
            manifest = await Task.Run(() => ModpackArchive.ReadCurseForgeAsync(manifest, overrides, packIds, token,
                (completed, total) => Report(task, $"解析整合包资源信息 {completed}/{total}",
                    new DownloadBatchProgress(total, completed, 0, 0, 0, 0)), task.RecordDownloadNote), token);
        }
        // 等待用户补齐资源期间不占用游戏根目录写锁；任务重试仍复用本次导入的选择。
        timing.Enter("检查手动资源");
        manifest = await ResolveManualPackFilesAsync(request, manifest, task, token);
        timing.Enter("等待目录");
        if(!_rootWriters.TryGetValue(root,out var writer))_rootWriters[root]=writer=new();
        Report(task, "等待游戏目录可用");
        using var prefetch = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<IReadOnlySet<PackFile>>? pending = null;
        await writer.WaitAsync(task, token);
        var writerHeld = true;
        var baseExisted = File.Exists(Path.Combine(root, "versions", manifest.Minecraft, manifest.Minecraft + ".json"));
        try
        {
            timing.Enter("准备安装和 Java");
            var plan = task.Installation!;
            ValidateInstallationTarget(plan);
            await SetIncompleteAsync(root,instanceName,true);
            var instance=new PreviewInstance(instanceName,manifest.Name,manifest.Minecraft,manifest.Loader){Root=root,IsolationMode=SavedSettings.VersionIsolation};
            var javaOptions = InstanceStore.Read(instance);
            Report(task, "检查整合包自带的 Java");
            var bundledJava = await Task.Run(() => ModpackArchive.PrepareBundledJavaAsync(overrides, manifest, instance, javaOptions,
                DownloadConcurrency, p => Report(task, "准备整合包自带的 Java", p), token), token);
            var profile = Path.Combine(instance.Folder, instanceName + ".json");
            void RecordFile(DownloadProgress progress) => task.RecordFileProgress(progress);

            var showDownloads = false;
            task.DownloadSourceSetting = CommunitySource.Current.Name;
            if (!plan.ComponentsInstalled || !File.Exists(profile))
            {
                var includesApi = manifest.Loader == "Fabric" &&
                    (manifest.Files.Any(f => f.Client == "required" && IsFabricApi(f.Path)) || overrides.Keys.Any(IsFabricApi));
                // Fabric 未指定 API 时安装器也会写入 mods。共享目录、单并发和同名基础版本按原顺序安装。
                var overlap = instance.UsesGameIsolation && FileDownloader.CurrentNetworkConcurrency > 1
                    && !instanceName.Equals(manifest.Minecraft, StringComparison.OrdinalIgnoreCase)
                    && (manifest.Loader != "Fabric" || includesApi);
                timing.Enter(overlap ? "游戏和加载器（同时预取资源）" : "游戏和加载器");
                if (overlap)
                {
                    var initialManifest = manifest;
                    pending = Task.Run(() => ModpackArchive.DownloadIsolatedFilesAsync(initialManifest, overrides, instance,
                        DownloadConcurrency, p =>
                        {
                            if (Volatile.Read(ref showDownloads)) Report(task, "下载整合包资源", p);
                        }, RecordFile, () => !Volatile.Read(ref showDownloads), prefetch.Token), prefetch.Token);
                }
                await InstallComponentsAsync(root, instanceName, manifest.Minecraft, manifest.Loader, manifest.LoaderVersion,
                    "", task, token, javaOptions, bundledJava, includesApi);
                await RemoveAutoInstalledBaseAsync(root, manifest.Minecraft, instanceName, baseExisted);
                if (!baseExisted && !string.Equals(instanceName, manifest.Minecraft, StringComparison.OrdinalIgnoreCase))
                    MarkDependencyVersion(root, manifest.Minecraft);
                task.Installation = plan with { ComponentsInstalled = true };
                await SaveInstallationQueueAsync();
            }
            timing.Enter("剩余整合包资源");
            var options=InstanceStore.Read(instance);options.Name=manifest.Name;options.Description=manifest.Summary;
            options.Source=plan.Origin == InstallationOrigin.CurseForge || plan.ProjectId.StartsWith("cf-", StringComparison.Ordinal) ? "CurseForge 整合包" : "Modrinth 整合包";
            options.SourceProjectId=plan.ProjectId;options.SourceVersionId=plan.VersionId;
            options.GlobalJava = javaOptions.GlobalJava;
            options.JavaPath = javaOptions.JavaPath;
            while (true)
            {
                try
                {
                    IReadOnlySet<PackFile>? downloaded = null;
                    if (pending != null)
                    {
                        if (!pending.IsCompleted) Report(task, "下载整合包资源");
                        Volatile.Write(ref showDownloads, true);
                        try { downloaded = await pending; }
                        finally { pending = null; }
                        token.ThrowIfCancellationRequested();
                        if (downloaded.Count > 0) Log($"整合包并行下载完成，共 {downloaded.Count} 个文件。");
                    }
                    var stage = "准备整合包资源";
                    await Task.Run(() => ModpackArchive.InstallContentAsync(overrides, manifest, instance, options, DownloadConcurrency,
                        progress => Report(task, stage, progress), token, fileProgress: RecordFile,
                        phase: value =>
                        {
                            stage = value;
                            timing.Enter(stage);
                            Report(task, stage);
                        }, downloaded: downloaded), token);
                    break;
                }
                catch (PackDownloadUnavailableException error)
                {
                    Log("整合包自动下载来源已耗尽：" + error);
                    task.RecordDownloadNote($"{error.Files.Count} 项资源用尽自动下载来源，需要选择本地文件。");
                    // 自动来源均失败后才询问用户；不占用其他游戏任务的目录写锁。
                    timing.Enter("等待手动补齐");
                    writer.Release(); writerHeld = false;
                    manifest = await ResolveManualPackFilesAsync(request, manifest, task, token, error.Files);
                    Report(task, "等待游戏目录可用");
                    await writer.WaitAsync(task, token); writerHeld = true;
                }
            }
            timing.Enter("保存配置和刷新实例");
            token.ThrowIfCancellationRequested();
            if (!File.Exists(Path.Combine(instance.Folder, "icon.png")))
            {
                try
                {
                    if (await sourceIcon.WaitAsync(TimeSpan.FromMilliseconds(500), token) is { } bitmap)
                    {
                        var iconPath=Path.Combine(instance.Folder,"fmlauncher.pack-icon.png");
                        await Task.Run(()=>{var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));using var output=File.Create(iconPath);encoder.Save(output);},token);
                        options.PackIconPath=iconPath;
                    }
                }
                catch(Exception error) when(error is not OperationCanceledException){Log("整合包图标："+RuntimeSupport.Error(error));}
            }
            await InstanceStore.SaveAsync(instance,options);
            token.ThrowIfCancellationRequested();await SetIncompleteAsync(root,instanceName,false,task);
            if(string.Equals(root,SelectedRoot,StringComparison.OrdinalIgnoreCase))await RefreshInstancesAsync();
        }
        finally
        {
            // 游戏安装失败时先终止并等候并行写入，保留原始异常，最后才让下一个任务使用目录。
            try
            {
                if (pending != null)
                {
                    await prefetch.CancelAsync();
                    await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                }
            }
            finally
            {
                if (writerHeld) writer.Release();
            }
            NotifyInstanceContentChanged(root, instanceName);
            if (!baseExisted && !string.Equals(instanceName, manifest.Minecraft, StringComparison.OrdinalIgnoreCase))
                MarkDependencyVersion(root, manifest.Minecraft);
        }

        static bool IsFabricApi(string path)
        {
            const string prefix = "mods/fabric-api-";
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && path.Length > prefix.Length
                && char.IsAsciiDigit(path[prefix.Length]) && !path.AsSpan(prefix.Length).Contains('/')
                && path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
        }
    }
}
