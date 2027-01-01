using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Features.Accounts.ViewModels;

/// <summary>管理共享账户列表及认证入口；资料选择与正版认证分别处理。</summary>
public sealed class AccountsViewModel : ObservableObject, IDisposable
{
    private PreviewAccount? _selected;
    private string _notice = "", _renameName = "", _renameUuid = "", _renameError = "";
    private bool _renaming, _savingRename;
    private PreviewAccount? _renameTarget;
    private bool _remove, _compact;
    public PreviewSession Session { get; }
    public PreviewAccount? Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value))
            {
                CancelRenameEditor();
                AccountActions = value == null ? null : new(Session, value,
                    () => CanManage && ReferenceEquals(Selected, value),
                    () => BeginRename(value), (message, failed) => { if (ReferenceEquals(Selected, value)) Notice = Session.NotifyResult(message, failed); });
                Changed(nameof(AccountActions));
                if (value is { IsOnline: false }) _ = Session.RefreshLocalSkinAsync(value);
            }
            ConfirmRemove = false; Changed(nameof(HasSelection));
        }
    }
    public AccountActionsViewModel? AccountActions { get; private set; }
    public bool HasSelection => Selected != null;
    public bool IsCompact { get => _compact; set => Set(ref _compact, value); }
    public bool ConfirmRemove { get => _remove; set => Set(ref _remove, value); }
    public string Notice { get => _notice; private set => Set(ref _notice, value); }
    public bool IsRenaming { get => _renaming; private set => Set(ref _renaming,value); }
    public bool CanEditRename => !_savingRename;
    public string RenameName { get => _renameName; set => SetProfileField(ref _renameName, value, nameof(RenameName)); }
    public string RenameUuid { get => _renameUuid; set => SetProfileField(ref _renameUuid, value, nameof(RenameUuid)); }

    private void SetProfileField(ref string field, string value, string property)
    {
        if (!Set(ref field, value, property)) return;
        RenameError = "";
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }
    public string RenameError { get => _renameError; private set => Set(ref _renameError,value); }
    private bool CanManage => !_savingRename && !Session.IsEditingBlocked && !Session.IsLoading && !Session.IsAuthenticating;
    public UiCommand ShowAdd { get; }
    public UiCommand AddMicrosoft { get; }
    public UiCommand OpenLogin { get; }
    public UiCommand CancelLogin { get; }
    /// <summary>重新复制授权码（自动复制失败或需要再粘贴一次时用）。</summary>
    public UiCommand CopyLoginCode { get; }
    public UiCommand SetDefault { get; }
    public UiCommand UseAccount { get; }
    /// <summary>离线账号的 UUID 常被服务器白名单或插件使用，提供一键复制。</summary>
    public UiCommand CopyUuid { get; }
    public UiCommand Relogin { get; }
    public UiCommand RequestRemove { get; }
    public UiCommand Remove { get; }
    public UiCommand CancelRemove { get; }
    public UiCommand SaveRename { get; }
    public UiCommand CancelRename { get; }

    /// <summary>主页和账号页共用离线账号资料编辑器。</summary>
    public void BeginRename(PreviewAccount? account = null)
    {
        if(!CanManage)return;
        var target=account??Selected;
        if(target==null||target.IsMicrosoft||target.IsYggdrasil||!Session.Accounts.Contains(target))return;
        Selected = target;
        _renameTarget = target;
        RenameName = target.Name;
        RenameUuid = target.UuidText;
        RenameError = "";
        ConfirmRemove=false;Notice="";IsRenaming=true;
    }
    private void CancelRenameEditor()
    { IsRenaming=false;_renameTarget=null;RenameError=""; }
    private async Task SaveRenameAsync()
    {
        if (_renameTarget is not { } target || !CanManage) return;
        var name = RenameName.Trim();
        RenameError = Session.ValidateOfflineProfile(name, RenameUuid, out var uuid, target);
        if (RenameError.Length > 0) return;
        var nameChanged = target.Name != name;
        if (!nameChanged && uuid == target.Uuid) return;
        if (uuid != target.Uuid && !Presentation.Dialogs.MessageDialog.Confirm("修改离线账号 UUID",
            $"原 UUID\n{target.UuidText}\n\n新 UUID\n{uuid:D}\n\n存档和服务器可能将你视为新玩家，背包和进度不会自动迁移。请先记下原 UUID，以便切回。",
            "确认修改", "取消")) return;

        _savingRename = true;
        Changed(nameof(CanEditRename));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        try
        {
            if (!await Session.UpdateOfflineAccountAsync(target, name, uuid))
            {
                if (ReferenceEquals(Selected, target))
                    RenameError = Session.NotifyResult("账号资料保存失败，请检查程序目录的写入权限后重试。", true);
                return;
            }
            if (nameChanged) await Session.RefreshLocalSkinAsync(target);
            if (ReferenceEquals(Selected, target))
            {
                CancelRenameEditor();
                Notice = Session.NotifyResult("已更新离线账号资料。");
            }
        }
        catch(Exception error){if(ReferenceEquals(Selected,target))RenameError=Session.NotifyResult(Infrastructure.Runtime.RuntimeSupport.Error(error), true);}
        finally{_savingRename=false;Changed(nameof(CanEditRename));System.Windows.Input.CommandManager.InvalidateRequerySuggested();}
    }

    /// <summary>主页与账户页使用相同的添加和认证流程。</summary>
    public void BeginAdd(bool microsoft)
    {
        CancelRenameEditor();
        Selected = Session.CurrentAccount;
        Notice = "";
        if (microsoft) AddMicrosoft.Execute(null); else ChooseAccountType();
    }
    public AccountsViewModel(PreviewSession session)
    {
        Session = session; Selected = session.CurrentAccount;
        ShowAdd = new(_ => ChooseAccountType(), _ => CanManage);
        AddMicrosoft = new(async _ => { CancelRenameEditor(); Notice = ""; await session.LoginMicrosoftAsync(); Selected = session.CurrentAccount; }, _ => CanManage);
        SaveRename = new(async _ => await SaveRenameAsync(), _ => IsRenaming && CanManage && _renameTarget is { } target
            && (RenameName.Trim() != target.Name || !Guid.TryParse(RenameUuid.Trim(), out var uuid) || uuid != target.Uuid));
        CancelRename = new(_=>CancelRenameEditor(),_=>!_savingRename);
        SetDefault = new(_ => { if (Selected is { } account) { session.SetDefaultAccount(account); Notice = Session.NotifyResult("已设为默认账号。"); } },
            _ => Selected is { IsDefault: false } && CanManage);
        UseAccount = new(_ =>
        {
            if (Selected is not { } account || ReferenceEquals(session.CurrentAccount, account)) return;
            session.CurrentAccount = account;
            Notice = Session.NotifyResult("已切换到 " + account.Name + "。");
        }, _ => Selected is { IsCurrent: false } && CanManage);
        CopyUuid = new(_ =>
        {
            if (Selected is not { } account || account.UuidText.Length == 0) return;
            try { Clipboard.SetText(account.UuidText); Notice = Session.NotifyResult("UUID 已复制。"); }
            catch (ExternalException) { Notice = Session.NotifyResult("无法写入剪贴板，请手动复制。", true); }
            catch (InvalidOperationException) { Notice = Session.NotifyResult("无法写入剪贴板，请手动复制。", true); }
        }, _ => Selected is { IsMicrosoft: false } && Selected.Uuid != Guid.Empty);
        Relogin = new(async _ => { Notice = ""; await session.ReloginAsync(Selected); }, _ => Selected is { CanRelogin: true, IsRestoring: false } && CanManage);
        OpenLogin = new(_ =>
        {
            try { Process.Start(new ProcessStartInfo(session.LoginUri!.AbsoluteUri) { UseShellExecute = true }); }
            catch (Win32Exception) { Notice = Session.NotifyResult("无法打开浏览器，请手动打开授权网址。", true); }
        }, _ => session.LoginUri is { Scheme: "https" });
        CancelLogin = new(_ => session.CancelLogin(), _ => session.IsAuthenticating);
        CopyLoginCode = new(_ =>
        {
            if (session.LoginCode.Length == 0) return;
            try { Clipboard.SetText(session.LoginCode); Notice = Session.NotifyResult("授权代码已复制。"); }
            catch (ExternalException) { Notice = Session.NotifyResult("无法写入剪贴板，请手动选择代码复制。", true); }
            catch (InvalidOperationException) { Notice = Session.NotifyResult("无法写入剪贴板，请手动选择代码复制。", true); }
        }, _ => session.LoginCode.Length > 0);
        RequestRemove = new(_ => {CancelRenameEditor();ConfirmRemove = true;}, _ => Selected != null && CanManage);
        CancelRemove = new(_ => ConfirmRemove = false);
        Remove = new(_ =>
        {
            if (Selected is not { } account) return;
            session.Accounts.Remove(account);
            Selected = session.CurrentAccount ?? session.Accounts.FirstOrDefault(); ConfirmRemove = false;
            Notice = Session.NotifyResult("已移除本机账户记录及授权缓存，游戏文件不受影响。");
        }, _ => Selected != null && CanManage);
        session.PropertyChanged += SessionChanged;
        _ = session.ValidateAccountsAsync();
    }
    /// <summary>先问账号类型与输入，再在后台执行；所有输入都在对话框内完成。</summary>
    private async void ChooseAccountType()
    {
        CancelRenameEditor();
        Notice = "";
        if (Presentation.Dialogs.AccountTypeDialog.Ask(Session) is not { } request) return;
        switch (request.Kind)
        {
            case Presentation.Dialogs.AccountTypeDialog.Choice.Microsoft:
                if (AddMicrosoft.CanExecute(null)) AddMicrosoft.Execute(null);
                break;
            case Presentation.Dialogs.AccountTypeDialog.Choice.LittleSkin:
                if (CanManage && await Session.LoginLittleSkinAsync() is { } player)
                {
                    Selected = player;
                    Notice = $"已登录 LittleSkin 角色 {player.Name}。";
                }
                break;
            case Presentation.Dialogs.AccountTypeDialog.Choice.Offline:
                if (CanManage)
                {
                    Selected = Session.AddOfflineAccount(request.Name, request.OfflineUuid);
                    Notice = Session.NotifyResult("已添加账号。");
                }
                break;
            case Presentation.Dialogs.AccountTypeDialog.Choice.Yggdrasil:
                await LoginYggdrasilAsync(request.Server, request.Login, request.Password);
                break;
        }
    }

    private async Task LoginYggdrasilAsync(string server, string login, string password)
    {
        Notice = "正在登录外置账号…";
        try
        {
            CancelRenameEditor();
            var account = await Session.LoginYggdrasilAsync(server, login, password);
            Selected = account;
            Notice = Session.NotifyResult("外置账号已登录。");
        }
        catch (OperationCanceledException) { Notice = "已取消登录。"; }
        catch (Exception error) { Notice = (await Session.ReportErrorAsync(error, "外置账号登录", "验证账号与选择角色")).Summary; }
        finally { System.Windows.Input.CommandManager.InvalidateRequerySuggested(); }
    }
    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PreviewSession.Accounts) or nameof(PreviewSession.CurrentAccount)
            && (Selected == null || !Session.Accounts.Contains(Selected)))
            Selected = Session.CurrentAccount ?? Session.Accounts.FirstOrDefault();
    }
    public void Dispose() => Session.PropertyChanged -= SessionChanged;
}
