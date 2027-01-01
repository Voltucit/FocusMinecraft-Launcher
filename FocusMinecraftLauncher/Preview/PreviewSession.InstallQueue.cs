using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Downloads.Models;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Infrastructure.Runtime;

namespace FocusMinecraftLauncher.Preview;

internal enum InstallationOrigin { Game, LocalPack, Modrinth, CurseForge }

// 仅保存重建任务所需的信息。在线资源记录平台编号，由平台重新提供下载地址。
internal sealed record PendingInstallation
{
    public InstallationOrigin Origin { get; init; }
    public string Name { get; init; } = "";
    public string Root { get; init; } = "";
    public string TargetId { get; init; } = "";
    public string Game { get; init; } = "";
    public string Loader { get; init; } = "";
    public string LoaderVersion { get; init; } = "";
    public string OptiFine { get; init; } = "";
    public string ProjectId { get; init; } = "";
    public string VersionId { get; init; } = "";
    public string FileName { get; init; } = "";
    public string ArchivePath { get; init; } = "";
    public string ArchiveSha256 { get; init; } = "";
    public VersionIsolationMode Isolation { get; init; }
    public bool ComponentsInstalled { get; init; }
    public bool Paused { get; init; }

    public (long ProjectId, long FileId) GetCurseForgeIds()
    {
        var projectId = ProjectId.StartsWith("cf-", StringComparison.Ordinal) ? ProjectId[3..] : ProjectId;
        var versionId = VersionId.StartsWith("cf:", StringComparison.Ordinal) ? VersionId[3..] : VersionId;
        if (!long.TryParse(projectId, out var project) || project <= 0 || !long.TryParse(versionId, out var version) || version <= 0)
            throw new InvalidDataException("CurseForge 整合包编号无效。");
        return (project, version);
    }
}

public sealed partial class PreviewSession
{
    private const string InstallationQueueKey = "pendingInstallations";

    public UiCommand ForgetInstallation { get; private set; } = null!;

    private void RestorePendingInstallations()
    {
        ForgetInstallation = new(async item =>
        {
            if (item is not PreviewTask { CanForgetInstallation: true } task || _operations.ContainsKey(task)) return;
            task.ForgettingInstallation = true;
            task.Refresh();
            SignalTasks();
            try
            {
                await SaveInstallationQueueAsync();
                Tasks.Remove(task);
                _retryOperations.Remove(task);
                _executions.Remove(task);
                if (ReferenceEquals(_active, task)) _active = null;
                NotifyTask($"已移除「{task.Name}」的安装记录。", false);
            }
            catch (IOException error)
            {
                task.ForgettingInstallation = false;
                UpdateInstallationQueue();
                NotifyTask(error.Message, true);
            }
            finally
            {
                task.ForgettingInstallation = false;
                task.Refresh();
                SignalTasks();
            }
        }, item => item is PreviewTask { CanForgetInstallation: true } task && !_operations.ContainsKey(task));

        if (_configuration.ReadNode(InstallationQueueKey) is not JsonArray records) return;
        foreach (var record in records)
        {
            try
            {
                var plan = record.Deserialize<PendingInstallation>()
                    ?? throw new InvalidDataException("安装记录为空。");
                ValidateInstallationRecord(plan);
                if (plan.TargetId.Length > 0 && IsInstallationTargetReserved(plan.Root, plan.TargetId)) continue;
                var item = new PreviewTask(InstallationKind(plan), plan.Name, plan.Game)
                {
                    Root = plan.Root, InstanceId = plan.TargetId, Installation = plan,
                    State = plan.Paused ? "已暂停" : "待继续",
                    Stage = plan.ComponentsInstalled ? "游戏组件已安装，继续时将核对整合包资源。"
                        : plan.ArchiveSha256.Length > 0 ? "继续时将校验已保存的整合包。"
                        : "继续时将重新检查文件，未完成的文件需要重新下载。"
                };
                _retryOperations[item] = RunInstallationAsync;
                Tasks.Add(item);
            }
            catch (Exception error) when (error is JsonException or IOException or ArgumentException or NotSupportedException)
            { Log("无法读取待继续的安装记录：" + RuntimeSupport.Error(error)); }
        }
    }

    private static PreviewTaskKind InstallationKind(PendingInstallation plan) =>
        plan.Origin == InstallationOrigin.Game ? PreviewTaskKind.Install : PreviewTaskKind.Import;

    private PreviewTask EnqueueInstallation(PendingInstallation plan)
    {
        ValidateInstallationRecord(plan);
        return EnqueueCore(InstallationKind(plan), plan.Name, plan.Game, plan.Root, plan.TargetId,
            RunInstallationAsync, plan);
    }

    private void UpdateInstallationQueue()
    {
        var queue = JsonSerializer.SerializeToNode(Tasks
            .Where(task => task.Installation != null && !task.ForgettingInstallation)
            .Select(task => task.Installation! with { Paused = task.State == "已暂停" }).ToArray());
        var incomplete = new JsonArray(_incomplete.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray());
        _configuration.ChangeLauncher(document =>
        {
            document[InstallationQueueKey] = queue;
            document["incompleteInstallations"] = incomplete;
        });
    }

    private async Task SaveInstallationQueueAsync()
    {
        UpdateInstallationQueue();
        if (!await _configuration.FlushAsync())
            throw new IOException("无法保存安装记录。请检查启动器配置目录的写入权限后重试。");
    }

    private bool IsInstallationTargetReserved(string root, string id, PreviewTask? except = null) =>
        Tasks.Any(task => task != except && (task.IsActive || task.Installation != null) && task.InstanceId.Length > 0
            && string.Equals(InstanceStore.Key(task.Root, task.InstanceId), InstanceStore.Key(root, id), StringComparison.OrdinalIgnoreCase));

    private static bool IsFileName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static void ValidateInstallationRecord(PendingInstallation plan)
    {
        if (!Enum.IsDefined(plan.Origin) || !Enum.IsDefined(plan.Isolation) || string.IsNullOrWhiteSpace(plan.Name)
            || string.IsNullOrWhiteSpace(plan.Root) || !Path.IsPathFullyQualified(plan.Root)
            || plan.TargetId == null || (plan.TargetId.Length > 0 && !IsFileName(plan.TargetId))
            || plan.Game == null || plan.ArchivePath == null || plan.ArchiveSha256 == null)
            throw new InvalidDataException("安装记录缺少有效的目标目录。");

        if ((plan.Origin == InstallationOrigin.Game && (!IsFileName(plan.TargetId) || !IsFileName(plan.Game)
                || plan.Loader == null || plan.LoaderVersion == null || plan.OptiFine == null))
            || (plan.Origin == InstallationOrigin.LocalPack && (!IsFileName(plan.TargetId) || !Path.IsPathFullyQualified(plan.ArchivePath)))
            || (plan.Origin is InstallationOrigin.Modrinth or InstallationOrigin.CurseForge
                && (!IsFileName(plan.FileName) || !IsFileName(plan.ProjectId) || !IsFileName(plan.VersionId))))
            throw new InvalidDataException("安装记录缺少有效的资源或版本信息。");
    }

    private void ValidateInstallationTarget(PendingInstallation plan)
    {
        var target = ModpackArchive.SafePath(plan.Root, "versions/" + plan.TargetId);
        if (!Directory.Exists(target) || _incomplete.Contains(InstanceStore.Key(plan.Root, plan.TargetId))) return;
        // 允许把自动补装的原版父版本登记为正式的纯原版游戏。
        if (plan.Origin == InstallationOrigin.Game && plan.Loader is ("" or "原版")
            && plan.TargetId.Equals(plan.Game, StringComparison.OrdinalIgnoreCase)
            && !File.Exists(Path.Combine(target, InstanceStore.FileName))) return;
        throw new IOException("目标游戏目录已被占用。请在任务记录中移除此记录，再用其他名称安装。");
    }

    private async Task RunInstallationAsync(PreviewTask task, CancellationToken token)
    {
        var plan = task.Installation ?? throw new InvalidOperationException("安装记录已移除。");
        if (plan.Isolation != SavedSettings.VersionIsolation)
        {
            var mode = plan.Isolation switch
            {
                VersionIsolationMode.All => "全部隔离",
                VersionIsolationMode.ModdedOnly => "仅 Mod 版本隔离",
                _ => "不隔离"
            };
            throw new InvalidOperationException($"版本隔离设置已改变。请将“版本隔离”切回“{mode}”后继续。");
        }
        if (plan.TargetId.Length > 0 && IsInstallationTargetReserved(plan.Root, plan.TargetId, task))
            throw new InvalidOperationException("目标游戏正在处理其他任务，请稍后继续。");
        if (plan.Origin == InstallationOrigin.Game)
            await RunGameInstallationAsync(plan, task, token);
        else
            await RunPackInstallationAsync(plan, task, token);
    }

    private void QueueOnlinePack(ResourceFileItem file, string root, string version, InstallationOrigin origin)
    {
        var plan = new PendingInstallation
        {
            Origin = origin, Root = root, Name = file.FileName, FileName = file.FileName,
            ProjectId = file.ProjectId, VersionId = version, Isolation = SavedSettings.VersionIsolation
        };
        if (Tasks.Any(item => item.Installation is { } old && old.Origin == origin && old.ProjectId == plan.ProjectId
            && old.VersionId == plan.VersionId && old.FileName == plan.FileName
            && string.Equals(old.Root, root, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("这个整合包已有任务，请在任务记录中查看。");
        EnqueueInstallation(plan);
    }

    private string OnlineArchivePath(PendingInstallation plan) => ModpackArchive.SafePath(_configuration.ConfigDirectory,
        $"Downloads/InstallQueue/{plan.Origin}/{plan.ProjectId}/{plan.VersionId}/{plan.FileName}");

    private async Task RunPackInstallationAsync(PendingInstallation plan, PreviewTask task, CancellationToken token)
    {
        var timing = new LaunchTiming("下载整合包");
        try
        {
            await InstallPackAsync(plan, task, timing, token);
        }
        finally
        {
            var sample = timing.Finish();
            var phases = string.Join("，", sample.Phases.Where(p => p.Elapsed.TotalMilliseconds >= 1)
                .Select(p => $"{p.Name} {p.Elapsed.TotalSeconds:F2}s"));
            Log($"整合包安装耗时 [{plan.Name}] 共 {sample.Elapsed.TotalSeconds:F2}s（{phases}）");
        }
    }

    private async Task InstallPackAsync(PendingInstallation plan, PreviewTask task, LaunchTiming timing, CancellationToken token)
    {
        var path = plan.Origin == InstallationOrigin.LocalPack ? plan.ArchivePath : OnlineArchivePath(plan);
        if (plan.Origin != InstallationOrigin.LocalPack && (plan.ArchiveSha256.Length == 0 || !File.Exists(path)))
            await DownloadQueuedPackAsync(plan, path, task, token);

        timing.Enter("校验整合包");
        Report(task, "校验整合包文件");
        await using var archive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(archive, token));
        if (plan.ArchiveSha256.Length > 0 && !string.Equals(hash, plan.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("整合包文件已变化。请放回原文件，或移除此记录后重新导入。");
        if (plan.ArchiveSha256.Length == 0)
        {
            plan = plan with { ArchiveSha256 = hash };
            task.Installation = plan;
            await SaveInstallationQueueAsync();
        }

        timing.Enter("读取清单");
        Report(task, "读取整合包清单");
        archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        var (manifest, overrides) = await Task.Run(() => ModpackArchive.ReadContents(zip), token);
        if (plan.Game.Length > 0 && manifest.Minecraft != plan.Game)
            throw new InvalidDataException("整合包的游戏版本与原安装记录不同。");
        token.ThrowIfCancellationRequested();
        // 在线下载在选择文件时已确认安装。首次读取清单后分配实例名，继续任务时复用原目标。
        if (plan.Origin is (InstallationOrigin.Modrinth or InstallationOrigin.CurseForge) && plan.TargetId.Length == 0)
        {
            var name = AvailablePackInstanceName(plan.Root, manifest.Name);
            plan = plan with { TargetId = name, Game = manifest.Minecraft };
            task.Installation = plan;
            task.InstanceId = name;
            await SaveInstallationQueueAsync();
        }
        var request = new PackImportRequest(manifest, plan.Root, plan.TargetId);
        // 封面不依赖游戏文件，和安装并行。失败或超时不阻塞主要资源。
        using var artwork = CancellationTokenSource.CreateLinkedTokenSource(token);
        artwork.CancelAfter(TimeSpan.FromSeconds(12));
        var icon = LoadPackIconAsync(plan, artwork.Token);
        try
        {
            await InstallModpackAsync(overrides, request, task, token, icon, timing);
        }
        finally
        {
            await artwork.CancelAsync();
            await icon;
        }
    }

    private async Task<BitmapSource?> LoadPackIconAsync(PendingInstallation plan, CancellationToken token)
    {
        if (plan.Origin != InstallationOrigin.Modrinth ||
            File.Exists(Path.Combine(plan.Root, "versions", plan.TargetId, "fmlauncher.pack-icon.png"))) return null;
        try
        {
            var project = await CommunitySource.NewClient().GetProjectAsync(plan.ProjectId, token);
            return await RemoteArtwork.LoadAsync(project.IconUrl, token) as BitmapSource;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception error)
        {
            Log("读取整合包图标失败：" + RuntimeSupport.Error(error));
            return null;
        }
    }

    private async Task DownloadQueuedPackAsync(PendingInstallation plan, string path, PreviewTask task, CancellationToken token)
    {
        task.DownloadSourceSetting = CommunitySource.Current.Name;
        Report(task, "读取整合包下载信息");
        if (plan.Origin == InstallationOrigin.Modrinth)
        {
            var client = CommunitySource.NewClient();
            var version = await DownloadRecovery.ReadAsync(() => client.GetVersionAsync(plan.VersionId, token), token);
            var file = version.Files.SingleOrDefault(file => file.Filename == plan.FileName);
            if (version.ProjectId != plan.ProjectId || file == null)
                throw new InvalidDataException("Modrinth 未返回原任务中的整合包文件。");
            await DownloadRecovery.RetryAsync(_ =>
                client.DownloadAsync(file, path, progress => Report(task, "下载整合包", file: progress), token),
                token, retries: 1, onRetry: () => Report(task, "网络不稳定，正在重试下载整合包"));
        }
        else
        {
            var (project, version) = plan.GetCurseForgeIds();
            var file = await new CurseForgeClient().GetFileAsync(project, version, token);
            if (file.Id != version || file.FileName != plan.FileName)
                throw new InvalidDataException("CurseForge 未返回原任务中的整合包文件。");
            var request = CurseForgeRequest(CurseForgeItem(project, file, DownloadSection.Modpacks), path);
            await DownloadRecovery.RetryAsync(_ =>
                FMCore.Downloads.FileDownloader.DownloadAsync(request, progress => Report(task, "下载整合包", file: progress), token),
                token, retries: 1, onRetry: () => Report(task, "网络不稳定，正在重试下载整合包"));
        }
    }
}
