using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using FocusMinecraftLauncher.Infrastructure.Authentication;

namespace FocusMinecraftLauncher.Preview;

public sealed partial class PreviewSession
{
    /// <summary>新增时允许选角色，重新登录只接受原 UUID。原有外置账号保留单独的记录。</summary>
    public async Task<PreviewAccount?> LoginLittleSkinAsync(PreviewAccount? existing = null)
    {
        if (IsAuthenticating || IsEditingBlocked || IsLoading ||
            existing != null && (!existing.IsLittleSkin || existing.IsRestoring || !Accounts.Contains(existing))) return null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        BeginLogin("LittleSkin 授权", "正在获取授权码…", cancellation);
        try
        {
            var runtime = await LittleSkinLoginService.LoginAsync(existing?.Uuid,
                (code, uri) =>
                {
                    LoginCode = code;
                    LoginUri = uri;
                    LoginProgress = "请在浏览器中核对授权码并允许登录。";
                    LoginHint = OpenVerification(uri)
                        ? "已打开 LittleSkin 授权页，若未自动填入，请复制下方代码。"
                        : "请点击「打开授权页面」，或手动访问下方网址。";
                    SignalAccounts();
                },
                () =>
                {
                    LoginCode = ""; LoginUri = null; LoginHint = "";
                    LoginProgress = "正在读取 LittleSkin 角色并验证游戏会话…";
                },
                SelectYggdrasilProfileAsync, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (existing != null && !Accounts.Contains(existing)) return null;
            var target = existing ?? Accounts.FirstOrDefault(a => a.IsLittleSkin && a.Uuid == runtime.Uuid);
            if (target?.IsRestoring == true)
            {
                LoginError = NotifyResult("此角色正在恢复登录，请稍后重试。", true);
                return null;
            }

            var encrypted = YggdrasilSessionService.Protect(runtime);
            target ??= new PreviewAccount(new StoredAccount { Type = "LittleSkin", Name = runtime.Username, Uuid = runtime.Uuid });
            target.ApplyYggdrasil(runtime, encrypted);
            if (!Accounts.Contains(target)) Accounts.Add(target);
            CurrentAccount = target;
            SaveAccountSelection();
            _ = RefreshSkinAsync(target, true);
            NotifyTask($"已登录 LittleSkin 角色 {target.Name}。", false);
            return target;
        }
        catch (LittleSkinLoginService.LoginException error) { LoginError = NotifyResult(error.Message, true); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { LoginError = "已取消 LittleSkin 登录。"; }
        catch (TaskCanceledException error) when (error.InnerException is TimeoutException)
        { LoginError = NotifyResult("连接 LittleSkin 超时，请检查网络后重试。", true); }
        catch (OperationCanceledException) { LoginError = "已取消 LittleSkin 登录。"; }
        catch (HttpRequestException) { LoginError = NotifyResult("无法连接 LittleSkin，请检查网络后重试。", true); }
        catch (CryptographicException) { LoginError = NotifyResult("无法加密 LittleSkin 登录信息，请检查 Windows 用户配置。", true); }
        catch (Exception error)
        {
            Trace.TraceWarning("LittleSkin 登录失败：{0}", error.GetType().Name);
            LoginError = NotifyResult("无法验证 LittleSkin 角色或游戏会话，请重新登录。", true);
        }
        finally
        {
            EndLogin();
            SignalAccounts();
        }
        return null;
    }
}
