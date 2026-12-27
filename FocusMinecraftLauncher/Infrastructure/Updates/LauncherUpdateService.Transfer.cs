using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using FMLauncher.UpdateShared;
using FocusMinecraftLauncher.Infrastructure.Runtime;

namespace FocusMinecraftLauncher.Infrastructure.Updates;

public sealed partial class LauncherUpdateService
{
    private const int SlowBytesPerSecond = 512 * 1024;
    private const int SampleMilliseconds = 3000;

    private async Task DownloadVerifiedAsync(Uri package, UpdateManifest manifest, string partial,
        IProgress<UpdateTransfer> progress, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromHours(1));
        long resumeFrom = 0;
        // 保留直连、加速节点、再直连的顺序。最后一次直连仍遇到临时故障时，再给一次恢复机会。
        for (int attempt = 0; attempt <= Routes.Length; attempt++)
        {
            var route = attempt < Routes.Length ? Routes[attempt] : Route.RetryDirect;
            deadline.Token.ThrowIfCancellationRequested();
            try
            {
                bool proxy = route == Route.Proxy;
                progress.Report(new(resumeFrom, manifest.PackageSize, 0, proxy));
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                var wait = TimeSpan.FromSeconds(route switch { Route.Direct => 8, Route.Proxy => 35, _ => 45 });
                idle.CancelAfter(TimeSpan.FromSeconds(route switch { Route.Direct => 4, Route.Proxy => 12, _ => 30 }));
                using var response = await GetAsync(package, route, idle.Token, resumeFrom).ConfigureAwait(false);
                long offset = ValidateResponse(response, manifest.PackageSize, resumeFrom);

                // 只有范围匹配才允许追加，跨来源续传后仍要按签名清单验证整包。
                if (resumeFrom > 0 && offset == 0) File.Delete(partial);
                await TransferAsync(response, partial, manifest.PackageSize, offset, route, progress, idle, wait, deadline.Token)
                    .ConfigureAwait(false);
                await UpdateManifest.VerifyFileAsync(partial, manifest.PackageSize, manifest.PackageSha256, deadline.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!deadline.IsCancellationRequested && attempt < Routes.Length &&
                ex is HttpRequestException or OperationCanceledException or InvalidDataException)
            {
                bool restart = ex is InvalidDataException or HttpRequestException { StatusCode: HttpStatusCode.RequestedRangeNotSatisfiable };
                // 最后一轮直连遇到服务限流时保留原提示，不立即重发。
                if (route == Route.RetryDirect && ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }) throw;
                if (route == Route.RetryDirect && !(restart && resumeFrom > 0) &&
                    ex is not OperationCanceledException && !DownloadRecovery.IsTransient(ex)) throw;

                resumeFrom = !restart && File.Exists(partial) ? new FileInfo(partial).Length : 0;
                if (resumeFrom >= manifest.PackageSize) resumeFrom = 0;
                if (resumeFrom == 0) File.Delete(partial);
                if (route == Route.RetryDirect)
                    await Task.Delay(DownloadRecovery.Backoff(1), deadline.Token).ConfigureAwait(false);
            }
        }
        throw new UnreachableException();
    }

    private static long ValidateResponse(HttpResponseMessage response, long size, long offset)
    {
        EnsureUpdateResponse(response);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (range == null || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
                range.From != offset || range.To != size - 1 || range.Length != size)
                throw new InvalidDataException("更新包续传范围与签名声明不一致。");
        }
        else if (response.StatusCode == HttpStatusCode.OK)
            offset = 0; // 服务器忽略了 Range，不得将完整包追加到已有文件。
        else
            throw new InvalidDataException("更新服务未返回有效的文件内容。");
        if (response.Content.Headers.ContentLength is { } length && length != size - offset)
            throw new InvalidDataException("更新包大小与签名声明不一致。");
        return offset;
    }

    private static async Task TransferAsync(HttpResponseMessage response, string partial, long size, long offset, Route route,
        IProgress<UpdateTransfer> progress, CancellationTokenSource idle, TimeSpan wait, CancellationToken token)
    {
        bool proxy = route == Route.Proxy;
        idle.CancelAfter(wait);
        await using var input = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        await using var output = new FileStream(partial, offset == 0 ? FileMode.CreateNew : FileMode.Append,
            FileAccess.Write, FileShare.None, 128 * 1024, true);
        var buffer = new byte[128 * 1024];
        var watch = Stopwatch.StartNew();
        long received = offset, sampleStart = 0, sampleBytes = offset, lastReport = -100;
        while (true)
        {
            idle.CancelAfter(wait);
            int count;
            try { count = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
            catch (IOException ex)
            {
                token.ThrowIfCancellationRequested();
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "下载更新包时连接中断。", ex);
            }
            if (count == 0) break;
            received += count;
            if (received > size) throw new InvalidDataException("更新包超出声明大小。");
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            long now = watch.ElapsedMilliseconds;
            if (now - lastReport >= 100)
            {
                progress.Report(new(received, size, (received - offset) * 1000d / Math.Max(now, 1), proxy));
                lastReport = now;
            }
            // 即使有数据不断到达，持续低速也要切换。接近完成时避免额外握手。
            if (route == Route.Direct && now - sampleStart >= SampleMilliseconds)
            {
                if (size - received > 1024 * 1024 && (received - sampleBytes) * 1000 < SlowBytesPerSecond * (now - sampleStart))
                    throw new HttpRequestException("GitHub 直连下载速度较慢。");
                sampleStart = now;
                sampleBytes = received;
            }
        }
        if (received < size) throw new HttpRequestException(HttpRequestError.ResponseEnded, "更新包下载不完整。");
        progress.Report(new(received, size, 0, proxy));
    }
}
