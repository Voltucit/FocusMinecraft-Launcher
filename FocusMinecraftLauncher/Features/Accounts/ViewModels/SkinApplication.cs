using System.ComponentModel;
using System.Windows.Input;
using FMCore.Accounts;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Infrastructure.Authentication;
using FocusMinecraftLauncher.Preview;
using SkinImage = FocusMinecraftLauncher.Infrastructure.Authentication.OfficialSkinService.SkinImage;

namespace FocusMinecraftLauncher.Features.Accounts.ViewModels;

/// <summary>两种皮肤库共用账号、适用性提示和确认文案。只检查正在使用的游戏实例。</summary>
internal sealed class SkinApplication : ObservableObject, IDisposable
{
    private readonly PreviewSession _session;
    private string _loader = "", _current = "", _previewKey = "";
    private (PreviewInstance? Instance, string? Directory, string? Loader, string? Version, bool Installing)? _checked;
    private int _checkId;
    public bool CanInstallLoader { get; private set; }
    public UiCommand InstallLoader { get; }
    private byte[]? _png;
    private SkinImage? _preview;
    private bool _disposed;
    internal event Action? CurrentChanged;
    public PreviewAccount? Account { get; }
    internal YggdrasilAccount? ConfirmedExternal { get; private set; }
    public string ApplyLabel => Account?.IsMicrosoft == true ? "同步到正版账号" :
        Account?.IsLittleSkin == true ? "同步到 LittleSkin" :
        Account?.IsYggdrasil == true ? "同步到外置皮肤站" : "使用本地皮肤";
    public string ConfirmText => Account?.IsOnline == true ? "确认同步" : "确认使用";
    public bool Unsupported => Account?.IsMicrosoft == true && _preview is { Width: not 64 };
    public bool CanApply => Account != null && _preview?.Png != null && !Unsupported;
    public bool Current => _preview != null && Matches(_previewKey, _preview.IsSlim);
    public string Hint => Unsupported ? "高清皮肤只能试穿或保存，正版同步需要 64×64 或 64×32 的皮肤。" : _loader;

    internal SkinApplication(PreviewSession session, PreviewAccount? account)
    {
        _session = session;
        Account = account;
        InstallLoader = new(async _ =>
        {
            if (_session.CurrentInstance is not { } instance || account == null) return;
            await _session.OfferSkinLoaderAsync(account, instance, manual: true);
            _checked = null;
            InstanceChanged(null, new(null));
        }, _ => !_disposed && CanInstallLoader && !_session.IsEditingBlocked);
        if (account == null) return;
        account.PropertyChanged += AccountChanged;
        if (!account.IsOnline)
        {
            session.PropertyChanged += InstanceChanged;
            session.InstanceContentChanged += ContentChanged;
        }
        AccountChanged(null, new(null));
        InstanceChanged(null, new(null));
    }

    internal bool Matches(string? key, bool slim) =>
        _current.Length > 0 && key == _current && Account?.IsSlimSkin == slim;

    internal string? PrepareApply()
    {
        ConfirmedExternal = Account?.RuntimeAccount as YggdrasilAccount;
        if (Account is { IsOnline: true, IsValid: false } || Account?.IsYggdrasil == true && ConfirmedExternal == null)
            return "请先重新登录要同步的账号。";
        return null;
    }

    internal static string ExternalConfirmation(string name, string player, YggdrasilAccount account)
    {
        var cost = account.ApiRoot.IdnHost.Equals("littleskin.cn", StringComparison.OrdinalIgnoreCase)
            ? "上传可能消耗 LittleSkin 积分。" : "";
        return $"将「{name}」上传到 {account.ApiRoot.Authority} 并替换角色 {player} 的皮肤？披风保持不变。{cost}";
    }

    internal string Confirmation(string name, PlayerSkinStore.Look? look = null)
    {
        if (Account?.IsMicrosoft == true)
        {
            var cape = look is not { Outfit: true } ? "" :
                look.CapeId == null ? "，并取消当前披风" : $"，并换上披风「{look.CapeName}」";
            return $"将「{name}」同步到 Minecraft 正版角色 {Account.Name}{cape}？";
        }
        if (Account?.IsYggdrasil == true)
            return ConfirmedExternal == null ? "" : ExternalConfirmation(name, Account.Name, ConfirmedExternal);
        if (Account is not { IsOnline: false }) return "";
        var files = look is { Outfit: true, HasCape: true } ? "皮肤和披风" : "皮肤";
        return $"为离线角色 {Account.Name} 使用「{name}」？将覆盖各游戏目录中同名角色的本地{files}。";
    }

    internal async void PreviewChanged(SkinImage? skin)
    {
        if (!ReferenceEquals(_preview, skin)) ConfirmedExternal = null;
        _preview = skin;
        _previewKey = "";
        Changed(nameof(Unsupported)); Changed(nameof(Hint)); Changed(nameof(Current));
        Changed(nameof(CanApply)); CommandManager.InvalidateRequerySuggested();
        if (skin?.Png == null || Account == null) return;
        var key = await GetKeyAsync(skin.Png);
        if (_disposed || _preview != skin) return;
        _previewKey = key;
        Changed(nameof(Current));
    }

    private static async Task<string> GetKeyAsync(byte[] png)
    {
        try { return await Task.Run(() => PlayerSkinStore.TextureKey(png)); }
        catch (Exception error) when (PlayerSkinStore.IsImageError(error)) { return ""; }
    }

    private async void AccountChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        var png = Account?.SkinPng;
        if (png != _png)
        {
            _png = png;
            _current = "";
            if (png != null)
            {
                var key = await GetKeyAsync(png);
                if (_disposed || png != _png) return;
                _current = key;
            }
        }
        Changed(nameof(Current));
        CurrentChanged?.Invoke();
    }

    private void ContentChanged(string root, string id)
    {
        if (_session.CurrentInstance is not { } instance || instance.Root != root || instance.Id != id) return;
        _checked = null;
        InstanceChanged(null, new(null));
    }

    private async void InstanceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || Account?.IsOnline != false || e.PropertyName is { Length: > 0 } and not (nameof(PreviewSession.CurrentInstance) or nameof(PreviewSession.DisplayInstance)
            or nameof(PreviewSession.ActiveTask))) return;
        var instance = _session.CurrentInstance;
        var dir = instance?.GameDirectory;
        var installing = instance != null && _session.InstallingSkinLoader(instance);
        var key = (instance, dir, instance?.Loader, instance?.Version, installing);
        if (_checked == key) return;
        _checked = key;
        var check = ++_checkId;
        if (instance == null || string.IsNullOrWhiteSpace(dir))
            SetLoaderHint("未选择游戏版本，游戏内显示本地皮肤需要 CustomSkinLoader。");
        else if (!instance.SupportsMods || string.IsNullOrWhiteSpace(instance.Version))
            SetLoaderHint("本地皮肤需要 CustomSkinLoader，请先选择 Forge、NeoForge 或 Fabric 版本。");
        else if (installing)
            SetLoaderHint("正在安装 CustomSkinLoader，可在任务记录中查看进度。");
        else
        {
            SetLoaderHint("");
            var state = await Task.Run(() => LocalSkinStore.DetectLoader(dir));
            if (_disposed || check != _checkId) return;
            SetLoaderHint(state switch
            {
                LocalSkinStore.LoaderState.Installed => "当前版本已检测到 CustomSkinLoader。",
                LocalSkinStore.LoaderState.Disabled => "CustomSkinLoader 已停用，请在 Mod 管理中启用。",
                LocalSkinStore.LoaderState.Missing => $"「{instance.Name}」缺少 CustomSkinLoader。",
                _ => "无法检查当前版本的 mods 目录，请检查目录权限。"
            }, state == LocalSkinStore.LoaderState.Missing);
        }
    }

    private void SetLoaderHint(string hint, bool canInstall = false)
    {
        _loader = hint;
        CanInstallLoader = canInstall;
        Changed(nameof(Hint));
        Changed(nameof(CanInstallLoader));
        CommandManager.InvalidateRequerySuggested();
    }

    public void Dispose()
    {
        _disposed = true;
        if (Account != null) Account.PropertyChanged -= AccountChanged;
        _session.PropertyChanged -= InstanceChanged;
        _session.InstanceContentChanged -= ContentChanged;
        ConfirmedExternal = null;
    }
}
