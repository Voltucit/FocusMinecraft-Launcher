using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkinImage = FocusMinecraftLauncher.Infrastructure.Authentication.OfficialSkinService.SkinImage;

namespace FocusMinecraftLauncher.Infrastructure.Authentication;

internal sealed partial class PlayerSkinStore
{
    // 每个账号单独保存换装前的皮肤和命名搭配。库内 PNG 改名、移动或删除不影响快照。
    internal sealed record Look(Guid Id, string Name, DateTime Saved, bool Slim, bool Outfit,
        string? CapeId, string CapeName, bool HasCape, byte[]? Portrait = null)
    {
        [JsonIgnore]
        public BitmapSource? Head
        {
            get
            {
                if (Portrait is not { Length: 256 }) return null;
                var bitmap = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Pbgra32, null, Portrait, 32);
                bitmap.Freeze();
                return bitmap;
            }
        }

        [JsonIgnore]
        public string Details => $"{Saved.ToLocalTime():yyyy-MM-dd HH:mm}    {(Slim ? "纤细" : "标准")}    {CapeName}";
    }

    private string Wardrobe(Guid account) => Path.Combine(_root, "Wardrobe", account.ToString("N"));

    internal Look[] GetLooks(Guid account)
    {
        lock (_gate)
        {
            var file = Path.Combine(Wardrobe(account), "index.json");
            if (!File.Exists(file)) return [];
            try
            {
                using var stream = File.OpenRead(file);
                var looks = JsonSerializer.Deserialize<Look[]>(stream);
                if (looks == null || looks.Any(x => x == null || x.Id == Guid.Empty || x.Name == null || x.CapeName == null))
                    throw new InvalidDataException("换装记录无效，已保留原文件。");
                return looks;
            }
            catch (JsonException error) { throw new InvalidDataException("换装记录损坏，已保留原文件。", error); }
        }
    }

    private static void WriteLooks(string folder, IEnumerable<Look> looks)
    {
        var temp = Path.Combine(folder, Path.GetRandomFileName());
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, looks);
            File.Move(temp, Path.Combine(folder, "index.json"), true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal Look SaveLook(Guid account, string name, byte[] png, bool slim, bool outfit = false,
        string? capeId = null, string capeName = "仅皮肤", byte[]? cape = null)
    {
        var face = new byte[8 * 8 * 4];
        OfficialSkinService.DecodeSkin(png).Head?.CopyPixels(face, 32, 0);
        lock (_gate)
        {
            var folder = Directory.CreateDirectory(Wardrobe(account)).FullName;
            var existing = GetLooks(account);
            if (outfit && existing.Any(x => x.Outfit && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("已有同名搭配，请换一个名称。");
            if (cape != null) OfficialSkinService.ValidateCape(cape);
            var look = new Look(Guid.NewGuid(), name, DateTime.UtcNow, slim, outfit, capeId, capeName, cape != null, face);
            var retired = existing.Where(x => !x.Outfit).Skip(outfit ? 10 : 9).ToArray();
            try
            {
                WritePng(Path.Combine(folder, $"{look.Id:N}.png"), png, false, CancellationToken.None);
                if (cape != null) WritePng(Path.Combine(folder, $"{look.Id:N}.cape.png"), cape, false, CancellationToken.None);
                WriteLooks(folder, existing.Except(retired).Prepend(look));
            }
            catch
            {
                RemoveTextures(folder, look);
                throw;
            }
            foreach (var item in retired) RemoveTextures(folder, item);
            return look;
        }
    }

    private static void RemoveTextures(string folder, Look look)
    {
        File.Delete(Path.Combine(folder, $"{look.Id:N}.png"));
        if (look.HasCape) File.Delete(Path.Combine(folder, $"{look.Id:N}.cape.png"));
    }

    internal void RemoveLook(Guid account, Look look)
    {
        lock (_gate)
        {
            var existing = GetLooks(account);
            if (!existing.Any(x => x.Id == look.Id)) return;
            var folder = Wardrobe(account);
            WriteLooks(folder, existing.Where(x => x.Id != look.Id));
            RemoveTextures(folder, look);
        }
    }

    internal SkinImage ReadLook(Guid account, Look look)
    {
        lock (_gate)
        {
            var folder = Wardrobe(account);
            var skin = Read(Path.Combine(folder, $"{look.Id:N}.png"));
            var cape = look.HasCape ? ReadCape(Path.Combine(folder, $"{look.Id:N}.cape.png")) : null;
            return skin with { IsSlim = look.Slim && skin.Width == skin.Height, CapePng = cape };
        }
    }

    internal static byte[] ReadCape(string file)
    {
        var png = ReadPng(file);
        OfficialSkinService.ValidateCape(png);
        return png;
    }
}
