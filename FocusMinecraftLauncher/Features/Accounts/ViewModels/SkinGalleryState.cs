using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using FocusMinecraftLauncher.Infrastructure.Authentication;

namespace FocusMinecraftLauncher.Features.Accounts.ViewModels;

// 页面销毁后只保留本次启动的浏览位置和有界缩略图，不保留页面、账号、原始 PNG 或请求。
internal sealed class SkinGalleryState
{
    private static readonly ConditionalWeakTable<PlayerSkinStore, SkinGalleryState> Sessions = new();
    internal static SkinGalleryState For(PlayerSkinStore store) => Sessions.GetValue(store, _ => new());

    internal string Keyword = "", Filter = "", Category = "", LocalSelection = "";
    internal int Model, Order, OnlineSelection, Scope, Sort, Page = 1;
    internal double OnlineOffset, LocalOffset;
    internal int UploaderId, Resolution;
    internal string Uploader = "";
    internal readonly List<string> Searches = [];

    internal void Remember(string search)
    {
        if (search.Length == 0) return;
        Searches.RemoveAll(x => x.Equals(search, StringComparison.OrdinalIgnoreCase));
        Searches.Insert(0, search);
        if (Searches.Count > 12) Searches.RemoveAt(12);
    }
    internal readonly ThumbnailCache<int, BitmapSource> Online = new(80);
    internal readonly ThumbnailCache<(string File, long Stamp, long Length), PlayerSkinStore.Thumbnail> Local = new(192);

    // 只在 UI 线程访问。在线图片定时失效，本地图片同时按文件修改时间和大小失效。
    internal sealed class ThumbnailCache<TKey, TValue>(int capacity) where TKey : notnull where TValue : class
    {
        private readonly Dictionary<TKey, (TValue Image, long Added, long Used)> _items = [];
        private long _clock;

        internal TValue? Get(TKey key)
        {
            if (!_items.TryGetValue(key, out var found)) return null;
            if (Environment.TickCount64 - found.Added > 15 * 60_000)
            {
                _items.Remove(key);
                return null;
            }
            _items[key] = (found.Image, found.Added, ++_clock);
            return found.Image;
        }

        internal void Put(TKey key, TValue image)
        {
            _items[key] = (image, Environment.TickCount64, ++_clock);
            if (_items.Count > capacity) _items.Remove(_items.MinBy(pair => pair.Value.Used).Key);
        }
    }
}
