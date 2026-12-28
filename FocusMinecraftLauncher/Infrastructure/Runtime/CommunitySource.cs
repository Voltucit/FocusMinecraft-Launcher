using System;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FMCore.Downloads;
using FMCore.ModsResources;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

/// <summary>社区资源默认自动选择；Modrinth 查询及下载可回退，CurseForge 仍优先 MCIM。</summary>
public static class CommunitySource
{
    public const string MirrorName = "MCIM 镜像源";
    public const string AutomaticName = "自动选择";
    public const string OfficialName = "仅使用官方源";
    /// <summary>镜像按「名称/版本号」识别接入方，注册用的 UA 与这里保持一致；版本号取自程序集，跟随发布走。</summary>
    public static string UserAgent { get; } = "FocusMinecraftLauncher/" + (typeof(CommunitySource).Assembly.GetName().Version is { } version
        ? version.ToString(3)
        : "2.0.8");

    private const string MirrorRoot = "https://mod.mcimirror.top";

    public static DownloadSource Automatic { get; } = new(AutomaticName, Resolve, automaticSelection: true);
    public static DownloadSource Mirror { get; } = new(MirrorName, Resolve);
    public static DownloadSource Official { get; } = DownloadSource.Official;

    /// <summary>未配置时自动选择；已保存的手动选择继续生效。</summary>
    public static DownloadSource Current { get; private set; } = Automatic;

    public static void Apply(LauncherConfiguration configuration)
    {
        var name = LauncherConfiguration.Text(configuration.ReadLauncher()["downloads"]?["communitySource"]);
        Current = name switch { OfficialName => Official, MirrorName => Mirror, _ => Automatic };
    }

    public static ModrinthClient NewClient() => new(UserAgent) { Source = Current };

    private static long _preferOfficialUntil;

    // 仅用于可重放的浏览查询。手动选源和后台预热保持单路，下载仍由 FMCore 处理。
    internal static Task<T> BrowseAsync<T>(Func<ModrinthClient, CancellationToken, Task<T>> read,
        bool background = false, int headStartMs = 450, CancellationToken token = default)
    {
        var client = NewClient();
        if (client.Source != Automatic || background)
            return MirrorGate.QueryAsync(() => read(client, token), token, background);

        return DownloadRecovery.RetryAsync(_ => FastestAsync(read, headStartMs, token), token, retries: 1);
    }

    private static async Task<T> FastestAsync<T>(Func<ModrinthClient, CancellationToken, Task<T>> read,
        int headStartMs, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancellation = stop.Token;
        var preferOfficial = Interlocked.Read(ref _preferOfficialUntil) > Environment.TickCount64;
        Task<T> Start(bool official) => MirrorGate.RunAsync(async () =>
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            attempt.CancelAfter(TimeSpan.FromSeconds(12));
            var client = new ModrinthClient(UserAgent) { Source = official ? Official : Mirror };
            try { return await read(client, attempt.Token).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException("读取 Modrinth 元数据超时。", error);
            }
        }, cancellation);

        var primary = Start(preferOfficial);
        try
        {
            await Task.WhenAny(primary, Task.Delay(headStartMs, cancellation)).ConfigureAwait(false);
            if (primary.IsCompletedSuccessfully) return await primary.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            // 首个响应可能是错误。等到确有可用结果才取消另一条请求，避免慢源拖住页面。
            var backup = Start(!preferOfficial);
            var first = await Task.WhenAny(primary, backup).ConfigureAwait(false);
            var other = first == primary ? backup : primary;
            var winner = first;
            if (!first.IsCompletedSuccessfully)
            {
                _ = first.Exception;
                winner = other;
                try { await other.ConfigureAwait(false); }
                catch when (!token.IsCancellationRequested && first.Exception is { } failure && other.Exception is { } second)
                {
                    throw new AggregateException("Modrinth 的两个来源都未能返回结果。", failure, second);
                }
            }
            else
            {
                _ = other.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            if (winner == backup)
                Interlocked.Exchange(ref _preferOfficialUntil, preferOfficial ? 0 : Environment.TickCount64 + 90_000);
            return await winner.ConfigureAwait(false);
        }
        finally { stop.Cancel(); }
    }

    /// <summary>官方地址到镜像地址的映射；未覆盖的主机返回 null，调用方保留原地址。</summary>
    private static string? Resolve(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url)) return null;
        return url.Host.ToLowerInvariant() switch
        {
            "api.modrinth.com" when MirrorsMetadata(url.AbsolutePath) => MirrorRoot + "/modrinth" + url.PathAndQuery,
            "cdn.modrinth.com" => MirrorRoot + url.PathAndQuery,
            _ => null
        };
    }

    /// <summary>只替换 MCIM 已提供的端点；作者团队等未镜像的补充接口保留官方地址。</summary>
    private static bool MirrorsMetadata(string path) => path.Trim('/').Split('/') switch
    {
        ["v2", "project", _] or ["v2", "project", _, "version"] => true,
        ["v2", "projects"] or ["v2", "search"] or ["v2", "versions"] => true,
        ["v2", "version", _] or ["v2", "version_file", _] or ["v2", "version_file", _, "update"] => true,
        ["v2", "version_files"] or ["v2", "version_files", "update"] => true,
        ["v2", "tag", "category" or "game_version" or "loader"] => true,
        _ => false
    };
}
