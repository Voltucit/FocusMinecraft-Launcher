using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FocusMinecraftLauncher.Infrastructure.Runtime;

namespace FocusMinecraftLauncher.Features.Downloads.Models;

/// <summary>短时复用实际返回的元数据，避免重新打开启动器后再拉取整份发布历史。</summary>
internal static class ResourceMetadataCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private const int MaxBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new() { RespectNullableAnnotations = true };

    internal static async Task<T> GetAsync<T>(string name, Func<Task<T>> fetch, bool refresh = false,
        Func<T, bool>? cacheable = null) where T : class
    {
        var key = $"resource-v1:{CommunitySource.Current.Name}:{name}";
        if (!refresh && await Task.Run(() => Read<T>(key)) is { } cached) return cached;
        var data = await fetch();
        if (cacheable is null || cacheable(data))
            _ = Task.Run(() => Save(key, data));
        return data;
    }

    // 快照包含下载地址与校验值，用 Windows 当前用户保护并绑定查询键。过期或损坏时重新请求。
    private static T? Read<T>(string key) where T : class
    {
        try
        {
            var bytes = CommunityCache.ReadBytes(key, Lifetime, touch: false);
            if (bytes is null || bytes.Length > MaxBytes + 4096) return null;
            var json = ProtectedData.Unprotect(bytes, Encoding.UTF8.GetBytes(key), DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (Exception error) when (error is CryptographicException or JsonException or NotSupportedException)
        {
            Trace(error);
            return null;
        }
    }

    private static void Save<T>(string key, T data)
    {
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(data, Options);
            if (json.Length > MaxBytes) return;
            var bytes = ProtectedData.Protect(json, Encoding.UTF8.GetBytes(key), DataProtectionScope.CurrentUser);
            CommunityCache.WriteBytes(key, bytes);
        }
        catch (Exception error) when (error is CryptographicException or JsonException or NotSupportedException)
        {
            Trace(error);
        }
    }

    private static void Trace(Exception error) =>
        System.Diagnostics.Trace.TraceWarning("社区资源快照不可用：{0}", error.GetType().Name);
}
