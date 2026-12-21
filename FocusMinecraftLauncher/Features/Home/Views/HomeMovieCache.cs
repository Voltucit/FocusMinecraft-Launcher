using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

// 仅缓存已通过 MP4 容器头和大小校验的网络视频。播放时保留只读句柄以免被另一块磁贴淘汰。
internal static class HomeMovieCache
{
    private const long Capacity = 512L * 1024 * 1024;
    private const int EntryLimit = 32;
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "FMLauncher", "HomeMediaCache");
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 31).Select(_ => new SemaphoreSlim(1)).ToArray();
    private static readonly SemaphoreSlim Transfers = new(2);
    private static readonly object Files = new();
    private static long _bytes = -1;
    internal static long Bytes => Interlocked.Read(ref _bytes);

    // 即使已经移除视频磁贴，也在主页使用期间定期回收过期的下载副本。
    internal static void Maintain(HomeLayoutPlan plan) => _ = Task.Run(() =>
    {
        try
        {
            lock (Files)
            {
                var root = new DirectoryInfo(Root);
                if (!root.Exists) { Interlocked.Exchange(ref _bytes, 0); return; }
                if ((root.Attributes & FileAttributes.ReparsePoint) == 0) Trim(0, plan);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { System.Diagnostics.Trace.TraceWarning("清理主页视频缓存失败 {0}", e.Message); }
    });

    internal static Task<FileStream> AcquireAsync(string source, CancellationToken token) => Task.Run(async () =>
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        var gate = Gates[digest[0] % Gates.Length];
        string file = Path.Combine(Root, Convert.ToHexStringLower(digest) + ".mp4");
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (Files)
            {
                Directory.CreateDirectory(Root);
                if ((File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
                Trim(0);
                if (Open(file) is { } hit) return hit;
            }

            await Transfers.WaitAsync(token).ConfigureAwait(false);
            string temporary = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    await TileResources.CopyMovieAsync(source, output, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (Files)
                {
                    var size = new FileInfo(temporary).Length;
                    Trim(size);
                    File.Move(temporary, file, true);
                    Interlocked.Add(ref _bytes, size);
                    return Open(file) ?? throw new InvalidDataException();
                }
            }
            finally
            {
                Transfers.Release();
                TryDelete(temporary);
            }
        }
        finally { gate.Release(); }
    }, token);

    private static FileStream? Open(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        if (info.Length is >= 12 and <= 268435456)
        {
            try { info.LastAccessTimeUtc = DateTime.UtcNow; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            var lease = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[12];
            try
            {
                lease.ReadExactly(header);
                if (header[4..8].SequenceEqual("ftyp"u8)) return lease;
            }
            catch { lease.Dispose(); throw; }
            lease.Dispose();
        }
        TryDelete(file);
        return null;
    }

    // 仅处理本模块固定格式的文件。清理无法独占的文件时不打断当前播放。
    private static void Trim(long incoming, HomeLayoutPlan? plan = null)
    {
        var files = new List<FileInfo>();
        HashSet<string>? referenced = null;
        var now = DateTime.UtcNow;
        foreach (var entry in new DirectoryInfo(Root).EnumerateFiles())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            string key = Path.GetFileNameWithoutExtension(entry.Name);
            if (entry.Extension == ".part" && Guid.TryParseExact(key, "N", out _) && now - entry.LastWriteTimeUtc > TimeSpan.FromHours(1))
                TryDelete(entry.FullName);
            if (entry.Extension != ".mp4" || key.Length != 64 || !key.All(char.IsAsciiHexDigit)) continue;
            if (plan != null && now - entry.LastAccessTimeUtc > TimeSpan.FromDays(7))
            {
                referenced ??= References(plan);
                if (!referenced.Contains(entry.Name) && TryDelete(entry.FullName)) continue;
            }
            files.Add(entry);
        }
        long total = files.Sum(f => f.Length) + incoming;
        int count = files.Count + (incoming == 0 ? 0 : 1);
        foreach (var entry in files.OrderBy(f => f.LastAccessTimeUtc))
        {
            if (total <= Capacity && count <= EntryLimit) break;
            var length = entry.Length;
            if (!TryDelete(entry.FullName)) continue;
            total -= length;
            count--;
        }
        Interlocked.Exchange(ref _bytes, total - incoming);
        if (total > Capacity || count > EntryLimit) throw new IOException("正在播放的视频已占满缓存");
    }

    // 只有发现长期未访问的副本才读取本机方案、草稿和历史。无法解析时跳过本轮清理。
    private static HashSet<string> References(HomeLayoutPlan plan)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var layout in new[] { plan, plan.Small, plan.Large })
            if (layout != null)
                foreach (var tile in HomeTileLayout.Flatten(layout.Tiles))
                    if (tile.Kind == HomeTileKind.Video) Keep(tile.Get("videoPath"));

        var home = Path.Combine(AppContext.BaseDirectory, "FMLauncher", "Home");
        foreach (var folder in new[] { "Profiles", "History" })
        {
            var path = new DirectoryInfo(Path.Combine(home, folder));
            if (!path.Exists || (path.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var file in path.EnumerateFiles("*.json"))
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                using var input = file.OpenRead();
                using var doc = JsonDocument.Parse(HomeLayoutFiles.ReadBytes(input, input.Length, 8 * 1024 * 1024));
                Visit(doc.RootElement);
            }
        }
        return names;

        void Visit(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.Array)
                foreach (var child in item.EnumerateArray()) Visit(child);
            if (item.ValueKind != JsonValueKind.Object) return;
            foreach (var property in item.EnumerateObject())
                if (property.NameEquals("videoPath") && property.Value.ValueKind == JsonValueKind.String)
                    Keep(property.Value.GetString()!);
                else Visit(property.Value);
        }

        void Keep(string source)
        {
            source = source.Trim();
            if (source.Length == 0) return;
            if (TileResources.Local(source)) names.Add(Path.GetFileName(source));
            else names.Add(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source))) + ".mp4");
        }
    }

    private static bool TryDelete(string file)
    {
        try { File.Delete(file); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
