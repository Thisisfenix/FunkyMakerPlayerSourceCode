#if !ANDROID
using System;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FunkyMakerPlayer;

/// <summary>
/// Developer harness (fork, desktop only; does nothing unless its environment variables are set).
/// Used to check layouts — mainly the phone-sized UI — without a phone:
/// <list type="bullet">
/// <item><c>FMP_WINDOW=1200x540</c>: window size at startup (e.g. a 2400×1080 phone at half size).</item>
/// <item><c>FMP_TOUCH_SIM=1.5</c>: pretend to be a touch device with that <see cref="UI.UiScale.Touch"/>
/// factor (menus get bigger exactly as on a phone; <see cref="UI.PointerInput.IsTouch"/> is true).</item>
/// <item><c>FMP_OPEN=settings[:tab] | arrows[:xml|fmm] | freeplay | editors | credits | replays | online[:create/browser/settings/top/recent/stats/detail] | modsfolder | folderaccess | importing | imported | notice | level | pause | exit | stickers</c>:
/// screen to open after start (<c>level</c> / <c>pause</c> load <c>FMP_LEVEL</c>; <c>pause</c> pauses 6 s in).</item>
/// <item><c>FMP_OPEN=arrowcam[:area[:seconds]]</c>: the Arrow Camera Editor on <c>FMP_LEVEL</c>, optionally with
/// that area (1-based) selected and the playhead at that time.</item>
/// <item><c>FMP_OPEN=vslice</c>: export <c>FMP_LEVEL</c> to a V-Slice mod.</item>
/// <item><c>FMP_MODERN_INPUT=1</c>: Android's Modern Input layout (FNF Mobile style arrows); <c>=cols</c>
/// also draws the four touch columns as if all were pressed.</item>
/// <item><c>FMP_SHOT=path.png</c> (+ <c>FMP_SHOT_DELAY</c> seconds, default 4): save the window to a
/// PNG and quit.</item>
/// <item><c>FMP_SHOT_AT=2,4.1,6</c> (with <c>FMP_SHOT</c>): instead of the delay, one shot each time the song
/// reaches those seconds (in that order), saved as <c>path_2.png</c>, <c>path_4.1.png</c>…; quits after the last.
/// The game does not auto-pause without window focus then.</item>
/// <item><c>FMP_SEEK=1&gt;230,231&gt;221</c>: a timeskip to the second after <c>&gt;</c> when the song reaches the
/// one before it, in that order (tests seeking forward and back; use with <c>FMP_OPEN=play</c>).</item>
/// <item><c>FMP_POSELOG=path.csv</c> (with <c>FMP_OPEN=play</c>): every drawn frame, the song time, the centre and
/// scale of the view and, per object, animation and cell. To compare with a frame by frame recording of FMM.
/// <c>FMP_AUTOPLAY=0/1</c>: autoplay for this run, whatever the settings say (nothing is saved).</item>
/// <item><c>FMP_KEYS=0:6.05-6.2,1:7-7.4</c> (lane:from-to, song seconds): presses the player's keys at those times;
/// the pose log then ends with the health and score/misses/accuracy. <c>FMP_STORAGE=folder</c>: scores, replays and online settings go there.
/// A replay's level is also looked for in <c>FMP_LEVEL</c>.</item>
/// </list>
/// </summary>
public partial class Game1
{
    private static readonly string? DevShotPath = Environment.GetEnvironmentVariable("FMP_SHOT");
    private static readonly string? DevOpen = Environment.GetEnvironmentVariable("FMP_OPEN");
    private readonly float[] _devLaneCenters = new float[4];
    private static readonly string? DevModernInput = Environment.GetEnvironmentVariable("FMP_MODERN_INPUT");
    private float _devTime;
    private bool _devOpened, _devShotDone;

    /// <summary>Startup part (constructor): window size and touch simulation.</summary>
    private void ApplyDevHarnessStartup()
    {
        if (Environment.GetEnvironmentVariable("FMP_KEYS") is { Length: > 0 } keys)
            NoteRenderer.DevKeys = keys.Split(',').Select(k =>
            {
                var p = k.Split(':', '-');
                float F(int i) => float.Parse(p[i], System.Globalization.CultureInfo.InvariantCulture);
                return ((int)F(0), F(1), F(2));
            }).ToList();

        if (DevModernInput != null)
        {
            ModernTouchInput = true;
            NoteRenderer.ModernLayout = true;
        }

        if (Environment.GetEnvironmentVariable("FMP_TOUCH_SIM") is { } sim &&
            float.TryParse(sim, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float boost))
            UI.UiScale.SimulateTouch(boost);

        if (Environment.GetEnvironmentVariable("FMP_WINDOW") is { } win)
        {
            var parts = win.ToLowerInvariant().Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h) && w > 0 && h > 0)
            {
                _graphics.PreferredBackBufferWidth = w;
                _graphics.PreferredBackBufferHeight = h;
                _devForcedWindow = new Point(w, h);
            }
        }
    }

    private Point? _devForcedWindow;
    private float _devPauseAt = -1f;
    private bool _devExitOnPause;
    /// <summary>FMP_OPEN=play: start the song by itself on the loading screen (no pause).</summary>
    private bool _devAutoPlay;
    private string? _devOnlineSub;
    private bool _devSpeedSet;

    /// <summary>Every update: opens the requested screen once.</summary>
    private void UpdateDevHarness(float dt)
    {
        if (DevOpen == null && DevShotPath == null) return;
        _devTime += dt;
        if (Environment.GetEnvironmentVariable("FMP_AUTOPLAY") is { } auto) NoteRenderer.Botplay = auto != "0";
        if (_devForcedWindow is { } fw && !_isFullscreen &&
            (_graphics.PreferredBackBufferWidth != fw.X || _graphics.PreferredBackBufferHeight != fw.Y))
        {
            _graphics.PreferredBackBufferWidth = fw.X;
            _graphics.PreferredBackBufferHeight = fw.Y;
            _graphics.ApplyChanges();
        }
        if (!_devSpeedSet && IsWatchingReplay && _started &&
            float.TryParse(Environment.GetEnvironmentVariable("FMP_REPLAY_SPEED"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float devSpeed))
        {
            _devSpeedSet = true;
            SetReplaySpeed(devSpeed);
        }
        if (IsWatchingReplay && Environment.GetEnvironmentVariable("FMP_REPLAY_HIDDEN") == "1")
            _replayStripHidden = true; // dev: start with the replay strip hidden (fullscreen view)
        if (_devPauseAt > 0f && _devTime >= _devPauseAt && _level != null && _started)
        {
            _devPauseAt = -1f;
            _inPauseMenu = true;
            PauseSong();
            if (_devExitOnPause) ExitToMenuWithStickers(); // FMP_OPEN=exit: pause → Exit to Menu
        }
        if (_devOnlineSub != null && _inMultiplayer && _multiplayerMenu != null && _devTime >= 2.5f)
        {
            _multiplayerMenu.DevOpen(_devOnlineSub); // FMP_OPEN=online:<screen>
            _devOnlineSub = null;
        }
        if (_devChartAt >= 0f && _devTime >= 4f && _activeEditor is Editors.Chart.ChartEditor devChart)
        {
            devChart.DevPlayFrom(_devChartAt);
            _devChartAt = -1f;
        }
        if (_devOpened || DevOpen == null || _devTime < 1.5f || _freeplay == null) return;
        _devOpened = true;
        var parts = DevOpen.Split(':');
        switch (parts[0].ToLowerInvariant())
        {
            case "level":
            case "play":
            case "pause":
            case "exit":
                if (Environment.GetEnvironmentVariable("FMP_LEVEL") is { } lvl && File.Exists(lvl))
                {
                    _inFreeplay = false;
                    StartLoadingLevel(lvl);
                    _devPauseAt = parts[0] is "pause" or "exit" ? _devTime + 6f : -1f;
                    _devExitOnPause = parts[0] == "exit";
                    _devAutoPlay = parts[0] == "play";
                }
                break;
            case "arrowcam":
                if (Environment.GetEnvironmentVariable("FMP_LEVEL") is { } acLevel && File.Exists(acLevel))
                {
                    _inFreeplay = false;
                    OpenArrowCamEditor(acLevel);
                    if (_activeEditor is Editors.ArrowCam.ArrowCamEditor ace)
                    {
                        int area = parts.Length > 1 && int.TryParse(parts[1], out int ai) ? ai - 1 : -1;
                        float at = parts.Length > 2 && float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out float sec) ? sec : -1f;
                        ace.DevSelect(area, at);
                    }
                }
                break;
            case "chart": // FMP_OPEN=chart[:<seconds>]: the Chart Editor on FMP_LEVEL, playing from there
                if (Environment.GetEnvironmentVariable("FMP_LEVEL") is { } ceLevel && File.Exists(ceLevel))
                {
                    _inFreeplay = false;
                    OpenChartEditor(ceLevel, ChartEditorReturnTarget.Freeplay);
                    _devChartAt = parts.Length > 1 && float.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float ceSec) ? ceSec : 0f;
                }
                break;
            case "vslice":
                if (Environment.GetEnvironmentVariable("FMP_LEVEL") is { } vsLevel && File.Exists(vsLevel)) OpenVSliceExporter(vsLevel);
                break;
            case "settings":
                if (_settingsManager != null)
                {
                    _settingsManager.IsActive = true;
                    if (parts.Length > 1 && int.TryParse(parts[1], out int tab)) _settingsManager.CurrentTab = tab;
                }
                break;
            case "replay": // FMP_OPEN=replay:<part of the file name>, FMP_REPLAY_SPEED=<x>: watch a saved replay
            {
                string part = parts.Length > 1 ? string.Join(":", parts.Skip(1)) : "";
                var found = Replay.ReplayStore.List().FirstOrDefault(r => Path.GetFileName(r.FilePath).Contains(part, StringComparison.OrdinalIgnoreCase));
                _devAutoPlay = true;
                Console.WriteLine(found == null ? $"[Dev] No replay matches \"{part}\"" : $"[Dev] Replay {Path.GetFileName(found.FilePath)}: {StartReplay(found, returnToOnline: false) ?? "started"}");
                break;
            }
            case "roomloading": // the room match loading screen with sample players (roomloading[:versus|teams|mirror])
                DevOpenRoomLoading(parts.Length > 1 ? parts[1].ToLowerInvariant() : "versus");
                break;
            case "online" when parts.Length > 1:
                _freeplay.DevOpen("online");
                _devOnlineSub = parts[1].ToLowerInvariant();
                break;
            case "folderaccess":
                _modsHelpScreen?.Show();
                break;
            case "importing":
            case "imported":
                ModsImport.DevFake(finished: parts[0] == "imported");
                _modsHelpScreen?.Show();
                break;
            case "notice":
                BlockEditorOnMobile("Chart Editor");
                break;
            case "arrows":
                if (_arrowsMenu != null)
                {
                    _arrowsMenu.Open(GraphicsDevice);
                    if (parts.Length > 1) _arrowsMenu.DevOpen(parts[1]);
                }
                break;
            case "splashes":
                if (_splashMenu != null)
                {
                    _splashMenu.Open(GraphicsDevice);
                    if (parts.Length > 1) _splashMenu.DevOpen(parts[1]);
                }
                break;
            case "countdowns":
                if (_countdownMenu != null)
                {
                    _countdownMenu.Open(GraphicsDevice);
                    if (parts.Length > 1) _countdownMenu.DevOpen(parts[1]);
                }
                break;
            case "fonts":
                if (_fontMenu != null)
                {
                    _fontMenu.Open(GraphicsDevice);
                    if (parts.Length > 1) _fontMenu.DevOpen(parts[1]);
                }
                break;
            case "stickers": // the end-of-song sticker transition (back to Freeplay)
                GoToFreeplayAfterResults();
                break;
            default:
                _freeplay.DevOpen(parts[0].ToLowerInvariant());
                break;
        }
    }

    /// <summary>
    /// <c>FMP_MODERN_INPUT=cols</c>: the Modern Input touch columns over the player's arrows, lit as if
    /// all four were pressed (same maths as Android's TouchControls: 1.45 lanes wide, full height).
    /// </summary>
    private void DrawDevModernColumns()
    {
        if (DevModernInput != "cols" || _level == null || _noteRenderers.Count == 0 || _pixel == null) return;
        int bw = GraphicsDevice.PresentationParameters.BackBufferWidth;
        int bh = GraphicsDevice.PresentationParameters.BackBufferHeight;
        float laneW = _noteRenderers[0].LaneCenters(_devLaneCenters);
        var (dst, _) = ComputeLetterbox(bw, bh);
        float k = dst.Width / (float)Math.Max(1, _rtWidth);
        float half = laneW * k * 1.45f / 2f;
        GraphicsDevice.SetRenderTarget(null);
        _spriteBatch.Begin(blendState: BlendState.AlphaBlend);
        for (int i = 0; i < 4; i++)
        {
            float cx = dst.X + _devLaneCenters[i] * k;
            var r = new Rectangle((int)MathF.Round(cx - half), 0, (int)MathF.Round(half * 2f), bh);
            _spriteBatch.Draw(_pixel, r, NoteRenderer.LaneColors[i] * 0.25f);
        }
        _spriteBatch.End();
    }

    private LoadingScreen? _devRoomLoading;

    /// <summary>FMP_OPEN=roomloading[:mode]: the room match loading screen, still waiting, with sample players.</summary>
    private void DevOpenRoomLoading(string mode)
    {
        var c = Multiplayer.MultiplayerSettings.ColorFromHue;
        _devRoomLoading = new LoadingScreen("Rent Due", _pixel!, _font, FindAssetsRoot(), GraphicsDevice, isMultiplayer: true)
        {
            RoomMode = mode,
            MyPlayerRole = 1,
            Player1Ready = true,
            RoomPlayers = mode switch
            {
                "teams" => new()
                {
                    new("Abelito", c(180), "Team Player", true, true),
                    new("Fenix", c(20), "Team Player", true, false),
                    new("Plankton", c(120), "Team Enemy", false, false),
                    new("Ruby", c(300), "Team Enemy", true, false),
                },
                "mirror" => new()
                {
                    new("Abelito", c(180), "", true, true),
                    new("Fenix", c(20), "", true, false),
                    new("Plankton", c(120), "", false, false),
                    new("Ruby", c(300), "", false, false),
                    new("Kiwi", c(90), "", true, false),
                },
                _ => new()
                {
                    new("Abelito", c(180), "Player", true, true),
                    new("Fenix", c(20), "Enemy", false, false),
                },
            },
        };
        _inFreeplay = false;
    }

    /// <summary>Draws the dev room loading screen over everything (letterboxed like the game).</summary>
    private void DrawDevRoomLoading()
    {
        if (_devRoomLoading == null || _pixel == null) return;
        _devRoomLoading.Update(1f / 60f, loadComplete: true, enterPressed: false, _rtWidth, _rtHeight);
        int bw = GraphicsDevice.PresentationParameters.BackBufferWidth;
        int bh = GraphicsDevice.PresentationParameters.BackBufferHeight;
        var (dst, k) = ComputeLetterbox(bw, bh);
        GraphicsDevice.SetRenderTarget(null);
        _spriteBatch.Begin(blendState: BlendState.AlphaBlend);
        _spriteBatch.Draw(_pixel, new Rectangle(0, 0, bw, bh), Color.Black);
        _spriteBatch.End();
        _spriteBatch.Begin(samplerState: SamplerState.LinearClamp,
            transformMatrix: Matrix.CreateScale(k) * Matrix.CreateTranslation(dst.X, dst.Y, 0f));
        _devRoomLoading.Draw(_spriteBatch, _rtWidth, _rtHeight);
        _spriteBatch.End();
    }

    /// <summary>FMP_SHOT_AT: the song keeps running without window focus (no auto-pause), so shots can be timed.</summary>
    private static readonly bool DevKeepRunning = Environment.GetEnvironmentVariable("FMP_SHOT_AT") != null;
    private float[]? _devShotAt;
    private int _devShotAtNext;

    private (float at, float to)[]? _devSeeks;
    private float _devShotPrevTime = float.NegativeInfinity; // song time of the last check (FMP_SHOT_AT)
    private int _devSeekNext;

    /// <summary>FMP_SEEK: the next timeskip once the song reaches its time.</summary>
    private void DevSeek()
    {
        if (Environment.GetEnvironmentVariable("FMP_SEEK") is not { } spec || !_started || _level == null) return;
        _devSeeks ??= spec.Split(',').Select(p => p.Split('>')).Where(p => p.Length == 2 &&
                float.TryParse(p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _) &&
                float.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
            .Select(p => (float.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture),
                          float.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        if (_devSeekNext >= _devSeeks.Length || _songTime < _devSeeks[_devSeekNext].at) return;
        var (at, to) = _devSeeks[_devSeekNext++];
        Console.WriteLine($"[DevSeek] {_songTime:F2} -> {to:F2}");
        SeekSong(to);
        _devShotPrevTime = _songTime; // a shot time the jump went past is only taken once playback reaches it
    }

    /// <summary>After each Draw: saves the screenshot and quits once the delay has passed.</summary>
    private void DevShotAfterDraw()
    {
        DevSeek();
        DevPoseLog();
        if (DevShotPath == null || _devShotDone) return;
        if (Environment.GetEnvironmentVariable("FMP_SHOT_AT") is { } at)
        {
            _devShotAt ??= at.Split(',').Select(v => float.TryParse(v, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : float.NaN)
                .Where(f => !float.IsNaN(f)).ToArray();
            // Taken when playback reaches the time, not when a timeskip lands past it
            float prev = _devShotPrevTime;
            _devShotPrevTime = _songTime;
            if (_devShotAtNext >= _devShotAt.Length || !_started || _level == null ||
                _songTime < _devShotAt[_devShotAtNext] || prev >= _devShotAt[_devShotAtNext]) return;
            string t = _devShotAt[_devShotAtNext++].ToString(System.Globalization.CultureInfo.InvariantCulture);
            string full = Path.GetFullPath(DevShotPath);
            DevSaveShot(Path.Combine(Path.GetDirectoryName(full)!, $"{Path.GetFileNameWithoutExtension(full)}_{t}.png"));
            Console.WriteLine($"[DevShot] song time {_songTime:F2}");
            if (_devShotAtNext >= _devShotAt.Length) { _devShotDone = true; Exit(); }
            return;
        }
        float delay = 4f;
        if (Environment.GetEnvironmentVariable("FMP_SHOT_DELAY") is { } d &&
            float.TryParse(d, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float dd))
            delay = dd;
        if (_devTime < delay) return;
        _devShotDone = true;
        DevSaveShot(DevShotPath);
        Exit();
    }

    private float _devChartAt = -1f;

    private static string? DevLevelForReplay(Replay.ReplayFile replay) =>
        Environment.GetEnvironmentVariable("FMP_LEVEL") is { } path && File.Exists(path) &&
        Multiplayer.LevelHasher.VerifyHash(path, replay.LevelHash) ? path : null;

    private StreamWriter? _devPoseLog;

    /// <summary>FMP_POSELOG: one line per drawn frame: time;view x;view y;view scale;anim.cell per object (- = hidden).</summary>
    private void DevPoseLog()
    {
        if (Environment.GetEnvironmentVariable("FMP_POSELOG") is not { } path || !_started || _level == null) return;
        _devPoseLog ??= new StreamWriter(path) { AutoFlush = true };
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var view = Matrix.Invert(_lastCamMatrix);
        var a = Vector2.Transform(Vector2.Zero, view);
        var b = Vector2.Transform(new Vector2(_rtWidth, _rtHeight), view);
        var line = new System.Text.StringBuilder();
        line.Append(_songTime.ToString("F4", inv)).Append(';').Append(((a.X + b.X) / 2f).ToString("F2", inv)).Append(';')
            .Append(((a.Y + b.Y) / 2f).ToString("F2", inv)).Append(';').Append(((b.X - a.X) / (_events?.Camera.ViewWidth ?? 1920f)).ToString("F5", inv));
        foreach (var anim in _objAnimators)
            line.Append(';').Append(anim == null || !anim.Visible ? "-" : $"{anim.CurrentAnimIndex}.{anim.CurrentCell}");
        if (NoteRenderer.DevKeys != null && _healthBar != null) line.Append(";h").Append(_healthBar.Health.ToString("F4", inv))
            .Append(";s").Append(_noteRenderers[0].Score).Append('/').Append(_noteRenderers[0].Misses).Append('/').Append(_noteRenderers[0].Accuracy.ToString("F2", inv));
        _devPoseLog.WriteLine(line);
    }

    private void DevSaveShot(string path)
    {
        try
        {
            int w = GraphicsDevice.PresentationParameters.BackBufferWidth;
            int h = GraphicsDevice.PresentationParameters.BackBufferHeight;
            var data = new Color[w * h];
            GraphicsDevice.GetBackBufferData(data);
            for (int i = 0; i < data.Length; i++) data[i].A = 255;
            using var tex = new Texture2D(GraphicsDevice, w, h);
            tex.SetData(data);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using var fs = File.Create(path);
            tex.SaveAsPng(fs, w, h);
            Console.WriteLine($"[DevShot] Saved {path} ({w}x{h})");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[DevShot] Failed: {ex.Message}");
        }
    }
}
#endif
