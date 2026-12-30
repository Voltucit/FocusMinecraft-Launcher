using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FocusMinecraftLauncher.Infrastructure.Authentication;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Presentation.Dialogs;

/// <summary>添加账号时的类型与输入，由调用方决定如何真正登录。</summary>
public sealed record AccountRequest(AccountTypeDialog.Choice Kind, string Name, string Server, string Login, string Password, Guid OfflineUuid = default);

/// <summary>添加账号的小向导：类型与表单都在同一个框内完成。</summary>
public partial class AccountTypeDialog : Window
{
    public enum Choice { Microsoft, Offline, Yggdrasil, LittleSkin }

    private static readonly string[] Presets = ["LittleSkin", "自定义"];

    private Choice _choice = Choice.Microsoft;

    private readonly Preview.PreviewSession _session;

    private AccountTypeDialog(Preview.PreviewSession session)
    {
        _session = session;
        InitializeComponent();
        UiMotion.PrepareDialog(this);
        BrowserLogin.IsEnabled = LittleSkinLoginService.IsConfigured;
        BrowserLogin.IsChecked = BrowserLogin.IsEnabled;
        PasswordLogin.IsChecked = !BrowserLogin.IsEnabled;
        BrowserLogin.Checked += (_, _) => UpdateExternalForm();
        PasswordLogin.Checked += (_, _) => UpdateExternalForm();
        ServerPreset.ItemsSource = Presets;
        ServerPreset.SelectedIndex = 0;
        ServerPreset.SelectionChanged += (_, _) =>
        {
            AccountBox.Clear();
            PasswordInput.Clear();
            UpdateExternalForm();
        };
    }

    /// <summary>显示向导；取消或关闭时返回 null。</summary>
    public static AccountRequest? Ask(Preview.PreviewSession session)
    {
        if (!Application.Current.Dispatcher.CheckAccess())
            return Application.Current.Dispatcher.Invoke(() => Ask(session));

        if (Application.Current.MainWindow is not { IsLoaded: true } owner) return null;

        var dialog = new AccountTypeDialog(session) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Request : null;
    }

    public AccountRequest? Request { get; private set; }

    private void PickType(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border card || card.Tag is not string tag) return;
        // 外框的拖拽会抢走鼠标抬起事件，这里在按下时直接选中并截断冒泡。
        e.Handled = true;
        if (Enum.TryParse<Choice>(tag, out var choice)) Select(choice);
    }

    /// <summary>键盘操作：卡片获得焦点后按 Enter 或空格选中。</summary>
    private void PickTypeKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)) return;
        if (sender is not Border card || card.Tag is not string tag) return;
        e.Handled = true;
        if (Enum.TryParse<Choice>(tag, out var choice)) Select(choice);
    }

    /// <summary>切到某个类型的表单；返回后仍可再次选择。</summary>
    public void Select(Choice choice)
    {
        _choice = choice == Choice.LittleSkin ? Choice.Yggdrasil : choice;
        MicrosoftCard.Style = (Style)FindResource(_choice == Choice.Microsoft ? "TypeCardSelected" : "TypeCard");
        OfflineCard.Style = (Style)FindResource(_choice == Choice.Offline ? "TypeCardSelected" : "TypeCard");
        YggdrasilCard.Style = (Style)FindResource(_choice == Choice.Yggdrasil ? "TypeCardSelected" : "TypeCard");

        TypeStep.Visibility = Visibility.Collapsed;
        FormStep.Visibility = Visibility.Visible;
        if (IsLoaded) UiMotion.Arrive(FormStep, 8);
        BackButton.Visibility = Visibility.Visible;
        ContinueButton.Visibility = Visibility.Visible;
        ErrorText.Visibility = Visibility.Collapsed;

        OfflineForm.Visibility = _choice == Choice.Offline ? Visibility.Visible : Visibility.Collapsed;
        YggdrasilForm.Visibility = _choice == Choice.Yggdrasil ? Visibility.Visible : Visibility.Collapsed;
        MicrosoftForm.Visibility = _choice == Choice.Microsoft ? Visibility.Visible : Visibility.Collapsed;

        Subtitle.Text = _choice switch
        {
            Choice.Offline => "UUID 留空时由启动器自动生成。",
            Choice.Yggdrasil => "选择外置账号的验证服务。",
            _ => "确认在浏览器中完成登录。"
        };
        ContinueButton.Content = _choice == Choice.Offline ? "添加" : "继续";

        switch (_choice)
        {
            case Choice.Offline: NameBox.Focus(); break;
            case Choice.Yggdrasil:
                UpdateExternalForm();
                if (UseBrowser) ContinueButton.Focus();
                else if (IsLittleSkin) AccountBox.Focus();
                else ServerBox.Focus();
                break;
            default: ContinueButton.Focus(); break;
        }
    }

    private void GoBack(object sender, RoutedEventArgs e)
    {
        FormStep.Visibility = Visibility.Collapsed;
        TypeStep.Visibility = Visibility.Visible;
        UiMotion.Arrive(TypeStep, -8);
        BackButton.Visibility = Visibility.Collapsed;
        ErrorText.Visibility = Visibility.Collapsed;
        Subtitle.Text = "选择账号类型。";
        ContinueButton.Visibility = Visibility.Collapsed;
        PasswordInput.Clear();
        MicrosoftCard.Style = (Style)FindResource("TypeCard");
        OfflineCard.Style = (Style)FindResource("TypeCard");
        YggdrasilCard.Style = (Style)FindResource("TypeCard");
        var previous = _choice switch
        {
            Choice.Offline => OfflineCard,
            Choice.Yggdrasil => YggdrasilCard,
            _ => MicrosoftCard
        };
        previous.Focus();
    }

    private void Continue(object sender, RoutedEventArgs e)
    {
        switch (_choice)
        {
            case Choice.Yggdrasil when UseBrowser:
                Request = new AccountRequest(Choice.LittleSkin, "", "", "", "");
                DialogResult = true;
                return;
            case Choice.Offline:
                {
                    var name = NameBox.Text.Trim();
                    var error = _session.ValidateOfflineProfile(name, OfflineUuidBox.Text, out var uuid);
                    if (error.Length > 0) { Fail(error); return; }
                    Request = new AccountRequest(Choice.Offline, name, "", "", "", uuid);
                    DialogResult = true;
                    return;
                }
            case Choice.Yggdrasil:
                {
                    var server = IsLittleSkin ? YggdrasilSessionService.LittleSkin : ServerBox.Text;
                    if (!YggdrasilSessionService.TryNormalize(server, out var address, out var addressError))
                    {
                        Fail(addressError);
                        return;
                    }
                    var login = AccountBox.Text.Trim();
                    if (login.Length == 0) { Fail("请填写账号。"); return; }
                    if (PasswordInput.Password.Length == 0) { Fail("请填写密码。"); return; }
                    Request = new AccountRequest(Choice.Yggdrasil, "", address, login, PasswordInput.Password);
                    DialogResult = true;
                    return;
                }
            case Choice.Microsoft:
                Request = new AccountRequest(Choice.Microsoft, "", "", "", "");
                DialogResult = true;
                return;
        }
    }

    private bool IsLittleSkin => ServerPreset.SelectedIndex == 0;
    private bool UseBrowser => IsLittleSkin && LittleSkinLoginService.IsConfigured && BrowserLogin.IsChecked == true;

    private void UpdateExternalForm()
    {
        ErrorText.Visibility = Visibility.Collapsed;
        CustomServer.Visibility = IsLittleSkin ? Visibility.Collapsed : Visibility.Visible;
        LittleSkinMethods.Visibility = IsLittleSkin ? Visibility.Visible : Visibility.Collapsed;
        Credentials.Visibility = UseBrowser ? Visibility.Collapsed : Visibility.Visible;
        BrowserHint.Visibility = IsLittleSkin && (UseBrowser || !LittleSkinLoginService.IsConfigured)
            ? Visibility.Visible : Visibility.Collapsed;
        BrowserHint.Text = UseBrowser
            ? "在浏览器中授权后，回到启动器选择游戏角色。"
            : "当前版本暂未开放 LittleSkin 浏览器授权。";
        if (UseBrowser) PasswordInput.Clear();
        ContinueButton.Content = UseBrowser ? "打开浏览器" : "登录";
    }

    private void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void Decline(object sender, RoutedEventArgs e) => DialogResult = false;

    private void DragWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch (InvalidOperationException) { }
    }
}
