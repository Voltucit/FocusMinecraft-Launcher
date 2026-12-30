using System.Windows;
using FocusMinecraftLauncher.Presentation;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FocusMinecraftLauncher.Features.ExtraPages.Views;
using FocusMinecraftLauncher.Features.More.ViewModels;
using FocusMinecraftLauncher.Infrastructure.Updates;

namespace FocusMinecraftLauncher;

/// <summary>按系统动画偏好显示启动画面，完成后交接到主窗口。</summary>
public partial class App : Application
{
    public LauncherConfiguration Configuration { get; private set; } = null!;
    public BackgroundImageStore BackgroundImages { get; private set; } = null!;
    public LauncherUpdateViewModel Updates { get; private set; } = null!;
    public Features.Multiplayer.Services.MultiplayerService Multiplayer { get; private set; } = null!;
    public string RequestedLaunchId { get; private set; } = "";
    public string RequestedLaunchRoot { get; private set; } = "";
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == Features.Multiplayer.Services.EasyTierWorker.Argument)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var exitCode = await Features.Multiplayer.Services.EasyTierWorker.RunAsync(e.Args);
            Shutdown(exitCode);
            return;
        }
        Presentation.Controls.UiMotion.RegisterInteractions();
        string updateError = "";
        InitializeErrorReporting();
        try { if (UpdateBootstrap.RecoverBeforeStartup(e.Args)) { Shutdown(); return; } }
        catch (Exception error) { updateError = "上次更新需要处理，请查看 FMLauncher/Updates 中的记录。"; System.Diagnostics.Trace.TraceError("更新恢复：{0}", error); }
        for(var index=0;index<e.Args.Length-1;index++)
        {if(e.Args[index]=="--launch-instance")RequestedLaunchId=e.Args[++index];else if(e.Args[index]=="--launch-root")RequestedLaunchRoot=e.Args[++index];}

        Configuration = await LauncherConfiguration.OpenAsync();
        var settings = Configuration.ReadLauncher();
        var appearance = settings["appearance"];
        var animation = LauncherConfiguration.ReadStartupAnimation(appearance);
        StartupWindow? startup = null;
        if (animation != StartupAnimationMode.Off && SystemParameters.ClientAreaAnimation
            && LauncherConfiguration.Boolean(appearance?["animationsEnabled"], true))
        {
            startup = new StartupWindow(animation);
            MainWindow = startup;
            startup.Show();
        }

        Multiplayer = new(Configuration);
        Infrastructure.Runtime.CommunitySource.Apply(Configuration);
        Infrastructure.Runtime.DownloadRecovery.ApplyConcurrency(Configuration);
        // 下载由 FMCore 统一发起，在这里补上镜像要求的 UA：名称固定、版本随发布更新。
        FMCore.Downloads.FileDownloader.UserAgent = Infrastructure.Runtime.CommunitySource.UserAgent;
        // 中文名默认开启，设置里关掉后本次启动不再请求 MC 百科。
        Infrastructure.Runtime.WikiNameService.Enabled =
            LauncherConfiguration.Boolean(settings["downloads"]?["wikiNames"], true);
        if (updateError.Length > 0) Configuration.ReportNotice(updateError);
        Updates = new(Configuration);
        BackgroundImages = new BackgroundImageStore(Configuration.ConfigDirectory);

        // 用启动动画的时间核对实例和恢复登录。主窗口与快捷启动复用同一个会话。
        var navigation = new Navigation.NavigationViewModel();
        var runtimeReady = navigation.Session.InitializeRuntimeAsync();
        _ = navigation.Session.RestoreAccountsAsync();
        if (startup != null)
        {
            await startup.IntroFinished;
            if (!startup.IsVisible || Dispatcher.HasShutdownStarted)
            {
                navigation.Session.Dispose();
                return;
            }
        }

        var window = new MainWindow(navigation, runtimeReady);
        MainWindow = window;
        window.ContentRendered += MainWindowReady;
        window.Show();
        if (startup is { IsVisible: true })
        {
            startup.Owner = window;
            window.PlayStartupTransition();
            startup.Dismiss();
        }
    }

    /// <summary>补齐最后一次尚在合并等待中的写入，失败时保留明确反馈。</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        DisposeErrorReporting();
        Multiplayer?.Dispose();
        Updates?.Dispose();
        if (Configuration != null && !Configuration.FlushAsync().GetAwaiter().GetResult())
            MessageBox.Show("配置保存失败。请检查程序目录的写入权限，本次更改可能未保存。", "FMLauncher", MessageBoxButton.OK, MessageBoxImage.Warning);
        base.OnExit(e);
    }

    private async void MainWindowReady(object? sender, EventArgs e)
    {
        if (sender is Window window) window.ContentRendered -= MainWindowReady;
        Updates.PromptAvailable += UpdatePromptAvailable;
        await Updates.OnMainWindowReadyAsync();
    }

    /// <summary>自动检查发现新版本后用主题卡片提示一次；用户选“稍后”后同一版本不再弹出。</summary>
    private void UpdatePromptAvailable(object? sender, EventArgs e)
    {
        if (Updates.PendingPrompt == null) return;
        Presentation.Dialogs.UpdateDialog.Prompt(Updates);
    }
}
