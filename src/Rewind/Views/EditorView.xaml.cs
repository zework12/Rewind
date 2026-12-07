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
/// Video editor: clips are cut into pieces on a magnetic timeline, placed, graded, animated and joined with
/// transitions; text, subtitles, stickers and effects live on overlay tracks above. The edit is rendered to MP4
/// and kept between sessions. Asset panels are in EditorView.Panels.cs, the properties panel in EditorView.Inspector.cs.
/// </summary>
public partial class EditorView : UserControl
{
    private static readonly string[] VideoExtensions = { ".mp4", ".mkv", ".mov", ".m4v", ".webm", ".avi", ".ts" };
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private readonly AppSettings _settings;
    private readonly EditProject _project = new();
    private readonly Dictionary<string, MediaSource> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimelineView _timeline;
    private readonly PreviewStage _stage;
    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _gestureTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Queue<string> _pending = new();

    private TimelineAudioEngine? _engine;
    private bool _playing;
    private bool _loading;
    private bool _gesture;
    private bool _updatingScroll;
    private CancellationTokenSource? _exportCts;
    private string? _lastExport;
    private ClipLibrary? _media;
    private Window? _hostWindow;
    private Point _mediaDragStart;
    private bool _shutDown;

    /// <summary>Raised by the back button; the host hides the editor.</summary>
    public event Action? BackRequested;

    public EditorView(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        _timeline = new TimelineView(k => (Brush)FindResource(k));
        TimelineHost.Children.Insert(0, _timeline);
        _timeline.Bind(_project, _sources);
        _timeline.SeekRequested += t => SeekTo(t);
        _timeline.SelectionChanged += _ => OnSelectionChanged();
        _timeline.ViewChanged += UpdateScrollBar;
        _timeline.GestureStarted += () => { if (_playing) SetPlaying(false); };
        _timeline.TransitionClicked += _ => ShowLeftTab("transitions");
        _timeline.ContextRequested += ShowTimelineMenu;
        PlayheadLine.Height = TimelineView.TotalHeight - TimelineView.RulerHeight + 13;
        Canvas.SetTop(PlayheadLine, 0);

        _stage = new PreviewStage(VideoHost);
        _stage.Bind(_project, _sources);
        _stage.OverlayClicked += id => _timeline.Select(id);
        _stage.OverlayMoved += OnOverlayDraggedInFrame;

        BuildLaneHeaders();
        if (_settings.EditorTracksHeight > 0) SetTracksHeight(_settings.EditorTracksHeight);
        BuildLeftTabs();
        ExportPresetBox.ItemsSource = ExportPresets.Select(p => p.Name).ToList();
        ExportPresetBox.SelectedIndex = 0;
        ExportPresetBox.SelectionChanged += (_, _) =>
        {
            if (ExportPresetBox.SelectedIndex >= 0) ApplyExportPreset(ExportPresets[ExportPresetBox.SelectedIndex].Id);
        };
        ExportSizeBox.ItemsSource = new[] { "Исходный", "1080p", "720p" };
        ExportSizeBox.SelectedIndex = 0;
        var recording = Math.Clamp(settings.Fps, 24, 120);
        ExportFpsBox.ItemsSource = new[] { "30 кадров/с", "60 кадров/с", $"{recording} кадров/с" }.Distinct().ToList();
        ExportFpsBox.SelectedIndex = recording >= 60 ? 1 : 0;

        _project.Changed += OnProjectChanged;

        _tick = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
        _tick.Tick += (_, _) => OnTick();
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); Save(); };
        _gestureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _gestureTimer.Tick += (_, _) => { _gestureTimer.Stop(); _gesture = false; };

        Drop += OnDrop;
        DragOver += OnDragOver;
        Loaded += OnFirstLoaded;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible || _shutDown) return;
            if (_playing) SetPlaying(false);
            Save();
        };
        UpdateInspector();
    }

    /// <summary>Puts the window buttons of the hosting window into the editor's caption strip.</summary>
    public void SetCaptionButtons(FrameworkElement? buttons) => CaptionHost.Content = buttons;

    private readonly TaskCompletionSource _started = new();
    private string? _projectPath;

    /// <summary>File of the open project; null for a check run that is never saved.</summary>
    public string? ProjectPath => _projectPath;

    /// <summary>Appends <paramref name="clips"/> to the end of the timeline.</summary>
    public void Add(params string[] clips)
    {
        if (clips.Length > 0) Enqueue(clips);
    }

    /// <summary>Saves the open project and opens the one in <paramref name="path"/>.</summary>
    public async Task OpenProjectAsync(string path)
    {
        await _started.Task;
        if (string.Equals(path, _projectPath, StringComparison.OrdinalIgnoreCase)) return;
        CloseCurrent();
        _projectPath = path;
        try
        {
            var paths = ProjectSources(path);
            _loading = true;
            foreach (var p in paths) await PrepareSourceAsync(p);
            var missing = _project.Load(path);
            if (missing > 0)
                SetStatus($"{missing} {TimeFormat.Plural(missing, "фрагмент удалён", "фрагмента удалены", "фрагментов удалены")}: исходные клипы больше не существуют.");
            else SetStatus($"Открыт проект «{_project.Name}»");
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException
                                       or UnauthorizedAccessException or NotSupportedException)
        {
            Logger.Warn($"Editor: project '{path}' not opened: {ex.Message}");
            SetStatus("Не удалось открыть проект: " + ex.Message, error: true);
        }
        finally
        {
            _loading = false;
        }
        AfterOpen();
    }

    /// <summary>Saves the open project and starts a new one, optionally with <paramref name="clips"/> on the timeline.</summary>
    public async Task NewProjectAsync(params string[] clips)
    {
        await _started.Task;
        CloseCurrent();
        _projectPath = DemoMode ? null : ProjectStore.NewPath();
        _project.ReplaceContent(Array.Empty<Segment>(), Array.Empty<Overlay>());
        _project.Name = ProjectStore.NextName();
        Save();
        AfterOpen();
        SetStatus($"Создан проект «{_project.Name}»");
        if (clips.Length > 0) Enqueue(clips);
    }

    private void CloseCurrent()
    {
        if (_playing) SetPlaying(false);
        Save();
        _timeline.Select(null);
        _pending.Clear();
    }

    private void AfterOpen()
    {
        MediaSource.CleanupCache(_project.Segments.Select(s => s.Source));
        OnProjectChanged();
        SeekTo(TimeSpan.Zero);
        _timeline.ZoomToFit();
        RefreshInspector(force: true);
    }

    /// <summary>Saves the edit and releases players and the audio device; the view is not usable afterwards.</summary>
    public void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;
        DisposeVoice();
        Save();
        if (_hostWindow is not null) _hostWindow.PreviewKeyDown -= OnKey;
        _media?.Dispose();
        Cleanup();
    }

    private async void OnFirstLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnFirstLoaded;
        // Keys go to the window so they work wherever focus is inside it.
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null) _hostWindow.PreviewKeyDown += OnKey;

        _media = new ClipLibrary(_settings);
        MediaList.ItemsSource = _media.Clips;
        _media.Clips.CollectionChanged += (_, _) => UpdateMediaEmpty();
        UpdateMediaEmpty();

        await StartAsync();
    }

    /// <summary>Leaves the editor for the home page (the caption's close button and the menu).</summary>
    public void GoHome()
    {
        if (_playing) SetPlaying(false);
        Save();
        BackRequested?.Invoke();
    }

    // ================================================================ clips panel

    private void UpdateMediaEmpty() =>
        MediaEmpty.Visibility = _media is { Clips.Count: > 0 } ? Visibility.Collapsed : Visibility.Visible;

    private static ClipItem? FindItem(DependencyObject? d)
    {
        while (d is not null and not ListBoxItem)
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return (d as ListBoxItem)?.DataContext as ClipItem;
    }

    private void OnMediaMouseDown(object sender, MouseButtonEventArgs e) => _mediaDragStart = e.GetPosition(MediaList);

    private void OnMediaMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(MediaList) - _mediaDragStart;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if (FindItem(e.OriginalSource as DependencyObject) is not { } clip || !File.Exists(clip.Path)) return;
        DragDrop.DoDragDrop(MediaList, new DataObject(DataFormats.FileDrop, new[] { clip.Path }), DragDropEffects.Copy);
    }

    private void OnMediaDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindItem(e.OriginalSource as DependencyObject) is { } clip && File.Exists(clip.Path)) Enqueue(new[] { clip.Path });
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
            SetStatus("Устройство вывода звука недоступно, просмотр будет без звука", error: true);
        }

        OnProjectChanged();
        _tick.Start();
        _started.TrySetResult();
        await Task.CompletedTask;
    }

    private static IEnumerable<string> ProjectSources(string path)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("Segments", out var segs) || segs.ValueKind != System.Text.Json.JsonValueKind.Array)
            return Array.Empty<string>();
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
        var at = _project.Duration;
        _project.Append(added);
        // Moments marked with the marker key during play land on the timeline as markers.
        var marks = new List<TimeSpan>();
        foreach (var seg in added)
        {
            marks.AddRange(Rewind.Services.ClipMarkers.Read(seg.Source).Where(m => m < seg.Length).Select(m => at + m));
            at += seg.Length;
        }
        _project.AddMarkers(marks);
        if (fit) _timeline.ZoomToFit();
        SetStatus(added.Count == 1
            ? $"Добавлен клип «{_sources[added[0].Source].Title}»"
            : $"Добавлено клипов: {added.Count}");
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

    // ================================================================ project changes

    private void OnProjectChanged()
    {
        if (_loading && _project.Segments.Count == 0 && _project.Overlays.Count == 0) return;
        var pos = Position;
        _engine?.SetTimeline(_project, _sources, OnTempoReady);
        var d = _project.Duration;
        if (pos > d) pos = d;
        _engine?.Seek(pos);
        _parked = pos;
        _stage.UpdateFrame();
        _stage.Prune();
        UpdateFrameInfo();
        _timeline.Refresh();
        _stage.Render(pos, _playing, force: true);
        UpdateUi(pos);
        RefreshInspector();
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void OnTempoReady() => Dispatcher.InvokeAsync(() =>
    {
        if (_shutDown) return;
        var pos = Position;
        _engine?.SetTimeline(_project, _sources, OnTempoReady);
        _engine?.Seek(pos);
    });

    private void UpdateUi(TimeSpan pos)
    {
        var n = _project.Segments.Count;
        var d = _project.Duration;
        TotalText.Text = " / " + TimeFormat.ClockPrecise(d);
        CaptionTitle.Text = string.IsNullOrWhiteSpace(_project.Name) ? "Монтаж" : _project.Name;
        CaptionInfo.Text = n == 0 ? "" : $"{n} {TimeFormat.Plural(n, "фрагмент", "фрагмента", "фрагментов")} · {TimeFormat.ClockPrecise(d)}";
        PreviewHint.Visibility = n == 0 && _project.Overlays.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = n > 0 && _exportCts is null;
        ClearButton.IsEnabled = n > 0 || _project.Overlays.Count > 0;
        UndoButton.IsEnabled = _project.CanUndo;
        RedoButton.IsEnabled = _project.CanRedo;
        SplitButton.IsEnabled = n > 0;
        TrimLeftButton.IsEnabled = TrimRightButton.IsEnabled = FreezeButton.IsEnabled = n > 0;
        DeleteButton.IsEnabled = _timeline.Selected is not null;
        DuplicateButton.IsEnabled = _timeline.Selected is not null;
        TimeText.Text = TimeFormat.ClockPrecise(pos);
    }

    private void Save()
    {
        if (DemoMode || _projectPath is null) return;
        try
        {
            _project.Save(_projectPath);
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
        if (_project.Segments.Count == 0 && _project.Overlays.Count == 0) play = false;
        if (play && Position >= _project.Duration - TimeSpan.FromMilliseconds(50)) SeekTo(TimeSpan.Zero);
        _playing = play;
        if (play)
        {
            _engine?.Play();
            if (_engine is null) _playStarted = Stopwatch.StartNew();
        }
        else
        {
            _engine?.Pause();
            if (_engine is null && _playStarted is not null) _parked += _playStarted.Elapsed;
            _playStarted = null;
            _stage.Pause();
            _stage.Render(Position, false, force: true);
        }
        PlayButton.Content = play ? "" : "";
        PlayButton.ToolTip = play ? "Пауза (Пробел)" : "Воспроизвести (Пробел)";
    }

    private Stopwatch? _playStarted;

    private void SeekTo(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        var d = _project.Duration;
        if (t > d) t = d;
        _parked = t;
        if (_playStarted is not null) _playStarted.Restart();
        _engine?.Seek(t);
        _stage.Render(t, _playing, force: true);
        _timeline.SetPlayhead(t, follow: false);
        PositionPlayhead();
        TimeText.Text = TimeFormat.ClockPrecise(t);
        // Keyframed values shown in the panel depend on where the playhead is.
        if (!_inspectorEditing && ((SelectedSegment?.Look.Keys.Count ?? 0) > 0 || (SelectedOverlay?.Keys.Count ?? 0) > 0))
            RefreshInspector(force: true);
    }

    public void DiagAutoplay() => SetPlaying(true);

    private void OnTick()
    {
        var pos = _engine is null && _playStarted is not null ? _parked + _playStarted.Elapsed : Position;
        if (_playing && pos >= _project.Duration - TimeSpan.FromMilliseconds(20) && (_engine?.ReachedEnd ?? true))
        {
            SetPlaying(false);
            pos = Position;
        }
        _stage.Render(pos, _playing, force: false);
        _timeline.SetPlayhead(pos, follow: _playing);
        PositionPlayhead();
        TimeText.Text = TimeFormat.ClockPrecise(pos);
    }

    private void PositionPlayhead()
    {
        var x = Math.Round(_timeline.PlayheadX);
        var visible = x >= -6 && x <= _timeline.ActualWidth + 6 && (_project.Segments.Count > 0 || _project.Overlays.Count > 0);
        PlayheadLine.Visibility = PlayheadHead.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        Canvas.SetLeft(PlayheadLine, x - 1);
        Canvas.SetTop(PlayheadLine, 13);
        Canvas.SetLeft(PlayheadHead, x - 5);
        Canvas.SetTop(PlayheadHead, 0);
    }

    private void OnPlayPause(object sender, RoutedEventArgs e) => SetPlaying(!_playing);

    private void OnPreviewClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        if (e.ClickCount == 2 && Window.GetWindow(this) is { } w)
            w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else if (_timeline.Selected is { } id && _project.OverlayById(id) is not null) _timeline.Select(null);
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
        foreach (var o in _project.Overlays)
        {
            yield return o.Start;
            yield return o.End;
        }
        foreach (var m in _project.Markers) yield return m;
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

    private Segment? SelectedSegment =>
        _timeline.Selected is { } id && _project.IndexOf(id) is var i and >= 0 ? _project.Segments[i] : null;

    private Overlay? SelectedOverlay => _timeline.Selected is { } id ? _project.OverlayById(id) : null;

    /// <summary>
    /// Applies an edit from a slider or text box. Repeated calls within a moment become one undo step, and the
    /// properties panel is not rebuilt under the user's pointer.
    /// </summary>
    private void Tweak(Action apply)
    {
        if (!_gesture)
        {
            _project.BeginGesture();
            _gesture = true;
        }
        _gestureTimer.Stop();
        _gestureTimer.Start();
        _inspectorEditing = true;
        try { apply(); }
        finally { _inspectorEditing = false; }
    }

    private void EditSegment(Func<Segment, Segment> change, bool tweak = false)
    {
        if (SelectedSegment is not { } s) return;
        if (tweak) Tweak(() => _project.Replace(change(s), mergeUndo: true));
        else
        {
            _inspectorEditing = true;
            try { _project.Replace(change(s)); }
            finally { _inspectorEditing = false; }
        }
    }

    private void EditOverlay(Func<Overlay, Overlay> change, bool tweak = false)
    {
        if (SelectedOverlay is not { } o) return;
        if (tweak) Tweak(() => _project.ReplaceOverlay(change(o), mergeUndo: true));
        else
        {
            _inspectorEditing = true;
            try { _project.ReplaceOverlay(change(o)); }
            finally { _inspectorEditing = false; }
        }
    }

    private void OnOverlayDraggedInFrame(Guid id, double x, double y, bool done)
    {
        if (_project.OverlayById(id) is not { } o) return;
        if (_timeline.Selected != id) _timeline.Select(id);
        Tweak(() => _project.ReplaceOverlay(PlaceOverlay(o, k => k with { X = x, Y = y }), mergeUndo: true));
        if (done)
        {
            _gesture = false;
            RefreshInspector(force: true);
        }
    }

    private void OnSplit(object sender, RoutedEventArgs e) => Split();

    private void Split()
    {
        var pos = Position;
        if (SelectedOverlay is { } o && _project.SplitOverlay(o.Id, pos) is { } second)
        {
            _timeline.Select(second.Id);
            SetStatus($"Элемент разрезан на {TimeFormat.ClockPrecise(pos)}");
            return;
        }
        if (_project.SplitAt(pos))
        {
            var i = _project.IndexAt(pos);
            if (i >= 0) _timeline.Select(_project.Segments[i].Id);
            SetStatus($"Фрагмент разрезан на {TimeFormat.ClockPrecise(pos)}");
        }
        else if (_project.Segments.Count > 0) SetStatus("Здесь уже есть стык или фрагмент получится слишком коротким");
    }

    private void OnTrimLeft(object sender, RoutedEventArgs e) => TrimSide(keepRight: true);
    private void OnTrimRight(object sender, RoutedEventArgs e) => TrimSide(keepRight: false);
    private void OnFreeze(object sender, RoutedEventArgs e) => Freeze();
    private void OnMarker(object sender, RoutedEventArgs e) => ToggleMarker();

    /// <summary>Deletes the part of the clip under the playhead on one side of it.</summary>
    private void TrimSide(bool keepRight)
    {
        var pos = Position;
        var i = _project.IndexAt(pos);
        if (i < 0 || pos >= _project.ClipsDuration) return;
        var start = _project.StartOf(i);
        if (!_project.TrimAt(pos, keepRight))
        {
            SetStatus("Курсор слишком близко к краю фрагмента");
            return;
        }
        SeekTo(keepRight ? start : pos);
        SetStatus(keepRight ? "Часть фрагмента левее курсора удалена" : "Часть фрагмента правее курсора удалена");
    }

    private void Freeze()
    {
        if (_project.Segments.Count == 0) return;
        var pos = Position;
        if (_project.InsertFreeze(pos, 3) is { } still)
        {
            _timeline.Select(still.Id);
            SetStatus("Стоп-кадр на 3 секунды добавлен. Длину меняйте за правый край");
        }
    }

    private void ToggleMarker()
    {
        var added = _project.ToggleMarker(Position, TimeSpan.FromSeconds(8 / Math.Max(1, _timeline.PxPerSec)));
        SetStatus(added ? "Маркер поставлен" : "Маркер убран");
    }

    private void OnDelete(object sender, RoutedEventArgs e) => DeleteSelected();

    private void DeleteSelected()
    {
        if (_timeline.Selected is not { } id) return;
        if (_project.OverlayById(id) is not null)
        {
            _project.Remove(id);
            _timeline.Select(null);
            SetStatus("Элемент удалён. Ctrl+Z вернёт его.");
            return;
        }
        var i = _project.IndexOf(id);
        if (i < 0) return;
        var start = _project.StartOf(i);
        _project.Remove(id);
        _timeline.Select(null);
        SeekTo(start);
        SetStatus("Фрагмент удалён. Ctrl+Z вернёт его.");
    }

    private void OnDuplicate(object sender, RoutedEventArgs e) => Duplicate();

    private void Duplicate()
    {
        if (SelectedOverlay is { } o)
        {
            var copy = o with { Id = Guid.NewGuid(), Start = o.End };
            copy = copy with { Track = _project.FreeTrack(copy.Start, copy.Length) };
            _project.AddOverlay(copy);
            _timeline.Select(copy.Id);
            return;
        }
        if (SelectedSegment is { } s)
        {
            var copy = s with { Id = Guid.NewGuid(), Gains = (double[])s.Gains.Clone() };
            _project.Append(new[] { copy }, _project.IndexOf(s.Id) + 1);
            _timeline.Select(copy.Id);
        }
    }

    private void OnUndo(object sender, RoutedEventArgs e) => _project.Undo();
    private void OnRedo(object sender, RoutedEventArgs e) => _project.Redo();

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _project.Clear();
        _timeline.Select(null);
        SeekTo(TimeSpan.Zero);
        SetStatus("Лента очищена. Ctrl+Z вернёт всё обратно.");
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
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) Enqueue(dialog.FileNames);
    }

    private void OnAddText(object sender, RoutedEventArgs e) => AddText(Catalog.TextStyles[0]);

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
        if (e.OriginalSource is TextBox || !IsVisible) return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var handled = true;
        switch (e.Key)
        {
            case Key.Space: SetPlaying(!_playing); break;
            case Key.S when !ctrl:
            case Key.B when ctrl: Split(); break;
            case Key.C when ctrl && shift: CopyParams(); break;
            case Key.V when ctrl && shift: PasteParams(); break;
            case Key.S when ctrl && shift: ExtractAudio(); break;
            case Key.C when ctrl: Copy(); break;
            case Key.X when ctrl: Cut(); break;
            case Key.V when ctrl: Paste(); break;
            case Key.V when !ctrl: ToggleDisabled(); break;
            case Key.N when ctrl: _ = NewProjectAsync(); break;
            case Key.I when ctrl: OnAddClip(this, new RoutedEventArgs()); break;
            case Key.E when ctrl: OnExport(this, new RoutedEventArgs()); break;
            case Key.D when ctrl: Duplicate(); break;
            case Key.Q when !ctrl: TrimSide(keepRight: true); break;
            case Key.W when !ctrl: TrimSide(keepRight: false); break;
            case Key.F when !ctrl: Freeze(); break;
            case Key.M when !ctrl: ToggleMarker(); break;
            case Key.T when !ctrl: AddText(Catalog.TextStyles[0]); break;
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

    // ================================================================ lane headers

    private Brush Res(string key) => (Brush)FindResource(key);

    private void OnMainAreaSize(object sender, SizeChangedEventArgs e) => FitPreview();

    /// <summary>The preview is as wide as the picture; the spare width goes to the side panels, not to black bars.</summary>
    private void FitPreview()
    {
        const double minLeft = 530, minRight = 392;
        var total = MainArea.ActualWidth;
        var h = PreviewArea.ActualHeight;
        if (total <= 0 || h <= 0) return;
        var aspect = _stage.Vertical ? 9 / 16.0 : (double)_stage.FrameWidth / _stage.FrameHeight;
        var preview = h * aspect + 24 + 16;
        var spare = Math.Max(0, total - preview - minLeft - minRight);
        LeftColumn.Width = new GridLength(minLeft + spare * minLeft / (minLeft + minRight));
        RightColumn.Width = new GridLength(minRight + spare * minRight / (minLeft + minRight));
    }

    private void UpdateFrameInfo()
    {
        FitPreview();
        FrameInfo.Text = _project.Segments.Count == 0 ? "" : _stage.Vertical ? "1080×1920" : $"{_stage.FrameWidth}×{_stage.FrameHeight}";
    }


    // ================================================================ tracks height (drag the gap above the tools)

    private void OnTracksDrag(object sender, DragDeltaEventArgs e) => SetTracksHeight(TracksScroll.ActualHeight + e.VerticalChange * -1);

    private void OnTracksDragDone(object sender, DragCompletedEventArgs e)
    {
        _settings.EditorTracksHeight = double.IsNaN(TracksScroll.Height) ? 0 : Math.Round(TracksScroll.Height);
        if (!_settings.IsTransient) _settings.Save();
    }

    private void SetTracksHeight(double h)
    {
        var full = TimelineView.TotalHeight;
        h = Math.Clamp(h, Math.Min(full, 150), full);
        TracksScroll.Height = h >= full - 1 ? double.NaN : h;
    }

    private void BuildLaneHeaders()
    {
        LaneHeaders.Height = TimelineView.TotalHeight;
        LaneHeaders.Width = 168;

        for (var track = 0; track < Overlay.MaxTracks; track++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Height = TimelineView.OverlayHeight };
            row.Children.Add(new TextBlock
            {
                Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12, Foreground = Res("FaintBrush"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
            });
            row.Children.Add(new TextBlock
            {
                Text = $"Слой {track + 1}", FontSize = 12, Foreground = Res("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
            });
            Canvas.SetTop(row, TimelineView.TrackTop(track));
            LaneHeaders.Children.Add(row);
        }

        for (var track = 0; track < Overlay.AudioTracks; track++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Height = TimelineView.MusicHeight };
            row.Children.Add(new TextBlock
            {
                Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12, Foreground = Res("FaintBrush"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
            });
            row.Children.Add(new TextBlock
            {
                Text = $"Музыка {track + 1}", FontSize = 12, Foreground = Res("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
            });
            Canvas.SetTop(row, TimelineView.MusicTop(track));
            LaneHeaders.Children.Add(row);
        }

        var video = new TextBlock { Text = "Видео", FontSize = 13, FontWeight = FontWeights.Medium };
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
            var name = new TextBlock { Text = Lanes.Names[l], FontSize = 12, FontWeight = FontWeights.Medium,
                                       VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var muteGlyph = new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12 };
            var mute = new ToggleButton { Style = (Style)FindResource("LaneToggle"), Content = muteGlyph, ToolTip = "Выключить дорожку",
                                          Height = 20 };
            var slider = new Slider { Minimum = 0, Maximum = 200, Value = 100, Foreground = Res(Lanes.BrushKeys[l]),
                                      Focusable = false, Margin = new Thickness(0, 0, 0, 0),
                                      ToolTip = "Громкость дорожки во всём монтаже. Двойной щелчок — 100 %" };
            var percent = new TextBlock { Text = "100 %", FontSize = 11, Width = 42, TextAlignment = TextAlignment.Right,
                                          Foreground = Res("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
                                          FontFamily = (FontFamily)FindResource("MonoFont") };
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

            Canvas.SetTop(panel, TimelineView.LaneTop(l + 1));
            LaneHeaders.Children.Add(panel);
        }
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
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        await ExportToAsync(dialog.FileName);
    }

    private async Task<bool> ExportToAsync(string output, EditProject? project = null)
    {
        project ??= _project;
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
            var fps = ExportFpsBox.SelectedItem is string f && int.TryParse(f.Split(' ')[0], out var n) ? n : 0;
            var height = ExportSizeBox.SelectedIndex switch { 1 => 1080, 2 => 720, _ => 0 };
            await TimelineExporter.ExportAsync(project, _sources, output, KeepTracksBox.IsChecked == true, _settings,
                progress, _exportCts.Token, new ExportOptions(fps, height, _exportVertical, _exportMaxMb));
            _lastExport = output;
            SetStatus($"Видео сохранено за {sw.Elapsed.TotalSeconds.ToString("0", Ru)} с: {output}");
            ShowExportButton.Visibility = Visibility.Visible;
            return true;
        }
        catch (OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested) SetStatus("Сохранение отменено");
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
        return false;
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
        _tick.Stop();
        _saveTimer.Stop();
        _lifetime.Cancel();
        _engine?.Dispose();
        _engine = null;
        _stage.Cleanup();
    }
}
