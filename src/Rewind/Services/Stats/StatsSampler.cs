using System.Globalization;
using System.Runtime.InteropServices;

namespace Rewind.Services.Stats;

public sealed record StatMetric(string Key, string Title, string Short, string Group);

public static class StatMetrics
{
    public static readonly StatMetric[] All =
    [
        new("fps", "Частота кадров", "FPS", "Кадры"),
        new("low1", "1% низкая частота", "1% LOW", "Кадры"),
        new("frametime", "Время кадра", "FT", "Кадры"),
        new("gpu", "Загрузка ГП", "GPU", "Видеокарта"),
        new("gputemp", "Температура ГП", "GPU T", "Видеокарта"),
        new("gpuclk", "Частота ГП", "GPU CLK", "Видеокарта"),
        new("gpuv", "Напряжение ГП", "GPU V", "Видеокарта"),
        new("gpupwr", "Энергопотребление ГП", "GPU PWR", "Видеокарта"),
        new("gpufan", "Вентилятор ГП", "GPU FAN", "Видеокарта"),
        new("vramclk", "Частота видеопамяти", "VRAM CLK", "Видеокарта"),
        new("vram", "Занято видеопамяти", "VRAM", "Видеокарта"),
        new("cpu", "Загрузка ЦП", "CPU", "Процессор"),
        new("cpuclk", "Частота ЦП", "CPU CLK", "Процессор"),
        new("cpupwr", "Питание ЦП", "CPU PWR", "Процессор"),
        new("ram", "Оперативная память", "RAM", "Процессор"),
    ];

    public static readonly string[] Basic = ["fps", "gpu", "cpu"];

    public static readonly string[] Extended = ["fps", "low1", "frametime", "gpu", "gputemp", "gpuclk", "gpuv", "gpupwr", "vram", "cpu", "cpuclk", "cpupwr", "ram"];

    public static StatMetric? Find(string key) => All.FirstOrDefault(m => m.Key == key);
}

/// <summary>
/// Reads the statistics twice a second while someone needs them (the on-screen counter or the panel),
/// and stops completely otherwise so a laptop's discrete GPU is not kept awake.
/// </summary>
public sealed class StatsSampler
{
    public static StatsSampler Instance { get; } = new();

    private readonly object _sync = new();
    private readonly HashSet<object> _users = new();
    private readonly FrameMonitor _frames = new();
    private Timer? _timer;
    private PdhQuery? _pdh;
    private IntPtr _gpuEngine, _gpuMemory, _cpuUtil, _cpuPerf, _cpuPower;
    private NvidiaGpu? _nvidia;
    private int _lastPid;
    private readonly int _ownPid = Environment.ProcessId;

    private StatsSampler() { }

    /// <summary>Formatted values by metric key; a missing key means "not available on this computer".</summary>
    public IReadOnlyDictionary<string, string> Values { get; private set; } = new Dictionary<string, string>();

    /// <summary>Raised on a pool thread after each reading.</summary>
    public event Action? Updated;

    public FrameMonitor Frames => _frames;

    public string? GpuName => _nvidia?.Name;

    public void Acquire(object user)
    {
        lock (_sync)
        {
            if (!_users.Add(user) || _users.Count > 1) return;
            _pdh = new PdhQuery();
            _gpuEngine = _pdh.Add(@"\GPU Engine(*engtype_3D)\Utilization Percentage");
            _gpuMemory = _pdh.Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
            _cpuUtil = _pdh.Add(@"\Processor Information(_Total)\% Processor Utility");
            _cpuPerf = _pdh.Add(@"\Processor Information(_Total)\% Processor Performance");
            _cpuPower = _pdh.Add(@"\Energy Meter(*)\Power");
            _pdh.Collect();
            _nvidia = NvidiaGpu.TryCreate();
            _frames.Start();
            _timer = new Timer(_ => Sample(), null, 500, 500);
        }
    }

    public void Release(object user)
    {
        lock (_sync)
        {
            if (!_users.Remove(user) || _users.Count > 0) return;
            _timer?.Dispose();
            _timer = null;
            _frames.Stop();
            _pdh?.Dispose();
            _pdh = null;
            _nvidia?.Dispose();
            _nvidia = null;
            Values = new Dictionary<string, string>();
        }
    }

    /// <summary>Tries the frame counter again (after the permission was granted).</summary>
    public void RestartFrames()
    {
        lock (_sync)
        {
            if (_timer is null) return;
            _frames.Stop();
            _frames.Start();
        }
    }

    private void Sample()
    {
        Dictionary<string, string> v;
        lock (_sync)
        {
            if (_pdh is null) return;
            _pdh.Collect();
            v = new Dictionary<string, string>();
            var ci = CultureInfo.GetCultureInfo("ru-RU");

            // Frames of the window in front (the game); the panel itself does not count.
            var pid = ForegroundPid();
            if (pid != 0 && pid != _ownPid) _lastPid = pid;
            if (_frames.Problem is null)
            {
                var f = _lastPid != 0 ? _frames.Read(_lastPid) : null;
                v["fps"] = f is { } a ? $"{a.Fps:0}" : "—";
                v["low1"] = f is { } b ? $"{b.Low1:0}" : "—";
                v["frametime"] = f is { } c ? string.Format(ci, "{0:0.0} мс", c.FrameMs) : "—";
            }

            if (_nvidia is { } nv)
            {
                Put(v, "gpu", nv.Load, "{0:0} %");
                Put(v, "gputemp", nv.Temperature, "{0:0} °C");
                Put(v, "gpuclk", nv.CoreClock, "{0:0} МГц");
                Put(v, "gpuv", nv.Voltage, "{0:0.000} В", ci);
                Put(v, "gpupwr", nv.PowerWatts, "{0:0} Вт");
                Put(v, "gpufan", nv.Fan, "{0:0} %");
                Put(v, "vramclk", nv.MemoryClock, "{0:0} МГц");
                if (nv.MemoryUsedMb is { } mb) v["vram"] = mb >= 1024 ? string.Format(ci, "{0:0.0} ГБ", mb / 1024) : $"{mb:0} МБ";
            }
            else
            {
                var load = PdhQuery.Values(_gpuEngine)
                    .GroupBy(x => Luid(x.Name))
                    .Select(g => g.Sum(x => x.Value))
                    .DefaultIfEmpty(-1).Max();
                if (load >= 0) v["gpu"] = $"{Math.Min(100, load):0} %";
                var mem = PdhQuery.Values(_gpuMemory).Select(x => x.Value).DefaultIfEmpty(-1).Max();
                if (mem >= 0) v["vram"] = mem >= 1 << 30 ? string.Format(ci, "{0:0.0} ГБ", mem / (1 << 30)) : $"{mem / (1 << 20):0} МБ";
            }

            if (PdhQuery.Value(_cpuUtil) is { } cpu) v["cpu"] = $"{Math.Min(100, cpu):0} %";
            if (PdhQuery.Value(_cpuPerf) is { } perf && CpuInfo.BaseMhz > 0) v["cpuclk"] = $"{CpuInfo.BaseMhz * perf / 100:0} МГц";
            var pkg = PdhQuery.Values(_cpuPower).Where(x => x.Name.Contains("PKG", StringComparison.OrdinalIgnoreCase)).ToList();
            if (pkg.Count > 0) v["cpupwr"] = string.Format(ci, "{0:0.0} Вт", pkg.Sum(x => x.Value) / 1000);
            if (CpuInfo.Memory() is { } ram) v["ram"] = string.Format(ci, "{0:0.0} / {1:0} ГБ", ram.Used, ram.Total);

            Values = v;
        }
        Updated?.Invoke();
    }

    private static void Put(Dictionary<string, string> v, string key, double? value, string format, IFormatProvider? fp = null)
    {
        if (value is { } x) v[key] = string.Format(fp ?? CultureInfo.InvariantCulture, format, x);
    }

    private static string Luid(string instance)
    {
        var i = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return instance;
        var end = instance.IndexOf("_phys", i, StringComparison.OrdinalIgnoreCase);
        return end > i ? instance[i..end] : instance[i..];
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    private static int ForegroundPid()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(h, out var pid);
        return pid;
    }
}
