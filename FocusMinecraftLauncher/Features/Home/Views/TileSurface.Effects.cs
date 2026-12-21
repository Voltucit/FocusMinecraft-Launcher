using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed partial class TileSurface
{
    private TilePulse? _pointerFrame;
    private Point? _nextPoint;
    private TranslateTransform? _offset;
    private RadialGradientBrush? _light;
    private Border? _lightLayer;
    private bool _soundDown, _loadingSound;
    private SoundPlayer? _sound;
    private int _soundVersion;

    private void TrackPointer(object sender, MouseEventArgs e)
    {
        if (!Active || Context.Preview || !IsHitTestVisible ||
            !Tile.Flag("parallax") && !Tile.Flag("spotlight") || !Motion) return;
        _nextPoint = e.GetPosition(_clip);
        (_pointerFrame ??= new TilePulse(16, MoveLight)).Start();
    }

    // 只在指针移动时合并事件。光源在磁贴的固定裁剪区域内移动，不参与命中测试。
    private void MoveLight()
    {
        if (!Active || !IsMouseOver || Context.Preview || !Motion)
        {
            ResetPointer(false);
            return;
        }
        if (_nextPoint is not { } point)
        {
            _pointerFrame?.Stop();
            return;
        }
        _nextPoint = null;
        double width = _clip.ActualWidth, height = _clip.ActualHeight;
        if (width < 1 || height < 1) return;
        if (Tile.Flag("parallax"))
        {
            if (_offset == null) _content.RenderTransform = _offset = new TranslateTransform();
            double depth = Math.Min(Tile.Num("parallaxDepth",4,1,12), Math.Min(width,height) / 12);
            _offset.BeginAnimation(TranslateTransform.XProperty, null);
            _offset.BeginAnimation(TranslateTransform.YProperty, null);
            _offset.X = Math.Clamp(point.X * 2 / width - 1, -1, 1) * depth;
            _offset.Y = Math.Clamp(point.Y * 2 / height - 1, -1, 1) * depth;
        }
        if (!Tile.Flag("spotlight") || SystemParameters.HighContrast) return;
        if (_light == null)
        {
            _light = new RadialGradientBrush(Colors.White, Colors.Transparent) { MappingMode = BrushMappingMode.Absolute };
            _lightLayer = new Border { Background = _light, IsHitTestVisible = false, Opacity = 0 };
            _clip.Children.Add(_lightLayer);
        }
        _light.GradientOrigin = _light.Center = point;
        _light.RadiusX = _light.RadiusY = Math.Clamp(Math.Min(width,height) * 1.2, 58, 190);
        UiMotion.Move(_lightLayer!, OpacityProperty, Tile.Num("spotlightStrength",16,1,50) / 100, UiMotion.Hover);
    }

    private void ResetPointer(bool animate)
    {
        _nextPoint = null;
        _pointerFrame?.Stop();
        int duration = animate && Motion ? UiMotion.Release : 0;
        if (_offset != null)
        {
            UiMotion.Move(_offset, TranslateTransform.XProperty, 0, duration);
            UiMotion.Move(_offset, TranslateTransform.YProperty, 0, duration);
        }
        if (_lightLayer != null)
        {
            UiMotion.Move(_lightLayer, OpacityProperty, 0, duration);
            if (duration == 0)
            {
                _clip.Children.Remove(_lightLayer);
                _lightLayer = null;
                _light = null;
            }
        }
    }

    private async void PlayClick()
    {
        if (_loadingSound || !Active || Context.Preview || !IsHitTestVisible || !Tile.Flag("useSound")) return;
        var path = Tile.Get("soundPath").Trim();
        if (!TileResources.Local(path) || !path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return;
        int version = _soundVersion;
        var token = _lifetime;
        _loadingSound = true;
        try
        {
            var bytes = await TileResources.ReadAsync(path, token, false);
            if (version != _soundVersion || token.IsCancellationRequested || Context.Preview || !Active) return;
            if (!HomeSkinPackage.IsPcmWave(bytes)) throw new InvalidDataException();
            _sound?.Dispose();
            _sound = new SoundPlayer(new MemoryStream(bytes, false));
            _sound.Play();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (version == _soundVersion && Active) ToolTip = "点击音效不可用，请选择有效的 PCM WAV 文件";
        }
        finally { _loadingSound = false; }
    }

    private void ResetSound()
    {
        _soundDown = false;
        _soundVersion++;
        _sound?.Dispose();
        _sound = null;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (Active && e.Property == ThemeVisuals.MotionAllowedProperty && e.NewValue is false)
            CancelInput();
    }
}
