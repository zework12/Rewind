using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace Rewind.Services.Stats;

/// <summary>
/// Counts presented frames per process from the graphics ETW events (the method PresentMon uses):
/// DXGI and Direct3D 9 Present calls, plus the kernel present event for OpenGL and other APIs.
/// A real-time ETW session needs administrator rights or membership in "Performance Log Users".
/// </summary>
public sealed class FrameMonitor : IDisposable
{
    private const string SessionName = "Rewind-Frames";
    private static readonly Guid Dxgi = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9 = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private static readonly Guid DxgKrnl = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    private readonly object _sync = new();
    private readonly Dictionary<int, ProcessFrames> _frames = new();
    private TraceEventSession? _session;
    private Thread? _thread;

    /// <summary>Null while running; otherwise why frame rate is unavailable.</summary>
    public string? Problem { get; private set; } = "Не запущено";

    public bool NeedsPermission { get; private set; }

    private sealed class ProcessFrames
    {
        public readonly Queue<double> Times = new(); // ms, session clock
        public bool HasApiEvents;
    }

    public void Start()
    {
        if (_session is not null) return;
        try
        {
            _session = new TraceEventSession(SessionName, TraceEventSessionOptions.Create) { StopOnDispose = true };
            _session.EnableProvider(Dxgi, TraceEventLevel.Informational);
            _session.EnableProvider(D3D9, TraceEventLevel.Informational);
            _session.EnableProvider(DxgKrnl, TraceEventLevel.Informational, 0x8000000); // Present keyword
            _session.Source.AllEvents += OnEvent;
            _thread = new Thread(() =>
            {
                try { _session?.Source.Process(); }
                catch (Exception ex) { Logger.Warn($"Frame monitor stopped: {ex.Message}"); }
            }) { IsBackground = true, Name = "Rewind frame monitor" };
            _thread.Start();
            Problem = null;
            NeedsPermission = false;
        }
        catch (UnauthorizedAccessException)
        {
            Stop();
            NeedsPermission = true;
            Problem = "Нужно разрешение на счётчик кадров";
        }
        catch (Exception ex)
        {
            Stop();
            Logger.Warn($"Frame monitor failed: {ex.Message}");
            Problem = "Счётчик кадров недоступен";
        }
    }

    public void Stop()
    {
        try { _session?.Dispose(); } catch { /* already gone */ }
        _session = null;
        _thread = null;
        lock (_sync) _frames.Clear();
        Problem = "Не запущено";
    }

    private void OnEvent(TraceEvent e)
    {
        var id = (int)e.ID;
        bool api;
        if (e.ProviderGuid == Dxgi) { if (id != 42) return; api = true; }
        else if (e.ProviderGuid == D3D9) { if (id != 1) return; api = true; }
        else if (e.ProviderGuid == DxgKrnl) { if (id != 184) return; api = false; }
        else return;

        var t = e.TimeStampRelativeMSec;
        lock (_sync)
        {
            if (!_frames.TryGetValue(e.ProcessID, out var p)) _frames[e.ProcessID] = p = new ProcessFrames();
            // A process that presents through DXGI/D3D9 also produces kernel events: count only the API ones.
            if (api && !p.HasApiEvents)
            {
                p.HasApiEvents = true;
                p.Times.Clear();
            }
            if (!api && p.HasApiEvents) return;
            p.Times.Enqueue(t);
            while (p.Times.Count > 4000 || (p.Times.Count > 0 && t - p.Times.Peek() > 10_000)) p.Times.Dequeue();
        }
    }

    /// <summary>Frames per second over the last second, 1% low over the last 10 s, average frame time; null when the process draws nothing.</summary>
    public (double Fps, double Low1, double FrameMs)? Read(int pid)
    {
        lock (_sync)
        {
            if (!_frames.TryGetValue(pid, out var p) || p.Times.Count < 3) return null;
            var times = p.Times.ToArray();
            var now = _session is null ? times[^1] : Math.Max(times[^1], (DateTime.Now - _session.Source.SessionStartTime).TotalMilliseconds);
            if (now - times[^1] > 1500) return null;

            var lastSecond = times.Count(x => now - x <= 1000);
            var intervals = new List<double>(times.Length);
            for (var i = 1; i < times.Length; i++) intervals.Add(times[i] - times[i - 1]);
            if (intervals.Count == 0) return null;
            intervals.Sort();
            var p99 = intervals[Math.Min(intervals.Count - 1, (int)(intervals.Count * 0.99))];
            var recent = times.Skip(Math.Max(0, times.Length - lastSecond - 1)).ToArray();
            var avg = recent.Length > 1 ? (recent[^1] - recent[0]) / (recent.Length - 1) : intervals.Average();
            return (lastSecond, p99 > 0 ? 1000 / p99 : 0, avg);
        }
    }

    public void Dispose() => Stop();
}
