using System.Diagnostics;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

// 固定频率的界面回调共用一个时钟。慢订阅不会让计时器空转，掉帧后也不补跑历史回调。
internal sealed class TilePulse(int periodMs, Action update)
{
    private static readonly DispatcherTimer Clock = new(DispatcherPriority.Background);
    private static TilePulse[] _active = [];
    private static long _scheduled;
    private long _next;
    private static int _limit = 30;
    private static volatile int _effectiveFps = 30;
    internal static int EffectiveFps => _effectiveFps;
    internal static int FrameInterval => (1000 + _effectiveFps - 1) / _effectiveFps;
    internal static event Action? RateChanged;

    internal static void SetLimit(int fps)
    {
        _limit = Math.Clamp(fps, 15, 60);
        UpdateRate();
    }

    internal static void UpdateRate()
    {
        int fps = SystemSampler.Playing ? 10 : SystemSampler.LowPower ? 12 : SystemSampler.Busy ? 15 : _limit;
        if (fps == _effectiveFps) return;
        _effectiveFps = fps;
        if (RateChanged is not { } listeners) return;
        foreach (Action listener in listeners.GetInvocationList())
        {
            try { listener(); }
            catch (Exception e) { ReportFailure(listener, e); }
        }
    }

    private int Interval => periodMs < 100 ? Math.Max(periodMs, FrameInterval) :
        SystemSampler.Busy || SystemSampler.LowPower || SystemSampler.Playing ? Math.Max(800, periodMs) : periodMs;

    static TilePulse() => Clock.Tick += Tick;

    public void Start()
    {
        if (_next != 0) return;
        _next = Environment.TickCount64 + Interval;
        _active = [.. _active, this];
        Schedule();
    }

    public void Stop()
    {
        if (_next == 0) return;
        _next = 0;
        _active = _active.Where(x => x != this).ToArray();
        Schedule();
    }

    private static void Schedule()
    {
        long due = 0;
        foreach (var item in _active)
            if (due == 0 || item._next < due) due = item._next;
        if (due == _scheduled) return;
        _scheduled = due;
        Clock.Stop();
        if (due == 0) return;
        Clock.Interval = TimeSpan.FromMilliseconds(Math.Max(1, due - Environment.TickCount64));
        Clock.Start();
    }

    private static void Tick(object? sender, EventArgs args)
    {
        Clock.Stop();
        _scheduled = 0;
        long now = Environment.TickCount64;
        foreach (var item in _active)
        {
            if (item._next == 0 || item._next > now) continue;
            try { item.Deliver(now); }
            catch (Exception error) { item.Stop(); item.Report(error); }
        }
        Schedule();
    }

    private void Report(Exception error) => ReportFailure(update, error);

    private static void ReportFailure(Action action, Exception error)
    {
        if (action.Target is TileWidget widget) widget.Fail(error);
        else Trace.TraceWarning("主页组件刷新失败 {0}", error.Message);
    }

    private void Deliver(long now)
    {
        _next = now + Interval;
        update();
    }
}
