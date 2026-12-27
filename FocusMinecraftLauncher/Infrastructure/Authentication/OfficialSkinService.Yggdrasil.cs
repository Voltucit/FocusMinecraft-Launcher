using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using FMCore.Accounts;

namespace FocusMinecraftLauncher.Infrastructure.Authentication;

public sealed partial class OfficialSkinService
{
    // 只向登录时确定的 HTTPS 验证服务提交令牌。档案里的材质地址只能用于匿名读取。
    internal static async Task UploadYggdrasilSkinAsync(YggdrasilAccount account, SkinImage skin,
        Func<bool> stillCurrent, CancellationToken cancellationToken)
    {
        if (skin.Png is not { Length: > 0 and <= 1024 * 1024 } png)
            throw new InvalidDataException("请选择不超过 1 MB 的 PNG 皮肤。");
        if (!YggdrasilSessionService.TryNormalize(account.ApiRoot.AbsoluteUri, out var root, out var error))
            throw new InvalidOperationException(error);
        const string login = "外置账号登录已失效，请重新登录。";
        if (account.Uuid == Guid.Empty || string.IsNullOrWhiteSpace(account.AccessToken))
            throw new InvalidOperationException(login);

        var site = account.ApiRoot.Authority;
        var unsupported = $"此皮肤站未开放该角色的皮肤上传，请前往 {site} 网站更换皮肤。";
        const string pending = "未能确认上传结果，请先刷新外置账号资料，避免重复上传。";
        const string busy = "皮肤站请求过于频繁，请稍后重试。";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        bool submitted = false;
        try
        {
            using var profile = new HttpRequestMessage(HttpMethod.Get,
                $"{root}/sessionserver/session/minecraft/profile/{account.Uuid:N}");
            var data = await ReadResponseAsync(profile, 256 * 1024, timeout.Token);
            if (!AllowsSkinUpload(data, account.Uuid)) throw new InvalidOperationException(unsupported);
            if (!stillCurrent()) throw new InvalidOperationException("外置账号已变更，请重新选择角色并确认。");

            using var request = new HttpRequestMessage(HttpMethod.Put, $"{root}/api/user/profile/{account.Uuid:N}/skin");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
            var form = new MultipartFormDataContent();
            request.Content = form;
            // LittleSkin 的 PUT 解析器只匹配带引号的 name 和 filename，默认 Add 重载会省略这些引号。
            var model = new StringContent(skin.IsSlim ? "slim" : "");
            model.Headers.ContentDisposition = ContentDispositionHeaderValue.Parse("form-data; name=\"model\"");
            form.Add(model);
            var file = new ByteArrayContent(png);
            file.Headers.ContentDisposition = ContentDispositionHeaderValue.Parse("form-data; name=\"file\"; filename=\"skin.png\"");
            file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(file);

            submitted = true;
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NoContent) return;
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                var insufficient = await InsufficientSkinPointsAsync(response.Content, timeout.Token);
                throw new InvalidOperationException(insufficient
                    ? $"皮肤站积分不足，请前往 {site} 查看积分和衣柜。"
                    : $"皮肤站拒绝了这次换肤，请前往 {site} 检查角色权限和衣柜。");
            }
            response.EnsureSuccessStatusCode();
            throw new InvalidOperationException($"皮肤站未确认上传，请刷新资料或前往 {site} 网站更换皮肤。");
        }
        catch (HttpRequestException ex)
        {
            var message = ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized => login,
                HttpStatusCode.TooManyRequests => busy,
                HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                    or HttpStatusCode.NotImplemented or (>= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest) => unsupported,
                HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType
                    when submitted => $"皮肤站未接受这张皮肤，请检查格式和尺寸，或前往 {site} 网站更换。",
                _ => submitted ? pending : "无法读取外置角色的上传权限，请检查网络后重试。"
            };
            throw new InvalidOperationException(message);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new InvalidOperationException($"无法确认角色的上传权限，请前往 {site} 网站更换皮肤。");
        }
        catch (Exception ex) when ((ex is IOException or OperationCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(submitted ? pending : "读取皮肤站资料超时，请稍后重试。");
        }
    }

    // 只识别已知错误，避免将外置服务返回的原文、凭据或 HTML 带到提示里。
    private static async Task<bool> InsufficientSkinPointsAsync(HttpContent content, CancellationToken token)
    {
        try
        {
            await content.LoadIntoBufferAsync(16 * 1024, token);
            using var document = JsonDocument.Parse(await content.ReadAsByteArrayAsync(token));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("errorMessage", out var value) ||
                value.ValueKind != JsonValueKind.String) return false;
            var message = value.GetString()!;
            return message.Contains("积分不足") || message.Contains("積分不足") ||
                message.Contains("not enough score", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("don't have enough score", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("insufficient points", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("lack-score", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException or OperationCanceledException)
        { return false; }
    }

    private static bool AllowsSkinUpload(byte[] data, Guid uuid)
    {
        using var document = JsonDocument.Parse(data);
        var profile = document.RootElement;
        if (profile.ValueKind != JsonValueKind.Object ||
            !profile.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            !Guid.TryParse(id.GetString(), out var actual) || actual != uuid)
            throw new InvalidDataException("角色档案不匹配。");
        return profile.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Array &&
            properties.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                name.ValueEquals("uploadableTextures") && item.TryGetProperty("value", out var value) &&
                value.ValueKind == JsonValueKind.String &&
                value.GetString()!.Split(',', StringSplitOptions.TrimEntries).Contains("skin", StringComparer.OrdinalIgnoreCase));
    }
}
