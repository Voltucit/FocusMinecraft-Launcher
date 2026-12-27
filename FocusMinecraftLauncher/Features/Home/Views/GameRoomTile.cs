using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FocusMinecraftLauncher.Features.Multiplayer.Services;
using FocusMinecraftLauncher.Features.Multiplayer.ViewModels;
using FocusMinecraftLauncher.Navigation;
using FluentButton = Wpf.Ui.Controls.Button;

namespace FocusMinecraftLauncher
{
    public partial class MainWindow
    {
        // 调用原联机页上的命令，邀请内容与建房设置只在联机页输入，不进入主页配置。
        internal void OpenRoomFromTile(bool join)
        {
            NavigateTo(MainPage.Multiplayer);
            if (CachedRoomView is not { } room) return;
            if (room.HasRoom) room.ReturnToRoom.Execute(null);
            else if (room.CanEditRoom)
            {
                room.ReturnToLobby.Execute(null);
                room.SelectedTab = join ? 1 : 0;
            }
        }

        internal MultiplayerViewModel? CachedRoomView =>
            _pages.GetValueOrDefault(MainPage.Multiplayer)?.DataContext as MultiplayerViewModel;
    }
}

namespace FocusMinecraftLauncher.Features.Home.Views
{
    internal sealed class GameRoomTile : GameWidget
    {
        private readonly MultiplayerService _service = ((App)Application.Current).Multiplayer;
        private readonly TextBlock _status = new() { TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly UniformGrid _buttons = new() { Rows = 1 };
        private readonly FluentButton _first;
        private readonly FluentButton _second;

        internal GameRoomTile(TileContext context) : base(context)
        {
            _first = ActionButton(() => (Window.GetWindow(this) as MainWindow)?.OpenRoomFromTile(false));
            _second = ActionButton(() =>
            {
                if (Window.GetWindow(this) is not MainWindow window) return;
                if (!_service.HasSession) window.OpenRoomFromTile(true);
                else if (window.CachedRoomView is { } room)
                {
                    if (_service.IsHosting) room.CopyInvitation.Execute(null);
                    else room.EndRoom.Execute(null);
                    if (Active && room.Notice.Length > 0) Home.Session.NotifyTask(room.Notice, false);
                }
            });
            _buttons.Children.Add(_first);
            _buttons.Children.Add(_second);
            TileTypography.Apply(_status, Tile, "value");
            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4) };
            content.Children.Add(_status);
            if (Tile.Flag("showButtons", true)) content.Children.Insert(Tile.Flag("buttonFirst") ? 0 : 1,_buttons);
            Children.Add(content);
            SizeChanged += (_, _) => Fit();
        }

        private FluentButton ActionButton(Action click)
        {
            var button = new FluentButton
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 30, MinWidth = 0,
                Padding = new Thickness(4, 3, 4, 3), Margin = new Thickness(2)
            };
            button.SetResourceReference(StyleProperty, "QuietButton");
            button.Click += (_, _) => { if (Interactive) click(); };
            return button;
        }

        private void Fit()
        {
            bool narrow = ActualWidth < 156;
            _buttons.Rows = narrow && ActualHeight >= 84 ? 2 : 1;
            _second.Visibility = narrow && _buttons.Rows == 1 ? Visibility.Collapsed : Visibility.Visible;
            bool showStatus = Tile.Flag("showValue", true) && (!Tile.Flag("showButtons", true) ||
                ActualHeight >= 30 + 35 * _buttons.Rows);
            _status.Visibility = showStatus ? Visibility.Visible : Visibility.Collapsed;
        }

        protected override void Resume(CancellationToken token)
        {
            _service.PropertyChanged += Update;
            Update(null, new(null));
        }

        private void Update(object? sender, PropertyChangedEventArgs e)
        {
            var state = _service.Snapshot;
            string text = state.Error.Length > 0 ? state.Error : _service.IsStopping ? "正在退出联机"
                : _service.IsBusy && !_service.HasSession ? _service.ComponentStatus
                : _service.HasSession && state.Ready ? _service.RoomTitle : state.Status;
            if (_service.HasSession && Tile.Flag("roomCount", true)) text += $"  {state.Members.Length} 人";
            _status.Text = text;
            ToolTip = text;
            void Caption(FluentButton button, string text)
            {
                if (button.Content is TextBlock old && old.Text == text) return;
                var label = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis };
                TileTypography.Apply(label,Tile,"button");
                button.Content = label;
            }
            Caption(_first, _service.HasRoom ? (_service.HasSession ? "进入房间" : "查看进度")
                : _service.HasActivity ? "联机大厅" : "创建房间");
            Caption(_second,!_service.HasSession ? "加入房间" : _service.IsHosting ? (_service.IsEasyTier ? "复制邀请" : "复制房间码") : "退出房间");
            _second.IsEnabled = _service.CanStart || _service.HasSession && !_service.IsStopping &&
                (!_service.IsHosting || (_service.IsEasyTier || state.Ready) && !string.IsNullOrEmpty(state.Invitation));
            Fit();
        }

        protected override void Pause() => _service.PropertyChanged -= Update;
    }
}
