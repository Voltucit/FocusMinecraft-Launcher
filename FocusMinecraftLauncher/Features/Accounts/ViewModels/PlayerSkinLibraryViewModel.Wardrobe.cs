using System.IO;
using System.Windows.Input;
using FMCore.Accounts;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Infrastructure.Authentication;
using Look = FocusMinecraftLauncher.Infrastructure.Authentication.PlayerSkinStore.Look;
using SkinImage = FocusMinecraftLauncher.Infrastructure.Authentication.OfficialSkinService.SkinImage;

namespace FocusMinecraftLauncher.Features.Accounts.ViewModels;

internal sealed partial class PlayerSkinLibraryViewModel
{
    private Look? _look, _removeLook;
    private SkinImage? _baseSkin;
    private string _lookName = "", _capeName = "";
    private byte[]? _customCape;
    private bool _wearCape = true;

    public bool WardrobeOpen { get; private set; }
    public string WardrobeLabel => WardrobeOpen ? "返回皮肤列表" : "搭配与历史";
    public bool LocalCape => _target?.IsOnline == false;
    public bool ShowDraft => WardrobeOpen && _look == null;
    public bool ShowDetails => !Editing && !Confirming;
    public bool ShowActions => !ShowDraft && !Confirming;
    public string LookName { get => _lookName; set => Set(ref _lookName, value); }
    public string DraftTitle => Selected?.Name ?? "账号当前皮肤";
    public string CapeLabel => _customCape != null ? _capeName : LocalCape ? "一同保存当前披风" : "一同保存正版账号当前披风";
    public bool WearCape
    {
        get => _wearCape;
        set { if (Set(ref _wearCape, value) && ShowDraft) ShowDraftSkin(); }
    }
    public Look[] Outfits { get; private set; } = [];
    public Look[] History { get; private set; } = [];
    public UiCommand ToggleWardrobe { get; private set; } = null!;
    public UiCommand SaveLook { get; private set; } = null!;
    public UiCommand PreviewLook { get; private set; } = null!;
    public UiCommand RestoreLast { get; private set; } = null!;
    public UiCommand BackToDraft { get; private set; } = null!;
    public UiCommand RemoveLook { get; private set; } = null!;

    private void SetupWardrobe()
    {
        ToggleWardrobe = new(async _ =>
        {
            if (WardrobeOpen) CloseWardrobe();
            else await OpenWardrobeAsync();
        }, _ => HasTarget && CanFilter && !Managing && (WardrobeOpen || !HasSelection || CanPreview));
        SaveLook = new(async _ => await SaveLookAsync(),
            _ => ShowDraft && CanFilter && Preview?.Png != null && LookName.Trim().Length > 0);
        PreviewLook = new(async item => await PreviewLookAsync((Look)item!, false), item => CanFilter && item is Look);
        RestoreLast = new(async _ => await PreviewLookAsync(History[0], true), _ => CanFilter && History.Length > 0);
        BackToDraft = new(_ => { _look = null; ShowDraftSkin(); RefreshWardrobe(); Notice = ""; }, _ => CanFilter);
        RemoveLook = new(item =>
        {
            _removeLook = (Look)item!;
            SetMode(confirm: true, delete: true);
        }, item => CanFilter && item is Look);
    }

    private Task OpenWardrobeAsync() => RunAsync("正在读取搭配与历史…", async () =>
    {
        await ReloadLooksAsync();
        _baseSkin = Preview;
        if (_baseSkin == null && _target?.SkinPng is { } png)
        {
            var current = await Task.Run(() => OfficialSkinService.DecodeSkin(png), _token);
            _baseSkin = current with { IsSlim = _target.IsSlimSkin };
        }
        _token.ThrowIfCancellationRequested();
        WardrobeOpen = true;
        LookName = DraftTitle;
        _wearCape = !LocalCape || _target?.CapePng != null;
        ShowDraftSkin();
        RefreshWardrobe();
        Notice = _baseSkin == null ? "从皮肤列表选择一张皮肤，即可保存搭配。" : "";
    });

    private void CloseWardrobe()
    {
        WardrobeOpen = false;
        _look = null;
        _customCape = null;
        Preview = Selected == null || _baseSkin == null ? null : _baseSkin with { CapePng = _target?.CapePng };
        _baseSkin = null;
        RefreshWardrobe();
        Notice = "";
    }

    private void RefreshWardrobe()
    {
        Changed(nameof(WardrobeOpen)); Changed(nameof(WardrobeLabel)); Changed(nameof(ShowDraft));
        Changed(nameof(DraftTitle)); Changed(nameof(CapeLabel)); Changed(nameof(WearCape));
        SetMode();
    }

    private void ShowDraftSkin()
    {
        Preview = _baseSkin == null ? null : _baseSkin with
        {
            CapePng = WearCape ? _customCape ?? _target?.CapePng : null
        };
    }

    internal Task PickCapeAsync(string path) => RunAsync("正在读取披风…", async () =>
    {
        if (!LocalCape || !ShowDraft) return;
        var png = await Task.Run(() => PlayerSkinStore.ReadCape(path), _token);
        _customCape = png;
        _capeName = Path.GetFileName(path);
        WearCape = true;
        Changed(nameof(CapeLabel));
        ShowDraftSkin();
        Notice = "";
    });

    private async Task ReloadLooksAsync()
    {
        var id = _target!.Id;
        var all = await Task.Run(() => _store.GetLooks(id), _token);
        Outfits = all.Where(x => x.Outfit).ToArray();
        History = all.Where(x => !x.Outfit).ToArray();
        Changed(nameof(Outfits)); Changed(nameof(History));
    }

    private Task SaveLookAsync() => RunAsync("正在保存搭配…", async () =>
    {
        if (_target == null || Preview is not { Png: { } png } skin) return;
        var id = _target.Id;
        var name = LookName.Trim();
        var cape = _target.IsYggdrasil ? null : skin.CapePng;
        var alias = cape == null ? "保留原披风" : _customCape == null ? "本地披风" : _capeName;
        string? capeId = null;
        if (_target.IsMicrosoft)
        {
            alias = "不穿披风";
            if (WearCape)
            {
                if (!_target.IsValid || _target.RuntimeAccount is not MicrosoftAccount account)
                    throw new InvalidOperationException("请先重新登录，或取消勾选当前披风。");
                var capes = await _session.GetCapesAsync(account);
                _token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(account, _target.RuntimeAccount)) throw new InvalidOperationException("账号已变更，请重新打开皮肤库。");
                var active = capes.FirstOrDefault(x => x.IsActive);
                capeId = active?.Id;
                alias = active?.Alias ?? alias;
                if (active == null) cape = null;
            }
        }
        _look = await Task.Run(() => _store.SaveLook(id, name, png, skin.IsSlim, true, capeId, alias, cape), _token);
        Preview = skin with { CapePng = _target.IsYggdrasil ? _target.CapePng : cape };
        await ReloadLooksAsync();
        RefreshWardrobe();
        Notice = _session.NotifyResult($"已保存搭配「{name}」。");
    });

    private Task PreviewLookAsync(Look item, bool restore) => RunAsync("正在读取皮肤…", async () =>
    {
        var id = _target!.Id;
        var skin = await Task.Run(() => _store.ReadLook(id, item), _token);
        _token.ThrowIfCancellationRequested();
        _look = item;
        Preview = item.Outfit && !_target.IsYggdrasil && (_target.IsMicrosoft || item.HasCape) ? skin : skin with { CapePng = _target.CapePng };
        RefreshWardrobe();
        Notice = "";
        if (restore && Application.CanApply) BeginApply();
    });

    private async Task ConfirmLookAsync()
    {
        if (_removeLook is { } deleting)
        {
            var id = _target!.Id;
            await Task.Run(() => _store.RemoveLook(id, deleting), _token);
            if (_look == deleting) { _look = null; ShowDraftSkin(); }
            Notice = _session.NotifyResult(deleting.Outfit ? "已删除搭配。" : "已删除换装记录。");
        }
        else if (_look != null && Preview != null)
        {
            Applying = true;
            Notice = await _session.ApplyLibrarySkinAsync(_target!, Preview, _look, Application.ConfirmedExternal);
            _session.NotifyTask(Notice, false);
        }
        await ReloadLooksAsync();
        RefreshWardrobe();
    }
}
