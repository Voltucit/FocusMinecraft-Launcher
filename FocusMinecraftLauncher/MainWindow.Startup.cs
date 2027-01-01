using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Downloads.ViewModels;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Features.Home.ViewModels;
using FocusMinecraftLauncher.Navigation;

namespace FocusMinecraftLauncher;

public partial class MainWindow
{
    private readonly TaskCompletionSource _updateCheckSlot = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task UpdateCheckSlot => _updateCheckSlot.Task;
    private long _lastInteraction = Environment.TickCount64 - 1000;

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        _lastInteraction = Environment.TickCount64;
        base.OnPreviewMouseDown(e);
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        _lastInteraction = Environment.TickCount64;
        base.OnPreviewMouseWheel(e);
    }

    private bool Interacting => Environment.TickCount64 - _lastInteraction < 800
        || Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed;

    private bool SkipWarmup => Session.LowPowerMode || Session.IsLaunching || !IsVisible || WindowState == WindowState.Minimized;

    /// <summary>只错开启动时机，不串行等待壁纸、社区和更新请求完成。主动操作走原来的即时入口。</summary>
    private async Task ScheduleStartupAsync(CancellationToken token)
    {
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            token.ThrowIfCancellationRequested();
            _ = Session.StartBackgroundLoadingAsync();

            await Task.Delay(350, token);
            await Dispatcher.Yield(DispatcherPriority.Background);
            token.ThrowIfCancellationRequested();
            Session.ResumeOtherAccounts();
            if (_pages.TryGetValue(MainPage.Home, out var page) && page.DataContext is HomeViewModel home)
                home.StartContentLoading();

            if (SkipWarmup)
            {
                // 已经进入游戏、托盘或低功耗模式时，保留更新检查，省去预热与负载采样。
                await Task.Delay(2500, token);
                return;
            }

            // 只在启动阶段开一个 PDH 查询。注册和采样都放在线程池，计数器缺失时按输入状态调度。
            using var counters = await Task.Run(() => new SystemCounters(ProcessorTime, DiskTime), token);
            await Task.Run(counters.Collect, token);
            await WaitForSlotAsync(counters, 900, 5000, token);
            _updateCheckSlot.TrySetResult();

            if (SkipWarmup) return;
            if (await WaitForSlotAsync(counters, 1000, 6000, token) && !SkipWarmup)
                _ = WarmCommunityAsync(token);

            if (SkipWarmup) return;
            if (await WaitForSlotAsync(counters, 1400, 8000, token) && !SkipWarmup && _runtimeReady.IsCompletedSuccessfully)
                _ = JavaDetection.RefreshCacheAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Trace.TraceWarning("启动预热失败：{0}", error.GetType().Name); }
        finally
        {
            // 负载采样异常不能让其他账号或更新检查一直等待。
            if (!token.IsCancellationRequested)
            {
                Session.ResumeOtherAccounts();
                _updateCheckSlot.TrySetResult();
            }
        }
    }

    private const string ProcessorTime = @"\Processor(*)\% Processor Time";
    private const string DiskTime = @"\PhysicalDisk(*)\% Disk Time";

    private static bool SystemUnderLoad(SystemCounters counters)
    {
        if (!counters.Collect()) return false;
        return counters.Read(ProcessorTime).GetValueOrDefault("_Total") >= 80
            || counters.Read(DiskTime).Values.Any(percent => percent >= 85);
    }

    // 到期后自动更新仍可检查，纯预热则跳过。不常驻轮询，也不改变整个进程的优先级。
    private async Task<bool> WaitForSlotAsync(SystemCounters counters, int delay, int budget, CancellationToken token)
    {
        long deadline = Environment.TickCount64 + budget;
        do
        {
            await Task.Delay(delay, token);
            delay = 750;
            var loaded = await Task.Run(() => SystemUnderLoad(counters), token);
            await Dispatcher.Yield(DispatcherPriority.Background);
            token.ThrowIfCancellationRequested();
            if (!loaded && !Interacting && !Session.IsBusy && !Session.IsLoading && !Session.IsAuthenticating)
                return true;
        } while (Environment.TickCount64 < deadline);
        return false;
    }

    private async Task WarmCommunityAsync(CancellationToken token)
    {
        async Task<bool> AllowNextAsync()
        {
            // 不打断已经发出的共享请求，用户滚动、输入或下载期间暂缓下一批。
            long deadline = Environment.TickCount64 + 5000;
            while (Interacting || Session.IsBusy)
            {
                if (SkipWarmup || Environment.TickCount64 >= deadline) return false;
                await Task.Delay(400, token);
            }
            return !SkipWarmup && !token.IsCancellationRequested;
        }

        try { await CommunityCatalogViewModel.PrefetchAsync(token, AllowNextAsync); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Trace.TraceWarning("社区资源预热失败：{0}", error.GetType().Name); }
    }
}
