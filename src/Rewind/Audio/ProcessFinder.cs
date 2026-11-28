using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Rewind.Services;

namespace Rewind.Audio;

/// <summary>Process tree helpers for choosing which app is the "voice's voice" track.</summary>
public static class ProcessFinder
{
    private const uint Th32csSnapProcess = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private readonly record struct Proc(int Pid, int ParentPid, string Name);

    private static List<Proc> Snapshot()
    {
        var list = new List<Proc>(512);
        var snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return list;
        try
        {
            var e = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32FirstW(snap, ref e)) return list;
            do
            {
                var name = e.szExeFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? e.szExeFile[..^4] : e.szExeFile;
                list.Add(new Proc((int)e.th32ProcessID, (int)e.th32ParentProcessID, name));
            } while (Process32NextW(snap, ref e));
        }
        finally
        {
            CloseHandle(snap);
        }
        return list;
    }

    /// <summary>
    /// Finds the top-most process of the app (e.g. the main Discord.exe whose children play the audio).
    /// When several independent trees exist, the largest one wins. Returns null if the app is not running.
    /// </summary>
    public static int? FindRootProcess(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        var all = Snapshot();
        var byPid = all.ToDictionary(p => p.Pid);
        var matches = all.Where(p => p.Name.Equals(processName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) return null;

        bool IsSameApp(int pid) => byPid.TryGetValue(pid, out var p) &&
                                   p.Name.Equals(processName, StringComparison.OrdinalIgnoreCase);

        var roots = matches.Where(p => p.ParentPid == p.Pid || !IsSameApp(p.ParentPid)).ToList();
        if (roots.Count == 0) return matches[0].Pid;
        if (roots.Count == 1) return roots[0].Pid;

        int TreeSize(int root)
        {
            var size = 0;
            foreach (var m in matches)
            {
                var cur = m;
                for (var depth = 0; depth < 32; depth++)
                {
                    if (cur.Pid == root) { size++; break; }
                    if (!byPid.TryGetValue(cur.ParentPid, out var parent) || parent.Pid == cur.Pid) break;
                    cur = parent;
                }
            }
            return size;
        }
        return roots.OrderByDescending(r => TreeSize(r.Pid)).First().Pid;
    }

    /// <summary>Voice and messaging apps in order of preference when nothing else decides.</summary>
    private static readonly string[] KnownVoiceApps =
    [
        "Discord", "DiscordPTB", "DiscordCanary", "Vesktop", "TeamSpeak", "ts3client_win64", "ts3client_win32",
        "Telegram", "TruChat", "Zoom", "ms-teams", "Teams", "Skype", "WhatsApp", "Viber", "Mumble", "Element",
        "Guilded", "Slack",
    ];

    /// <summary>Processes that use the microphone without being a conversation (recorders, overlays, system).</summary>
    private static readonly HashSet<string> NotVoiceApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Rewind", "audiodg", "svchost", "obs64", "obs32", "NVIDIA Share", "nvcontainer", "NVIDIA Overlay",
        "SoundRecorder", "VoiceRecorder", "Idle", "System",
    };

    /// <summary>
    /// Voice processors and virtual audio devices hold the microphone all the time (NVIDIA Broadcast, Krisp,
    /// Voicemeeter, SteelSeries Sonar …); they must never be mistaken for a call.
    /// </summary>
    private static readonly string[] AudioToolMarkers =
        ["Broadcast", "RTX Voice", "Krisp", "Voicemeeter", "voicemod", "Sonar", "SteelSeries", "Nahimic", "audiorelay", "EqualizerAPO", "Wave Link", "WaveLink"];

    private static bool IsAudioTool(string app) =>
        NotVoiceApps.Contains(app) || AudioToolMarkers.Any(m => app.Contains(m, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<string> VoiceAppSuggestions => KnownVoiceApps;

    /// <summary>
    /// Picks the app that most likely carries the conversation right now. A program that is using the
    /// microphone wins (that is what a call does); next a known voice app that is playing sound; then any
    /// known voice app that is running. Ties keep <paramref name="current"/>. Returns null when nothing fits.
    /// </summary>
    public static string? DetectVoiceApp(string? current, out bool usesMicrophone)
    {
        usesMicrophone = false;
        var all = Snapshot();
        var nameByPid = all.ToDictionary(p => p.Pid, p => p.Name);
        var running = new HashSet<string>(all.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        var capturing = ActiveSessionApps(DataFlow.Capture, nameByPid);
        var playing = ActiveSessionApps(DataFlow.Render, nameByPid);

        var scores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Add(string app, int points)
        {
            if (IsAudioTool(app)) return;
            scores[app] = scores.GetValueOrDefault(app) + points;
        }

        foreach (var app in capturing) Add(app, 4 + (playing.Contains(app) ? 1 : 0));
        foreach (var app in KnownVoiceApps)
        {
            if (!running.Contains(app)) continue;
            Add(app, 1 + (playing.Contains(app) ? 2 : 0));
        }
        if (scores.Count == 0) return null;

        var best = scores.Values.Max();
        var chosen = current is not null && scores.TryGetValue(current, out var cur) && cur == best
            ? current
            : scores.Where(kv => kv.Value == best)
                .OrderBy(kv => Array.FindIndex(KnownVoiceApps, k => k.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)) is var i && i >= 0 ? i : int.MaxValue)
                .First().Key;
        usesMicrophone = capturing.Contains(chosen);
        return chosen;
    }

    private static HashSet<string> ActiveSessionApps(DataFlow flow, Dictionary<int, string> nameByPid)
    {
        var apps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        using var s = sessions[i];
                        if (s.State != NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive) continue;
                        var pid = (int)s.GetProcessID;
                        if (pid == 0 || pid == Environment.ProcessId) continue;
                        if (nameByPid.TryGetValue(pid, out var name)) apps.Add(name);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Session scan ({flow}) failed: {ex.Message}");
        }
        return apps;
    }

    /// <summary>Names of apps that currently have an audio session on any output device (for the settings list).</summary>
    public static List<string> AppsWithAudio()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                var sessions = device.AudioSessionManager.Sessions;
                for (var i = 0; i < sessions.Count; i++)
                {
                    var pid = (int)sessions[i].GetProcessID;
                    if (pid == 0 || pid == Environment.ProcessId) continue;
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        names.Add(p.ProcessName);
                    }
                    catch (ArgumentException) { /* process exited */ }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Audio session enumeration failed: {ex.Message}");
        }
        names.Remove("audiodg");
        return names.ToList();
    }
}
