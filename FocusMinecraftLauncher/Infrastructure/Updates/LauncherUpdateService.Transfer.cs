using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using FMLauncher.UpdateShared;

namespace FocusMinecraftLauncher.Infrastructure.Updates;

public sealed partial class LauncherUpdateService
{
    private const int SlowBytesPerSecond = 512 * 1024;
    private const int SampleMilliseconds = 3000;

    private async Task DownloadVerifiedAsync(Uri package, UpdateManifest manifest, string partial,
        IProgress<UpdateTransfer> progress, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        long resumeFrom = 0;
        foreach (var route in Routes)
        {
            deadline.Token.ThrowIfCancellationRequested();
            try
            {
                bool proxy = route == Route.Proxy;
                progress.Report(new(resumeFrom, manifest.PackageSize, 0, proxy));
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                var wait = TimeSpan.FromSeconds(route switch { Route.Direct => 4, Route.Proxy => 10, _ => 25 });
                idle.CancelAfter(wait);
                using var response = await GetAsync(package, route, idle.Token, resumeFrom).ConfigureAwait(false);
                long offset = ValidateResponse(response, manifest.PackageSize, resumeFrom);

                // 节点在返回有效响应头前失败，保留原有直连进度。写入节点数据后若校验失败，则整包重下。
                if (resumeFrom > 0 && offset == 0) File.Delete(partial);
                resumeFrom = 0;
                await TransferAsync(response, partial, manifest.PackageSize, offset, route, progress, idle, wait, deadline.Token)
                    .ConfigureAwait(false);
                await UpdateManifest.VerifyFileAsync(partial, manifest.PackageSize, manifest.PackageSha256, deadline.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (route != Route.RetryDirect && !deadline.IsCancellationRequested &&
                ex is HttpRequestException or OperationCanceledException or InvalidDataException)
            {
                if (route == Route.Direct && ex is not InvalidDataException && File.Exists(partial))
                    resumeFrom = new FileInfo(partial).Length;
                if (resumeFrom >= manifest.PackageSize) resumeFrom = 0;
                if (resumeFrom == 0) File.Delete(partial);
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
            catch (IOException ex) { throw new HttpRequestException("下载更新包时连接中断。", ex); }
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
        if (received < size) throw new HttpRequestException("更新包下载不完整。");
        progress.Report(new(received, size, 0, proxy));
    }
}
