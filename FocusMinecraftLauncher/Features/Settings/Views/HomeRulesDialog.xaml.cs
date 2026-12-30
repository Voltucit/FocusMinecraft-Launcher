using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Controls;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Features.Settings.Views;

public partial class HomeRulesDialog : Window
{
    private sealed record RuleRow(string Condition,string Details,string Target,bool Missing);
    private sealed record InstanceOption(string Root,string Id,string Label);

    private readonly PreviewSession _session;
    private readonly List<HomeRule> _rules;
    private string[] _profiles = [];
    private int _editingIndex = -1;
    private bool _readFailed;
    private bool Editing => Editor.Visibility == Visibility.Visible;
    private bool HasProfile(string name) => _profiles.Contains(name,StringComparer.OrdinalIgnoreCase);

    internal HomeRulesDialog(PreviewSession session)
    {
        _session = session;
        _rules = session.HomeRules.OrderBy(r=>r.Priority).ToList();
        InitializeComponent();
        UiMotion.PrepareDialog(this);
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        EnabledSwitch.IsChecked = session.HomeRulesEnabled;
        TriggerKind.ItemsSource = new[] { HomeRule.Starting,HomeRule.Running,HomeRule.Instance,HomeRule.Period };
        StartHour.ItemsSource = Enumerable.Range(0,24).Select(Hour).ToArray();
        EndHour.ItemsSource = Enumerable.Range(0,25).Select(Hour).ToArray();
        foreach (var combo in new[] { TriggerKind,Instance,StartHour,EndHour,Profile })
            combo.SelectionChanged += EditorChanged;
        UpdateButtons();
        Loaded += LoadProfiles;
    }

    private static string Hour(int hour) => $"{hour:00}:00";
    private static string UntilText(int start,int end) => end < start ? "至次日" : "至";

    private async void LoadProfiles(object sender,RoutedEventArgs e)
    {
        try { _profiles = await Task.Run(HomeLayoutFiles.ListProfiles); }
        catch (Exception ex)
        {
            _readFailed = true;
            System.Diagnostics.Trace.TraceWarning("读取本机主页方案失败：{0}",ex.Message);
        }
        if (!IsLoaded) return;
        Profile.ItemsSource = _profiles;
        ShowRules(0);
    }

    private RuleRow Row(HomeRule rule)
    {
        string condition = rule.Kind switch
        {
            HomeRule.Instance => $"指定实例    {rule.Id}",
            HomeRule.Period => $"每天    {Hour(rule.Start)} {UntilText(rule.Start,rule.End)} {Hour(rule.End)}",
            _ => rule.Kind
        };
        string details = rule.Kind == HomeRule.Instance ? $"{rule.Id}\n{rule.Root}" : condition;
        bool missing = !_readFailed && !HasProfile(rule.Profile);
        return new RuleRow(condition,details,missing ? "方案缺失    " + rule.Profile : rule.Profile,missing);
    }

    private void ShowRules(int selection)
    {
        Editor.Visibility = Visibility.Collapsed;
        Overview.Visibility = EnabledSwitch.Visibility = Visibility.Visible;
        Heading.Text = Title;
        Back.Content = "取消";
        Accept.Content = "保存";
        Accept.IsEnabled = true;
        RuleList.ItemsSource = _rules.Select(Row).ToArray();
        RuleList.SelectedIndex = Math.Min(selection,_rules.Count-1);
        if (RuleList.SelectedItem != null) RuleList.ScrollIntoView(RuleList.SelectedItem);
        Empty.Visibility = _rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = _profiles.Length == 0 ? "尚未添加规则" : "添加规则，按游戏状态、实例或时段切换方案";
        UpdateButtons();
        if (_readFailed) Message("无法读取本机方案，请检查启动器目录权限后重试。",true);
        else if (_profiles.Length == 0) Message("请先在主页编辑器的“方案”中保存本机方案。");
        else if (_rules.Any(r=>!HasProfile(r.Profile))) Message("部分方案已缺失，请编辑对应规则并重新选择方案。",true);
        else Message(_rules.Count >= 64 ? "最多可保存 64 条规则。" : "");
    }

    private void Message(string text,bool error = false)
    {
        Status.SetResourceReference(TextBlock.ForegroundProperty,error ? "ErrorText" : "MutedText");
        Status.Text = text;
    }

    private void UpdateButtons()
    {
        int i = RuleList.SelectedIndex;
        bool selected = i >= 0 && i < _rules.Count;
        Add.IsEnabled = _profiles.Length > 0 && _rules.Count < 64;
        Edit.IsEnabled = selected && _profiles.Length > 0;
        Remove.IsEnabled = selected;
        Up.IsEnabled = selected && i > 0 && _rules[i].Priority == _rules[i-1].Priority;
        Down.IsEnabled = selected && i+1 < _rules.Count && _rules[i].Priority == _rules[i+1].Priority;
    }

    private void SelectionChangedRule(object sender,SelectionChangedEventArgs e) => UpdateButtons();

    private void MoveRule(object sender,RoutedEventArgs e)
    {
        int i = RuleList.SelectedIndex;
        int j = i + (sender == Up ? -1 : 1);
        if (i < 0 || j < 0 || j >= _rules.Count || _rules[i].Priority != _rules[j].Priority) return;
        (_rules[i],_rules[j]) = (_rules[j],_rules[i]);
        ShowRules(j);
    }

    private void DeleteRule(object sender,RoutedEventArgs e)
    {
        int i = RuleList.SelectedIndex;
        if (i < 0) return;
        _rules.RemoveAt(i);
        ShowRules(i);
    }

    private void AddRule(object sender,RoutedEventArgs e) => OpenEditor(-1);
    private void EditRule(object sender,RoutedEventArgs e) => OpenEditor(RuleList.SelectedIndex);

    private void OpenEditor(int index)
    {
        _editingIndex = index;
        var rule = index < 0 ? null : _rules[index];
        var pairs = _session.Instances.Select(t=>new InstanceOption(t.Root,t.Id,
            t.Name == t.Id ? $"{t.Id}    {t.Root}" : $"{t.Name} ({t.Id})    {t.Root}")).ToList();
        string? root = rule?.Kind == HomeRule.Instance ? rule.Root : _session.CurrentInstance?.Root;
        string? id = rule?.Kind == HomeRule.Instance ? rule.Id : _session.CurrentInstance?.Id;
        int selected = pairs.FindIndex(p=>string.Equals(p.Root,root,StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.Id,id,StringComparison.OrdinalIgnoreCase));
        // 已保存的规则可以指向其他游戏目录。编辑方案时保持原目录和实例 ID，不自动改为当前实例。
        if (rule?.Kind == HomeRule.Instance && selected < 0)
        {
            selected = pairs.Count;
            pairs.Add(new(rule.Root,rule.Id,$"已保存    {rule.Id}    {rule.Root}"));
        }
        Instance.ItemsSource = pairs;
        Instance.SelectedIndex = selected < 0 && pairs.Count > 0 ? 0 : selected;
        TriggerKind.SelectedItem = rule?.Kind ?? HomeRule.Starting;
        StartHour.SelectedIndex = rule?.Kind == HomeRule.Period ? rule.Start : 6;
        EndHour.SelectedIndex = rule?.Kind == HomeRule.Period ? rule.End : 12;
        Profile.SelectedIndex = rule == null ? 0 :
            Array.FindIndex(_profiles,p=>p.Equals(rule.Profile,StringComparison.OrdinalIgnoreCase));
        Heading.Text = rule == null ? "新增切换规则" : "编辑切换规则";
        Back.Content = "返回";
        Accept.Content = rule == null ? "添加" : "应用修改";
        Overview.Visibility = EnabledSwitch.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        Editor.ScrollToTop();
        UpdateEditor();
        TriggerKind.Focus();
    }

    private void UsePeriod(object sender,RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !int.TryParse(tag,out int start)) return;
        StartHour.SelectedIndex = start;
        EndHour.SelectedIndex = start == 18 ? 6 : start+6;
    }

    private void EditorChanged(object sender,SelectionChangedEventArgs e)
    {
        if (Editing) UpdateEditor();
    }

    private void UpdateEditor()
    {
        bool game = TriggerKind.SelectedItem is HomeRule.Instance;
        bool period = TriggerKind.SelectedItem is HomeRule.Period;
        InstancePanel.Visibility = game ? Visibility.Visible : Visibility.Collapsed;
        PeriodPanel.Visibility = period ? Visibility.Visible : Visibility.Collapsed;
        Until.Text = UntilText(StartHour.SelectedIndex,EndHour.SelectedIndex);
        string error = TriggerKind.SelectedItem == null ? "请选择切换条件。" :
            game && Instance.SelectedItem == null ? "当前目录没有可选实例，请先在版本选择页添加实例。" :
            period && StartHour.SelectedIndex == EndHour.SelectedIndex ? "起止时间不能相同。全天请选择 00:00 至 24:00。" :
            Profile.SelectedItem == null ? "原方案已缺失，请重新选择本机方案。" : "";
        Accept.IsEnabled = error.Length == 0;
        Message(error,true);
    }

    private async void AcceptChanges(object sender,RoutedEventArgs e)
    {
        if (!Editing)
        {
            try
            {
                IsEnabled = false;
                var saved = await _session.SaveHomeRulesAsync(EnabledSwitch.IsChecked == true,_rules);
                if (!IsLoaded) return;
                if (saved)
                {
                    DialogResult = true;
                    _session.NotifyTask("已保存主页自动切换规则。", false);
                }
                else Message("保存失败，原规则已保留。请检查启动器配置目录的写入权限。",true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("保存主页切换规则失败：{0}",ex.Message);
                Message("无法保存切换规则，请检查启动器配置目录的写入权限。",true);
            }
            finally { IsEnabled = true; }
            return;
        }
        if (TriggerKind.SelectedItem is not string kind || Profile.SelectedItem is not string profile) return;
        var next = new HomeRule(kind,profile);
        if (kind == HomeRule.Instance && Instance.SelectedItem is InstanceOption choice)
            next = next with { Root = choice.Root, Id = choice.Id };
        if (kind == HomeRule.Period)
            next = next with { Start = StartHour.SelectedIndex, End = EndHour.SelectedIndex };
        int index = _editingIndex;
        if (index >= 0 && _rules[index].Priority == next.Priority) _rules[index] = next;
        else
        {
            if (index >= 0) _rules.RemoveAt(index);
            index = _rules.FindLastIndex(r=>r.Priority <= next.Priority)+1;
            _rules.Insert(index,next);
        }
        ShowRules(index);
        RuleList.Focus();
    }

    private void BackOrCancel(object sender,RoutedEventArgs e)
    {
        if (Editing) ShowRules(RuleList.SelectedIndex);
        else DialogResult = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && e.Key == Key.Escape)
        {
            e.Handled = true;
            BackOrCancel(this,e);
        }
        base.OnKeyDown(e);
    }

    private void MoveDialog(object sender,MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
}
