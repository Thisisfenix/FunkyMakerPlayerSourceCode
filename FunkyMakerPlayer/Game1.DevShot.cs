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

    /// <summary>Every update: opens the requested screen once.</summary>
    private void UpdateDevHarness(float dt)
    {
        if (DevOpen == null && DevShotPath == null) return;
        _devTime += dt;
        if (_devForcedWindow is { } fw && !_isFullscreen &&
            (_graphics.PreferredBackBufferWidth != fw.X || _graphics.PreferredBackBufferHeight != fw.Y))
        {
            _graphics.PreferredBackBufferWidth = fw.X;
            _graphics.PreferredBackBufferHeight = fw.Y;
            _graphics.ApplyChanges();
        }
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
