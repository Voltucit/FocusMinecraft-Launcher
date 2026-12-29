using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Media.Imaging;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using SkinImage = FocusMinecraftLauncher.Infrastructure.Authentication.OfficialSkinService.SkinImage;

namespace FocusMinecraftLauncher.Infrastructure.Authentication;

/// <summary>只读取 LittleSkin 公开材质。列表不提供原图地址，选中后再读取材质详情。</summary>
internal static class LittleSkinService
{
    internal sealed record Skin(int Id, string Name, string Uploader, int UploaderId, bool Slim, bool Hd, int Likes);
    internal sealed record Page(IReadOnlyList<Skin> Items, bool HasNext, int LastPage);

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
    })
    {
        BaseAddress = new Uri("https://littleskin.cn/"),
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 1024 * 1024
    };

    static LittleSkinService() => Client.DefaultRequestHeaders.UserAgent.ParseAdd(CommunitySource.UserAgent);

    private static async Task<byte[]> ReadAsync(string path, bool image, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd(image ? "image/png" : "application/json");
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException("LittleSkin 暂时无法提供此内容。");
        return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
    }

    public static async Task<Page> SearchAsync(string keyword, int model, bool popular, int page, int uploaderId, int resolution, CancellationToken token)
    {
        string filter = model switch { 1 => "steve", 2 => "alex", _ => "skin" };
        string sort = popular ? "likes" : "time";
        string path = $"skinlib/list?filter={filter}&sort={sort}&page={page}&keyword={Uri.EscapeDataString(keyword)}";
        if (uploaderId > 0) path += $"&uploader={uploaderId}";
        using var json = JsonDocument.Parse(await ReadAsync(path, false, token).ConfigureAwait(false));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("无法识别 LittleSkin 的皮肤列表。");

        var results = new List<Skin>();
        foreach (var item in data.EnumerateArray())
        {
            if (!IsPublicSkin(item, out var id, out var type)) continue;
            int owner = Number(item, "uploader");
            if (uploaderId > 0 && owner != uploaderId) continue;
            bool? hd = item.TryGetProperty("hd", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean() : null;
            if (resolution == 1 && hd != false || resolution == 2 && hd != true) continue;
            var name = Text(item, "name");
            var uploader = Text(item, "nickname");
            results.Add(new Skin(id, name.Length > 0 ? name : $"LittleSkin {id}",
                uploader.Length > 0 ? uploader : "未知用户", owner, type == "alex", hd == true, Number(item, "likes")));
            if (results.Count >= 60) break;
        }
        // 只取是否还有下一页，翻页时仍使用本次搜索的条件和固定的站点地址。
        return new Page(results, Text(root, "next_page_url").Length > 0, Number(root, "last_page"));
    }

    public static async Task<BitmapSource> ThumbnailAsync(int id, CancellationToken token)
    {
        var png = await ReadAsync($"preview/{id}?png=1", true, token).ConfigureAwait(false);
        return await Presentation.DecodedImages.DecodeAsync(() =>
        {
            using var input = new MemoryStream(png, false);
            var decoder = new PngBitmapDecoder(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            if (frame.PixelWidth > 2048 || frame.PixelHeight > 2048)
                throw new InvalidDataException("预览图尺寸过大。");
            input.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = Math.Min(frame.PixelWidth, 300);
            image.StreamSource = input;
            image.EndInit();
            image.Freeze();
            return (BitmapSource)image;
        }, token).ConfigureAwait(false);
    }

    public static async Task<SkinImage> GetSkinAsync(Skin skin, CancellationToken token)
    {
        using var json = JsonDocument.Parse(await ReadAsync($"skinlib/info/{skin.Id}", false, token).ConfigureAwait(false));
        var detail = json.RootElement;
        if (!IsPublicSkin(detail, out var id, out var type) || id != skin.Id || (type == "alex") != skin.Slim)
            throw new InvalidDataException("皮肤信息已变更，请重新搜索。");
        string hash = Text(detail, "hash");
        if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("LittleSkin 未提供可用的皮肤文件。");
        var png = await ReadAsync($"textures/{hash}", true, token).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var decoded = OfficialSkinService.DecodeSkin(png);
            return decoded with { IsSlim = skin.Slim && decoded.Height == decoded.Width };
        }, token).ConfigureAwait(false);
    }

    private static bool IsPublicSkin(JsonElement item, out int id, out string type)
    {
        id = Number(item, "tid");
        type = Text(item, "type");
        return id > 0 && type is "steve" or "alex" &&
            item.TryGetProperty("public", out var visible) && visible.ValueKind == JsonValueKind.True;
    }

    private static int Number(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : 0;

    private static string Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
}
