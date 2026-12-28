using System.IO.Compression;
using FMCore.Downloads;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

public static partial class ModpackArchive
{
    /// <summary>先准备包内 Windows Java 的完整目录，供加载器安装使用；其余整合包内容仍按原流程导入。</summary>
    internal static async Task<IReadOnlyList<string>> PrepareBundledJavaAsync(
        IReadOnlyDictionary<string, ZipArchiveEntry> overrides, PackManifest manifest, PreviewInstance instance, InstanceOptions options,
        int concurrency, Action<DownloadBatchProgress> progress, CancellationToken token)
    {
        EnsureGameDirectoryWritePath(instance);
        foreach (var relative in overrides.Keys) ProtectProfile(relative, instance.Id, !instance.UsesGameIsolation);
        var executables = overrides.Keys.Concat(manifest.Files.Where(file => file.Client == "required").Select(file => file.Path))
            .Where(path => path.EndsWith("java.exe", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("javaw.exe", StringComparison.OrdinalIgnoreCase))
            .Select(path => path.Replace('\\', '/'))
            .Where(path => JavaHome(path) != null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .GroupBy(path => JavaHome(path)!, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(path => path.EndsWith("/java.exe", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase).First())
            .ToArray();
        if (executables.Length == 0) return [];

        var homes = executables.Select(path => JavaHome(path)!).ToArray();
        bool InRuntime(string path)
        {
            path = path.Replace('\\', '/');
            return homes.Any(home => home.Length == 0 || path.StartsWith(home + "/", StringComparison.OrdinalIgnoreCase));
        }
        await InstallContentAsync(overrides, manifest, instance, options, concurrency, progress, token, InRuntime);
        return executables.Select(path => SafePath(instance.GameDirectory, path)).ToArray();
    }

    private static string? JavaHome(string path)
    {
        var parts = path.Replace('\\', '/').Split('/');
        if (parts.Length < 2 || !parts[^2].Equals("bin", StringComparison.OrdinalIgnoreCase)
            || !(parts[^1].Equals("java.exe", StringComparison.OrdinalIgnoreCase) || parts[^1].Equals("javaw.exe", StringComparison.OrdinalIgnoreCase)))
            return null;
        return string.Join('/', parts[..^2]);
    }
}
