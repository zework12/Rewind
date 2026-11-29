using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Rewind.Editing;
using Rewind.Services;
using Rewind.Utilities;

namespace Rewind.Views;

/// <summary>
/// Video editor: clips from the library are cut into fragments on a magnetic timeline, reordered, trimmed,
/// balanced per audio lane and rendered to MP4. The edit is kept between sessions.
/// </summary>
public partial class EditorWindow : Window
{
    private static readonly string[] VideoExtensions = { ".mp4", ".mkv", ".mov", ".m4v", ".webm", ".avi", ".ts" };
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private static EditorWindow? _instance;

    private readonly AppSettings _settings;
    private readonly EditProject _project = new();
    private readonly Dictionary<string, MediaSource> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MediaElement> _videos = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimelineView _timeline;
    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _gestureTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Stopwatch _sinceCorrection = Stopwatch.StartNew();
    private readonly Queue<string> _pending = new();
    private readonly List<(Slider Slider, TextBlock Percent)> _segSliders = new();

    private TimelineAudioEngine? _engine;
    private MediaElement? _active;
    private int _activeIndex = -1;
    private int _prerolled = -1;
    private bool _playing;
    private bool _loading;
    private bool _updatingInspector;
    private bool _gainGesture;
    private bool _updatingScroll;
    private CancellationTokenSource? _exportCts;
    private string? _lastExport;

    private EditorWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        WindowFrame.Apply(this);
        CaptionHost.Content = WindowFrame.CreateCaptionButtons(this);

        _timeline = new TimelineView(k => (Brush)FindResource(k));
        TimelineHost.Children.Insert(0, _timeline);
        _timeline.Bind(_project, _sources);
        _timeline.SeekRequested += t => SeekTo(t);
        _timeline.SelectionChanged += _ => UpdateInspector();
        _timeline.ViewChanged += UpdateScrollBar;
        _timeline.GestureStarted += () => { if (_playing) SetPlaying(false); };
        PlayheadLine.Height = TimelineView.TotalHeight - TimelineView.RulerHeight + 13;
        Canvas.SetTop(PlayheadLine, 0);

        BuildLaneHeaders();
        BuildKeys();
        BuildSegmentGains();

        _project.Changed += OnProjectChanged;

        _tick = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
        _tick.Tick += (_, _) => OnTick();
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); Save(); };
        _gestureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _gestureTimer.Tick += (_, _) => { _gestureTimer.Stop(); _gainGesture = false; };

        Drop += OnDrop;
        DragOver += OnDragOver;
        PreviewKeyDown += OnKey;
        Loaded += async (_, _) => await StartAsync();
        Closing += (_, _) => Save();
        Closed += (_, _) => Cleanup();
    }

    /// <summary>Shows the editor (one per app) and appends <paramref name="clips"/> to its timeline.</summary>
    public static EditorWindow Open(AppSettings settings, Window? owner, params string[] clips)
    {
        var w = _instance;
        if (w is null)
        {
            w = _instance = new EditorWindow(settings);
            w.Show();
        }
        else
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
        }
        if (clips.Length > 0) w.Enqueue(clips);
        return w;
    }

    // ================================================================ loading

    private async Task StartAsync()
    {
        try
        {
            _engine = new TimelineAudioEngine();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException
                                       or NAudio.MmException)
        {
            Logger.Error("Editor: audio output unavailable", ex);
            SetStatus("Устройство вывода звука недоступно, просмотр будет без звука.", error: true);
        }

        if (File.Exists(EditProject.DefaultPath))
        {
            try
            {
                var paths = ProjectSources(EditProject.DefaultPath);
                _loading = true;
                foreach (var p in paths) await PrepareSourceAsync(p);
                var missing = _project.Load(EditProject.DefaultPath);
                if (missing > 0)
                    SetStatus($"{missing} {TimeFormat.Plural(missing, "фрагмент удалён", "фрагмента удалены", "фрагментов удалены")}: исходные клипы больше не существуют.");
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException
                                           or UnauthorizedAccessException)
            {
                Logger.Warn($"Editor: saved project not restored: {ex.Message}");
            }
            finally
            {
                _loading = false;
            }
        }
        MediaSource.CleanupCache(_project.Segments.Select(s => s.Source));
        OnProjectChanged();
        _timeline.ZoomToFit();
        _tick.Start();
        await DrainQueueAsync();
    }

    private static IEnumerable<string> ProjectSources(string path)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("Segments", out var segs)) return Array.Empty<string>();
        return segs.EnumerateArray()
            .Select(s => s.TryGetProperty("Source", out var v) ? v.GetString() : null)
            .OfType<string>().Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void Enqueue(IEnumerable<string> paths)
    {
        foreach (var p in paths) _pending.Enqueue(p);
        if (IsLoaded && !_loading) _ = DrainQueueAsync();
    }

    private async Task DrainQueueAsync()
    {
        if (_loading) return;
        _loading = true;
        var added = new List<Segment>();
        try
        {
            while (_pending.Count > 0)
            {
                var path = _pending.Dequeue();
                var src = await PrepareSourceAsync(path);
                if (src is null || src.Duration < Segment.MinLength) continue;
                added.Add(Segment.Create(src.Path, TimeSpan.Zero, src.Duration));
            }
        }
        finally
        {
            _loading = false;
        }
        if (added.Count == 0) return;
        var fit = _project.Segments.Count == 0;
        _project.Append(added);
        if (fit) _timeline.ZoomToFit();
        SetStatus(added.Count == 1
            ? $"Добавлен клип «{_sources[added[0].Source].Title}»."
            : $"Добавлено клипов: {added.Count}.");
    }

    private async Task<MediaSource?> PrepareSourceAsync(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        if (_sources.TryGetValue(path, out var known)) return known;
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        ShowBusy($"Подготовка «{name}»", 0);
        try
        {
            var progress = new Progress<double>(p => BusyProgress.Value = p);
            var src = await MediaSource.PrepareAsync(path, progress, _lifetime.Token);
            _sources[src.Path] = src;
            AddVideo(src);
            return src;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                       or UnauthorizedAccessException or FormatException or ArgumentException
                                       or System.ComponentModel.Win32Exception)
        {
            Logger.Error($"Editor: cannot prepare '{path}'", ex);
            SetStatus($"Не удалось открыть «{name}»: {ex.Message}", error: true);
            return null;
        }
        finally
        {
            HideBusy();
        }
    }

    private void AddVideo(MediaSource src)
    {
        if (!src.Info.HasVideo || _videos.ContainsKey(src.Path)) return;
        var me = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Manual,
            ScrubbingEnabled = true,
            IsMuted = true,
            Volume = 0,
            Stretch = Stretch.Uniform,
            Visibility = Visibility.Hidden,
            Source = new Uri(src.Path, UriKind.Absolute),
        };
        me.MediaFailed += (_, e) => Logger.Warn($"Editor preview failed for '{src.Path}': {e.ErrorException?.Message}");
        VideoHost.Children.Add(me);
        me.Pause();
        _videos[src.Path] = me;
    }

    // ================================================================ project changes

    private void OnProjectChanged()
    {
        if (_loading && _project.Segments.Count == 0) return;
        var pos = Position;
        _engine?.SetTimeline(_project, _sources);
        var d = _project.Duration;
        if (pos > d) pos = d;
        _engine?.Seek(pos);
        _activeIndex = -1;
        _prerolled = -1;
        _timeline.Refresh();
        SyncVideo(pos, force: true);
        UpdateUi(pos);
        UpdateInspector();
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void UpdateUi(TimeSpan pos)
    {
        var n = _project.Segments.Count;
        var d = _project.Duration;
        TotalText.Text = " / " + TimeFormat.ClockPrecise(d);
        CaptionInfo.Text = n == 0 ? "" : $"{n} {TimeFormat.Plural(n, "фрагмент", "фрагмента", "фрагментов")} · {TimeFormat.ClockPrecise(d)}";
        PreviewHint.Visibility = n == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = n > 0 && _exportCts is null;
        ClearButton.IsEnabled = n > 0;
        UndoButton.IsEnabled = _project.CanUndo;
        RedoButton.IsEnabled = _project.CanRedo;
        SplitButton.IsEnabled = n > 0;
        DeleteButton.IsEnabled = _timeline.Selected is not null;
        OverviewText.Text = n == 0
            ? "Лента пуста. Добавьте клипы кнопкой «Добавить клип», из библиотеки или перетащите файлы в это окно."
            : $"{n} {TimeFormat.Plural(n, "фрагмент", "фрагмента", "фрагментов")} из {_project.Segments.Select(s => s.Source).Distinct().Count()} " +
              $"{TimeFormat.Plural(_project.Segments.Select(s => s.Source).Distinct().Count(), "клипа", "клипов", "клипов")}, " +
              $"общая длительность {TimeFormat.ClockPrecise(d)}. Выберите фрагмент на ленте, чтобы изменить его.";
        TimeText.Text = TimeFormat.ClockPrecise(pos);
    }

    private void Save()
    {
        try
        {
            _project.Save(EditProject.DefaultPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Editor: project not saved: {ex.Message}");
        }
    }

    // ================================================================ transport

    private TimeSpan _parked;

    private TimeSpan Position => _engine?.Position ?? _parked;

    private void SetPlaying(bool play)
    {
        if (_project.Segments.Count == 0) play = false;
        if (play && Position >= _project.Duration - TimeSpan.FromMilliseconds(50)) SeekTo(TimeSpan.Zero);
        _playing = play;
        if (play) _engine?.Play();
        else
        {
            _engine?.Pause();
            _active?.Pause();
            SyncVideo(Position, force: true);
        }
        if (play) _active?.Play();
        PlayButton.Content = play ? "" : "";
        PlayButton.ToolTip = play ? "Пауза (Пробел)" : "Воспроизвести (Пробел)";
    }

    private void SeekTo(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        var d = _project.Duration;
        if (t > d) t = d;
        _parked = t;
        _engine?.Seek(t);
        _activeIndex = -1;
        SyncVideo(t, force: true);
        _timeline.SetPlayhead(t, follow: false);
        PositionPlayhead();
        TimeText.Text = TimeFormat.ClockPrecise(t);
    }

    private void OnTick()
    {
        var pos = Position;
        if (_playing && pos >= _project.Duration - TimeSpan.FromMilliseconds(20) && (_engine?.ReachedEnd ?? true))
        {
            SetPlaying(false);
            pos = Position;
        }
        SyncVideo(pos, force: false);
        _timeline.SetPlayhead(pos, follow: _playing);
        PositionPlayhead();
        TimeText.Text = TimeFormat.ClockPrecise(pos);
    }

    /// <summary>Shows the picture of the segment under <paramref name="pos"/> at the matching source time.</summary>
    private void SyncVideo(TimeSpan pos, bool force)
    {
        var i = _project.IndexAt(pos);
        if (i < 0)
        {
            if (_active is not null) _active.Visibility = Visibility.Hidden;
            _active = null;
            return;
        }
        var seg = _project.Segments[i];
        var start = _project.StartOf(i);
        var local = seg.In + (pos - start);
        _videos.TryGetValue(seg.Source, out var me);

        if (me != _active)
        {
            if (_active is not null)
            {
                _active.Pause();
                _active.Visibility = Visibility.Hidden;
            }
            _active = me;
            if (me is not null)
            {
                me.Visibility = Visibility.Visible;
                me.Position = local;
                if (_playing) me.Play();
            }
            _activeIndex = i;
            _sinceCorrection.Restart();
            return;
        }
        if (me is null) return;

        if (i != _activeIndex || force)
        {
            me.Position = local;
            _activeIndex = i;
            _sinceCorrection.Restart();
        }
        else if (_playing && _sinceCorrection.ElapsedMilliseconds > 400 && (me.Position - local).Duration() > TimeSpan.FromMilliseconds(220))
        {
            me.Position = local;
            _sinceCorrection.Restart();
        }

        // Cue the next segment's picture shortly before the cut.
        if (_playing && i + 1 < _project.Segments.Count && _prerolled != i + 1 &&
            start + seg.Length - pos < TimeSpan.FromMilliseconds(600))
        {
            var next = _project.Segments[i + 1];
            if (!string.Equals(next.Source, seg.Source, StringComparison.OrdinalIgnoreCase) &&
                _videos.TryGetValue(next.Source, out var nme))
                nme.Position = next.In;
            _prerolled = i + 1;
        }
    }

    private void PositionPlayhead()
    {
        var x = Math.Round(_timeline.PlayheadX);
        var visible = x >= -6 && x <= _timeline.ActualWidth + 6 && _project.Segments.Count > 0;
        PlayheadLine.Visibility = PlayheadHead.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        Canvas.SetLeft(PlayheadLine, x - 1);
        Canvas.SetTop(PlayheadLine, 13);
        Canvas.SetLeft(PlayheadHead, x - 5);
        Canvas.SetTop(PlayheadHead, 0);
    }

    private void OnPlayPause(object sender, RoutedEventArgs e) => SetPlaying(!_playing);

    private void OnPreviewClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else SetPlaying(!_playing);
    }

    private IEnumerable<TimeSpan> Cuts()
    {
        var t = TimeSpan.Zero;
        yield return t;
        foreach (var s in _project.Segments)
        {
            t += s.Length;
            yield return t;
        }
    }

    private void OnPrevCut(object? sender, RoutedEventArgs? e)
    {
        var pos = Position - TimeSpan.FromMilliseconds(150);
        SeekTo(Cuts().Where(c => c < pos).DefaultIfEmpty(TimeSpan.Zero).Max());
    }

    private void OnNextCut(object? sender, RoutedEventArgs? e)
    {
        var pos = Position + TimeSpan.FromMilliseconds(50);
        SeekTo(Cuts().Where(c => c > pos).DefaultIfEmpty(_project.Duration).Min());
    }

    // ================================================================ editing

    private void OnSplit(object sender, RoutedEventArgs e) => Split();

    private void Split()
    {
        var pos = Position;
        if (_project.SplitAt(pos))
        {
            var i = _project.IndexAt(pos);
            if (i >= 0) _timeline.Select(_project.Segments[i].Id);
            SetStatus($"Фрагмент разрезан на {TimeFormat.ClockPrecise(pos)}.");
        }
        else if (_project.Segments.Count > 0) SetStatus("Здесь уже есть стык или фрагмент получится слишком коротким.");
    }

    private void OnDelete(object sender, RoutedEventArgs e) => DeleteSelected();

    private void DeleteSelected()
    {
        if (_timeline.Selected is not { } id) return;
        var i = _project.IndexOf(id);
        if (i < 0) return;
        var start = _project.StartOf(i);
        _project.Remove(id);
        _timeline.Select(null);
        SeekTo(start);
        SetStatus("Фрагмент удалён. Ctrl+Z вернёт его.");
    }

    private void OnUndo(object sender, RoutedEventArgs e) => _project.Undo();
    private void OnRedo(object sender, RoutedEventArgs e) => _project.Redo();

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _project.Clear();
        _timeline.Select(null);
        SeekTo(TimeSpan.Zero);
        SetStatus("Лента очищена. Ctrl+Z вернёт фрагменты.");
    }

    private void OnAddClip(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Добавить клипы в монтаж",
            Filter = "Видео (*.mp4;*.mkv;*.mov;*.webm)|*.mp4;*.mkv;*.mov;*.m4v;*.webm;*.avi;*.ts|Все файлы|*.*",
            Multiselect = true,
            InitialDirectory = Directory.Exists(_settings.ClipsFolder) ? _settings.ClipsFolder : null,
        };
        if (dialog.ShowDialog(this) == true) Enqueue(dialog.FileNames);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = DroppedVideos(e).Any() ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        var files = DroppedVideos(e).ToList();
        if (files.Count > 0) Enqueue(files);
    }

    private static IEnumerable<string> DroppedVideos(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] files
            ? files.Where(f => VideoExtensions.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant()))
            : Enumerable.Empty<string>();

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var handled = true;
        switch (e.Key)
        {
            case Key.Space: SetPlaying(!_playing); break;
            case Key.S when !ctrl:
            case Key.B when ctrl: Split(); break;
            case Key.Delete or Key.Back: DeleteSelected(); break;
            case Key.Z when ctrl && shift:
            case Key.Y when ctrl: _project.Redo(); break;
            case Key.Z when ctrl: _project.Undo(); break;
            case Key.Left: SeekTo(Position - TimeSpan.FromSeconds(shift ? 5 : 1)); break;
            case Key.Right: SeekTo(Position + TimeSpan.FromSeconds(shift ? 5 : 1)); break;
            case Key.Up: OnPrevCut(null, null); break;
            case Key.Down: OnNextCut(null, null); break;
            case Key.Home: SeekTo(TimeSpan.Zero); break;
            case Key.End: SeekTo(_project.Duration); break;
            case Key.Escape: _timeline.Select(null); break;
            default: handled = false; break;
        }
        e.Handled = handled;
    }

    // ================================================================ zoom & scroll

    private void OnZoomIn(object sender, RoutedEventArgs e) => _timeline.ZoomTo(_timeline.PxPerSec * 1.5, _timeline.PlayheadX);
    private void OnZoomOut(object sender, RoutedEventArgs e) => _timeline.ZoomTo(_timeline.PxPerSec / 1.5, _timeline.PlayheadX);
    private void OnZoomFit(object sender, RoutedEventArgs e) => _timeline.ZoomToFit();

    private void UpdateScrollBar()
    {
        _updatingScroll = true;
        var visible = _timeline.VisibleSeconds;
        var max = Math.Max(0, _timeline.ContentSeconds - visible);
        HScroll.Maximum = max;
        HScroll.ViewportSize = visible;
        HScroll.LargeChange = visible * 0.8;
        HScroll.SmallChange = visible * 0.1;
        HScroll.Value = _timeline.ScrollSeconds;
        HScroll.Visibility = max > 0.01 ? Visibility.Visible : Visibility.Hidden;
        _updatingScroll = false;
        PositionPlayhead();
    }

    private void OnHScroll(object sender, ScrollEventArgs e)
    {
        if (_updatingScroll) return;
        _timeline.SetScroll(HScroll.Value);
        PositionPlayhead();
    }

    // ================================================================ lanes and inspector

    private Brush Res(string key) => (Brush)FindResource(key);

    private void BuildLaneHeaders()
    {
        LaneHeaders.Height = TimelineView.TotalHeight;
        LaneHeaders.Width = 168;

        var video = new TextBlock { Text = "Видео", FontSize = 12.5, FontWeight = FontWeights.Medium };
        Canvas.SetTop(video, TimelineView.LaneTop(0) + 8);
        LaneHeaders.Children.Add(video);

        for (var lane = 0; lane < Lanes.Count; lane++)
        {
            var l = lane;
            var state = _project.LaneStates[l];
            var panel = new Grid { Width = 168, Height = TimelineView.AudioHeight };
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse { Width = 8, Height = 8, Fill = Res(Lanes.BrushKeys[l]), Margin = new Thickness(0, 0, 8, 0),
                                    VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = Lanes.Names[l], FontSize = 12.5, FontWeight = FontWeights.Medium,
                                       VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var muteGlyph = new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13 };
            var mute = new ToggleButton { Style = (Style)FindResource("LaneToggle"), Content = muteGlyph, ToolTip = "Выключить дорожку" };
            var slider = new Slider { Minimum = 0, Maximum = 200, Value = 100, Foreground = Res(Lanes.BrushKeys[l]),
                                      Focusable = false, Margin = new Thickness(0, 4, 0, 0),
                                      ToolTip = "Громкость дорожки во всём монтаже. Двойной щелчок — 100 %" };
            var percent = new TextBlock { Text = "100 %", FontSize = 11.5, Width = 42, TextAlignment = TextAlignment.Right,
                                          Foreground = Res("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
                                          Margin = new Thickness(0, 4, 0, 0), FontFamily = (FontFamily)FindResource("MonoFont") };
            Grid.SetColumn(name, 1);
            Grid.SetColumn(mute, 2);
            Grid.SetRow(slider, 1);
            Grid.SetColumnSpan(slider, 2);
            Grid.SetRow(percent, 1);
            Grid.SetColumn(percent, 2);
            panel.Children.Add(dot);
            panel.Children.Add(name);
            panel.Children.Add(mute);
            panel.Children.Add(slider);
            panel.Children.Add(percent);

            void Apply()
            {
                state.Volume = slider.Value / 100;
                state.Muted = mute.IsChecked == true;
                muteGlyph.Text = state.Muted ? "" : "";
                mute.ToolTip = state.Muted ? "Включить дорожку" : "Выключить дорожку";
                percent.Text = $"{Math.Round(slider.Value):0} %";
                slider.Opacity = state.Muted ? 0.4 : 1;
                _engine?.SetGains(_project);
                _timeline.InvalidateVisual();
                _saveTimer.Stop();
                _saveTimer.Start();
            }
            slider.ValueChanged += (_, _) => Apply();
            slider.MouseDoubleClick += (_, _) => slider.Value = 100;
            mute.Click += (_, _) => Apply();
            _project.Changed += () =>
            {
                // restored project: reflect saved lane state
                var (volume, muted) = (state.Volume, state.Muted);
                if ((mute.IsChecked == true) == muted && Math.Abs(slider.Value - volume * 100) < 0.5) return;
                mute.IsChecked = muted;
                slider.Value = volume * 100;
                Apply();
            };

            Canvas.SetTop(panel, TimelineView.LaneTop(l + 1) + 2);
            LaneHeaders.Children.Add(panel);
        }
    }

    private void BuildKeys()
    {
        (string Key, string What)[] keys =
        {
            ("Пробел", "Воспроизведение и пауза"),
            ("S", "Разрезать по курсору"),
            ("Delete", "Удалить выбранный фрагмент"),
            ("Ctrl+Z", "Отменить действие"),
            ("← →", "Шаг 1 с, с Shift — 5 с"),
            ("↑ ↓", "К соседнему стыку"),
            ("Ctrl+колесо", "Масштаб ленты"),
        };
        foreach (var (key, what) in keys)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var cap = new Border { Style = (Style)FindResource("Keycap"),
                                   Child = new TextBlock { Text = key, Style = (Style)FindResource("KeyText") } };
            row.Children.Add(cap);
            row.Children.Add(new TextBlock { Text = what, FontSize = 12.5, Foreground = Res("MutedBrush"),
                                             VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            KeysPanel.Children.Add(row);
        }
        var hint = new TextBlock
        {
            Text = "Перетащите фрагмент, чтобы переставить его. Потяните за край, чтобы укоротить.",
            Style = (Style)FindResource("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
        };
        KeysPanel.Children.Add(hint);
    }

    private void BuildSegmentGains()
    {
        for (var lane = 0; lane < Lanes.Count; lane++)
        {
            var l = lane;
            var row = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = new StackPanel { Orientation = Orientation.Horizontal };
            name.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Res(Lanes.BrushKeys[l]), Margin = new Thickness(0, 0, 8, 0),
                                            VerticalAlignment = VerticalAlignment.Center });
            name.Children.Add(new TextBlock { Text = Lanes.Names[l], FontSize = 12.5 });
            var percent = new TextBlock { Text = "100 %", FontSize = 11.5, Foreground = Res("MutedBrush"),
                                          FontFamily = (FontFamily)FindResource("MonoFont") };
            var slider = new Slider { Minimum = 0, Maximum = 200, Value = 100, Foreground = Res(Lanes.BrushKeys[l]),
                                      Focusable = false, Margin = new Thickness(0, 4, 0, 0),
                                      ToolTip = "Громкость дорожки только в этом фрагменте. Двойной щелчок — 100 %" };
            Grid.SetColumn(percent, 1);
            Grid.SetRow(slider, 1);
            Grid.SetColumnSpan(slider, 2);
            row.Children.Add(name);
            row.Children.Add(percent);
            row.Children.Add(slider);
            slider.ValueChanged += (_, e) =>
            {
                percent.Text = $"{Math.Round(e.NewValue):0} %";
                if (_updatingInspector || _timeline.Selected is not { } id) return;
                var seg = _project.Segments.FirstOrDefault(s => s.Id == id);
                if (seg is null) return;
                if (!_gainGesture)
                {
                    _project.BeginGesture();
                    _gainGesture = true;
                }
                _gestureTimer.Stop();
                _gestureTimer.Start();
                _project.Replace(seg.WithGain(l, e.NewValue / 100), mergeUndo: true);
            };
            slider.MouseDoubleClick += (_, _) => slider.Value = 100;
            _segSliders.Add((slider, percent));
            SegGains.Children.Add(row);
        }
    }

    private void UpdateInspector()
    {
        DeleteButton.IsEnabled = _timeline.Selected is not null;
        var i = _timeline.Selected is { } id ? _project.IndexOf(id) : -1;
        if (i < 0)
        {
            OverviewPanel.Visibility = Visibility.Visible;
            SegmentPanel.Visibility = Visibility.Collapsed;
            _gainGesture = false;
            return;
        }
        OverviewPanel.Visibility = Visibility.Collapsed;
        SegmentPanel.Visibility = Visibility.Visible;
        var seg = _project.Segments[i];
        _sources.TryGetValue(seg.Source, out var src);
        SegTitle.Text = $"Фрагмент {i + 1} из {_project.Segments.Count}";
        SegSource.Text = src?.Title ?? System.IO.Path.GetFileNameWithoutExtension(seg.Source);
        SegSource.ToolTip = seg.Source;
        SegRange.Text = $"{TimeFormat.ClockPrecise(seg.In)} – {TimeFormat.ClockPrecise(seg.Out)}";
        SegLength.Text = seg.Length.TotalSeconds.ToString("0.0", Ru) + " с";
        _updatingInspector = true;
        for (var l = 0; l < _segSliders.Count; l++)
        {
            var has = src is not null && Lanes.StreamFor(l, src.Info.AudioStreams.Count) >= 0;
            var (slider, percent) = _segSliders[l];
            slider.Value = seg.Gain(l) * 100;
            percent.Text = $"{Math.Round(slider.Value):0} %";
            slider.IsEnabled = has;
            ((FrameworkElement)slider.Parent).Opacity = has ? 1 : 0.45;
        }
        _updatingInspector = false;
    }

    // ================================================================ export

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_exportCts is not null || _project.Segments.Count == 0) return;
        if (_playing) SetPlaying(false);
        var folder = Directory.Exists(_settings.ClipsFolder) ? _settings.ClipsFolder
            : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить видео",
            Filter = "Видео MP4 (*.mp4)|*.mp4",
            DefaultExt = ".mp4",
            AddExtension = true,
            OverwritePrompt = true,
            InitialDirectory = folder,
            FileName = $"Монтаж {DateTime.Now:yyyy-MM-dd HH-mm}.mp4",
        };
        if (dialog.ShowDialog(this) != true) return;
        var output = dialog.FileName;

        _exportCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        ExportButton.IsEnabled = false;
        CancelExportButton.Visibility = Visibility.Visible;
        ShowExportButton.Visibility = Visibility.Collapsed;
        ExportProgress.Value = 0;
        ExportProgress.Visibility = Visibility.Visible;
        var name = System.IO.Path.GetFileName(output);
        SetStatus($"Сборка «{name}»…");
        var sw = Stopwatch.StartNew();
        var progress = new Progress<double>(p =>
        {
            ExportProgress.Value = p;
            SetStatus($"Сборка «{name}»… {p * 100:0} %");
        });
        try
        {
            await TimelineExporter.ExportAsync(_project, _sources, output, KeepTracksBox.IsChecked == true, _settings,
                progress, _exportCts.Token);
            _lastExport = output;
            SetStatus($"Видео сохранено за {sw.Elapsed.TotalSeconds.ToString("0", Ru)} с: {output}");
            ShowExportButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested) SetStatus("Сохранение отменено.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException
                                       or UnauthorizedAccessException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            Logger.Error("Editor: export failed", ex);
            SetStatus("Не удалось сохранить видео: " + ex.Message, error: true);
        }
        finally
        {
            _exportCts.Dispose();
            _exportCts = null;
            if (!_lifetime.IsCancellationRequested)
            {
                ExportButton.IsEnabled = _project.Segments.Count > 0;
                CancelExportButton.Visibility = Visibility.Collapsed;
                ExportProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnCancelExport(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    private void OnShowExport(object sender, RoutedEventArgs e)
    {
        if (_lastExport is null || !File.Exists(_lastExport)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastExport}\"") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Logger.Warn($"Cannot reveal export: {ex.Message}");
        }
    }

    // ================================================================ self-check

    /// <summary>
    /// "--editor --demo": plays across the first cut, splits while playing, renders the window to
    /// selftest\editor.png and writes what happened to selftest\editor.txt, then closes.
    /// </summary>
    public async Task RunDemoAsync()
    {
        var log = new List<string>();
        while (!IsLoaded || _loading || _project.Segments.Count == 0) await Task.Delay(200);
        log.Add($"segments {_project.Segments.Count}, duration {_project.Duration}, engine {(_engine is null ? "none" : "ok")}");
        var cut = _project.Segments[0].Length;
        SeekTo(cut - TimeSpan.FromSeconds(1.5));
        SetPlaying(true);
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(500);
            var seg = _project.IndexAt(Position);
            var expected = seg >= 0 ? _project.Segments[seg].In + (Position - _project.StartOf(seg)) : TimeSpan.Zero;
            log.Add($"t+{sw.ElapsedMilliseconds} ms: pos {Position.TotalSeconds:0.000}, seg {seg}, video {(_active?.Position.TotalSeconds ?? -1):0.000} expected {expected.TotalSeconds:0.000}");
        }
        Split();
        log.Add($"after split: {_project.Segments.Count} segments, playing {_playing}, pos {Position.TotalSeconds:0.000}");
        _timeline.Select(_project.Segments[^1].Id);
        _project.Undo();
        log.Add($"after undo: {_project.Segments.Count} segments");
        _project.Redo();
        await Task.Delay(700);
        SetPlaying(false);
        await Task.Delay(300);
        var dir = System.IO.Path.Combine(AppSettings.LocalDir, "selftest");
        Directory.CreateDirectory(dir);
        var root = (FrameworkElement)Content;
        var dpi = VisualTreeHelper.GetDpi(this);
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX),
            (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        await using (var fs = File.Create(System.IO.Path.Combine(dir, "editor.png"))) enc.Save(fs);
        await File.WriteAllLinesAsync(System.IO.Path.Combine(dir, "editor.txt"), log);
        _project.Undo(); // leave the saved edit as it was
        Close();
    }

    // ================================================================ helpers

    private void ShowBusy(string text, double p)
    {
        BusyText.Text = text;
        BusyProgress.Value = p;
        BusyOverlay.Visibility = Visibility.Visible;
    }

    private void HideBusy() => BusyOverlay.Visibility = Visibility.Collapsed;

    private void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = Res(error ? "AccentBrush" : "MutedBrush");
    }

    private void Cleanup()
    {
        _instance = null;
        _tick.Stop();
        _saveTimer.Stop();
        _lifetime.Cancel();
        _engine?.Dispose();
        _engine = null;
        foreach (var me in _videos.Values)
        {
            me.Stop();
            me.Close();
            me.Source = null;
        }
        _videos.Clear();
    }
}
