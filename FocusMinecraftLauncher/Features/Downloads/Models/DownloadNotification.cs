namespace FocusMinecraftLauncher.Features.Downloads.Models;

/// <summary>一次独立的前端提示；重复文本也能重新触发显示，不表示真实下载完成。</summary>
public sealed class DownloadNotification(string message, bool isError, Action? showDetails = null)
{
    // 同一窗口内的版本切换只展示最后一次选择，不能按实例分别排队。
    private static readonly object InstanceSwitchKey = new();
    internal static DownloadNotification ForInstanceSwitch(string name) =>
        new($"已切换到版本「{name}」。", false) { OperationKey = InstanceSwitchKey };
    internal bool IsInstanceSwitch => ReferenceEquals(OperationKey, InstanceSwitchKey);

    public string Message { get; } = message;
    public bool IsError { get; } = isError;
    public bool IsInformational { get; init; }
    internal object? OperationKey { get; init; }
    public bool HasDetails => showDetails != null;
    public Common.UiCommand ShowDetails { get; } = new(_ => showDetails?.Invoke(), _ => showDetails != null);
}
