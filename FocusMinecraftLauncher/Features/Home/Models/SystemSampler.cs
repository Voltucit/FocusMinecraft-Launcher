using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using FocusMinecraftLauncher.Infrastructure.Runtime;

namespace FocusMinecraftLauncher.Features.Home.Models;

internal interface ISampleFaultTarget
{
    void Fail(Exception error);
}

internal readonly record struct SystemMetric(string Label, double? Value, string Unit, double? Maximum = null);

internal sealed record SystemReading(string Device, params SystemMetric[] Metrics);

/// <summary>所有系统磁贴共用时钟。按类型合并到期的订阅，原生查询串行运行在后台。</summary>
internal static class SystemSampler
{
    private static readonly DispatcherTimer Clock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private static readonly List<Subscription> Listeners = [];
    private static readonly DeviceSampler Devices = new();
    private static bool _busy;
    private static bool _queued;
    private static (ulong Idle, ulong Total) _loadCpu;
    internal static double? CpuLoad { get; private set; }
    internal static double? MemoryLoad { get; private set; }
    internal static bool Busy { get; private set; }
    internal static bool Playing { get; private set; }
    internal static bool LowPower { get; private set; }

    internal static void SetPower(bool lowPower, bool playing)
    {
        LowPower = lowPower;
        Playing = playing;
    }

    // 复用系统时钟，只读取两个轻量计数器，避免仅为监测压力而打开 PDH 查询。
    internal static IDisposable WatchLoad(Action changed)
    {
        _loadCpu = default;
        return Subscribe(2, _ =>
        {
            CpuLoad = DeviceSampler.ReadUsage(ref _loadCpu);
            try
            {
                var (total, available) = RuntimeSupport.Memory();
                MemoryLoad = total > 0 ? 100 * (1 - available / total) : null;
            }
            catch (IOException) { MemoryLoad = null; }
            // 回落后再恢复，避免接近阈值时反复切换。
            Busy = Playing || CpuLoad >= (Busy ? 75 : 85) || MemoryLoad >= (Busy ? 82 : 90);
            changed();
        });
    }

    static SystemSampler() => Clock.Tick += (_, _) => Poll();

    public static IDisposable Subscribe(int seconds, Action<SystemReading?> update, HomeTileKind? source = null, string device = "")
    {
        Clock.Dispatcher.VerifyAccess();
        var sub = new Subscription(seconds, update, source, device);
        Listeners.Add(sub);
        Clock.Start();
        Schedule();
        return sub;
    }

    private static void Schedule()
    {
        if (_queued) return;
        _queued = true;
        Clock.Dispatcher.InvokeAsync(() =>
        {
            _queued = false;
            Poll();
        }, DispatcherPriority.Background);
    }

    private sealed class Subscription(int seconds, Action<SystemReading?> update, HomeTileKind? source, string device) : IDisposable
    {
        // 速率需要相邻两次读数。即使设置了长周期，首次基线之后也只等待一秒。
        private bool _warmup = source is HomeTileKind.Cpu or HomeTileKind.Gpu or HomeTileKind.Network or HomeTileKind.Disk;
        public long Next;
        public readonly HomeTileKind? Source = source;
        public readonly string Device = device;
        public bool Disposed { get; private set; }

        public void Deliver(long second, SystemReading? reading)
        {
            if (Disposed) return;
            // 墙钟和倒计时保持原精度，只降低硬件查询的频率。
            var minimum = Playing ? 5 : LowPower ? 4 : Busy ? 3 : 1;
            Next = second + (_warmup ? 1 : Source.HasValue ? Math.Max(minimum, seconds) : seconds);
            _warmup = false;
            try { update(reading); }
            catch (Exception e)
            {
                Dispose();
                if (update.Target is ISampleFaultTarget target) target.Fail(e);
                else System.Diagnostics.Trace.TraceWarning("系统组件刷新失败 {0}", e.Message);
            }
        }

        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            Listeners.Remove(this);
            if (Listeners.Count == 0) Clock.Stop();
            if (Source.HasValue && !Listeners.Any(s => s.Source == Source)) Schedule();
        }
    }

    private static async void Poll()
    {
        long now = Environment.TickCount64 / 1000;
        foreach (var tick in Listeners.Where(s => s.Source == null && now >= s.Next).ToArray())
            tick.Deliver(now, null);
        if (_busy) return;
        var active = Listeners.Where(s => s.Source.HasValue).ToArray();
        var keep = active.Select(s => s.Source!.Value).ToHashSet();
        var due = active.Where(s => now >= s.Next).ToArray();
        if (due.Length == 0 && keep.SetEquals(Devices.Retained)) return;
        _busy = true;
        try
        {
            var requested = due.GroupBy(s => s.Source!.Value)
                .ToDictionary(g => g.Key, g => g.Select(s => s.Device).Distinct().ToArray());
            var snapshot = await Task.Run(() => Devices.Sample(keep, requested));
            foreach (var sub in due)
            {
                snapshot.TryGetValue((sub.Source!.Value, sub.Device), out var sample);
                sub.Deliver(now, sample);
            }
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("系统采集失败 {0}", e.Message);
            foreach (var sub in due) sub.Deliver(now, null);
        }
        finally
        {
            _busy = false;
            // 采集过程中可能切换了页面，及时关闭最后一个订阅释放的句柄。
            if (!keep.SetEquals(Listeners.Where(s => s.Source.HasValue).Select(s => s.Source!.Value))) Schedule();
        }
    }

    private sealed class DeviceSampler
    {
        public HashSet<HomeTileKind> Retained { get; private set; } = [];
        private const double Gb = 1073741824;
        private const string Frequency = @"\Processor Information(*)\Processor Frequency";
        private const string Temperature = @"\Thermal Zone Information(*)\Temperature";
        private const string Engine = @"\GPU Engine(*)\Utilization Percentage";
        private const string Memory = @"\GPU Adapter Memory(*)\Dedicated Usage";
        private const string Read = @"\LogicalDisk(*)\Disk Read Bytes/sec";
        private const string Write = @"\LogicalDisk(*)\Disk Write Bytes/sec";
        private readonly Dictionary<HomeTileKind, SystemCounters> _queries = [];
        private readonly Dictionary<string, (long Time, long Received, long Sent)> _traffic = [];
        private SystemGpu[] _adapters = [];
        private long _lastEnumeration;
        private (ulong Idle, ulong Total) _cpu;
        private int? _cores;

        public Dictionary<(HomeTileKind, string), SystemReading> Sample(HashSet<HomeTileKind> keep,
            Dictionary<HomeTileKind, string[]> requested)
        {
            foreach (var kind in Retained.Except(keep))
            {
                if (_queries.Remove(kind, out var query)) query.Dispose();
                if (kind == HomeTileKind.Network) _traffic.Clear();
                if (kind == HomeTileKind.Cpu) _cpu = default;
                if (kind == HomeTileKind.Gpu) _adapters = [];
            }
            Retained = keep;
            var result = new Dictionary<(HomeTileKind, string), SystemReading>();
            foreach (var (kind, devices) in requested)
            {
                try
                {
                    switch (kind)
                    {
                        case HomeTileKind.Memory:
                            var (total, available) = RuntimeSupport.Memory();
                            result[(kind, "")] = Capacity("", total, available);
                            break;
                        case HomeTileKind.Cpu:
                            result[(kind, "")] = Processor();
                            break;
                        case HomeTileKind.Gpu:
                            Graphics(devices, result);
                            break;
                        case HomeTileKind.Network:
                            Network(devices, result);
                            break;
                        case HomeTileKind.Disk:
                            Storage(devices, result);
                            break;
                    }
                }
                catch (Exception e) { System.Diagnostics.Trace.TraceWarning("{0} 采集失败 {1}", kind, e.Message); }
            }
            return result;
        }

        private SystemCounters? Query(HomeTileKind kind, params string[] paths)
        {
            if (!_queries.TryGetValue(kind, out var query)) _queries[kind] = query = new(paths);
            return query.Collect() ? query : null;
        }

        private static SystemReading Capacity(string device, double total, double available, params SystemMetric[] extra)
        {
            double used = total - available;
            return new(device, [new("使用率", total > 0 ? 100 * used / total : null, "%", 100),
                new("已用", used, "GB", total), new("剩余", available, "GB", total), new("总量", total, "GB", total), ..extra]);
        }

        internal static double? ReadUsage(ref (ulong Idle, ulong Total) baseline)
        {
            if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)) return null;
            var previous = baseline;
            ulong total = kernel + user;
            baseline = (idle, total);
            return previous.Total != 0 && total > previous.Total && idle >= previous.Idle
                ? Math.Clamp(100 * (1 - (idle - previous.Idle) / (double)(total - previous.Total)), 0, 100)
                : null;
        }

        private SystemReading Processor()
        {
            double? usage = ReadUsage(ref _cpu);
            var counters = Query(HomeTileKind.Cpu, Frequency, Temperature);
            double? mhz = counters?.Read(Frequency).Where(p => !p.Key.Contains('_') && p.Value > 0)
                .Select(p => (double?)p.Value).Average();
            // 普通 ACPI 热区可能属于主板或电池。没有 CPU 标识时宁可显示不可用。
            double? celsius = counters?.Read(Temperature).Where(p =>
                p.Key.Contains("CPU", StringComparison.OrdinalIgnoreCase) && p.Value is > 273 and < 473)
                .Select(p => (double?)(p.Value - 273.15)).Max();
            _cores ??= PhysicalCores();
            var topology = (_cores > 0 ? $"{_cores} 核心  " : "") + $"{GetActiveProcessorCount(0xffff)} 个逻辑处理器";
            return new(topology, new("使用率", usage, "%", 100), new("频率", mhz, "MHz"), new("温度", celsius, "°C"));
        }

        private static int PhysicalCores()
        {
            uint size = 0;
            GetLogicalProcessorInformationEx(0, 0, ref size);
            if (size is 0 or > 4 * 1024 * 1024) return 0;
            nint buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (!GetLogicalProcessorInformationEx(0, buffer, ref size)) return 0;
                int count = 0, offset = 0;
                while (offset + 8 <= size)
                {
                    int length = Marshal.ReadInt32(buffer, offset + 4);
                    if (length < 8 || length > size - offset) return 0;
                    count++;
                    offset += length;
                }
                return count;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private void Graphics(string[] devices, Dictionary<(HomeTileKind, string), SystemReading> result)
        {
            if (_adapters.Length == 0 || Environment.TickCount64 - _lastEnumeration > 60000)
            {
                _adapters = SystemGpu.Enumerate();
                _lastEnumeration = Environment.TickCount64;
            }
            var counters = Query(HomeTileKind.Gpu, Engine, Memory);
            var engines = counters?.Read(Engine);
            var memory = counters?.Read(Memory);
            foreach (var adapter in _adapters)
            {
                var keys = devices.Where(name => name == adapter.Name || name == "" && adapter == _adapters[0]).ToArray();
                if (keys.Length == 0) continue;
                string id = adapter.CounterId;
                // 合计同一引擎各进程的占用，再取最繁忙引擎，避免把独立引擎的百分比相加。
                double? usage = engines?.Where(p => p.Key.Contains(id + "_eng_", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(p => p.Key[p.Key.IndexOf("luid_", StringComparison.OrdinalIgnoreCase)..])
                    .Select(g => (double?)Math.Min(100, g.Sum(p => p.Value))).Max();
                var (mhz, celsius) = adapter.Sensors();
                double? vram = memory != null && memory.TryGetValue(id, out var used) ? used / Gb : null;
                double? total = adapter.DedicatedBytes > 0 ? adapter.DedicatedBytes / Gb : null;
                var reading = new SystemReading(adapter.Name, new("使用率", usage, "%", 100), new("显存", vram, "GB", total),
                    new("总显存", total, "GB", total), new("频率", mhz, "MHz"), new("温度", celsius, "°C"));
                foreach (string key in keys) result[(HomeTileKind.Gpu, key)] = reading;
            }
        }

        private void Network(string[] devices, Dictionary<(HomeTileKind, string), SystemReading> result)
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces();
            var defaultAdapter = adapters.Where(a => a.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                    a.OperationalStatus == OperationalStatus.Up)
                .OrderByDescending(a => a.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                .ThenByDescending(a => a.Speed).FirstOrDefault();
            // 按当前系统网卡去除失效基线，保留本轮未到期、刷新间隔较长的网卡。
            var connected = adapters.Select(a => a.Id).ToHashSet();
            foreach (var adapter in adapters)
            {
                var keys = devices.Where(name => name == adapter.Name || name == "" && adapter == defaultAdapter).ToArray();
                if (keys.Length == 0) continue;
                try
                {
                    var now = Environment.TickCount64;
                    var info = adapter.GetIPStatistics();
                    long down = info.BytesReceived, up = info.BytesSent;
                    double? read = null, write = null;
                    if (_traffic.TryGetValue(adapter.Id, out var previous) && now > previous.Time)
                    {
                        double seconds = (now - previous.Time) / 1000d;
                        if (down >= previous.Received) read = (down - previous.Received) / seconds;
                        if (up >= previous.Sent) write = (up - previous.Sent) / seconds;
                    }
                    _traffic[adapter.Id] = (now, down, up);
                    double? limit = adapter.Speed > 0 ? adapter.Speed / 8d : null;
                    var sample = new SystemReading(adapter.Name, new("下载", read, "B/s", limit), new("上传", write, "B/s", limit),
                        new("累计下载", down / Gb, "GB"), new("累计上传", up / Gb, "GB"));
                    foreach (string key in keys) result[(HomeTileKind.Network, key)] = sample;
                }
                catch (NetworkInformationException) { }
            }
            foreach (var id in _traffic.Keys.Where(id => !connected.Contains(id)).ToArray()) _traffic.Remove(id);
        }

        private void Storage(string[] devices, Dictionary<(HomeTileKind, string), SystemReading> result)
        {
            var counters = Query(HomeTileKind.Disk, Read, Write);
            var reads = counters?.Read(Read);
            var writes = counters?.Read(Write);
            foreach (var drive in DriveInfo.GetDrives())
            {
                string root = drive.Name;
                var keys = devices.Where(name => name == root || name == "" && root == Path.GetPathRoot(Environment.SystemDirectory)).ToArray();
                if (keys.Length == 0) continue;
                try
                {
                    if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
                    string label = root.TrimEnd('\\');
                    var sample = Capacity(label, drive.TotalSize / Gb, drive.TotalFreeSpace / Gb,
                        new("读取", reads != null && reads.TryGetValue(label, out var r) ? r : null, "B/s"),
                        new("写入", writes != null && writes.TryGetValue(label, out var w) ? w : null, "B/s"));
                    foreach (string key in keys) result[(HomeTileKind.Disk, key)] = sample;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }

        [DllImport("kernel32.dll")] private static extern uint GetActiveProcessorCount(ushort group);
        [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
        [DllImport("kernel32.dll")] private static extern bool GetLogicalProcessorInformationEx(int relationship, nint data, ref uint length);
    }
}
