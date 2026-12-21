using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Home.Models;
using Drawing = System.Drawing;
using Imaging = System.Drawing.Imaging;

namespace FocusMinecraftLauncher.Features.Home.Views;

/// <summary>图片与 GIF 共用同一个裁剪窗口。动图只将当前帧写入 WPF。</summary>
public sealed class HomeTileImage : Border
{
    private readonly ImageBrush _brush = new() { ViewboxUnits = BrushMappingMode.RelativeToBoundingBox };

    public HomeTileImage() => Background = _brush;

    internal void Configure(HomeTile tile)
    {
        if (tile.Kind == HomeTileKind.Pet)
        {
            _brush.Stretch = Stretch.Uniform;
            Sprite(tile, 0);
            return;
        }
        _brush.Stretch = MediaPresentation.Fill(tile);
        var x = tile.Num("cropLeft", 0, 0, 99) / 100;
        var y = tile.Num("cropTop", 0, 0, 99) / 100;
        _brush.Viewbox = new Rect(x, y, Math.Min(1 - x, tile.Num("cropWidth", 100, 1, 100) / 100),
            Math.Min(1 - y, tile.Num("cropHeight", 100, 1, 100) / 100));
        var scale = tile.Num("mediaZoom", 100, 10, 400) / 100;
        _brush.RelativeTransform = new TransformGroup
        {
            Children =
            {
                new ScaleTransform(tile.Flag("flipX") ? -scale : scale, tile.Flag("flipY") ? -scale : scale, .5, .5),
                new RotateTransform(tile.Num("mediaAngle", 0, -180, 180), .5, .5)
            }
        };
    }

    internal void Sprite(HomeTile tile, int index)
    {
        int columns = tile.Int("petFrames", 1, 1, 64);
        int rows = tile.Int("petRows", 1, 1, 64);
        var row = tile.Int("petRow", 1, 1, rows) - 1;
        _brush.Viewbox = new Rect((index % columns) / (double)columns, (double)row / rows, 1d / columns, 1d / rows);
    }

    internal bool HasImage => _brush.ImageSource != null;

    internal void Present(BitmapSource? source) => _brush.ImageSource = source;

    internal async Task PlayAsync(byte[] bytes, int edge, bool loop, double speed, CancellationToken token)
    {
        using var input = new MemoryStream(bytes, writable: false);
        if (bytes.Length < 13 || !bytes.AsSpan(0, 3).SequenceEqual("GIF"u8) ||
            (long)BitConverter.ToUInt16(bytes, 6) * BitConverter.ToUInt16(bytes, 8) > 16_777_216)
            throw new InvalidDataException();
        using var image = Drawing.Image.FromStream(input);
        var dimension = Imaging.FrameDimension.Time;
        int count = image.FrameDimensionsList.Contains(dimension.Guid) ? image.GetFrameCount(dimension) : 1;
        var delays = count > 1 && image.PropertyIdList.Contains(0x5100) ? image.GetPropertyItem(0x5100)?.Value : null;
        double scale = Math.Min(1d, (double)edge / Math.Max(image.Width, image.Height));
        int width = Math.Max(1, (int)(image.Width * scale)), height = Math.Max(1, (int)(image.Height * scale));
        var area = new Drawing.Rectangle(0, 0, width, height);
        const Imaging.PixelFormat format = Imaging.PixelFormat.Format32bppPArgb;
        using var buffer = new Drawing.Bitmap(width, height, format);
        using var graphics = Drawing.Graphics.FromImage(buffer);
        graphics.CompositingMode = Drawing.Drawing2D.CompositingMode.SourceCopy;
        WriteableBitmap? output = null;
        // 低帧率时按时间跳过中间帧，仍按动画的原始时长循环。
        int i = 0;
        double carry = 0;
        while (!token.IsCancellationRequested)
        {
            long start = Stopwatch.GetTimestamp();
            if (count > 1) image.SelectActiveFrame(dimension, i);
            graphics.DrawImage(image, area);
            graphics.Flush();
            var pixels = buffer.LockBits(area, Imaging.ImageLockMode.ReadOnly, format);
            try
            {
                // 等界面取走这一帧，再合成下一帧。避免窗口繁忙时堆积回调。
                await Dispatcher.InvokeAsync(() =>
                {
                    if (output == null)
                    {
                        output = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
                        Present(output);
                    }
                    output.WritePixels(new Int32Rect(0, 0, width, height), pixels.Scan0, pixels.Stride * height, pixels.Stride);
                }, DispatcherPriority.Background, token);
            }
            finally { buffer.UnlockBits(pixels); }

            if (count <= 1 || (!loop && i == count - 1)) return;
            double frameTime = 0;
            var minimum = TilePulse.FrameInterval;
            do
            {
                int delay = delays != null && delays.Length >= (i + 1) * 4 ? BitConverter.ToInt32(delays, i * 4) : 10;
                frameTime += Math.Max(20, (delay is > 0 and <= 65535 ? delay * 10 : 100) / speed);
                i = (i + 1) % count;
            } while (frameTime <= carry && (loop || i != count - 1));
            double ms = Math.Max(minimum, frameTime - carry);
            carry = Math.Max(0, carry + ms - frameTime);
            await Task.Delay(Math.Max(1, (int)Math.Ceiling(ms - Stopwatch.GetElapsedTime(start).TotalMilliseconds)), token);
        }
    }
}
