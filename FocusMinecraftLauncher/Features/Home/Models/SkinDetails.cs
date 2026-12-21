namespace FocusMinecraftLauncher.Features.Home.Models;

/// <summary>壁纸在包内使用资源标识，完整导入并校验后换成本机路径。主题色为预设标识。</summary>
internal sealed record SkinDetails(string Name, string Author, string Version, string Description,
    string? Wallpaper, string? Accent, string? WallpaperEngineTitle = null, string? WallpaperWorkshopId = null);
