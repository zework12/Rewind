using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Rewind.Services;
using Rewind.Utilities;

namespace Rewind.Views;

/// <summary>
/// Clip player with per-track listening: video comes from a muted MediaElement, sound from the clip's separate
/// tracks (decoded to temporary WAV files) mixed live by <see cref="PlayerAudioEngine"/>, which is the master clock.
/// </summary>
public partial class PlayerWindow : Window
{
    public static readonly string CacheRoot = Path.Combine(AppSettings.LocalDir, "cache");

    private static readonly TimeSpan SeekStep = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxDrift = TimeSpan.FromMilliseconds(80);

    private readonly string _clipPath;
    private readonly AppSettings _settings;
    private readonly string _cacheDir;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _timer;
    private readonly List<TrackStrip> _strips = new();
    private readonly Stopwatch _sinceCorrection = Stopwatch.StartNew();

    private PlayerAudioEngine? _engine;
    private ClipInfo? _info;
    private TimeSpan _duration;
    private bool _playing;
    private bool _mediaReady;
    private bool _audioReady;
    private bool _dragging;
    private bool _resumeAfterDrag;
    private bool _updatingSeek;
    private TimeSpan? _trimStart;
    private TimeSpan? _trimEnd;
    private CancellationTokenSource? _exportCts;
    private string? _lastExport;

    public PlayerWindow(string clipPath, AppSettings settings)
    {
        InitializeComponent();
        _clipPath = clipPath;
        _settings = settings;
        _cacheDir = Path.Combine(CacheRoot, Guid.NewGuid().ToString("N")[..12]);
        Title = $"{Path.GetFileNameWithoutExtension(clipPath)} — Rewind";
        CaptionText.Text = Path.GetFileNameWithoutExtension(clipPath);
        WindowFrame.Apply(this);
        CaptionHost.Content = WindowFrame.CreateCaptionButtons(this);

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += OnTick;

        Seek.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnSeekDragStarted));
        Seek.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnSeekDragCompleted));
        Seek.SizeChanged += (_, _) => UpdateTrimBand();
        Video.MediaEnded += (_, _) => { if (_engine is null) SetPlaying(false); };

        SourceInitialized += (_, _) => UseDarkTitleBar();
        Loaded += async (_, _) => await LoadAsync();
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += (_, _) => Cleanup();
    }

    /// <summary>Opens a player for <paramref name="clipPath"/> owned by <paramref name="owner"/>.</summary>
    public static PlayerWindow Open(string clipPath, AppSettings settings, Window? owner = null)
    {
        var w = new PlayerWindow(clipPath, settings);
        if (owner is not null && owner.IsVisible) w.Owner = owner;
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.Show();
        return w;
    }

    // ================================================================ loading

    private async Task LoadAsync()
    {
        var ct = _lifetime.Token;
        ShowBusy("Подготовка дорожек…", 0);
        CleanupStaleCache();

        try
        {
            _info = await ClipProbe.ProbeAsync(_clipPath, ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            Logger.Error($"Player: probe failed for '{_clipPath}'", ex);
            HideBusy();
            ShowVideoError("Не удалось открыть клип. " + ex.Message);
            ExportButton.IsEnabled = false;
            return;
        }

        if (_info.Duration is { } d) SetDuration(d);

        Video.Source = new Uri(_clipPath, UriKind.Absolute);
        Video.Pause(); // in Manual mode this opens the media and shows the first frame

        var streams = _info.AudioStreams;
        var indices = ClipProbe.SeparateTrackIndices(streams.Count);
        if (indices.Count == 0)
        {
            HideBusy();
            _audioReady = true;
            SetStatus("В клипе нет звуковых дорожек.");
            StartWhenReady();
            return;
        }

        try
        {
            var wavs = await ExtractTracksAsync(indices, ct);
            _engine = new PlayerAudioEngine(wavs);
            if (_duration == TimeSpan.Zero) SetDuration(_engine.Duration);
            BuildStrips(indices, streams);
            ApplyGains();
            _ = LoadWaveformsAsync(wavs, ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                       or UnauthorizedAccessException or FormatException
                                       or System.ComponentModel.Win32Exception or COMException
                                       or NAudio.MmException or ArgumentException)
        {
            Logger.Error($"Player: separate tracks unavailable for '{_clipPath}'", ex);
            _engine?.Dispose();
            _engine = null;
            // Fall back to the video's own (mixed) sound.
            Video.IsMuted = false;
            Video.Volume = 1;
            SetStatus("Раздельное прослушивание недоступно, воспроизводится общий звук клипа.");
        }

        HideBusy();
        _audioReady = true;
        StartWhenReady();
    }

    private async Task<IReadOnlyList<string>> ExtractTracksAsync(IReadOnlyList<int> indices, CancellationToken ct)
    {
        Directory.CreateDirectory(_cacheDir);
        var outputs = new List<string>();
        var args = new System.Text.StringBuilder(
            $"-hide_banner -nostdin -y -nostats -loglevel error -progress pipe:2 -i {Ffmpeg.Q(_clipPath)} ");
        foreach (var i in indices)
        {
            var wav = Path.Combine(_cacheDir, $"track{i}.wav");
            outputs.Add(wav);
            args.Append($"-map 0:a:{i} -vn -c:a pcm_f32le -ar 48000 -ac 2 {Ffmpeg.Q(wav)} ");
        }

        var totalUs = Math.Max(1, _duration.TotalMilliseconds * 1000);
        var (code, log) = await Ffmpeg.RunAsync(args.ToString(), ct, line =>
        {
            if (!line.StartsWith("out_time_us=", StringComparison.Ordinal)) return;
            if (long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us > 0)
                Dispatcher.BeginInvoke(() => BusyProgress.Value = Math.Clamp(us / totalUs, 0, 1));
        });
        if (code != 0 || outputs.Any(o => !File.Exists(o)))
            throw new IOException($"Извлечение дорожек завершилось с ошибкой ({code}): {log.Trim()}");
        return outputs;
    }

    private void StartWhenReady()
    {
        if (!_mediaReady || !_audioReady) return;
        Seek.IsEnabled = true;
        _timer.Start();
        SetPlaying(true);
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (_duration == TimeSpan.Zero && Video.NaturalDuration.HasTimeSpan)
            SetDuration(Video.NaturalDuration.TimeSpan);
        _mediaReady = true;
        StartWhenReady();
    }

    private void OnMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        Logger.Error($"Player: MediaElement failed for '{_clipPath}'", e.ErrorException);
        ShowVideoError("Видео не удалось воспроизвести средствами Windows. Звук и сохранение доступны.");
        _mediaReady = true; // let audio-only playback proceed
        StartWhenReady();
    }

    private void SetDuration(TimeSpan d)
    {
        _duration = d;
        Seek.Maximum = Math.Max(0.1, d.TotalSeconds);
        TotalTimeText.Text = TimeFormat.ClockPrecise(d);
        UpdateTrimBand();
    }

    // ================================================================ transport

    private TimeSpan Position => _engine?.Position ?? (_mediaReady ? Video.Position : TimeSpan.Zero);

    private void SetPlaying(bool play)
    {
        if (play && _duration > TimeSpan.Zero && Position >= _duration - TimeSpan.FromMilliseconds(60))
            SeekTo(TimeSpan.Zero);

        _playing = play;
        if (play)
        {
            _engine?.Play();
            Video.Play();
        }
        else
        {
            _engine?.Pause();
            Video.Pause();
            if (_engine is not null) Video.Position = _engine.Position;
        }
        PlayButton.Content = play ? "" : "";
        PlayButton.ToolTip = play ? "Пауза (Пробел)" : "Воспроизвести (Пробел)";
    }

    private void TogglePlay()
    {
        if (!_mediaReady || !_audioReady) return;
        SetPlaying(!_playing);
    }

    private void SeekTo(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (_duration > TimeSpan.Zero && t > _duration) t = _duration;
        _engine?.Seek(t);
        Video.Position = t;
        _sinceCorrection.Restart();
        UpdateSeekUi(t);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var pos = Position;
        if (_engine is not null && _playing)
        {
            if (_engine.ReachedEnd && pos >= _duration - TimeSpan.FromMilliseconds(40))
            {
                SetPlaying(false);
                pos = Position;
            }
            else if (_sinceCorrection.ElapsedMilliseconds > 400)
            {
                var drift = Video.Position - pos;
                if (drift.Duration() > MaxDrift)
                {
                    Video.Position = pos;
                    _sinceCorrection.Restart();
                }
            }
        }
        if (!_dragging) UpdateSeekUi(pos);
        var fraction = _duration > TimeSpan.Zero ? pos / _duration : 0;
        foreach (var s in _strips)
        {
            s.UpdateMeter(_engine?.TakePeak(s.EngineIndex) ?? 0);
            s.Waveform.SetPlayhead(fraction);
        }
    }

    private void UpdateSeekUi(TimeSpan pos)
    {
        _updatingSeek = true;
        Seek.Value = pos.TotalSeconds;
        _updatingSeek = false;
        CurrentTimeText.Text = TimeFormat.ClockPrecise(pos);
    }

    private void OnSeekValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSeek || !_mediaReady) return;
        var t = TimeSpan.FromSeconds(e.NewValue);
        CurrentTimeText.Text = TimeFormat.ClockPrecise(t);
        if (_dragging) Video.Position = t; // scrub picture only; audio follows on release
        else SeekTo(t);
    }

    private void OnSeekDragStarted(object sender, DragStartedEventArgs e)
    {
        _dragging = true;
        _resumeAfterDrag = _playing;
        if (_playing) SetPlaying(false);
    }

    private void OnSeekDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _dragging = false;
        SeekTo(TimeSpan.FromSeconds(Seek.Value));
        if (_resumeAfterDrag) SetPlaying(true);
    }

    private void OnPlayPause(object sender, RoutedEventArgs e) => TogglePlay();
    private void OnBack(object sender, RoutedEventArgs e) => SeekTo(Position - SeekStep);
    private void OnForward(object sender, RoutedEventArgs e) => SeekTo(Position + SeekStep);

    private void OnVideoClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else TogglePlay();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        switch (e.Key)
        {
            case Key.Space:
                TogglePlay();
                e.Handled = true;
                break;
            case Key.Left:
                SeekTo(Position - SeekStep);
                e.Handled = true;
                break;
            case Key.Right:
                SeekTo(Position + SeekStep);
                e.Handled = true;
                break;
            case Key.Home:
                SeekTo(TimeSpan.Zero);
                e.Handled = true;
                break;
            case Key.I:
                OnSetTrimStart(this, e);
                e.Handled = true;
                break;
            case Key.O:
                OnSetTrimEnd(this, e);
                e.Handled = true;
                break;
        }
    }

    // ================================================================ tracks

    private void BuildStrips(IReadOnlyList<int> indices, IReadOnlyList<ClipAudioStream> streams)
    {
        for (var n = 0; n < indices.Count; n++)
        {
            var audioIndex = indices[n];
            var name = ClipProbe.TrackName(streams[audioIndex], streams.Count, _settings.VoiceApp);
            var brush = streams.Count <= 1 ? Res("MixBrush") : audioIndex switch
            {
                1 => Res("MicBrush"),
                2 => Res("VoiceBrush"),
                3 => Res("DesktopBrush"),
                _ => Res("MixBrush"),
            };
            var strip = new TrackStrip(this, n, audioIndex, name, brush, isLast: n == indices.Count - 1);
            _strips.Add(strip);
            TrackStrips.Items.Add(strip.Root);
        }
    }

    private Brush Res(string key) => (Brush)FindResource(key);

    /// <summary>Fills each strip's waveform in the background; the player is usable before they appear.</summary>
    private async Task LoadWaveformsAsync(IReadOnlyList<string> wavs, CancellationToken ct)
    {
        for (var n = 0; n < wavs.Count && n < _strips.Count; n++)
        {
            var path = wavs[n];
            try
            {
                var peaks = await Task.Run(() => WaveformView.ComputePeaks(path, 2000, ct), ct);
                _strips[n].Waveform.Peaks = peaks;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is IOException or FormatException or InvalidDataException or ArgumentException)
            {
                Logger.Warn($"Waveform for track {n}: {ex.Message}");
            }
        }
    }

    private bool AnySolo => _strips.Any(s => s.Solo);

    private bool IsAudible(TrackStrip s) => !s.Muted && (!AnySolo || s.Solo);

    internal void ApplyGains()
    {
        foreach (var s in _strips)
        {
            var audible = IsAudible(s);
            _engine?.SetGain(s.EngineIndex, audible ? (float)s.Volume : 0f);
            s.SetDimmed(!audible);
        }
    }

    /// <summary>One coloured strip: name, mute, solo, volume 0–200 % and a level meter.</summary>
    private sealed class TrackStrip
    {
        private readonly PlayerWindow _owner;
        private readonly ScaleTransform _meterScale = new(0, 1);
        private readonly ToggleButton _mute;
        private readonly ToggleButton _solo;
        private readonly Slider _volume;
        private readonly TextBlock _percent;
        private readonly FrameworkElement _meter;
        private double _level;

        public TrackStrip(PlayerWindow owner, int engineIndex, int audioIndex, string name, Brush color, bool isLast)
        {
            _owner = owner;
            EngineIndex = engineIndex;
            AudioIndex = audioIndex;
            Name = name;

            var toggleStyle = (Style)owner.FindResource("TrackToggle");
            var iconFont = (FontFamily)owner.FindResource("IconFont");

            var dot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = color,
                                   VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            var title = new TextBlock { Text = name, FontSize = 13.5, FontWeight = FontWeights.Medium,
                                        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                                        Foreground = owner.Res("TextBrush"), ToolTip = name };
            _mute = new ToggleButton { Style = toggleStyle, Content = "", FontFamily = iconFont, FontSize = 13,
                                       ToolTip = "Выключить дорожку", Margin = new Thickness(8, 0, 6, 0) };
            _solo = new ToggleButton { Style = toggleStyle, Content = "Соло", ToolTip = "Слушать только эту дорожку" };
            _mute.Click += (_, _) =>
            {
                _mute.Content = _mute.IsChecked == true ? "" : "";
                _mute.ToolTip = _mute.IsChecked == true ? "Включить дорожку" : "Выключить дорожку";
                _owner.ApplyGains();
            };
            _solo.Click += (_, _) => _owner.ApplyGains();

            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(title, 1);
            Grid.SetColumn(_mute, 2);
            Grid.SetColumn(_solo, 3);
            header.Children.Add(dot);
            header.Children.Add(title);
            header.Children.Add(_mute);
            header.Children.Add(_solo);

            _volume = new Slider { Minimum = 0, Maximum = 200, Value = 100, SmallChange = 5, LargeChange = 10,
                                   Foreground = color, Focusable = false, VerticalAlignment = VerticalAlignment.Center,
                                   ToolTip = "Громкость дорожки. Двойной щелчок — 100 %" };
            _percent = new TextBlock { Text = "100 %", Width = 48, TextAlignment = TextAlignment.Right, FontSize = 12.5,
                                       Foreground = owner.Res("MutedBrush"), VerticalAlignment = VerticalAlignment.Center };
            _volume.ValueChanged += (_, e) =>
            {
                _percent.Text = $"{Math.Round(e.NewValue):0} %";
                _owner.ApplyGains();
            };
            _volume.MouseDoubleClick += (_, _) => _volume.Value = 100;
            _volume.MouseWheel += (_, e) =>
            {
                _volume.Value = Math.Clamp(_volume.Value + Math.Sign(e.Delta) * 5, 0, 200);
                e.Handled = true;
            };

            var volRow = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_percent, 1);
            volRow.Children.Add(_volume);
            volRow.Children.Add(_percent);

            var meterFill = new Border { Background = color, CornerRadius = new CornerRadius(2),
                                         RenderTransform = _meterScale, RenderTransformOrigin = new Point(0, 0.5) };
            var meterTrack = new Grid { Height = 4, Margin = new Thickness(0, 10, 0, 0), ClipToBounds = true };
            meterTrack.Children.Add(new Border { Background = owner.Res("Surface3Brush"), CornerRadius = new CornerRadius(2) });
            meterTrack.Children.Add(meterFill);
            _meter = meterFill;

            Waveform = new WaveformView(color, owner.Res("TextBrush"), owner.Res("LineBrush"))
            {
                Height = 44,
                Margin = new Thickness(0, 12, 0, 0),
                ToolTip = "Щёлкните, чтобы перейти к этому месту",
            };
            Waveform.SeekRequested += f => _owner.SeekTo(TimeSpan.FromSeconds(f * _owner._duration.TotalSeconds));

            var stack = new StackPanel();
            stack.Children.Add(header);
            stack.Children.Add(Waveform);
            stack.Children.Add(volRow);
            stack.Children.Add(meterTrack);

            Root = new Border
            {
                Background = owner.Res("SurfaceBrush"),
                BorderBrush = owner.Res("LineBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, isLast ? 0 : 10, 0),
                Child = stack,
            };
        }

        public Border Root { get; }
        public WaveformView Waveform { get; private set; } = null!;
        public int EngineIndex { get; }
        public int AudioIndex { get; }
        public string Name { get; }
        public bool Muted => _mute.IsChecked == true;
        public bool Solo => _solo.IsChecked == true;
        public double Volume => _volume.Value / 100.0;

        public void SetDimmed(bool dimmed)
        {
            _meter.Opacity = dimmed ? 0.3 : 1;
            Waveform.SetDimmed(dimmed);
        }

        /// <summary>Peak → dBFS scale (−60…0 dB) with a gentle fall-off.</summary>
        public void UpdateMeter(float peak)
        {
            var target = peak <= 0.00001f ? 0 : Math.Clamp((20 * Math.Log10(peak) + 60) / 60, 0, 1);
            _level = target >= _level ? target : Math.Max(target, _level - 0.035);
            _meterScale.ScaleX = _level;
        }
    }

    // ================================================================ trim

    private void OnSetTrimStart(object sender, RoutedEventArgs e)
    {
        var t = Position;
        _trimStart = t;
        if (_trimEnd is { } end && end <= t + TimeSpan.FromMilliseconds(200)) _trimEnd = null;
        UpdateTrimBand();
    }

    private void OnSetTrimEnd(object sender, RoutedEventArgs e)
    {
        var t = Position;
        if (t <= (_trimStart ?? TimeSpan.Zero) + TimeSpan.FromMilliseconds(200))
        {
            SetStatus("Конец фрагмента должен быть позже начала.");
            return;
        }
        _trimEnd = t;
        UpdateTrimBand();
    }

    private void OnResetTrim(object sender, RoutedEventArgs e)
    {
        _trimStart = _trimEnd = null;
        UpdateTrimBand();
    }

    private bool HasTrim => _trimStart is not null || _trimEnd is not null;
    private TimeSpan TrimFrom => _trimStart ?? TimeSpan.Zero;
    private TimeSpan TrimTo => _trimEnd ?? _duration;

    private void UpdateTrimBand()
    {
        ResetTrimButton.IsEnabled = HasTrim;
        if (_duration > TimeSpan.Zero)
            foreach (var s in _strips)
                s.Waveform.SetTrim(HasTrim ? TrimFrom / _duration : 0, HasTrim ? TrimTo / _duration : 1);
        if (!HasTrim || _duration <= TimeSpan.Zero || Seek.ActualWidth < 20)
        {
            TrimBand.Visibility = Visibility.Collapsed;
            TrimText.Text = HasTrim ? "" : "Сохраняется весь клип";
            return;
        }
        const double thumbHalf = 7; // the theme's slider thumb is 14 px wide
        var usable = Seek.ActualWidth - 2 * thumbHalf;
        double X(TimeSpan t) => thumbHalf + usable * Math.Clamp(t.TotalSeconds / _duration.TotalSeconds, 0, 1);
        var x1 = X(TrimFrom);
        var x2 = X(TrimTo);
        TrimBand.Width = Math.Max(4, x2 - x1);
        TrimBand.Height = 16;
        Canvas.SetLeft(TrimBand, x1);
        Canvas.SetTop(TrimBand, (Seek.ActualHeight - 16) / 2);
        TrimBand.Visibility = Visibility.Visible;
        var len = TrimTo - TrimFrom;
        TrimText.Text = $"Фрагмент {TimeFormat.ClockPrecise(TrimFrom)} – {TimeFormat.ClockPrecise(TrimTo)} " +
                        $"({len.TotalSeconds.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU"))} с)";
    }

    // ================================================================ export

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_exportCts is not null || _info is null) return;

        var baseName = Path.GetFileNameWithoutExtension(_clipPath) + (HasTrim ? " — фрагмент" : " — копия");
        var folder = Directory.Exists(_settings.ClipsFolder) ? _settings.ClipsFolder : Path.GetDirectoryName(_clipPath)!;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить клип",
            Filter = "Видео MP4 (*.mp4)|*.mp4",
            DefaultExt = ".mp4",
            AddExtension = true,
            OverwritePrompt = true,
            InitialDirectory = folder,
            FileName = UniqueName(folder, baseName),
        };
        if (dialog.ShowDialog(this) != true) return;
        var output = dialog.FileName;

        var tracks = _strips.Count > 0
            ? _strips.Select(s => (s.AudioIndex, s.Volume, IsAudible(s))).ToList()
            : ClipProbe.SeparateTrackIndices(_info.AudioStreams.Count).Select(i => (i, 1.0, true)).ToList();

        _exportCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        ExportButton.IsEnabled = false;
        CancelExportButton.Visibility = Visibility.Visible;
        ShowExportButton.Visibility = Visibility.Collapsed;
        ExportProgress.Value = 0;
        ExportProgress.Visibility = Visibility.Visible;
        SetStatus($"Сохранение «{Path.GetFileName(output)}»…");
        var progress = new Progress<double>(p =>
        {
            ExportProgress.Value = p;
            SetStatus($"Сохранение «{Path.GetFileName(output)}»… {p * 100:0} %");
        });

        try
        {
            await ClipExporter.ExportAsync(_clipPath, output, TrimFrom, HasTrim ? TrimTo : TimeSpan.Zero,
                tracks, KeepTracksBox.IsChecked == true, progress, _exportCts.Token);
            _lastExport = output;
            SetStatus($"Сохранено: {output}");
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
            Logger.Error("Player: export failed", ex);
            SetStatus("Не удалось сохранить клип: " + ex.Message, error: true);
        }
        finally
        {
            _exportCts.Dispose();
            _exportCts = null;
            if (!_lifetime.IsCancellationRequested)
            {
                ExportButton.IsEnabled = true;
                CancelExportButton.Visibility = Visibility.Collapsed;
                ExportProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private static string UniqueName(string folder, string baseName)
    {
        var name = baseName;
        for (var n = 2; File.Exists(Path.Combine(folder, name + ".mp4")); n++) name = $"{baseName} ({n})";
        return name + ".mp4";
    }

    private void OnToEditor(object sender, RoutedEventArgs e)
    {
        if (_playing) SetPlaying(false);
        EditorWindow.Open(_settings, this, _clipPath);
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

    // ================================================================ ui helpers

    private void ShowBusy(string text, double progress)
    {
        BusyText.Text = text;
        BusyProgress.Value = progress;
        BusyOverlay.Visibility = Visibility.Visible;
        Seek.IsEnabled = false;
    }

    private void HideBusy() => BusyOverlay.Visibility = Visibility.Collapsed;

    private void ShowVideoError(string text)
    {
        VideoError.Text = text;
        VideoError.Visibility = Visibility.Visible;
    }

    private void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = Res(error ? "AccentBrush" : "MutedBrush");
    }

    // ================================================================ lifetime

    private void Cleanup()
    {
        _timer.Stop();
        _lifetime.Cancel();
        _engine?.Dispose();
        _engine = null;
        Video.Stop();
        Video.Close();
        Video.Source = null;
        TryDeleteDir(_cacheDir);
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Player cache '{dir}' not removed: {ex.Message}");
        }
    }

    /// <summary>Removes cache folders left behind by a crash (older than 6 hours).</summary>
    private static void CleanupStaleCache()
    {
        try
        {
            if (!Directory.Exists(CacheRoot)) return;
            foreach (var dir in new DirectoryInfo(CacheRoot).EnumerateDirectories())
                if (DateTime.UtcNow - dir.CreationTimeUtc > TimeSpan.FromHours(6)) TryDeleteDir(dir.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Player cache cleanup failed: {ex.Message}");
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private void UseDarkTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var on = 1;
        const int DwmwaUseImmersiveDarkMode = 20;
        if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref on, sizeof(int)) != 0)
            Logger.Info("Player: dark title bar not supported on this Windows build.");
    }
}
