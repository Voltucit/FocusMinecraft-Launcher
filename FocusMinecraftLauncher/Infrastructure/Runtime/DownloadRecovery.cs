using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using FMCore.Downloads;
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

    // 同一任务的清单、依赖和并行资源下载共享观察器。普通页面请求仍沿用有限重试。
    private static readonly AsyncLocal<Observation?> Current = new();

    internal sealed class Observation : IDisposable
    {
        private readonly Observation? _previous = Current.Value;
        private volatile Action<Observation>? _changed;
        private int _waiting;
        private int _retries;

        internal Observation(Action<Observation> changed)
        {
            _changed = changed;
            Current.Value = this;
        }

        internal bool IsActive => _changed != null;
        internal bool WaitingForNetwork => Volatile.Read(ref _waiting) > 0;
        internal int Retries => Volatile.Read(ref _retries);

        internal void AddRetries(int count)
        {
            if (count <= 0) return;
            Interlocked.Add(ref _retries, count);
            _changed?.Invoke(this);
        }

        internal async Task WaitForNetworkAsync(CancellationToken token)
        {
            if (NetworkInterface.GetIsNetworkAvailable()) return;
            if (Interlocked.Increment(ref _waiting) == 1) _changed?.Invoke(this);
            try
            {
                var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void NetworkChanged(object? sender, NetworkAvailabilityEventArgs args)
                {
                    if (args.IsAvailable) connected.TrySetResult();
                }
                NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
                try
                {
                    // 注册期间网络也可能已恢复。
                    if (!NetworkInterface.GetIsNetworkAvailable())
                        await connected.Task.WaitAsync(token).ConfigureAwait(false);
                }
                finally { NetworkChange.NetworkAvailabilityChanged -= NetworkChanged; }
            }
            finally
            {
                if (Interlocked.Decrement(ref _waiting) == 0) _changed?.Invoke(this);
            }
        }

        public void Dispose()
        {
            _changed = null;
            Current.Value = _previous;
        }
    }

    internal static Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken token) =>
        RetryAsync(_ => read(), token);

    // 单文件重试和镜像回退由核心处理。整批失败后只再试一次，复用已校验的文件，降低并发。
    internal static Task<T> BatchAsync<T>(int concurrency, Func<int, Task<T>> download, CancellationToken token,
        Action<string>? report = null, Func<bool>? canRetry = null)
    {
        var reduced = ReducedConcurrency(concurrency);
        return RetryAsync(async attempt =>
        {
            var result = await download(attempt == 0 ? concurrency : reduced);
            // DownloadManyAsync 返回每个文件的尝试次数，安装器内部批次只提供进度。
            if (result is IReadOnlyList<DownloadResult> files)
                Current.Value?.AddRetries(files.Sum(file => Math.Max(0, file.Attempts - 1)));
            return result;
        }, token, retries: 1, onRetry: () => report?.Invoke($"网络不稳定，正在重试下载（并发 {reduced}）"),
            canRetry: canRetry);
    }

    internal static async Task WaitForRetryAsync(TimeSpan delay, CancellationToken token)
    {
        await Task.Delay(delay, token);
        // 无取消令牌的共享查询和已脱离任务的后台工作不能无限等待网络。
        if (!token.CanBeCanceled || Current.Value is not { IsActive: true } observation) return;
        await observation.WaitForNetworkAsync(token);
        token.ThrowIfCancellationRequested();
        observation.AddRetries(1);
    }

    internal static async Task<T> RetryAsync<T>(Func<int, Task<T>> action, CancellationToken token,
        int retries = 2, Action? onRetry = null, Func<bool>? canRetry = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (attempt > 0) onRetry?.Invoke();
            try { return await action(attempt); }
            catch (Exception error) when (!token.IsCancellationRequested && retries > 0 &&
                IsTransient(error) && (canRetry == null || canRetry()))
            {
                // 最后一次尝试遇到实际断网时，等联网后再试。在线错误仍受原重试预算限制。
                if (attempt >= retries)
                {
                    if (!token.CanBeCanceled || Current.Value is not { IsActive: true } || NetworkInterface.GetIsNetworkAvailable()) throw;
                    attempt = retries - 1;
                }
                var delay = Backoff(attempt + 1);
                if (error is Throttled { Delay: var wait } && wait > delay)
                {
                    if (wait > TimeSpan.FromMinutes(1)) throw;
                    delay = wait;
                }
                await WaitForRetryAsync(delay, token);
            }
        }
    }
}
