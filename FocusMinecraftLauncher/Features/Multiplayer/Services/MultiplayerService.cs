using System.ComponentModel;
using System.Windows;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Multiplayer.Models;
using FocusMinecraftLauncher.Infrastructure.Configuration;

namespace FocusMinecraftLauncher.Features.Multiplayer.Services;

/// <summary>联机后端路由：默认陶瓦，可在设置中切换为自建 EasyTier；会话期间不切换。</summary>
public sealed class MultiplayerService : ObservableObject, IDisposable
{
    public const string TerracottaMode = "terracotta";
    public const string EasyTierMode = "easytier";
    private readonly LauncherConfiguration _configuration;
    private readonly TerracottaMultiplayerService _terracotta;
    private readonly EasyTierMultiplayerService _easyTier;

    public MultiplayerService(LauncherConfiguration configuration)
    {
        _configuration = configuration;
        var settings = configuration.ReadLauncher()["multiplayer"] as System.Text.Json.Nodes.JsonObject;
        Mode = LauncherConfiguration.Text(settings?["backend"]).Equals(EasyTierMode, StringComparison.OrdinalIgnoreCase)
            ? EasyTierMode : TerracottaMode;
        _terracotta = new();
        _easyTier = new(configuration);
        _terracotta.PropertyChanged += Relay;
        _easyTier.PropertyChanged += Relay;
    }

    // 页面绑定会频繁查询模式，避免每次刷新都深拷贝整份启动器配置。
    public string Mode { get; private set; }
    public bool IsEasyTier => Mode == EasyTierMode;
    private object Current => IsEasyTier ? _easyTier : _terracotta;
    public bool CanChangeMode => !HasActivity && !IsStopping && CanStart;
    public bool IsBusy => IsEasyTier ? _easyTier.IsBusy : _terracotta.IsBusy;
    public bool HasSession => IsEasyTier ? _easyTier.HasSession : _terracotta.HasSession;
    public bool HasRoom => IsEasyTier ? _easyTier.HasSession : _terracotta.HasRoom;
    public bool HasActivity => _terracotta.HasActivity || _easyTier.HasActivity;
    public bool IsHosting => IsEasyTier ? _easyTier.IsHosting : _terracotta.IsHosting;
    public bool CanStart => IsEasyTier ? _easyTier.CanStart : _terracotta.CanStart;
    public bool IsStopping => IsEasyTier ? _easyTier.IsStopping : _terracotta.IsStopping;
    public bool ComponentInstalled => IsEasyTier ? _easyTier.ComponentInstalled : _terracotta.ComponentInstalled;
    public bool CanInstallComponents => IsEasyTier ? _easyTier.CanInstallComponents : _terracotta.CanInstallComponents;
    public bool IsInstallingComponents => IsEasyTier ? _easyTier.IsInstallingComponents : _terracotta.IsInstallingComponents;
    public bool CanCancelComponentInstallation => IsEasyTier ? _easyTier.CanCancelComponentInstallation : _terracotta.CanCancelComponentInstallation;
    public bool CanUninstall => IsEasyTier ? _easyTier.CanUninstall : _terracotta.CanUninstall;
    public string ComponentStatus => IsEasyTier ? _easyTier.ComponentStatus : _terracotta.ComponentStatus;
    public string RoomTitle => IsEasyTier ? _easyTier.RoomTitle : _terracotta.RoomTitle;
    public string Notice => IsEasyTier ? _easyTier.Notice : _terracotta.Notice;
    public NetworkSnapshot Snapshot => IsEasyTier ? _easyTier.Snapshot : _terracotta.Snapshot;
    public int PreferredMaxPlayers => IsEasyTier ? _easyTier.PreferredMaxPlayers : 0;
    public string DirectAddress => IsEasyTier ? "" : _terracotta.DirectAddress;
    public string SharedNode => IsEasyTier ? _easyTier.SharedNode : "";
    public string SharedNodeNetworkName => IsEasyTier ? _easyTier.SharedNodeNetworkName : "";
    public string SharedNodePassword => IsEasyTier ? _easyTier.SharedNodePassword : "";

    public bool SetMode(string mode)
    {
        if (!CanChangeMode) return false;
        string normalized = string.Equals(mode, EasyTierMode, StringComparison.OrdinalIgnoreCase) ? EasyTierMode : TerracottaMode;
        if (Mode == normalized) return true;
        _configuration.ChangeLauncher(root => LauncherConfiguration.Object(root, "multiplayer")["backend"] = normalized);
        Mode = normalized;
        Refresh();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        return true;
    }

    private void Relay(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, Current)) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;
        if (dispatcher.CheckAccess()) Refresh(); else _ = dispatcher.InvokeAsync(Refresh);
    }

    public void PreventStart(bool value)
    {
        _terracotta.PreventStart(value);
        _easyTier.PreventStart(value);
    }

    public Task InstallComponentsAsync() => IsEasyTier ? _easyTier.InstallComponentsAsync() : _terracotta.InstallComponentsAsync();
    public void CancelComponentInstallation()
    {
        if (IsEasyTier) _easyTier.CancelComponentInstallation(); else _terracotta.CancelComponentInstallation();
    }
    public Task UninstallAsync() => IsEasyTier ? _easyTier.UninstallAsync() : _terracotta.UninstallAsync();
    public Task<bool> SaveSharedNodeAsync(string address, string networkName = "", string password = "")
        => IsEasyTier ? _easyTier.SaveSharedNodeAsync(address, networkName, password) : Task.FromResult(false);
    public Task<string> TestSharedNodeAsync(string address, string networkName = "", string password = "", CancellationToken token = default)
        => IsEasyTier ? _easyTier.TestSharedNodeAsync(address, networkName, password, token) : Task.FromResult("陶瓦联机使用内置公共节点。");
    public Task<bool> StartAsync(string playerName, string roomName, string invitation, bool hosting, string avatarPixels = "", int maxPlayers = RoomInvitation.DefaultPlayers)
        => IsEasyTier ? _easyTier.StartAsync(playerName, roomName, invitation, hosting, avatarPixels, maxPlayers)
                      : _terracotta.StartAsync(playerName, roomName, invitation, hosting);
    public void UpdateLocalAvatar(string avatarPixels)
    {
        if (IsEasyTier) _easyTier.UpdateLocalAvatar(avatarPixels);
    }
    public Task StopAsync() => IsEasyTier ? _easyTier.StopAsync() : _terracotta.StopAsync();
    public void NotifyComponentsChanged()
    {
        if (IsEasyTier) _easyTier.NotifyComponentsChanged(); else _terracotta.NotifyComponentsChanged();
    }

    public void ValidateInvitation(string invitation)
    {
        if (IsEasyTier) _easyTier.ReadInvitation(invitation);
        else TerracottaMultiplayerService.ValidateInvitation(invitation);
    }

    public void Dispose()
    {
        _terracotta.Dispose();
        _easyTier.Dispose();
    }
}
