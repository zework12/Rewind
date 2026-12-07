using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.VisualBasic.FileIO;
using Rewind.Utilities;

namespace Rewind.Services;

/// <summary>A saved clip on disk. Duration and thumbnail are produced lazily with ffmpeg on first access.</summary>
public sealed class ClipItem : INotifyPropertyChanged
{
    private readonly ClipLibrary _owner;
    private int _metaRequested;
    private TimeSpan? _duration;
    private BitmapImage? _thumbnail;
    private bool _thumbnailFailed;

    internal ClipItem(ClipLibrary owner, FileInfo file)
    {
        _owner = owner;
        Path = file.FullName;
        FileName = file.Name;
        Title = System.IO.Path.GetFileNameWithoutExtension(file.Name);
        SizeBytes = file.Length;
        LastWriteTimeUtc = file.LastWriteTimeUtc;
        Created = ParseCreated(Title, file);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path { get; }
    public string FileName { get; }
    /// <summary>File name without extension.</summary>
    public string Title { get; }
    public DateTime Created { get; }
    public long SizeBytes { get; }
    public DateTime LastWriteTimeUtc { get; }

    public string DateText => TimeFormat.Date(Created);
    public string SizeText => TimeFormat.Size(SizeBytes);
    public string Subtitle => $"{DateText}  ·  {SizeText}";

    public TimeSpan? Duration
    {
        get { EnsureMetadata(); return _duration; }
        internal set { _duration = value; OnChanged(); OnChanged(nameof(DurationText)); }
    }

    public string DurationText => Duration is { } d ? TimeFormat.Clock(d) : "";

    /// <summary>Frozen 320 px wide JPEG, or null until generated (or if generation failed).</summary>
    public BitmapImage? Thumbnail
    {
        get { EnsureMetadata(); return _thumbnail; }
        internal set { _thumbnail = value; OnChanged(); }
    }

    public bool ThumbnailFailed
    {
        get => _thumbnailFailed;
        internal set { _thumbnailFailed = value; OnChanged(); }
    }

    internal bool SameFileState(FileInfo f) =>
        f.Length == SizeBytes && f.LastWriteTimeUtc == LastWriteTimeUtc;

    private void EnsureMetadata()
    {
        if (Interlocked.Exchange(ref _metaRequested, 1) == 0)
            _owner.QueueMetadata(this);
    }

    private void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>"Повтор 2026-11-29 18-30-15" → that timestamp; otherwise the file times.</summary>
    private static DateTime ParseCreated(string title, FileInfo file)
    {
        if (title.Length >= 19 &&
            DateTime.TryParseExact(title[^19..], "yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var stamp))
            return stamp;
        var created = file.CreationTime;
        var written = file.LastWriteTime;
        return created < written ? created : written;
    }
}

/// <summary>
/// Watches the clips folder and keeps <see cref="Clips"/> (newest first) in sync with the *.mp4 files there.
/// Must be created on the UI thread; the collection is only modified on that thread.
/// </summary>
public sealed class ClipLibrary : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(30);

    public static readonly string ThumbsDir = System.IO.Path.Combine(AppSettings.LocalDir, "thumbs");

    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _pendingTimer;
    private readonly SemaphoreSlim _ffmpegSlots = new(2);
    private readonly CancellationTokenSource _disposeCts = new();
    /// <summary>Path → (first seen, last event, last observed size) for files awaiting a stable state.</summary>
    private readonly Dictionary<string, (DateTime First, DateTime Last, long Size)> _pending =
        new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private bool _disposed;

    public ClipLibrary(AppSettings settings)
    {
        _settings = settings;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _pendingTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(400),
        };
        _pendingTimer.Tick += (_, _) => ProcessPending();
        Folder = settings.ClipsFolder;
        StartWatching();
        Rescan();
    }

    public ObservableCollection<ClipItem> Clips { get; } = new();

    public string Folder { get; private set; }

    public long TotalBytes => Clips.Sum(c => c.SizeBytes);

    /// <summary>Raised on the UI thread after the collection changed (added, removed, rescanned).</summary>
    public event EventHandler? Changed;

    /// <summary>Switches to <paramref name="folder"/> (or settings.ClipsFolder) if it differs from the current one.</summary>
    public void SetFolder(string? folder = null)
    {
        folder ??= _settings.ClipsFolder;
        if (string.Equals(NormalizeDir(folder), NormalizeDir(Folder), StringComparison.OrdinalIgnoreCase)) return;
        Folder = folder;
        _pending.Clear();
        StartWatching();
        Rescan();
    }

    /// <summary>Re-reads the folder and reconciles the collection with the files on disk.</summary>
    public void Rescan()
    {
        if (_disposed) return;
        List<FileInfo> files;
        try
        {
            var dir = new DirectoryInfo(Folder);
            files = dir.Exists
                ? dir.EnumerateFiles("*.mp4", System.IO.SearchOption.TopDirectoryOnly).ToList()
                : new List<FileInfo>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Logger.Warn($"Clip library scan failed for '{Folder}': {ex.Message}");
            files = new List<FileInfo>();
        }

        var onDisk = files.ToDictionary(f => f.FullName, StringComparer.OrdinalIgnoreCase);
        for (var i = Clips.Count - 1; i >= 0; i--)
            if (!onDisk.ContainsKey(Clips[i].Path)) Clips.RemoveAt(i);

        foreach (var f in files)
        {
            var existing = Find(f.FullName);
            if (existing is not null && existing.SameFileState(f)) continue;
            if (IsReady(f)) Upsert(f);
            else MarkPending(f.FullName);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Renames the clip file (same folder, .mp4 kept). Throws IOException with a user-facing message.</summary>
    public ClipItem Rename(ClipItem clip, string newTitle)
    {
        newTitle = (newTitle ?? "").Trim();
        if (newTitle.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) newTitle = newTitle[..^4].TrimEnd();
        if (newTitle.Length == 0) throw new IOException("Название не может быть пустым.");
        if (newTitle.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("Название содержит недопустимые символы: \\ / : * ? \" < > |");
        if (newTitle.TrimEnd('.').Length != newTitle.Length) throw new IOException("Название не может заканчиваться точкой.");

        var dir = System.IO.Path.GetDirectoryName(clip.Path)!;
        var target = System.IO.Path.Combine(dir, newTitle + ".mp4");
        if (string.Equals(target, clip.Path, StringComparison.Ordinal)) return clip;
        if (!string.Equals(target, clip.Path, StringComparison.OrdinalIgnoreCase) && File.Exists(target))
            throw new IOException($"Клип «{newTitle}» уже существует.");

        try
        {
            File.Move(clip.Path, target);
            ClipMarkers.Move(clip.Path, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Rename '{clip.Path}' → '{target}' failed: {ex.Message}");
            throw new IOException("Не удалось переименовать: файл занят другой программой или нет доступа.", ex);
        }

        Remove(clip.Path);
        var renamed = Upsert(new FileInfo(target));
        Changed?.Invoke(this, EventArgs.Empty);
        return renamed;
    }

    /// <summary>Moves the clip to the Recycle Bin. Throws IOException with a user-facing message.</summary>
    public void Delete(ClipItem clip)
    {
        try
        {
            if (File.Exists(clip.Path))
                FileSystem.DeleteFile(clip.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin,
                    UICancelOption.ThrowException);
        }
        catch (OperationCanceledException ex)
        {
            throw new IOException("Удаление отменено.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Delete '{clip.Path}' failed: {ex.Message}");
            throw new IOException("Не удалось удалить: файл занят другой программой или нет доступа.", ex);
        }
        ClipMarkers.Delete(clip.Path);
        Remove(clip.Path);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pendingTimer.Stop();
        _disposeCts.Cancel();
        _watcher?.Dispose();
        _watcher = null;
    }

    // ---------------------------------------------------------------- watching

    private void StartWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
        try
        {
            Directory.CreateDirectory(Folder);
            var w = new FileSystemWatcher(Folder, "*.mp4")
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            w.Created += (_, e) => OnFsEvent(e.FullPath);
            w.Changed += (_, e) => OnFsEvent(e.FullPath);
            w.Deleted += (_, e) => OnFsEvent(e.FullPath);
            w.Renamed += (_, e) => { OnFsEvent(e.OldFullPath); OnFsEvent(e.FullPath); };
            w.Error += (_, e) =>
            {
                Logger.Warn($"Clip folder watcher error: {e.GetException().Message}");
                _dispatcher.BeginInvoke(Rescan);
            };
            w.EnableRaisingEvents = true;
            _watcher = w;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Logger.Warn($"Cannot watch clip folder '{Folder}': {ex.Message}");
        }
    }

    private void OnFsEvent(string path)
    {
        if (!path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) return;
        _dispatcher.BeginInvoke(() => MarkPending(path));
    }

    private void MarkPending(string path)
    {
        if (_disposed) return;
        var now = DateTime.UtcNow;
        _pending[path] = _pending.TryGetValue(path, out var p) ? (p.First, now, p.Size) : (now, now, -1);
        if (!_pendingTimer.IsEnabled) _pendingTimer.Start();
    }

    private void ProcessPending()
    {
        if (_disposed) return;
        var now = DateTime.UtcNow;
        var changed = false;
        foreach (var (path, state) in _pending.ToList())
        {
            if (now - state.Last < Debounce) continue;

            var f = new FileInfo(path);
            if (!f.Exists || !IsInFolder(path))
            {
                _pending.Remove(path);
                changed |= Remove(path);
                continue;
            }

            var size = f.Length;
            if (size != state.Size || !IsReady(f))
            {
                // Still being written: wait until the size settles and the writer lets go.
                if (now - state.First > GiveUpAfter)
                {
                    Logger.Warn($"Clip '{path}' never became readable; ignoring until the next rescan.");
                    _pending.Remove(path);
                }
                else _pending[path] = (state.First, now, size);
                continue;
            }

            _pending.Remove(path);
            var existing = Find(path);
            if (existing is null || !existing.SameFileState(f))
            {
                Upsert(f);
                changed = true;
            }
        }
        if (_pending.Count == 0) _pendingTimer.Stop();
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsReady(FileInfo f)
    {
        if (f.Length == 0) return false;
        try
        {
            // Fails while the recorder (or a copy operation) still holds the file open for writing.
            using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private bool IsInFolder(string path) =>
        string.Equals(NormalizeDir(System.IO.Path.GetDirectoryName(path) ?? ""), NormalizeDir(Folder),
            StringComparison.OrdinalIgnoreCase);

    private static string NormalizeDir(string dir)
    {
        try { return System.IO.Path.GetFullPath(dir).TrimEnd('\\', '/'); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return dir.TrimEnd('\\', '/');
        }
    }

    // ---------------------------------------------------------------- collection

    private ClipItem? Find(string path)
    {
        foreach (var c in Clips)
            if (string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)) return c;
        return null;
    }

    private bool Remove(string path)
    {
        var c = Find(path);
        if (c is null) return false;
        Clips.Remove(c);
        return true;
    }

    private ClipItem Upsert(FileInfo f)
    {
        f.Refresh();
        Remove(f.FullName);
        var item = new ClipItem(this, f);
        var i = 0;
        while (i < Clips.Count && Clips[i].Created >= item.Created) i++;
        Clips.Insert(i, item);
        return item;
    }

    // ---------------------------------------------------------------- metadata

    internal void QueueMetadata(ClipItem item) => _ = LoadMetadataAsync(item);

    private async Task LoadMetadataAsync(ClipItem item)
    {
        var ct = _disposeCts.Token;
        try
        {
            await _ffmpegSlots.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }

        try
        {
            if (!Ffmpeg.IsAvailable)
            {
                item.ThumbnailFailed = true;
                return;
            }

            var info = await ClipProbe.ProbeAsync(item.Path, ct).ConfigureAwait(false);
            item.Duration = info.Duration;

            var thumb = ThumbPath(item);
            if (!File.Exists(thumb))
            {
                var seek = info.Duration is { } d && d.TotalSeconds < 2 ? d.TotalSeconds / 2 : 1.0;
                await RenderThumbnailAsync(item.Path, thumb, seek, ct).ConfigureAwait(false);
            }
            var bmp = LoadBitmap(thumb);
            if (bmp is null) item.ThumbnailFailed = true;
            else item.Thumbnail = bmp;
        }
        catch (OperationCanceledException) { /* library disposed */ }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Logger.Warn($"Clip metadata for '{item.Path}' failed: {ex.Message}");
            item.ThumbnailFailed = true;
        }
        finally
        {
            _ffmpegSlots.Release();
        }
    }

    private static async Task RenderThumbnailAsync(string clip, string thumb, double seekSeconds, CancellationToken ct)
    {
        Directory.CreateDirectory(ThumbsDir);
        var tmp = thumb + ".tmp.jpg";
        var ss = seekSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var args = $"-hide_banner -nostdin -loglevel error -y -ss {ss} -i {Ffmpeg.Q(clip)} -frames:v 1 " +
                   $"-vf scale=320:-2 -q:v 4 {Ffmpeg.Q(tmp)}";
        var (code, log) = await Ffmpeg.RunAsync(args, ct).ConfigureAwait(false);
        if (code != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
        {
            // Very short clip or seek past the end: take the first frame instead.
            args = $"-hide_banner -nostdin -loglevel error -y -i {Ffmpeg.Q(clip)} -frames:v 1 " +
                   $"-vf scale=320:-2 -q:v 4 {Ffmpeg.Q(tmp)}";
            (code, log) = await Ffmpeg.RunAsync(args, ct).ConfigureAwait(false);
        }
        if (code != 0 || !File.Exists(tmp))
            throw new InvalidDataException($"thumbnail ffmpeg exit {code}: {log.Trim()}");
        File.Move(tmp, thumb, overwrite: true);
    }

    private static BitmapImage? LoadBitmap(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException
                                       or System.Runtime.InteropServices.COMException)
        {
            Logger.Warn($"Thumbnail '{path}' unreadable: {ex.Message}");
            return null;
        }
    }

    private static string ThumbPath(ClipItem item)
    {
        var key = $"{item.Path.ToUpperInvariant()}|{item.LastWriteTimeUtc.Ticks}|{item.SizeBytes}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..20].ToLowerInvariant();
        return System.IO.Path.Combine(ThumbsDir, hash + ".jpg");
    }
}
