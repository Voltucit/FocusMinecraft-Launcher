using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Controls;
using FluentButton = Wpf.Ui.Controls.Button;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    private HomeTile? _initialDraft, _parentDraft, _copiedStyle;
    private int _childIndex;
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private bool _syncFields;
    private const string CommonSettings = "常用设置", AdvancedSettings = "高级设置";
    private readonly HashSet<string> _expanded = [CommonSettings];
    private readonly HashSet<string> _invalid = [];
    private readonly List<(TileField Field, DockPanel Row, string Section)> _rows = [];
    private StackPanel? _childOptions;
    private readonly List<(string Group, Expander Panel)> _sections = [];
    private int _formVersion;

    private void OpenEditor(ContentControl? frame, HomeTile tile)
    {
        if (frame != null && frame == _editingFrame && _draft != null) return;
        bool switching = _draft != null;
        if (switching && !FinishEditor()) return;
        _editingFrame = frame;
        _initialDraft = tile;
        _parentDraft = null;
        Editor.Visibility = Visibility.Visible;
        if (!switching) UiMotion.ShowOverlay(EditorSurface);
        _previewTimer.Tick -= PreviewTick;
        _previewTimer.Tick += PreviewTick;
        EditDraft(tile);
    }

    private void EditDraft(HomeTile tile)
    {
        if (_draft == null || _draft.Id != tile.Id || _draft.Kind != tile.Kind)
        {
            _expanded.Clear();
            _expanded.Add(CommonSettings);
        }
        _draft = tile;
        EditorTitle.Text = (_parentDraft != null ? "容器 / " : _editingFrame == null ? "添加" : "编辑") + tile.Title;
        Paste.IsEnabled = _copiedStyle != null;
        _formVersion++;
        _rows.Clear();
        _sections.Clear();
        _childOptions = null;
        Search.Clear();
        FormScroll.ScrollToTop();
        RebuildForm();
        RefreshSample();
    }

    private void PreviewTick(object? sender, EventArgs e) => RefreshSample();
    // 编辑子组件时也预览整个容器，只有“应用”或主动切换组件才会写入画布。
    private HomeTile? PreviewDraft()
    {
        if (_draft is not { } tile) return null;
        if (_parentDraft is { } parent)
        {
            if (_childIndex == parent.Children.Length) return parent with { Children = [..parent.Children,tile] };
            if (parent.Children[_childIndex] != tile)
            {
                var children = parent.Children.ToArray();
                children[_childIndex] = tile;
                return parent with { Children = children };
            }
            tile = parent;
        }
        // 切换网格密度后，点开属性会产生临时网格坐标。未编辑时保留原来的布局和历史。
        return tile == _initialDraft && _editingFrame?.Tag is HomeTile original ? original : tile;
    }

    private void PositionPreview()
    {
        if (Sample.Tag is not HomeTile tile) return;
        Position(Sample,tile);
        Sample.IsHitTestVisible = false;
    }

    private void ShowOriginal(bool visible)
    {
        if (_editingFrame is not { } frame || frame.Template?.FindName("Body",frame) is not UIElement body) return;
        body.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
    }

    private void ClearPreview()
    {
        ShowOriginal(true);
        Sample.Visibility = Visibility.Collapsed;
        ReleaseFrame(Sample);
        Sample.Tag = null;
    }

    private void RefreshSample()
    {
        _previewTimer.Stop();
        if (_draft == null || PreviewDraft() is not { } tile) return;
        // 打开属性面板时先复用画布中的原实例，第一次修改后才创建预览。
        if (_editingFrame?.Tag is HomeTile current && tile == current)
        {
            if (Sample.Tag == null) return;
            ClearPreview();
        }
        else
        {
            ShowOriginal(false);
            UpdateFrame(Sample,tile);
            PositionPreview();
            Sample.Visibility = Visibility.Visible;
        }
        QueueDraft();
        // 同步联动字段时不触发第二次写入，避免精细网格和自由坐标被显示精度截断。
        _syncFields = true;
        try
        {
            foreach (var (field,row,_) in _rows)
            {
                if (row.Children.Count == 0) continue;
                var editor = row.Children[^1];
                if (field.Key is "x" or "y" or "w" or "h" && editor is TextBox { IsKeyboardFocusWithin: false } box
                    && !_invalid.Contains(field.Key) && box.Text != FieldValue(_draft,field))
                    box.Text = FieldValue(_draft,field);
                if (field.Key == "bgAlpha" && editor is DockPanel alpha && alpha.Children[^1] is Slider slider)
                    slider.Value = _draft.Num("bgAlpha",100-_draft.BackgroundTransparency,0,100);
            }
        }
        finally { _syncFields = false; }
    }

    private void QueuePreview()
    {
        if (!_previewTimer.IsEnabled) _previewTimer.Start();
        FilterFields();
    }

    private void CloseEditor(object? sender, RoutedEventArgs e)
    {
        if (_parentDraft is { } parent)
        {
            _parentDraft = null;
            EditDraft(parent);
            return;
        }
        DiscardEditor();
        QueueDraft();
        Board.Focus();
    }

    private void DiscardEditor()
    {
        _previewTimer.Stop();
        _previewTimer.Tick -= PreviewTick;
        _formVersion++;
        ClearPreview();
        _draft = null;
        _initialDraft = null;
        _parentDraft = null;
        _editingFrame = null;
        _rows.Clear();
        _sections.Clear();
        _childOptions = null;
        _invalid.Clear();
        Form.Children.Clear();
        Editor.Visibility = Visibility.Collapsed;
    }

    private void ApplyContent(object sender, RoutedEventArgs e)
    {
        if (!Valid()) return;
        if (_parentDraft is { } previous && PreviewDraft() is { } parent)
        {
            _parentDraft = null;
            EditDraft(ReferenceEquals(parent,_editingFrame?.Tag) ? previous : parent);
            return;
        }
        if (FinishEditor()) Board.Focus();
    }

    private bool FinishEditor()
    {
        FinishInlineText(true);
        if (_draft == null) return true;
        if (!Valid() || PreviewDraft() is not { } tile) return false;
        if (Frames.Any(f => f != _editingFrame && tile.Intersects((HomeTile)f.Tag)))
        { FormError.Text = "位置已占用，请调整位置或尺寸"; return false; }
        if (HomeTileLayout.Flatten(Tiles).Count() - ((_editingFrame?.Tag as HomeTile)?.Children.Length ?? -1)
            + tile.Children.Length > HomeTileLayout.Limit)
        { FormError.Text = "布局最多可包含 96 个组件"; return false; }
        var frame = _editingFrame;
        bool changed = frame?.Tag is not HomeTile current || tile != current;
        DiscardEditor();
        if (!changed) { RefreshHistory(); return true; }
        if (frame == null)
        {
            AddFrame(tile);
            Library.RecordUse(tile.Kind);
            SelectOnly(tile.Id);
        }
        else
        {
            var previous = (HomeTile)frame.Tag;
            UpdateFrame(frame,tile);
            if (previous.Kind != tile.Kind) Library.RecordUse(tile.Kind);
            foreach (var child in tile.Children)
                if (!previous.Children.Any(old => old.Id == child.Id && old.Kind == child.Kind)) Library.RecordUse(child.Kind);
        }
        Checkpoint();
        return true;
    }

    private bool Valid()
    {
        if (_invalid.Count > 0)
        {
            // 即使用户收起了高级设置或搜索了别的属性，也能找到阻止应用的字段。
            var (field,row,section) = _rows.First(r => _invalid.Contains(r.Field.Key));
            _expanded.Add(section);
            if (section != CommonSettings) _expanded.Add(AdvancedSettings);
            Search.Clear();
            FilterFields();
            FormError.Text = $"请检查“{field.Label}”的格式和取值范围";
            Dispatcher.InvokeAsync(() => row.BringIntoView(), DispatcherPriority.Loaded);
            return false;
        }
        return _draft != null;
    }

    private void DuplicateTile(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } tile || !Valid()) return;
        var copy = tile.Duplicate();
        if (_parentDraft is { } parent)
        {
            if (parent.Children.Length >= 24) { FormError.Text = "容器已满"; return; }
            _parentDraft = parent with { Children = [..parent.Children,copy] };
            CloseEditor(sender,e);
            return;
        }
        if (HomeTileLayout.Flatten(Tiles).Count() + 1 + copy.Children.Length > HomeTileLayout.Limit ||
            HomeTileLayout.FindSpace(Tiles,copy) is not { } next)
        { FormError.Text = "没有足够空间放置副本"; return; }
        DiscardEditor();
        AddFrame(next);
        Library.RecordUse(next.Kind);
        SelectOnly(next.Id);
        Checkpoint();
        Board.Focus();
        EditHint.Text = "已添加副本";
    }

    private void ResetTile(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } t) return;
        var fresh = new HomeTile(t.Kind,t.Column,t.Row,t.Width,t.Height) { Id = t.Id, Children = t.Children, UnknownType = t.UnknownType };
        if (t.Fractional) fresh = fresh.With("grid",t.Get("grid","1")).With("precise",t.Get("precise","false")).With("free",t.Get("free","false")).Place(t.X,t.Y,t.W,t.H);
        EditDraft(fresh);
    }

    private void CopyStyle(object sender, RoutedEventArgs e)
    {
        _copiedStyle = _draft;
        Paste.IsEnabled = true;
        FormError.Text = Home.Session.NotifyResult("已复制外观");
    }

    private void PasteStyle(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } tile || _copiedStyle is not { } source) return;
        var fields = TileRegistry.Fields(source).Where(TileRegistry.IsStyle).DistinctBy(f => f.Key).ToDictionary(f => f.Key);
        foreach (var f in TileRegistry.Fields(tile).Where(TileRegistry.IsStyle))
            if (fields.TryGetValue(f.Key,out var other)) tile = tile.With(f.Key,source.Get(f.Key,other.Default));
        EditDraft(tile);
    }

    private static string FieldValue(HomeTile t, TileField f) => f.Key switch
    {
        "x" => Format(t.X*t.GridScale), "y" => Format(t.Y*t.GridScale), "w" => Format(t.W*t.GridScale), "h" => Format(t.H*t.GridScale),
        "minW" => Format(t.MinWidth*t.GridScale), "maxW" => Format(t.MaxWidth*t.GridScale),
        "minH" => Format(t.MinHeight*t.GridScale), "maxH" => Format(t.MaxHeight*t.GridScale),
        _ => t.Get(f.Key,f.Default)
    };
    private static string Format(double value) => value.ToString("0.#####",CultureInfo.InvariantCulture);

    private void SetField(TileField f, string value)
    {
        if (_draft is not { } t) return;
        if (value.Length > 65536)
        {
            _invalid.Add(f.Key);
            FormError.Text = f.Label + "过长，请减少内容";
            return;
        }
        if (f.Kind is FieldKind.Number or FieldKind.Slider && !(f.Default == "" && value == ""))
        {
            if (!double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n) || !double.IsFinite(n) || n < f.Min || n > f.Max)
            {
                _invalid.Add(f.Key);
                FormError.Text = $"{f.Label} 的范围为 {f.Min} – {f.Max}";
                return;
            }
            value = Format(n);
        }
        if (f.Kind == FieldKind.Color && value != "" && !ValidColor(value))
        {
            _invalid.Add(f.Key);
            FormError.Text = "请输入 #RRGGBB 或 #AARRGGBB";
            return;
        }
        _invalid.Remove(f.Key);
        if (_invalid.Count == 0) FormError.Text = "";
        double x = t.X, y = t.Y, w = t.W, h = t.H;
        if (f.Key is "x" or "y" or "w" or "h")
        {
            var n = double.Parse(value,CultureInfo.InvariantCulture)/t.GridScale;
            _draft = f.Key switch
            {
                "x" => t.Place(n,y,w,h), "y" => t.Place(x,n,w,h),
                "w" => t.Adjust(n-w,0,true), _ => t.Adjust(0,n-h,true)
            };
        }
        else
        {
            if (f.Key == "bg" && value is "纯色" or "图片" or "线性渐变" or "径向渐变" &&
                t.BackgroundTransparency == 100 && !t.Options.ContainsKey("bgAlpha"))
                t = t.With("bgAlpha","100");
            if (f.Key is "minW" or "minH" or "maxW" or "maxH")
                value = Format(double.Parse(value,CultureInfo.InvariantCulture)/t.GridScale);
            if (f.Key == "free" && value == "false") t = t.With("precise","false");
            t = t.With(f.Key,value);
            if (f.Kind == FieldKind.Instance) t = t.With(f.Key+"Root",value.Length == 0 ? "" : Home.Session.SelectedRoot);
            if (f.Key is "free" or "minW" or "minH" or "maxW" or "maxH") t = t.Place(x,y,w,h);
            _draft = t;
        }
        if (f.Key == "free") RebuildForm();
        QueuePreview();
    }

    private void SearchFields(object sender, TextChangedEventArgs args)
    {
        if (_draft != null) { FilterFields(); FormScroll.ScrollToTop(); }
    }

    private void FilterFields()
    {
        if (_draft is not { } t) return;
        string query = Search.Text.Trim();
        bool searching = query.Length > 0;
        var matches = new HashSet<string>();
        if (_childOptions != null)
        {
            bool show = !searching || (t.Kind == HomeTileKind.Container ? "子组件" : "替换组件").Contains(query);
            _childOptions.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) matches.Add(CommonSettings);
        }
        foreach (var (f,row,section) in _rows)
        {
            bool applies = f.When?.Invoke(t) ?? true;
            bool visible = applies && (!searching || section.Contains(query) || f.Group.Contains(query)
                || f.Label.Contains(query,StringComparison.OrdinalIgnoreCase) || f.Key.Contains(query,StringComparison.OrdinalIgnoreCase)
                || (section != CommonSettings && query is "高级" or AdvancedSettings));
            row.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible) matches.Add(section);
            if (!applies) _invalid.Remove(f.Key);
        }
        if (matches.Any(name => name != CommonSettings)) matches.Add(AdvancedSettings);
        foreach (var (name,section) in _sections)
        {
            bool any = matches.Contains(name);
            section.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            section.IsExpanded = searching ? any : _expanded.Contains(name);
        }
        NoMatchingFields.Visibility = searching && matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RebuildForm()
    {
        if (_draft is not { } tile) return;
        _formVersion++;
        _invalid.Clear();
        FormError.Text = "";
        _rows.Clear();
        _sections.Clear();
        _childOptions = null;
        Form.Children.Clear();

        var fields = TileRegistry.Fields(tile,_parentDraft != null).DistinctBy(f => f.Key).ToDictionary(f => f.Key);
        var common = AddSection(Form, CommonSettings);
        if (tile.Kind is HomeTileKind.Container or HomeTileKind.Unknown)
        {
            _childOptions = new StackPanel();
            ChildrenEditor(_childOptions,tile);
            common.Children.Add(_childOptions);
        }

        // 每个字段只生成一个编辑器，搜索、收起分组都保留输入状态。
        foreach (var key in TileRegistry.CommonKeys(tile.Kind))
            if (fields.Remove(key, out var field)) AddField(common, CommonSettings, field);

        var advanced = AddSection(Form, AdvancedSettings);
        foreach (var group in fields.Values.GroupBy(TileRegistry.AdvancedGroup)
                     .OrderBy(g => g.Key == "内容细节" ? 0 : g.Key == "显示条件" ? 2 : 1))
        {
            var body = AddSection(advanced,group.Key);
            foreach (var field in group) AddField(body,group.Key,field);
        }
        FilterFields();
    }

    private StackPanel AddSection(StackPanel parent, string name)
    {
        var body = new StackPanel { Margin = new Thickness(2,4,2,10) };
        var group = new Expander
        {
            Header = name, Content = body, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = _expanded.Contains(name), Margin = new Thickness(0,0,0,4)
        };
        System.Windows.Automation.AutomationProperties.SetName(group,name);
        // 搜索只临时展开命中的分组。嵌套 Expander 的事件会向上冒泡。
        group.Expanded += (_,e) => { if (e.OriginalSource == group && string.IsNullOrWhiteSpace(Search.Text)) _expanded.Add(name); };
        group.Collapsed += (_,e) => { if (e.OriginalSource == group && string.IsNullOrWhiteSpace(Search.Text)) _expanded.Remove(name); };
        _sections.Add((name,group));
        parent.Children.Add(group);
        return body;
    }

    private void AddField(StackPanel body, string section, TileField field)
    {
        var row = new DockPanel { Margin = new Thickness(0,3,0,3), Visibility = Visibility.Collapsed };
        row.IsVisibleChanged += (_,args) =>
        {
            if (args.NewValue is true && row.Children.Count == 0 && _draft is { } tile)
                PopulateRow(row,field,tile);
        };
        body.Children.Add(row);
        _rows.Add((field,row,section));
    }

    private void PopulateRow(DockPanel row, TileField f, HomeTile tile)
    {
        var reset = IconTool("M3,3 V8 H8 M3,8 A7,7 0 1 1 3,14","恢复" + f.Label,() =>
        {
            var defaults = TileRegistry.Get(tile.Kind);
            SetField(f,f.Key switch { "w" => Format(defaults.Width*tile.GridScale), "h" => Format(defaults.Height*tile.GridScale), _ => f.Default });
            RebuildForm();
        });
        DockPanel.SetDock(reset,Dock.Right);
        row.Children.Add(reset);
        var label = new TextBlock { Text = f.Label, Width = 102, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,4,6,4) };
        if (f.Label.Length > 10 || f.Kind is FieldKind.List or FieldKind.Gradient or FieldKind.Images or FieldKind.Multiline
            or FieldKind.Color or FieldKind.File or FieldKind.Folder or FieldKind.Zone or FieldKind.Font or FieldKind.Gpu
            or FieldKind.Instance or FieldKind.Adapter)
        { DockPanel.SetDock(label,Dock.Top); label.Width = double.NaN; }
        row.Children.Add(label);
        var input = MakeInput(f,FieldValue(tile,f));
        System.Windows.Automation.AutomationProperties.SetName(input,f.Label);
        row.Children.Add(input);
    }

    private FluentButton Tool(string caption,string hint,Action run)
    {
        var b = new FluentButton { Content = caption, ToolTip = hint, Style = (Style)FindResource("QuietButton"),
            Padding = new Thickness(7,4,7,4), MinWidth = 28, MinHeight = 28 };
        System.Windows.Automation.AutomationProperties.SetName(b,hint);
        b.Click += (_,_) => run();
        return b;
    }

    private FluentButton IconTool(string geometry,string hint,Action run)
    {
        var button = Tool("",hint,run);
        button.Content = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("ActionIcon"), Width = 14, Height = 14,
            Data = System.Windows.Media.Geometry.Parse(geometry)
        };
        return button;
    }

    private void ChildrenEditor(StackPanel body,HomeTile parent)
    {
        bool replace = parent.Kind == HomeTileKind.Unknown;
        var types = TileRegistry.All.Where(d => d.Kind != HomeTileKind.Unknown && ((_parentDraft == null && replace) || d.Kind != HomeTileKind.Container)).ToArray();
        var chooser = new AnimatedComboBox { Style = (Style)FindResource("TileChoice"), ItemsSource = types, SelectedIndex = 0 };
        System.Windows.Automation.AutomationProperties.SetName(chooser,"组件类型");
        var add = Tool(replace ? "替换组件" : "添加子组件","选择组件类型",() =>
        {
            if (chooser.SelectedItem is not TileDefinition d || _draft == null) return;
            if (replace)
            {
                var t = _draft;
                var replacement = new HomeTile(d.Kind,t.Column,t.Row,t.Width,t.Height) { Id = t.Id };
                if (t.Fractional) replacement = replacement.With("grid",t.Get("grid","1")).With("precise",t.Get("precise","false")).With("free",t.Get("free","false")).Place(t.X,t.Y,t.W,t.H);
                EditDraft(replacement.With("overlap",t.Get("overlap","false")).With("layer",t.Get("layer","0")));
                return;
            }
            if (_draft.Children.Length >= 24) { FormError.Text = "每个容器最多 24 个子组件"; return; }
            _parentDraft = _draft;
            _childIndex = _draft.Children.Length;
            EditDraft(d.Create());
        });
        DockPanel.SetDock(add,Dock.Right);
        body.Children.Add(new DockPanel { Children = { add,chooser } });
        for (int i = 0; i < parent.Children.Length; i++)
        {
            int index = i;
            var child = parent.Children[i];
            var row = new DockPanel();
            void Move(int shift)
            {
                if (_draft == null) return;
                var list = _draft.Children.ToList();
                int dest = index + shift;
                if (shift != 0 && (dest < 0 || dest >= list.Count)) return;
                list.RemoveAt(index);
                if (shift != 0) list.Insert(dest,child);
                _draft = _draft with { Children = list.ToArray() };
                RebuildForm(); QueuePreview();
            }
            foreach (var b in new[] { IconTool("M2,2 L12,12 M2,12 L12,2","移除",() => Move(0)),IconTool("M8,2 V14 M2,8 L8,14 14,8","下移",() => Move(1)),IconTool("M8,14 V2 M2,8 L8,2 14,8","上移",() => Move(-1)) })
            { DockPanel.SetDock(b,Dock.Right); row.Children.Add(b); }
            row.Children.Add(Tool(child.Get("title").Length == 0 ? child.Title : child.Get("title"),"编辑子组件",() =>
            {
                _parentDraft = _draft;
                _childIndex = index;
                EditDraft(child);
            }));
            body.Children.Add(row);
        }
    }
}
