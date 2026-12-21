using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace FocusMinecraftLauncher.Features.Home.Models;

internal sealed record MediaSamples(double[] Bands, double[] Wave);

/// <summary>只采集系统默认播放端点。混音和频谱运算共用一个工作线程，界面只读取最新一帧。</summary>
internal static class MediaLoopback
{
    private const int Length = 2048;
    private static readonly HashSet<Action<MediaSamples?>> Listeners = [];
    private static readonly DispatcherTimer Timer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(34) };
    private static CancellationTokenSource? _capture;
    private static volatile MediaSamples? _latest;
    private static readonly SemaphoreSlim Device = new(1);

    static MediaLoopback()
    {
        Timer.Tick += (_, _) =>
        {
            var snapshot = _latest;
            foreach (var observer in Listeners.ToArray())
            {
                try { observer(snapshot); }
                catch (Exception error)
                {
                    Unsubscribe(observer);
                    System.Diagnostics.Trace.TraceWarning("音频频谱显示失败：{0}", error.GetType().Name);
                }
            }
        };
    }

    internal static void Subscribe(Action<MediaSamples?> observer)
    {
        if (!Listeners.Add(observer) || Listeners.Count != 1) return;
        var capture = _capture = new CancellationTokenSource();
        Timer.Start();
        _ = Task.Factory.StartNew(() => Read(capture), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal static void Unsubscribe(Action<MediaSamples?> observer)
    {
        if (!Listeners.Remove(observer) || Listeners.Count != 0) return;
        Timer.Stop();
        _capture?.Cancel();
        _capture = null;
        _latest = null;
    }

    private static void Read(CancellationTokenSource source)
    {
        // 同一设备上的 COM 对象只在工作线程创建、使用和释放。
        Device.Wait();
        try
        {
            while (!source.IsCancellationRequested)
            {
                try { Capture(source.Token); }
                catch (Exception)
                {
                    _latest = null;
                    if (source.Token.WaitHandle.WaitOne(5000)) break;
                }
            }
        }
        finally
        {
            _latest = null;
            Device.Release();
            source.Dispose();
        }
    }

    private static void Capture(CancellationToken token)
    {
        IDeviceEnumerator? devices = null;
        IDevice? speakers = null;
        IAudioClient? client = null;
        ICapture? capture = null;
        IntPtr format = IntPtr.Zero;
        bool started = false;
        try
        {
            var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
            devices = (IDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, true)!)!;
            devices.GetDefaultAudioEndpoint(0, 1, out speakers); // eRender, eMultimedia
            var iid = typeof(IAudioClient).GUID;
            speakers.Activate(ref iid, 23, IntPtr.Zero, out client);
            client.GetMixFormat(out format);
            int tag = (ushort)Marshal.ReadInt16(format);
            int channels = Marshal.ReadInt16(format, 2);
            int sampleRate = Marshal.ReadInt32(format, 4);
            int stride = Marshal.ReadInt16(format, 12);
            int bits = Marshal.ReadInt16(format, 14);
            if (tag == 0xFFFE && Marshal.ReadInt16(format, 16) >= 22)
                tag = Marshal.ReadInt32(format, 24); // WAVEFORMATEXTENSIBLE.SubFormat
            if (channels is < 1 or > 32 || stride != channels * (bits / 8) || sampleRate is < 8000 or > 768000 ||
                !(tag == 3 && bits == 32 || tag == 1 && bits is 16 or 24 or 32)) throw new NotSupportedException();

            const int loopback = 0x20000;
            client.Initialize(0, loopback, 2_000_000, 0, format, IntPtr.Zero);
            iid = typeof(ICapture).GUID;
            client.GetService(ref iid, out capture);
            var samples = new double[Length];
            var bins = new Complex[Length];
            var buffer = new byte[Length * stride];
            int cursor = 0;
            client.Start();
            started = true;
            while (!token.WaitHandle.WaitOne(32))
            {
                bool updated = false;
                while (!token.IsCancellationRequested)
                {
                    capture.GetNextPacketSize(out uint available);
                    if (available == 0) break;
                    capture.GetBuffer(out var pointer, out uint frames, out uint flags, IntPtr.Zero, IntPtr.Zero);
                    if (frames == 0) break;
                    try
                    {
                        var take = (int)Math.Min(frames, Length);
                        var silent = (flags & 2) != 0 || pointer == IntPtr.Zero;
                        if (!silent) Marshal.Copy(pointer + checked((int)(frames - take) * stride), buffer, 0, take * stride);
                        for (int f = 0; f < take; f++)
                        {
                            double mono = 0;
                            if (!silent)
                                for (int ch = 0; ch < channels; ch++)
                                {
                                    int p = f * stride + ch * (bits / 8);
                                    mono += bits switch
                                    {
                                        16 => BitConverter.ToInt16(buffer, p) / 32768d,
                                        24 => (buffer[p] << 8 | buffer[p + 1] << 16 | buffer[p + 2] << 24) / 2147483648d,
                                        _ when tag == 3 => BitConverter.ToSingle(buffer, p),
                                        _ => BitConverter.ToInt32(buffer, p) / 2147483648d
                                    };
                                }
                            samples[cursor] = double.IsFinite(mono) ? Math.Clamp(mono / channels, -1, 1) : 0;
                            cursor = (cursor + 1) % Length;
                        }
                        updated = true;
                    }
                    finally { capture.ReleaseBuffer(frames); }
                }
                if (!updated) Array.Clear(samples);
                _latest = updated ? Analyze(samples, bins, cursor, sampleRate) : Silence;
            }
        }
        finally
        {
            if (started) try { client!.Stop(); } catch (COMException) { }
            if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (speakers != null) Marshal.ReleaseComObject(speakers);
            if (devices != null) Marshal.ReleaseComObject(devices);
        }
    }

    private static readonly MediaSamples Silence = new(new double[48], new double[256]);
    private static readonly double[] Window = Enumerable.Range(0, Length)
        .Select(i => .5 - .5 * Math.Cos(2 * Math.PI * i / (Length - 1))).ToArray();

    // 汉宁窗 + 基 2 FFT，按对数频段保留峰值，另取最近的原始波形。
    private static MediaSamples Analyze(double[] samples, Complex[] bins, int cursor, int sampleRate)
    {
        for (int i = 0, target = 0; i < Length; i++)
        {
            bins[target] = samples[(i + cursor) % Length] * Window[i];
            int bit = Length / 2;
            while (bit > 0 && (target & bit) != 0) { target ^= bit; bit >>= 1; }
            target |= bit;
        }
        for (int size = 2; size <= Length; size <<= 1)
        {
            var root = Complex.FromPolarCoordinates(1, -2 * Math.PI / size);
            for (int start = 0; start < Length; start += size)
            {
                var factor = Complex.One;
                for (int i = start; i < start + size / 2; i++)
                {
                    var term = bins[i + size / 2] * factor;
                    bins[i + size / 2] = bins[i] - term;
                    bins[i] += term;
                    factor *= root;
                }
            }
        }
        var bands = new double[48];
        var wave = new double[256];
        int limit = Math.Min(Length / 2, 20000 * Length / sampleRate);
        int first = 1;
        for (int band = 0; band < bands.Length; band++)
        {
            // 低音区每段至少覆盖一个 FFT 频点，避免对数坐标映射产生恒为空的柱。
            int last = (int)Math.Ceiling(Math.Pow(limit + 1, (band + 1d) / bands.Length));
            last = Math.Clamp(last, first + 1, limit + 1 - (bands.Length - 1 - band));
            double peak = 0;
            for (int i = first; i < last; i++) peak = Math.Max(peak, bins[i].Magnitude);
            bands[band] = Math.Sqrt(peak * (4d / Length));
            first = last;
        }
        for (int i = 0; i < wave.Length; i++) wave[i] = samples[(cursor + Length - wave.Length + i) % Length];
        return new(bands, wave);
    }

    // 占位成员按 Windows SDK 中原始接口的 vtable 顺序保留。
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        void EnumAudioEndpoints();
        void GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid iid, int context, IntPtr parameters, out IAudioClient client);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        void Initialize(int shareMode, int flags, long duration, long period, IntPtr format, IntPtr session);
        void GetBufferSize();
        void GetStreamLatency();
        void GetCurrentPadding();
        void IsFormatSupported();
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod();
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle();
        void GetService(ref Guid iid, out ICapture capture);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICapture
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, IntPtr devicePosition, IntPtr timestamp);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }
}
