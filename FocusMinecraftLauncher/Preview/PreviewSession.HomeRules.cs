using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Infrastructure.Configuration;

namespace FocusMinecraftLauncher.Preview;

internal sealed record HomeRule(string Kind, string Profile, string Root = "", string Id = "", int Start = 0, int End = 24)
{
    public const string Running = "游戏运行中", Starting = "游戏启动中", Instance = "指定实例", Period = "每天时段";
    public int Priority => Kind switch { Running or Starting => 0, Instance => 1, _ => 2 };
    public bool Matches(PreviewSession session, int hour) => Kind switch
    {
        Running => session.LaunchTask?.IsRunningGame == true,
        Starting => session.IsLaunching && session.LaunchTask?.IsRunningGame != true,
        Instance => session.CurrentInstance is { } current &&
            string.Equals(current.Root,Root,StringComparison.OrdinalIgnoreCase) && string.Equals(current.Id,Id,StringComparison.OrdinalIgnoreCase),
        Period => Start < End ? hour >= Start && hour < End : hour >= Start || hour < End,
        _ => false
    };
}

public sealed partial class PreviewSession
{
    private readonly DispatcherTimer _ruleClock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
    private int _ruleVersion;
    private string? _activeRuleProfile;
    private bool _homeEditorActive;
    internal bool HomeEditorActive
    {
        get => _homeEditorActive;
        set
        {
            if (_homeEditorActive == value) return;
            _homeEditorActive = value;
            if (value) _ruleVersion++;
            else EvaluateHomeRules(true);
        }
    }
    internal HomeLayoutPlan? AutomaticHomePlan { get; private set; }
    internal HomeRule[] HomeRules { get; private set; } = [];
    internal bool HomeRulesEnabled { get; private set; }

    private void StartHomeRules()
    {
        try
        {
            var saved = _configuration.ReadLauncher()["appearance"]?["homeSwitch"];
            HomeRulesEnabled = saved?["enabled"]?.GetValue<bool>() == true;
            if (saved?["rules"] is JsonArray list)
                HomeRules = list.Take(64).Select(item=>item?.Deserialize<HomeRule>(JsonSerializerOptions.Web))
                    .OfType<HomeRule>().Where(r=>r.Profile != null && HomeLayoutFiles.IsValidName(r.Profile) &&
                        r.Start is >=0 and <24 && r.End is >=0 and <=24).OrderBy(r=>r.Priority).ToArray();
        }
        catch (Exception ex) { Log("未能读取主页切换规则，继续显示原布局。" + ex.GetType().Name); }
        PropertyChanged += OnRuleInput;
        _ruleClock.Tick += RuleClockTick;
        RefreshHomeRules();
    }

    private void StopHomeRules()
    {
        _ruleVersion++;
        _ruleClock.Stop();
        _ruleClock.Tick -= RuleClockTick;
        PropertyChanged -= OnRuleInput;
    }

    internal async Task<bool> SaveHomeRulesAsync(bool enabled, IEnumerable<HomeRule> rules)
    {
        var items = rules.OrderBy(r=>r.Priority).Take(64).ToArray();
        JsonNode? previous = null;
        _configuration.ChangeLauncher(root =>
        {
            var appearance = LauncherConfiguration.Object(root,"appearance");
            previous = appearance["homeSwitch"]?.DeepClone();
            appearance["homeSwitch"] = JsonSerializer.SerializeToNode(new { enabled, rules = items },JsonSerializerOptions.Web);
        });
        if (!await _configuration.FlushAsync())
        {
            _configuration.ChangeLauncher(root =>
            {
                var appearance = LauncherConfiguration.Object(root,"appearance");
                if (previous == null) appearance.Remove("homeSwitch");
                else appearance["homeSwitch"] = previous;
            });
            return false;
        }
        HomeRulesEnabled = enabled;
        HomeRules = items;
        RefreshHomeRules();
        return true;
    }

    private void RefreshHomeRules()
    {
        _ruleClock.IsEnabled = HomeRulesEnabled && HomeRules.Any(r=>r.Kind == HomeRule.Period);
        EvaluateHomeRules(true);
    }

    private void RuleClockTick(object? sender,EventArgs args) => EvaluateHomeRules();
    private void OnRuleInput(object? sender, PropertyChangedEventArgs e)
    {
        if (HomeRulesEnabled && e.PropertyName is null or "" or nameof(CurrentInstance) or nameof(LaunchTask))
            EvaluateHomeRules();
    }

    private async void EvaluateHomeRules(bool force = false)
    {
        if (_homeEditorActive || _lifetime.IsCancellationRequested) return;
        var hour = DateTime.Now.Hour;
        string? name = HomeRulesEnabled ? HomeRules.FirstOrDefault(r=>r.Matches(this,hour))?.Profile : null;
        if (!force && name == _activeRuleProfile) return;
        int version = ++_ruleVersion;
        _activeRuleProfile = name;
        HomeLayoutPlan? next = null;
        if (name != null)
        {
            try { next = await Task.Run(() => HomeLayoutFiles.Load(name),_lifetime.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log($"未能加载主页方案“{name}”，已恢复原布局。{ex.GetType().Name}"); }
        }
        if (version != _ruleVersion || _homeEditorActive || _lifetime.IsCancellationRequested || next == AutomaticHomePlan) return;
        AutomaticHomePlan = next;
        Changed(nameof(AutomaticHomePlan));
    }
}
