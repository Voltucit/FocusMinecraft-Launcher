using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using System.Security.Cryptography;

namespace FocusMinecraftLauncher.Features.Multiplayer.Services;

/// <summary>官方 Terracotta Windows 独立组件；下载后按固定 SHA-256 校验，原样保存二进制。</summary>
public static class TerracottaComponents
{
    public const string Version = "0.4.2";
    private const string Executable = $"terracotta-{Version}-windows-x86_64.exe";
    private const string Runtime = "VCRUNTIME140.DLL";
    private const string Url = $"https://github.com/burningtnt/Terracotta/releases/download/v{Version}/terracotta-{Version}-windows-x86_64-pkg.tar.gz";
    private const string ExpectedHash = "07ebe139e3ca5f74576e58b1a96efe59abdfbe148d3f1a49bfdca8b6f70745f0";

    public static string Root => Path.Combine(AppContext.BaseDirectory, "FMLauncher", "Networking", "Terracotta", Version, "windows-x86_64");
    public static string BinaryPath
    {
        get
        {
            string versioned = Path.Combine(Root, Executable);
            return File.Exists(versioned) ? versioned : Path.Combine(Root, "terracotta.exe");
        }
    }
    public static bool IsInstalled => HasContent(BinaryPath) && HasContent(Path.Combine(Root, Runtime));
    private static bool HasContent(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

    public static async Task<bool> EnsureAsync(IProgress<(long Received, long? Total)>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (IsInstalled) return true;
        string staging = Path.Combine(Root, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            await using (var archive = new FileStream(Path.Combine(staging, "terracotta.tar.gz"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose))
            {
                await HttpFileTransfer.DownloadAsync(Url, archive, token, (received, total) => progress?.Report((received, total)),
                    verifyHashAfterDownload: true, maximum: 16 * 1024 * 1024).ConfigureAwait(false);
                // 保持独占并复用同一文件句柄，避免 Windows 拒绝二次打开，也避免校验后文件被替换。
                archive.Position = 0;
                var hash = await SHA256.HashDataAsync(archive, token).ConfigureAwait(false);
                if (!Convert.ToHexString(hash).Equals(ExpectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("陶瓦联机组件压缩包校验失败，请重新下载。");
                archive.Position = 0;
                await ExtractArchiveAsync(archive, staging, token).ConfigureAwait(false);
            }

            // 两个文件完整解压后再提交，取消或断网时不把半个程序当成已安装。
            var exe = Path.Combine(staging, Executable);
            var dll = Path.Combine(staging, Runtime);
            if (!HasContent(exe) || !HasContent(dll))
                throw new InvalidDataException("陶瓦联机组件中缺少可执行文件或运行库。");
            token.ThrowIfCancellationRequested();
            File.Move(dll, Path.Combine(Root, Runtime), overwrite: true);
            File.Move(exe, Path.Combine(Root, Executable), overwrite: true);
            return true;
        }
        catch (HttpRequestException error)
        {
            var status = error.StatusCode is { } code ? $"（HTTP {(int)code}）" : "";
            throw new IOException($"从 GitHub 下载陶瓦联机组件失败{status}，请检查网络后重试。", error);
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.TraceWarning("未能清理陶瓦安装临时目录：{0}", error.Message); }
        }
    }

    private static async Task ExtractArchiveAsync(Stream archive, string staging, CancellationToken token)
    {
        await using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        await using var tar = new TarReader(gzip);
        while (await tar.GetNextEntryAsync(cancellationToken: token).ConfigureAwait(false) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null) continue;
            if (entry.Name is not (Executable or Runtime)) continue;
            await using var extracted = File.Create(Path.Combine(staging, entry.Name));
            await entry.DataStream.CopyToAsync(extracted, token).ConfigureAwait(false);
        }
    }

    public static void Uninstall()
    {
        string root = Path.GetFullPath(Root);
        string expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "FMLauncher", "Networking", "Terracotta"));
        if (!root.StartsWith(expected + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("陶瓦联机组件目录无效。");
        if (Directory.Exists(root))
        {
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new IOException("陶瓦联机组件目录不能是链接。");
            Directory.Delete(root, true);
        }
    }
}
