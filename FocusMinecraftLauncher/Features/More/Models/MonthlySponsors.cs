using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace FocusMinecraftLauncher.Features.More.Models;

internal sealed record SponsorInfo(string Name, string? Avatar);

/// <summary>启动器只读已筛选的公开名单，爱发电接口由仓库定时任务访问。</summary>
internal static class MonthlySponsors
{
    private const string Repository = "Voltucit/FocusMinecraft-Launcher";
    private static readonly string[] Sources =
    [
        $"https://raw.githubusercontent.com/{Repository}/afdian-sponsors/sponsors.json",
        $"https://api.github.com/repos/{Repository}/contents/sponsors.json?ref=afdian-sponsors"
    ];
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 1024 * 1024
    };
    private sealed record Feed(string Month, SponsorInfo[] Sponsors);

    internal static async Task<SponsorInfo[]> ReadAsync(string month, CancellationToken token)
    {
        foreach (var address in Sources)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.UserAgent.ParseAdd("FMLauncher");
                request.Headers.Accept.ParseAdd("application/vnd.github.raw+json");
                using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var data = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                var feed = JsonSerializer.Deserialize<Feed>(data, JsonSerializerOptions.Web);
                if (feed?.Month != month || feed.Sponsors == null) continue;
                if (feed.Sponsors.Any(person => person == null || string.IsNullOrWhiteSpace(person.Name))) continue;
                return feed.Sponsors;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                // 原始文件被缓存或不可达时，尝试仓库内容接口。
                token.ThrowIfCancellationRequested();
            }
        }
        throw new InvalidDataException("暂时无法读取本月发电者名单。");
    }
}
