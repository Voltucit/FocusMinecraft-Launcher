using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed class GameServerTile : GameWidget
{
    private readonly TextBlock _title = new() { FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _description = new() { FontSize = 12 };
    private readonly TextBlock _stats = new() { FontSize = 12 };
    private readonly Image _icon = new() { Width = 42, Height = 42, Margin = new Thickness(0, 0, 10, 0) };
    private readonly Wpf.Ui.Controls.Button? _refresh;
    private readonly SemaphoreSlim _request = new(0, 1);
    private readonly string _host;
    private readonly int _port;
    private readonly string _address;

    internal GameServerTile(TileContext context) : base(context)
    {
        _host = Tile.Get("server").Trim().Trim('[', ']');
        _port = Tile.Int("port", 25565, 1, 65535);
        _address = _host.Contains(':') ? $"[{_host}]:{_port}" : $"{_host}:{_port}";
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var label in new[] { _title, _description, _stats })
        {
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            TileTypography.Apply(label, Tile, label == _stats ? "value" : "body");
            stack.Children.Insert(label == _stats && Tile.Flag("valueFirst") ? 0 : stack.Children.Count,label);
        }
        var panel = new DockPanel { Margin = new Thickness(8, 3, 8, 3) };
        if (Tile.Flag("showButtons", true))
        {
            var label = new TextBlock { Text = "刷新", VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
            TileTypography.Apply(label, Tile, "button");
            _refresh = ButtonFor(label, "刷新服务器状态", () =>
            {
                if (_request.CurrentCount == 0) _request.Release();
            });
            _refresh.MinWidth = 44;
            _refresh.VerticalAlignment = VerticalAlignment.Center;
            _refresh.IsEnabled = false;
            DockPanel.SetDock(_refresh, Tile.Flag("buttonFirst") ? Dock.Left : Dock.Right);
            panel.Children.Add(_refresh);
        }
        panel.Children.Add(_icon);
        panel.Children.Add(stack);
        Children.Add(panel);
        SizeChanged += (_, _) => Fit();
    }

    protected override void Resume(CancellationToken token)
    {
        if (_host.Length is 0 or > 255 || Uri.CheckHostName(_host) == UriHostNameType.Unknown)
        {
            Unavailable("请填写服务器主机名或 IP，端口单独设置");
            return;
        }
        Show(null, Context.Preview ? "保存后查询状态" : "正在查询");
        if (!Context.Preview) _ = RefreshAsync(token);
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        var delay = TimeSpan.FromSeconds(Tile.Int("pingSeconds", 60, 15, 3600));
        try
        {
            bool manual = false;
            while (!token.IsCancellationRequested)
            {
                if (_refresh != null) _refresh.IsEnabled = false;
                var reply = await JavaStatus.ReadAsync(_host, _port, manual, token);
                if (token.IsCancellationRequested) return;
                Show(reply, "未收到响应");
                if (_refresh != null) _refresh.IsEnabled = true;
                manual = await _request.WaitAsync(delay, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) Show(null, "服务器信息不可用"); }
    }

    private void Show(JavaStatus? status, string message)
    {
        _title.Text = _address;
        _description.Text = Tile.Flag("motd", true) ? status?.Description ?? "" : "";
        _icon.Source = Tile.Flag("serverIcon", true) ? status?.Icon : null;
        if (status == null) _stats.Text = message;
        else
        {
            var items = new List<string>();
            if (Tile.Flag("online", true)) items.Add(status.Players);
            if (Tile.Flag("ping", true)) items.Add(status.Latency is double ms ? $"{ms:0} ms" : "延迟不可用");
            _stats.Text = items.Count > 0 ? string.Join("   ", items) : "在线";
        }
        ToolTip = string.Join("\n", new[] { _title.Text, _description.Text, _stats.Text }.Where(s => s.Length != 0));
        Fit();
    }

    private void Fit()
    {
        if (_refresh != null) _refresh.Visibility = ActualWidth >= 160 ? Visibility.Visible : Visibility.Collapsed;
        _icon.Visibility = _icon.Source != null && ActualWidth >= (_refresh == null ? 158 : 222) && ActualHeight >= 48
            ? Visibility.Visible : Visibility.Collapsed;
        bool stats = Tile.Flag("showValue", true);
        bool heading = !stats || ActualHeight >= (_title.FontSize + _stats.FontSize) * 1.5 + 6;
        _title.Visibility = heading ? Visibility.Visible : Visibility.Collapsed;
        _stats.Visibility = stats ? Visibility.Visible : Visibility.Collapsed;
        var room = ActualHeight - 6 - (heading ? _title.FontSize * 1.5 : 0) - (stats ? _stats.FontSize * 1.5 : 0);
        _description.Visibility = room >= _description.FontSize * 1.5 && _description.Text.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        _description.MaxHeight = Math.Max(0, room);
        _description.TextWrapping = room >= _description.FontSize * 3 ? TextWrapping.Wrap : TextWrapping.NoWrap;
    }
}

// Java 版 Server List Ping。仅发送握手、状态和回显包，不传输账号、令牌或玩家档案。
internal sealed record JavaStatus(string Description, string Players, BitmapSource? Icon, double? Latency)
{
    private static readonly SemaphoreSlim Slots = new(4);
    private static readonly Dictionary<(string Host, int Port), (JavaStatus Reply, long Time)> Cache = [];

    public static async Task<JavaStatus?> ReadAsync(string host, int port, bool manual, CancellationToken token)
    {
        var key = (host.ToLowerInvariant(), port);
        await Slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (Cache)
                if (!manual && Cache.TryGetValue(key, out var hit) && Environment.TickCount64 - hit.Time < 8000) return hit.Reply;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var result = await QueryAsync(host, port, timeout.Token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    lock (Cache)
                    {
                        if (Cache.Count >= 32) Cache.Remove(Cache.MinBy(e => e.Value.Time).Key);
                        Cache[key] = (result, Environment.TickCount64);
                    }
                    return result;
                }
                catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    if (attempt == 0) await Task.Delay(600, token).ConfigureAwait(false);
                }
                catch (Exception) { return null; }
            }
            return null;
        }
        finally { Slots.Release(); }
    }

    private static async Task<JavaStatus> QueryAsync(string host, int port, CancellationToken token)
    {
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(host, port, token).ConfigureAwait(false);
        using var stream = client.GetStream();
        using var packet = new MemoryStream();
        byte[] server = Encoding.UTF8.GetBytes(host);
        int encodedLength = server.Length < 128 ? 1 : 2;
        WriteVarInt(packet, 1 + 5 + encodedLength + server.Length + 2 + 1);
        packet.WriteByte(0);
        WriteVarInt(packet, -1);
        WriteVarInt(packet, server.Length);
        packet.Write(server);
        packet.WriteByte((byte)(port >> 8));
        packet.WriteByte((byte)(port & 255));
        packet.WriteByte(1);
        packet.WriteByte(1);
        packet.WriteByte(0);
        await stream.WriteAsync(packet.ToArray(), token).ConfigureAwait(false);
        // 连续发送状态请求和 Ping，兼容收到 Ping 后才回包的服务端。
        byte[] ping = new byte[10];
        ping[0] = 9;
        ping[1] = 1;
        long start = Stopwatch.GetTimestamp();
        BinaryPrimitives.WriteInt64BigEndian(ping.AsSpan(2), start);
        await stream.WriteAsync(ping, token).ConfigureAwait(false);
        int length = await ReadVarIntAsync(stream, token).ConfigureAwait(false);
        if (length is < 3 or > 131072) throw new InvalidDataException();
        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        if (payload[0] != 0) throw new InvalidDataException();
        using var body = new MemoryStream(payload, false) { Position = 1 };
        int size = await ReadVarIntAsync(body, token).ConfigureAwait(false);
        if (size != length - body.Position) throw new InvalidDataException();

        double? latency = null;
        using (var echo = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            echo.CancelAfter(1500);
            try
            {
                byte[] pong = new byte[10];
                await stream.ReadExactlyAsync(pong, echo.Token).ConfigureAwait(false);
                if (pong.AsSpan().SequenceEqual(ping)) latency = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }

        using var document = JsonDocument.Parse(payload.AsMemory((int)body.Position, size), new JsonDocumentOptions { MaxDepth = 24 });
        var root = document.RootElement;
        string description = root.TryGetProperty("description", out var motd) ? PlainText(motd) : "";
        var players = "人数不可用";
        if (root.TryGetProperty("players", out var counts) && counts.ValueKind == JsonValueKind.Object &&
            counts.TryGetProperty("online", out var online) && online.ValueKind == JsonValueKind.Number &&
            online.TryGetInt32(out int n) && n >= 0)
        {
            players = counts.TryGetProperty("max", out var max) && max.ValueKind == JsonValueKind.Number &&
                max.TryGetInt32(out int limit) && limit >= 0 ? $"{n}/{limit} 人在线" : $"{n} 人在线";
        }
        var icon = root.TryGetProperty("favicon", out var data) && data.ValueKind == JsonValueKind.String
            ? DecodeIcon(data.GetString()) : null;
        return new(description, players, icon, latency);
    }

    private static string PlainText(JsonElement element)
    {
        var text = new StringBuilder();
        void Append(JsonElement part)
        {
            if (text.Length >= 512) return;
            switch (part.ValueKind)
            {
                case JsonValueKind.String:
                    var value = part.GetString()!;
                    for (int i = 0; i < value.Length && text.Length < 512; i++)
                    {
                        if (value[i] == '§') { i++; continue; }
                        text.Append(char.IsControl(value[i]) ? ' ' : value[i]);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in part.EnumerateArray()) Append(item);
                    break;
                case JsonValueKind.Object:
                    if (part.TryGetProperty("text", out var label)) Append(label);
                    if (part.TryGetProperty("extra", out var extra)) Append(extra);
                    break;
            }
        }
        Append(element);
        return text.ToString().Trim();
    }

    private static BitmapSource? DecodeIcon(string? src)
    {
        const string prefix = "data:image/png;base64,";
        if (src is not { Length: <= 65536 } || !src.StartsWith(prefix, StringComparison.Ordinal)) return null;
        try
        {
            byte[] png = Convert.FromBase64String(src[prefix.Length..]);
            if (png.Length < 24 || BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) != 64 ||
                BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) != 64) return null;
            using var stream = new MemoryStream(png, false);
            var bitmap = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception) { return null; }
    }

    private static void WriteVarInt(Stream stream, int number)
    {
        uint n = unchecked((uint)number);
        do
        {
            uint part = n & 127;
            n >>= 7;
            stream.WriteByte((byte)(n > 0 ? part | 128 : part));
        } while (n > 0);
    }

    private static async ValueTask<int> ReadVarIntAsync(Stream stream, CancellationToken token)
    {
        int value = 0;
        byte[] b = new byte[1];
        for (int shift = 0; shift < 35; shift += 7)
        {
            await stream.ReadExactlyAsync(b, token).ConfigureAwait(false);
            if (shift == 28 && b[0] > 7) throw new InvalidDataException();
            value |= (b[0] & 127) << shift;
            if (b[0] < 128) return value;
        }
        throw new InvalidDataException();
    }
}
