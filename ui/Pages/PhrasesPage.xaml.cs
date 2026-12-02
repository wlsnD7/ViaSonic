using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using ViaSonic.Controls;

namespace ViaSonic.Pages;

public sealed partial class PhrasesPage : Page
{
    private static App A => App.Current;
    private readonly Debouncer _save = new();
    private readonly Dictionary<string, (Border Row, Button Play)> _rows = [];
    private readonly List<Seekbar> _bars = [];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _tick;
    private bool _init = true;

    /// <summary>音频文件时长，按路径和修改时间缓存，避免每次进页面都读文件。</summary>
    private static readonly Dictionary<string, (DateTime Mtime, double Len)> Durations = [];

    /// <summary>手动展开了进度条的音频条目；只在本次运行中记住。</summary>
    private static readonly HashSet<string> Expanded = [];

    /// <summary>
    /// 音频条目的进度条：播放中拖动跳到该位置，没在播放时拖动设下次播放的起点。
    /// 默认收起；播放时自动展开（Auto），停止后收回。
    /// </summary>
    private sealed class Seekbar(string id, Slider slider, TextBlock time)
    {
        public string Id => id;
        public Slider Slider => slider;
        public TextBlock Time => time;
        public FrameworkElement? Line;
        public Button? Toggle;
        public bool Dragging, Updating, Open, Auto, WasPlaying;
    }

    public PhrasesPage()
    {
        InitializeComponent();
        Bars.Collapse(ErrBar);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _init = true;
        SoundVol.Value = Math.Round(A.Num("sound_volume") * 100);
        SoundVolText.Text = $"{SoundVol.Value:0}%";
        SoundMonVol.Value = Math.Round(A.Num("sound_monitor_volume") * 100);
        SoundMonVolText.Text = $"{SoundMonVol.Value:0}%";
        _init = false;
        Rebuild();
        InitPlaylist();
        ShowErrors();
        A.HotkeyErrorsChanged += ShowErrors;
        A.Player.ActiveChanged += OnActiveChanged;
        _tick = DispatcherQueue.CreateTimer();
        _tick.Interval = TimeSpan.FromMilliseconds(200);
        _tick.Tick += (_, _) => App.Guard(() =>
        {
            UpdateProgress();
            if (_playlistTab && Pl.Playing) UpdatePlaylistProgress();
        });
        _tick.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        A.HotkeyErrorsChanged -= ShowErrors;
        A.Player.ActiveChanged -= OnActiveChanged;
        LeavePlaylist();
        _tick?.Stop();
    }

    private void ShowErrors()
    {
        var errs = A.HotkeyErrors.Where(kv => kv.Key.StartsWith("phrase:")).Select(kv => A.DescribeError(kv.Key, kv.Value)).ToList();
        ErrBar.Message = string.Join("\n", errs);
        ErrBar.IsOpen = errs.Count > 0;
    }

    private void OnActiveChanged() => A.Post(UpdateActive);

    /// <summary>正在播放的那一条高亮，播放按钮变成停止。</summary>
    private readonly Dictionary<string, bool> _shownActive = [];

    private void UpdateActive()
    {
        foreach (var (id, (row, play)) in _rows)
        {
            bool on = A.Player.IsActive(id);
            // 只在状态变了时更新：提示框正显示时反复替换 ToolTip 可能让 WinUI 出错
            if (_shownActive.TryGetValue(id, out var was) && was == on) continue;
            _shownActive[id] = on;
            row.BorderBrush = (Brush)Application.Current.Resources[on ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush"];
            ((FontIcon)play.Content).Glyph = on ? "" : "";
            ToolTipService.SetToolTip(play, on ? T("停止") : T("播放"));
            AutomationProperties.SetName(play, on ? T("停止") : T("播放"));
        }
    }

    private void Rebuild(string? focusId = null)
    {
        List.Items.Clear();
        _rows.Clear();
        _shownActive.Clear();
        _bars.Clear();
        var phrases = A.Phrases;
        for (int i = 0; i < phrases.Count; i++)
        {
            var row = BuildRow(phrases[i]!.AsObject(), i, phrases.Count, out var box);
            List.Items.Add(row);
            if (phrases[i].Str("id") == focusId)
                box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        }
        Empty.Visibility = phrases.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateActive();
        UpdateProgress();
    }

    // ------------------------------------------------------------------ 进度条
    private static string Clock(double sec)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, sec));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    private void UpdateProgress()
    {
        var player = A.Player;
        foreach (var b in _bars)
        {
            if (b.Dragging) continue;
            var pr = player.Progress(b.Id);
            bool playing = pr != null;
            if (playing != b.WasPlaying)
            {
                b.WasPlaying = playing;
                if (playing && !b.Open) { b.Auto = true; SetOpen(b, true); }
                else if (!playing && b.Auto) { b.Auto = false; SetOpen(b, false); }
            }
            if (pr is { } x && x.Len > 0) b.Slider.Maximum = x.Len;
            SetBar(b, pr?.Pos ?? player.StartOf(b.Id));
        }
    }

    private static void SetBar(Seekbar b, double pos)
    {
        b.Updating = true;
        b.Slider.Value = Math.Min(pos, b.Slider.Maximum);
        b.Updating = false;
        b.Time.Text = $"{Clock(b.Slider.Value)} / {Clock(b.Slider.Maximum)}";
    }

    private static void SetOpen(Seekbar b, bool open)
    {
        b.Open = open;
        if (b.Line != null) b.Line.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (b.Toggle == null) return;
        ((FontIcon)b.Toggle.Content).Glyph = open ? "\uE70E" : "\uE70D";
        ToolTipService.SetToolTip(b.Toggle, open ? T("收起") : T("展开"));
        AutomationProperties.SetName(b.Toggle, open ? T("收起") : T("展开"));
    }

    /// <summary>点箭头：展开 / 收起看到的状态，之后不再随播放自动收回。</summary>
    private static void ToggleOpen(Seekbar b)
    {
        b.Auto = false;
        SetOpen(b, !b.Open);
        if (b.Open) Expanded.Add(b.Id);
        else Expanded.Remove(b.Id);
    }

    private static void SeekTo(Seekbar b)
    {
        var player = A.Player;
        if (player.IsSound(b.Id)) player.Seek(b.Id, b.Slider.Value);
        else player.SetStart(b.Id, b.Slider.Value);
    }

    private Seekbar NewSeekbar(string id, string audio)
    {
        var slider = new Slider { Minimum = 0, Maximum = 1, StepFrequency = 0.1, IsThumbToolTipEnabled = false, IsEnabled = false };
        AutomationProperties.SetName(slider, T("进度"));
        var time = new TextBlock
        {
            Text = "0:00 / 0:00", VerticalAlignment = VerticalAlignment.Center, MinWidth = 96, TextAlignment = TextAlignment.Right,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };
        var b = new Seekbar(id, slider, time);
        slider.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => b.Dragging = true), true);
        void EndDrag()
        {
            if (!b.Dragging) return;
            b.Dragging = false;
            SeekTo(b);
        }
        slider.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => EndDrag()), true);
        slider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndDrag()), true);
        slider.ValueChanged += (_, e) =>
        {
            if (b.Updating) return;
            time.Text = $"{Clock(e.NewValue)} / {Clock(slider.Maximum)}";
            if (!b.Dragging) SeekTo(b); // 键盘方向键
        };
        _ = LoadDuration(b, audio);
        return b;
    }

    private async Task LoadDuration(Seekbar b, string path)
    {
        double len;
        try
        {
            var mtime = File.GetLastWriteTimeUtc(path);
            lock (Durations)
                if (Durations.TryGetValue(path, out var hit) && hit.Mtime == mtime) len = hit.Len;
                else len = -1;
            if (len < 0)
            {
                len = await Task.Run(() => Audio.AudioDecode.Duration(path).TotalSeconds);
                lock (Durations) Durations[path] = (mtime, len);
            }
        }
        catch { return; } // 文件不存在或无法读取：进度条保持禁用
        if (len <= 0) return;
        b.Slider.Maximum = len;
        b.Slider.IsEnabled = true;
        if (!b.Dragging) SetBar(b, A.Player.Progress(b.Id)?.Pos ?? A.Player.StartOf(b.Id));
    }

    private static Button IconButton(string glyph, string tip, RoutedEventHandler? click = null)
    {
        var b = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 14 }, Padding = new Thickness(10, 8, 10, 8) };
        ToolTipService.SetToolTip(b, tip);
        AutomationProperties.SetName(b, tip);
        if (click != null) b.Click += click;
        return b;
    }

    private static T At<T>(T el, int col) where T : FrameworkElement
    {
        Grid.SetColumn(el, col);
        el.VerticalAlignment = VerticalAlignment.Center;
        return el;
    }

    private Border BuildRow(JsonObject p, int index, int count, out TextBox box)
    {
        var id = p.Str("id");
        var audio = p.Str("audio");
        bool isAudio = audio.Length > 0;

        var grid = new Grid { ColumnSpacing = 8 };
        foreach (var w in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, new GridLength(40), new GridLength(170), new GridLength(40), GridLength.Auto })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });

        var play = IconButton("", T("播放"), (_, _) =>
        {
            var player = A.Player;
            if (!isAudio && !player.IsSound(id) && player.IsActive(id)) A.Speaker.StopSpeech();
            else A.PlayPhrase(p);
        });
        grid.Children.Add(At(play, 0));
        grid.Children.Add(At(new FontIcon
        {
            Glyph = isAudio ? "" : "", FontSize = 14,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        }, 1));

        // 文字条目编辑朗读的文字；音频条目编辑名称，留空时显示文件名
        var key = isAudio ? "name" : "text";
        var text = new TextBox { Text = p.Str(key) };
        if (isAudio)
        {
            text.PlaceholderText = Path.GetFileName(audio) + (File.Exists(audio) ? "" : T("（文件不存在）"));
            ToolTipService.SetToolTip(text, audio);
        }
        void Save()
        {
            var t = text.Text.Trim();
            if (t == p.Str(key)) return;
            p[key] = t;
            A.Commit("phrases");
        }
        text.LostFocus += (_, _) => Save();
        text.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Save(); } };
        box = text;
        grid.Children.Add(At(text, 2));

        var hk = new HotkeyButton { Value = p.Str("hotkey") };
        hk.HotkeyChanged += v => { p["hotkey"] = v; A.Commit("phrases"); };
        ToolTipService.SetToolTip(hk, T("Backspace 清除"));
        grid.Children.Add(At(hk, 3));

        var loop = new ToggleButton
        {
            Content = new FontIcon { Glyph = "", FontSize = 14 }, Padding = new Thickness(10, 8, 10, 8),
            IsChecked = p.Bool("loop"),
        };
        ToolTipService.SetToolTip(loop, T("循环"));
        AutomationProperties.SetName(loop, T("循环"));
        loop.Click += (_, _) => { p["loop"] = loop.IsChecked == true; A.Commit("phrase_props"); };
        grid.Children.Add(At(loop, 4));

        if (isAudio)
        {

            var volText = new TextBlock { MinWidth = 40, VerticalAlignment = VerticalAlignment.Center };
            var vol = new Slider
            {
                Width = 120, Minimum = 0, Maximum = 150, StepFrequency = 5, VerticalAlignment = VerticalAlignment.Center,
                Value = Math.Round(p.Num("volume") * 100),
            };
            volText.Text = $"{vol.Value:0}%";
            ToolTipService.SetToolTip(vol, T("音量"));
            AutomationProperties.SetName(vol, T("音量"));
            vol.ValueChanged += (_, e) =>
            {
                volText.Text = $"{e.NewValue:0}%";
                p["volume"] = Math.Round(e.NewValue / 100.0, 2);
                A.Commit("phrase_props");
            };
            var volPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            volPanel.Children.Add(vol);
            volPanel.Children.Add(volText);
            grid.Children.Add(At(volPanel, 5));

            // 第二行：进度条从名称框左边一直到行尾，时间贴右
            grid.RowDefinitions.Add(new RowDefinition());
            grid.RowDefinitions.Add(new RowDefinition());
            var bar = NewSeekbar(id, audio);
            var line = new Grid { ColumnSpacing = 12 };
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(bar.Time, 1);
            line.Children.Add(bar.Slider);
            line.Children.Add(bar.Time);
            Grid.SetRow(line, 1);
            Grid.SetColumnSpan(line, 6);
            grid.Children.Add(At(line, 2));
            bar.Line = line;
            bar.Toggle = IconButton("\uE70D", T("展开"), (_, _) => ToggleOpen(bar));
            // 只显示箭头：平时没有背景和边框，鼠标移上去才有浅色底
            bar.Toggle.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            bar.Toggle.BorderThickness = new Thickness(0);
            foreach (var (res, brush) in new[] { ("ButtonBackgroundPointerOver", "SubtleFillColorSecondaryBrush"), ("ButtonBackgroundPressed", "SubtleFillColorTertiaryBrush") })
                bar.Toggle.Resources[res] = Application.Current.Resources[brush];
            foreach (var res in new[] { "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed" })
                bar.Toggle.Resources[res] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            grid.Children.Add(At(bar.Toggle, 6));
            SetOpen(bar, Expanded.Contains(id));
            _bars.Add(bar);
        }

        grid.Children.Add(At(MoreButton(p, id, index, count, isAudio, text), 7));

        // 左边的把手：按住拖动排序（ListView 自己处理拖动）
        var grip = new FontIcon
        {
            Glyph = "", FontSize = 14, Margin = new Thickness(2, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };
        ToolTipService.SetToolTip(grip, T("拖动"));
        var outer = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() } };
        Grid.SetColumn(grid, 1);
        outer.Children.Add(grip);
        outer.Children.Add(grid);

        var row = new Border { Style = (Style)Application.Current.Resources["Card"], Padding = new Thickness(8, 6, 8, 6), Child = outer, Tag = id };
        _rows[id] = (row, play);
        return row;
    }

    /// <summary>用当前引擎合成这条文字常用语，存成 wav / mp3。</summary>
    private async Task ExportPhrase(JsonObject p, string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        var name = p.Str("name") is { Length: > 0 } n ? n : text.Length > 20 ? text[..20] : text;
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = name };
        picker.FileTypeChoices.Add(T("WAV 音频"), [".wav"]);
        picker.FileTypeChoices.Add(T("MP3 音频"), [".mp3"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, A.Main.Hwnd);
        var file = await picker.PickSaveFileAsync();
        if (file == null) return;
        try
        {
            var clip = await A.Speaker.SynthAsync(text);
            await Task.Run(() => Audio.AudioEncode.Save(clip, file.Path));
        }
        catch (Exception e)
        {
            try { if (File.Exists(file.Path) && new FileInfo(file.Path).Length == 0) File.Delete(file.Path); } catch { }
            Log.Error(T("导出失败：{0}", e.Message));
            A.Main.ShowError(T("导出失败：{0}", e.Message));
        }
    }

    private Button MoreButton(JsonObject p, string id, int index, int count, bool isAudio, TextBox text)
    {
        var menu = new MenuFlyout();
        MenuFlyoutItem Item(string label, string glyph, RoutedEventHandler click, bool enabled = true)
        {
            var it = new MenuFlyoutItem { Text = label, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            it.Click += click;
            menu.Items.Add(it);
            return it;
        }
        Item(T("上移"), "", (_, _) => Move(index, -1), index > 0);
        Item(T("下移"), "", (_, _) => Move(index, 1), index < count - 1);
        if (!isAudio)
        {
            var export = Item(T("导出音频"), "", async (_, _) => await ExportPhrase(p, text.Text));
            menu.Opening += (_, _) => export.IsEnabled = text.Text.Trim().Length > 0; // 文字为空时不能导出
        }
        if (isAudio)
            Item(T("更换文件"), "", async (_, _) =>
            {
                var file = (await PickAudio(false)).FirstOrDefault();
                if (file == null) return;
                p["audio"] = file;
                A.Commit("phrases");
                Rebuild();
            });
        menu.Items.Add(new MenuFlyoutSeparator());
        Item(T("删除"), "", async (_, _) =>
        {
            var shown = text.Text.Length > 0 ? text.Text : text.PlaceholderText;
            var dlg = new ContentDialog
            {
                Title = T("删除？"),
                Content = string.IsNullOrWhiteSpace(shown) ? null : shown,
                PrimaryButtonText = T("删除"),
                CloseButtonText = T("取消"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
                RequestedTheme = A.Main.Theme,
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            A.Player.StopSound(id);
            var arr = A.Phrases;
            var node = arr.FirstOrDefault(x => x.Str("id") == id);
            if (node != null) arr.Remove(node);
            A.Commit("phrases");
            Rebuild();
        });
        var more = IconButton("", T("更多"));
        more.Flyout = menu;
        return more;
    }

    private static readonly string[] AudioTypes = [".wav", ".mp3", ".flac", ".ogg", ".m4a"];

    private static async Task<List<string>> PickAudio(bool multiple)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        foreach (var t in AudioTypes) picker.FileTypeFilter.Add(t);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, A.Main.Hwnd);
        if (!multiple) return await picker.PickSingleFileAsync() is { } f ? [f.Path] : [];
        return (await picker.PickMultipleFilesAsync()).Select(f => f.Path).ToList();
    }

    private void AddAudio(IEnumerable<string> paths)
    {
        int n = 0;
        foreach (var path in paths)
        {
            var p = App.NewPhrase();
            p["audio"] = path;
            A.Phrases.Add((JsonNode)p);
            n++;
        }
        if (n == 0) return;
        A.Commit("phrases");
        Rebuild();
    }

    /// <summary>拖动排序完成：按列表里的新顺序重排配置。</summary>
    private void List_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        var arr = A.Phrases;
        var byId = arr.OfType<JsonObject>().ToDictionary(x => x.Str("id"));
        var order = List.Items.OfType<Border>().Select(b => (string)b.Tag).Where(byId.ContainsKey).ToList();
        if (order.Count != arr.Count) { Rebuild(); return; }
        var clones = order.Select(id => (JsonNode)byId[id].DeepClone()).ToList();
        arr.Clear();
        foreach (var n in clones) arr.Add(n);
        A.Commit("phrases");
        Rebuild();
    }

    private void Move(int index, int step)
    {
        var arr = A.Phrases;
        int j = index + step;
        if (j < 0 || j >= arr.Count) return;
        var a = arr[index]!.DeepClone();
        var b = arr[j]!.DeepClone();
        arr[index] = b;
        arr[j] = a;
        A.Commit("phrases");
        Rebuild();
    }

    private void AddText_Click(object sender, RoutedEventArgs e)
    {
        var p = App.NewPhrase();
        A.Phrases.Add((JsonNode)p);
        A.Commit("phrases");
        Rebuild(p.Str("id"));
    }

    private async void AddAudio_Click(object sender, RoutedEventArgs e) => AddAudio(await PickAudio(true));

    private void StopAll_Click(object sender, RoutedEventArgs e) => A.Speaker.Stop();

    private void SoundVol_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (SoundVolText == null) return;
        SoundVolText.Text = $"{e.NewValue:0}%";
        if (!_init) _save.Run(() => A.Set("sound_volume", Math.Round(SoundVol.Value / 100.0, 2)));
    }

    private readonly Debouncer _saveMon = new();

    private void SoundMonVol_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (SoundMonVolText == null) return;
        SoundMonVolText.Text = $"{e.NewValue:0}%";
        if (!_init) _saveMon.Run(() => A.Set("sound_monitor_volume", Math.Round(SoundMonVol.Value / 100.0, 2)));
    }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems)) e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void Page_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var ok = new List<string>();
        var bad = new List<string>();
        foreach (var it in items)
        {
            if (it is StorageFile f && AudioTypes.Contains(Path.GetExtension(f.Path).ToLowerInvariant())) ok.Add(f.Path);
            else bad.Add(it.Name);
        }
        if (_playlistTab) AddTracks(ok); // 播放列表标签开着时拖进播放列表
        else AddAudio(ok);
        if (bad.Count > 0) A.Main.ShowError(T("不支持的文件：{0}", string.Join(", ", bad)));
    }
}
