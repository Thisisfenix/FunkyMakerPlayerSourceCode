using System;
using System.Collections.Generic;
using System.Linq;
using FunkyMakerPlayer.Replay;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace FunkyMakerPlayer;

/// <summary>
/// Watching a replay (fork): the other players of a room match, and the controls.
/// <list type="bullet">
/// <item>Room matches: strumline 0 is the saving player and strumline 1 their rival, as they saw it.
/// Every other track is played unseen (<see cref="_replayGhosts"/>), so the score list shows
/// everyone and the health bar shows the same score difference as the match, from the players'
/// real press times (live, the others' scores arrived late).</item>
/// <item>Controls: a strip under the game picture (the picture is fitted above it, see
/// ComputeLetterbox, so nothing covers the HUD): REPLAY and the players (or a replay message),
/// back 5 s, play / pause, forward 5 s, speed (0.5x-2x, music pitched like the Freeplay song rate)
/// and a progress bar to click or drag. The Timeskip keys jump through the replay too; no other keys.</item>
/// <item>Jumping: back = every replayed strumline starts over and is played up to the target at
/// once; forward = played on from where it is. Notes in between are judged as when watching.</item>
/// </list>
/// </summary>
public partial class Game1
{
    /// <summary>Room replays: tracks played without a strumline on screen (everyone but strumlines 0 and 1).</summary>
    private readonly List<(ReplayTrack Track, NoteRenderer Renderer)> _replayGhosts = new();

    private static readonly float[] ReplaySpeeds = { 0.5f, 0.75f, 1f, 1.25f, 1.5f, 2f };
    private float _replaySpeed = 1f;
    /// <summary>The viewer jumped: the end result isn't compared with the recording.</summary>
    private bool _replaySeeked;
    /// <summary>Health while watching (solo and older online replays), to put it back on a jump back.</summary>
    private readonly List<(float T, float Health, float Opp)> _replayHealthLog = new();

    private Point _replayPointer = new(-9999, -9999);
    private bool _replayPointerWasDown;
    private float? _replayDragFraction;
    private Rectangle _rcPanel, _rcBack, _rcPlay, _rcFwd, _rcSpeed, _rcBar, _rcFull, _rcShow;
    private int _rcBarTouchPad = 8;
    /// <summary>The viewer hid the strip (fullscreen button): the game fills the window. Kept for the session.</summary>
    private bool _replayStripHidden;
    private float _replayShowButtonFade; // the small "show controls" button: seconds since the pointer moved

    /// <summary>
    /// Speed of the song clock: the Freeplay song rate (the recorded one when watching) times the
    /// replay watch speed, kept in the range the music can be pitched to.
    /// </summary>
    private float ClockRate => _activeReplay != null ? Math.Clamp(_runRate * _replaySpeed, 0.5f, 2f) : _runRate;

    private float ReplayLength => Math.Max(1f, _songEndTime);

    private void ResetReplayWatch()
    {
        _replayGhosts.Clear();
        _replaySpeed = 1f;
        _replaySeeked = false;
        _replayHealthLog.Clear();
        _replayDragFraction = null;
    }

    /// <summary>After the strumlines are made (SetupLevel): the unseen tracks and the score bar's scale.</summary>
    private void SetupReplayPlayback()
    {
        ResetReplayWatch(); // also on Retry
        var replay = _activeReplay;
        if (replay == null || !replay.IsRoom || _level == null) return;

        _perfectScore = Math.Max(1, Math.Max(NoteRenderer.MaxScoreForChart(_level, 0), NoteRenderer.MaxScoreForChart(_level, 1)));
        _raceTotal = Math.Max(1, NoteRenderer.MaxScoreForChart(_level, Math.Max(0, replay.Local?.ChartIndex ?? 0)));
        var onScreen = new HashSet<ReplayTrack?> { TrackForStrumline(replay, 0) };
        if (_noteRenderers.Count > 1) onScreen.Add(TrackForStrumline(replay, 1));
        foreach (var track in replay.Tracks)
        {
            if (onScreen.Contains(track) || track.ChartIndex < 0 || track.ChartIndex >= _level.Data.Strumlines.Count) continue;
            var ghost = new NoteRenderer(_level, track.ChartIndex, 0f, GraphicsDevice);
            ghost.StartReplay(track.Frames, track.InputBuffer, track.GhostTapping, track.SafeFrames, track.SongStartTime, track.HitWindow, track.Rules);
            ghost.ScoreMultiplier = track.ScoreMultiplier > 0 ? track.ScoreMultiplier : 1.0;
            ghost.SetIsPlayer(true);
            ghost.DisableBotplay = true;
            ghost.MuteMissSound = true;
            _replayGhosts.Add((track, ghost));
        }

        // The rival's missing track is announced with strumline 1 (ConfigureReplayForStrumline).
        var missing = replay.Participants
            .Where(p => replay.TrackOf(p.PlayerId) == null && p.PlayerId != replay.RivalPlayerId)
            .Select(p => p.Username).ToList();
        if (missing.Count > 0)
            ShowReplayMessage(missing.Count == 1
                ? $"{missing[0]} has no recording (left or didn't finish): not in this replay."
                : $"{missing.Count} players have no recording (left or didn't finish): not in this replay.", 8f);
        UpdateRoomReplayScores(0f, snap: true);
    }

    /// <summary>Strumline or unseen track playing a participant of the watched room match (null = no recording).</summary>
    private NoteRenderer? ReplayRendererFor(string playerId)
    {
        var replay = _activeReplay!;
        if (playerId == replay.Local?.PlayerId) return _noteRenderers.Count > 0 ? _noteRenderers[0] : null;
        if (playerId == replay.RivalPlayerId && replay.TrackOf(playerId) != null && _noteRenderers.Count > 1) return _noteRenderers[1];
        foreach (var (track, renderer) in _replayGhosts)
            if (track.PlayerId == playerId) return renderer;
        return null;
    }

    /// <summary>Per frame while watching, after the strumlines: the unseen tracks, the score list and bar.</summary>
    private void UpdateReplayPlayback(float dt)
    {
        if (!IsWatchingReplay) return;
        float noteTime = NoteTime;
        foreach (var (_, ghost) in _replayGhosts)
            ghost.SimulateReplayTo(noteTime);
        if (IsRoomReplay)
            UpdateRoomReplayScores(dt, snap: false);
        else if (_started && !_paused && _healthBar != null)
        {
            var last = _replayHealthLog.Count > 0 ? _replayHealthLog[^1] : default;
            if (_replayHealthLog.Count == 0 || _songTime > last.T + 0.05f ||
                last.Health != _healthBar.Health || last.Opp != _opponentTargetHealth)
                _replayHealthLog.Add((_songTime, _healthBar.Health, _opponentTargetHealth));
        }
    }

    /// <summary>Room replay: everybody's score (the HUD list) and the score-difference bar, as in the match.</summary>
    private void UpdateRoomReplayScores(float dt, bool snap)
    {
        var replay = _activeReplay;
        if (replay == null || !replay.IsRoom || replay.Local == null) return;
        string me = replay.Local.PlayerId;
        var scores = new Dictionary<string, long>();
        _scoreList.Clear();
        _raceRunners.Clear();
        foreach (var p in replay.Participants)
        {
            var renderer = ReplayRendererFor(p.PlayerId);
            if (renderer == null) continue;
            scores[p.PlayerId] = renderer.Score;
            _scoreList.Add(new UI.MatchScoreEntry(p.Username, p.ColorHue, renderer.Score, renderer.Misses, p.PlayerId == me, p.Team, false));
            _raceRunners.Add((p.PlayerId, p.Username, p.ColorHue, p.Avatar, renderer.Score, p.PlayerId == me, false));
        }
        if (replay.Mode == Multiplayer.Rooms.Protocol.ModeMirror) UpdateRace(_raceRunners, dt, snap);
        else if (_healthBar != null) _healthBar.Race = null;
        _scoreList.Sort((x, y) => y.Score.CompareTo(x.Score));
        var players = replay.Participants.Select(p => (p.PlayerId, p.Team)).ToList();
        ApplyScoreBar(ScoreDifference(replay.Mode, players, me, scores), dt, snap);
    }

    // ── Jumping ──────────────────────────────────────────────────────────────

    /// <summary>Jumps the watched replay to <paramref name="target"/> (song seconds).</summary>
    private void ReplaySeek(float target)
    {
        if (!IsWatchingReplay || !_started || _level == null || _songTransition != null) return;
        target = Math.Clamp(target, 0f, Math.Max(0f, _songEndTime - 0.1f));
        if (Math.Abs(target - _songTime) < 0.01f) return;
        bool back = target < _songTime;
        float noteTarget = target - GlobalOffsetMs / 1000f * ClockRate;
        bool healthRule = !ScoreHealthBar; // solo and older online replays: hits and misses move the bar

        var replayed = _noteRenderers.Where(r => r.ReplayInput != null).Concat(_replayGhosts.Select(g => g.Renderer)).ToList();
        foreach (var r in replayed)
        {
            // Characters, popups, sounds and level events of the notes jumped over are skipped.
            var hit = r.OnNoteHit; var miss = r.OnNoteMiss; var judge = r.OnJudgement; var combo = r.OnComboChanged;
            var press = r.OnNotePressEvent; var missEvent = r.OnNoteMissEvent; var key = r.OnKeyPress; var hold = r.OnHoldHeld;
            r.OnNoteHit = null; r.OnNoteMiss = null; r.OnJudgement = null; r.OnComboChanged = null;
            r.OnNotePressEvent = null; r.OnNoteMissEvent = null; r.OnKeyPress = null; if (back) r.OnHoldHeld = null;
            if (back)
                r.RewindReplay();
            else if (healthRule && r == _noteRenderers[0] && _healthBar is { } bar)
            {
                // Forward: the notes jumped over move the health as they would have.
                r.OnNoteHit = (_, _) => bar.Add(UI.HealthBar.HitGain);
                r.OnNoteMiss = () => bar.Add(-UI.HealthBar.MissLoss);
            }
            r.SimulateReplayTo(noteTarget);
            r.OnNoteHit = hit; r.OnNoteMiss = miss; r.OnJudgement = judge; r.OnComboChanged = combo;
            r.OnNotePressEvent = press; r.OnNoteMissEvent = missEvent; r.OnKeyPress = key; r.OnHoldHeld = hold;
        }

        if (back && healthRule && _healthBar != null)
        {
            int keep = _replayHealthLog.FindLastIndex(e => e.T <= target);
            var (_, health, opp) = keep >= 0 ? _replayHealthLog[keep] : (0f, 0.5f, 0.5f);
            _replayHealthLog.RemoveRange(keep + 1, _replayHealthLog.Count - keep - 1);
            _healthBar.Health = health;
            _opponentHealth = _opponentTargetHealth = opp;
        }
        if (back && IsDuelReplay && _noteRenderers.Count > 1)
        {
            // The opponent's numbers follow from strumline 1 again (UpdateDuelReplayStats).
            var opp = _noteRenderers[1];
            _duelSeenHits = opp.Sicks + opp.Goods + opp.Bads + opp.Shits;
            _duelSeenMisses = opp.Misses;
            _opponentMaxCombo = opp.MaxCombo;
        }

        // Skip Breaks jumps of the recording: the next one still to come.
        var skips = _activeReplay?.Local?.Skips;
        int nextSkip = skips?.FindIndex(s => s.To > target) ?? -1;
        _replaySkipCursor = skips == null ? 0 : nextSkip < 0 ? skips.Count : nextSkip;

        SeekSong(target, replaySeek: true);
        _judgementOverlay?.Clear();
        if (IsRoomReplay) UpdateRoomReplayScores(0f, snap: true);
        _replaySeeked = true;
    }

    private void SetReplaySpeed(float speed)
    {
        float oldRate = ClockRate;
        _replaySpeed = speed;
        float newRate = ClockRate;
        if (Math.Abs(newRate - oldRate) < 0.0001f) return;
        // Same song time, new speed: move the clock's anchor (also while paused).
        double anchor = _paused ? _pauseStarted : _songStopwatch.Elapsed.TotalSeconds;
        if (_started) _pausedTime = anchor - _songTime / newRate;
        ApplyRunRateToMusic();
        ResetMusicSync();
    }

    /// <summary>Watch speeds the music can be pitched to at this replay's recorded rate.</summary>
    private List<float> AllowedReplaySpeeds() =>
        ReplaySpeeds.Where(s => _runRate * s >= 0.499f && _runRate * s <= 2.001f).DefaultIfEmpty(1f).ToList();

    // ── Controls strip ───────────────────────────────────────────────────────

    /// <summary>How much of the strip is out (0-1): it slides in while a replay is on screen.</summary>
    private float _replayStrip;

    /// <summary>The strip is wanted: a replay is being watched (not its loading screen or results).</summary>
    private bool ReplayStripWanted =>
        IsWatchingReplay && !_replayStripHidden && ReplayScreenOnTop;

    /// <summary>The watched replay is what's on screen (not its loading screen, results or a menu).</summary>
    private bool ReplayScreenOnTop =>
        _loadingScreen == null && _soloResults == null && !_inMultiplayer && !_inFreeplay && _errorMsg == null;

    private static bool IsPortraitReplayStrip(int windowW, int windowH) => windowW < windowH;

    /// <summary>Height of the controls strip under the game picture, in window pixels (0 = none).</summary>
    private int ReplayStripPixels(int windowW, int windowH)
    {
        if (_replayStrip <= 0.001f) return 0;
        return (int)MathF.Round(ReplayStripFullPixels(windowW, windowH) * _replayStrip);
    }

    /// <summary>Height of the strip when fully out: its contents are laid out at this size even while sliding.</summary>
    private static int ReplayStripFullPixels(int windowW, int windowH)
    {
        if (IsPortraitReplayStrip(windowW, windowH))
        {
            float u = Math.Clamp(windowW / 680f, 0.75f, 2.2f);
            return (int)MathF.Round(Math.Clamp(96f * u, 72f, Math.Min(windowH * 0.14f, 200f)));
        }
        return (int)MathF.Round(Math.Clamp(windowH * (UI.PointerInput.IsTouch ? 0.085f : 0.065f), 34f, 110f));
    }

    /// <summary>Per drawn frame: slides the strip in / out.</summary>
    private void UpdateReplayStripSlide(float dt)
    {
        float target = ReplayStripWanted ? 1f : 0f;
        float step = dt * 6f; // settles exactly on the target (no flicker around it)
        _replayStrip = Math.Abs(target - _replayStrip) <= step ? target : _replayStrip + MathF.Sign(target - _replayStrip) * step;
    }

    /// <summary>Pointer input for the strip (Game1.Update, before the gameplay update). Window pixels.</summary>
    private void UpdateReplayControls(float dt, MouseState ms)
    {
        if (!IsWatchingReplay || _loadingScreen != null || _inPauseMenu || _songTransition != null) return;
        bool hiddenMode = _replayStripHidden;
        if (!hiddenMode && _replayStrip < 0.99f) return;

        Point pointer;
        bool down;
        if (OperatingSystem.IsAndroid())
        {
            down = false;
            pointer = _replayPointer;
            var touches = UI.PointerInput.HasRawTouches
                ? UI.PointerInput.RawTouches
                : Microsoft.Xna.Framework.Input.Touch.TouchPanel.GetState();
            foreach (var t in touches)
            {
                if (t.State is Microsoft.Xna.Framework.Input.Touch.TouchLocationState.Released
                    or Microsoft.Xna.Framework.Input.Touch.TouchLocationState.Invalid) continue;
                var pt = new Point((int)t.Position.X, (int)t.Position.Y);
#if ANDROID
                if (_touchControls?.IsPointOnPauseButton(pt) == true) continue;
#endif
                down = true;
                pointer = pt;
                break;
            }
        }
        else
        {
            pointer = new Point(ms.X, ms.Y);
            down = ms.LeftButton == ButtonState.Pressed;
        }
        bool pressed = down && !_replayPointerWasDown;
        bool released = !down && _replayPointerWasDown;
        if (pointer != _replayPointer || down) _replayShowButtonFade = 0f;
        else _replayShowButtonFade += dt;
        _replayPointer = pointer;
        _replayPointerWasDown = down;

        if (hiddenMode)
        {
            // Fullscreen: only the small button that brings the controls back.
            if (released && _rcShow.Contains(pointer))
            {
                _replayStripHidden = false;
                UI.UiSfx.Play(UI.UiSound.Confirm);
            }
            return;
        }

        var bar = _rcBar;
        bar.Inflate(0, Math.Max(8, _rcBarTouchPad));
        if (pressed && bar.Contains(pointer) && _started)
            _replayDragFraction = BarFraction(pointer.X);
        if (_replayDragFraction != null)
        {
            if (down)
                _replayDragFraction = BarFraction(pointer.X);
            else
            {
                ReplaySeek(_replayDragFraction.Value * ReplayLength);
                _replayDragFraction = null;
            }
            return;
        }
        if (!released) return;

        if (_rcFull.Contains(pointer))
        {
            _replayStripHidden = true;
            _replayShowButtonFade = 0f;
            UI.UiSfx.Play(UI.UiSound.Confirm);
        }
        else if (_rcBack.Contains(pointer)) { SeekSong(_songTime - 5f); UI.UiSfx.Play(UI.UiSound.SliderDown); }
        else if (_rcFwd.Contains(pointer)) { SeekSong(_songTime + 5f); UI.UiSfx.Play(UI.UiSound.SliderUp); }
        else if (_rcPlay.Contains(pointer) && _started)
        {
            if (_paused) ResumeSong(); else PauseSong();
            UI.UiSfx.Play(UI.UiSound.Confirm);
        }
        else if (_rcSpeed.Contains(pointer))
        {
            var speeds = AllowedReplaySpeeds();
            int at = speeds.FindIndex(s => Math.Abs(s - _replaySpeed) < 0.001f);
            SetReplaySpeed(speeds[(at + 1) % speeds.Count]);
            UI.UiSfx.Play(UI.UiSound.Toggle);
        }
    }

    private float BarFraction(int x) =>
        _rcBar.Width <= 0 ? 0f : MathHelper.Clamp((x - _rcBar.X) / (float)_rcBar.Width, 0f, 1f);

    private static string Clock(float seconds)
    {
        int s = Math.Max(0, (int)seconds);
        return $"{s / 60}:{s % 60:00}";
    }

    /// <summary>What the strip says on its left: the players, or a replay message for a while.</summary>
    private string ReplayStripInfo()
    {
        var r = _activeReplay!;
        if (r.IsRoom)
            return $"{r.Local?.Username}  |  {Multiplayer.Rooms.RoomClient.ModeName(r.Mode)}, {Math.Max(r.Participants.Count, r.Tracks.Count)} players";
        if (r.IsOnline)
            return $"{r.Local?.Username}  vs  {_opponentName}";
        string info = r.Local?.Username ?? "";
        if (Math.Abs(r.Rate - 1f) > 0.001f) info += $"  |  {r.Rate:0.00}x";
        if (r.Enemy) info += "  |  Enemy side";
        return info;
    }

    private string FitText(string text, float scale, float maxW)
    {
        if (_font == null || _font.MeasureUi(text).X * scale <= maxW) return text;
        while (text.Length > 1 && _font.MeasureUi(text + "...").X * scale > maxW) text = text[..^1];
        return text.TrimEnd() + "...";
    }

    /// <summary>
    /// The strip under the game picture (after it is drawn to the window, window pixels): REPLAY and
    /// the players (or a replay message), -5s / PLAY-PAUSE / +5s / speed, the progress bar and time.
    /// </summary>
    private void DrawReplayStrip()
    {
        if (_font == null || _pixel == null || _activeReplay == null) return;
        int bw = GraphicsDevice.PresentationParameters.BackBufferWidth;
        int bh = GraphicsDevice.PresentationParameters.BackBufferHeight;
        int visible = ReplayStripPixels(bw, bh);
        if (visible <= 0)
        {
            _rcPanel = Rectangle.Empty;
            DrawReplayShowButton(bw, bh);
            return;
        }
        _rcShow = Rectangle.Empty;

        GraphicsDevice.SetRenderTarget(null);
        _spriteBatch.Begin(blendState: BlendState.AlphaBlend, samplerState: SamplerState.LinearClamp);
        int h = ReplayStripFullPixels(bw, bh);   // laid out at full size, slid down while partly out
        _rcPanel = new Rectangle(0, bh - visible, bw, h);
        var accent = new Color(255, 68, 136);
        _spriteBatch.Draw(_pixel, _rcPanel, new Color(12, 12, 20));
        int accentH = Math.Max(1, h / (IsPortraitReplayStrip(bw, bh) ? 48 : 24));
        _spriteBatch.Draw(_pixel, new Rectangle(0, _rcPanel.Y, bw, accentH), accent);

        bool live = !_inPauseMenu && _replayStrip >= 0.99f;
        float a = live ? 1f : 0.5f;

        if (IsPortraitReplayStrip(bw, bh))
        {
            // Portrait (vertical levels on Android): 2 rows so the progress bar and controls fit cleanly.
            int topY = _rcPanel.Y + accentH;
            int rowH = Math.Max(20, (h - accentH) / 2);
            float u = h / 96f;
            float textScale = 0.44f * u;
            int pad = (int)(10 * u), gap = (int)(6 * u);
            int row1Cy = topY + rowH / 2;
            int row2Y = topY + rowH;
            int row2Cy = row2Y + rowH / 2;
            int btnH = Math.Max(18, rowH - (int)(10 * u));
            int by = row2Y + (rowH - btnH) / 2;

            void RowText(string text, float tx, int cy, Color color) =>
                _spriteBatch.DrawUiString(_font, text, new Vector2(tx, cy - _font.MeasureUi(text).Y * textScale / 2f),
                    color, 0f, Vector2.Zero, textScale, SpriteEffects.None, 0f);

            // Row 1: REPLAY label, wide progress bar, clock
            int x1 = pad;
            RowText("REPLAY", x1, row1Cy, accent * a);
            x1 += (int)(_font.MeasureUi("REPLAY").X * textScale) + (int)(10 * u);

            float shownP = _replayDragFraction is float fp ? fp * ReplayLength : Math.Max(0f, _songTime);
            string timeP = $"{Clock(shownP)} / {Clock(ReplayLength)}";
            float twP = _font.MeasureUi(timeP).X * textScale;
            int barRightP = bw - pad - (int)twP - (int)(10 * u);
            int thickP = Math.Max(3, (int)(5 * u));
            _rcBar = new Rectangle(x1, row1Cy - thickP / 2, Math.Max(24, barRightP - x1), thickP);
            _rcBarTouchPad = Math.Max(6, rowH / 2 - 4);
            _spriteBatch.Draw(_pixel, _rcBar, new Color(60, 60, 84) * a);
            float fracP = MathHelper.Clamp(shownP / ReplayLength, 0f, 1f);
            _spriteBatch.Draw(_pixel, new Rectangle(_rcBar.X, _rcBar.Y, (int)(_rcBar.Width * fracP), _rcBar.Height), accent * a);
            int knobP = (int)(13 * u);
            _spriteBatch.Draw(_pixel, new Rectangle(_rcBar.X + (int)(_rcBar.Width * fracP) - knobP / 2, _rcBar.Center.Y - knobP / 2, knobP, knobP), Color.White * a);
            RowText(timeP, bw - pad - twP, row1Cy, Color.White * a);

            // Row 2: playback buttons on the left, fullscreen on the right, info / message in between
            int x2 = pad;
            Rectangle PortraitButton(int w, string label, bool on)
            {
                var r = new Rectangle(x2, by, w, btnH);
                x2 += w + gap;
                bool hover = live && r.Contains(_replayPointer) && !UI.PointerInput.IsTouch;
                _spriteBatch.Draw(_pixel, r, (on ? accent * 0.55f : hover ? new Color(70, 70, 100) : new Color(34, 34, 52)) * a);
                Vector2 size = _font.MeasureUi(label) * textScale;
                _spriteBatch.DrawUiString(_font, label, new Vector2(r.X + (r.Width - size.X) / 2f, r.Y + (r.Height - size.Y) / 2f),
                    Color.White * a, 0f, Vector2.Zero, textScale, SpriteEffects.None, 0f);
                return r;
            }
            _rcBack = PortraitButton((int)(54 * u), "-5s", false);
            _rcPlay = PortraitButton((int)(78 * u), _paused ? "PLAY" : "PAUSE", _paused);
            _rcFwd = PortraitButton((int)(54 * u), "+5s", false);
            _rcSpeed = PortraitButton((int)(64 * u), $"{_replaySpeed:0.##}x", Math.Abs(_replaySpeed - 1f) > 0.001f);

            int fullWP = btnH + (int)(8 * u);
            _rcFull = new Rectangle(bw - pad - fullWP, by, fullWP, btnH);
            bool fullHoverP = live && _rcFull.Contains(_replayPointer) && !UI.PointerInput.IsTouch;
            _spriteBatch.Draw(_pixel, _rcFull, (fullHoverP ? new Color(70, 70, 100) : new Color(34, 34, 52)) * a);
            DrawCornersIcon(_rcFull, (int)(btnH * 0.5f), Math.Max(2, (int)(2 * u)), Color.White * a, inward: false);

            int infoLeft = x2 + (int)(6 * u);
            int infoMaxW = _rcFull.X - infoLeft - (int)(8 * u);
            if (infoMaxW > 40)
            {
                string infoP = _replayMessage ?? ReplayStripInfo();
                RowText(FitText(infoP, textScale, infoMaxW), infoLeft, row2Cy,
                    (_replayMessage != null ? new Color(255, 210, 80) : new Color(200, 200, 220)) * a);
            }
            _spriteBatch.End();
            return;
        }

        float uL = h / 46f;                      // strip units (46 = full strip at 720p)
        float textScaleL = 0.48f * uL;
        int padL = (int)(10 * uL), gapL = (int)(6 * uL);
        int btnHL = h - (int)(14 * uL), byL = _rcPanel.Y + (h - btnHL) / 2 + (int)(uL);
        _rcBarTouchPad = Math.Max(8, h / 3);

        void Text(string text, float x, Color color) =>
            _spriteBatch.DrawUiString(_font, text, new Vector2(x, _rcPanel.Center.Y + uL - _font.MeasureUi(text).Y * textScaleL / 2f),
                color, 0f, Vector2.Zero, textScaleL, SpriteEffects.None, 0f);

        // Left: REPLAY + players / message
        int x = padL;
        Text("REPLAY", x, accent * a);
        x += (int)(_font.MeasureUi("REPLAY").X * textScaleL) + (int)(12 * uL);
        int infoW = (int)(bw * (_replayMessage != null ? 0.42f : 0.28f));
        string info = _replayMessage ?? ReplayStripInfo();
        Text(FitText(info, textScaleL, infoW), x, (_replayMessage != null ? new Color(255, 210, 80) : new Color(200, 200, 220)) * a);
        x += infoW + (int)(10 * uL);

        Rectangle Button(int w, string label, bool on)
        {
            var r = new Rectangle(x, byL, w, btnHL);
            x += w + gapL;
            bool hover = live && r.Contains(_replayPointer) && !UI.PointerInput.IsTouch;
            _spriteBatch.Draw(_pixel, r, (on ? accent * 0.55f : hover ? new Color(70, 70, 100) : new Color(34, 34, 52)) * a);
            Vector2 size = _font.MeasureUi(label) * textScaleL;
            _spriteBatch.DrawUiString(_font, label, new Vector2(r.X + (r.Width - size.X) / 2f, r.Y + (r.Height - size.Y) / 2f),
                Color.White * a, 0f, Vector2.Zero, textScaleL, SpriteEffects.None, 0f);
            return r;
        }
        _rcBack = Button((int)(54 * uL), "-5s", false);
        _rcPlay = Button((int)(76 * uL), _paused ? "PLAY" : "PAUSE", _paused);
        _rcFwd = Button((int)(54 * uL), "+5s", false);
        _rcSpeed = Button((int)(64 * uL), $"{_replaySpeed:0.##}x", Math.Abs(_replaySpeed - 1f) > 0.001f);

        // Right: fullscreen button, then the progress bar + time before it
        int fullW = btnHL + (int)(8 * uL);
        _rcFull = new Rectangle(bw - padL - fullW, byL, fullW, btnHL);
        bool fullHover = live && _rcFull.Contains(_replayPointer) && !UI.PointerInput.IsTouch;
        _spriteBatch.Draw(_pixel, _rcFull, (fullHover ? new Color(70, 70, 100) : new Color(34, 34, 52)) * a);
        DrawCornersIcon(_rcFull, (int)(btnHL * 0.5f), Math.Max(2, (int)(2 * uL)), Color.White * a, inward: false);
        int right = _rcFull.X - (int)(10 * uL);

        float shown = _replayDragFraction is float f ? f * ReplayLength : Math.Max(0f, _songTime);
        string time = $"{Clock(shown)} / {Clock(ReplayLength)}";
        float tw = _font.MeasureUi(time).X * textScaleL;
        int barX = x + (int)(8 * uL);
        int barRight = right - (int)tw - (int)(12 * uL);
        int thick = Math.Max(3, (int)(5 * uL));
        _rcBar = new Rectangle(barX, _rcPanel.Center.Y + (int)uL - thick / 2, Math.Max(10, barRight - barX), thick);
        _spriteBatch.Draw(_pixel, _rcBar, new Color(60, 60, 84) * a);
        float frac = MathHelper.Clamp(shown / ReplayLength, 0f, 1f);
        _spriteBatch.Draw(_pixel, new Rectangle(_rcBar.X, _rcBar.Y, (int)(_rcBar.Width * frac), _rcBar.Height), accent * a);
        int knob = (int)(13 * uL);
        _spriteBatch.Draw(_pixel, new Rectangle(_rcBar.X + (int)(_rcBar.Width * frac) - knob / 2, _rcBar.Center.Y - knob / 2, knob, knob), Color.White * a);
        Text(time, right - tw, Color.White * a);
        _spriteBatch.End();
    }

    /// <summary>Four corner brackets centred in <paramref name="r"/>: pointing out (fullscreen) or in (leave it).</summary>
    private void DrawCornersIcon(Rectangle r, int size, int thick, Color color, bool inward)
    {
        int x0 = r.Center.X - size / 2, y0 = r.Center.Y - size / 2, x1 = x0 + size, y1 = y0 + size;
        int arm = Math.Max(thick * 2, size / 3);
        void R(int x, int y, int w, int h) => _spriteBatch.Draw(_pixel!, new Rectangle(x, y, w, h), color);
        if (!inward)
        {
            R(x0, y0, arm, thick); R(x0, y0, thick, arm);
            R(x1 - arm, y0, arm, thick); R(x1 - thick, y0, thick, arm);
            R(x0, y1 - thick, arm, thick); R(x0, y1 - arm, thick, arm);
            R(x1 - arm, y1 - thick, arm, thick); R(x1 - thick, y1 - arm, thick, arm);
        }
        else
        {
            R(x0 + arm - thick, y0, thick, arm); R(x0, y0 + arm - thick, arm, thick);
            R(x1 - arm, y0, thick, arm); R(x1 - arm, y0 + arm - thick, arm, thick);
            R(x0 + arm - thick, y1 - arm, thick, arm); R(x0, y1 - arm, arm, thick);
            R(x1 - arm, y1 - arm, thick, arm); R(x1 - arm, y1 - arm, arm, thick);
        }
    }

    /// <summary>
    /// Fullscreen replay: a small button in the bottom-right corner brings the controls back. It
    /// fades while the mouse is still (stays faint on touch screens).
    /// </summary>
    private void DrawReplayShowButton(int bw, int bh)
    {
        if (!_replayStripHidden || !IsWatchingReplay || !ReplayScreenOnTop || _inPauseMenu)
        {
            _rcShow = Rectangle.Empty;
            return;
        }
        float u = Math.Clamp(bh / 720f, 0.6f, 2.5f) * (UI.PointerInput.IsTouch ? 1.3f : 1f);
        int size = (int)(34 * u), margin = (int)(10 * u), t = Math.Max(2, (int)(2 * u));
        _rcShow = new Rectangle(bw - margin - size, bh - margin - size, size, size);
        float a = UI.PointerInput.IsTouch ? 0.45f
            : _replayShowButtonFade < 2f ? 0.9f : Math.Max(0.15f, 0.9f - (_replayShowButtonFade - 2f) * 1.5f);
        if (_rcShow.Contains(_replayPointer)) a = 1f;
        GraphicsDevice.SetRenderTarget(null);
        _spriteBatch.Begin(blendState: BlendState.AlphaBlend);
        _spriteBatch.Draw(_pixel!, _rcShow, new Color(12, 12, 20) * (0.75f * a));
        _spriteBatch.Draw(_pixel!, new Rectangle(_rcShow.X, _rcShow.Bottom - t, size, t), new Color(255, 68, 136) * a);
        DrawCornersIcon(_rcShow, size / 2, t, Color.White * a, inward: true);
        _spriteBatch.End();
    }
}
