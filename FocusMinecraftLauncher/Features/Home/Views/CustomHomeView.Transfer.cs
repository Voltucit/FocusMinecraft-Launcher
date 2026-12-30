using System.IO;
using System.Windows;
using FocusMinecraftLauncher.Features.Home.Models;
using Microsoft.Win32;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    private void OpenLayouts(object sender, RoutedEventArgs args) => ShowLayouts(false);
    private void ExportTiles(object sender, RoutedEventArgs args) => ShowLayouts(true);

    private void ShowLayouts(bool export)
    {
        if (!IsEditing || _saving || !FinishEditor()) return;
        ClosePanels();
        var dialog = new HomeLayoutDialog(EditedPlan(), export, Home.Session)
        {
            Owner = Window.GetWindow(this)
        };
        if (dialog.ShowDialog() != true || !IsLoaded || !IsEditing) return;
        if (dialog.SelectedPlan is { } plan)
        {
            ReplacePlan(plan,false);
            EditHint.Text = "已切换方案，点“完成”保存到主页";
        }
        else if (dialog.ExportedFile != null)
            EditHint.Text = Home.Session.NotifyResult(@"已导出到 FMLauncher\skin\" + dialog.ExportedFile);
    }

    private void PreviewImport(HomeLayoutPlan plan)
    {
        ReplacePlan(plan,true);
        EditHint.Text = plan.Skin?.WallpaperEngineTitle is { } title
            ? $"点“完成”后自动匹配本机的 Wallpaper Engine《{title}》"
            : plan.Skin?.Wallpaper != null || plan.Skin?.Accent != null
            ? "点“完成”将同时应用皮肤附带的壁纸或配色。取消可保留原设置"
            : "已导入草稿，本机资源和操作需重新绑定。点“完成”应用到主页";
        Home.Session.NotifyTask("已导入主页草稿，点击“完成”后生效。", false);
    }

    private async void ImportTiles(object sender, RoutedEventArgs args)
    {
        if (!IsEditing || _saving || !FinishEditor()) return;
        ClosePanels();
        var dialog = new OpenFileDialog
        {
            Title = "导入主页布局",
            Filter = "FML 皮肤包或布局|*.fmlskin;*.json|FML 皮肤包|*.fmlskin|布局 JSON|*.json",
            InitialDirectory = HomeLayoutFiles.Skin,
            CheckFileExists = true,
            RestoreDirectory = true
        };
        try
        {
            Directory.CreateDirectory(HomeLayoutFiles.Skin);
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            string path = dialog.FileName;
            _saving = true;
            LayoutArea.IsEnabled = false;
            EditHint.Text = "正在校验布局和图片…";
            var plan = await HomeSkinPackage.ImportAsync(path);
            if (!IsLoaded || !IsEditing) return;
            PreviewImport(plan);
        }
        catch (Exception error) { EditHint.Text = Home.Session.NotifyResult(HomeSkinPackage.ImportError(error), true); }
        finally { _saving = false; LayoutArea.IsEnabled = true; }
        QueueDraft();
    }
}
