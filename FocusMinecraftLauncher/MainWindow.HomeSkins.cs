using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Features.Home.ViewModels;
using FocusMinecraftLauncher.Features.Home.Views;
using FocusMinecraftLauncher.Navigation;
using FocusMinecraftLauncher.Presentation.Dialogs;

namespace FocusMinecraftLauncher;

public partial class MainWindow
{
    private bool _changingHomeSkin;

    internal Task PreviewHomeSkinAsync(string path) => ChangeHomeSkinAsync(path, preview: true);
    internal Task ApplyHomeSkinAsync(string path) => ChangeHomeSkinAsync(path, preview: false);
    internal Task RestorePreviousSkinAsync() => ChangeHomeSkinAsync(null, preview: false);

    private async Task ChangeHomeSkinAsync(string? path, bool preview)
    {
        if (_changingHomeSkin || _isExiting) return;
        _changingHomeSkin = true;
        try
        {
            if (!preview && Session.HomeEditorActive)
            {
                MessageDialog.Show("主页正在编辑", "请先在主页完成或取消编辑，再切换皮肤。", warning: false);
                return;
            }
            if (path != null)
            {
                // 拖入和皮肤库统一走完整校验，缩略图清单不能直接应用。
                var plan = await HomeSkinPackage.ImportAsync(path);
                if (!IsLoaded || _isExiting) return;
                if (preview)
                {
                    NavigateTo(MainPage.Home);
                    if (PageContent.Content is HomePage home) home.EditLayout(plan);
                    return;
                }
                if (Session.HomeEditorActive) throw new LayoutFileException("请先完成或取消当前主页编辑。");
                if (!await Session.SaveHomePlanAsync(plan))
                    throw new LayoutFileException("主页未保存，请检查配置目录权限。");
                Session.HomeLayout = HomeLayout.Custom;
                if (plan.Skin != null) await Session.ApplySkinAppearanceAsync(plan.Skin);
            }
            else await Session.RestoreSavedSkinAsync();

            if (!IsLoaded || _isExiting) return;
            NavigateTo(MainPage.Home);
            if (PageContent.Content is HomePage { DataContext: HomeViewModel vm })
            {
                vm.ReturnHome.Execute(null);
                vm.RetryCustomHome();
            }
            if (Session.AutomaticHomePlan != null)
                Session.NotifyTask("基础主页已更改，当前显示自动切换规则指定的方案。", false);
            else Session.NotifyTask(path == null ? "已恢复主页布局。" : "已应用启动器皮肤。", false);
        }
        catch (Exception error)
        {
            MessageDialog.Show(path == null ? "恢复主页失败" : "皮肤包导入失败", HomeSkinPackage.ImportError(error));
        }
        finally { _changingHomeSkin = false; }
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (IsLoaded && !_isExiting && !_changingHomeSkin)
            _ = Session.RetrySkinWallpaperAsync();
    }

    internal void ExportHomeSkin()
    {
        var dialog = new HomeLayoutDialog(Session.SavedHomePlan, true, Session) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ExportedFile != null)
            Session.NotifyTask(@"已导出到 FMLauncher\skin\" + dialog.ExportedFile, false);
    }
}
