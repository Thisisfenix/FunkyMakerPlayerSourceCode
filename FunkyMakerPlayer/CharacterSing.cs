using System;
using System.Collections.Generic;

namespace FunkyMakerPlayer;

/// <summary>
/// The sing poses of a level: which notes are being sung on each strumline, and the pose they give to its
/// characters. Shared by the game and the editors' previews. Copies FMM 1.12.9, measured frame by frame, its
/// oddities included:
/// <list type="bullet">
/// <item>A hold belongs to the strumline, not to the character: every frame it gives its pose to whoever is on the
/// strumline then (a character that joins half way starts singing it).</item>
/// <item>Lanes go from 0 to 3 and the last one wins, so with two holds at once the higher lane shows, stuck on its
/// first cell (the lower lane keeps taking the pose away). When one ends, the other starts over.</item>
/// <item>A tap during a hold is seen for one frame at most.</item>
/// <item>A pose the character doesn't have changes nothing.</item>
/// </list>
/// Event animations and the cells shown are in <see cref="SpriteAnimator"/>.
/// Per frame: notes (<see cref="Note"/>), <see cref="Apply"/>, events, <see cref="Advance"/>.
/// </summary>
public sealed class CharacterSing
{
    private const int Lanes = 4;

    /// <summary>
    /// A lap of cells 0 and 1 that ends this soon after its hold still starts another one: FMM (60 fps) counts the first
    /// frame past the end. Only for the laps: a hold that ended must not take the pose of the next note.
    /// </summary>
    private const float LastFrame = 0.014f;

    private sealed class Line
    {
        public readonly bool[]  Tapped  = new bool[Lanes];
        public readonly float[] HoldEnd = { -1f, -1f, -1f, -1f }; // song time, -1 = no hold
        public float LapUntil = -1f;
    }

    private readonly List<Line> _lines = new();

    private Line LineAt(int strumline)
    {
        while (_lines.Count <= strumline) _lines.Add(new Line());
        return _lines[strumline];
    }

    /// <summary>A note is hit now: its pose starts over. <paramref name="holdEnd"/> = song time a hold ends, -1 for a tap.</summary>
    public void Note(int strumline, int lane, float holdEnd = -1f)
    {
        if (strumline < 0 || lane is < 0 or >= Lanes) return;
        LineAt(strumline).Tapped[lane] = true;
        if (holdEnd > 0f) Hold(strumline, lane, holdEnd);
    }

    /// <summary>A hold is being held, without hitting it now (editors: playback started in the middle of it).</summary>
    public void Hold(int strumline, int lane, float holdEnd)
    {
        if (strumline < 0 || lane is < 0 or >= Lanes) return;
        var line = LineAt(strumline);
        line.HoldEnd[lane] = Math.Max(line.HoldEnd[lane], holdEnd);
    }

    /// <summary>The player let go of a hold before its end.</summary>
    public void DropHold(int strumline, int lane)
    {
        if (strumline >= 0 && strumline < _lines.Count && lane is >= 0 and < Lanes) _lines[strumline].HoldEnd[lane] = -1f;
    }

    public void Clear() => _lines.Clear();

    /// <summary>Gives the notes' poses to the characters. After the notes of the frame, before its events.</summary>
    public void Apply(FnmmLevel level, SpriteAnimator?[] animators, float songTime)
    {
        var objs = level.Scene.Objects;
        for (int j = 0; j < objs.Count && j < animators.Length; j++)
        {
            int sl = (int)objs[j].StrumLine;
            if (animators[j] is not { } anim) continue;
            anim.Holding = false;
            if (sl < 0 || sl >= _lines.Count) continue;
            var line = _lines[sl];
            anim.Holding = songTime < line.LapUntil;
            for (int lane = 0; lane < Lanes; lane++)
            {
                if (line.Tapped[lane]) anim.Sing(objs[j].SingAnimFor(lane), restart: true);
                if (line.HoldEnd[lane] <= 0f) continue;
                anim.Sing(objs[j].SingAnimFor(lane), restart: false);
                anim.Holding = true;
            }
        }
        foreach (var line in _lines)
        {
            for (int lane = 0; lane < Lanes; lane++)
            {
                line.Tapped[lane] = false;
                if (line.HoldEnd[lane] <= 0f) continue;
                if (songTime < line.HoldEnd[lane]) continue;
                line.LapUntil = line.HoldEnd[lane] + LastFrame;
                line.HoldEnd[lane] = -1f; // the first frame past the end still counted
            }
        }
    }

    /// <summary>Plays every object's animation forward by <paramref name="dt"/> seconds. After the events of the frame.</summary>
    public static void Advance(SpriteAnimator?[] animators, float dt)
    {
        foreach (var anim in animators) anim?.Update(dt);
    }

    /// <summary>
    /// After a jump to <paramref name="time"/> (the events already replayed): holds that are under way are held again
    /// and every character is where its last note left it, unless an event set its animation later.
    /// </summary>
    public void Seek(FnmmLevel level, SpriteAnimator?[] animators, float time)
    {
        Clear();
        var charts = level.Data.Strumlines;
        var objs = level.Scene.Objects;
        for (int sl = 0; sl < charts.Count; sl++)
        {
            int lastLane = -1;
            float lastEnd = -1f;
            bool held = false;
            for (int lane = 0; lane < Math.Min(Lanes, charts[sl].Count); lane++)
                foreach (var note in charts[sl][lane])
                {
                    if (note.Start >= time) continue; // hit by the game itself
                    float end = note.Start + Math.Max(0f, note.Duration);
                    if (note.Duration > 0f && end > time) { Hold(sl, lane, end); held = true; }
                    else if (end >= lastEnd) { lastEnd = end; lastLane = lane; }
                }
            if (held || lastLane < 0) continue; // a hold gives its pose on the next Apply
            for (int j = 0; j < objs.Count && j < animators.Length; j++)
            {
                if ((int)objs[j].StrumLine != sl || animators[j] is not { } anim || anim.LastEventTime >= lastEnd) continue;
                int pose = objs[j].SingAnimFor(lastLane);
                if (pose >= anim.AnimCount) continue;
                anim.SetAnimation(pose);
                anim.FastForward(time - lastEnd);
            }
        }
    }
}
