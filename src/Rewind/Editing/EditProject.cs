using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rewind.Services;

namespace Rewind.Editing;

/// <summary>Audio lanes of the editor timeline, in display order.</summary>
public static class Lanes
{
    public const int Microphone = 0;
    public const int VoiceChat = 1;
    public const int System = 2;
    public const int Count = 3;

    public static readonly string[] Names =
    {
        Rewind.Audio.TrackNames.Microphone,
        Rewind.Audio.TrackNames.VoiceChat,
        Rewind.Audio.TrackNames.System,
    };

    public static readonly string[] BrushKeys = { "MicBrush", "VoiceBrush", "DesktopBrush" };

    /// <summary>
    /// Audio stream (ffmpeg 0:a:N) that feeds a lane, or −1. Rewind clips carry mix, mic, voice, system;
    /// any other file with a single sound track lands on the system lane.
    /// </summary>
    public static int StreamFor(int lane, int audioCount) => audioCount switch
    {
        <= 0 => -1,
        1 => lane == System ? 0 : -1,
        _ => lane + 1 < audioCount ? lane + 1 : -1,
    };
}

/// <summary>One piece of a source clip placed on the timeline. Immutable; edits produce new instances.</summary>
public sealed record Segment(Guid Id, string Source, TimeSpan In, TimeSpan Out, double[] Gains)
{
    public static readonly TimeSpan MinLength = TimeSpan.FromMilliseconds(200);

    public TimeSpan Length => Out - In;

    public double Gain(int lane) => (uint)lane < (uint)Gains.Length ? Gains[lane] : 1;

    public static Segment Create(string source, TimeSpan from, TimeSpan to) =>
        new(Guid.NewGuid(), source, from, to, Enumerable.Repeat(1.0, Lanes.Count).ToArray());

    public Segment WithGain(int lane, double gain)
    {
        var g = (double[])Gains.Clone();
        if ((uint)lane < (uint)g.Length) g[lane] = Math.Clamp(gain, 0, 2);
        return this with { Gains = g };
    }
}

/// <summary>Whole-timeline settings of an audio lane.</summary>
public sealed class LaneState
{
    public double Volume { get; set; } = 1;
    public bool Muted { get; set; }
}

/// <summary>
/// The edit: an ordered list of segments that play back to back (a magnetic timeline, no gaps),
/// lane volumes and an undo history. Saved as JSON so an unfinished edit survives closing the editor.
/// </summary>
public sealed class EditProject
{
    public static readonly string DefaultPath = Path.Combine(AppSettings.LocalDir, "editor", "project.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly Stack<IReadOnlyList<Segment>> _undo = new();
    private readonly Stack<IReadOnlyList<Segment>> _redo = new();

    public IReadOnlyList<Segment> Segments { get; private set; } = Array.Empty<Segment>();
    public LaneState[] LaneStates { get; } = Enumerable.Range(0, Lanes.Count).Select(_ => new LaneState()).ToArray();

    /// <summary>Raised after any change of segments (edit, undo, redo, load).</summary>
    public event Action? Changed;

    public TimeSpan Duration => Segments.Aggregate(TimeSpan.Zero, (t, s) => t + s.Length);
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public TimeSpan StartOf(int index)
    {
        var t = TimeSpan.Zero;
        for (var i = 0; i < index && i < Segments.Count; i++) t += Segments[i].Length;
        return t;
    }

    public int IndexOf(Guid id)
    {
        for (var i = 0; i < Segments.Count; i++) if (Segments[i].Id == id) return i;
        return -1;
    }

    /// <summary>Segment under a timeline position (the last one for the very end), or −1.</summary>
    public int IndexAt(TimeSpan t)
    {
        var start = TimeSpan.Zero;
        for (var i = 0; i < Segments.Count; i++)
        {
            var end = start + Segments[i].Length;
            if (t < end) return i;
            start = end;
        }
        return Segments.Count - 1;
    }

    public double EffectiveGain(Segment s, int lane)
    {
        var st = LaneStates[lane];
        return st.Muted ? 0 : st.Volume * s.Gain(lane);
    }

    // ---------------------------------------------------------------- edits

    private void Commit(IReadOnlyList<Segment> next)
    {
        _undo.Push(Segments);
        _redo.Clear();
        Segments = next;
        Changed?.Invoke();
    }

    public void Append(IEnumerable<Segment> items, int at = -1)
    {
        var list = Segments.ToList();
        if (at < 0 || at > list.Count) at = list.Count;
        list.InsertRange(at, items);
        Commit(list);
    }

    /// <summary>Cuts the segment under <paramref name="t"/> in two. Returns false next to an existing cut.</summary>
    public bool SplitAt(TimeSpan t)
    {
        var i = IndexAt(t);
        if (i < 0) return false;
        var s = Segments[i];
        var offset = t - StartOf(i);
        if (offset < Segment.MinLength || s.Length - offset < Segment.MinLength) return false;
        var cut = s.In + offset;
        var list = Segments.ToList();
        list[i] = s with { Out = cut };
        list.Insert(i + 1, s with { Id = Guid.NewGuid(), In = cut, Gains = (double[])s.Gains.Clone() });
        Commit(list);
        return true;
    }

    public void Remove(Guid id)
    {
        var i = IndexOf(id);
        if (i < 0) return;
        var list = Segments.ToList();
        list.RemoveAt(i);
        Commit(list);
    }

    public void Move(Guid id, int newIndex)
    {
        var i = IndexOf(id);
        if (i < 0) return;
        var list = Segments.ToList();
        var s = list[i];
        list.RemoveAt(i);
        newIndex = Math.Clamp(newIndex, 0, list.Count);
        if (newIndex == i) return;
        list.Insert(newIndex, s);
        Commit(list);
    }

    /// <summary>Replaces one segment (trim, volume). <paramref name="mergeUndo"/> folds repeated tweaks into one step.</summary>
    public void Replace(Segment updated, bool mergeUndo = false)
    {
        var i = IndexOf(updated.Id);
        if (i < 0) return;
        var list = Segments.ToList();
        list[i] = updated;
        if (mergeUndo && _undo.Count > 0)
        {
            Segments = list;
            _redo.Clear();
            Changed?.Invoke();
        }
        else Commit(list);
    }

    /// <summary>Records the current state once before a series of <see cref="Replace"/> calls with mergeUndo.</summary>
    public void BeginGesture()
    {
        _undo.Push(Segments);
        _redo.Clear();
    }

    public void Clear()
    {
        if (Segments.Count == 0) return;
        Commit(Array.Empty<Segment>());
    }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        _redo.Push(Segments);
        Segments = _undo.Pop();
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        _undo.Push(Segments);
        Segments = _redo.Pop();
        Changed?.Invoke();
        return true;
    }

    // ---------------------------------------------------------------- persistence

    private sealed record SegmentDto(string Source, double In, double Out, double[] Gains);

    private sealed record ProjectDto(int Version, List<SegmentDto> Segments, double[] LaneVolumes, bool[] LaneMuted);

    public void Save(string path)
    {
        var dto = new ProjectDto(1,
            Segments.Select(s => new SegmentDto(s.Source, s.In.TotalSeconds, s.Out.TotalSeconds, s.Gains)).ToList(),
            LaneStates.Select(l => l.Volume).ToArray(),
            LaneStates.Select(l => l.Muted).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(dto, Json));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Loads a saved edit; segments whose source file is gone are dropped and counted.</summary>
    public int Load(string path)
    {
        var dto = JsonSerializer.Deserialize<ProjectDto>(File.ReadAllText(path), Json)
                  ?? throw new InvalidDataException("Пустой файл проекта.");
        var missing = 0;
        var list = new List<Segment>();
        foreach (var s in dto.Segments ?? new List<SegmentDto>())
        {
            if (string.IsNullOrEmpty(s.Source) || !File.Exists(s.Source))
            {
                missing++;
                continue;
            }
            var gains = Enumerable.Range(0, Lanes.Count)
                .Select(i => s.Gains is { } g && i < g.Length ? Math.Clamp(g[i], 0, 2) : 1).ToArray();
            if (s.Out - s.In < Segment.MinLength.TotalSeconds) continue;
            list.Add(new Segment(Guid.NewGuid(), s.Source, TimeSpan.FromSeconds(Math.Max(0, s.In)),
                TimeSpan.FromSeconds(s.Out), gains));
        }
        for (var i = 0; i < Lanes.Count; i++)
        {
            if (dto.LaneVolumes is { } v && i < v.Length) LaneStates[i].Volume = Math.Clamp(v[i], 0, 2);
            if (dto.LaneMuted is { } m && i < m.Length) LaneStates[i].Muted = m[i];
        }
        _undo.Clear();
        _redo.Clear();
        Segments = list;
        Changed?.Invoke();
        return missing;
    }
}
