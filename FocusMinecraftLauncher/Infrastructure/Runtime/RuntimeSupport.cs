using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using FMCore.Java;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

public static class RuntimeSupport
{
    /// <summary>按 Windows 命令行的引号和反斜杠规则拆分用户参数；不会启动 shell。</summary>
    public static string[] Arguments(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var pointer = CommandLineToArgvW("launcher " + text, out var count);
        if (pointer == IntPtr.Zero) throw new ArgumentException("参数格式无效。");
        try { return Enumerable.Range(1, count - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, i * IntPtr.Size))!).ToArray(); }
        finally { LocalFree(pointer); }
    }
    public static async Task<string> SelectJavaAsync(string preferred, int? required, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(preferred)) return (await JavaReader.GetJavaInfoAsync(preferred, token)).Executable;
        var candidates = await JavaReader.GetJavasAsync([Path.Combine(AppContext.BaseDirectory, "FMLauncher", "Java")], cancellationToken: token);
        // 缺少目标版本时优先落到更高的版本上：精确版本排在前面，其余按版本从高到低尝试。
        var java = candidates.Where(j => !required.HasValue || j.MajorVersion >= required)
            .OrderBy(j => j.MajorVersion == required ? 0 : 1).ThenByDescending(j => j.MajorVersion).FirstOrDefault();
        return java?.Executable ?? throw new InvalidOperationException(required.HasValue ? $"未找到 Java {required} 或更高版本，请在设置中选择可用的 Java。" : "未找到可用的 Java，请先安装 Java 并在设置中选择。");
    }
    /// <summary>自动选择逐个调用核心的公开配置检查，不复制核心的 Java 兼容性规则。</summary>
    public static async Task<(FMCore.Launch.MinecraftLauncher Launcher, string JavaPath, IReadOnlyList<string> UnknownPlaceholders)> SelectCheckedLauncherAsync(
        PreviewInstance instance, FMCore.Accounts.IMinecraftAccount account, InstanceOptions settings, PreviewSettings global,
        CancellationToken token, IReadOnlyList<JavaInfo>? javaCandidates = null,
        Func<JavaInfo, Task>? prepareFiles = null, int? modCount = null)
    {
        var ordered=javaCandidates??await ReadLaunchJavaCandidatesAsync(instance,settings,global,token);
        if (ordered.Count == 0)
            throw new InvalidOperationException(instance.RequiredJava is { } required
                ? $"未检测到满足要求的 Java {required} 或更高版本，请在设置中下载或手动选择 Java。"
                : "未检测到可用的 Java，请在设置中下载或手动选择 Java。");
        string reason="";
        HashSet<string> unknownPlaceholders = new(StringComparer.Ordinal);
        // 外置账号必须带上 authlib-injector；缺少时按设置下载或直接报出路径问题。
        var authlibInjector=account is FMCore.Accounts.YggdrasilAccount?await AuthlibInjectorService.EnsureAsync(global.AuthlibInjectorPath,null,token):null;
        var automatic = settings.GlobalMemory ? global.AutomaticMemory : settings.AutomaticMemory;
        var memory = MemoryMb(automatic, settings.GlobalMemory ? global.MemoryMb : settings.MemoryMb,
            automatic ? modCount ?? ModCount(instance) : 0);
        var configuredArguments=settings.GlobalArguments?global.JvmArguments:settings.JvmArguments;
        foreach(var java in ordered)
        {
            token.ThrowIfCancellationRequested();
            if (prepareFiles != null) await prepareFiles(java);
            var jvmArguments = LaunchJvmArguments(instance, account, configuredArguments, java.MajorVersion, global.GcMode);
            var launcher=new FMCore.Launch.MinecraftLauncher(new()
            {
                Account=account,
                GameCoreConfig=new(){Root=instance.Root,Version=instance.Id,GameDirectory=instance.GameDirectory,GameArguments=Arguments(settings.GlobalArguments?"":settings.GameArguments)},
                JavaConfig=new(){JavaPath=java.Executable,MaxMemoryMb=memory,JvmArguments=jvmArguments,AuthlibInjectorPath=authlibInjector},
                GameWindowConfig=settings.GlobalWindow?null:new(){Width=settings.Width,Height=settings.Height,Fullscreen=settings.Fullscreen},
                PlaceholderOverrides=settings.PlaceholderOverrides,
                UnknownPlaceholderReporter=name => unknownPlaceholders.Add(name)
            });
            var check=await launcher.CheckAsync(cancellationToken:token);
            if(check.ConfigurationVerified)return(launcher,java.Executable,unknownPlaceholders.ToArray());
            reason=string.IsNullOrWhiteSpace(check.Issue?.Message) ? "核心未返回具体原因，请检查 Java、游戏文件及启动设置。" : check.Issue.Message;
        }
        throw new InvalidOperationException("启动配置检查未通过："+reason);
    }
    /// <summary>仅为 1.16.4、1.16.5 的离线身份启用旧 Authlib 的离线回退，保留正版和自定义认证配置。</summary>
    private static string[] LaunchJvmArguments(PreviewInstance instance, FMCore.Accounts.IMinecraftAccount account, string configuredArguments, int javaMajor, string gcMode)
    {
        var arguments = Arguments(configuredArguments).ToList();
        if (!arguments.Any(HasGarbageCollectorOption))
            arguments.AddRange(GarbageCollectorArguments(gcMode, javaMajor));
        if (account is not FMCore.Accounts.OfflineAccount || instance.Version is not ("1.16.4" or "1.16.5")) return [.. arguments];
        if (arguments.Any(argument => argument.StartsWith("-Dminecraft.api.", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("-javaagent:", StringComparison.OrdinalIgnoreCase)
                && argument.Contains("authlib-injector", StringComparison.OrdinalIgnoreCase))) return [.. arguments];

        // 旧 Authlib 将未认证的权限响应误读为禁止多人游戏。不可解析的保留域名让它进入内置离线回退；
        // 三个基础 host 必须同时设置，services host 单独设置会被忽略。只传给本次游戏进程，不写入配置。
        // 参考：https://github.com/FabricMC/fabric-loom/issues/915
        arguments.AddRange([
            "-Dminecraft.api.auth.host=https://offline.invalid",
            "-Dminecraft.api.account.host=https://offline.invalid",
            "-Dminecraft.api.session.host=https://offline.invalid",
            "-Dminecraft.api.services.host=https://offline.invalid"]);
        return [.. arguments];
    }
    private static bool HasGarbageCollectorOption(string argument) =>
        (argument.StartsWith("-XX:+Use", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("-XX:-Use", StringComparison.OrdinalIgnoreCase))
        && argument.Contains("GC", StringComparison.OrdinalIgnoreCase);
    private static readonly string[] G1Arguments =
    [
        "-XX:+UseG1GC",
        "-XX:+ParallelRefProcEnabled",
        "-XX:MaxGCPauseMillis=50",
        "-XX:+UnlockExperimentalVMOptions",
        "-XX:+DisableExplicitGC",
        "-XX:G1NewSizePercent=30",
        "-XX:G1MaxNewSizePercent=40",
        "-XX:G1HeapRegionSize=8M",
        "-XX:G1ReservePercent=20",
        "-XX:G1HeapWastePercent=5",
        "-XX:G1MixedGCCountTarget=4",
        "-XX:InitiatingHeapOccupancyPercent=15",
        "-XX:G1MixedGCLiveThresholdPercent=90",
        "-XX:G1RSetUpdatingPauseTimePercent=5",
        "-XX:SurvivorRatio=32",
        "-XX:MaxTenuringThreshold=1",
        "-XX:+PerfDisableSharedMem"
    ];
    private static string[] GarbageCollectorArguments(string mode, int javaMajor)
    {
        // 自动模式使用游戏声明的 GC；游戏未声明时，由 Java 使用自身默认值。
        if (string.Equals(mode, "Auto", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode, "None", StringComparison.OrdinalIgnoreCase)) return [];
        if (string.Equals(mode, "ZGC", StringComparison.OrdinalIgnoreCase))
        {
            if (javaMajor >= 21) return ["-XX:+UseZGC", "-XX:+ZGenerational"];
            if (javaMajor >= 15) return ["-XX:+UseZGC"];
            if (javaMajor >= 11) return ["-XX:+UnlockExperimentalVMOptions", "-XX:+UseZGC"];
            // Java 8 等不支持 ZGC 的运行时不加未知参数，退回 G1GC。
        }
        return javaMajor >= 8 ? G1Arguments : [];
    }
    /// <summary>补全游戏文件前先检查本机 Java；兼容性最终交给核心配置检查，不复制版本兼容规则。</summary>
    public static async Task<IReadOnlyList<JavaInfo>> ReadLaunchJavaCandidatesAsync(PreviewInstance instance,InstanceOptions settings,PreviewSettings global,CancellationToken token)
    {
        var preferred=settings.GlobalJava?global.JavaPath:settings.JavaPath;
        IReadOnlyList<JavaInfo> candidates;
        if (string.IsNullOrWhiteSpace(preferred))
        {
            // 复用最后一次快速/全盘扫描结果；否则自动选择又会退回核心的有限探测范围。
            JavaInfo[] cached = JavaScanner.Cached.Where(java => File.Exists(java.Executable)).ToArray();
            // 旧缓存缺少目标版本时立即补扫，避免误弹下载或改用更高版本的提示。
            bool needsScan = cached.Length == 0 || !JavaScanner.HasScanned && instance.RequiredJava is { } required
                && !cached.Any(java => java.MajorVersion == required);
            candidates = needsScan ? await JavaScanner.GetJavasAsync(cancellationToken: token) : cached;
        }
        else candidates = [await JavaReader.GetJavaInfoAsync(preferred, token)];
        // 手动指定时尊重用户选择；自动检测缺少目标版本时回退到更高版本，再把兼容性交给核心配置检查。
        var target = instance.RequiredJava;
        var preferredMajor = target ?? (instance.PrefersLegacyJava8 ? 8 : (int?)null);
        var result=candidates.Where(java=>!string.IsNullOrWhiteSpace(preferred)||!target.HasValue||java.MajorVersion>=target.Value)
            .OrderByDescending(java => java.MajorVersion == preferredMajor)
            .ThenByDescending(java=>java.MajorVersion).ToArray();
        // 结果可能为空：由调用方决定是提示下载 Java，还是直接报告缺少运行时。
        return result;
    }

    internal static Architecture GetJavaArchitecture(JavaInfo java) => java.Architecture switch
    {
        "x86" => Architecture.X86,
        "x64" => Architecture.X64,
        "arm64" => Architecture.Arm64,
        _ => RuntimeInformation.OSArchitecture
    };
    public static void OpenFolder(string folder)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("文件夹尚不存在。");
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }
    /// <summary>日志过滤认证参数，不记录访问令牌、登录密码或启动器的完整命令行。</summary>
    public static string SafeText(string text)
    {
        text = Regex.Replace(text, @"(?i)Bearer\s+[^\s""']+", "Bearer [已隐藏]");
        text = Regex.Replace(text, """(?i)(\b(?:access[_-]?token|refresh[_-]?token|id[_-]?token|client[_-]?token|authorization|password|client_secret|api[_-]?key)\b["']?(?:\s*[:=]\s*|\s+))("(?:\\.|[^"\\])*"|'[^']*'|[^\s,"}]+)""", "$1[已隐藏]");
        // URL 保留服务和文件路径；签名、授权码及其他查询参数不进入可复制的诊断报告。
        return Regex.Replace(text, @"https?://[^\s<>""']+", match =>
        {
            if (!Uri.TryCreate(match.Value, UriKind.Absolute, out var uri)) return match.Value;
            var builder = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" };
            return builder.Uri.GetLeftPart(UriPartial.Path) + (uri.Query.Length > 0 ? "?[参数已隐藏]" : "");
        });
    }
    public static string Error(Exception error)
    {
        if (error is OperationCanceledException) return "操作已取消或请求超时，请检查操作状态后重试。";
        var (reason, advice) = LauncherError.Describe(error);
        return SafeText(UseCommonSizeUnits(reason + Environment.NewLine + "建议：" + advice));
    }

    internal static string UseCommonSizeUnits(string text) => text.Contains("iB", StringComparison.Ordinal)
        ? Regex.Replace(text, @"(?<=[0-9] )([KMGT])iB\b", "$1B") : text;

    /// <summary>把字节数写成 1.2 GB / 340 MB 这类短文本，用于进度与列表。</summary>
    public static string FormatSize(double bytes)
    {
        const double kilo = 1024, mega = kilo * 1024, giga = mega * 1024, tera = giga * 1024;
        var (value, unit) = bytes switch
        {
            >= tera => (bytes / tera, "TB"),
            >= giga => (bytes / giga, "GB"),
            >= mega => (bytes / mega, "MB"),
            >= kilo => (bytes / kilo, "KB"),
            _ => (bytes, "B")
        };
        return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + unit;
    }
    // 定期维护和窗口状态变化时才采样，避免在每次图片命中或写入时查询系统。
    internal static (long AvailableBytes, bool Pressure) MemoryPressure()
    {
        var state = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref state))
            return ((long)state.AvailablePhysical, state.Load >= 85 || state.AvailablePhysical <= 1024UL * 1024 * 1024);
        var gc = GC.GetGCMemoryInfo();
        return (long.MaxValue, gc.HighMemoryLoadThresholdBytes > 0 && gc.MemoryLoadBytes >= gc.HighMemoryLoadThresholdBytes);
    }

    public static (double Total, double Available) Memory()
    {
        var state = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref state)) throw new IOException("无法读取系统内存。");
        return (state.TotalPhysical / 1073741824d, state.AvailablePhysical / 1073741824d);
    }
    /// <summary>统计实例中启用的 Mod 数量；目录不可读时按 0 计，不影响启动流程。</summary>
    public static int ModCount(PreviewInstance instance)
    {
        try
        {
            var directory = Path.Combine(instance.GameDirectory, "mods");
            if (!Directory.Exists(directory)) return 0;
            return Directory.EnumerateFiles(directory, "*.jar", SearchOption.TopDirectoryOnly)
                .Count(file => !file.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)
                    && !File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint));
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }
    /// <summary>自动分配：先按 Mod 数量估算需求，再取本机总内存与当前可用内存允许的最大值。</summary>
    public static int AutomaticMemoryMb(double totalGb, double availableGb, int modCount)
    {
        // 原版基线 4 GB，每个启用的 Mod 追加 128 MB，需求上限 32 GB。
        var need = Math.Clamp(4096d + Math.Max(0, modCount) * 128d, 4096d, 32768d);
        var total = totalGb * 1024d;
        var available = availableGb * 1024d;
        // 总内存只预留 10%（不低于 2 GB）；可用内存取 90%，比旧策略更充分。
        var cap = Math.Min(total - Math.Max(2048d, total * .10), available * .90);
        var target = Math.Min(need, cap);
        return (int)Math.Clamp(Math.Floor(target / 256d) * 256d, 512d, 32768d);
    }
    public static int MemoryMb(bool automatic, int configured, int modCount = 0)
    {
        if (!automatic) return configured;
        var reading = Memory();
        return AutomaticMemoryMb(reading.Total, reading.Available, modCount);
    }
    /// <summary>当前进程是否以管理员身份运行：此时 Windows 会拦截来自资源管理器的拖放。</summary>
    public static bool IsElevated { get; } = ReadElevation();
    private static bool ReadElevation()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception) { return false; }
    }
    // 自动回收只在堆较大或物理内存紧张时请求一次，避免每次启动都等待终结器。
    internal static Task ReclaimBeforeLaunchAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const long mb = 1024 * 1024;
        var heap = GC.GetTotalMemory(false);
        if (heap < 64 * mb) return Task.CompletedTask;
        var state = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (heap < 256 * mb && (!GlobalMemoryStatusEx(ref state) || state.Load < 80))
            return Task.CompletedTask;

        return Task.Run(() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false), token);
    }

    public static void ReleaseLauncherMemory() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }

    /// <summary>仅在手动释放时请求 Windows 缩减当前进程的工作集。启动游戏前仍只做托管回收。</summary>
    internal static async Task<(long Before, long After, bool Trimmed)> TrimLauncherMemoryAsync()
    {
        var before = Environment.WorkingSet;
        Presentation.DecodedImages.Trim();
        var trimmed = await Task.Run(() =>
        {
            ReleaseLauncherMemory();
            using var process = Process.GetCurrentProcess();
            return SetProcessWorkingSetSize(process.SafeHandle, nuint.MaxValue, nuint.MaxValue);
        }).ConfigureAwait(false);

        // 等当前界面重新访问常用页面后再采样，避免把刚缩减时的瞬时低点当作结果。
        await Task.Delay(500).ConfigureAwait(false);
        return (before, Environment.WorkingSet, trimmed);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(Microsoft.Win32.SafeHandles.SafeProcessHandle process, nuint minimum, nuint maximum);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus
    { public uint Length, Load; public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, Extended; }
}
