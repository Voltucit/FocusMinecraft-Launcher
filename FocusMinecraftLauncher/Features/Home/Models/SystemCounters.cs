using System.Runtime.InteropServices;

namespace FocusMinecraftLauncher.Features.Home.Models;

/// <summary>每类计数器共用一个 PDH 查询。用英文路径注册，支持非英文版 Windows。</summary>
internal sealed class SystemCounters : IDisposable
{
    private nint _query;
    private readonly Dictionary<string, nint> _counters = [];

    public SystemCounters(params string[] paths)
    {
        if (PdhOpenQueryW(0, 0, out _query) != 0) return;
        foreach (string path in paths)
            if (PdhAddEnglishCounterW(_query, path, 0, out var counter) == 0)
                _counters[path] = counter;
    }

    public bool Collect() => _query != 0 && PdhCollectQueryData(_query) == 0;

    public Dictionary<string, double> Read(string path)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (!_counters.TryGetValue(path, out var counter)) return result;
        // PDH_FMT_DOUBLE | PDH_FMT_NOCAP100，显存、速率等计数器不应被限制在 100 以内。
        const uint format = 0x200 | 0x8000;
        uint bytes = 0;
        if (PdhGetFormattedCounterArrayW(counter, format, ref bytes, out _, 0) != 0x800007D2 ||
            bytes is 0 or > 16 * 1024 * 1024) return result;
        nint buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, format, ref bytes, out var count, buffer) != 0) return result;
            int stride = Marshal.SizeOf<CounterItem>();
            for (int i = 0; i < count && i < bytes / stride; i++)
            {
                var item = Marshal.PtrToStructure<CounterItem>(buffer + i * stride);
                if (item.Value.Status > 1 || !double.IsFinite(item.Value.Number) || item.Value.Number < 0) continue;
                if (Marshal.PtrToStringUni(item.Name) is { Length: > 0 } name)
                    result[name] = item.Value.Number;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return result;
    }

    public void Dispose()
    {
        if (_query != 0) PdhCloseQuery(_query);
        _query = 0;
        _counters.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue { public uint Status; public double Number; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem { public nint Name; public CounterValue Value; }

    [DllImport("pdh.dll", ExactSpelling = true)] private static extern uint PdhOpenQueryW(nint source, nuint data, out nint query);
    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nuint data, out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint count, nint buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint query);
}

/// <summary>按 DXGI 返回的 LUID 关联性能计数器和 WDDM 传感器，避免混用核显和独显的数据。</summary>
internal sealed record SystemGpu(string Name, uint Low, int High, double DedicatedBytes)
{
    public string CounterId => $"luid_0x{High:x8}_0x{Low:x8}_phys_0";

    public static SystemGpu[] Enumerate()
    {
        var devices = new List<SystemGpu>();
        try
        {
            var iid = typeof(IDxgiFactory).GUID;
            if (CreateDXGIFactory1(ref iid, out var factory) < 0) return [];
            try
            {
                for (uint i = 0; i < 64 && factory.EnumAdapters1(i, out var adapter) == 0; i++)
                {
                    try
                    {
                        if (adapter.GetDesc1(out var info) < 0 || (info.Flags & 2) != 0) continue;
                        string model = info.Description.Trim();
                        if (model.Length == 0) continue;
                        string name = model;
                        for (int n = 2; devices.Any(g => g.Name == name); n++) name = $"{model} ({n})";
                        devices.Add(new(name, info.Low, info.High, info.DedicatedVideoMemory.ToUInt64()));
                    }
                    finally { Marshal.ReleaseComObject(adapter); }
                }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
        catch (Exception e) when (e is COMException or DllNotFoundException or EntryPointNotFoundException) { }
        return devices.ToArray();
    }

    public (double? Mhz, double? Celsius) Sensors()
    {
        // D3DKMT_QUERYADAPTERINFO 在 32 位兼容层有不同的指针填充约定。
        if (!Environment.Is64BitProcess) return (null, null);
        var adapter = new OpenAdapter { Low = Low, High = High };
        try
        {
            if (D3DKMTOpenAdapterFromLuid(ref adapter) != 0) return (null, null);
            try
            {
                // 仅请求节点 0 的引擎时钟和物理适配器 0 的温度，不拿显存频率代替引擎频率。
                var node = QuerySensor<NodeData>(adapter.Handle, 61);
                var board = QuerySensor<AdapterData>(adapter.Handle, 62);
                return (node.Frequency > 0 ? node.Frequency / 1_000_000d : null,
                    board.Temperature is > 0 and < 2000 ? board.Temperature / 10d : null);
            }
            finally { D3DKMTCloseAdapter(ref adapter.Handle); }
        }
        catch (EntryPointNotFoundException) { return (null, null); }
    }

    private static T QuerySensor<T>(uint handle, int type) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        var query = new Query { Handle = handle, Type = type, Size = size, Data = Marshal.AllocHGlobal(size) };
        try
        {
            Marshal.StructureToPtr(default(T), query.Data, false);
            return D3DKMTQueryAdapterInfo(ref query) == 0 ? Marshal.PtrToStructure<T>(query.Data) : default;
        }
        finally { Marshal.FreeHGlobal(query.Data); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenAdapter { public uint Low; public int High; public uint Handle; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Query { public uint Handle; public int Type; public nint Data; public int Size; }

    [StructLayout(LayoutKind.Explicit, Size = 56)]
    private struct NodeData { [FieldOffset(8)] public ulong Frequency; }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct AdapterData { [FieldOffset(56)] public uint Temperature; }

    [DllImport("gdi32.dll")] private static extern int D3DKMTOpenAdapterFromLuid(ref OpenAdapter adapter);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint handle);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref Query query);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Vendor, Device, Subsystem, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint Low;
        public int High;
        public uint Flags;
    }

    // 保留 DXGI 1.1 接口槽位。只调用 EnumAdapters1 和 GetDesc1。
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiFactory
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumAdapters();
        void MakeWindowAssociation();
        void GetWindowAssociation();
        void CreateSwapChain();
        void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, out IDxgiAdapter adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiAdapter
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumOutputs();
        void GetDesc();
        void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out AdapterDescription description);
    }

    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid iid, out IDxgiFactory factory);
}
