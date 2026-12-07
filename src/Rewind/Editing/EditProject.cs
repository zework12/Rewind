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

/// <summary>
/// How a clip looks in the frame: placement, colour, entrance and exit, and the transition from the previous clip.
/// X and Y shift the picture by a fraction of the frame size.
/// </summary>
public sealed record ClipLook
{
    public static readonly ClipLook Default = new();

    public double Scale { get; init; } = 1;
    public double X { get; init; }
    public double Y { get; init; }
    public double Rotation { get; init; }
    public double Opacity { get; init; } = 1;
    public bool FlipH { get; init; }

    public ColorSettings Color { get; init; } = ColorSettings.None;

    public string AnimIn { get; init; } = "";
    public double AnimInSec { get; init; } = 0.6;
    public string AnimOut { get; init; } = "";
    public double AnimOutSec { get; init; } = 0.6;
    /// <summary>Looping motion for the whole clip (id from <see cref="Catalog.Combos"/>).</summary>
    public string Combo { get; init; } = "";

    /// <summary>Transition from the previous clip into this one (id from <see cref="Catalog.Transitions"/>).</summary>
    public string Transition { get; init; } = "";
    public double TransitionSec { get; init; } = 0.8;

    /// <summary>Cropped share of each edge, 0..0.45.</summary>
    public double CropL { get; init; }
    public double CropT { get; init; }
    public double CropR { get; init; }
    public double CropB { get; init; }

    /// <summary>Mask shape (id from <see cref="Catalog.Masks"/>), its centre within the clip, size, angle, soft edge.</summary>
    public string Mask { get; init; } = "";
    public double MaskX { get; init; } = 0.5;
    public double MaskY { get; init; } = 0.5;
    public double MaskSize { get; init; } = 0.6;
    public double MaskRotation { get; init; }
    public double MaskFeather { get; init; }
    public bool MaskInvert { get; init; }

    /// <summary>Placement keyframes, times local to the clip; when present they drive scale, position, angle and opacity.</summary>
    public IReadOnlyList<Keyframe> Keys { get; init; } = Array.Empty<Keyframe>();

    [JsonIgnore]
    public bool HasShape => !string.IsNullOrEmpty(Mask) || CropL > 0 || CropT > 0 || CropR > 0 || CropB > 0;

    public bool Equals(ClipLook? other) => other is not null && EqualityContract == other.EqualityContract
        && Scale == other.Scale && X == other.X && Y == other.Y && Rotation == other.Rotation && Opacity == other.Opacity
        && FlipH == other.FlipH && Equals(Color, other.Color) && AnimIn == other.AnimIn && AnimInSec == other.AnimInSec
        && AnimOut == other.AnimOut && AnimOutSec == other.AnimOutSec && Combo == other.Combo && Transition == other.Transition
        && TransitionSec == other.TransitionSec && CropL == other.CropL && CropT == other.CropT && CropR == other.CropR
        && CropB == other.CropB && Mask == other.Mask && MaskX == other.MaskX && MaskY == other.MaskY
        && MaskSize == other.MaskSize && MaskRotation == other.MaskRotation && MaskFeather == other.MaskFeather
        && MaskInvert == other.MaskInvert && Keys.SequenceEqual(other.Keys);

    public override int GetHashCode() => HashCode.Combine(Scale, X, Y, Rotation, Mask, Keys.Count, Color);
}

/// <summary>Placement at one moment; values between keyframes change linearly.</summary>
public sealed record Keyframe(double Time, double Scale, double X, double Y, double Rotation, double Opacity);

/// <summary>Colour grading of a clip: a filter preset plus manual correction. All values are −1..1 unless noted.</summary>
public sealed record ColorSettings
{
    public static readonly ColorSettings None = new();

    public string Filter { get; init; } = "";
    /// <summary>Strength of the filter preset, 0..1.</summary>
    public double FilterAmount { get; init; } = 1;
    public double Brightness { get; init; }
    public double Contrast { get; init; }
    public double Saturation { get; init; }
    public double Temperature { get; init; }
    public double Tint { get; init; }
    public double Highlights { get; init; }
    public double Shadows { get; init; }
    public double Fade { get; init; }
    /// <summary>Darkened corners, 0..1.</summary>
    public double Vignette { get; init; }

    [JsonIgnore]
    public bool IsNeutral => string.IsNullOrEmpty(Filter) && Brightness == 0 && Contrast == 0 && Saturation == 0
                             && Temperature == 0 && Tint == 0 && Highlights == 0 && Shadows == 0 && Fade == 0;
}

/// <summary>
/// Sound processing of a clip or an audio item, rendered ahead of playback (see <see cref="AudioCache"/>):
/// voice pitch in semitones, noise reduction, loudness normalisation, and whether a speed change keeps the pitch.
/// </summary>
public sealed record SoundFx
{
    public static readonly SoundFx None = new();

    public double Pitch { get; init; }
    public bool Denoise { get; init; }
    public bool Normalize { get; init; }
    public bool KeepPitch { get; init; } = true;

    [JsonIgnore]
    public bool IsNeutral => Pitch == 0 && !Denoise && !Normalize;
}

/// <summary>One piece of a source clip placed on the timeline. Immutable; edits produce new instances.</summary>
public sealed record Segment(Guid Id, string Source, TimeSpan In, TimeSpan Out, double[] Gains)
{
    public static readonly TimeSpan MinLength = TimeSpan.FromMilliseconds(200);

    /// <summary>Playback speed, 0.25..4. The segment occupies <see cref="SourceLength"/> / Speed on the timeline.</summary>
    public double Speed { get; init; } = 1;
    /// <summary>Sound fade at the start and the end, seconds.</summary>
    public double FadeIn { get; init; }
    public double FadeOut { get; init; }
    public ClipLook Look { get; init; } = ClipLook.Default;
    public SoundFx Sound { get; init; } = SoundFx.None;

    /// <summary>Switched off: keeps its place on the timeline but shows black and stays silent.</summary>
    public bool Disabled { get; init; }

    /// <summary>A still picture of the source frame at <see cref="In"/>, held for <see cref="FreezeSec"/> seconds.</summary>
    public double FreezeSec { get; init; }

    [JsonIgnore]
    public bool IsFreeze => FreezeSec > 0;

    public TimeSpan SourceLength => Out - In;

    /// <summary>Length on the timeline.</summary>
    public TimeSpan Length => IsFreeze ? TimeSpan.FromSeconds(FreezeSec) : TimeSpan.FromTicks((long)Math.Round((Out - In).Ticks / Speed));

    /// <summary>Source time shown at <paramref name="offset"/> from the segment's timeline start (may leave In..Out).</summary>
    public TimeSpan SourceAt(TimeSpan offset) => IsFreeze ? In : In + TimeSpan.FromTicks((long)Math.Round(offset.Ticks * Speed));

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

public enum OverlayKind { Text, Subtitle, Sticker, Effect, Audio }

/// <summary>
/// An item on an overlay track above the video: a caption, a subtitle line, a sticker or a time-ranged effect.
/// X and Y are the item's centre as a fraction of the frame; Size is the text height in frame pixels at 1080p.
/// </summary>
public sealed record Overlay(Guid Id, OverlayKind Kind, int Track, TimeSpan Start, TimeSpan Length)
{
    public static readonly TimeSpan MinLength = TimeSpan.FromMilliseconds(200);
    public const int MaxTracks = 3;
    /// <summary>Music and sound tracks below the clip's own sound lanes.</summary>
    public const int AudioTracks = 2;

    public TimeSpan End => Start + Length;

    // text and subtitles
    public string Text { get; init; } = "";
    public string Font { get; init; } = "Segoe UI";
    public double Size { get; init; } = 72;
    public bool Bold { get; init; } = true;
    public bool Italic { get; init; }
    public string Fill { get; init; } = "#FFFFFF";
    public string Stroke { get; init; } = "#000000";
    public double StrokeWidth { get; init; }
    /// <summary>Plate behind the text, empty for none.</summary>
    public string Plate { get; init; } = "";
    public bool Shadow { get; init; } = true;

    // stickers
    public string Sticker { get; init; } = "";
    public string ImagePath { get; init; } = "";

    // effects; Effect "grade" is an adjustment layer that grades everything under it
    public string Effect { get; init; } = "";
    public double Intensity { get; init; } = 0.5;
    public ColorSettings Color { get; init; } = ColorSettings.None;
    /// <summary>Looping motion for the whole item (id from <see cref="Catalog.Combos"/>).</summary>
    public string Combo { get; init; } = "";

    // placement
    public double X { get; init; } = 0.5;
    public double Y { get; init; } = 0.5;
    public double Scale { get; init; } = 1;
    public double Rotation { get; init; }
    public double Opacity { get; init; } = 1;

    /// <summary>Placement keyframes, times local to the item (X and Y are the centre, like the item's own).</summary>
    public IReadOnlyList<Keyframe> Keys { get; init; } = Array.Empty<Keyframe>();

    public string AnimIn { get; init; } = "";
    public double AnimInSec { get; init; } = 0.4;
    public string AnimOut { get; init; } = "";
    public double AnimOutSec { get; init; } = 0.4;

    // sound items
    public string AudioPath { get; init; } = "";
    /// <summary>Music gets quieter while someone speaks (microphone or voice chat), in the saved video.</summary>
    public bool Duck { get; init; }
    /// <summary>Audio stream of the file (ffmpeg 0:a:N).</summary>
    public int AudioStream { get; init; }
    /// <summary>Where in the file the item starts, seconds.</summary>
    public double AudioOffset { get; init; }
    public double Volume { get; init; } = 1;
    public double FadeIn { get; init; }
    public double FadeOut { get; init; }
    public SoundFx Sound { get; init; } = SoundFx.None;
    /// <summary>Display name of a sound item.</summary>
    public string Title { get; init; } = "";

    /// <summary>Switched off: stays on its track but is neither shown nor heard nor exported.</summary>
    public bool Disabled { get; init; }

    [JsonIgnore]
    public bool IsVisual => Kind is not (OverlayKind.Effect or OverlayKind.Audio);

    [JsonIgnore]
    public bool IsAudio => Kind == OverlayKind.Audio;
}

/// <summary>Whole-timeline settings of an audio lane.</summary>
public sealed class LaneState
{
    public double Volume { get; set; } = 1;
    public bool Muted { get; set; }
}

/// <summary>
/// The edit: an ordered list of clip segments that play back to back (a magnetic timeline, no gaps), overlay items
/// placed freely on their own tracks, lane volumes and an undo history. Saved as JSON so an unfinished edit survives
/// closing the editor.
/// </summary>
public sealed class EditProject
{
    public static readonly string DefaultPath = Path.Combine(AppSettings.LocalDir, "editor", "project.json");

    /// <summary>Project name shown on the home page and in the editor's title.</summary>
    public string Name { get; set; } = "";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private sealed record State(IReadOnlyList<Segment> Segments, IReadOnlyList<Overlay> Overlays, IReadOnlyList<TimeSpan> Markers);

    private readonly Stack<State> _undo = new();
    private readonly Stack<State> _redo = new();

    public IReadOnlyList<Segment> Segments { get; private set; } = Array.Empty<Segment>();
    public IReadOnlyList<Overlay> Overlays { get; private set; } = Array.Empty<Overlay>();
    /// <summary>Timeline bookmarks, sorted.</summary>
    public IReadOnlyList<TimeSpan> Markers { get; private set; } = Array.Empty<TimeSpan>();
    public LaneState[] LaneStates { get; } = Enumerable.Range(0, Lanes.Count).Select(_ => new LaneState()).ToArray();

    /// <summary>Raised after any change of segments or overlays (edit, undo, redo, load).</summary>
    public event Action? Changed;

    public TimeSpan ClipsDuration => Segments.Aggregate(TimeSpan.Zero, (t, s) => t + s.Length);

    /// <summary>The whole edit: clips, or overlays that run past them.</summary>
    public TimeSpan Duration
    {
        get
        {
            var d = ClipsDuration;
            foreach (var o in Overlays) if (o.End > d) d = o.End;
            return d;
        }
    }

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

    public Overlay? OverlayById(Guid id) => Overlays.FirstOrDefault(o => o.Id == id);

    /// <summary>Segment under a timeline position (the last one at or after the end), or −1 when empty.</summary>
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

    /// <summary>Transition length at the cut before segment <paramref name="i"/>, limited by both neighbours.</summary>
    public TimeSpan TransitionAt(int i)
    {
        if (i <= 0 || i >= Segments.Count || string.IsNullOrEmpty(Segments[i].Look.Transition)) return TimeSpan.Zero;
        var d = TimeSpan.FromSeconds(Math.Clamp(Segments[i].Look.TransitionSec, 0.1, 3));
        var limit = TimeSpan.FromTicks(Math.Min(Segments[i - 1].Length.Ticks, Segments[i].Length.Ticks));
        return d < limit ? d : limit;
    }

    public double EffectiveGain(Segment s, int lane)
    {
        var st = LaneStates[lane];
        return st.Muted ? 0 : st.Volume * s.Gain(lane);
    }

    // ---------------------------------------------------------------- edits

    private State Current => new(Segments, Overlays, Markers);

    private void Commit(IReadOnlyList<Segment>? segments = null, IReadOnlyList<Overlay>? overlays = null)
    {
        _undo.Push(Current);
        _redo.Clear();
        Segments = segments ?? Segments;
        Overlays = overlays ?? Overlays;
        Changed?.Invoke();
    }

    /// <summary>Replaces one segment with several (pauses cut out) as a single undo step.</summary>
    public void ReplaceSegment(Guid id, IEnumerable<Segment> parts)
    {
        var list = Segments.ToList();
        var i = list.FindIndex(s => s.Id == id);
        if (i < 0) return;
        list.RemoveAt(i);
        list.InsertRange(i, parts);
        Commit(list);
    }

    /// <summary>Replaces the whole video track (a highlight reel) as a single undo step.</summary>
    public void ReplaceSegments(IEnumerable<Segment> segments) => Commit(segments.ToList());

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
        var list = Segments.ToList();
        if (s.IsFreeze)
        {
            list[i] = s with { FreezeSec = offset.TotalSeconds, Look = s.Look with { AnimOut = "" } };
            list.Insert(i + 1, s with
            {
                Id = Guid.NewGuid(), FreezeSec = (s.Length - offset).TotalSeconds, Gains = (double[])s.Gains.Clone(),
                Look = s.Look with { AnimIn = "", Transition = "" },
            });
            Commit(list);
            return true;
        }
        var cut = s.SourceAt(offset);
        // The entrance stays with the first half, the exit with the second.
        list[i] = s with { Out = cut, FadeOut = 0, Look = s.Look with { AnimOut = "" } };
        list.Insert(i + 1, s with
        {
            Id = Guid.NewGuid(), In = cut, Gains = (double[])s.Gains.Clone(), FadeIn = 0,
            Look = s.Look with { AnimIn = "", Transition = "" },
        });
        Commit(list);
        return true;
    }

    /// <summary>Adds markers that came with a clip (moments marked during play).</summary>
    public void AddMarkers(IEnumerable<TimeSpan> times)
    {
        var add = times.ToList();
        if (add.Count == 0) return;
        Markers = Markers.Concat(add).Distinct().OrderBy(m => m).ToList();
        Changed?.Invoke();
    }

    /// <summary>Adds a marker at <paramref name="t"/>, or removes the one within <paramref name="near"/> of it.</summary>
    public bool ToggleMarker(TimeSpan t, TimeSpan near)
    {
        var existing = Markers.Where(m => (m - t).Duration() <= near).ToList();
        _undo.Push(Current);
        _redo.Clear();
        Markers = existing.Count > 0
            ? Markers.Except(existing).ToList()
            : Markers.Append(t).OrderBy(m => m).ToList();
        Changed?.Invoke();
        return existing.Count == 0;
    }

    /// <summary>Inserts a still frame of the picture at <paramref name="t"/>, splitting the clip there.</summary>
    public Segment? InsertFreeze(TimeSpan t, double seconds)
    {
        var i = IndexAt(t);
        if (i < 0) return null;
        var s = Segments[i];
        var offset = t - StartOf(i);
        var at = s.SourceAt(offset < TimeSpan.Zero ? TimeSpan.Zero : offset);
        var still = s with
        {
            Id = Guid.NewGuid(), In = at, Out = at + TimeSpan.FromMilliseconds(40), FreezeSec = seconds, Speed = 1,
            Gains = (double[])s.Gains.Clone(), FadeIn = 0, FadeOut = 0,
            Look = s.Look with { AnimIn = "", AnimOut = "", Transition = "" },
        };
        var list = Segments.ToList();
        if (!s.IsFreeze && offset >= Segment.MinLength && s.Length - offset >= Segment.MinLength)
        {
            list[i] = s with { Out = at, FadeOut = 0, Look = s.Look with { AnimOut = "" } };
            list.Insert(i + 1, still);
            list.Insert(i + 2, s with
            {
                Id = Guid.NewGuid(), In = at, Gains = (double[])s.Gains.Clone(), FadeIn = 0,
                Look = s.Look with { AnimIn = "", Transition = "" },
            });
        }
        else list.Insert(offset < s.Length / 2 ? i : i + 1, still);
        Commit(list);
        return still;
    }

    /// <summary>Deletes the part of the clip under <paramref name="t"/> before (or after) it. False at an edge.</summary>
    public bool TrimAt(TimeSpan t, bool keepRight)
    {
        var i = IndexAt(t);
        if (i < 0) return false;
        var s = Segments[i];
        var offset = t - StartOf(i);
        if (offset < Segment.MinLength || s.Length - offset < Segment.MinLength) return false;
        var list = Segments.ToList();
        if (s.IsFreeze)
            list[i] = s with { FreezeSec = keepRight ? (s.Length - offset).TotalSeconds : offset.TotalSeconds };
        else
        {
            var cut = s.SourceAt(offset);
            list[i] = keepRight ? s with { In = cut } : s with { Out = cut };
        }
        Commit(list);
        return true;
    }

    public void Remove(Guid id)
    {
        var i = IndexOf(id);
        if (i >= 0)
        {
            var list = Segments.ToList();
            list.RemoveAt(i);
            Commit(list);
            return;
        }
        if (OverlayById(id) is { } o) Commit(overlays: Overlays.Where(x => x.Id != o.Id).ToList());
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

    /// <summary>Replaces one segment (trim, look, volume). <paramref name="mergeUndo"/> folds repeated tweaks into one step.</summary>
    public void Replace(Segment updated, bool mergeUndo = false)
    {
        var i = IndexOf(updated.Id);
        if (i < 0) return;
        var list = Segments.ToList();
        list[i] = updated;
        Apply(list, null, mergeUndo);
    }

    /// <summary>Applies <paramref name="change"/> to every segment (look shared by the whole edit).</summary>
    public void ReplaceAll(Func<Segment, Segment> change) => Commit(Segments.Select(change).ToList());

    public void AddOverlay(Overlay item) => Commit(overlays: Overlays.Append(item).ToList());

    public void AddOverlays(IEnumerable<Overlay> items) => Commit(overlays: Overlays.Concat(items).ToList());

    /// <summary>Swaps the whole overlay list in one undo step (e.g. subtitles recognised again).</summary>
    public void SetOverlays(IEnumerable<Overlay> items) => Commit(overlays: items.ToList());

    /// <summary>Cuts an overlay item in two at <paramref name="at"/>; returns the second half, or null when too close to an edge.</summary>
    public Overlay? SplitOverlay(Guid id, TimeSpan at)
    {
        if (OverlayById(id) is not { } o || at < o.Start + Overlay.MinLength || at > o.End - Overlay.MinLength) return null;
        var second = o with { Id = Guid.NewGuid(), Start = at, Length = o.End - at, AnimIn = "" };
        var list = Overlays.Select(x => x.Id == id ? x with { Length = at - x.Start, AnimOut = "" } : x).Append(second).ToList();
        Commit(overlays: list);
        return second;
    }

    public void ReplaceOverlay(Overlay updated, bool mergeUndo = false)
    {
        var list = Overlays.ToList();
        var i = list.FindIndex(o => o.Id == updated.Id);
        if (i < 0) return;
        list[i] = updated;
        Apply(null, list, mergeUndo);
    }

    private void Apply(IReadOnlyList<Segment>? segments, IReadOnlyList<Overlay>? overlays, bool mergeUndo)
    {
        if (mergeUndo && _undo.Count > 0)
        {
            Segments = segments ?? Segments;
            Overlays = overlays ?? Overlays;
            _redo.Clear();
            Changed?.Invoke();
        }
        else Commit(segments, overlays);
    }

    /// <summary>Records the current state once before a series of replacements with mergeUndo.</summary>
    public void BeginGesture()
    {
        _undo.Push(Current);
        _redo.Clear();
    }

    /// <summary>Lowest overlay track free over [start, start+length), or the last track when all are busy.</summary>
    public int FreeTrack(TimeSpan start, TimeSpan length, Guid? except = null, bool audio = false)
    {
        var end = start + length;
        var count = audio ? Overlay.AudioTracks : Overlay.MaxTracks;
        for (var track = 0; track < count; track++)
            if (!Overlays.Any(o => o.IsAudio == audio && o.Track == track && o.Id != except && o.Start < end && start < o.End)) return track;
        return count - 1;
    }

    /// <summary>Puts new content in place without an undo step (used to open, start or excerpt a project).</summary>
    public void ReplaceContent(IEnumerable<Segment> segments, IEnumerable<Overlay> overlays, IEnumerable<TimeSpan>? markers = null)
    {
        _undo.Clear();
        _redo.Clear();
        Segments = segments.ToList();
        Overlays = overlays.ToList();
        Markers = (markers ?? Array.Empty<TimeSpan>()).Order().ToList();
        foreach (var l in LaneStates)
        {
            l.Volume = 1;
            l.Muted = false;
        }
        Changed?.Invoke();
    }

    public void Clear()
    {
        if (Segments.Count == 0 && Overlays.Count == 0) return;
        Commit(Array.Empty<Segment>(), Array.Empty<Overlay>());
        Markers = Array.Empty<TimeSpan>();
    }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        _redo.Push(Current);
        Restore(_undo.Pop());
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        _undo.Push(Current);
        Restore(_redo.Pop());
        return true;
    }

    private void Restore(State s)
    {
        Segments = s.Segments;
        Overlays = s.Overlays;
        Markers = s.Markers;
        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- persistence

    private sealed class SegmentDto
    {
        public string Source { get; set; } = "";
        public double In { get; set; }
        public double Out { get; set; }
        public double[]? Gains { get; set; }
        public double Speed { get; set; } = 1;
        public double FadeIn { get; set; }
        public double FadeOut { get; set; }
        public ClipLook? Look { get; set; }
        public SoundFx? Sound { get; set; }
        public double FreezeSec { get; set; }
        public bool Disabled { get; set; }
    }

    private sealed class OverlayDto
    {
        public OverlayKind Kind { get; set; }
        public int Track { get; set; }
        public double Start { get; set; }
        public double Length { get; set; }
        public Overlay? Item { get; set; }
    }

    private sealed class ProjectDto
    {
        public int Version { get; set; } = 2;
        public string? Name { get; set; }
        public List<SegmentDto>? Segments { get; set; }
        public List<OverlayDto>? Overlays { get; set; }
        public List<double>? Markers { get; set; }
        public double[]? LaneVolumes { get; set; }
        public bool[]? LaneMuted { get; set; }
    }

    public void Save(string path)
    {
        var dto = new ProjectDto
        {
            Name = Name,
            Segments = Segments.Select(s => new SegmentDto
            {
                Source = s.Source, In = s.In.TotalSeconds, Out = s.Out.TotalSeconds, Gains = s.Gains,
                Speed = s.Speed, FadeIn = s.FadeIn, FadeOut = s.FadeOut, Look = s.Look, Sound = s.Sound, FreezeSec = s.FreezeSec, Disabled = s.Disabled,
            }).ToList(),
            Overlays = Overlays.Select(o => new OverlayDto
            {
                Kind = o.Kind, Track = o.Track, Start = o.Start.TotalSeconds, Length = o.Length.TotalSeconds, Item = o,
            }).ToList(),
            Markers = Markers.Select(m => m.TotalSeconds).ToList(),
            LaneVolumes = LaneStates.Select(l => l.Volume).ToArray(),
            LaneMuted = LaneStates.Select(l => l.Muted).ToArray(),
        };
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
                TimeSpan.FromSeconds(s.Out), gains)
            {
                Speed = Math.Clamp(s.Speed <= 0 ? 1 : s.Speed, 0.25, 4),
                FadeIn = Math.Max(0, s.FadeIn),
                FadeOut = Math.Max(0, s.FadeOut),
                Look = s.Look ?? ClipLook.Default,
                Sound = s.Sound ?? SoundFx.None,
                FreezeSec = Math.Max(0, s.FreezeSec),
                Disabled = s.Disabled,
            });
        }
        var overlays = new List<Overlay>();
        foreach (var o in dto.Overlays ?? new List<OverlayDto>())
        {
            if (o.Item is null || o.Length < Overlay.MinLength.TotalSeconds) continue;
            overlays.Add(o.Item with
            {
                Id = Guid.NewGuid(), Kind = o.Kind, Track = Math.Clamp(o.Track, 0, (o.Kind == OverlayKind.Audio ? Overlay.AudioTracks : Overlay.MaxTracks) - 1),
                Start = TimeSpan.FromSeconds(Math.Max(0, o.Start)), Length = TimeSpan.FromSeconds(o.Length),
            });
        }
        for (var i = 0; i < Lanes.Count; i++)
        {
            if (dto.LaneVolumes is { } v && i < v.Length) LaneStates[i].Volume = Math.Clamp(v[i], 0, 2);
            if (dto.LaneMuted is { } m && i < m.Length) LaneStates[i].Muted = m[i];
        }
        _undo.Clear();
        _redo.Clear();
        Name = dto.Name ?? "";
        Segments = list;
        Overlays = overlays;
        Markers = (dto.Markers ?? new List<double>()).Where(m => m >= 0).Order().Select(TimeSpan.FromSeconds).ToList();
        Changed?.Invoke();
        return missing;
    }
}
