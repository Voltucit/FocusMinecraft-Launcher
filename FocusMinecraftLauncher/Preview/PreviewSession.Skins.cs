using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using FMCore.Accounts;
using FocusMinecraftLauncher.Infrastructure.Authentication;

namespace FocusMinecraftLauncher.Preview;

public sealed partial class PreviewSession
{
    private OfficialSkinService? _skinService;
    private OfficialSkinService Skins => _skinService ??= new(_configuration.ConfigDirectory);
    private readonly Dictionary<Guid, CancellationTokenSource> _skinRequests = [];

    private PlayerSkinStore? _playerSkins;
    internal PlayerSkinStore PlayerSkins => _playerSkins ??= new(_configuration.ConfigDirectory);
    internal IEnumerable<string> LocalSkinTargets() =>
        Instances.Select(instance => instance.GameDirectory).Prepend(SavedSettings.GameDirectory);

    internal Task<OfficialSkinService.SkinImage> LoadOfflinePresetAsync(string preset)
    {
        var png = LocalSkinStore.ReadPresetPng(preset);
        return Task.Run(() => OfficialSkinService.DecodeSkin(png), _lifetime.Token);
    }

    // 皮肤库是可离开的子页，已确认的写入由会话持有，防止返回页面后重复提交。
    private bool _applyingLibrarySkin;
    internal async Task<string> ApplyLibrarySkinAsync(PreviewAccount target, OfficialSkinService.SkinImage skin,
        PlayerSkinStore.Look? outfit = null, YggdrasilAccount? confirmedExternal = null)
    {
        if (_applyingLibrarySkin) throw new InvalidOperationException("上一张皮肤仍在应用中，请稍后再试。");
        _applyingLibrarySkin = true;
        var previous = target.SkinPng;
        bool slim = target.IsSlimSkin;
        try
        {
            var instance = CurrentInstance;
            var result = await ApplyLibrarySkinCoreAsync(target, skin, outfit, confirmedExternal);
            if (previous != null && (!previous.AsSpan().SequenceEqual(skin.Png) || slim != skin.IsSlim))
            {
                var store = PlayerSkins;
                var id = target.Id;
                try { await Task.Run(() => store.SaveLook(id, "换装前的皮肤", previous, slim)); }
                catch (Exception error) when (IsSkinError(error)) { result += " 未能保存换装历史。"; }
            }
            if (!target.IsOnline && instance != null && instance == CurrentInstance)
                await OfferSkinLoaderAsync(target, instance);
            return result;
        }
        finally { _applyingLibrarySkin = false; }
    }

    private async Task<string> ApplyLibrarySkinCoreAsync(PreviewAccount target, OfficialSkinService.SkinImage skin,
        PlayerSkinStore.Look? outfit, YggdrasilAccount? confirmedExternal)
    {
        if (!Accounts.Contains(target) || target.IsRestoring || target.IsSkinLoading || IsEditingBlocked || IsLoading || IsAuthenticating)
            throw new InvalidOperationException("账号正在变更或暂时不可用，请稍后再试。");
        if (target.IsMicrosoft)
        {
            if (!target.IsValid || target.RuntimeAccount is not MicrosoftAccount account || account.Uuid != target.Uuid)
                throw new InvalidOperationException("请先重新登录要同步的正版账号。");
            bool changeCape = false;
            if (outfit is { Outfit: true })
            {
                var capes = await GetCapesAsync(account);
                if (outfit.CapeId != null && !capes.Any(c => c.Id == outfit.CapeId))
                    throw new InvalidOperationException("此账号没有搭配中的披风，未同步皮肤。");
                if (!Accounts.Contains(target) || !ReferenceEquals(target.RuntimeAccount, account))
                    throw new InvalidOperationException("账号已变更，请重新选择账号。");
                changeCape = capes.FirstOrDefault(c => c.IsActive)?.Id != outfit.CapeId;
            }
            await OfficialSkinService.UploadSkinAsync(account, skin, _lifetime.Token);
            var result = $"已同步到正版账号 {target.Name}。";
            if (changeCape)
            {
                try
                {
                    await Skins.SetCapeAsync(account, outfit!.CapeId, _lifetime.Token);
                    ProfileRevision++;
                }
                catch (Exception error) when (IsSkinError(error) || error is OperationCanceledException)
                { result = "皮肤已同步，披风未能确认，请刷新账号资料。"; }
            }
            if (Accounts.Contains(target) && ReferenceEquals(target.RuntimeAccount, account))
            {
                target.ApplySkin(skin.Head, skin.Png, skin.IsSlim, target.CapePng);
                await RefreshSkinAsync(target, true);
            }
            return result;
        }

        if (target.IsYggdrasil)
        {
            if (confirmedExternal == null || !target.IsValid || confirmedExternal.Uuid != target.Uuid ||
                !ReferenceEquals(target.RuntimeAccount, confirmedExternal))
                throw new InvalidOperationException("账号已变更或登录已失效，请重新登录并确认角色。");
            bool StillCurrent() => Accounts.Contains(target) && target.IsValid && target.Uuid == confirmedExternal.Uuid &&
                ReferenceEquals(target.RuntimeAccount, confirmedExternal);
            await OfficialSkinService.UploadYggdrasilSkinAsync(confirmedExternal, skin, StillCurrent, _lifetime.Token);
            const string pending = "皮肤站已接收上传，暂未确认新外观。请稍后刷新账号资料。";
            if (!StillCurrent()) return pending;
            var beforeRefresh = target.SkinPng;
            await RefreshSkinAsync(target, true);
            // 刷新失败时会保留旧缓存，不能用旧缓存确认本次上传。
            if (!StillCurrent() || target.SkinPng is not { } actual || actual == beforeRefresh ||
                target.IsSlimSkin != skin.IsSlim) return pending;
            try
            {
                bool matches = await Task.Run(() => PlayerSkinStore.TextureKey(actual) == PlayerSkinStore.TextureKey(skin.Png!));
                return matches && StillCurrent() && actual == target.SkinPng
                    ? $"已同步到角色 {target.Name}，重新进入游戏后查看。" : pending;
            }
            catch (Exception error) when (PlayerSkinStore.IsImageError(error)) { return pending; }
        }

        var name = target.Name;
        if (skin.Png == null || string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("角色名或皮肤无效，无法保存本地皮肤。");
        var targets = LocalSkinTargets().ToArray();
        var token = _lifetime.Token;
        int saved = await Task.Run(() => LocalSkinStore.SaveAsync(targets, name, skin.Png, token), token);
        if (saved == 0) throw new InvalidOperationException("没有可写入的游戏目录。");
        var cape = target.CapePng;
        var capeStatus = "";
        if (outfit is { Outfit: true, HasCape: true } && skin.CapePng is { } png)
        {
            try
            {
                await Task.Run(() => LocalSkinStore.SaveCape(targets, name, png, token), token);
                cape = png;
                capeStatus = " 披风已保存。";
            }
            catch (Exception error) when (IsSkinError(error)) { capeStatus = " 披风未能全部写入。"; }
        }
        if (Accounts.Contains(target) && target.Name == name)
        {
            target.ApplySkin(skin.Head, skin.Png, skin.IsSlim, cape);
            target.SetSkinState(false, "");
            SignalAccounts();
        }
        return $"已为 {name} 写入 {saved} 个游戏目录。{capeStatus}";
    }

    internal Task<IReadOnlyList<OfficialSkinService.CapeEntry>> GetCapesAsync(MicrosoftAccount account) =>
        Skins.GetCapesAsync(account, _lifetime.Token);

    internal async Task SetCapeAsync(PreviewAccount target, MicrosoftAccount account, string? capeId)
    {
        await Skins.SetCapeAsync(account, capeId, _lifetime.Token);
        if (!Accounts.Contains(target) || !ReferenceEquals(target.RuntimeAccount, account)) return;
        ProfileRevision++;
        await RefreshSkinAsync(target, true);
    }

    /// <summary>恢复已有正版账号的头像缓存，不把缓存恢复当作会话认证。</summary>
    private async Task RestoreSkinCacheAsync()
    {
        if (CurrentAccount is { IsOnline: false } current) await RefreshLocalSkinAsync(current);
        foreach (var account in Accounts.Where(account => account.IsMicrosoft || account.IsYggdrasil)
                     .OrderByDescending(account => account == CurrentAccount).ToArray())
        {
            try
            {
                if (account != CurrentAccount && !_otherAccountsReady.Task.IsCompleted)
                    await _otherAccountsReady.Task.WaitAsync(_lifetime.Token);
                if (!Accounts.Contains(account) || account.SkinPng != null) continue;
                var cached = await Skins.ReadCacheAsync(account.Uuid, _lifetime.Token);
                // 登录与缓存并行，晚到的旧头像不能覆盖本次会话新取回的皮肤。
                if (cached != null && account.SkinPng == null && Accounts.Contains(account))
                    account.ApplySkin(cached.Head, cached.Png, cached.IsSlim, cached.CapePng);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) when (IsSkinError(error))
            { Trace.TraceWarning("皮肤缓存无法读取：{0}", error.GetType().Name); }
        }
    }

    /// <summary>登录后或手动刷新时读取皮肤；正版走官方档案，外置账号走自己的验证服务。失败保留登录结果与可用的旧头像。</summary>
    public async Task RefreshSkinAsync(PreviewAccount account, bool replacePending = false, bool notify = false)
    {
        if (!(account.IsMicrosoft || account.IsYggdrasil) || !account.IsValid || account.RuntimeAccount == null || !Accounts.Contains(account)) return;
        var runtime = account.RuntimeAccount;
        if (_skinRequests.TryGetValue(account.Id, out var previous))
        { if (!replacePending) return; previous.Cancel(); }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _skinRequests[account.Id] = cancellation;
        account.SetSkinState(true, "正在读取皮肤…");
        try
        {
            var skin = runtime switch
            {
                MicrosoftAccount microsoft => await Skins.FetchAsync(microsoft, cancellation.Token),
                YggdrasilAccount external => await Skins.FetchYggdrasilAsync(external.ApiRoot, external.Uuid, cancellation.Token),
                _ => null
            };
            if (cancellation.IsCancellationRequested || !Accounts.Contains(account) || !ReferenceEquals(account.RuntimeAccount, runtime)) return;
            account.ApplySkin(skin?.Head, skin?.Png, skin?.IsSlim ?? false, skin?.CapePng);
            var message = skin?.Png == null ? "未获取到自定义皮肤，显示默认外观。" : skin.CacheSaved ? "" : "外观已更新，但皮肤缓存保存失败。";
            if (!string.IsNullOrEmpty(skin?.CapeMessage)) message = (message + " " + skin.CapeMessage).Trim();
            account.SetSkinState(false, message);
            if (notify) NotifyTask(message.Length > 0 ? message : $"已刷新 {account.Name} 的皮肤。", skin?.Png != null && !skin.CacheSaved);
        }
        catch (OperationCanceledException)
        {
            if (cancellation.IsCancellationRequested) return;
            account.SetSkinState(false, "皮肤服务响应超时，请稍后重试。");
            if (notify) NotifyTask(account.SkinMessage, true);
        }
        catch (Exception error) when (IsSkinError(error))
        {
            if (cancellation.IsCancellationRequested || !Accounts.Contains(account)) return;
            Trace.TraceWarning("官方皮肤读取失败：{0}", error.GetType().Name);
            var message = error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
                ? "皮肤授权不可用，请重新登录后重试。"
                : error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } ? "皮肤服务请求过于频繁，请稍后重试。"
                : error is HttpRequestException { StatusCode: HttpStatusCode.NotFound } ? "验证服务没有提供皮肤档案接口，请联系服主。"
                : error is HttpRequestException { StatusCode: { } status } ? $"皮肤服务返回 {status}，请稍后重试。"
                : error is HttpRequestException ? "无法连接皮肤服务，请检查网络后重试。" : "皮肤数据无法读取，请稍后重试。";
            account.SetSkinState(false, message + (account.HeadImage != null ? " 已保留缓存头像。" : " 显示默认头像。"));
            if (notify) NotifyTask(account.SkinMessage, true);
        }
        finally
        {
            if (_skinRequests.TryGetValue(account.Id, out var current) && ReferenceEquals(current, cancellation))
            { _skinRequests.Remove(account.Id); account.SetSkinState(false, account.SkinMessage); }
            SignalAccounts();
        }
    }
    private void CancelSkinRequest(Guid id)
    { if (_skinRequests.Remove(id, out var cancellation)) cancellation.Cancel(); }

    /// <summary>预览已保存的离线本地皮肤，只读取现有游戏目录，不修改皮肤或游戏文件。</summary>
    public async Task RefreshLocalSkinAsync(PreviewAccount account, bool notify = false)
    {
        if (account.IsOnline || !Accounts.Contains(account)) return;
        var name = account.Name;
        var paths = new[] { CurrentInstance?.GameDirectory, SavedSettings.GameDirectory }
            .Concat(Instances.Select(instance => instance.GameDirectory))
            .Where(directory => !string.IsNullOrWhiteSpace(directory))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        try
        {
            var skin = await Task.Run(async () =>
            {
                var directory = paths.FirstOrDefault(dir => File.Exists(LocalSkinStore.FileFor(dir!, name)));
                if (directory == null) return null;
                var path = LocalSkinStore.FileFor(directory, name);
                if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("本地皮肤图片过大。");
                var decoded = OfficialSkinService.DecodeSkin(await File.ReadAllBytesAsync(path, _lifetime.Token));
                var capePath = LocalSkinStore.CapeFor(directory, name);
                if (!File.Exists(capePath)) return decoded;
                try { return decoded with { CapePng = PlayerSkinStore.ReadCape(capePath) }; }
                catch (Exception error) when (IsSkinError(error)) { return decoded; }
            }, _lifetime.Token);
            if (Accounts.Contains(account) && account.Name == name)
            {
                account.ApplySkin(skin?.Head, skin?.Png, skin?.IsSlim ?? false, skin?.CapePng);
                account.SetSkinState(false, "");
                if (notify) NotifyTask(skin == null ? "未找到本地皮肤，已显示默认外观。" : $"已刷新 {name} 的本地皮肤。", false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsSkinError(error))
        {
            if (!Accounts.Contains(account) || account.Name != name) return;
            account.SetSkinState(false, "本地皮肤无法读取，请重新选择有效的 PNG 皮肤。");
            if (notify) NotifyTask(account.SkinMessage, true);
        }
    }

    private readonly HashSet<Guid> _profileRefreshes = [];
    /// <summary>资料的版本号，主页据此重新读取披风，避免两处各存一份过期数据。</summary>
    public int ProfileRevision { get => _profileRevision; private set { if (_profileRevision == value) return; _profileRevision = value; Changed(nameof(ProfileRevision)); } }
    private int _profileRevision;

    /// <summary>手动刷新资料：重新校验授权状态，再读取头像、皮肤与披风。</summary>
    public async Task<bool> RefreshProfileAsync(PreviewAccount account)
    {
        if (!account.IsOnline) return false;
        if (account.IsYggdrasil)
        {
            if (!Accounts.Contains(account) || !_profileRefreshes.Add(account.Id)) return false;
            try
            {
                account.SetRestoring(true);
                var result = await RestoreGameSessionAsync(account);
                if (!Accounts.Contains(account)) return false;
                if (result.Account is { } external)
                {
                    account.ApplyYggdrasil(external, result.Protected);
                    SaveAccountSelection();
                }
                else if (result.RequiresLogin) account.MarkLoginFailure("需要重新登录");
                if (!account.IsValid) return false;
                await RefreshSkinAsync(account, true);
                ProfileRevision++;
                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception error) when (IsSkinError(error))
            { Trace.TraceWarning("外置账号资料刷新失败：{0}", error.GetType().Name); account.MarkUnverified("暂时无法校验登录"); return false; }
            finally
            { _profileRefreshes.Remove(account.Id); account.SetRestoring(false); SignalAccounts(); }
        }
        if (!account.IsMicrosoft || !Accounts.Contains(account) || !_profileRefreshes.Add(account.Id)) return false;
        try
        {
            account.SetRestoring(true);
            await AuthenticateMicrosoftAsync(account, false);
            if (!account.IsValid) return false;
            await RefreshSkinAsync(account, true);
            if (account.RuntimeAccount is MicrosoftAccount runtime)
            {
                try { await Skins.GetCapesAsync(runtime, _lifetime.Token); }
                catch (OperationCanceledException) { return false; }
                catch (Exception error) when (IsSkinError(error))
                { Trace.TraceWarning("披风列表无法读取：{0}", error.GetType().Name); }
            }
            ProfileRevision++;
            return true;
        }
        finally
        {
            _profileRefreshes.Remove(account.Id);
            account.SetRestoring(false);
            SignalAccounts();
        }
    }
    private static bool IsSkinError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or HttpRequestException or JsonException or NotSupportedException or ArgumentException or InvalidOperationException
        or FormatException or System.Runtime.InteropServices.COMException;
}
