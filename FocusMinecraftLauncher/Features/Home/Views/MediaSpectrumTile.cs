using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

/// <summary>同一份播放端点快照可供多个磁贴消费，各磁贴仅保存自己的平滑结果。</summary>
internal sealed class MediaSpectrumTile : TileWidget
{
    private readonly SpectrumTrace _trace;
    private readonly TextBlock _status = new()
    {
        TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(6),
        VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
    };
    private long _nextRender, _started;

    public MediaSpectrumTile(TileContext context) : base(context)
    {
        ClipToBounds = true;
        _trace = new SpectrumTrace(Tile) { Margin = new Thickness(6), IsHitTestVisible = false };
        Children.Add(_trace);
        Children.Add(_status);
    }

    protected override void Resume(CancellationToken token)
    {
        if (Context.Preview)
        {
            _status.Text = "保存后显示系统播放频谱";
            _status.Visibility = Visibility.Visible;
            return;
        }
        _started = Environment.TickCount64;
        _nextRender = 0;
        MediaLoopback.Subscribe(Receive);
    }

    protected override void Pause()
    {
        if (!Context.Preview) MediaLoopback.Unsubscribe(Receive);
        _trace.Clear();
        _status.Visibility = Visibility.Collapsed;
    }

    private void Receive(MediaSamples? samples)
    {
        if (!Active) return;
        if (samples == null)
        {
            if (Environment.TickCount64 - _started < 600) return;
            if (_status.Visibility != Visibility.Visible)
            {
                _status.Text = "系统播放设备不可用";
                _status.Visibility = Visibility.Visible;
                _trace.Clear();
            }
            return;
        }

        _status.Visibility = Visibility.Collapsed;
        var now = Environment.TickCount64;
        if (now < _nextRender) return;
        bool motion = UiMotion.Allowed(this) && Tile.Flag("motion",true);
        _nextRender = now + (motion ? TilePulse.FrameInterval : 1000);
        _trace.Update(samples, motion);
    }

    private sealed class SpectrumTrace : FrameworkElement
    {
        private readonly string _mode;
        private readonly Brush _ink;
        private readonly Pen _stroke;
        private readonly double _gain, _smoothing;
        private double[] _levels = [];

        public SpectrumTrace(HomeTile tile)
        {
            _mode = tile.Get("waveType","柱状");
            _gain = tile.Num("waveGain",100,10,500) / 100;
            _smoothing = tile.Num("waveSmooth",65,0,95) / 100;
            _ink = new SolidColorBrush(TileResources.Color(tile.Get("waveColor","#FF30A46C"), Colors.SeaGreen));
            _ink.Freeze();
            _stroke = new Pen(_ink, 1.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            _stroke.Freeze();
        }

        public void Clear()
        {
            _levels = [];
            InvalidateVisual();
        }

        public void Update(MediaSamples samples, bool motion)
        {
            var input = _mode == "波形" ? samples.Wave : samples.Bands;
            bool changed = _levels.Length != input.Length;
            if (changed) _levels = new double[input.Length];
            double retain = motion ? _smoothing : 0;
            for (int i = 0; i < input.Length; i++)
            {
                var level = Math.Clamp(input[i] * _gain, -1, 1);
                var next = retain * _levels[i] + (1 - retain) * level;
                if (Math.Abs(next) < .0001) next = 0;
                changed |= _levels[i] != next;
                _levels[i] = next;
            }
            if (changed) InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = RenderSize.Width, h = RenderSize.Height;
            if (_levels.Length == 0 || w < 4 || h < 4) return;
            if (_mode == "波形")
            {
                var geometry = new StreamGeometry();
                using (var ctx = geometry.Open())
                {
                    for (int i = 0; i < _levels.Length; i++)
                    {
                        var point = new Point(i * w / (_levels.Length - 1), h * .5 - _levels[i] * (h - 2) * .5);
                        if (i == 0) ctx.BeginFigure(point,false,false);
                        else ctx.LineTo(point,true,true);
                    }
                }
                geometry.Freeze();
                dc.DrawGeometry(null,_stroke,geometry);
                return;
            }

            var radius = Math.Min(w, h) * .5 - 1;
            var center = new Point(w * .5,h * .5);
            int count = Math.Clamp((int)((_mode == "环形" ? radius * Math.PI : w) / 4), 1, _levels.Length);
            for (int i = 0; i < count; i++)
            {
                double level = 0;
                for (int j = i * _levels.Length / count; j < (i + 1) * _levels.Length / count; j++)
                    level = Math.Max(level,_levels[j]);
                if (_mode == "环形")
                {
                    double angle = 2 * Math.PI * i / count;
                    var direction = new Vector(Math.Sin(angle), -Math.Cos(angle));
                    dc.DrawLine(_stroke,center + direction * (radius * .48),center + direction * (radius * (.48 + .52 * level)));
                }
                else
                {
                    double pitch = w / count, height = Math.Max(1, h * level);
                    dc.DrawRoundedRectangle(_ink,null,new Rect(pitch * (i + .12),h - height,pitch * .76,height),2,2);
                }
            }
        }
    }
}
