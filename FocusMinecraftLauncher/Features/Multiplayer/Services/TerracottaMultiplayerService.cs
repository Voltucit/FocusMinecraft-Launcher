using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Multiplayer.Models;
using FocusMinecraftLauncher.Presentation.Dialogs;

namespace FocusMinecraftLauncher.Features.Multiplayer.Services;

/// <summary>同一时间只运行一次安装或联机，启动、轮询和清理由同一个任务持有。</summary>
public sealed class TerracottaMultiplayerService : ObservableObject, IDisposable
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 1024 * 1024 };

    private Process? _process;
    private NetworkProcessJob? _job;
    private CancellationTokenSource? _operation;
    private Task _work = Task.CompletedTask;
    private Task? _uninstall;
    private string _runtime = "", _baseUrl = "", _roomTitle = "", _notice = "", _componentState = "", _directAddress = "";
    private bool _busy, _hasSession, _hosting, _preventStart, _installingComponents, _stopping, _disposed;
    private static readonly NetworkSnapshot Idle = new("尚未联机", "", false, false, "", []);
    private NetworkSnapshot _snapshot = Idle;

    public bool IsBusy => _busy || _uninstall != null;
    public bool HasSession => _hasSession;
    // 自动下载组件时已经有建房或加入请求，仍可从大厅返回进度页取消。
    public bool HasRoom => _operation != null && !_installingComponents;
    public bool HasActivity => _operation != null || _uninstall != null;
    public bool IsHosting => _hosting;
    public bool CanStart => !HasActivity && !_preventStart && !_disposed;
    public bool IsStopping => _stopping;
    public bool ComponentInstalled => TerracottaComponents.IsInstalled;
    public bool CanInstallComponents => CanStart && !ComponentInstalled;
    public bool IsInstallingComponents => _installingComponents;
    public bool CanCancelComponentInstallation => IsInstallingComponents && _operation is { IsCancellationRequested: false };
    public bool CanUninstall => !IsBusy && !IsStopping && !_preventStart && !_disposed && Directory.Exists(TerracottaComponents.Root);
    public string ComponentStatus => _componentState.Length > 0 ? _componentState : ComponentInstalled ? "陶瓦联机 " + TerracottaComponents.Version : "未下载";
    public string RoomTitle => _roomTitle;
    public string Notice => _notice;
    public NetworkSnapshot Snapshot => _snapshot;
    public string DirectAddress => _directAddress;

    public void PreventStart(bool value) { _preventStart = value; Publish(); }
    public void NotifyComponentsChanged() => Publish();

    public Task InstallComponentsAsync()
    {
        if (!CanInstallComponents) return Task.CompletedTask;
        _installingComponents = true;
        Begin(null, "", "", false);
        return _work;
    }

    public void CancelComponentInstallation()
    {
        if (CanCancelComponentInstallation) _ = StopAsync();
    }

    public Task UninstallAsync()
    {
        if (!CanUninstall) return Task.CompletedTask;
        var warning = HasActivity ? "当前仍在联机，继续会先退出联机，再删除陶瓦联机组件。" : "删除独立下载的陶瓦联机组件，下次使用时需要重新下载。";
        if (!MessageDialog.Confirm("卸载联机组件？", warning + "\n\n游戏文件与账号不受影响。", "卸载", "取消"))
            return Task.CompletedTask;
        _uninstall = UninstallCoreAsync();
        Publish();
        return _uninstall;
    }

    private async Task UninstallCoreAsync()
    {
        await Task.Yield();
        try
        {
            await StopOperationAsync();
            _componentState = "正在卸载"; Publish();
            await Task.Run(TerracottaComponents.Uninstall);
            _notice = "联机组件已卸载。";
            _snapshot = Idle;
        }
        catch (Exception error) { _notice = "卸载失败：" + Describe(error); }
        finally { _uninstall = null; _componentState = ""; Publish(); }
    }

    public static string ValidateInvitation(string invitation)
    {
        // 允许从邀请文案中粘贴房间码，只把房间码本身发给本地组件。
        var match = Regex.Match(invitation ?? "", @"[Uu]/[a-zA-Z0-9]{4}(?:-[a-zA-Z0-9]{4}){3}(?![a-zA-Z0-9])");
        if (!match.Success) throw new FormatException("请输入有效的陶瓦房间码，例如 U/XXXX-XXXX-XXXX-XXXX。");
        return match.Value.ToUpperInvariant();
    }

    public Task<bool> StartAsync(string playerName, string roomName, string invitation, bool hosting)
    {
        if (!CanStart) return Task.FromResult(false);
        _roomTitle = !hosting || string.IsNullOrWhiteSpace(roomName) ? "陶瓦联机房间" : roomName.Trim();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Begin(started, playerName, invitation, hosting);
        return started.Task;
    }

    private void Begin(TaskCompletionSource<bool>? started, string playerName, string invitation, bool hosting)
    {
        _operation = new();
        _busy = true; _hosting = hosting; _notice = ""; _snapshot = Idle;
        _work = RunAsync(started, playerName, invitation, hosting, _operation.Token);
        Publish();
    }

    private async Task RunAsync(TaskCompletionSource<bool>? started, string playerName, string invitation,
        bool hosting, CancellationToken token)
    {
        // 先登记任务，再显示可能开启嵌套消息循环的下载确认框。
        await Task.Yield();
        try
        {
            token.ThrowIfCancellationRequested();
            if (started != null && !hosting) invitation = ValidateInvitation(invitation);
            if (!await EnsureComponentsAsync(started != null, token))
            {
                _notice = "已取消组件安装。";
                return;
            }
            token.ThrowIfCancellationRequested();
            _componentState = "";
            if (started == null)
            {
                _notice = "陶瓦联机组件已安装。";
                return;
            }

            _hasSession = true;
            _snapshot = new("正在启动陶瓦联机", "", false, false, "", []);
            Publish();
            await StartProcessAsync(token);
            var player = Uri.EscapeDataString(playerName);
            await GetAsync(hosting ? "/state/scanning?player=" + player
                : "/state/guesting?room=" + Uri.EscapeDataString(invitation) + "&player=" + player, token);
            token.ThrowIfCancellationRequested();
            started.TrySetResult(true);
            await PollAsync(hosting ? "" : invitation, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _notice = started == null ? "已取消组件安装。" : "已退出陶瓦联机。";
            _snapshot = Idle;
        }
        catch (Exception error)
        {
            var reason = Describe(error);
            if (started == null) _notice = "组件安装失败：" + reason;
            else
            {
                _notice = started.Task.IsCompleted ? reason : "启动陶瓦联机失败：" + reason;
                _snapshot = new("联机已结束", _notice, false, true, "", []);
            }
        }
        finally
        {
            if (_runtime.Length > 0)
            {
                _stopping = true;
                Publish();
                await ShutdownAsync();
            }
            _operation?.Dispose(); _operation = null;
            _busy = _hasSession = _hosting = _installingComponents = _stopping = false;
            _componentState = _directAddress = _roomTitle = "";
            started?.TrySetResult(false);
            Publish();
        }
    }

    public Task StopAsync() => _uninstall ?? StopOperationAsync();

    private Task StopOperationAsync()
    {
        var current = _work;
        if (_operation != null && !_stopping)
        {
            _stopping = true;
            _operation.Cancel();
            Publish();
        }
        return current;
    }

    private async Task<bool> EnsureComponentsAsync(bool connectAfter, CancellationToken token)
    {
        _componentState = "正在检查陶瓦联机组件"; Publish();
        if (TerracottaComponents.IsInstalled) return true;
        token.ThrowIfCancellationRequested();
        if (!MessageDialog.Confirm("安装陶瓦联机组件？",
                "需要从 Terracotta 官方 GitHub 下载 Windows 联机组件（约 8 MB）。\n\n" +
                (connectAfter ? "下载完成后启动陶瓦联机，可能请求 Windows 管理员授权。" : "本次只准备联机组件。"),
                "下载并安装", "取消", warning: false)) return false;
        _componentState = "正在下载陶瓦联机组件"; Publish();
        var throttle = Stopwatch.StartNew();
        var progress = new Progress<(long Received, long? Total)>(value =>
        {
            if (token.IsCancellationRequested || _operation?.Token != token || _componentState.Length == 0 || throttle.ElapsedMilliseconds < 150) return;
            throttle.Restart();
            _componentState = value.Total is > 0
                ? $"正在下载 {value.Received / 1048576d:0.0} / {value.Total.Value / 1048576d:0.0} MB"
                : $"正在下载 {value.Received / 1048576d:0.0} MB";
            Publish();
        });
        await TerracottaComponents.EnsureAsync(progress, token);
        return true;
    }

    private async Task StartProcessAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // v0.4.2 在 Windows 上的 --hmcl 会先派生 --hmcl2 再退出。
        // 直接托管实际服务进程，将其锁、端口文件和子进程限定在本次会话中。
        _runtime = Path.Combine(AppContext.BaseDirectory, "FMLauncher", "MultiCatch", "Terracotta", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_runtime);
        var portFile = Path.Combine(_runtime, "port.json");
        var info = new ProcessStartInfo(TerracottaComponents.BinaryPath)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = TerracottaComponents.Root
        };
        info.Environment["TMP"] = _runtime;
        info.Environment["TEMP"] = _runtime;
        info.ArgumentList.Add("--hmcl2");
        info.ArgumentList.Add(portFile);
        _job = new NetworkProcessJob();
        _process = Process.Start(info) ?? throw new IOException("无法启动陶瓦联机进程。");
        _job.Add(_process);

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            while (!File.Exists(portFile))
            {
                EnsureProcessRunning();
                await Task.Delay(100, wait.Token);
            }
            EnsureProcessRunning();
            var portData = JsonNode.Parse(await File.ReadAllTextAsync(portFile, wait.Token));
            int port = portData?["port"]?.GetValue<int>() ?? 0;
            if (port is < 1 or > 65535) throw new InvalidDataException("陶瓦联机没有返回有效端口。");
            var url = "http://127.0.0.1:" + port;
            while (true)
            {
                EnsureProcessRunning();
                try
                {
                    string meta = await Http.GetStringAsync(url + "/meta", wait.Token);
                    if (JsonNode.Parse(meta)?["easytier_version"] == null)
                        throw new InvalidDataException("陶瓦联机接口信息异常。");
                    EnsureProcessRunning();
                    _baseUrl = url;
                    return;
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
                { await Task.Delay(200, wait.Token); }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("等待陶瓦联机启动超时，请检查组件是否被拦截后重试。"); }
    }

    private void EnsureProcessRunning()
    {
        if (_process == null || _process.HasExited) throw new IOException("陶瓦联机进程已退出，请重新连接。");
    }

    private async Task<string> GetAsync(string path, CancellationToken token)
    {
        EnsureProcessRunning();
        using var response = await Http.GetAsync(_baseUrl + path, token);
        if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && path.StartsWith("/state/guesting?", StringComparison.Ordinal))
            throw new InvalidDataException("陶瓦拒绝了加入请求，请核对房间码后重试。");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(token);
    }

    private async Task PollAsync(string invitation, CancellationToken token)
    {
        int failures = 0;
        long lastIndex = -1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            EnsureProcessRunning();
            try
            {
                string text = await GetAsync("/state", token);
                token.ThrowIfCancellationRequested();
                var document = JsonNode.Parse(text) as JsonObject ?? throw new JsonException();
                long index = document["index"]?.GetValue<long>() ?? throw new JsonException();
                if (index != lastIndex)
                {
                    ApplySnapshot(document, invitation);
                    lastIndex = index;
                }
                // 未发生变化的有效响应也意味着连接正常。
                failures = 0;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException)
            {
                if (++failures >= 5)
                    throw new IOException("无法持续读取陶瓦联机状态，请重新连接。", error);
            }
            await Task.Delay(500, token);
        }
    }

    private void ApplySnapshot(JsonObject document, string invitation)
    {
        var state = document["state"]?.GetValue<string>();
        string status = state switch
        {
            "host-scanning" => "请进入存档并开放局域网",
            "host-starting" => "正在创建房间",
            "host-ok" => "等待玩家加入",
            "guest-connecting" => "正在加入房间",
            "guest-starting" => "正在准备加入",
            "guest-ok" => "已连接",
            "exception" => throw new IOException(ExceptionMessage(document["type"]?.GetValue<int>() ?? -1)),
            "waiting" => throw new IOException("陶瓦已结束本次联机，请重新连接。"),
            _ => throw new InvalidDataException("无法识别陶瓦联机状态，请检查组件版本。")
        };
        var members = new List<NetworkMember>();
        if (document["profiles"] is JsonArray profiles)
        {
            foreach (var item in profiles)
            {
                string name = item?["name"]?.GetValue<string>() ?? "未命名玩家";
                string kind = item?["kind"]?.GetValue<string>() ?? "";
                string? id = item?["machine_id"]?.GetValue<string>();
                bool isHost = kind == "HOST";
                bool isLocal = _hosting ? isHost : kind == "LOCAL";
                members.Add(new(string.IsNullOrEmpty(id) ? $"{kind}:{name}" : id, name, "", isLocal, isHost, "陶瓦联机", "未测量"));
            }
        }
        // guest-ok 只携带 url 和成员信息，不再返回 room。
        var room = document["room"]?.GetValue<string>() ?? invitation;
        var direct = state == "guest-ok" ? document["url"]?.GetValue<string>() : null;
        if (state == "host-ok" && members.Count > 1) status = "已连接";
        _directAddress = direct ?? "";
        _snapshot = new(status, "", state is "host-ok" or "guest-ok", false, room, members.ToArray());
        _busy = false;
        Publish();
    }

    private static string ExceptionMessage(int type) => type switch
    {
        0 => "无法连接房主，房间可能已关闭。",
        1 => "与房主的连接中断。",
        2 => "加入方陶瓦联机核心崩溃。",
        3 => "房主陶瓦联机核心崩溃。",
        4 => "房主已退出游戏存档，房间关闭。",
        5 => "陶瓦联机协议错误，请重试。",
        _ => "陶瓦联机发生异常。"
    };

    private async Task ShutdownAsync()
    {
        var process = _process;
        try
        {
            if (process != null && !process.HasExited && _baseUrl.Length > 0)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await GetAsync("/state/ide", timeout.Token); }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { }
                try { await GetAsync("/panic?peaceful=true", timeout.Token); }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { }
                await process.WaitForExitAsync(timeout.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { Trace.TraceInformation("陶瓦联机未正常退出，将关闭本次联机进程。"); }
        finally
        {
            // 服务无响应、启动被取消、子进程尚未退出时，关闭作业对象统一回收。
            _job?.Dispose(); _job = null;
            if (process != null)
            {
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception e) when (e is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
                { Trace.TraceWarning("未能确认陶瓦联机进程退出：{0}", e.Message); }
                process.Dispose();
            }
            _process = null; _baseUrl = "";
            var runtime = _runtime;
            _runtime = "";
            if (runtime.Length > 0) await Task.Run(() => CleanRuntime(runtime));
        }
    }

    private static void CleanRuntime(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Trace.TraceWarning("无法清理本次陶瓦运行目录：{0}", error.Message); }
    }

    private static string Describe(Exception error) => error switch
    {
        OperationCanceledException => "陶瓦联机接口响应超时，请重试。",
        HttpRequestException => "无法连接本机陶瓦联机服务，请重试。",
        JsonException => "陶瓦联机返回的信息格式异常，请重新连接。",
        _ => error.Message
    };

    private void Publish()
    {
        void Notify() { Refresh(); CommandManager.InvalidateRequerySuggested(); }
        var dispatcher = Application.Current?.Dispatcher;
        if (_disposed || dispatcher == null || dispatcher.HasShutdownStarted) return;
        if (dispatcher.CheckAccess()) Notify(); else _ = dispatcher.InvokeAsync(Notify);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _operation?.Cancel();
        _job?.Dispose();
        _process?.Dispose();
        if (_runtime.Length > 0) CleanRuntime(_runtime);
    }
}
