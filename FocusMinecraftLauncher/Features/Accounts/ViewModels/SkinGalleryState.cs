using System.Runtime.CompilerServices;
using FocusMinecraftLauncher.Infrastructure.Authentication;

namespace FocusMinecraftLauncher.Features.Accounts.ViewModels;

// 页面销毁后只保留本次启动的浏览位置，不保留页面、账号、原始 PNG 或请求。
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
}
