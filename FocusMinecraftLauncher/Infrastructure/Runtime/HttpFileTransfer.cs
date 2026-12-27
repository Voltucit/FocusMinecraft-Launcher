using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

/// <summary>启动器自行管理的临时文件。仅在调用方校验完整文件哈希时允许在本次任务内续传。</summary>
internal static class HttpFileTransfer
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(20), UseCookies = false, MaxAutomaticRedirections = 5
    });

    internal static async Task DownloadAsync(string url, FileStream file, CancellationToken token,
        Action<long, long?>? progress = null, bool verifyHashAfterDownload = false, long? expectedSize = null, long maximum = long.MaxValue)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(60));
        var buffer = new byte[81920];
        long? total = expectedSize;
        try
        {
            await DownloadRecovery.RetryAsync(async _ =>
            {
                long offset = verifyHashAfterDownload ? file.Position : 0;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", CommunitySource.UserAgent);
                request.Headers.AcceptEncoding.ParseAdd("identity");
                if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                var wait = TimeSpan.FromSeconds(45);
                try
                {
                    idle.CancelAfter(wait);
                    using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
                    if (offset > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        file.SetLength(0);
                        file.Position = 0;
                        total = expectedSize;
                        throw new HttpRequestException(HttpRequestError.ResponseEnded, "下载服务无法从当前位置续传。");
                    }
                    DownloadRecovery.EnsureSuccess(response);
                    var headers = response.Content.Headers;
                    if (headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("下载服务返回了不支持的文件编码。");
                    if (response.StatusCode == HttpStatusCode.OK && headers.ContentRange == null)
                    {
                        // 服务器忽略 Range 时必须丢弃旧前缀，不能把完整文件拼在断点之后。
                        offset = 0;
                        file.SetLength(0);
                        file.Position = 0;
                        total = expectedSize ?? headers.ContentLength;
                    }
                    else if (response.StatusCode == HttpStatusCode.PartialContent && offset > 0 &&
                        headers.ContentRange is { Length: long size } range && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
                        && range.From == offset && range.To == size - 1 && (total == null || total == size))
                        total = size;
                    else throw new InvalidDataException("下载服务返回的文件范围无效。");
                    if (total is <= 0 || total > maximum || headers.ContentLength is long length && length != total - offset)
                        throw new InvalidDataException("下载文件大小与声明不一致或超出限制。");

                    progress?.Invoke(offset, total);
                    await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                    while (true)
                    {
                        idle.CancelAfter(wait);
                        int count;
                        try { count = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
                        catch (IOException ex)
                        {
                            deadline.Token.ThrowIfCancellationRequested();
                            throw new HttpRequestException(HttpRequestError.ResponseEnded, "下载时连接中断。", ex);
                        }
                        if (count == 0) break;
                        if (count > (total ?? maximum) - file.Position)
                            throw new InvalidDataException("下载内容超出允许的大小。");
                        await file.WriteAsync(buffer.AsMemory(0, count), deadline.Token).ConfigureAwait(false);
                        progress?.Invoke(file.Position, total);
                    }
                    deadline.Token.ThrowIfCancellationRequested();
                    if (file.Position == 0 || file.Position < total)
                        throw new HttpRequestException(HttpRequestError.ResponseEnded, "下载中断，文件不完整。");
                    await file.FlushAsync(deadline.Token).ConfigureAwait(false);
                    return file.Position;
                }
                catch (OperationCanceledException error) when (!deadline.IsCancellationRequested)
                { throw new TimeoutException("下载长时间未收到数据，请检查网络后重试。", error); }
            }, deadline.Token, retries: 3).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        { throw new TimeoutException("下载超时，请检查网络后重试。", error); }
    }
}
