using System.Windows;
using System.Windows.Input;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Presentation.Dialogs;

/// <summary>沿用三套主题画刷与按钮样式的提示及确认卡片，用于替代系统消息框。</summary>
public partial class MessageDialog : Window
{
    public enum CloseChoice { Cancel, Minimize, Close }
    private CloseChoice _closeChoice = CloseChoice.Close;

    private MessageDialog(string headline, string body)
    {
        InitializeComponent();
        UiMotion.PrepareDialog(this);
        Title = headline;
        System.Windows.Automation.AutomationProperties.SetName(this, headline);
        Headline.Text = headline;
        Body.Text = body;
        Loaded += OnLoaded;
    }

    /// <summary>在主窗口之上显示一条提示；可在任意线程调用，取消或缺少主窗口时静默略过。</summary>
    public static void Show(string headline, string body, bool warning = true)
    {
        var application = Application.Current;
        if (application == null) return;
        if (!application.Dispatcher.CheckAccess())
        {
            application.Dispatcher.Invoke(() => Show(headline, body, warning));
            return;
        }
        if (application.MainWindow is not { IsLoaded: true } owner) return;
        // 只有单一确认动作的常规提示使用居中布局，带选择、复制或阅读任务的对话框保留分层操作栏。
        var dialog = new MessageDialog(headline, body) { Owner = owner, Width = 414 };
        dialog.Frame.SetResourceReference(StyleProperty, "NoticeSurface");
        dialog.Footer.SetResourceReference(StyleProperty, "NoticeFooter");
        dialog.Headline.TextAlignment = TextAlignment.Center;
        dialog.Headline.FontSize = 18;
        System.Windows.Controls.DockPanel.SetDock(dialog.IconHost, System.Windows.Controls.Dock.Bottom);
        dialog.IconHost.Margin = new Thickness(0, 18, 0, 0);
        dialog.NoticeHalo.Visibility = Visibility.Visible;
        dialog.MessageIcon.SetResourceReference(StyleProperty, "NoticeIcon");
        if (!warning) dialog.MessageIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Info24;
        // 多段说明和较长的故障信息保持左对齐，方便逐行阅读。
        if (body.Length <= 80 && !body.Contains('\n')) dialog.Body.TextAlignment = TextAlignment.Center;
        dialog.ShowDialog();
    }

    internal static bool ShowDeveloperMessage(Window owner, string body)
    {
        var dialog = new MessageDialog("开发者的话", body) { Owner = owner, Width = 540 };
        dialog.MessageIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Mail24;
        dialog.Body.SetResourceReference(ForegroundProperty, "AppText");
        dialog.BodyScroll.MaxHeight = Math.Clamp(owner.ActualHeight * .5, 160, 420);
        dialog.ConfirmButton.Content = "确定";
        dialog.ConfirmButton.IsCancel = false;
        System.Windows.Automation.AutomationProperties.SetName(dialog.ConfirmButton, "确定");
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            dialog.DialogResult = false;
        };
        return dialog.ShowDialog() == true;
    }

    internal static bool ShowCopyable(string headline, string value, string body, string copyLabel, string? action = null)
    {
        if (Application.Current?.MainWindow is not { IsLoaded: true } owner) return false;
        var dialog = new MessageDialog(headline, "") { Owner = owner };
        dialog.MessageIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Info24;
        var title = new System.Windows.Documents.Run(value) { FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "AppText");
        dialog.Body.Inlines.Add(title);
        dialog.Body.Inlines.Add(new System.Windows.Documents.Run("\n\n" + body));
        dialog.CopyButton.Content = copyLabel;
        dialog.CopyButton.Visibility = Visibility.Visible;
        dialog.CopyButton.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(value);
                dialog.CopyButton.Content = "已复制";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                dialog.CopyButton.Content = "复制失败，重试";
            }
        };
        if (action != null)
        {
            dialog.ConfirmButton.Content = action;
            dialog.ConfirmButton.IsCancel = false;
            System.Windows.Automation.AutomationProperties.SetName(dialog.ConfirmButton, action);
            dialog.CancelButton.Content = "稍后";
            dialog.CancelButton.Visibility = Visibility.Visible;
            dialog.CancelButton.IsCancel = true;
        }
        return dialog.ShowDialog() == true;
    }

    /// <summary>显示需要明确同意的确认卡片；默认聚焦保留现状的按钮，Esc 或窗口关闭均不执行操作。</summary>
    public static bool Confirm(string headline, string body, string confirmText, string cancelText, bool warning = true)
    {
        var application = Application.Current;
        if (application == null) return false;
        if (!application.Dispatcher.CheckAccess())
            return application.Dispatcher.Invoke(() => Confirm(headline, body, confirmText, cancelText, warning));
        if (application.MainWindow is not { IsLoaded: true } owner) return false;
        var dialog = new MessageDialog(headline, body) { Owner = owner };
        dialog.ConfirmButton.Content = confirmText;
        dialog.ConfirmButton.IsDefault = false;
        dialog.ConfirmButton.IsCancel = false;
        if (warning) dialog.ConfirmButton.SetResourceReference(StyleProperty, "DialogDangerButton");
        else dialog.MessageIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Info24;
        System.Windows.Automation.AutomationProperties.SetName(dialog.ConfirmButton, confirmText);
        dialog.CancelButton.Content = cancelText;
        dialog.CancelButton.IsDefault = true;
        dialog.CancelButton.IsCancel = true;
        dialog.CancelButton.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(dialog.CancelButton, cancelText);
        return dialog.ShowDialog() == true;
    }

    internal static (bool Accepted, bool DontAsk) ConfirmAction(string headline, string body,
        string action, bool canSuppress = false)
    {
        if (Application.Current?.MainWindow is not { IsLoaded: true, IsVisible: true } owner) return default;
        var dialog = new MessageDialog(headline, body) { Owner = owner };
        dialog.MessageIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Info24;
        dialog.ConfirmButton.Content = action;
        dialog.ConfirmButton.IsDefault = false;
        dialog.ConfirmButton.IsCancel = false;
        System.Windows.Automation.AutomationProperties.SetName(dialog.ConfirmButton, action);
        dialog.CancelButton.Content = canSuppress ? "稍后" : "取消";
        dialog.CancelButton.IsCancel = true;
        dialog.CancelButton.Visibility = Visibility.Visible;
        if (canSuppress) dialog.DontAsk.Visibility = Visibility.Visible;
        return (dialog.ShowDialog() == true, dialog.DontAsk.IsChecked == true);
    }

    /// <summary>关闭窗口时区分后台运行和真正退出；Esc 仅取消本次操作。</summary>
    public static CloseChoice ChooseWindowClose(string body)
    {
        var application = Application.Current;
        if (application == null) return CloseChoice.Cancel;
        if (!application.Dispatcher.CheckAccess())
            return application.Dispatcher.Invoke(() => ChooseWindowClose(body));
        if (application.MainWindow is not { IsLoaded: true } owner) return CloseChoice.Cancel;
        var dialog = new MessageDialog("关闭启动器", body) { Owner = owner };
        dialog.MessageIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Power24;
        dialog.ConfirmButton.Content = "关闭启动器";
        dialog.ConfirmButton.IsDefault = false;
        dialog.ConfirmButton.IsCancel = false;
        dialog.ConfirmButton.SetResourceReference(StyleProperty, "DialogDangerButton");
        System.Windows.Automation.AutomationProperties.SetName(dialog.ConfirmButton, "关闭启动器");
        dialog.CancelButton.Visibility = Visibility.Visible;
        dialog.CancelButton.IsCancel = true;
        dialog.MinimizeButton.SetResourceReference(StyleProperty, "DialogPrimaryButton");
        dialog.MinimizeButton.Visibility = Visibility.Visible;
        dialog.MinimizeButton.IsDefault = true;
        return dialog.ShowDialog() == true ? dialog._closeChoice : CloseChoice.Cancel;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (MinimizeButton.Visibility == Visibility.Visible) MinimizeButton.Focus();
        else if (CancelButton.Visibility == Visibility.Visible) CancelButton.Focus();
        else ConfirmButton.Focus();
    }

    private void DragWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try { DragMove(); }
        catch (InvalidOperationException) { }
    }

    private void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Decline(object sender, RoutedEventArgs e) => DialogResult = false;
    private void Minimize(object sender, RoutedEventArgs e)
    { _closeChoice = CloseChoice.Minimize; DialogResult = true; }
}
