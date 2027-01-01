using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using FMCore.Accounts;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Infrastructure.Authentication;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Preview;
using FocusMinecraftLauncher.Presentation.Dialogs;

namespace FocusMinecraftLauncher.Features.Accounts.ViewModels;

/// <summary>每组菜单绑定一个确定的账号。主页使用当前账号，账号页使用正在查看的账号。</summary>
public sealed class AccountActionsViewModel : ObservableObject
{
    private readonly PreviewSession _session;
    private readonly Func<bool> _canManage;
    private readonly Action<string, bool> _notice;
    private bool _loadingCapes, _changingPreset;
    private int _capeRevision = -1;
    private MicrosoftAccount? _capeOwner;
    private IReadOnlyList<CapeChoice> _capes = [];

    public PreviewAccount Account { get; }
    public bool IsAvailable => _session.Accounts.Contains(Account);
    public bool IsOffline => !Account.IsOnline;
    private bool CanManage => IsAvailable && _canManage() && !_changingPreset;
    private bool CanEditCapes => CanManage && !_loadingCapes && Account is { IsMicrosoft: true, IsValid: true, IsRestoring: false };
    public IReadOnlyList<CapeChoice> CapeOptions { get => _capes; private set => Set(ref _capes, value); }
    public string LocalSkinStatus => Account.IsYggdrasil || Account.Name.Length == 0 ? ""
        : LocalSkinTargets().Any(directory => File.Exists(LocalSkinStore.FileFor(directory, Account.Name)))
            ? "本地皮肤 " + Account.Name + ".png"
            : Account.IsMicrosoft ? "" : "本地皮肤未设置";
    public string UploadLabel => Account.IsLittleSkin ? "同步到 LittleSkin" : "同步到外置皮肤站";
    public string SkinRefreshHint => Account.IsMicrosoft ? "重新读取官方皮肤与头像"
        : Account.IsLittleSkin ? "从 LittleSkin 刷新皮肤与头像"
        : Account.IsYggdrasil ? "从外置验证服务刷新皮肤与头像" : "重新读取本地皮肤与头像";
    public UiCommand RefreshSkin { get; }
    public UiCommand SaveSkin { get; }
    public UiCommand UploadLocalSkin { get; }
    public UiCommand RemoveLocalSkin { get; }
    public UiCommand UseDefaultSkin { get; }
    public UiCommand RefreshCapes { get; }
    public UiCommand SetCape { get; }
    public UiCommand OpenProfile { get; }
    public UiCommand OpenPassword { get; }
    public UiCommand RenameOffline { get; }
    public UiCommand RefreshProfile { get; }

    public AccountActionsViewModel(PreviewSession session, PreviewAccount account, Func<bool> canManage,
        Action renameOffline, Action<string, bool> notice)
    {
        _session = session;
        Account = account;
        _canManage = canManage;
        _notice = notice;
        RefreshSkin = new(async _ =>
        {
            if (account.IsOnline) await session.RefreshSkinAsync(account, notify: true);
            else await session.RefreshLocalSkinAsync(account, notify: true);
        }, _ => CanManage && account.IsValid && !account.IsSkinLoading && !account.IsRestoring);
        SaveSkin = new(async _ => await SaveSkinAsync(), _ => IsAvailable && account.SkinPng != null);
        UploadLocalSkin = new(async _ => await UploadLocalSkinAsync(), _ => CanManage && account.Name.Length > 0);
        UseDefaultSkin = new(async p => await UseDefaultSkinAsync((string)p!), p =>
            p is "Steve" or "Alex" && IsOffline && CanManage && !account.IsSkinLoading && !account.IsRestoring);
        RemoveLocalSkin = new(async _ =>
        {
            var removed = LocalSkinStore.Remove(LocalSkinTargets(), account.Name);
            await session.RefreshLocalSkinAsync(account);
            session.NotifyTask(removed > 0 ? "本地皮肤已移除" : "没有可移除的本地皮肤", removed == 0);
            session.SignalAccounts();
        }, _ => !account.IsYggdrasil && CanManage && account.Name.Length > 0);
        RefreshCapes = new(async _ => await LoadCapesAsync(manual: true), _ => CanEditCapes);
        SetCape = new(async p => await ChangeCapeAsync((CapeChoice)p!), p =>
            p is CapeChoice { Id.Length: > 0 } choice && CanEditCapes && CapesCurrent && CapeOptions.Contains(choice));
        OpenProfile = new(_ => OpenExternal("https://www.minecraft.net/en-us/msaprofile"), _ => account.IsMicrosoft);
        OpenPassword = new(_ => OpenExternal("https://account.microsoft.com/security"), _ => account.IsMicrosoft);
        RenameOffline = new(_ => renameOffline(), _ => IsOffline && CanManage);
        RefreshProfile = new(async _ =>
        {
            notice("", false);
            var refreshed = await session.RefreshProfileAsync(account);
            notice(refreshed ? "资料已刷新。" : "资料刷新未完成，请重新登录后重试。", !refreshed);
        }, _ => account.IsOnline && CanManage && !account.IsSkinLoading && !account.IsRestoring);
    }

    private bool CapesCurrent => _capeRevision == _session.ProfileRevision && ReferenceEquals(_capeOwner, Account.RuntimeAccount);

    public void EnsureCapesLoaded()
    {
        if (!CapesCurrent && RefreshCapes.CanExecute(null)) _ = LoadCapesAsync();
    }

    private async Task LoadCapesAsync(bool manual = false)
    {
        if (Account.RuntimeAccount is not MicrosoftAccount account) return;
        _loadingCapes = true;
        var revision = _session.ProfileRevision;
        CapeOptions = [new("", "正在读取披风…", false, SetCape)];
        try
        {
            var capes = await _session.GetCapesAsync(account);
            if (!IsAvailable) return;
            if (!ReferenceEquals(Account.RuntimeAccount, account) || revision != _session.ProfileRevision)
            {
                _capeRevision = -1;
                CapeOptions = [new("", "资料已变更，请刷新列表", false, SetCape)];
                if (manual) _notice("账号资料已变更，请重新刷新披风列表。", true);
                return;
            }
            _capeOwner = account;
            _capeRevision = revision;
            CapeOptions = capes.Count == 0 ? [new("", "没有可用披风", false, SetCape)]
                : capes.Select(c => new CapeChoice(c.Id, c.Alias, c.IsActive, SetCape)).ToArray();
            if (manual) _notice(capes.Count == 0 ? "当前账号没有可用披风。" : $"披风列表已刷新，共 {capes.Count} 件。", false);
        }
        catch (Exception error)
        {
            _capeRevision = -1;
            CapeOptions = [new("", "读取披风失败，请刷新列表", false, SetCape)];
            if (manual && IsAvailable) _notice(RuntimeSupport.Error(error), true);
        }
        finally { _loadingCapes = false; CommandManager.InvalidateRequerySuggested(); }
    }

    private async Task ChangeCapeAsync(CapeChoice choice)
    {
        if (Account.RuntimeAccount is not MicrosoftAccount account) return;
        _loadingCapes = true;
        try
        {
            await _session.SetCapeAsync(Account, account, choice.IsActive ? null : choice.Id);
            if (!IsAvailable || !ReferenceEquals(Account.RuntimeAccount, account)) return;
            _session.NotifyTask(choice.IsActive ? $"披风（{choice.Alias}）已取消" : $"披风（{choice.Alias}）修改成功", false);
            await LoadCapesAsync();
        }
        catch (Exception error) { _session.NotifyTask(RuntimeSupport.Error(error), true); }
        finally { _loadingCapes = false; CommandManager.InvalidateRequerySuggested(); }
    }

    private async Task SaveSkinAsync()
    {
        if (Account.SkinPng is not { } png) return;
        var dialog = new SaveFileDialog { Title = "保存皮肤文件", Filter = "PNG 图片|*.png", FileName = "Minecraft-skin.png", DefaultExt = ".png", AddExtension = true };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
        try { await File.WriteAllBytesAsync(dialog.FileName, png); _notice("皮肤文件已保存。", false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _notice("皮肤文件保存失败，请检查所选位置的写入权限。", true); }
    }

    private IEnumerable<string> LocalSkinTargets() => _session.LocalSkinTargets();

    private async Task UseDefaultSkinAsync(string preset)
    {
        var name = Account.Name;
        _changingPreset = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var skin = await _session.LoadOfflinePresetAsync(preset);
            if (!IsAvailable || !_canManage() || Account.Name != name || !IsOffline) return;
            if (!MessageDialog.ConfirmAction($"切换为 {preset}",
                $"将替换各游戏目录中「{name}」的本地皮肤。游戏内显示需要 CustomSkinLoader。", "确认切换").Accepted) return;
            if (!IsAvailable || !_canManage() || Account.Name != name || !IsOffline) return;
            var result = await _session.ApplyLibrarySkinAsync(Account, skin);
            Changed(nameof(LocalSkinStatus));
            _session.NotifyTask($"已切换为 {preset}。{result}", false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (PlayerSkinStore.IsImageError(error))
        {
            _session.NotifyTask(error is InvalidDataException or InvalidOperationException
                ? error.Message : RuntimeSupport.Error(error), true);
        }
        finally
        {
            _changingPreset = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task UploadLocalSkinAsync()
    {
        var account = Account;
        var dialog = new OpenFileDialog { Title = "选择皮肤文件", Filter = "PNG 图片|*.png", CheckFileExists = true };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
        try
        {
            // 正版账号原有的本地文件操作保持独立。官方同步在皮肤库中单独确认。
            if (account.IsMicrosoft)
            {
                var png = await File.ReadAllBytesAsync(dialog.FileName);
                LocalSkinStore.Validate(png);
                if (!CanManage) return;
                var saved = await LocalSkinStore.SaveAsync(LocalSkinTargets().ToArray(), account.Name, png, CancellationToken.None);
                _session.NotifyTask($"本地皮肤已保存到 {saved} 个游戏目录", false);
                _session.SignalAccounts();
                return;
            }
            var path = dialog.FileName;
            var skin = await Task.Run(() => PlayerSkinStore.Read(path));
            if (!CanManage) return;
            YggdrasilAccount? confirmed = null;
            if (account.IsYggdrasil)
            {
                if (!account.IsValid || account.RuntimeAccount is not YggdrasilAccount external)
                    throw new InvalidOperationException($"请先重新登录{account.Kind}。");
                var question = SkinApplication.ExternalConfirmation(Path.GetFileName(path), account.Name, external);
                if (!MessageDialog.ConfirmAction(UploadLabel, question, "确认同步").Accepted) return;
                confirmed = external;
            }
            var result = await _session.ApplyLibrarySkinAsync(account, skin, confirmedExternal: confirmed);
            _session.NotifyTask(result, false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (PlayerSkinStore.IsImageError(error))
        {
            _session.NotifyTask(error is InvalidDataException or InvalidOperationException
                ? error.Message : RuntimeSupport.Error(error), true);
        }
    }

    private void OpenExternal(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        { _notice("无法打开浏览器，请检查系统默认浏览器设置。", true); }
    }
}

public sealed record CapeChoice(string Id, string Alias, bool IsActive, UiCommand Command);
