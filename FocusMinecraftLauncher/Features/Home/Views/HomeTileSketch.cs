using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

// 统一的 64 × 40 预览坐标。只展示结构，不在组件库中发起网络请求、采样或播放。
internal static class HomeTileSketch
{
    private const string Chart = "M7,8 V32 H57";
    private const string List = "M21,10 H55 M21,20 H46 M21,30 H51";
    private const string Media = "M6,6 H58 V34 H6 Z";
    private const string Picture = "M7,29 L21,16 35,28 45,20 57,30 M44,11 A3,3 0 1 0 44,17 A3,3 0 1 0 44,11";
    private const string Clock = "M32,5 A15,15 0 1 1 32,35 A15,15 0 1 1 32,5 Z";

    public static (string Outline,string Detail) For(HomeTileKind kind) => kind switch
    {
        HomeTileKind.Launch => ("M28,18 H51 M28,23 H41", "M12,13 L23,20 12,27 Z M5,8 H59 V32 H5 Z"),
        HomeTileKind.Versions => ("M6,11 H58 V29 H6 Z M14,20 H35", "M43,18 L47,22 51,18"),
        HomeTileKind.Account => ("M31,17 H55 M31,23 H47", "M16,9 A5,5 0 1 0 16,19 A5,5 0 1 0 16,9 M7,30 C7,20 25,20 25,30"),
        HomeTileKind.Settings => ("M9,12 H21 M29,12 H55 M9,27 H37 M45,27 H55","M21,8 H29 V16 H21 Z M37,23 H45 V31 H37 Z"),
        HomeTileKind.PlayerModel => ("M27,5 H37 V15 H27 Z M27,16 H37 V27 H27 Z M27,27 V35 H37 V27 M32,27 V35","M26,16 H21 V26 H26 M38,16 H43 V26 H38 M30,10 H31 M34,10 H35"),
        HomeTileKind.Recent => (List,"M8,7 L14,10 8,13 Z M8,17 L14,20 8,23 Z M8,27 L14,30 8,33 Z"),
        HomeTileKind.Instance => ("M7,14 L17,9 27,14 17,19 Z M7,14 V25 L17,31 27,25 V14 M17,19 V31 M34,15 H54","M34,22 H54 V27 H34 Z"),
        HomeTileKind.Server => ("M7,13 H34 M7,21 H30 M7,28 H23","M39,27 V25 M44,27 V21 M49,27 V16 M54,27 V11"),
        HomeTileKind.Multiplayer => ("M16,13 H48 M16,13 L32,30 48,13","M10,8 H20 V18 H10 Z M44,8 H54 V18 H44 Z M27,25 H37 V35 H27 Z"),
        HomeTileKind.GameNews => (List,"M8,8 H14 V12 H8 Z M8,18 H14 V22 H8 Z M8,28 H14 V32 H8 Z"),
        HomeTileKind.LauncherNews => ("M11,7 V33 M20,11 H49 M20,16 H40 M20,25 H53 M20,30 H36","M8,9 H14 V15 H8 Z M8,23 H14 V29 H8 Z"),
        HomeTileKind.Cpu => (Chart,"M8,27 L15,26 20,12 25,23 33,20 37,25 44,9 49,17 56,14"),
        HomeTileKind.Gpu => (Chart,"M8,27 H15 V15 H25 V21 H33 V10 H43 V18 H56"),
        HomeTileKind.Memory => ("M7,14 H57 V26 H7 Z","M13,18 V22 M18,18 V22 M23,18 V22 M28,18 V22 M33,18 V22 M38,18 V22"),
        HomeTileKind.Network => ("M7,9 V31 H57 M8,23 L18,25 29,9 36,13 47,24 56,17","M8,28 L16,20 24,22 31,25 41,9 48,18 56,14"),
        HomeTileKind.Disk => (Clock,"M32,10 A10,10 0 1 1 22,20"),
        HomeTileKind.Clock => (Clock,"M32,10 V20 L40,24"),
        HomeTileKind.Calendar => ("M13,8 H51 V34 H13 Z M13,15 H51 M22,5 V11 M42,5 V11 M20,21 H22 M28,21 H30 M44,21 H46 M20,28 H22 M28,28 H30 M36,28 H38 M44,28 H46","M35,19 H39 V23 H35 Z"),
        HomeTileKind.Weather => ("M17,30 C7,29 8,19 16,18 C18,6 34,6 37,17 C51,13 55,30 43,30 Z","M38,10 A6,6 0 0 1 48,14 M44,3 V5 M52,7 L54,5 M53,14 H56"),
        HomeTileKind.Countdown => ("M20,6 H44 M20,34 H44 M23,6 C23,18 41,22 41,34 M41,6 C41,18 23,22 23,34","M29,12 H35 L32,15 Z M28,29 L32,26 36,29 Z"),
        HomeTileKind.Uptime => ("M25,10 A12,12 0 1 0 39,10","M32,5 V20"),
        HomeTileKind.Text => ("M12,11 H52 M32,11 V30 M25,30 H39","M9,6 V12 M55,6 V12"),
        HomeTileKind.Quote => ("M21,13 H53 M13,20 H53 M28,28 H53","M8,14 V10 L11,7 M14,14 V10 L17,7"),
        HomeTileKind.Picture => (Media,Picture),
        HomeTileKind.Wallpaper => ("M4,12 V7 H11 M53,7 H60 V12 M4,28 V33 H11 M53,33 H60 V28", Picture),
        HomeTileKind.Gif => ("M8,6 H56 V34 H8 Z M8,13 H56 M8,27 H56 M18,6 V13 M46,6 V13 M18,27 V34 M46,27 V34","M29,16 L36,20 29,24 Z"),
        HomeTileKind.Carousel => ("M14,6 H50 V30 H14 Z M9,10 V26 M55,10 V26","M16,25 L27,15 35,23 42,17 49,25 M25,35 H26 M31,35 H33 M38,35 H39"),
        HomeTileKind.Video => (Media,"M28,13 L39,20 28,27 Z"),
        HomeTileKind.Music => ("M10,30 H54 M20,14 V22 M44,14 V22 M27,14 L21,18 27,22 Z M37,14 L43,18 37,22 Z","M31,14 V22 M34,14 V22 M10,30 H29 M29,28 V32"),
        HomeTileKind.Spectrum => ("M7,17 V23 M57,17 V23 M17,16 V24 M42,16 V24","M12,12 V28 M22,7 V33 M27,12 V28 M32,16 V24 M37,9 V31 M47,12 V28 M52,14 V26"),
        HomeTileKind.Pet => ("M17,8 L26,14 Q32,11 38,14 L47,8 V25 C47,37 17,37 17,25 Z M12,23 L19,24 M45,24 L52,23","M25,20 V23 M39,20 V23 M30,26 L32,28 34,26"),
        HomeTileKind.Divider => ("M7,9 H24 M7,30 H42","M6,20 H58"),
        HomeTileKind.Spacer => ("M7,15 V7 H15 M49,7 H57 V15 M7,25 V33 H15 M49,33 H57 V25","M23,20 H41 M27,16 L23,20 27,24 M37,16 L41,20 37,24"),
        HomeTileKind.Container => ("M6,7 H58 V33 H6 Z M31,11 H53 V17 H31 Z M31,22 H53 V29 H31 Z","M11,11 H26 V29 H11 Z"),
        _ => (Media,"M26,20 H38 M32,14 V26")
    };
}
