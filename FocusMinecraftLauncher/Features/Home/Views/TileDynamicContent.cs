using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal static class TileCondition
{
    public static bool Enabled(HomeTile tile) => tile.Flag("whenClock") ||
        tile.Get("whenGame") is "游戏运行时" or "游戏未运行时" ||
        tile.Get("whenLogin") is "已登录" or "未登录" or "离线账号";

    public static bool Matches(TileContext context)
    {
        if (context.Preview) return true;
        var tile = context.Tile;
        var session = context.Home.Session;
        bool running = session.LaunchTask?.IsRunningGame == true;
        if (tile.Get("whenGame") == (running ? "游戏未运行时" : "游戏运行时")) return false;

        var account = session.CurrentAccount;
        string login = account switch
        {
            { IsOnline: false } => "离线账号",
            { IsValid: true, IsRestoring: false } => "已登录",
            _ => "未登录"
        };
        if (tile.Get("whenLogin", "不限") is "已登录" or "未登录" or "离线账号" && tile.Get("whenLogin") != login)
            return false;
        if (!tile.Flag("whenClock")) return true;

        // 按本地时间计算，含开始、不含结束。相同起止时间表示全天。
        int start = tile.Int("fromHour", 8, 0, 23);
        int end = tile.Int("untilHour", 18, 0, 24);
        int hour = DateTime.Now.Hour;
        return start < end ? hour >= start && hour < end : hour >= start || hour < end;
    }
}

/// <summary>只替换已知占位符，数据始终作为纯文字显示，不解释表达式或嵌套变量。</summary>
internal sealed class DynamicNote : TileWidget
{
    private static readonly Regex Token = new(@"\{(?:player\.name|game\.(?:instance|version|playtime|today|lastPlayed)|date|time)\}",
        RegexOptions.CultureInvariant);
    private readonly bool _player, _game, _play, _date, _time, _today;
    private PreviewInstance? _selected;
    private IDisposable? _clock;
    private PlayedGame? _history;
    private DateTime _historyDate;
    private (string? Player, string? Name, string? Version, PlayedGame? History, long Period)? _last;

    public DynamicNote(TileContext context) : base(context)
    {
        string raw = Tile.Value;
        _player = raw.Contains("{player.name}");
        _today = raw.Contains("{game.today}");
        _play = _today || raw.Contains("{game.playtime}") || raw.Contains("{game.lastPlayed}");
        _game = _play || raw.Contains("{game.instance}") || raw.Contains("{game.version}");
        _date = raw.Contains("{date}");
        _time = raw.Contains("{time}");
        if (!_player && !_game && !_date && !_time) Children.Add(TileTypography.Note(Tile));
    }

    protected override void Resume(CancellationToken token)
    {
        if (_play) Home.Session.LaunchTimingsChanged += HistoryChanged;
        if (_time || _date || _today) _clock = SystemSampler.Subscribe(1, _ => RenderText());
        if (_game || _player) CheckState();
        else if (_time || _date) RenderText();
    }

    protected override void CheckState()
    {
        if (!Active || (!_game && !_player)) return;
        if (_game && !ReferenceEquals(_selected, Home.Session.CurrentInstance))
        {
            if (_selected != null) _selected.PropertyChanged -= InstanceChanged;
            _selected = Home.Session.CurrentInstance;
            if (_selected != null) _selected.PropertyChanged += InstanceChanged;
            if (_play) ReadTime();
        }
        RenderText();
    }

    private void InstanceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(PreviewInstance.Name) or nameof(PreviewInstance.Version) or null or "")
            RenderText();
    }

    private void HistoryChanged()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(HistoryChanged); return; }
        if (!Active) return;
        ReadTime();
        RenderText();
    }

    private void ReadTime()
    {
        _historyDate = DateTime.Today;
        _history = _selected == null ? null :
            Home.Session.GetPlayHistory().FirstOrDefault(game => game.Instance == _selected);
    }

    private void RenderText()
    {
        if (!Active) return;
        var now = DateTime.Now;
        long period = _time ? now.Ticks / TimeSpan.TicksPerMinute : _date ? now.Date.Ticks : 0;
        string? player = _player ? Home.Session.CurrentAccount?.Name : null;
        if (_today && now.Date != _historyDate) ReadTime();
        var snapshot = (player, _selected?.Name, _selected?.Version, _history, period);
        if (_last == snapshot) return;
        _last = snapshot;

        static string Duration(TimeSpan? time) => time is not { } elapsed ? "暂无记录" : elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours} 小时 {elapsed.Minutes} 分" : $"{elapsed.Minutes} 分 {elapsed.Seconds} 秒";
        string playTime = Duration(_history?.PlayTime), today = Duration(_history?.Today);
        string lastPlayed = _history?.LastStart?.ToString("yyyy-MM-dd HH:mm") ?? "暂无记录";
        string date = now.ToString("yyyy-MM-dd"), time = now.ToString("HH:mm");
        var raw = Tile.Value;
        var text = new StringBuilder(raw.Length);
        int offset = 0;
        foreach (var match in Token.EnumerateMatches(raw))
        {
            text.Append(raw, offset, match.Index - offset);
            text.Append(raw.AsSpan(match.Index, match.Length) switch
            {
                "{player.name}" => player ?? "未登录",
                "{game.instance}" => _selected?.Name ?? "未选择实例",
                "{game.version}" => _selected?.Version ?? "未选择版本",
                "{game.playtime}" => playTime,
                "{game.today}" => today,
                "{game.lastPlayed}" => lastPlayed,
                "{date}" => date,
                _ => time
            });
            offset = match.Index + match.Length;
            if (text.Length >= 65536) break;
        }
        if (text.Length < 65536) text.Append(raw, offset, raw.Length - offset);
        var value = text.ToString(0, Math.Min(text.Length, 65536));
        if (value.Length > 0 && char.IsHighSurrogate(value[^1])) value = value[..^1];
        var note = TileTypography.Note(Tile with { Value = value });
        Children.Clear();
        Children.Add(note);
    }

    protected override void Pause()
    {
        if (_play) Home.Session.LaunchTimingsChanged -= HistoryChanged;
        if (_selected != null) _selected.PropertyChanged -= InstanceChanged;
        _selected = null;
        _history = null;
        _last = null;
        _clock?.Dispose();
        _clock = null;
    }
}
