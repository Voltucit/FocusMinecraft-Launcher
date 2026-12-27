using System.IO;
using FocusMinecraftLauncher.Common;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkinImage = FocusMinecraftLauncher.Infrastructure.Authentication.OfficialSkinService.SkinImage;

namespace FocusMinecraftLauncher.Infrastructure.Authentication;

/// <summary>普通皮肤沿用原目录，收藏移入 Favorites 的对应模型目录，同一张皮肤只需保存一份。</summary>
internal sealed partial class PlayerSkinStore(string configurationDirectory)
{
    private readonly string _root = Path.Combine(configurationDirectory, "PlayerSkins");

    internal sealed record Entry(string FilePath, bool Slim, bool Favorite, Metadata Info)
    {
        public string Name => Path.GetFileNameWithoutExtension(FilePath);
        public string FavoriteLabel => Favorite ? "取消收藏" : "加入收藏";
        public string Category => Info.Category;
        public DateTime Added => Info.Added;
        public DateTime LastUsed => Info.LastUsed;
        public int Uses => Info.Uses;
        public string Source => Info.SourceId > 0 ? $"LittleSkin   {Info.Uploader}" : "";
        public string Model => Slim ? "纤细" : "标准";
        public string Usage => Info.Uses > 0 ? $"已使用 {Info.Uses} 次，上次使用 {Info.LastUsed.ToLocalTime():yyyy-MM-dd HH:mm}" : "暂无使用记录";
        public CardState Card { get; } = new();
    }

    internal sealed record Thumbnail(BitmapSource Image, int Width, int Height, string Texture);

    // 只与当前账号比较解码后的像素，避免服务端重新编码 PNG 后丢失“使用中”标记。
    internal static string TextureKey(byte[] png)
    {
        using var input = new MemoryStream(png, false);
        var pixels = OfficialSkinService.ReadSkinPixels(input, PixelFormats.Bgra32);
        var data = new byte[pixels.PixelWidth * pixels.PixelHeight * 4];
        pixels.CopyPixels(data, pixels.PixelWidth * 4, 0);
        return PixelKey(data);
    }

    private static string PixelKey(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));

    // 卡片的短期状态不写入皮肤文件或目录索引。
    internal sealed class CardState : ObservableObject
    {
        private Thumbnail? _image;
        private bool _loading, _failed, _marked, _current;
        public bool Current { get => _current; set => Set(ref _current, value); }
        public bool Loading { get => _loading; set => Set(ref _loading, value); }
        public bool Failed { get => _failed; set { if (Set(ref _failed, value)) Changed(nameof(Size)); } }
        public bool Marked { get => _marked; set => Set(ref _marked, value); }
        public Thumbnail? Picture { get => _image; set { if (Set(ref _image, value)) Changed(nameof(Size)); } }
        public string Size => Failed ? "读取失败" : Picture is { } image ? $"{image.Width} × {image.Height}" : "";
    }

    private string Folder(bool slim, bool favorite) =>
        Path.Combine(favorite ? Path.Combine(_root, "Favorites") : _root, slim ? "Slim" : "Classic");

    internal (List<Entry> Items, int Skipped) Load(CancellationToken token)
    {
        lock (_gate) return Scan(token);
    }

    private (List<Entry> Items, int Skipped) Scan(CancellationToken token, bool onlineOnly = false)
    {
        var items = new List<Entry>();
        int skipped = 0;
        foreach (bool favorite in new[] { false, true })
        foreach (bool slim in new[] { false, true })
        {
            var folder = Folder(slim, favorite);
            if (!Directory.Exists(folder)) continue;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.png"))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (onlineOnly && (!Index.TryGetValue(Key(file.FullName), out var info) || info.SourceId <= 0)) continue;
                    items.Add(Describe(file.FullName, slim, favorite, file));
                }
                catch (Exception error) when (IsImageError(error)) { skipped++; }
            }
        }
        return (items, skipped);
    }

    internal static bool IsImageError(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException
        or ArgumentException or FileFormatException or NotSupportedException or InvalidOperationException
        or System.Runtime.InteropServices.COMException;

    internal static SkinImage Read(string path) => OfficialSkinService.DecodeSkin(ReadPng(path));

    private static byte[] ReadPng(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 PNG 皮肤。");
        using var file = File.OpenRead(path);
        if (file.Length is 0 or > 1024 * 1024) throw new InvalidDataException("皮肤文件为空或超过 1 MB。");
        var png = new byte[(int)file.Length];
        file.ReadExactly(png);
        return png;
    }

    // 网格仅保留冻结的正面缩略图，避免为每张皮肤都创建一个活动的 3D 视口。
    internal static Thumbnail RenderThumbnail(Entry entry)
    {
        bool slim = entry.Slim;
        using var input = new MemoryStream(ReadPng(entry.FilePath), false);
        var pixels = OfficialSkinService.ReadSkinPixels(input, PixelFormats.Bgra32);
        int width = pixels.PixelWidth, height = pixels.PixelHeight;
        int scale = width / 64, size = Math.Min(4, scale);
        bool modern = width == height;
        slim &= modern;
        var src = new byte[width * height * 4];
        pixels.CopyPixels(src, width * 4, 0);
        var front = new byte[16 * size * 32 * size * 4];

        void Layer(int x, int y, int w, int h, int u, int v, bool outer = false, bool mirror = false)
        {
            for (int row = 0; row < h * size; row++)
            for (int col = 0; col < w * size; col++)
            {
                int sx = (mirror ? w * size - col - 1 : col) * scale / size;
                int source = ((v * scale + row * scale / size) * width + u * scale + sx) * 4;
                int dest = ((y * size + row) * 16 * size + x * size + col) * 4;
                int alpha = outer ? src[source + 3] : 255;
                for (int c = 0; c < 3; c++)
                    front[dest + c] = (byte)((src[source + c] * alpha + front[dest + c] * (255 - alpha) + 127) / 255);
                front[dest + 3] = 255;
            }
        }

        int arm = slim ? 3 : 4;
        Layer(4, 0, 8, 8, 8, 8);
        Layer(4, 8, 8, 12, 20, 20);
        Layer(4 - arm, 8, arm, 12, 44, 20);
        Layer(12, 8, arm, 12, modern ? 36 : 44, modern ? 52 : 20, mirror: !modern);
        Layer(4, 20, 4, 12, 4, 20);
        Layer(8, 20, 4, 12, modern ? 20 : 4, modern ? 52 : 20, mirror: !modern);
        if (modern)
        {
            Layer(4, 8, 8, 12, 20, 36, true);
            Layer(4 - arm, 8, arm, 12, 44, 36, true);
            Layer(12, 8, arm, 12, 52, 52, true);
            Layer(4, 20, 4, 12, 4, 36, true);
            Layer(8, 20, 4, 12, 4, 52, true);
        }
        // 旧皮肤右上角完全不透明时，游戏会忽略帽子层。
        if (modern || Enumerable.Range(0, height).Any(y =>
                Enumerable.Range(width / 2, width / 2).Any(x => src[(y * width + x) * 4 + 3] != 255)))
            Layer(4, 0, 8, 8, 40, 8, true);
        var thumbnail = BitmapSource.Create(16 * size, 32 * size, 96, 96, PixelFormats.Bgra32, null, front, 16 * size * 4);
        thumbnail.Freeze();
        return new(thumbnail, width, height, PixelKey(src));
    }

    private static bool ValidName(string name) =>
        name.Length is > 0 and <= 80 && !name.EndsWith('.') && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal Entry Add(string name, SkinImage skin, LittleSkinService.Skin? source = null)
    {
        lock (_gate)
        {
            var entry = AddFile(name, skin);
            if (source == null) return entry;
            return Update(entry, entry.Info with { SourceId = source.Id, Uploader = source.Uploader });
        }
    }

    private Entry AddFile(string name, SkinImage skin)
    {
        if (skin.Png is not { } png) throw new InvalidDataException("没有可添加到皮肤库的皮肤。");
        var slim = skin.IsSlim && skin.Height == skin.Width;
        var folder = Folder(slim, false);
        Directory.CreateDirectory(folder);
        name = name.Trim();
        if (!ValidName(name)) name = "玩家皮肤";
        var path = Path.Combine(folder, name + ".png");
        for (var n = 2; ; n++)
        {
            var favorite = Path.Combine(Folder(slim, true), Path.GetFileName(path));
            if (SameImage(favorite)) return Describe(favorite, slim, true);
            if (!File.Exists(path)) break;
            if (SameImage(path)) return Describe(path, slim, false);
            path = Path.Combine(folder, $"{name} ({n}).png");
        }
        WritePng(path, png, overwrite: false, CancellationToken.None);
        return Describe(path, slim, false);

        bool SameImage(string file) => File.Exists(file) && new FileInfo(file).Length == png.Length
            && File.ReadAllBytes(file).AsSpan().SequenceEqual(png);
    }

    internal Entry SetFavorite(Entry entry, bool favorite)
    {
        if (entry.Favorite == favorite) return entry;
        var folder = Folder(entry.Slim, favorite);
        Directory.CreateDirectory(folder);
        var destination = Path.Combine(folder, Path.GetFileName(entry.FilePath));
        for (var n = 2; File.Exists(destination); n++)
            destination = Path.Combine(folder, $"{entry.Name} ({n}).png");
        return Move(entry, destination, entry.Slim, favorite, entry.Category);
    }

    internal static void WritePng(string path, byte[] png, bool overwrite, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output) output.Write(png);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal Entry Edit(Entry entry, string name, bool slim, string category)
    {
        name = name.Trim();
        if (!ValidName(name)) throw new InvalidDataException("请输入 1 至 80 个字符的有效文件名。");
        var destination = Path.Combine(Folder(slim, entry.Favorite), name + ".png");
        if (entry.FilePath == destination) return SetCategory(entry, category);
        if (File.Exists(destination) && !string.Equals(destination, entry.FilePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("已有同名皮肤，请换一个名称。");
        Directory.CreateDirectory(Folder(slim, entry.Favorite));
        return Move(entry, destination, slim, entry.Favorite, category);
    }
}
