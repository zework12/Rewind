using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Rewind.Services;
using Rewind.Services.Stats;

namespace Rewind.Views;

/// <summary>Second-level pages of the panel: statistics and game filters.</summary>
public partial class OverlayWindow
{
    private readonly Dictionary<string, (TextBlock Value, Border Box, TextBlock Tick)> _metricRows = new();
    private bool _statsPageOpen;
    private DispatcherTimer? _saveTimer;
    private AppSettings? _draft;
    private TextBlock? _fpsNote;
    private Button? _fpsGrant;
    private DockPanel? _modeCycler;

    private void ShowMainPage()
    {
        LeaveSubPage();
        SubScroll.Visibility = Visibility.Collapsed;
        MainScroll.Visibility = Visibility.Visible;
        BackButton.Visibility = Visibility.Collapsed;
        HeaderTitle.Text = "Rewind";
        UpdateState();
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => ShowMainPage();

    private void EnterSubPage(string title)
    {
        LeaveSubPage();
        SubPage.Children.Clear();
        HeaderTitle.Text = title;
        BackButton.Visibility = Visibility.Visible;
        MainScroll.Visibility = Visibility.Collapsed;
        SubScroll.Visibility = Visibility.Visible;
        SubScroll.ScrollToTop();
    }

    private void LeaveSubPage()
    {
        FlushDraft();
        if (_statsPageOpen)
        {
            StatsSampler.Instance.Updated -= OnStatsUpdated;
            StatsSampler.Instance.Release(this);
            _statsPageOpen = false;
        }
        _metricRows.Clear();
    }

    // ------------------------------------------------------------------ statistics

    private void ShowStatsPage()
    {
        EnterSubPage("Статистика");
        var s = _controller.Settings;

        var visible = new CheckBox { Style = (Style)FindResource("Switch"), IsHitTestVisible = false, Focusable = false, IsChecked = s.StatsVisible, VerticalAlignment = VerticalAlignment.Center };
        SubPage.Children.Add(Row("", "Показывать поверх игры", $"{s.StatsHotkey} — показать или скрыть", visible, () =>
        {
            visible.IsChecked = visible.IsChecked != true;
            Change(x => x.StatsVisible = visible.IsChecked == true, persistNow: true);
        }));

        _fpsNote = new TextBlock { FontSize = 12, Foreground = (Brush)FindResource("VoiceBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 4, 12, 4), Visibility = Visibility.Collapsed };
        _fpsGrant = new Button { Content = "Разрешить счётчик кадров", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(12, 4, 12, 8), Visibility = Visibility.Collapsed };
        _fpsGrant.Click += (_, _) => GrantFramePermission();
        SubPage.Children.Add(_fpsNote);
        SubPage.Children.Add(_fpsGrant);

        _modeCycler = (DockPanel)Cycler("Набор показателей", ["Базовый", "Расширенный", "Свой"], ["basic", "extended", "custom"], s.StatsMode,
            v => Change(x => x.StatsMode = v, persistNow: true, after: RefreshMetricChecks));
        SubPage.Children.Add(_modeCycler);

        foreach (var group in StatMetrics.All.GroupBy(m => m.Group))
        {
            SubPage.Children.Add(new TextBlock { Text = group.Key, Style = (Style)FindResource("SectionLabel") });
            foreach (var m in group) SubPage.Children.Add(MetricRow(m));
        }
        SubPage.Children.Add(new TextBlock
        {
            Text = "Задержка ПК и задержка мыши измеряются только в играх с поддержкой NVIDIA Reflex и в Rewind недоступны",
            FontSize = 12,
            Foreground = (Brush)FindResource("FaintBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 8, 12, 0),
        });

        SubPage.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("LineBrush"), Margin = new Thickness(12, 16, 12, 0) });
        SubPage.Children.Add(new TextBlock { Text = "Вид", Style = (Style)FindResource("SectionLabel") });
        SubPage.Children.Add(Cycler("Положение", ["Сверху справа", "Сверху слева", "Снизу справа", "Снизу слева"],
            ["topright", "topleft", "bottomright", "bottomleft"], s.StatsCorner, v => Change(x => x.StatsCorner = v, persistNow: true)));
        SubPage.Children.Add(Cycler("Расположение", ["В одну строку", "В столбец"], ["row", "column"], s.StatsLayout,
            v => Change(x => x.StatsLayout = v, persistNow: true)));
        SubPage.Children.Add(Cycler("Размер шрифта", ["Мелкий", "Обычный", "Крупный"], ["small", "normal", "large"], s.StatsSize,
            v => Change(x => x.StatsSize = v, persistNow: true)));
        SubPage.Children.Add(Cycler("Цвет шрифта", ["Белый", "Зелёный", "Жёлтый", "Голубой"], ["white", "green", "yellow", "cyan"], s.StatsColor,
            v => Change(x => x.StatsColor = v, persistNow: true)));
        SubPage.Children.Add(SliderRow("Непрозрачность фона", 0, 100, s.StatsBackground, v => Change(x => x.StatsBackground = v)));

        StatsSampler.Instance.Updated += OnStatsUpdated;
        StatsSampler.Instance.Acquire(this);
        _statsPageOpen = true;
        RefreshMetricChecks();
        OnStatsUpdated();
    }

    private UIElement MetricRow(StatMetric m)
    {
        var tick = new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var box = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1.5), Child = tick, Margin = new Thickness(3, 0, 17, 0) };
        var value = new TextBlock { FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 12, Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, Text = "—" };
        var dock = new DockPanel();
        DockPanel.SetDock(box, Dock.Left);
        DockPanel.SetDock(value, Dock.Right);
        dock.Children.Add(box);
        dock.Children.Add(value);
        dock.Children.Add(new TextBlock { Text = m.Title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        var b = new Button { Style = (Style)FindResource("RowButton"), Content = dock, Padding = new Thickness(0) };
        b.Click += (_, _) => Change(x =>
        {
            var list = StatsHudWindow.Selected(x).ToList();
            if (!list.Remove(m.Key)) list.Add(m.Key);
            // Keep the order of the full list so the counter does not shuffle.
            x.StatsCustom = StatMetrics.All.Select(a => a.Key).Where(list.Contains).ToList();
            x.StatsMode = "custom";
        }, persistNow: true, after: () =>
        {
            RefreshMetricChecks();
            // The set selector shows the mode.
            if (_modeCycler?.Tag is Action<string> setMode) setMode("custom");
        });
        _metricRows[m.Key] = (value, box, tick);
        return b;
    }

    private void RefreshMetricChecks()
    {
        var selected = StatsHudWindow.Selected(Current);
        foreach (var (key, row) in _metricRows)
        {
            var on = selected.Contains(key);
            row.Box.Background = on ? (Brush)FindResource("PrimaryFillBrush") : Brushes.Transparent;
            row.Box.BorderBrush = on ? (Brush)FindResource("PrimaryFillBrush") : (Brush)FindResource("FaintBrush");
            row.Tick.Foreground = (Brush)FindResource("OnPrimaryBrush");
            row.Tick.Visibility = on ? Visibility.Visible : Visibility.Hidden;
        }
    }

    private void OnStatsUpdated() => Dispatcher.InvokeAsync(() =>
    {
        if (!_statsPageOpen) return;
        var values = StatsSampler.Instance.Values;
        foreach (var (key, row) in _metricRows) row.Value.Text = values.TryGetValue(key, out var v) ? v : "Н/Д";
        var frames = StatsSampler.Instance.Frames;
        if (_fpsNote is null || _fpsGrant is null) return;
        _fpsNote.Visibility = frames.Problem is null ? Visibility.Collapsed : Visibility.Visible;
        _fpsNote.Text = frames.NeedsPermission
            ? "Чтобы считать кадры в играх, Windows требует разрешения: Rewind добавит вашу учётную запись в группу «Пользователи журналов производительности». Потребуется подтверждение администратора и повторный вход в систему"
            : frames.Problem ?? "";
        _fpsGrant.Visibility = frames.NeedsPermission ? Visibility.Visible : Visibility.Collapsed;
    });

    private void GrantFramePermission()
    {
        _pinned = true;
        try
        {
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                $"-NoProfile -WindowStyle Hidden -Command \"Add-LocalGroupMember -SID 'S-1-5-32-559' -Member '{user.Replace("'", "''")}' -ErrorAction SilentlyContinue\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(15000);
            if (p?.ExitCode == 0)
            {
                _fpsNote!.Text = "Готово. Выйдите из системы и войдите снова (или перезагрузите компьютер), после этого счётчик кадров заработает";
                _fpsGrant!.Visibility = Visibility.Collapsed;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The administrator prompt was declined.
        }
        finally
        {
            _pinned = false;
            Activate();
        }
    }

    // ------------------------------------------------------------------ filters

    private void ShowRecordPage()
    {
        EnterSubPage("Запись");
        void Option(string key, string title, string subtitle)
        {
            var current = _controller.Settings.RecordPriority == key;
            var dot = new Border
            {
                Width = 16, Height = 16, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1.5),
                Margin = new Thickness(4, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center,
                Background = current ? (Brush)FindResource("PrimaryFillBrush") : Brushes.Transparent,
                BorderBrush = current ? (Brush)FindResource("PrimaryFillBrush") : (Brush)FindResource("FaintBrush"),
            };
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = title, FontSize = 13 });
            text.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 1, 0, 0), TextWrapping = TextWrapping.Wrap });
            var dock = new DockPanel();
            DockPanel.SetDock(dot, Dock.Left);
            dock.Children.Add(dot);
            dock.Children.Add(text);
            var b = new Button { Style = (Style)FindResource("RowButton"), Content = dock };
            b.Click += (_, _) =>
            {
                Change(x => x.RecordPriority = key, persistNow: true);
                _ = _controller.ToggleRecordingAsync();
                HidePanel();
            };
            SubPage.Children.Add(b);
        }
        SubPage.Children.Add(new TextBlock { Text = "Начать запись", Style = (Style)FindResource("SectionLabel") });
        Option("video", "Плавное видео", "Запись получает видеокарту первой. Видео без рывков, игра может подтормаживать.");
        Option("game", "Плавная игра", "Игра получает видеокарту первой. При нагрузке в видео возможны пропуски кадров.");
        SubPage.Children.Add(new TextBlock
        {
            Text = $"Клавиша {_controller.Settings.RecordHotkey} начинает запись в последнем выбранном режиме.",
            FontSize = 12, Foreground = (Brush)FindResource("MutedBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 10, 16, 4),
        });
    }

    private void ShowFiltersPage()
    {
        EnterSubPage("Игровые фильтры");
        var s = _controller.Settings;

        var on = new CheckBox { Style = (Style)FindResource("Switch"), IsHitTestVisible = false, Focusable = false, IsChecked = s.FilterEnabled, VerticalAlignment = VerticalAlignment.Center };
        SubPage.Children.Add(Row("", "Фильтр", "На весь экран, для игр в окне и без рамки", on, () =>
        {
            on.IsChecked = on.IsChecked != true;
            Change(x => x.FilterEnabled = on.IsChecked == true, persistNow: true);
        }));

        SubPage.Children.Add(new TextBlock { Text = "Эффект", Style = (Style)FindResource("SectionLabel") });
        var presetRows = new List<(string Key, Border Dot)>();
        void MarkPreset(string key)
        {
            foreach (var (k, dot) in presetRows)
            {
                dot.Background = k == key ? (Brush)FindResource("PrimaryFillBrush") : Brushes.Transparent;
                dot.BorderBrush = k == key ? (Brush)FindResource("PrimaryFillBrush") : (Brush)FindResource("FaintBrush");
            }
        }
        foreach (var p in ScreenFilter.Presets)
        {
            var dot = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1.5), Margin = new Thickness(4, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center };
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = p.Title, FontSize = 13 });
            text.Children.Add(new TextBlock { Text = p.Description, FontSize = 12, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
            var dock = new DockPanel();
            DockPanel.SetDock(dot, Dock.Left);
            dock.Children.Add(dot);
            dock.Children.Add(text);
            var b = new Button { Style = (Style)FindResource("RowButton"), Content = dock };
            var key = p.Key;
            b.Click += (_, _) =>
            {
                Change(x =>
                {
                    x.FilterPreset = key;
                    x.FilterEnabled = true;
                }, persistNow: true);
                on.IsChecked = true;
                MarkPreset(key);
            };
            presetRows.Add((p.Key, dot));
            SubPage.Children.Add(b);
        }
        MarkPreset(s.FilterPreset);

        SubPage.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("LineBrush"), Margin = new Thickness(12, 12, 12, 0) });
        SubPage.Children.Add(new TextBlock { Text = "Настройка", Style = (Style)FindResource("SectionLabel") });
        var sliders = new List<Slider>();
        Slider Add(string title, int min, int max, int value, Action<AppSettings, int> set)
        {
            var row = SliderRow(title, min, max, value, v => Change(x =>
            {
                set(x, v);
                x.FilterEnabled = true;
            }, after: () => on.IsChecked = true));
            SubPage.Children.Add(row);
            var slider = (Slider)((FrameworkElement)row).Tag;
            sliders.Add(slider);
            return slider;
        }
        var intensity = Add("Сила эффекта", 0, 100, s.FilterIntensity, (x, v) => x.FilterIntensity = v);
        var bright = Add("Яркость", -100, 100, s.FilterBrightness, (x, v) => x.FilterBrightness = v);
        var contrast = Add("Контраст", -100, 100, s.FilterContrast, (x, v) => x.FilterContrast = v);
        var sat = Add("Насыщенность", -100, 100, s.FilterSaturation, (x, v) => x.FilterSaturation = v);
        var temp = Add("Температура", -100, 100, s.FilterTemperature, (x, v) => x.FilterTemperature = v);

        var reset = new Button { Content = "Сбросить настройку", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(12, 12, 12, 0) };
        reset.Click += (_, _) =>
        {
            intensity.Value = 100;
            bright.Value = contrast.Value = sat.Value = temp.Value = 0;
            Change(x =>
            {
                x.FilterIntensity = 100;
                x.FilterBrightness = x.FilterContrast = x.FilterSaturation = x.FilterTemperature = 0;
            }, persistNow: true);
        };
        SubPage.Children.Add(reset);
    }

    // ------------------------------------------------------------------ shared controls and saving

    /// <summary>Settings with the not yet saved changes of this page.</summary>
    private AppSettings Current => _draft ?? _controller.Settings;

    /// <summary>Applies a change at once (filter, counter), saves it a moment later unless asked to save now.</summary>
    private void Change(Action<AppSettings> edit, bool persistNow = false, Action? after = null)
    {
        _draft ??= _controller.Settings.Clone();
        edit(_draft);
        if (persistNow)
        {
            FlushDraft();
        }
        else
        {
            ScreenFilter.Apply(_draft);
            _saveTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => FlushDraft(), Dispatcher);
            _saveTimer.Stop();
            _saveTimer.Start();
        }
        after?.Invoke();
    }

    private void FlushDraft()
    {
        _saveTimer?.Stop();
        if (_draft is null) return;
        var d = _draft;
        _draft = null;
        _controller.ApplySettings(d);
    }

    private UIElement Cycler(string title, string[] labels, string[] values, string current, Action<string> onChange)
    {
        var index = Math.Max(0, Array.IndexOf(values, current));
        var label = new TextBlock { Text = labels[index], FontSize = 13, Width = 130, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Button Arrow(string glyph, int step)
        {
            var b = new Button { Style = (Style)FindResource("IconButton"), Content = glyph, FontSize = 12, Width = 28, Height = 28 };
            b.Click += (_, _) =>
            {
                index = (index + step + values.Length) % values.Length;
                label.Text = labels[index];
                onChange(values[index]);
            };
            return b;
        }
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(Arrow("", -1));
        right.Children.Add(label);
        right.Children.Add(Arrow("", 1));
        var dock = new DockPanel { Margin = new Thickness(12, 6, 4, 6) };
        // Lets other rows set the shown value without firing onChange (metric ticks switch the set to "Свой").
        dock.Tag = (Action<string>)(v =>
        {
            var i = Array.IndexOf(values, v);
            if (i < 0) return;
            index = i;
            label.Text = labels[i];
        });
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(right);
        dock.Children.Add(new TextBlock { Text = title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
        return dock;
    }

    private UIElement SliderRow(string title, int min, int max, int value, Action<int> onChange)
    {
        var number = new TextBlock { Text = value.ToString(), FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 12, Width = 36, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("MutedBrush") };
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, SmallChange = 1, LargeChange = 10, IsSnapToTickEnabled = true, TickFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
        slider.ValueChanged += (_, e) =>
        {
            number.Text = ((int)e.NewValue).ToString();
            onChange((int)e.NewValue);
        };
        var top = new TextBlock { Text = title, FontSize = 14 };
        var line = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(number, Dock.Right);
        line.Children.Add(number);
        line.Children.Add(slider);
        var panel = new StackPanel { Margin = new Thickness(12, 6, 12, 6) };
        panel.Children.Add(top);
        panel.Children.Add(line);
        panel.Tag = slider; // for callers that reset it
        return panel;
    }
}
