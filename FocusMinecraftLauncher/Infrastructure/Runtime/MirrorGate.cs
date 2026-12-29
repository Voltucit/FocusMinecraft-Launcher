using System.Net.Http;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

/// <summary>镜像请求的排队与重试：预热、翻译、检查更新会同时发起请求，统一在这里限流，避免把镜像当成压测目标。</summary>
public static class MirrorGate
{
    /// <summary>同时在途的镜像请求上限。镜像本身会缓存上游结果，请求再快也只是排队。</summary>
    public const int MaxConcurrent = 8;
    private const int MaxAttempts = 3;
    private static readonly SemaphoreSlim Slots = new(MaxConcurrent, MaxConcurrent);
    private static readonly SemaphoreSlim BackgroundSlots = new(2, 2);

    /// <summary>后台预热最多占用两个名额，为用户正在浏览的查询保留并发空间。</summary>
    private static async Task EnterAsync(CancellationToken token, bool background)
    {
        if (background) await BackgroundSlots.WaitAsync(token);
        try { await Slots.WaitAsync(token); }
        catch { if (background) BackgroundSlots.Release(); throw; }
    }
    private static void Release(bool background)
    {
        Slots.Release();
        if (background) BackgroundSlots.Release();
    }

    /// <summary>排队执行一次完整调用（查询、翻译、检查更新），等待空位的时间不计入调用本身的超时。</summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken token = default, bool background = false)
    {
        await EnterAsync(token, background);
        try { return await work(); }
        finally { Release(background); }
    }

    public static async Task RunAsync(Func<Task> work, CancellationToken token = default, bool background = false)
    {
        await EnterAsync(token, background);
        try { await work(); }
        finally { Release(background); }
    }

    /// <summary>交互式只读查询失败后重新排队一次，后台预热不额外占用带宽。</summary>
    internal static Task<T> QueryAsync<T>(Func<Task<T>> query, CancellationToken token = default, bool background = false) =>
        background ? RunAsync(query, token, true) : DownloadRecovery.RetryAsync(_ => RunAsync(query, token), token, retries: 1);

    /// <summary>仅用于可重放的元数据查询。响应正文也计入超时与重试，退避期间释放排队名额。</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, Func<HttpRequestMessage> build, CancellationToken token = default, bool background = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            TimeSpan wait;
            try
            {
                var response = await RunAsync(() => ReadResponseAsync(client, build, token), token, background);
                if (attempt >= MaxAttempts || !DownloadRecovery.IsTransient(response.StatusCode)) return response;
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
                if (delay > TimeSpan.FromMinutes(1)) return response;
                response.Dispose();
                wait = DownloadRecovery.Backoff(attempt);
                if (delay > wait) wait = delay.Value;
            }
            catch (Exception error) when (!token.IsCancellationRequested && attempt < MaxAttempts && DownloadRecovery.IsTransient(error))
            {
                wait = DownloadRecovery.Backoff(attempt);
            }
            await DownloadRecovery.WaitForRetryAsync(wait, token);
        }
    }

    private static async Task<HttpResponseMessage> ReadResponseAsync(HttpClient client, Func<HttpRequestMessage> build, CancellationToken token)
    {
        using var request = build();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(client.Timeout);
        HttpResponseMessage? response = null;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                await response.Content.LoadIntoBufferAsync(Math.Min(client.MaxResponseContentBufferSize, 64 * 1024 * 1024), deadline.Token).ConfigureAwait(false);
            return response;
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            response?.Dispose();
            // 调用方遇到网络错误可以继续尝试备用来源，用户取消则直接向上传递。
            throw new HttpRequestException(HttpRequestError.ConnectionError, "读取下载信息超时。", error);
        }
        catch { response?.Dispose(); throw; }
    }
}
