using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using FMCore.Downloads;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

public static partial class ModpackArchive
{
    /// <summary>空直链不代表文件不存在；按文件编号生成 CDN 地址，镜像作为最后的候选来源。</summary>
    private static string[] CurseForgeDownloadUrls(CurseForgeFile file)
        => CurseForgeClient.DownloadUrls(file.Id, file.FileName, file.DownloadUrl);

    // 仅预取隔离实例中不会和游戏安装器争用的文件。归档内容和手动文件仍在安装完成后处理。
    internal static async Task<IReadOnlySet<PackFile>> DownloadIsolatedFilesAsync(PackManifest manifest,
        IReadOnlyDictionary<string, ZipArchiveEntry> overrides, PreviewInstance instance, int concurrency,
        Action<DownloadBatchProgress> progress, Action<DownloadProgress> fileProgress, Func<bool> installingGame, CancellationToken token)
    {
        EnsureGameDirectoryWritePath(instance);
        var files = RequiredFiles(manifest, overrides, instance)
            .Where(file => file.Urls.Length > 0 && file.SourcePath.Length == 0 && IsIndependent(file.Path))
            .OrderByDescending(file => file.Size).ToArray();
        await DownloadPackFilesAsync(files, instance, concurrency, progress, token, fileProgress, installingGame);
        return files.ToHashSet();

        static bool IsIndependent(string path)
        {
            if (path.Split('/') is not [var folder, var name]) return false;
            return folder.ToLowerInvariant() switch
            {
                "mods" => name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase),
                "resourcepacks" or "shaderpacks" or "datapacks" => name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }
    }

    /// <summary>仅编排资源来源；传输、重试、SHA-1、大小校验和原子写入仍由核心负责。</summary>
    private static async Task DownloadPackFilesAsync(PackFile[] files, PreviewInstance instance, int concurrency,
        Action<DownloadBatchProgress> progress, CancellationToken token, Action<DownloadProgress>? fileProgress,
        Func<bool>? installingGame = null)
    {
        if (files.Length == 0) return;
        long processed = 0, moved = 0;
        var failures = new Exception?[files.Length];
        var gate = new object();
        var clock = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        var totalBytes = files.Sum(file => file.Size);
        var completed = 0;
        var active = 0;
        var peak = 0;

        // 调用方持有 gate；限频，避免分块回调堆积到 UI 线程。
        void Report(bool force = false)
        {
            if (!force && clock.Elapsed - lastReport < TimeSpan.FromMilliseconds(100)) return;
            lastReport = clock.Elapsed;
            var speed = clock.Elapsed.TotalSeconds > 0 ? moved / clock.Elapsed.TotalSeconds : 0;
            progress(new DownloadBatchProgress(files.Length, completed, active, peak, processed, totalBytes)
            {
                TransferredBytes = moved, BytesPerSecond = speed,
                RemainingTime = speed > 0 ? TimeSpan.FromSeconds((totalBytes - processed) / speed) : null
            });
        }

        // 正常下载保留用户并发设置。核心重试耗尽后，限制同时恢复的文件数，每个文件只开一个连接。
        using var recoverySlots = new SemaphoreSlim(DownloadRecovery.ReducedConcurrency(concurrency));
        lock (gate) Report(true);
        // 游戏安装期间只在核心队列中预排一小批，避免大包的数百个 Mod 挡住客户端和依赖下载。
        // 游戏阶段结束后，剩余文件一次交给核心按实时并发上限调度。
        for (var offset = 0; offset < files.Length;)
        {
            token.ThrowIfCancellationRequested();
            var prefetch = installingGame?.Invoke() == true;
            var workers = prefetch ? Math.Clamp(FileDownloader.CurrentNetworkConcurrency / 2, 1, concurrency) : concurrency;
            var count = prefetch ? Math.Min(files.Length - offset, workers * 2) : files.Length - offset;
            var start = offset;
            await FileDownloader.ForEachDownloadAsync(count, workers, (i, ct) => DownloadOneAsync(start + i, ct), token);
            offset += count;
        }
        token.ThrowIfCancellationRequested();
        Report(true);
        var missing = files.Where((_, index) => failures[index] != null).ToArray();
        if (missing.Length > 0)
            throw new PackDownloadUnavailableException(missing, failures.OfType<Exception>().ToArray());

        async ValueTask DownloadOneAsync(int index, CancellationToken downloadToken)
        {
            var file = files[index];
            long received = 0;
            string? host = null;
            var attemptNumber = 0;
            var destination = SafePath(instance.GameDirectory, file.Path);
            lock (gate) { active++; peak = Math.Max(peak, active); Report(); }
            try
            {
                var errors = new List<Exception>();
                var urls = file.Urls.SelectMany(address =>
                {
                    var mapped = CommunitySource.Current.GetUrl(address);
                    return mapped == address ? new[] { address } : new[] { mapped, address };
                }).Distinct(StringComparer.Ordinal).ToArray();
                try
                {
                    Task<DownloadResult> DownloadAsync(bool recovering)
                    {
                        long lastTransferred = 0;
                        return FileDownloader.DownloadAsync(new DownloadRequest
                        {
                            Url = urls[0], FallbackUrls = urls.Skip(1).ToArray(), FilePath = destination,
                            Size = file.Size, Sha1 = file.Sha1, UseSourcePerformance = CommunitySource.Current.AutomaticSelection,
                            MaximumSegments = recovering || installingGame?.Invoke() == true ? 1 : 4, MaxRetries = recovering ? 0 : 2,
                            HeadersTimeout = TimeSpan.FromSeconds(30), IdleTimeout = TimeSpan.FromSeconds(45), Timeout = TimeSpan.FromHours(1)
                        }, value =>
                        {
                            lock (gate)
                            {
                                if (host != value.SourceHost || attemptNumber != value.Attempt)
                                {
                                    host = value.SourceHost;
                                    attemptNumber = value.Attempt;
                                    fileProgress?.Invoke(value);
                                }
                                // 按文件增量更新，重新请求只重置本次传输计数，保留此前实际流量。
                                processed += value.DownloadedBytes - received;
                                received = value.DownloadedBytes;
                                moved += value.TransferredBytes - lastTransferred;
                                lastTransferred = value.TransferredBytes;
                                Report();
                            }
                        }, downloadToken);
                    }
                    await DownloadRecovery.RetryAsync(async attempt =>
                    {
                        if (attempt == 0) return await DownloadAsync(false);
                        await recoverySlots.WaitAsync(downloadToken);
                        try { return await DownloadAsync(true); }
                        finally { recoverySlots.Release(); }
                    }, downloadToken, retries: 1);
                    lock (gate) { processed += file.Size - received; completed++; }
                    return;
                }
                catch (Exception error) when (!downloadToken.IsCancellationRequested
                    && error is HttpRequestException or HttpIOException or TimeoutException or InvalidDataException)
                {
                    // 正常复用交给核心校验一次；只在失败时区分已有文件冲突和来源不可用。
                    if (File.Exists(destination) && !await MatchesFileAsync(file, destination, downloadToken))
                        throw new IOException("已有文件与指定版本不同，未覆盖：" + file.FileName, error);
                    errors.Add(new IOException($"{file.FileName}：{error.Message}", error));
                    lock (gate) { processed -= received; }
                }
                var failure = new AggregateException("所有候选来源均下载失败：" + file.FileName, errors);
                if (file.CurseForgeFileId == 0) throw failure;
                failures[index] = failure;
            }
            finally { lock (gate) { active--; Report(); } }
        }
    }
}

/// <summary>自动来源已尝试完毕；调用方释放目录写锁后，再复用手动补齐流程。</summary>
public sealed class PackDownloadUnavailableException(IReadOnlyList<PackFile> files, IReadOnlyList<Exception> errors)
    : IOException($"{files.Count} 项整合包资源的自动下载来源均不可用。", new AggregateException(errors))
{
    public IReadOnlyList<PackFile> Files { get; } = files;
}
