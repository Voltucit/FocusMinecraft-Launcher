using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using FMCore.Versions;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

/// <summary>管理实例的显示信息与设置。版本目录、继承、完整性校验和启动由 FMCore 负责。</summary>
public static partial class InstanceStore
{
    public const string FileName = "fmlauncher.instance.json";
    /// <summary>启动器为加载器自动补装的原版父版本，不作为独立游戏显示。</summary>
    public const string DependencyMarker = ".fmlauncher-dependency";
    private static readonly SemaphoreSlim Writer = new(1, 1);
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
    public static string Key(string root, string id) => Path.GetFullPath(root).TrimEnd('\\', '/') + "|" + id;
    /// <summary>用户可能直接选择 versions 目录或单个版本目录；统一回到包含 versions 的游戏根目录。</summary>
    public static string NormalizeRoot(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try
        {
            if (Directory.Exists(Path.Combine(full, "versions"))) return full;
            if (string.Equals(Path.GetFileName(full), "versions", StringComparison.OrdinalIgnoreCase))
                return Directory.GetParent(full)?.FullName ?? full;
            if (Directory.Exists(full)
                && File.Exists(Path.Combine(full, Path.GetFileName(full) + ".json"))
                && Directory.GetParent(full) is { Name: "versions" } versionParent)
                return versionParent.Parent?.FullName ?? full;
            if (Directory.Exists(full)
                && Directory.EnumerateDirectories(full).Any(directory => File.Exists(Path.Combine(directory, Path.GetFileName(directory) + ".json")))
                && Directory.GetParent(full) is { Name: "versions" } parent)
                return parent.Parent?.FullName ?? full;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return full;
    }
    public static InstanceOptions Read(PreviewInstance instance)
    {
        var path = Path.Combine(instance.Folder, FileName);
        var options=File.Exists(path) ? JsonSerializer.Deserialize<InstanceOptions>(File.ReadAllText(path), Options) ?? new() : new();
        // Windows 路径不区分大小写；反序列化后仍按相同规则识别来源，防止把同一文件当成未知资源。
        var resources=new Dictionary<string,ResourceOrigin>(StringComparer.OrdinalIgnoreCase);
        foreach(var item in options.Resources)resources[item.Key.Replace('\\','/')]=item.Value;
        options.Resources=resources;
        var shared = new Dictionary<string, ResourceOrigin>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in options.SharedResources) shared[item.Key.Replace('\\', '/')] = item.Value;
        if (!instance.UsesGameIsolation)
        {
            var pathShared = ModpackArchive.SafePath(instance.Root, ".fmlauncher/shared-resource-sources.json");
            if (File.Exists(pathShared))
            {
                var saved = JsonSerializer.Deserialize<Dictionary<string, ResourceOrigin>>(File.ReadAllText(pathShared), Options) ?? new();
                foreach (var item in saved) shared[item.Key.Replace('\\', '/')] = item.Value;
            }
        }
        options.SharedResources = shared;
        options.SharedResourceSnapshot = new(shared, StringComparer.OrdinalIgnoreCase);
        return options;
    }
    /// <summary>同目录临时文件替换，不改写 Minecraft 的版本 JSON，不移动用户文件。</summary>
    public static async Task SaveAsync(PreviewInstance instance, InstanceOptions options)
    {
        await Writer.WaitAsync();
        try { await WriteAsync(instance, options); }
        finally { Writer.Release(); }
    }
    /// <summary>在同一个写入锁内读取并修改，避免个性化设置覆盖下载刚保存的资源来源。</summary>
    public static async Task<InstanceOptions> UpdateAsync(PreviewInstance instance, Action<InstanceOptions> update)
    {
        await Writer.WaitAsync();
        try
        {
            var options = Read(instance); update(options);
            await WriteAsync(instance, options); return options;
        }
        finally { Writer.Release(); }
    }
    private static async Task WriteAsync(PreviewInstance instance, InstanceOptions options)
    {
        string path = Path.Combine(instance.Folder, FileName), temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if(!Directory.Exists(instance.Folder))throw new DirectoryNotFoundException("游戏文件夹已不存在。");
            ModpackArchive.EnsureInstanceWritePath(instance);
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(options, Options));
            File.Move(temporary, path, true);
            if (!instance.UsesGameIsolation) await SaveSharedSourcesAsync(instance, options);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    /// <summary>共享目录只有一份来源索引；仅合并本次变更，保留其他实例的记录与仍可用于识别的历史来源。</summary>
    private static async Task SaveSharedSourcesAsync(PreviewInstance instance, InstanceOptions options)
    {
        ModpackArchive.EnsureGameDirectoryWritePath(instance);
        var path = ModpackArchive.SafePath(instance.Root, ".fmlauncher/shared-resource-sources.json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var saved = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, ResourceOrigin>>(await File.ReadAllTextAsync(path), Options) ?? new() : new();
            var sources = new Dictionary<string, ResourceOrigin>(saved, StringComparer.OrdinalIgnoreCase);
            foreach (var item in options.SharedResources)
                if (!options.SharedResourceSnapshot.TryGetValue(item.Key, out var previous) || previous != item.Value || !sources.ContainsKey(item.Key)) sources[item.Key] = item.Value;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(sources, Options));
            File.Move(temporary, path, true);
            options.SharedResourceSnapshot = new(options.SharedResources, StringComparer.OrdinalIgnoreCase);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    // 启动和补全完成后的复查始终使用 FMCore 本次读取的版本，独立于列表缓存。
    public static async Task<PreviewInstance> ReadVersionAsync(MinecraftVersion version, IReadOnlyList<MinecraftVersion> versions, string root, CancellationToken token)
    {
        var (chain, issue) = ResolveChain(version, versions);
        var parts = new List<VersionData>(chain.Count);
        foreach (var part in chain)
            parts.Add(await ReadDataAsync(VersionFile(part.Directory), token));
        return CreateInstance(version, parts, root, issue);
    }

    private static (IReadOnlyList<MinecraftVersion> Chain, string Issue) ResolveChain(
        MinecraftVersion version, IReadOnlyList<MinecraftVersion> versions)
    {
        try { return (new MinecraftVersionReader().GetInheritanceChain(version, versions), ""); }
        catch (KeyNotFoundException error) { return ([version], RuntimeSupport.Error(error) + "。启动时将尝试修复。"); }
    }

    private static string VersionFile(string folder) => Path.Combine(folder, Path.GetFileName(folder) + ".json");

    // 列表只保留识别版本、加载器和 Java 需要的字段，不缓存启动参数或实例配置。
    private sealed record VersionData(string Id, string? Type, string? Parent, string? MainClass,
        string? ClientVersion, int? Java, bool Legacy, bool Modern, string[] Libraries);

    private static async Task<VersionData> ReadDataAsync(string path, CancellationToken token)
    {
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path, token).ConfigureAwait(false)) as JsonObject
            ?? throw new InvalidDataException($"版本 JSON 的最外层必须是对象：{path}");
        string? Field(string key)
        {
            if (json[key] == null && key != "id") return null;
            if (Text(json, key) is { } value && (key == "type" || !string.IsNullOrWhiteSpace(value))) return value;
            throw new InvalidDataException($"版本字段 {key} 无效：{path}");
        }

        var libraries = new List<string>();
        if (json["libraries"] is JsonArray list)
        {
            foreach (var item in list)
            {
                if (item?["name"]?.GetValue<string>() is not { } name) continue;
                if (name.StartsWith("net.neoforged:", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("net.minecraftforge:", StringComparison.OrdinalIgnoreCase)
                    || IsLoaderLibrary("Fabric", name) || IsLoaderLibrary("OptiFine", name))
                    libraries.Add(name);
            }
        }
        return new(Field("id")!, Field("type"), Field("inheritsFrom"), Field("mainClass"), Text(json, "clientVersion"),
            json["javaVersion"]?["majorVersion"]?.GetValue<int>(), Text(json, "minecraftArguments") is { Length: > 0 },
            json.ContainsKey("arguments"), libraries.ToArray());
    }

    private static PreviewInstance CreateInstance(MinecraftVersion version, IReadOnlyList<VersionData> chain, string root, string issue)
    {
        var libraries = chain.SelectMany(part => part.Libraries).ToArray();
        var java = chain.Select(part => part.Java).FirstOrDefault(value => value != null);
        var hasLegacyArguments = chain.Any(part => part.Legacy);
        var hasModernArguments = chain.Any(part => part.Modern);
        var mainClass = chain.LastOrDefault(part => part.MainClass != null)?.MainClass;
        var clientVersion = chain.LastOrDefault(part => part.ClientVersion != null)?.ClientVersion;
        var loader = DetectLoader(libraries, mainClass);
        var coordinates = libraries.FirstOrDefault(s => IsLoaderLibrary(loader, s));
        var gameVersion=ResolveGameVersion(chain[^1].Id, clientVersion, libraries);
        var loaderVersion=coordinates?.Split(':').ElementAtOrDefault(2)??"";
        if(loader is "Forge" or "NeoForge"&&loaderVersion.StartsWith(gameVersion+"-"))loaderVersion=loaderVersion[(gameVersion.Length+1)..];
        // 1.7.10/1.8.9 的 Forge 坐标形如“1.7.10-10.13.4.1614-1.7.10”，尾部还会再带一次游戏版本。
        if(loader=="Forge"&&loaderVersion.EndsWith("-"+gameVersion,StringComparison.Ordinal))loaderVersion=loaderVersion[..^(gameVersion.Length+1)];
        var instance = new PreviewInstance(version.Id, version.Id, gameVersion, loader, version.VersionType ?? "release")
        { Root = Path.GetFullPath(root), DirectoryPath = version.Directory, RequiredJava = java, LoaderVersion = loaderVersion, MetadataIssue = issue };
        instance.PrefersLegacyJava8 = java is null && hasLegacyArguments && !hasModernArguments
            && Version.TryParse(gameVersion, out var release) && release.Major == 1 && release.Minor <= 12;
        var settings = Read(instance);
        if (!string.IsNullOrWhiteSpace(settings.PendingLoader))
        {
            instance.Loader = settings.PendingLoader;
            instance.LoaderVersion = settings.PendingLoaderVersion;
        }
        if (!string.IsNullOrWhiteSpace(settings.GameVersion)) instance.Version = settings.GameVersion;
        if (loader is "Forge" or "NeoForge" && instance.LoaderVersion.StartsWith(instance.Version + "-")) instance.LoaderVersion = instance.LoaderVersion[(instance.Version.Length + 1)..];
        instance.Name = settings.Name.Length > 0 ? settings.Name : version.Id;
        instance.Description = settings.Description; instance.Category = settings.Category; instance.IsFavorite = settings.Favorite;
        instance.Options = settings;
        instance.RefreshOptiFineState();
        RefreshIcons(instance, settings);
        return instance;
    }
    /// <summary>只读取字符串字段，缺失或类型不符时返回 null。</summary>
    private static string? Text(JsonNode? json, string name) =>
        json?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    /// <summary>加载器识别同时看库标识和主类：整合包可能只保留加载器的运行时库，没有带版本号的加载器条目。</summary>
    private static string DetectLoader(IReadOnlyList<string> libraries, string? mainClass)
    {
        if (libraries.Any(name => name.StartsWith("net.neoforged:", StringComparison.OrdinalIgnoreCase))
            || mainClass?.Contains("neoforged", StringComparison.OrdinalIgnoreCase) == true) return "NeoForge";
        if (libraries.Any(name => name.StartsWith("net.minecraftforge:", StringComparison.OrdinalIgnoreCase))
            || mainClass is "cpw.mods.bootstraplauncher.BootstrapLauncher" or "cpw.mods.modlauncher.Launcher") return "Forge";
        if (libraries.Any(name => name.StartsWith("net.fabricmc:fabric-loader:", StringComparison.OrdinalIgnoreCase))) return "Fabric";
        if (libraries.Any(name => name.StartsWith("optifine:OptiFine:", StringComparison.OrdinalIgnoreCase))) return "OptiFine";
        return "原版";
    }
    private static bool IsLoaderLibrary(string loader, string name) => loader switch
    {
        "NeoForge" => name.StartsWith("net.neoforged:neoforge:", StringComparison.OrdinalIgnoreCase) || name.StartsWith("net.neoforged:forge:", StringComparison.OrdinalIgnoreCase),
        "Forge" => name.StartsWith("net.minecraftforge:forge:", StringComparison.OrdinalIgnoreCase) || name.StartsWith("net.minecraftforge:fmlloader:", StringComparison.OrdinalIgnoreCase),
        "Fabric" => name.StartsWith("net.fabricmc:fabric-loader:", StringComparison.OrdinalIgnoreCase),
        "OptiFine" => name.StartsWith("optifine:OptiFine:", StringComparison.OrdinalIgnoreCase),
        _ => false
    };
    /// <summary>确认字符串本身就是一个 Minecraft 版本号。</summary>
    internal static bool IsMinecraftVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Length == 6 && char.IsAsciiDigit(text[0]) && char.IsAsciiDigit(text[1]) && text[2] == 'w'
            && char.IsAsciiDigit(text[3]) && char.IsAsciiDigit(text[4]) && char.IsAsciiLetterLower(text[5])) return true;
        var parts = text.Split('.');
        return parts.Length is 2 or 3 && parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit));
    }
    /// <summary>取名称开头的版本号，兼容“1.16.5mod测试”这类整合包命名。</summary>
    private static string? LeadingVersion(string text)
    {
        var end = 0;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == '.')) end++;
        var candidate = text[..end].TrimEnd('.');
        return IsMinecraftVersion(candidate) ? candidate : null;
    }
    /// <summary>整合包没有 inheritsFrom 时，按版本号、客户端版本声明、加载器运行时库的顺序推断游戏版本。</summary>
    private static string ResolveGameVersion(string id, string? clientVersion, IReadOnlyList<string> libraries)
    {
        if (IsMinecraftVersion(id)) return id;
        if (LeadingVersion(id) is { } leading) return leading;
        if (IsMinecraftVersion(clientVersion)) return clientVersion!;
        if (libraries.FirstOrDefault(name => name.StartsWith("net.minecraftforge:fmlloader:", StringComparison.OrdinalIgnoreCase))?.Split(':') is { Length: > 2 } forge
            && forge[2].Split('-') is { Length: > 1 } parts && IsMinecraftVersion(parts[0])) return parts[0];
        // NeoForge 的版本号是“主版本.次版本.构建”，前两段对应 Minecraft 的 1.x.y。
        if (libraries.FirstOrDefault(name => name.StartsWith("net.neoforged:neoforge:", StringComparison.OrdinalIgnoreCase))?.Split(':') is { Length: > 2 } neo
            && neo[2].Split('.') is { Length: > 2 } segments
            && int.TryParse(segments[0], out var major) && int.TryParse(segments[1], out var minor)) return $"1.{major}.{minor}";
        return id;
    }
    /// <summary>自定义、整合包原图与默认图分别管理；兼容旧配置中的在线整合包图标文件。</summary>
    public static void RefreshIcons(PreviewInstance instance,InstanceOptions options)
    {
        instance.IconImage=null;instance.FallbackIconImage=null;
        foreach(var path in new[]{options.PackIconPath,Path.Combine(instance.Folder,"icon.png"),Path.Combine(instance.Folder,"fmlauncher.pack-icon.png")}.Where(path=>path.Length>0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if(!File.Exists(path))continue;
            try {instance.LoadIcon(path);instance.FallbackIconImage=instance.IconImage;instance.IconImage=null;break;}
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
            {System.Diagnostics.Trace.TraceWarning("整合包图标读取失败：{0}",error.GetType().Name);}
        }
        if(options.IconPath.Length>0&&File.Exists(options.IconPath))
        {
            try {instance.LoadIcon(options.IconPath);}
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
            {System.Diagnostics.Trace.TraceWarning("自定义图标读取失败：{0}",error.GetType().Name);}
        }
    }
}

public sealed class InstanceOptions
{
    /// <summary>安装或转换时记录真实游戏版本，避免独立配置的自定义 ID 被误当成 Minecraft 版本。</summary>
    public string GameVersion { get; set; } = "";
    /// <summary>尚未安装的加载器；导入时缺少 Java 会先写入，启动阶段再用可用 Java 安装。</summary>
    public string PendingLoader { get; set; } = "";
    public string PendingLoaderVersion { get; set; } = "";
    public string PendingOptiFine { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public bool Favorite { get; set; }
    public string IconPath { get; set; } = "";
    public string PackIconPath { get; set; } = "";
    public string Source { get; set; } = "";
    public string SourceProjectId { get; set; } = "";
    public string SourceVersionId { get; set; } = "";
    public OptiFineModComponent? OptiFineMod {get;set;}
    public bool GlobalJava { get; set; } = true;
    public bool GlobalMemory { get; set; } = true;
    public bool GlobalWindow { get; set; } = true;
    public bool GlobalArguments { get; set; } = true;
    public string JavaPath { get; set; } = "";
    public int MemoryMb { get; set; } = 4096;
    public bool AutomaticMemory { get; set; } = true;
    public bool OptimizeMemory { get; set; }
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    public bool Fullscreen { get; set; }
    /// <summary>启动前自动生成快照；默认开启，容量由保留份数控制。</summary>
    public bool AutoBackup { get; set; }
    public int BackupRetention { get; set; } = 5;
    public string JvmArguments { get; set; } = "";
    public string GameArguments { get; set; } = "";
    /// <summary>版本 JSON 中非标准启动参数占位符的名称和值；标准占位符仍由核心管理。</summary>
    public Dictionary<string, string> PlaceholderOverrides { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ResourceOrigin> Resources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ResourceOrigin> SharedResources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, ResourceOrigin> SharedResourceSnapshot { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>分开保留独立目录和共享目录的来源记录，切换隔离方式不会覆盖另一目录的记录。</summary>
    public Dictionary<string, ResourceOrigin> ResourcesFor(PreviewInstance instance) => instance.UsesGameIsolation ? Resources : SharedResources;

    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
}
public sealed record ResourceOrigin(string ProjectId, string VersionId, string Url, string Sha1, string Sha512, long Size, string Name);
