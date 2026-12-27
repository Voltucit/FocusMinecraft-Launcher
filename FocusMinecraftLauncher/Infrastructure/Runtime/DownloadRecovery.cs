using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using FocusMinecraftLauncher.Infrastructure.Configuration;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

/// <summary>只重试可重复的读取和下载。安装、替换文件和用户确认不在重试范围内。</summary>
internal static class DownloadRecovery
{
    // 并发上限由核心实时控制。交给批次的是可调范围，避免起步值成为整个任务的固定上限。
    internal static int BatchConcurrency => LauncherConfiguration.DownloadLimit;
    internal static void ApplyConcurrency(LauncherConfiguration configuration) =>
        FMCore.Downloads.FileDownloader.NetworkConcurrency = configuration.AutomaticDownloadThreads ? 0 : configuration.MaximumDownloadThreads;

    internal static bool IsTransient(HttpStatusCode status) => status is
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    internal static bool IsTransient(Exception error) => error switch
    {
        // FMCore 批次中只要有一项是路径、权限或校验错误，就保留原始错误。
        AggregateException group => group.InnerExceptions.Count > 0 && group.InnerExceptions.All(IsTransient),
        InvalidOperationException { InnerException: { } cause } => IsTransient(cause),
        HttpRequestException { StatusCode: { } status } => IsTransient(status),
        HttpRequestException request => request.HttpRequestError is HttpRequestError.ConnectionError
            or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded
            || request.InnerException is SocketException
            || request.HttpRequestError == HttpRequestError.Unknown && request.InnerException is { } inner && IsTransient(inner),
        HttpIOException io => io.HttpRequestError is HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError,
        IOException { InnerException: SocketException } => true,
        IOException { InnerException: HttpIOException cause } => IsTransient(cause),
        TimeoutException or OperationCanceledException { InnerException: TimeoutException } => true,
        _ => false
    };

    internal static int ReducedConcurrency(int concurrency)
    {
        concurrency = Math.Min(concurrency, FMCore.Downloads.FileDownloader.CurrentNetworkConcurrency);
        return Math.Clamp(concurrency / 2, 1, 4);
    }

    internal static TimeSpan Backoff(int retry) =>
        TimeSpan.FromMilliseconds(1000 * (1 << (retry - 1)) + Random.Shared.Next(0, 400));

    private sealed class Throttled(HttpStatusCode status, TimeSpan delay)
        : HttpRequestException($"下载服务暂时不可用（HTTP {(int)status}）。", null, status)
    {
        public TimeSpan Delay => delay;
    }

    internal static void EnsureSuccess(HttpResponseMessage response)
    {
        if (IsTransient(response.StatusCode) && response.Headers.RetryAfter is { } retry)
        {
            var delay = retry.Delta ?? (retry.Date - DateTimeOffset.UtcNow);
            if (delay > TimeSpan.Zero) throw new Throttled(response.StatusCode, delay.Value);
        }
        response.EnsureSuccessStatusCode();
    }

    internal static Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken token) =>
        RetryAsync(_ => read(), token);

    // 单文件重试和镜像回退由核心处理。整批失败后只再试一次，复用已校验的文件，降低并发。
    internal static Task<T> BatchAsync<T>(int concurrency, Func<int, Task<T>> download, CancellationToken token,
        Action<string>? report = null, Func<bool>? canRetry = null)
    {
        var reduced = ReducedConcurrency(concurrency);
        return RetryAsync(attempt => download(attempt == 0 ? concurrency : reduced), token, retries: 1,
            onRetry: () => report?.Invoke($"网络不稳定，正在重试下载（并发 {reduced}）"), canRetry: canRetry);
    }

    internal static async Task<T> RetryAsync<T>(Func<int, Task<T>> action, CancellationToken token,
        int retries = 2, Action? onRetry = null, Func<bool>? canRetry = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await action(attempt); }
            catch (Exception error) when (!token.IsCancellationRequested && attempt < retries &&
                IsTransient(error) && (canRetry == null || canRetry()))
            {
                var delay = Backoff(attempt + 1);
                if (error is Throttled { Delay: var wait } && wait > delay)
                {
                    if (wait > TimeSpan.FromMinutes(1)) throw;
                    delay = wait;
                }
                onRetry?.Invoke();
                await Task.Delay(delay, token);
            }
        }
    }
}
