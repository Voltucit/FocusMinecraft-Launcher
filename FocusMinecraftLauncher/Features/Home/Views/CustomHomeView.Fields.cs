using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Controls;
using Microsoft.Win32;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    internal static bool ValidColor(string s) => s.Length is 7 or 9 && s[0] == '#' &&
        uint.TryParse(s.AsSpan(1),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out _);

    private FrameworkElement MakeInput(TileField f,string value)
    {
        int version = _formVersion;
        void Commit(string next)
        {
            if (_formVersion == version && !_syncFields) SetField(f,next);
        }
        switch (f.Kind)
        {
            case FieldKind.Toggle:
                var check = new CheckBox { IsChecked = value.Equals("true",StringComparison.OrdinalIgnoreCase), VerticalAlignment = VerticalAlignment.Center };
                check.Click += (_,_) => Commit(check.IsChecked == true ? "true" : "false");
                return check;
            case FieldKind.Slider:
                double number = double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n) && double.IsFinite(n) ? n : f.Min;
                var slider = new Slider { Minimum = f.Min, Maximum = f.Max, Value = number, TickFrequency = 1,
                    IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
                var readout = new TextBlock { Text = Format(slider.Value), MinWidth = 42, Margin = new Thickness(6,0,0,0),
                    VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
                DockPanel.SetDock(readout,Dock.Right);
                AutomationProperties.SetName(slider,f.Label);
                slider.ValueChanged += (_,_) => { readout.Text = Format(slider.Value); Commit(readout.Text); };
                return new DockPanel { Children = { readout,slider } };
            case FieldKind.List or FieldKind.Gradient or FieldKind.Images:
                return CollectionEditor(f,value,Commit);
            case FieldKind.Choice or FieldKind.Instance or FieldKind.Font or FieldKind.Adapter or FieldKind.Gpu or FieldKind.Zone or FieldKind.Drive:
                var combo = new AnimatedComboBox { Style = (Style)FindResource("TileChoice"), SelectedValuePath = nameof(Choice.Value) };
                void Populate(IEnumerable<Choice> choices)
                {
                    if (_formVersion != version) return;
                    var items = choices.DistinctBy(i => i.Value).ToList();
                    if (items.All(x => x.Value != value)) items.Insert(0,new Choice(value.Length == 0 ? "自动" : value+"（不可用）",value));
                    combo.ItemsSource = items;
                    combo.SelectedValue = value;
                    combo.SelectionChanged += (_,_) => { if (combo.SelectedValue is string v) Commit(v); };
                }
                if (f.Kind == FieldKind.Choice) Populate(f.Choices.Split('|').Select(s => new Choice(s,s)));
                else if (f.Kind == FieldKind.Instance)
                    Populate(Home.Session.Instances.Select(i => new Choice(i.Name,i.Id))
                        .Prepend(new Choice(_draft?.Kind == HomeTileKind.Instance && f.Key == "gameId" ? "请选择实例" : "当前实例","")));
                else
                {
                    combo.Loaded += async (_,_) =>
                    {
                        if (combo.ItemsSource != null) return;
                        try
                        {
                            var items = await Task.Run(() => EnumerateChoices(f.Kind).ToArray());
                            Populate(items);
                        }
                        catch (Exception) { Populate([]); }
                    };
                }
                return combo;
        }
        var box = new TextBox { Text = value, MaxLength = 65536, VerticalContentAlignment = VerticalAlignment.Center };
        if (f.Kind == FieldKind.Multiline)
        {
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.Wrap;
            box.MinHeight = 84;
            box.MaxHeight = 200;
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        if (f.Kind == FieldKind.Number)
        {
            box.ToolTip = $"{f.Min} – {f.Max}";
            box.LostKeyboardFocus += (_,_) =>
            {
                if (version != _formVersion || _draft == null || _invalid.Contains(f.Key)) return;
                var normalized = FieldValue(_draft,f);
                if (box.Text != normalized) box.Text = normalized;
            };
        }
        box.TextChanged += (_,_) => Commit(box.Text);
        AutomationProperties.SetName(box,f.Label);
        if (f.Key == "value" && _draft?.Kind == HomeTileKind.Text) return TextWithVariables(box);
        if (f.Kind == FieldKind.Color) return ColorEditor(box);
        if (f.Kind is not (FieldKind.Folder or FieldKind.File)) return box;
        var browse = IconTool("M1,5 H7 L9,7 H17 V17 H1 Z M1,10 H17","浏览",() =>
        {
            if (f.Kind == FieldKind.Folder)
            {
                var folder = new OpenFolderDialog { Title = f.Label };
                if (folder.ShowDialog(Window.GetWindow(this)) == true) box.Text = folder.FolderName;
                return;
            }
            var file = Picker(f);
            if (file.ShowDialog(Window.GetWindow(this)) == true) box.Text = file.FileName;
        });
        DockPanel.SetDock(browse,Dock.Right);
        return new DockPanel { Children = { browse,box } };
    }

    private sealed record Choice(string Title,string Value);
    private static IEnumerable<Choice> EnumerateChoices(FieldKind kind)
    {
        yield return new Choice(kind == FieldKind.Font ? "跟随主题" : kind == FieldKind.Zone ? "本地时区" : "自动","");
        if (kind == FieldKind.Zone)
        {
            foreach (var zone in TimeZoneInfo.GetSystemTimeZones()) yield return new Choice(zone.DisplayName,zone.Id);
            yield break;
        }
        var values = kind switch
        {
            FieldKind.Font => Fonts.SystemFontFamilies.Select(f => f.Source).OrderBy(s => s),
            FieldKind.Adapter => NetworkInterface.GetAllNetworkInterfaces().Select(n => n.Name),
            FieldKind.Gpu => TileRegistry.GpuNames(),
            FieldKind.Drive => DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => d.Name),
            _ => Enumerable.Empty<string>()
        };
        foreach (var s in values) yield return new Choice(s,s);
    }

    private static OpenFileDialog Picker(TileField field) => new()
    {
        Title = field.Label, CheckFileExists = true, Multiselect = field.Kind == FieldKind.Images,
        Filter = field.Choices.Contains('|') ? field.Choices : "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif"
    };

    private FrameworkElement TextWithVariables(TextBox box)
    {
        var insert = new WrapPanel { Margin = new Thickness(0,4,0,0) };
        foreach (var (label, token) in new[]
        {
            ("玩家名","{player.name}"), ("游戏版本","{game.version}"), ("实例名","{game.instance}"),
            ("游玩时长","{game.playtime}"), ("今日游玩","{game.today}"), ("上次游玩","{game.lastPlayed}"),
            ("日期","{date}"), ("时间","{time}")
        })
        {
            insert.Children.Add(Tool(label,"插入" + label + "  " + token,() =>
            {
                int start = box.SelectionStart;
                if (box.Text.Length - box.SelectionLength + token.Length > box.MaxLength)
                { FormError.Text = "文本已达长度上限"; return; }
                box.SelectedText = token;
                box.CaretIndex = start + token.Length;
                box.Focus();
            }));
        }
        return new StackPanel { Children = { box,insert } };
    }

    private FrameworkElement ColorEditor(TextBox hex)
    {
        var swatch = new Border { Width = 24, Height = 24, BorderThickness = new Thickness(1) };
        swatch.SetResourceReference(Border.CornerRadiusProperty,"Radius4");
        swatch.SetResourceReference(Border.BorderBrushProperty,"BorderBrush");
        var choose = Tool("","选择颜色，保留透明度",() =>
        {
            var c = TileResources.Color(hex.Text,Colors.White);
            using var dialog = new System.Windows.Forms.ColorDialog
            {
                FullOpen = true, Color = System.Drawing.Color.FromArgb(c.R,c.G,c.B),
                CustomColors = Library.RecentColors.Select(s =>
                {
                    var color = TileResources.Color(s,Colors.White);
                    return color.R | color.G << 8 | color.B << 16;
                }).ToArray()
            };
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            hex.Text = $"#{c.A:X2}{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
            Library.RecordColor(hex.Text);
        });
        choose.Content = swatch;
        choose.Padding = new Thickness(5);
        choose.Margin = new Thickness(0,0,4,0);
        DockPanel.SetDock(choose,Dock.Left);
        var slider = new Slider { Minimum = 0, Maximum = 255, IsSnapToTickEnabled = true, TickFrequency = 1,
            ToolTip = "颜色不透明度", Margin = new Thickness(0,3,0,0) };
        AutomationProperties.SetName(slider,"颜色不透明度");
        bool updating = false;
        string last = hex.Text;
        void Paint()
        {
            updating = true;
            var color = TileResources.Color(hex.Text,Colors.White);
            swatch.Background = new SolidColorBrush(color);
            slider.Value = color.A;
            updating = false;
        }
        void Remember()
        {
            if (hex.Text == last || !ValidColor(hex.Text)) return;
            last = hex.Text;
            Library.RecordColor(last);
        }
        Paint();
        hex.TextChanged += (_,_) => Paint();
        hex.LostKeyboardFocus += (_,_) => Remember();
        slider.ValueChanged += (_,_) =>
        {
            if (updating) return;
            var c = TileResources.Color(hex.Text,Colors.White);
            hex.Text = $"#{(byte)slider.Value:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
        };
        slider.LostMouseCapture += (_,_) => Remember();
        slider.LostKeyboardFocus += (_,_) => Remember();
        var recent = new ItemsControl
        {
            ItemsPanel = (ItemsPanelTemplate)Library.Resources["SwatchPanel"],
            ItemTemplate = (DataTemplate)Library.Resources["RecentColor"],
            ItemsSource = Library.RecentColors
        };
        AutomationProperties.SetName(recent,"最近用色");
        recent.AddHandler(ButtonBase.ClickEvent,new RoutedEventHandler((_,e) =>
        {
            if (e.OriginalSource is not ButtonBase { Tag: string selected }) return;
            hex.Text = selected;
            Remember();
            e.Handled = true;
        }));
        return new StackPanel { Children = { new DockPanel { Children = { choose,hex } },slider,recent } };
    }

    private FrameworkElement CollectionEditor(TileField field,string raw,Action<string> commit)
    {
        bool order = field.Key == "order", gradient = field.Kind == FieldKind.Gradient;
        var entries = raw.Replace("\r","").Split('\n',StringSplitOptions.RemoveEmptyEntries).Take(gradient ? 32 : 256).ToList();
        var list = new StackPanel();
        void Save() => commit(string.Join("\n",entries));
        void Draw()
        {
            list.Children.Clear();
            for (int i = 0; i < entries.Count; i++)
            {
                int index = i;
                var row = new DockPanel { Margin = new Thickness(0,3,0,3) };
                void Move(int delta)
                {
                    int dest = index + delta;
                    if (dest < 0 || dest >= entries.Count) return;
                    (entries[index],entries[dest]) = (entries[dest],entries[index]);
                    Draw(); Save();
                }
                var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                DockPanel.SetDock(actions,order ? Dock.Right : Dock.Bottom);
                row.Children.Add(actions);
                void Append(FrameworkElement tool) => actions.Children.Add(tool);
                if (!order) Append(IconTool("M2,2 L12,12 M2,12 L12,2","删除",() => { entries.RemoveAt(index); Draw(); Save(); }));
                Append(IconTool("M8,2 V14 M2,8 L8,14 14,8","下移",() => Move(1)));
                Append(IconTool("M8,14 V2 M2,8 L8,2 14,8","上移",() => Move(-1)));
                if (order) row.Children.Add(new TextBlock { Text = entries[i], VerticalAlignment = VerticalAlignment.Center });
                else if (gradient)
                {
                    var parts = entries[i].Split(' ',StringSplitOptions.RemoveEmptyEntries);
                    var position = new Slider { Minimum = 0, Maximum = 100, IsSnapToTickEnabled = true,
                        Value = double.TryParse(parts.FirstOrDefault(),out var offset) && double.IsFinite(offset) ? offset : 0,
                        ToolTip = "节点位置 (%)" };
                    var editor = new TextBox { Text = parts.ElementAtOrDefault(1) ?? "#FFFFFFFF" };
                    AutomationProperties.SetName(editor,$"节点 {index+1} 颜色");
                    void Change()
                    {
                        if (!ValidColor(editor.Text)) return;
                        entries[index] = Format(position.Value)+" "+editor.Text;
                        position.ToolTip = Format(position.Value)+"%";
                        Save();
                    }
                    editor.TextChanged += (_,_) => Change();
                    position.ValueChanged += (_,_) => Change();
                    row.Children.Add(new StackPanel { Children = { position,ColorEditor(editor) } });
                }
                else
                {
                    var entry = new TextBox { Text = entries[i], MaxLength = 4096 };
                    entry.TextChanged += (_,_) => { entries[index] = entry.Text; Save(); };
                    row.Children.Add(entry);
                }
                list.Children.Add(row);
            }
        }
        Draw();
        var tools = new WrapPanel();
        if (!order) tools.Children.Add(Tool(gradient ? "添加节点" : "添加一项","添加",() =>
        {
            if (entries.Count >= (gradient ? 32 : 256)) return;
            entries.Add(gradient ? "50 #FFFFFFFF" : "");
            Draw(); Save();
        }));
        if (field.Kind == FieldKind.Images) tools.Children.Add(Tool("选择文件","批量选择",() =>
        {
            var dialog = Picker(field);
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            entries.AddRange(dialog.FileNames.Take(256 - entries.Count));
            Draw(); Save();
        }));
        return new StackPanel { Children = { list,tools } };
    }
}
