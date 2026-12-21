using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace FocusMinecraftLauncher.Presentation.Tray;

/// <summary>Windows 托盘入口；复用现有标志，生命周期跟随主窗口，不另建后台进程。</summary>
internal sealed class LauncherTrayIcon : IDisposable
{
    private readonly Window _owner;
    private readonly Action _restore, _close;
    private readonly Func<bool> _tryHidePanel;
    private readonly Action<TrayAnchor> _showPanel;
    private readonly DispatcherTimer _singleClickTimer;
    private TrayAnchor _anchor;
    private long _doubleClickDeadline;
    private Drawing.Rectangle _doubleClickArea;
    private bool _leftButtonDown, _doubleClick;
    public bool IsContextMenuOpen { get; private set; }
    public bool HasPendingInteraction => IsContextMenuOpen || _singleClickTimer.IsEnabled
        || _leftButtonDown && (Forms.Control.MouseButtons & Forms.MouseButtons.Left) != 0;
    private readonly Drawing.Icon _icon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly TrayMenuRenderer _menuRenderer = new();
    private readonly Drawing.Font _menuFont = new("Microsoft YaHei UI", 10f, Drawing.FontStyle.Regular, Drawing.GraphicsUnit.Point);
    private readonly Forms.NotifyIcon _notifyIcon;
    private bool _disposed;

    public LauncherTrayIcon(Window owner, Func<bool> tryHidePanel, Action restore, Action<TrayAnchor> showPanel, Action close)
    {
        _owner = owner; _restore = restore; _close = close;
        _tryHidePanel = tryHidePanel; _showPanel = showPanel;
        _anchor = TrayPositioner.CursorAnchor();
        _singleClickTimer = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher);
        _singleClickTimer.Tick += SingleClick;
        _icon = CreateIcon(owner);
        _menu = new Forms.ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = false, Renderer = _menuRenderer, Font = _menuFont };
        _menu.Items.Add("打开完整启动器", null, (_, _) => Dispatch(_restore)).Tag = TrayMenuGlyph.FullWindow;
        _menu.Items.Add("显示精简面板", null, (_, _) => Dispatch(() => _showPanel(_anchor))).Tag = TrayMenuGlyph.Panel;
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("退出 FMLauncher", null, (_, _) => Dispatch(_close)).Tag = TrayMenuGlyph.Exit;
        _menu.Opening += MenuOpening;
        _menu.Closed += MenuClosed;
        _menu.SizeChanged += MenuSizeChanged;
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _icon, Text = "FMLauncher", ContextMenuStrip = _menu
        };
        _notifyIcon.MouseDown += MouseDown;
        _notifyIcon.MouseUp += MouseUp;
        _notifyIcon.MouseClick += MouseClick;
        _notifyIcon.MouseDoubleClick += DoubleClick;
    }

    public void Show() { if (!_disposed) _notifyIcon.Visible = true; }
    public void Hide()
    {
        if (_disposed) return;
        _singleClickTimer.Stop();
        _leftButtonDown = _doubleClick = false;
        _menu.Close();
        IsContextMenuOpen = false;
        _notifyIcon.Visible = false;
    }

    private void MouseDown(object? sender, Forms.MouseEventArgs e)
    {
        _anchor = TrayPositioner.CursorAnchor();
        _singleClickTimer.Stop();
        if (e.Button != Forms.MouseButtons.Left) return;
        _leftButtonDown = true;
        if (e.Clicks != 1) return;
        _doubleClick = false;
        _doubleClickDeadline = Environment.TickCount64 + Forms.SystemInformation.DoubleClickTime;
        var size = Forms.SystemInformation.DoubleClickSize;
        _doubleClickArea = new Drawing.Rectangle(_anchor.X - size.Width / 2, _anchor.Y - size.Height / 2, size.Width, size.Height);
    }
    private void MouseUp(object? sender, Forms.MouseEventArgs e)
    { if (e.Button == Forms.MouseButtons.Left) _leftButtonDown = false; }
    private void MouseClick(object? sender, Forms.MouseEventArgs e)
    {
        if (_disposed || !_notifyIcon.Visible || e.Button != Forms.MouseButtons.Left || _doubleClick) return;
        // 单击收起与双击恢复都需要先隐藏面板，无须等到手势结束。
        if (_tryHidePanel()) return;
        // 从第一次按下开始计时。指针已移向面板时提前响应，留在原处时尊重系统双击设置。
        _singleClickTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_doubleClickDeadline - Environment.TickCount64, 1, 80));
        _singleClickTimer.Start();
    }
    private void SingleClick(object? sender, EventArgs e)
    {
        _singleClickTimer.Stop();
        if (_disposed || !_notifyIcon.Visible || _doubleClick || IsContextMenuOpen || _owner.Dispatcher.HasShutdownStarted) return;
        if (Forms.Control.MouseButtons != Forms.MouseButtons.None) return;
        var remaining = _doubleClickDeadline - Environment.TickCount64;
        if (remaining > 0 && _doubleClickArea.Contains(Forms.Cursor.Position))
        {
            _singleClickTimer.Interval = TimeSpan.FromMilliseconds(Math.Min(remaining, 40));
            _singleClickTimer.Start();
            return;
        }
        _showPanel(_anchor);
    }
    private void DoubleClick(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button != Forms.MouseButtons.Left) return;
        _singleClickTimer.Stop();
        _doubleClick = true;
        Dispatch(_restore);
    }
    private void MenuOpening(object? sender, CancelEventArgs e)
    {
        _singleClickTimer.Stop(); _anchor = TrayPositioner.CursorAnchor();
        _menuRenderer.ApplyTheme(_owner, _menu);
        IsContextMenuOpen = true;
    }
    private void MenuSizeChanged(object? sender, EventArgs e) => _menuRenderer.UpdateRegion(_menu);
    private void MenuClosed(object? sender, Forms.ToolStripDropDownClosedEventArgs e) => IsContextMenuOpen = false;

    private void Dispatch(Action action)
    {
        if (_disposed || _owner.Dispatcher.HasShutdownStarted) return;
        _owner.Dispatcher.BeginInvoke(new Action(() => { if (!_disposed) action(); }));
    }

    private static Drawing.Icon CreateIcon(Window owner)
    {
        var image = (ImageSource)owner.FindResource("LauncherIcon");
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var context = visual.RenderOpen())
            context.DrawImage(image, new Rect(0, 0, 32, 32));
        var bitmap = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream(); encoder.Save(stream); stream.Position = 0;
        using var drawingBitmap = new Drawing.Bitmap(stream);
        var handle = drawingBitmap.GetHicon();
        try
        {
            using var borrowed = Drawing.Icon.FromHandle(handle);
            return (Drawing.Icon)borrowed.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _singleClickTimer.Stop(); _singleClickTimer.Tick -= SingleClick;
        _notifyIcon.MouseDown -= MouseDown;
        _notifyIcon.MouseUp -= MouseUp;
        _notifyIcon.MouseClick -= MouseClick;
        _notifyIcon.MouseDoubleClick -= DoubleClick;
        _menu.Opening -= MenuOpening; _menu.Closed -= MenuClosed;
        _menu.SizeChanged -= MenuSizeChanged;
        var region = _menu.Region; _menu.Region = null; region?.Dispose();
        _notifyIcon.Dispose(); _menu.Dispose(); _menuFont.Dispose(); _icon.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
