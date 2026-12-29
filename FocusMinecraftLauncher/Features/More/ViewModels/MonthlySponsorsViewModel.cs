using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Downloads.Models;
using FocusMinecraftLauncher.Features.More.Models;

namespace FocusMinecraftLauncher.Features.More.ViewModels;

public sealed class SponsorAvatar : ObservableObject
{
    private ImageSource? _avatar;
    public ImageSource? Avatar { get => _avatar; private set => Set(ref _avatar, value); }
    internal SponsorInfo Person { get; }
    public string Label { get; }
    public string Initial => StringInfo.GetNextTextElement(Label);
    private readonly string? _address;

    internal SponsorAvatar(SponsorInfo person)
    {
        Person = person;
        Label = person.Name.Trim();
        if (Uri.TryCreate(person.Avatar, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            (uri.Host.EndsWith(".afdiancdn.com", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.EndsWith(".afdian.com", StringComparison.OrdinalIgnoreCase)))
            _address = uri.AbsoluteUri;
    }

    internal async Task LoadAsync(CancellationToken token)
    {
        if (Avatar != null || string.IsNullOrEmpty(_address)) return;
        try
        {
            var image = await RemoteArtwork.LoadAsync(_address, 96, token);
            if (!token.IsCancellationRequested) Avatar = image;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            System.Runtime.InteropServices.COMException or IOException or FormatException or NotSupportedException)
        {
            // 个别图片损坏时继续显示昵称首字。
        }
    }
}

public sealed class MonthlySponsorsViewModel : ObservableObject
{
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private CancellationTokenSource? _request;
    private string _month = "";
    private string _status = "";
    private IReadOnlyList<SponsorAvatar> _members = [];
    private DateTimeOffset _nextCheck;
    private SponsorInfo[]? _cache;

    public string Status { get => _status; private set => Set(ref _status, value); }
    public IReadOnlyList<SponsorAvatar> Members { get => _members; private set => Set(ref _members, value); }

    public MonthlySponsorsViewModel() => _timer.Tick += (_, _) => RefreshList();

    internal void SetVisible(bool visible)
    {
        if (visible)
        {
            if (!_timer.IsEnabled) RefreshList();
            return;
        }

        _timer.Stop();
        _request?.Cancel();
        _request = null;
        Members = [];
    }

    // 使用北京时间并单独安排月初刷新，长时间停留也不会继续展示上个月的名单。
    private void RefreshList()
    {
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var month = now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        if (month != _month)
        {
            _month = month;
            Members = [];
            _cache = null;
        }
        _timer.Stop();
        var nextMonth = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset).AddMonths(1);
        var remaining = nextMonth - now;
        _timer.Interval = remaining < TimeSpan.FromMinutes(10) ? remaining : TimeSpan.FromMinutes(10);
        _timer.Start();
        _request?.Cancel();
        _request = new CancellationTokenSource();
        _ = LoadAsync(month, now, _request);
    }

    private async Task LoadAsync(string month, DateTimeOffset now, CancellationTokenSource request)
    {
        var token = request.Token;
        if (Members.Count == 0) Status = "正在加载发电者名单…";
        try
        {
            if (_cache == null || now >= _nextCheck)
            {
                var people = await MonthlySponsors.ReadAsync(month, token);
                token.ThrowIfCancellationRequested();
                _cache = people;
                _nextCheck = now.AddMinutes(10);
            }
            if (!Members.Select(member => member.Person).SequenceEqual(_cache))
                Members = _cache.Select(person => new SponsorAvatar(person)).ToArray();
            Status = Members.Count == 0 ? "本月没有发电者" : "";
            foreach (var row in Members.Chunk(8))
            {
                token.ThrowIfCancellationRequested();
                await Task.WhenAll(row.Select(person => person.LoadAsync(token)));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidDataException)
        {
            if (!token.IsCancellationRequested)
                Status = Members.Count == 0 ? "发电者名单加载失败，请重新展开重试" : "暂时无法更新发电者名单";
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _request = null;
            request.Dispose();
        }
    }
}
