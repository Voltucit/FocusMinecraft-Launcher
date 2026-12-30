using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

public static partial class ModpackArchive
{
    private sealed record ModpacksChFile(CurseForgeFile File, string Folder);

    private static readonly HttpClient ModpacksChHttp = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = false
    })
    {
        BaseAddress = new Uri("https://api.modpacks.ch/public/curseforge/"),
        MaxResponseContentBufferSize = 8 * 1024 * 1024
    };

    private static async Task<Dictionary<(long ProjectId, long FileId), ModpacksChFile>> ReadModpacksChAsync(
        (long ProjectId, long FileId) pack, IReadOnlySet<(long ProjectId, long FileId)> missing, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var path = FormattableString.Invariant($"{pack.ProjectId}/{pack.FileId}");
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("User-Agent", CommunitySource.UserAgent);
            using var response = await MirrorGate.RunAsync(() => ModpacksChHttp.SendAsync(request, deadline.Token), deadline.Token);
            if (!response.IsSuccessStatusCode) return [];
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token),
                cancellationToken: deadline.Token);
            var root = document.RootElement;
            if (Text(root, "status") != "success" || Number(root, "parent") != pack.ProjectId || Number(root, "id") != pack.FileId
                || !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return [];

            var result = new Dictionary<(long, long), ModpacksChFile>();
            var ambiguous = new HashSet<(long, long)>();
            foreach (var item in files.EnumerateArray())
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("curseforge", out var cf)) continue;
                var key = (ProjectId: Number(cf, "project"), FileId: Number(cf, "file"));
                if (!missing.Contains(key) || ambiguous.Contains(key)) continue;
                var name = Text(item, "name");
                var hash = Text(item, "sha1");
                var size = Number(item, "size");
                if (size <= 0 || hash.Length != 40 || !hash.All(Uri.IsHexDigit) || name.Length is 0 or > 255) continue;
                try { if (ValidateRelative(name).Length != 1) continue; }
                catch (InvalidDataException) { continue; }

                // 只接受已知资源类别。路径和下载地址仍由 FML 根据类别、文件编号与文件名生成。
                var folder = Text(item, "type") switch
                {
                    "mod" => "mods", "resourcepack" => "resourcepacks", "shader" => "shaderpacks",
                    "datapack" => "datapacks", _ => null
                };
                if (folder == null) continue;
                var file = new CurseForgeFile(key.FileId, name, name, "", size, hash, default, 0, 0, [], [], []);
                if (!result.TryAdd(key, new ModpacksChFile(file, folder)))
                {
                    // 同一编号存在多条记录时交给原有单文件接口确认。
                    result.Remove(key);
                    ambiguous.Add(key);
                }
            }
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return []; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException) { return []; }

        static string Text(JsonElement item, string field) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

        // 清单内的 CurseForge 编号可能为数字或十进制字符串。
        static long Number(JsonElement item, string field)
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(field, out var value)) return 0;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
            return value.ValueKind == JsonValueKind.String
                && long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out number) ? number : 0;
        }
    }
}
