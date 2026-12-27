using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FMCore.Accounts;

namespace FocusMinecraftLauncher.Infrastructure.Authentication;

/// <summary>浏览器授权只用于选择角色和换取游戏会话。设备代码、OAuth 令牌都不写入账号配置。</summary>
internal static class LittleSkinLoginService
{
    private const string ClientVariable = "FMLAUNCHER_LITTLESKIN_CLIENT_ID";
    private const string OAuth = "https://open.littleskin.cn/oauth";
    private const string Api = YggdrasilSessionService.LittleSkin;
    private const string Scopes = "Yggdrasil.PlayerProfiles.Read Yggdrasil.MinecraftToken.Create";
    private const string Expired = "LittleSkin 授权码已过期，请重新登录。";
    internal const string NotConfigured = "此版本尚未配置 LittleSkin 浏览器登录。你仍可通过「外置账号」使用 LittleSkin 的账号和密码登录。";

    // 正式构建优先采用打包时指定的公开 Client ID。未配置时允许本地开发者在启动前设置同名环境变量。
    private static readonly string ClientId = (typeof(LittleSkinLoginService).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "LittleSkinClientId")?.Value
        ?? Environment.GetEnvironmentVariable(ClientVariable) ?? "").Trim();
    internal static bool IsConfigured => ClientId.Length > 0;

    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 512 * 1024
    };

    internal sealed class LoginException(string message) : Exception(message);

    internal static async Task<YggdrasilAccount> LoginAsync(Guid? expectedProfile,
        Action<string, Uri> presentCode, Action authorized,
        Func<IReadOnlyList<YggdrasilProfile>, CancellationToken, Task<Guid>> selectProfile,
        CancellationToken token)
    {
        if (!IsConfigured) throw new LoginException(NotConfigured);
        var bearer = await AuthorizeAsync(presentCode, token);
        token.ThrowIfCancellationRequested();
        authorized();

        var data = await RequestAsync(Api + "/sessionserver/session/minecraft/profile", null, token, bearer);
        if (data.ValueKind != JsonValueKind.Array) throw InvalidResponse();
        var profiles = data.EnumerateArray().Select(ReadProfile).ToArray();
        if (profiles.Length == 0)
            throw new LoginException("此账号还没有角色，请先在 LittleSkin 创建角色。");

        token.ThrowIfCancellationRequested();
        var id = expectedProfile ?? (profiles.Length == 1 ? profiles[0].Uuid : await selectProfile(profiles, token));
        if (!profiles.Any(profile => profile.Uuid == id))
            throw new LoginException("此 LittleSkin 账号没有原来的角色。请使用原账号授权，或通过「添加账号」登录其他角色。");

        var session = await RequestAsync(Api + "/authserver/oauth",
            JsonContent.Create(new { uuid = id.ToString("N") }), token, bearer);
        if (!session.TryGetProperty("selectedProfile", out var value)) throw InvalidResponse();
        var selected = ReadProfile(value);
        if (selected.Uuid != id) throw new LoginException("LittleSkin 返回的角色与所选角色不一致，请重新登录。");

        // 由 FMCore 刷新并校验游戏令牌，后续启动、恢复和换肤共用其 YggdrasilAccount。
        return await new YggdrasilAuthenticator(Api).RestoreAsync(selected.Name, id,
            Required(session, "accessToken"), Required(session, "clientToken"), token);
    }

    private static async Task<string> AuthorizeAsync(Action<string, Uri> presentCode, CancellationToken token)
    {
        var device = await RequestAsync(OAuth + "/device_code", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["client_id"] = ClientId, ["scope"] = Scopes }), token);
        var code = Required(device, "user_code");
        var deviceCode = Required(device, "device_code");
        if (Required(device, "verification_uri") != OAuth + "/link" ||
            !device.TryGetProperty("expires_in", out var lifetime) || !lifetime.TryGetInt32(out var seconds) ||
            seconds is <= 0 or > 86400) throw InvalidResponse();
        int interval = device.TryGetProperty("interval", out var delay) ? delay.GetInt32() : 5;
        if (interval is <= 0 or > 86400) throw InvalidResponse();

        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(token);
        expiry.CancelAfter(TimeSpan.FromSeconds(seconds));
        token.ThrowIfCancellationRequested();
        // 只打开固定的 HTTPS 授权页，自动填入可展示的用户代码。
        presentCode(code, new Uri(OAuth + "/link?user_code=" + Uri.EscapeDataString(code)));
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), expiry.Token);
                var result = await RequestAsync(OAuth + "/token", new FormUrlEncodedContent(
                    new Dictionary<string, string>
                    {
                        ["client_id"] = ClientId, ["device_code"] = deviceCode,
                        ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
                    }), expiry.Token);
                switch (Field(result, "error"))
                {
                    case "authorization_pending": continue;
                    case "slow_down": interval += 5; continue;
                }
                if (!string.Equals(Field(result, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase))
                    throw InvalidResponse();
                return Required(result, "access_token");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && expiry.IsCancellationRequested)
        {
            throw new LoginException(Expired);
        }
    }

    private static async Task<JsonElement> RequestAsync(string url, HttpContent? content, CancellationToken token,
        string? bearer = null)
    {
        using var request = new HttpRequestMessage(content == null ? HttpMethod.Get : HttpMethod.Post, url) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await Http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new LoginException("LittleSkin 请求过于频繁，请稍后再登录。");
        if ((int)response.StatusCode >= 500) throw new LoginException("LittleSkin 服务暂时不可用，请稍后重试。");

        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: token).ConfigureAwait(false);
        var error = Field(json, "error");
        if (url == OAuth + "/token" && error is "authorization_pending" or "slow_down") return json;
        if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("code", out var status) &&
            status.ToString() is "401" or "403")
            throw new LoginException("LittleSkin 未授予角色或游戏登录权限，请重新授权。");
        if (response.IsSuccessStatusCode && error == null) return json;

        // 只显示已知错误，不把服务端响应、设备代码或令牌带到日志与错误报告中。
        throw new LoginException(error switch
        {
            "expired_token" => Expired,
            "access_denied" => "LittleSkin 授权已被拒绝。",
            "invalid_client" or "unauthorized_client" => "LittleSkin 未开放此客户端的设备授权，请检查 Client ID 和白名单。",
            "invalid_scope" or "insufficient_scope" => "LittleSkin 未开放读取角色或创建游戏令牌的权限。",
            _ when response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized =>
                "LittleSkin 未允许此操作，请检查应用权限并重新授权。",
            _ => "LittleSkin 登录失败，请稍后重试。"
        });
    }

    private static YggdrasilProfile ReadProfile(JsonElement item)
    {
        if (!Guid.TryParse(Required(item, "id"), out var id) || id == Guid.Empty) throw InvalidResponse();
        return new YggdrasilProfile(id, Required(item, "name"));
    }

    private static string? Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Required(JsonElement item, string key) =>
        Field(item, key) is { } value && !string.IsNullOrWhiteSpace(value) ? value : throw InvalidResponse();

    private static LoginException InvalidResponse() => new("LittleSkin 返回的登录信息不完整，请稍后重试。");
}
