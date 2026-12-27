using System.IO;
using FMCore.ModsResources;
using FocusMinecraftLauncher.Infrastructure.Authentication;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FocusMinecraftLauncher.Presentation.Dialogs;

namespace FocusMinecraftLauncher.Preview;

public sealed partial class PreviewSession
{
    private const string SkinLoaderProject = "idMHQ4n2";
    private const string SkinLoaderTask = "安装 CustomSkinLoader";
    private const string SkipSkinLoaderPrompt = "skipCustomSkinLoaderPrompt";
    private bool _checkingSkinLoader;

    internal bool InstallingSkinLoader(PreviewInstance instance) => _operations.Keys.Any(task =>
        task.IsActive && task.Kind == PreviewTaskKind.Resource && task.Name == SkinLoaderTask &&
        task.Root == instance.Root && task.InstanceId == instance.Id);

    // 仅离线换肤成功后主动询问。记住“不再提示”后，皮肤库仍可手动安装。
    internal async Task OfferSkinLoaderAsync(PreviewAccount account, PreviewInstance instance, bool manual = false)
    {
        if (_checkingSkinLoader || account.IsOnline || instance != CurrentInstance ||
            !instance.SupportsMods || string.IsNullOrWhiteSpace(instance.Version) ||
            string.IsNullOrWhiteSpace(instance.GameDirectory) || InstallingSkinLoader(instance)) return;
        if (!manual && LauncherConfiguration.Boolean(_configuration.ReadLauncher()[SkipSkinLoaderPrompt])) return;

        _checkingSkinLoader = true;
        var directory = instance.GameDirectory;
        var game = instance.Version;
        var loader = instance.Loader;
        bool SameTarget() => !_lifetime.IsCancellationRequested && Accounts.Contains(account) && !account.IsOnline &&
            instance == CurrentInstance && directory == instance.GameDirectory && game == instance.Version && loader == instance.Loader;
        try
        {
            var status = await Task.Run(() => LocalSkinStore.DetectLoader(directory), _lifetime.Token);
            if (!SameTarget()) return;
            if (status != LocalSkinStore.LoaderState.Missing)
            {
                if (manual) NotifyTask(status switch
                {
                    LocalSkinStore.LoaderState.Disabled => "请在 Mod 管理中启用 CustomSkinLoader。",
                    LocalSkinStore.LoaderState.Installed => "当前版本已安装 CustomSkinLoader。",
                    _ => "无法检查当前版本的 mods 目录，请检查目录权限。"
                }, status != LocalSkinStore.LoaderState.Installed);
                return;
            }
            if (IsEditingBlocked || instance.IsEditingContent || IsLoading)
            {
                if (manual) NotifyTask("当前版本正在使用中，请稍后再安装。", true);
                return;
            }
            if (!manual)
            {
                EnsureResourceTargetIdle(instance);
                var answer = MessageDialog.ConfirmAction("安装 CustomSkinLoader？",
                    $"离线皮肤已保存。「{instance.Name}」未检测到 CustomSkinLoader。要从 Modrinth 安装适用于 Minecraft {game} / {loader} 的版本吗？",
                    "一键安装", canSuppress: true);
                if (answer.DontAsk) _configuration.ChangeLauncher(root => root[SkipSkinLoaderPrompt] = true);
                if (!answer.Accepted || !SameTarget() || IsEditingBlocked || instance.IsEditingContent || IsLoading) return;
            }

            QueueModrinthResource(instance, SkinLoaderTask, $"{game} / {loader}", async (client, token) =>
            {
                var choice = await SelectSkinLoaderAsync(client, game, loader, token);
                if (instance.GameDirectory != directory || instance.Version != game || instance.Loader != loader ||
                    instance.IsEditingContent || !Directory.Exists(directory))
                    throw new InvalidOperationException("目标游戏已变更，请重新选择版本。");
                if (await Task.Run(() => LocalSkinStore.DetectLoader(directory), token) != LocalSkinStore.LoaderState.Missing)
                    throw new InvalidOperationException("无法确认是否需要安装，请检查 Mod 管理中的 CustomSkinLoader。");
                return choice;
            });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            NotifyTask("未能开始安装 CustomSkinLoader。" + error.Message, true);
        }
        finally { _checkingSkinLoader = false; }
    }

    private static async Task<(ModrinthVersion, ModrinthFile)> SelectSkinLoaderAsync(
        ModrinthClient client, string game, string loader, CancellationToken token)
    {
        var platform = loader.ToLowerInvariant();
        var versions = await client.GetVersionsAsync(SkinLoaderProject, game, platform, token);
        foreach (var version in versions.Where(v => v.ProjectId == SkinLoaderProject && v.GameVersions.Contains(game)
                     && v.Loaders.Contains(platform) && !v.Loaders.Contains("datapack"))
                 .OrderByDescending(v => v.VersionType == "release").ThenByDescending(v => v.PublishedAt))
        {
            if (version.PrimaryFile is { Size: > 0, Hashes.Sha1.Length: 40 } file &&
                file.Filename.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(file.Url))
                return (version, file);
        }
        throw new InvalidDataException($"未找到适用于 Minecraft {game} / {loader} 的 CustomSkinLoader，请在下载页查看其他版本。");
    }
}
