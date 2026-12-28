using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

/// <summary>
/// 社区资源的磁盘缓存，统一放在启动器自己的 FMLauncher/Cache 下。
/// 键按哈希分两级目录，避免同目录堆积太多小文件；总量超过上限时按最后访问时间淘汰。
/// </summary>
public static class CommunityCache
{
    /// <summary>缓存总量上限：300 MB。</summary>
    public const long LimitBytes = 300L * 1024 * 1024;
    /// <summary>清理时一次退到 240 MB，避免每次写入都触发淘汰。</summary>
    private const long TrimToBytes = 240L * 1024 * 1024;
    private static readonly object Gate = new();

    public static string Root { get; } = Path.Combine(AppContext.BaseDirectory, "FMLauncher", "Cache");
    private static bool _layoutReady;
    private static readonly object LayoutGate = new();

    public static string? ReadText(string key, TimeSpan lifetime)
    {
        var path = PathOf(key, ".txt");
        try
        {
            if (!IsFresh(path, lifetime)) return null;
            var text = File.ReadAllText(path, Encoding.UTF8);
            Touch(path);
            return text;
        }
        catch (Exception error) { Trace(error); return null; }
    }

    public static void WriteText(string key, string text) => Write(key, Encoding.UTF8.GetBytes(text), ".txt");

    public static byte[]? ReadBytes(string key, TimeSpan lifetime, bool touch = true)
    {
        var path = PathOf(key, ".bin");
        try
        {
            if (!IsFresh(path, lifetime)) return null;
            var bytes = File.ReadAllBytes(path);
            if (touch) Touch(path);
            return bytes;
        }
        catch (Exception error) { Trace(error); return null; }
    }

    public static void WriteBytes(string key, byte[] bytes) => Write(key, bytes, ".bin");
    public static void RemoveBytes(string key) => Remove(key, ".bin");

    internal static bool ClearIfUnchanged(CachedFile file)
    {
        lock (Gate) return LauncherStorage.TryDelete(file);
    }

    private static void Remove(string key, string extension)
    {
        try
        {
            var path = PathOf(key, extension);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) { Trace(error); }
    }

    private static bool IsFresh(string path, TimeSpan lifetime)    {
        if (!File.Exists(path)) return false;
        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > lifetime)
        {
            try { File.Delete(path); } catch (IOException) { }
            return false;
        }
        return true;
    }

    private static void Touch(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (IOException) { }
    }

    private static string PathOf(string key, string extension)
    {
        EnsureLayout();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(Root, hash[..2], hash + extension);
    }
    /// <summary>旧版本把缓存放在版本号子目录里；升级后把内容移回 Cache 根，不再保留版本目录。</summary>
    private static void EnsureLayout()
    {
        if (_layoutReady) return;
        lock (LayoutGate)
        {
            if (_layoutReady) return;
            _layoutReady = true;
            try
            {
                if (!Directory.Exists(Root)) return;
                foreach (var version in Directory.EnumerateDirectories(Root)
                    .Where(path => Version.TryParse(Path.GetFileName(path), out _)).ToArray())
                {
                    foreach (var file in Directory.EnumerateFiles(version, "*", SearchOption.AllDirectories).ToArray())
                    {
                        var target = Path.Combine(Root, Path.GetRelativePath(version, file));
                        var folder = Path.GetDirectoryName(target);
                        if (folder is null) continue;
                        Directory.CreateDirectory(folder);
                        lock (Gate) File.Move(file, target, true);
                    }
                    Directory.Delete(version, true);
                }
            }
            catch (Exception error) { Trace(error); }
        }
    }

    private static void Write(string key, byte[] payload, string extension)
    {
        try
        {
            var path = PathOf(key, extension);
            var directory = Path.GetDirectoryName(path);
            if (directory is null) return;
            Directory.CreateDirectory(directory);
            var temporary = path + ".tmp";
            lock (Gate)
            {
                File.WriteAllBytes(temporary, payload);
                File.Move(temporary, path, true);
            }
            // 同一页的缩略图、翻译和元数据会密集写入，合并为一次后台容量检查。
            if (Interlocked.Exchange(ref _trimScheduled, 1) == 0) _ = TrimAsync();
        }
        catch (Exception error) { Trace(error); }
    }

    private static int _trimScheduled;
    private static async Task TrimAsync()
    {
        await Task.Delay(1000).ConfigureAwait(false);
        Interlocked.Exchange(ref _trimScheduled, 0);
        try
        {
            if (!Directory.Exists(Root)) return;
            var files = new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(file => file.Extension != ".tmp").ToArray();
            var total = files.Sum(file => file.Length);
            if (total <= LimitBytes) return;
            foreach (var file in files.OrderBy(file => file.LastWriteTimeUtc))
            {
                if (total <= TrimToBytes) break;
                try
                {
                    lock (Gate)
                    {
                        // 枚举期间有新的读取或覆盖时，保留最近访问的内容。
                        if (File.GetLastWriteTimeUtc(file.FullName) != file.LastWriteTimeUtc) continue;
                        File.Delete(file.FullName);
                        total -= file.Length;
                    }
                }
                catch (IOException) { }
            }
        }
        catch (Exception error) { Trace(error); }
    }

    private static void Trace(Exception error) =>
        System.Diagnostics.Trace.TraceWarning("磁盘缓存操作失败（{0}）：{1}", error.GetType().Name, error.Message);
}
