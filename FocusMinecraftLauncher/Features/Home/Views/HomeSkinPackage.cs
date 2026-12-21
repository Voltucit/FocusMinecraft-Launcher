using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Presentation;

namespace FocusMinecraftLauncher.Features.Home.Views;

/// <summary>分享包只传输公开布局及用户勾选的本地资源。读写都在后台执行。</summary>
internal static class HomeSkinPackage
{
    internal sealed record ExportOptions(SkinDetails? Skin, BitmapSource? Wallpaper, bool Images, bool Fonts,
        bool Animations, bool Sounds);

    private sealed record Transfer(bool Fonts = true, bool Animations = true,
        Func<string, string?>? Image = null, Func<string, string?>? Sound = null);

    private const int AssetLimit = 16 * 1024 * 1024;
    private const int TotalLimit = 64 * 1024 * 1024;
    private const int CountLimit = 256;
    private const string Manifest = "layout.json";

    private static readonly Regex Sensitive = new(
        @"[a-z]:[\\/]|\\\\|(?:^|\s)\.\.?[\\/]|\b(?:\d{1,3}\.){3}\d{1,3}\b|(?:^|\s)/(?:home|users|mnt|var|etc|private|tmp|volumes)/|[a-z]+://|file:|bearer\s|(?:access|refresh|auth|client|id)[_ -]?token|\btoken\s*[:=]|api[_ -]?key|client[_ -]?secret|authorization|cookie|password|令牌|密钥|密码|[a-z0-9_+=-]{32,}|[\w.-]+@[\w.-]+\.\w+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static bool PortableField(TileField field, string value, Transfer transfer)
    {
        if (field.Private || field.Group == "交互" || field.Key is "value" or "mediaAuto" or "port" ||
            field.Kind is FieldKind.File or FieldKind.Folder or FieldKind.Instance or FieldKind.Images or
                FieldKind.Adapter or FieldKind.Drive or FieldKind.Gpu) return false;
        if (!transfer.Animations && (field.Group == "动画" || field.Key is
            "launchMotion" or "launchEffect" or "parallax" or "parallaxDepth" or "spotlight" or "spotlightStrength"))
            return false;
        if (field.Kind == FieldKind.Font && (!transfer.Fonts || value.Length > 160 ||
            value.IndexOfAny(['/', '\\', ':', '#', '@']) >= 0)) return false;
        return !Sensitive.IsMatch(value);
    }

    // 文件只从已注册的图片字段和启用的音效读取。交互操作、实例、网络地址等始终不传输。
    private static HomeTile Portable(HomeTile tile, Transfer transfer)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        if (tile.Get("grid") is "2" or "4") options["grid"] = tile.Get("grid");
        if (tile.Flag("precise")) options["precise"] = "true";
        string value = tile.Kind == HomeTileKind.Text && !Sensitive.IsMatch(tile.Value) ? tile.Value : "";
        foreach (var field in TileRegistry.Fields(tile))
        {
            if (tile.Options.TryGetValue(field.Key, out var option) && PortableField(field, option, transfer))
                options[field.Key] = option;
            if (transfer.Image is not { } image || field.Kind is not (FieldKind.File or FieldKind.Images) ||
                !(field.When?.Invoke(tile) ?? true)) continue;
            string source = tile.Get(field.Key).Trim();
            if (source.Length == 0) continue;
            if (field.Key == "slides" && tile.Kind == HomeTileKind.Carousel)
            {
                var slides = MediaPresentation.Items(source).Select(image).OfType<string>();
                options[field.Key] = string.Join('\n', slides);
            }
            else if (field.Key == "value" && tile.Kind is HomeTileKind.Picture or HomeTileKind.Gif or HomeTileKind.Pet)
                value = image(source) ?? "";
            else if (field.Key is "bgPath" or "iconPath" or "skin" or "gameIcon" or "gameCover" or "songCover")
            {
                if (image(source) is { } asset) options[field.Key] = asset;
            }
        }
        if (transfer.Sound != null && tile.Flag("mouse", true) && tile.Flag("useSound") &&
            tile.Get("soundPath").Trim() is { Length: > 0 } path &&
            transfer.Sound(path) is { } sound)
        {
            options["useSound"] = "true";
            options["soundPath"] = sound;
        }
        return tile with
        {
            Id = Guid.NewGuid(),
            UnknownType = tile.UnknownType is { Length: <= 64 } name && !Sensitive.IsMatch(name) ? name : null,
            Value = value, Options = options,
            Children = tile.Children.Select(child => Portable(child, transfer)).ToArray()
        };
    }

    private static HomeLayoutPlan Portable(HomeLayoutPlan plan, Transfer transfer, SkinDetails? skin = null)
    {
        HomeLayoutPlan Variant(HomeLayoutPlan layout) =>
            new(layout.Tiles.Select(t => Portable(t, transfer)).ToArray(), layout.Density);
        return Variant(plan) with
        {
            Small = plan.Small is { } small ? Variant(small) : null,
            Large = plan.Large is { } large ? Variant(large) : null,
            Skin = skin
        };
    }

    // 工坊壁纸只传递可搜索的名称和可选的公开编号，不接收任何本机项目路径。
    internal static string? WallpaperTitle(string? title)
    {
        title = title?.Trim();
        if (title is not { Length: > 0 and <= 256 } || title.Any(char.IsControl) ||
            title.StartsWith('/') || title.Contains('\\') || Sensitive.IsMatch(title)) return null;
        return title;
    }

    private static SkinDetails Sanitize(SkinDetails skin, string? wallpaper)
    {
        static string Field(string? text, int limit)
        {
            string value = text?.Trim() ?? "";
            if (value.Length > limit || Sensitive.IsMatch(value))
                throw new LayoutFileException("请检查皮肤信息的长度，并移除路径、网址或敏感信息。");
            return value;
        }
        string? accent = UiTheme.GlassColorPresets.Concat(UiTheme.FlatColorPresets).Concat(UiTheme.SoftColorPresets)
            .FirstOrDefault(preset => preset.Id == skin.Accent)?.Id;
        var title = wallpaper == null ? WallpaperTitle(skin.WallpaperEngineTitle) : null;
        var workshopId = title != null && WallpaperEngineService.IsWorkshopId(skin.WallpaperWorkshopId)
            ? skin.WallpaperWorkshopId : null;
        return new(Field(skin.Name, 60), Field(skin.Author, 60), Field(skin.Version, 32),
            Field(skin.Description, 512), wallpaper, accent, title, workshopId);
    }

    internal static string Export(HomeLayoutPlan plan, string name, ExportOptions options)
    {
        bool jsonOnly = options.Skin == null;
        string path = HomeLayoutFiles.PathFor(name, jsonOnly ? ".json" : ".fmlskin");
        if (File.Exists(path)) throw new LayoutFileException("这个名字的文件已存在，请换一个名称。");
        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int remaining = TotalLimit;
        string Store(string asset, byte[] data)
        {
            if (assets.TryAdd(asset, data))
            {
                remaining -= data.Length;
                if (remaining < 0 || assets.Count > CountLimit)
                    throw new LayoutFileException("最多打包 256 个资源，总大小不能超过 64 MB。");
            }
            return asset;
        }

        string? Collect(string source, bool sound)
        {
            if (!TileResources.Local(source)) return null;
            var ext = Path.GetExtension(source).ToLowerInvariant();
            if (sound ? ext != ".wav" : ext is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif"))
                throw new LayoutFileException(sound ? "音效仅支持 PCM WAV 文件。" : "仅支持 PNG、JPEG、BMP 和 GIF 图片。");
            if (files.TryGetValue(source, out var cached)) return cached;
            if (!File.Exists(source)) throw new LayoutFileException("有资源文件已移动或被删除，请重新选择。");
            using var input = File.OpenRead(source);
            if (input.Length > AssetLimit) throw new LayoutFileException("单个资源不能超过 16 MB。");
            try
            {
                var data = HomeLayoutFiles.ReadBytes(input, input.Length, AssetLimit);
                string asset = sound ? WaveName(data) : ImageName(data);
                return files[source] = Store(asset, data);
            }
            catch (Exception ex) when (ex is InvalidDataException or FileFormatException or NotSupportedException or ArgumentException)
            {
                throw new LayoutFileException(sound ? "无法读取音效，请使用完整的 PCM WAV 文件。"
                    : $"无法读取图片“{Path.GetFileName(source)}”，请检查文件是否完整或更换图片。");
            }
        }

        SkinDetails? skin = null;
        if (options.Skin is { } details)
        {
            skin = Sanitize(details, null);
            if (options.Wallpaper is { } background)
            {
                // 使用当前显示的静态图重新编码，避免带出原文件路径、工程或照片元数据。
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(background, null, null, null));
                using var buffer = new MemoryStream();
                encoder.Save(buffer);
                if (buffer.Length > AssetLimit) throw new LayoutFileException("静态壁纸超过 16 MB，请更换壁纸或取消勾选。");
                var data = buffer.ToArray();
                skin = skin with { Wallpaper = Store(ImageName(data), data), WallpaperEngineTitle = null, WallpaperWorkshopId = null };
            }
        }
        var transfer = jsonOnly ? new Transfer() : new Transfer(options.Fonts, options.Animations,
            options.Images ? source => Collect(source, false) : null,
            options.Sounds ? source => Collect(source, true) : null);
        var manifest = Portable(plan, transfer, skin).Serialize();
        HomeLayoutFiles.Write(path, false, output =>
        {
            if (jsonOnly) output.Write(manifest);
            else
            {
                // ZIP 在回调返回前写完目录，文件流由 HomeLayoutFiles.Write 刷盘并关闭。
                using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                Add(zip, Manifest, manifest);
                foreach (var (key, data) in assets) Add(zip, key, data);
            }
        });
        return Path.GetFileName(path);
    }

    private static void Add(ZipArchive zip, string name, byte[] data)
    {
        using var output = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
        output.Write(data);
    }

    // 拖放和文件选择器从 UI 线程进入，相同的包校验和资源写入都在后台完成。
    internal static bool IsImporting { get; private set; }

    internal static async Task<HomeLayoutPlan> ImportAsync(string path)
    {
        if (IsImporting) throw new LayoutFileException("正在导入其他布局，请稍后再试。");
        IsImporting = true;
        try
        {
            var plan = await Task.Run(() => Read(path, preview: false));
            // 旧版皮肤包没有元数据，应用时仍应保留上一套主页。
            return plan.Skin == null && path.EndsWith(".fmlskin", StringComparison.OrdinalIgnoreCase)
                ? plan with { Skin = new(Path.GetFileNameWithoutExtension(path), "", "", "", null, null) }
                : plan;
        }
        finally { IsImporting = false; }
    }

    internal static string ImportError(Exception error)
    {
        System.Diagnostics.Trace.TraceWarning("导入主页布局失败：{0}", error);
        return error switch
        {
            LayoutFileException issue => issue.Message,
            FileNotFoundException or DirectoryNotFoundException => "文件或文件夹不存在，请检查位置后重试。",
            UnauthorizedAccessException => @"请检查布局文件和 FMLauncher\skin 的访问权限。",
            InvalidDataException or FileFormatException or System.Text.Json.JsonException => "布局或资源无效，请检查皮肤包内容和文件大小。",
            NotSupportedException => "布局版本或资源格式不受支持，请检查文件或更新启动器。",
            IOException => "无法读写皮肤包，请检查文件是否被占用及磁盘可用空间。",
            _ => Infrastructure.Runtime.RuntimeSupport.Error(error)
        };
    }

    /// <summary>仅解析清单和包内引用，不解码、解压或复制资源。应用时仍须执行完整导入。</summary>
    internal static HomeLayoutPlan Peek(string path) => Read(path, preview: true);

    private static HomeLayoutPlan Read(string path, bool preview)
    {
        using var file = File.OpenRead(path);
        string extension = Path.GetExtension(path);
        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            return Portable(HomeLayoutPlan.Read(HomeLayoutFiles.ReadBytes(file, file.Length, HomeLayoutPlan.JsonLimit)), new Transfer());

        if (!extension.Equals(".fmlskin", StringComparison.OrdinalIgnoreCase) ||
            file.Length > TotalLimit + HomeLayoutPlan.JsonLimit + 1024 * 1024)
            throw new InvalidDataException();

        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is < 1 or > CountLimit + 1) throw new InvalidDataException();
        var manifest = zip.GetEntry(Manifest) ?? throw new InvalidDataException();
        HomeLayoutPlan plan;
        using (var json = manifest.Open())
            plan = HomeLayoutPlan.Read(HomeLayoutFiles.ReadBytes(json, manifest.Length, HomeLayoutPlan.JsonLimit));

        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        int remaining = TotalLimit;
        foreach (var entry in zip.Entries)
        {
            if (entry == manifest) continue;
            var key = entry.FullName;
            if (!key.StartsWith("assets/", StringComparison.Ordinal) || entry.Length is <= 0 or > AssetLimit ||
                entry.Length > remaining) throw new InvalidDataException();
            remaining -= (int)entry.Length;
            var ext = Path.GetExtension(key);
            if (ext is not (".jpg" or ".png" or ".bmp" or ".gif" or ".wav") || key.Length != 7 + 64 + ext.Length ||
                key.AsSpan(7, 64).ContainsAnyExcept("0123456789abcdef".AsSpan())) throw new InvalidDataException();
            byte[] bytes = [];
            if (!preview)
            {
                using var stream = entry.Open();
                bytes = HomeLayoutFiles.ReadBytes(stream, entry.Length, AssetLimit);
                if ((ext == ".wav" ? WaveName(bytes) : ImageName(bytes)) != key) throw new InvalidDataException();
            }
            if (!assets.TryAdd(key, bytes)) throw new InvalidDataException();
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        var folder = Path.Combine(HomeLayoutFiles.Skin, "assets");
        string Resolve(string key, bool sound)
        {
            if (!assets.ContainsKey(key) || key.EndsWith(".wav", StringComparison.Ordinal) != sound)
                throw new LayoutFileException("皮肤包引用的资源缺失或类型不匹配。");
            used.Add(key);
            return preview ? key : Path.Combine(folder, Path.GetFileName(key));
        }

        SkinDetails? skin = null;
        if (plan.Skin is { } details)
        {
            string? wallpaper = null;
            if (details.Wallpaper is { Length: > 0 } key)
            {
                if (key.EndsWith(".gif", StringComparison.Ordinal)) throw new LayoutFileException("壁纸仅支持静态图片。");
                wallpaper = Resolve(key, false);
            }
            skin = Sanitize(details, wallpaper);
        }
        var transfer = new Transfer(Image: key => Resolve(key, false), Sound: key => Resolve(key, true));
        var result = Portable(plan, transfer, skin);
        if (used.Count != assets.Count) throw new InvalidDataException();
        if (preview) return result;

        // 校验完成后才写文件。文件名完全由内容生成，不解压用户提供的相对路径。
        if (assets.Count > 0)
        {
            var directory = Directory.CreateDirectory(folder);
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            foreach (var (key, data) in assets)
            {
                string target = Path.Combine(folder, Path.GetFileName(key));
                if (File.Exists(target))
                {
                    if (File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
                    using var existing = File.OpenRead(target);
                    if (existing.Length == data.Length && SHA256.HashData(existing).AsSpan().SequenceEqual(SHA256.HashData(data)))
                        continue;
                }
                HomeLayoutFiles.Write(target, true, output => output.Write(data));
            }
        }
        KeepPackage(file, path);
        return result;
    }

    private static void KeepPackage(FileStream file, string source)
    {
        if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(source)), HomeLayoutFiles.Skin, StringComparison.OrdinalIgnoreCase))
            return;
        string name = Path.GetFileNameWithoutExtension(source);
        if (!HomeLayoutFiles.IsValidName(name)) name = "导入的布局";
        string destination = HomeLayoutFiles.PathFor(name, ".fmlskin");
        if (File.Exists(destination))
        {
            file.Position = 0;
            string digest = Convert.ToHexStringLower(SHA256.HashData(file));
            using var existing = File.OpenRead(destination);
            if (file.Length == existing.Length && digest == Convert.ToHexStringLower(SHA256.HashData(existing))) return;
            name = name[..Math.Min(name.Length, 45)] + "-" + digest[..12];
            destination = HomeLayoutFiles.PathFor(name, ".fmlskin");
            if (File.Exists(destination))
            {
                using var duplicate = File.OpenRead(destination);
                if (file.Length == duplicate.Length && digest == Convert.ToHexStringLower(SHA256.HashData(duplicate))) return;
                throw new LayoutFileException("已有同名皮肤包，请重命名后再试。");
            }
        }
        file.Position = 0;
        HomeLayoutFiles.Write(destination, false, output => file.CopyTo(output));
    }

    private static string WaveName(byte[] data)
    {
        if (!IsPcmWave(data)) throw new LayoutFileException("音效仅支持有效的 PCM WAV 文件。");
        return $"assets/{Convert.ToHexStringLower(SHA256.HashData(data))}.wav";
    }

    // 校验 RIFF 分块边界、PCM 格式与采样块对齐。允许附加的 LIST、JUNK 等区块。
    internal static bool IsPcmWave(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 44 or > AssetLimit || !data.StartsWith("RIFF"u8) ||
            !data[8..].StartsWith("WAVE"u8) || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != data.Length - 8)
            return false;
        int block = 0;
        bool hasAudio = false;
        var chunks = data[12..];
        while (chunks.Length >= 8)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(chunks[4..]);
            if (size < 0 || size > chunks.Length - 8) return false;
            var body = chunks.Slice(8, size);
            if (chunks.StartsWith("fmt "u8))
            {
                if (size < 16 || block != 0 || BinaryPrimitives.ReadUInt16LittleEndian(body) != 1) return false;
                int channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                int rate = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
                int bits = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);
                block = BinaryPrimitives.ReadUInt16LittleEndian(body[12..]);
                if (channels < 1 || rate < 1 || bits is not (8 or 16 or 24 or 32) || block != channels * bits / 8 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(body[8..]) != (long)rate * block) return false;
            }
            else if (chunks.StartsWith("data"u8))
            {
                if (block == 0 || size == 0 || size % block != 0) return false;
                hasAudio = true;
            }
            int next = 8 + size;
            if (next < chunks.Length) next += size & 1;
            chunks = chunks[next..];
        }
        return hasAudio && chunks.IsEmpty;
    }

    private static string ImageName(byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);
        const BitmapCreateOptions options = BitmapCreateOptions.DelayCreation;
        const BitmapCacheOption cache = BitmapCacheOption.None;
        ReadOnlySpan<byte> header = data;
        BitmapDecoder decoder;
        string ext;
        if (data.Length >= 8 && data[0] == 0x89 && header[1..].StartsWith("PNG\r\n\u001a\n"u8))
        { decoder = new PngBitmapDecoder(stream, options, cache); ext = ".png"; }
        else if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8))
        { decoder = new GifBitmapDecoder(stream, options, cache); ext = ".gif"; }
        else if (header.StartsWith("BM"u8))
        { decoder = new BmpBitmapDecoder(stream, options, cache); ext = ".bmp"; }
        else if (data.Length >= 3 && data[0] == 0xff && data[1] == 0xd8 && data[2] == 0xff)
        { decoder = new JpegBitmapDecoder(stream, options, cache); ext = ".jpg"; }
        else throw new InvalidDataException();
        if (decoder.Frames.Count is < 1 or > 4096) throw new InvalidDataException();
        var first = decoder.Frames[0];
        if ((long)first.PixelWidth * first.PixelHeight > 64_000_000 || first.PixelWidth > 16384 || first.PixelHeight > 16384)
            throw new LayoutFileException("图片尺寸过大。");
        if (ext == ".gif" && (long)BitConverter.ToUInt16(data, 6) * BitConverter.ToUInt16(data, 8) > 16_777_216)
            throw new LayoutFileException("GIF 尺寸过大。");
        return $"assets/{Convert.ToHexStringLower(SHA256.HashData(data))}{ext}";
    }
}
