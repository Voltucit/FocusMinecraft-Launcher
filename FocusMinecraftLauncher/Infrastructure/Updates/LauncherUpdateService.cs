using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FMLauncher.UpdateShared;

namespace FocusMinecraftLauncher.Infrastructure.Updates;

public sealed record UpdateRelease(string Version, string Notes, Uri Page, UpdateManifest? Manifest, byte[]? ManifestBytes, byte[]? Signature, Uri? Package)
{
    public string DisplayVersion => UpdateProduct.DisplayVersion(Version);
}
public sealed record UpdateTransfer(long Bytes, long Total, double BytesPerSecond, bool Accelerated);

/// <summary>仅接受正式发布的更新。公益节点只转发公开附件，安装仍依赖内置公钥验证。</summary>
public sealed partial class LauncherUpdateService : IDisposable
{
    private enum Route { Direct, Proxy, RetryDirect }
    private static readonly Route[] Routes = [Route.Direct, Route.Proxy, Route.RetryDirect];
    private readonly HttpClient _client = new(new HttpClientHandler { UseCookies = false });
    // GH-Proxy 直接返回附件流。禁止节点把请求重定向至其他站点。
    private readonly HttpClient _proxy = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly string _root;
    private readonly string _key = UpdateProduct.PublicKey(typeof(App).Assembly);
    public string CurrentVersion => UpdateProduct.Version(typeof(App).Assembly);
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_key);
    public static Uri ReleasePage => new("https://github.com/" + UpdateProduct.Repository + "/releases");
    public LauncherUpdateService(string root)
    {
        _root = Path.GetFullPath(root);
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(Runtime.CommunitySource.UserAgent);
        _proxy.DefaultRequestHeaders.UserAgent.ParseAdd(Runtime.CommunitySource.UserAgent);
    }
    private static Uri Asset(string? tag, string name) => GitHubAddress(ReleasePage.AbsoluteUri +
        (tag == null ? "/latest/download/" : "/download/" + Uri.EscapeDataString(tag) + "/") + Uri.EscapeDataString(name));

    private async Task<HttpResponseMessage> GetAsync(Uri uri, Route route, CancellationToken token, long offset = 0)
    {
        bool proxy = route == Route.Proxy;
        // 只转发本仓库的公开附件地址，不转发 GitHub 重定向产生的临时签名链接。
        var target = proxy ? new Uri("https://gh-proxy.org/" + GitHubAddress(uri.AbsoluteUri).AbsoluteUri) : uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        if (offset > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, null);
        return await (proxy ? _proxy : _client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    /// <summary>官方查询优先。已取得的标签始终锁定，只有直连未能取得标签时才读取最新签名附件。</summary>
    public async Task<UpdateRelease?> CheckAsync(CancellationToken token)
    {
        if (!ReleaseVersion.TryParse(CurrentVersion, out var current)) throw new InvalidDataException("当前程序版本号无效。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        bool signedUpdates = IsConfigured && RuntimeInformation.ProcessArchitecture == Architecture.X64;
        string? tag = null;
        foreach (var route in Routes)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            if (route == Route.Direct && signedUpdates) attempt.CancelAfter(TimeSpan.FromSeconds(5));
            if (route == Route.Proxy) attempt.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                if (tag == null && route != Route.Proxy)
                {
                    var latest = await LatestTagAsync(attempt.Token).ConfigureAwait(false);
                    if (!ReleaseVersion.TryParse(latest, out var next) || next.IsPrerelease)
                        throw new InvalidDataException("没有可用的正式更新版本。");
                    if (next.CompareTo(current) <= 0) return null;
                    tag = latest;
                    if (!signedUpdates) return await ManualAsync(tag, timeout.Token).ConfigureAwait(false);
                }

                var data = BytesAsync(Asset(tag, UpdateProduct.ManifestName), 4 * 1024 * 1024, attempt.Token, route);
                var sig = BytesAsync(Asset(tag, UpdateProduct.SignatureName), 128, attempt.Token, route);
                var files = await Task.WhenAll(data, sig).ConfigureAwait(false);
                var manifest = UpdateManifest.Verify(files[0], files[1], _key);
                if (tag != null && manifest.Version != tag.TrimStart('v'))
                    throw new InvalidDataException("发布版本与更新清单不一致。");
                if (!ReleaseVersion.TryParse(manifest.Version, out var version) || version.IsPrerelease)
                    throw new InvalidDataException("没有可用的正式更新版本。");
                if (version.CompareTo(current) <= 0) return null;

                // 发布工作流的标签为 v{版本号}。不使用节点返回的链接或未签名的版本信息。
                var verifiedTag = tag ?? "v" + manifest.Version;
                var page = TagPage(verifiedTag);
                return new(manifest.Version, await ReleaseNotesAsync(page, timeout.Token).ConfigureAwait(false), page,
                    manifest, files[0], files[1], Asset(verifiedTag, manifest.PackageName));
            }
            catch (HttpRequestException ex) when (route != Route.Proxy && tag != null && ex.StatusCode == HttpStatusCode.NotFound)
            {
                return await ManualAsync(tag, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (signedUpdates && route != Route.RetryDirect && !timeout.IsCancellationRequested &&
                (ex is HttpRequestException or IOException or OperationCanceledException || route == Route.Proxy && ex is InvalidDataException))
            {
                // 节点缓存过期、清单与签名不匹配时，丢弃节点结果，回到 GitHub 复查。
            }
        }
        throw new UnreachableException();
    }

    private static Uri TagPage(string tag) => GitHubAddress(ReleasePage.AbsoluteUri + "/tag/" + Uri.EscapeDataString(tag));

    private async Task<UpdateRelease> ManualAsync(string tag, CancellationToken token)
    {
        var page = TagPage(tag);
        return new(tag.TrimStart('v'), await ReleaseNotesAsync(page, token).ConfigureAwait(false), page, null, null, null, null);
    }

    private async Task<string> LatestTagAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasePage.AbsoluteUri + "/latest");
        request.Headers.Accept.ParseAdd("text/html");
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        EnsureUpdateResponse(response);
        var page = GitHubAddress(response.RequestMessage?.RequestUri?.AbsoluteUri ?? "");
        var prefix = "/" + UpdateProduct.Repository + "/releases/tag/";
        if (!page.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException("更新服务没有返回有效的正式发布地址。");
        return Uri.UnescapeDataString(page.AbsolutePath[prefix.Length..]);
    }
    /// <summary>发布说明从官方订阅读取；说明不可用不影响已经验证的更新附件。</summary>
    private async Task<string> ReleaseNotesAsync(Uri page, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var data = await BytesAsync(new Uri(ReleasePage.AbsoluteUri + ".atom"), 2 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            XNamespace atom = "http://www.w3.org/2005/Atom";
            var address = Uri.UnescapeDataString(page.AbsoluteUri);
            var entry = XDocument.Parse(Encoding.UTF8.GetString(data)).Root?.Elements(atom + "entry")
                .FirstOrDefault(item => item.Elements(atom + "link").Any(link =>
                    Uri.UnescapeDataString((string?)link.Attribute("href") ?? "") == address));
            var notes = entry?.Element(atom + "content")?.Value ?? "";
            notes = Regex.Replace(notes, @"</(?:p|div|h[1-6]|ul|ol)>|<br\s*/?>", "\n\n", RegexOptions.IgnoreCase);
            notes = Regex.Replace(notes, @"<li\b[^>]*>", "\n- ", RegexOptions.IgnoreCase);
            notes = WebUtility.HtmlDecode(Regex.Replace(notes, @"<[^>]+>", "")).Trim();
            return notes.Length > 16000 ? notes[..16000] : notes;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return ""; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or System.Xml.XmlException) { return ""; }
    }
    private static Uri GitHubAddress(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || !uri.AbsolutePath.StartsWith("/" + UpdateProduct.Repository + "/releases/", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidDataException("更新地址不属于启动器发布仓库。");
        return uri;
    }
    /// <summary>保留 HTTP 状态供调用方区分附件缺失、访问拒绝与请求过于频繁。</summary>
    private static void EnsureUpdateResponse(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var message = response.StatusCode switch
        {
            HttpStatusCode.Forbidden => "更新服务拒绝访问（HTTP 403），请稍后重试或打开发布页面。",
            HttpStatusCode.TooManyRequests => "更新请求过于频繁（HTTP 429），请稍后重试。",
            HttpStatusCode.NotFound => "未找到更新版本或附件（HTTP 404），请打开发布页面确认。",
            _ => $"更新服务返回 HTTP {(int)response.StatusCode}，请稍后重试或打开发布页面。"
        };
        throw new HttpRequestException(message, null, response.StatusCode);
    }
    private async Task<byte[]> BytesAsync(Uri uri, int limit, CancellationToken token, Route route = Route.Direct)
    {
        using var response = await GetAsync(uri, route, token).ConfigureAwait(false);
        EnsureUpdateResponse(response);
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("更新服务返回内容过大。");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream(); var buffer = new byte[16 * 1024]; int length;
        while ((length = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        { if (output.Length + length > limit) throw new InvalidDataException("更新服务返回内容过大。"); await output.WriteAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false); }
        return output.ToArray();
    }
    /// <summary>下载落入独立会话，只有签名、完整包和解压文件全部验证通过才登记为可安装。</summary>
    public async Task<string> DownloadAsync(UpdateRelease release, IEnumerable<string> gameDirectories, IProgress<UpdateTransfer> progress, CancellationToken token)
    {
        var manifest = release.Manifest ?? throw new InvalidOperationException("此版本只能从发布页面手动下载。");
        var id = Guid.NewGuid().ToString("N"); var job = UpdatePaths.Job(_root, id); Directory.CreateDirectory(job);
        UpdatePaths.AtomicBytes(Path.Combine(job, "manifest.json"), release.ManifestBytes!);
        UpdatePaths.AtomicBytes(Path.Combine(job, "manifest.sig"), release.Signature!);
        var journal = new UpdateJournal { Id = id, Root = _root, Version = manifest.Version,
            ProtectedDirectories = gameDirectories.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
        foreach (var file in manifest.Files) UpdatePaths.ProgramFile(_root, file.Path, journal.ProtectedDirectories);
        var partial = Path.Combine(job, "package.part");
        try
        {
            await DownloadVerifiedAsync(GitHubAddress(release.Package!.AbsoluteUri), manifest, partial, progress, token).ConfigureAwait(false);
            File.Move(partial, Path.Combine(job, "package.zip"));
            await Task.Run(() => UpdatePackage.PrepareAsync(_root, id, _key, token), token).ConfigureAwait(false);
            UpdatePaths.Save(Path.Combine(job, "job.json"), journal); return id;
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }
    private bool IsApplicable(UpdateManifest manifest, UpdateJournal journal) =>
        manifest.Version == journal.Version &&
        ReleaseVersion.TryParse(manifest.Version, out var next) && !next.IsPrerelease &&
        ReleaseVersion.TryParse(CurrentVersion, out var current) && next.CompareTo(current) > 0;

    public async Task<UpdateRelease?> RestorePreparedAsync(string id, CancellationToken token)
    {
        var job = UpdatePaths.Job(_root, id);
        var journal = UpdatePaths.ReadJournal(Path.Combine(job, "job.json"));
        if (journal.Phase != "Prepared") return null;
        var bytes = await File.ReadAllBytesAsync(Path.Combine(job, "manifest.json"), token);
        var signature = await File.ReadAllBytesAsync(Path.Combine(job, "manifest.sig"), token);
        var manifest = UpdateManifest.Verify(bytes, signature, _key);
        if (!IsApplicable(manifest, journal)) return null;
        await UpdateManifest.VerifyFileAsync(Path.Combine(job, "package.zip"), manifest.PackageSize, manifest.PackageSha256, token);
        return new(manifest.Version, "", ReleasePage, manifest, bytes, signature, null);
    }
    public async Task StartUpdaterAsync(string id, CancellationToken token)
    {
        var job = UpdatePaths.Job(_root, id); var path = Path.Combine(job, "job.json"); var journal = UpdatePaths.ReadJournal(path);
        if (journal.Phase != "Prepared") throw new InvalidOperationException("更新包尚未准备完成。");
        var manifest = await Task.Run(() => UpdatePackage.PrepareAsync(_root, id, _key, token), token);
        if (!IsApplicable(manifest, journal)) throw new InvalidDataException("此更新包与当前版本或更新记录不匹配，请重新检查更新。");
        using var current = Process.GetCurrentProcess();
        journal.ParentPid = current.Id; journal.ParentStartedUtcTicks = current.StartTime.ToUniversalTime().Ticks;
        journal.ParentExecutable = Environment.ProcessPath ?? throw new IOException("无法确定当前程序位置。");
        UpdatePaths.Save(path, journal);
        var ready = Path.Combine(job, "ready"); if (File.Exists(ready)) File.Delete(ready);
        using var updater = UpdateBootstrap.StartHelper(_root, id, "--apply");
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!File.Exists(ready))
            {
                token.ThrowIfCancellationRequested();
                if (updater.HasExited) throw new IOException("临时更新器未能启动，请检查写入权限或安全软件提示。");
                if (DateTime.UtcNow > deadline) throw new IOException("临时更新器准备超时，请重试。");
                await Task.Delay(100, token);
            }
        }
        catch
        {
            // 主程序仍在运行，更新器尚未进入替换阶段；收回本次启动，避免留下等待退出的进程。
            if (!updater.HasExited) { updater.Kill(true); await updater.WaitForExitAsync(); }
            journal.Phase = "Prepared"; UpdatePaths.Save(path, journal);
            if (File.Exists(ready)) File.Delete(ready);
            throw;
        }
    }
    public void Dispose()
    {
        _client.Dispose();
        _proxy.Dispose();
    }
}
