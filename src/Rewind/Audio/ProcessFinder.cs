using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Rewind.Services;

namespace Rewind.Audio;

/// <summary>Process tree helpers for choosing which app is the "friend's voice" track.</summary>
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
