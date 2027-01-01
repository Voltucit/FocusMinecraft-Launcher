using System.IO;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    private const string Standard = "标准", Small = "小窗", Large = "大窗";
    private const double NarrowAt = 760, WideAt = 1100;
    private double _screenWidth, _screenHeight;

    // 当前画布始终使用 Frames 存放。历史快照只额外保存另两种尺寸，避免同一份数据写入两次。
    private sealed record ResponsiveState(string Slot, HomeLayoutPlan? Small, HomeLayoutPlan? Standard, HomeLayoutPlan? Large,
        [property: JsonIgnore] SkinDetails? Import = null)
    {
        internal static ResponsiveState? Read(JsonNode? node)
        {
            if (node == null) return null;
            var slot = node["slot"]?.GetValue<string>();
            if (slot is not ("标准" or "小窗" or "大窗")) throw new InvalidDataException();
            var normal = HomeLayoutPlan.ReadVariant(node["standard"]);
            if (slot != "标准" && normal == null) throw new InvalidDataException();
            return new(slot,HomeLayoutPlan.ReadVariant(node["small"]),normal,HomeLayoutPlan.ReadVariant(node["large"]));
        }
    }
    private ResponsiveState? _responsive;
    private string ActiveSize => _responsive?.Slot ?? Standard;
    private ResponsiveState? SavedResponsive => Home.Session.SmallHome == null && Home.Session.LargeHome == null ? null :
        new(Standard,Home.Session.SmallHome,null,Home.Session.LargeHome);

    private LayoutState CaptureLayoutState() => CaptureLayoutState(Tiles);
    private LayoutState CaptureLayoutState(HomeTile[] tiles) => new(tiles,_density,_responsive);

    private HomeLayoutPlan EditedPlan()
    {
        var active = new HomeLayoutPlan(Tiles,_density);
        return (_responsive?.Standard ?? active) with
        {
            Small = ActiveSize == Small ? active : _responsive?.Small,
            Large = ActiveSize == Large ? active : _responsive?.Large,
            Skin = _responsive?.Import
        };
    }

    private void RestoreResponsive(ResponsiveState? state)
    {
        _responsive = state;
        Simulate(ActiveSize,ActiveSize != Standard);
    }

    private void Simulate(string slot, bool fixedCanvas)
    {
        ScreenButton.Content = fixedCanvas ? slot : "随窗口";
        (_screenWidth,_screenHeight) = !fixedCanvas ? (0,0) : slot switch
        {
            Small => (640,450), Large => (1280,760), _ => (940,600)
        };
        SizeWorkspace();
    }

    private void ReplacePlan(HomeLayoutPlan plan, bool fromPackage)
    {
        var skin = fromPackage ? plan.Skin : null;
        RestoreResponsive(plan.Small == null && plan.Large == null && skin == null
            ? null : new(Standard,plan.Small,null,plan.Large,skin));
        ApplyLayout(plan.Tiles,plan.Density);
    }

    private void ChooseScreen(object sender,RoutedEventArgs args)
    {
        if (!FinishEditor()) return;
        var menu = NewMenu();
        var saved = EditedPlan();
        Option(menu,"随窗口编辑标准布局",()=>EditSize(Standard,false),selected:_screenWidth == 0);
        Option(menu,"小窗   640 × 450" + (saved.Small == null ? "   从标准复制" : ""),()=>EditSize(Small,true),selected:ActiveSize==Small);
        Option(menu,"标准   940 × 600",()=>EditSize(Standard,true),selected:ActiveSize==Standard && _screenWidth != 0);
        Option(menu,"大窗   1280 × 760" + (saved.Large == null ? "   从标准复制" : ""),()=>EditSize(Large,true),selected:ActiveSize==Large);
        if (ActiveSize != Standard)
            Option(menu,"此尺寸改用标准布局",() =>
            {
                var plan = EditedPlan();
                ReplacePlan(ActiveSize == Small ? plan with { Small = null } : plan with { Large = null },true);
            });
        ShowMenu(ScreenButton,menu);
    }

    private void EditSize(string slot,bool fixedCanvas)
    {
        if (slot != ActiveSize)
        {
            var all = EditedPlan();
            var standard = new HomeLayoutPlan(all.Tiles,all.Density);
            var next = slot switch { Small => all.Small ?? standard, Large => all.Large ?? standard, _ => standard };
            _responsive = slot == Standard && all.Small == null && all.Large == null && all.Skin == null ? null :
                new(slot, slot==Small ? null : all.Small, slot==Standard ? null : standard, slot==Large ? null : all.Large, all.Skin);
            ApplyLayout(next.Tiles,next.Density);
        }
        Simulate(slot,fixedCanvas);
        EditHint.Text = "按主页可用宽度切换，低于 760 使用小窗，达到 1100 使用大窗。未单独设置时沿用标准布局";
    }

    private bool ShowSavedPlan(bool force = false)
    {
        var session = Home.Session;
        var plan = session.AutomaticHomePlan;
        var width = Board.ActualWidth;
        var variant = width is > 0 and < NarrowAt ? (plan == null ? session.SmallHome : plan.Small)
            : width >= WideAt ? (plan == null ? session.LargeHome : plan.Large) : null;
        var tiles = variant?.Tiles ?? plan?.Tiles ?? session.HomeTiles;
        if (!force && Tiles.SequenceEqual(tiles)) return false;
        Render(tiles);
        return true;
    }

    private void PositionResponsive(FrameworkElement element, HomeTile tile, ref Rect rect)
    {
        // 固定像素按轴生效，仍受网格矩形限制；0 表示该轴随窗口缩放。
        var w = tile.Num("pixelW",0,0,3000);
        var h = tile.Num("pixelH",0,0,2000);
        bool small = Board.ActualWidth < NarrowAt;
        if (w > 0 || h > 0)
        {
            double width = w > 0 ? Math.Min(rect.Width,w) : rect.Width;
            double height = h > 0 ? Math.Min(rect.Height,h) : rect.Height;
            var anchor = tile.Get("anchor");
            double x = anchor.Contains('左') ? 0 : anchor.Contains('右') ? 1 : .5;
            double y = anchor.Contains('上') || anchor=="顶部" ? 0 : anchor.Contains('下') || anchor=="底部" ? 1 : .5;
            rect = new(rect.X+(rect.Width-width)*x,rect.Y+(rect.Height-height)*y,width,height);
        }
        bool hidden = (small && tile.Flag("hideSmall")) || rect.Width < tile.Num("readableW",0,0,1600)
            || rect.Height < tile.Num("readableH",0,0,1000);
        if (_previewing && (!tile.Flag("visible",true) || !TileCondition.Matches(new(tile,Home,false)))) hidden = true;
        element.Visibility = hidden && !ShowChrome ? Visibility.Collapsed : Visibility.Visible;
        if (element is ContentControl frame && frame != Sample && frame.Template?.FindName("Face",frame) is Grid face)
            face.Opacity = hidden && ShowChrome ? .38 : 1;
    }
}
