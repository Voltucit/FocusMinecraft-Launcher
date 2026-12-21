using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Presentation.Dialogs;

namespace FocusMinecraftLauncher.Preview;

public sealed partial class PreviewSession
{
    // 仅保留一份本机快照，不进入分享包、方案或自动切换规则。
    private JsonObject? _previousSkin;
    public bool HasPreviousSkin => _previousSkin?["plan"] is JsonObject;

    private JsonObject CapturePreviousSkin(SkinDetails incoming)
    {
        bool changesBackground = incoming.Wallpaper != null || incoming.WallpaperEngineTitle != null;
        var accent = IsSoftTheme ? SoftColorPresetId : IsFlatTheme ? FlatColorPresetId : GlassColorPresetId;
        return new JsonObject
        {
            ["layout"] = HomeLayout.ToString(),
            ["plan"] = JsonSerializer.SerializeToNode(SavedHomePlan, JsonSerializerOptions.Web),
            ["theme"] = ThemeKey(Theme),
            ["accent"] = incoming.Accent == null ? null : accent,
            ["background"] = changesBackground ? ActiveBackground.Path : null,
            ["backgroundName"] = changesBackground ? ActiveBackground.Name : null,
            ["project"] = changesBackground && _wallpaperEnabled ? WallpaperProject : null
        };
    }

    private void ApplySkinAccent(string id)
    {
        if (IsSoftTheme)
            SoftColorPresetId = id switch { "Purple" => "Indigo", "Cyan" => "Teal", _ => id };
        else
        {
            id = id switch { "Indigo" => "Purple", "Teal" => "Cyan", _ => id };
            if (IsFlatTheme) FlatColorPresetId = id;
            else GlassColorPresetId = id;
        }
    }

    internal async Task ApplySkinAppearanceAsync(SkinDetails details)
    {
        if (details.Accent is { } accent) ApplySkinAccent(accent);
        if (details.Wallpaper is { } path)
        {
            // 只接受通过完整校验后释放到本机的静态图片，不能直接使用清单路径。
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),
                Path.GetFullPath(Path.Combine(HomeLayoutFiles.Skin, "assets")), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            await SetCustomBackgroundAsync(path);
            if (BackgroundError.Length != 0) NotifyTask("布局已应用。" + BackgroundError, true);
        }
        else if (details.WallpaperEngineTitle is { } title && !System.Windows.SystemParameters.HighContrast)
        {
            var request = new SkinWallpaper(title, details.WallpaperWorkshopId);
            _pendingSkinWallpaper = request;
            await MatchSkinWallpaperAsync(request, null, initial: true);
        }
        if (!await _configuration.FlushAsync())
            NotifyTask("主页已应用，但外观设置未保存，请检查配置目录权限。", true);
    }

    // 只在本次会话等待订阅。切换皮肤、背景或主题后，旧的查询不能覆盖新选择。
    private sealed class SkinWallpaper(string title, string? workshopId)
    {
        public string Title => title;
        public string? WorkshopId => workshopId;
        public bool Checking;
        public long CheckedAt;

        public bool Matches(string project, string name) => workshopId != null
            ? WallpaperEngineService.WorkshopId(project) == workshopId
            : string.Equals(name.Trim(), title, StringComparison.OrdinalIgnoreCase);
    }

    private SkinWallpaper? _pendingSkinWallpaper;

    internal Task RetrySkinWallpaperAsync(IReadOnlyList<WallpaperOption>? inventory = null)
    {
        if (_pendingSkinWallpaper is not { Checking: false } request || _lifetime.IsCancellationRequested ||
            HomeEditorActive || HomeLayout != HomeLayout.Custom || System.Windows.SystemParameters.HighContrast ||
            inventory == null && Environment.TickCount64 - request.CheckedAt < 3000)
            return Task.CompletedTask;
        return MatchSkinWallpaperAsync(request, inventory, initial: false);
    }

    private async Task MatchSkinWallpaperAsync(SkinWallpaper request, IReadOnlyList<WallpaperOption>? inventory, bool initial)
    {
        request.Checking = true;
        var token = _lifetime.Token;
        try
        {
            if (HasWallpaper && !IsWallpaperLoading && WallpaperError.Length == 0 &&
                request.Matches(WallpaperProject, WallpaperName))
            {
                _pendingSkinWallpaper = null;
                return;
            }

            // 只允许选用启动器本机库枚举出的项目，包内名称和编号不拼接为文件路径。
            Task<WallpaperOption[]> FindAsync(IReadOnlyList<WallpaperOption>? options) => Task.Run(() =>
            {
                var local = options ?? WallpaperEngineService.GetLocalWallpapers(true, token);
                var found = local.Where(item => request.Matches(item.ProjectPath, item.Title)).Take(2).ToArray();
                if (found.Length == 1 && !WallpaperEngineService.IsDownloaded(found[0])) return Array.Empty<WallpaperOption>();
                return found;
            }, token);
            bool IsCurrent() => !token.IsCancellationRequested && _pendingSkinWallpaper == request &&
                !System.Windows.SystemParameters.HighContrast && (initial || !HomeEditorActive && HomeLayout == HomeLayout.Custom);

            var matches = await FindAsync(inventory);
            if (!IsCurrent()) return;
            if (matches.Length == 0)
            {
                if (!initial) return;
                string id = request.WorkshopId is { } number ? $"（创意工坊编号 {number}）" : "";
                bool retry = MessageDialog.ShowCopyable("未找到作者的壁纸", request.Title,
                    $"已保留当前背景。请在 Wallpaper Engine 创意工坊订阅这张壁纸{id}。下载完成后可直接检测。选择“稍后”，本次启动期间切回启动器或刷新壁纸列表时会自动匹配。",
                    "复制壁纸名称", "检测并应用");
                if (!retry || !IsCurrent()) return;
                matches = await FindAsync(null);
                if (!IsCurrent()) return;
                if (matches.Length == 0)
                {
                    NotifyTask("尚未找到这张壁纸。请确认已下载完成，再刷新壁纸列表。", false);
                    return;
                }
            }
            _pendingSkinWallpaper = null;
            if (matches.Length > 1)
            {
                MessageDialog.ShowCopyable("找到多张匹配的壁纸", request.Title,
                    "已保留当前背景。请在“设置 → 主题 → Wallpaper Engine 壁纸”中选择要使用的项目。", "复制壁纸名称");
                return;
            }
            await UseWallpaperAsync(matches[0].ProjectPath);
            if (WallpaperError.Length != 0 && !token.IsCancellationRequested)
                NotifyTask("皮肤已应用，壁纸读取失败。" + WallpaperError, true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            WallpaperDiagnostics.Write(error.ToString());
            if (initial && _pendingSkinWallpaper == request && !token.IsCancellationRequested)
                MessageDialog.ShowCopyable("无法读取本地壁纸库", request.Title,
                    "皮肤布局已应用。请在“设置 → 主题 → Wallpaper Engine 壁纸”中刷新列表重试。", "复制壁纸名称");
        }
        finally
        {
            request.Checking = false;
            request.CheckedAt = Environment.TickCount64;
        }
    }

    internal async Task RestoreSavedSkinAsync()
    {
        if (_previousSkin is not { } saved ||
            !Enum.TryParse<HomeLayout>(LauncherConfiguration.Text(saved["layout"]), out var layout) ||
            !Enum.IsDefined(layout)) throw new LayoutFileException("没有可恢复的主页记录。");
        _pendingSkinWallpaper = null;
        var plan = HomeLayoutPlan.ReadNode(saved["plan"]) with { Skin = null };
        var path = LauncherConfiguration.Text(saved["background"]);
        var image = path.Length > 0 ? await BackgroundImages.LoadAsync(path, _lifetime.Token) : null;
        if (HomeEditorActive || !ReferenceEquals(_previousSkin, saved))
            throw new LayoutFileException("当前主页已更改，请先结束编辑再恢复。");
        if (!await SaveHomePlanAsync(plan)) throw new LayoutFileException("未能恢复主页，请检查配置目录权限。");
        HomeLayout = layout;
        if (saved["accent"] != null || saved["background"] != null)
            Theme = ThemeLabel(LauncherConfiguration.Text(saved["theme"]));
        if (saved["accent"] != null) ApplySkinAccent(LauncherConfiguration.Text(saved["accent"]));
        if (saved["background"] != null)
        {
            var state = ActiveBackground;
            var key = ThemeKey(Theme);
            var previous = state.Path;
            int revision = ++state.Revision;
            state.Path = path;
            state.Name = LauncherConfiguration.Text(saved["backgroundName"]);
            state.Image = image;
            state.Loaded = true;
            state.Loading = false;
            state.Error = "";
            if (_wallpaperEnabled) await ClearWallpaperAsync();
            RefreshPersonalization();
            await SaveBackgroundSelectionAsync(key, state, previous, revision);
            if (state.Error.Length != 0) throw new LayoutFileException(state.Error);
            // 只恢复导入前本机已启用的项目，分享包中没有项目路径。
            if (saved["project"] != null)
            {
                string project = LauncherConfiguration.Text(saved["project"]);
                if (project.Length == 0) await UseWallpaperEngineAsync();
                else await UseWallpaperAsync(project);
                if (WallpaperError.Length != 0) throw new LayoutFileException("布局已恢复，原壁纸读取失败。" + WallpaperError);
            }
        }

        _configuration.ChangeLauncher(root => LauncherConfiguration.Object(
            LauncherConfiguration.Object(root, "appearance"), "homeLayouts").Remove("Previous"));
        if (!await _configuration.FlushAsync())
        {
            _configuration.ChangeLauncher(root => LauncherConfiguration.Object(
                LauncherConfiguration.Object(root, "appearance"), "homeLayouts")["Previous"] = saved.DeepClone());
            throw new LayoutFileException("主页已恢复，但配置未保存。请检查配置目录权限。");
        }
        _previousSkin = null;
        Changed(nameof(HasPreviousSkin));
    }
}
