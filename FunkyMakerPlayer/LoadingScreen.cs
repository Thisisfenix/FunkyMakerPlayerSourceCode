using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Microsoft.Xna.Framework.Graphics;

namespace FunkyMakerPlayer;

/// <summary>
/// Loading screen shown while a level loads: a sticker transition in the style of FNF's.
///
/// Phases:
///   Loading  — stickers (Assets/LoadingScreen/Stickers/*.png) are slapped all over the screen in a
///              random order, each with a "slap" sound; the last one is AnkushCat as a big polaroid in
///              the middle. A card at the bottom shows the title, the current step and the progress.
///   Ready    — everything placed and the level loaded: "Press ENTER to play" pulses (online: waits for
///              the other players and the server countdown).
///   Clearing — the stickers peel off in a random order (with "peel" sounds), revealing the level's
///              scene, which Game1 already draws behind this screen.
///   Done     — fully cleared, Game1 starts the countdown.
///
/// Sounds: Assets/sounds/stickers/sticker1-8.ogg (used for both landing and peeling, random pitch). Textures and sounds are loaded once and shared between loading screens.
/// </summary>
public class LoadingScreen
{
    public enum Phase { Loading, Ready, Clearing, Done }
    public Phase CurrentPhase { get; private set; } = Phase.Loading;

    // ── Loading progress tracking ────────────────────────────────────────────
    public float LoadingProgress { get; set; } = 0f;  // 0.0 to 1.0
    public string CurrentStep { get; set; } = "Initializing...";

    /// <summary>
    /// Every sticker (and the AnkushCat polaroid) has landed: the screen is fully covered. The level
    /// load waits for this before it starts, like FNF (read from the loading thread).
    /// </summary>
    public bool IsCovered => _covered;
    private volatile bool _covered;

    /// <summary>Title on the card (Game1 sets the real level name once it is known).</summary>
    public string LevelName { get; set; } = "";

    private readonly Texture2D   _pixel;
    private readonly SpriteFont? _font;
    private readonly Texture2D?  _catTex;
    private static Texture2D?    _sharedCatTex;
    private readonly bool        _isMultiplayer;  // Don't show "Press ENTER" in multiplayer

    // Multiplayer ready states
    public bool Player1Ready { get; set; } = false;
    public bool Player2Ready { get; set; } = false;
    private (bool countdown, bool p1, bool p2)? _lastLoggedWaitState;
    public int MyPlayerRole { get; set; } = 0;  // 0=unknown, 1=Player1, 2=Player2

    /// <summary>One participant of an online room match, for the loading screen list.</summary>
    public readonly record struct RoomLoadEntry(string Name, Color Color, string Side, bool Loaded, bool IsMe);

    /// <summary>
    /// Room matches (fork): every participant and whether their level has loaded (set by Game1 each
    /// frame). Null = the old two-player indicators.
    /// </summary>
    public List<RoomLoadEntry>? RoomPlayers { get; set; }

    /// <summary>Room match mode (Protocol.Mode*): "Waiting for &lt;name&gt;" is only said in Versus.</summary>
    public string RoomMode { get; set; } = "";

    // ── Stickers ─────────────────────────────────────────────────────────────
    /// <summary>Shipped sticker names, for the APK fallback (Android may not have extracted new assets).</summary>
    private static readonly string[] KnownStickers =
    {
        "AnkushSticker1", "AnkushSticker2", "AnkushSticker3",
        "AbelitoSticker1", "AbelitoSticker2", "AbelitoSticker3",
        "AnnaSticker1", "AnnaSticker2", "AnnaSticker3",
    };
    private static Dictionary<string, Texture2D>? _sharedStickers;
    private readonly List<Texture2D> _stickerTex;

    /// <summary>
    /// The sticker textures by file name (no extension), loaded once and shared (the credits use them
    /// as avatars too). Empty if the assets are missing.
    /// </summary>
    public static IReadOnlyDictionary<string, Texture2D> GetStickers(GraphicsDevice gd, string? assetsRoot)
    {
        if (_sharedStickers == null || _sharedStickers.Values.Any(t => t.IsDisposed))
            _sharedStickers = LoadStickers(gd, assetsRoot);
        return _sharedStickers;
    }

    private struct Sticker
    {
        public int     Tex;        // index into _stickerTex (-1 = the AnkushCat polaroid)
        public Vector2 Pos;
        public float   Height;     // drawn height in screen px
        public float   Rotation;
        public float   AppearAt;   // seconds after the screen opened
        public float   PeelAt;     // seconds after clearing started
        public float   PeelDir;    // -1 / +1: which way it twists when peeled
        public bool    Slapped;    // its slap sound was handled
        public bool    Peeled;     // its peel sound was handled
    }

    private Sticker[] _stickers = Array.Empty<Sticker>();
    private int   _builtW, _builtH;
    private float _fillEnd;          // time the last sticker lands
    private float _clearEnd;         // clearing time when the last sticker is gone
    private float _timer;
    private float _clearTimer;
    private float _sfxCooldown;

    private const float FILL_WINDOW  = 0.9f;   // stickers land over this many seconds (FNF: ~0.9 s)
    private const float HERO_DELAY   = 0.12f;  // the AnkushCat polaroid lands after the rest
    private const float CLEAR_WINDOW = 0.55f;  // peel start times spread over this many seconds
    private const float POP_TIME     = 0.09f;  // slap "squash" duration
    private const float PEEL_TIME    = 0.16f;  // one sticker's peel animation
    private const float SLAP_GAP     = 0.035f; // minimum time between two sticker sounds

    // ── UI animation ─────────────────────────────────────────────────────────
    private float _uiAlpha = 0f;
    private float _pulse   = 0f;   // "Press ENTER" pulse

    // ── Constructor ──────────────────────────────────────────────────────────
    public LoadingScreen(string levelName, Texture2D pixel, SpriteFont? font,
                         string? assetsRoot, GraphicsDevice gd, bool isMultiplayer = false)
    {
        LevelName  = levelName;
        _pixel     = pixel;
        _font      = font;
        _isMultiplayer = isMultiplayer;
        _assetsRoot ??= assetsRoot;

        if (_sharedCatTex != null && !_sharedCatTex.IsDisposed)
        {
            _catTex = _sharedCatTex;
        }
        else if (assetsRoot != null)
        {
            try
            {
                string catPath = Path.Combine(assetsRoot, "LoadingScreen", "AnkushCat.png");
                if (File.Exists(catPath))
                {
                    using var fs = File.OpenRead(catPath);
                    _sharedCatTex = Texture2D.FromStream(gd, fs);
                    _catTex = _sharedCatTex;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LoadingScreen] Could not load AnkushCat.png: {ex.Message}");
                _catTex = null;
            }
        }

        _stickerTex = GetStickers(gd, assetsRoot).Values.ToList();
    }

    private static Dictionary<string, Texture2D> LoadStickers(GraphicsDevice gd, string? assetsRoot)
    {
        var list = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string? dir = assetsRoot != null ? Path.Combine(assetsRoot, "LoadingScreen", "Stickers") : null;
            if (dir != null && Directory.Exists(dir))
            {
                foreach (string f in Directory.GetFiles(dir, "*.png").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var tex = FnmmSceneRenderer.LoadTextureViaImageSharp(gd, File.ReadAllBytes(f));
                        if (tex != null) list[Path.GetFileNameWithoutExtension(f)] = tex;
                    }
                    catch (Exception ex) { Console.WriteLine($"[LoadingScreen] Sticker {Path.GetFileName(f)}: {ex.Message}"); }
                }
            }
            if (list.Count == 0)
            {
                // Android: assets extracted by an older version don't have the stickers; read the APK.
                foreach (string name in KnownStickers)
                {
                    var bytes = ReadPackaged($"LoadingScreen/Stickers/{name}.png");
                    if (bytes == null) continue;
                    try
                    {
                        var tex = FnmmSceneRenderer.LoadTextureViaImageSharp(gd, bytes);
                        if (tex != null) list[name] = tex;
                    }
                    catch (Exception ex) { Console.WriteLine($"[LoadingScreen] Sticker {name}: {ex.Message}"); }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LoadingScreen] Could not load stickers: {ex.Message}");
        }
        Console.WriteLine($"[LoadingScreen] {list.Count} stickers loaded");
        return list;
    }

    /// <summary>Reads a file from the app package (APK assets / content root), or null.</summary>
    private static byte[]? ReadPackaged(string relPath)
    {
        foreach (string p in new[] { relPath, "Assets/" + relPath })
        {
            try
            {
                using var s = TitleContainer.OpenStream(p);
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
            catch { }
        }
        return null;
    }

    // ── Sticker layout (rebuilt when the render-target size changes) ─────────
    private void EnsureStickers(int sw, int sh)
    {
        if (_builtW == sw && _builtH == sh) return;
        _builtW = sw;
        _builtH = sh;

        var rng  = new Random();
        float Rnd(float a, float b) => a + (float)rng.NextDouble() * (b - a);
        float baseH = sh * 0.27f;
        int texCount = _stickerTex.Count > 0 ? _stickerTex.Count : 1;

        // Walk the screen in loose rows (like FNF): enough overlap that no gap stays black.
        var list = new List<Sticker>();
        for (float y = -baseH * 0.2f; y < sh + baseH * 0.3f; y += baseH * Rnd(0.42f, 0.55f))
        {
            for (float x = -baseH * Rnd(0.1f, 0.5f); x < sw + baseH * 0.4f; x += baseH * Rnd(0.55f, 0.75f))
            {
                list.Add(new Sticker
                {
                    Tex      = rng.Next(texCount),
                    Pos      = new Vector2(x, y + Rnd(-0.12f, 0.12f) * baseH),
                    Height   = baseH * Rnd(0.85f, 1.15f),
                    Rotation = Rnd(-0.65f, 0.65f),
                    PeelDir  = rng.Next(2) == 0 ? -1f : 1f,
                });
            }
        }

        // Random landing order; drawing order = landing order, so later ones go on top.
        var order = list.OrderBy(_ => rng.Next()).ToList();
        for (int i = 0; i < order.Count; i++)
        {
            var s = order[i];
            s.AppearAt = FILL_WINDOW * i / Math.Max(1, order.Count);
            order[i] = s;
        }
        var peelOrder = Enumerable.Range(0, order.Count).OrderBy(_ => rng.Next()).ToArray();
        for (int i = 0; i < peelOrder.Length; i++)
        {
            var s = order[peelOrder[i]];
            s.PeelAt = 0.06f + CLEAR_WINDOW * i / Math.Max(1, peelOrder.Length);
            order[peelOrder[i]] = s;
        }

        // The AnkushCat polaroid lands last (on top of everything) and peels off first.
        if (_catTex != null)
        {
            order.Add(new Sticker
            {
                Tex      = -1,
                Rotation = Rnd(-0.1f, 0.1f),
                AppearAt = FILL_WINDOW + HERO_DELAY,
                PeelAt   = 0f,
                PeelDir  = 1f,
            });
        }

        // A rebuild mid-transition (window resized) must not replay every sound at once.
        for (int i = 0; i < order.Count; i++)
        {
            var s = order[i];
            s.Slapped = _timer >= s.AppearAt;
            s.Peeled  = CurrentPhase == Phase.Clearing && _clearTimer >= s.PeelAt;
            order[i] = s;
        }

        _stickers = order.ToArray();
        _fillEnd  = _stickers.Length > 0 ? _stickers.Max(s => s.AppearAt) + POP_TIME : 0f;
        _clearEnd = _stickers.Length > 0 ? _stickers.Max(s => s.PeelAt) + PEEL_TIME : 0f;
    }

    // ── Update ───────────────────────────────────────────────────────────────
    public void Update(float dt, bool loadComplete, bool enterPressed, int sw, int sh, bool startCountdown = false)
    {
        EnsureStickers(sw, sh);

        // A load hitch can give one huge dt: cap it so the animation is still seen.
        float step = Math.Min(dt, 0.05f);
        _timer       += step;
        _pulse       += dt * 4f;
        _sfxCooldown -= dt;

        switch (CurrentPhase)
        {
            case Phase.Loading:
            {
                _uiAlpha = Math.Min(1f, _uiAlpha + dt * 6f);
                SlapDueStickers();
                if (_builtW > 0 && _timer >= _fillEnd) _covered = true;
                if (loadComplete && _covered)
                    CurrentPhase = Phase.Ready;
                break;
            }

            case Phase.Ready:
            {
                _uiAlpha = Math.Min(1f, _uiAlpha + dt * 6f);
                SlapDueStickers();

                // In multiplayer: wait for both players ready AND server countdown signal
                // In single player: wait for ENTER key
                if (_isMultiplayer)
                {
                    var waitState = (startCountdown, Player1Ready, Player2Ready);
                    if (_lastLoggedWaitState != waitState)
                    {
                        _lastLoggedWaitState = waitState;
                        Console.WriteLine($"[LoadingScreen] Waiting: countdown={startCountdown}, P1={Player1Ready}, P2={Player2Ready}");
                    }

                    // Only start clearing when server sends countdown signal
                    if (startCountdown && Player1Ready && Player2Ready)
                    {
                        Console.WriteLine("[LoadingScreen] All conditions met! Starting clearing phase...");
                        CurrentPhase = Phase.Clearing;
                        _clearTimer  = 0f;
                    }
                }
                else if (enterPressed)
                {
                    CurrentPhase = Phase.Clearing;
                    _clearTimer  = 0f;
                }
                break;
            }

            case Phase.Clearing:
            {
                _clearTimer += step;
                _uiAlpha = Math.Max(0f, _uiAlpha - dt * 8f);
                for (int i = _stickers.Length - 1; i >= 0; i--)
                {
                    ref var s = ref _stickers[i];
                    if (s.Peeled || _clearTimer < s.PeelAt) continue;
                    s.Peeled = true;
                    PlaySticker(peel: true);
                }
                if (_clearTimer >= _clearEnd)
                    CurrentPhase = Phase.Done;
                break;
            }
        }
    }

    private void SlapDueStickers()
    {
        for (int i = 0; i < _stickers.Length; i++)
        {
            ref var s = ref _stickers[i];
            if (s.Slapped || _timer < s.AppearAt) continue;
            s.Slapped = true;
            PlaySticker(peel: false, force: s.Tex == -1);
        }
    }

    // ── Sounds ───────────────────────────────────────────────────────────────
    private static string? _assetsRoot;
    private static readonly Dictionary<string, SoundEffect?> _sfxCache = new();
    private static readonly Random _sfxRng = new();
    private static readonly string[] StickerSounds =
        { "sticker1", "sticker2", "sticker3", "sticker4", "sticker5", "sticker6", "sticker7", "sticker8" };

    private void PlaySticker(bool peel, bool force = false)
    {
        // Dozens of stickers land in under a second: cap the rate so it stays a crisp rattle.
        if (_sfxCooldown > 0f && !force) return;
        _sfxCooldown = peel ? SLAP_GAP * 1.4f : SLAP_GAP;

        float volume = Math.Clamp(Game1.MasterVolume * UI.UiSfx.Volume * (peel ? 0.55f : 0.5f) * (force ? 1.5f : 1f), 0f, 1f);
        if (volume <= 0.001f) return;
        var names = StickerSounds;
        var fx = LoadSound(names[_sfxRng.Next(names.Length)]);
        try { fx?.Play(volume, (float)(_sfxRng.NextDouble() * 0.3 - 0.15), 0f); }
        catch (Exception ex) { Console.WriteLine($"[LoadingScreen] Sound failed: {ex.Message}"); }
    }

    /// <summary>Plays one sticker sound (slap or peel) at UI volume; used by other screens (credits).</summary>
    public static void PlayStickerSound(bool peel, string? assetsRoot)
    {
        _assetsRoot ??= assetsRoot;
        float volume = Math.Clamp(Game1.MasterVolume * UI.UiSfx.Volume * 0.6f, 0f, 1f);
        if (volume <= 0.001f) return;
        var names = StickerSounds;
        try { LoadSound(names[_sfxRng.Next(names.Length)])?.Play(volume, (float)(_sfxRng.NextDouble() * 0.3 - 0.15), 0f); }
        catch (Exception ex) { Console.WriteLine($"[LoadingScreen] Sound failed: {ex.Message}"); }
    }

    private static SoundEffect? LoadSound(string name)
    {
        if (_sfxCache.TryGetValue(name, out var cached)) return cached;
        SoundEffect? fx = null;
        try
        {
            string? path = _assetsRoot != null ? Path.Combine(_assetsRoot, "sounds", "stickers", name + ".ogg") : null;
            byte[]? bytes = path != null && File.Exists(path) ? File.ReadAllBytes(path) : ReadPackaged($"sounds/stickers/{name}.ogg");
            if (bytes != null)
                fx = OggLoader.Load(bytes);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LoadingScreen] Could not load '{name}.ogg': {ex.Message}");
        }
        _sfxCache[name] = fx; // cache failures too
        return fx;
    }

    // ── Draw ─────────────────────────────────────────────────────────────────
    public void Draw(SpriteBatch sb, int sw, int sh)
    {
        if (CurrentPhase == Phase.Done) return;
        EnsureStickers(sw, sh);

        // Background: dark while covered, gone as soon as the peeling starts (the scene shows through).
        float bgAlpha = CurrentPhase == Phase.Clearing ? Math.Max(0f, 1f - _clearTimer / 0.12f) : 1f;
        if (bgAlpha > 0f)
            sb.Draw(_pixel, new Rectangle(0, 0, sw, sh), new Color(14, 11, 24) * bgAlpha);

        // Card geometry first: the polaroid is placed above it.
        var card = MeasureCard(sw, sh);
        float heroH = Math.Clamp(card.Y - sh * 0.12f, sh * 0.2f, sh * 0.42f);
        var heroPos = new Vector2(sw / 2f, card.Y / 2f + sh * 0.015f);

        for (int i = 0; i < _stickers.Length; i++)
        {
            ref var s = ref _stickers[i];
            float t = _timer - s.AppearAt;
            if (t < 0f) continue;

            // Slap: lands a bit big and squashes into place.
            float k = Math.Clamp(t / POP_TIME, 0f, 1f);
            float scale = 1f + 0.28f * (1f - k) * (1f - k);
            float rot = s.Rotation;
            float alpha = 1f;
            var pos = s.Tex == -1 ? heroPos : s.Pos;

            if (CurrentPhase == Phase.Clearing)
            {
                float p = Math.Clamp((_clearTimer - s.PeelAt) / PEEL_TIME, 0f, 1f);
                if (p >= 1f) continue;
                if (p > 0f)
                {
                    scale *= 1f + 0.22f * p;
                    rot   += s.PeelDir * 0.55f * p;
                    pos.Y -= sh * 0.05f * p;
                    alpha  = 1f - p * p;
                }
            }

            if (s.Tex == -1)
            {
                // Gentle idle motion while waiting, a bounce when ready.
                if (CurrentPhase == Phase.Loading) rot += MathF.Sin(_timer * 2.6f) * 0.05f;
                else if (CurrentPhase == Phase.Ready) scale *= 1f + 0.025f * MathF.Sin(_pulse);
                DrawPolaroid(sb, pos, heroH * scale, rot, alpha);
                continue;
            }

            if (_stickerTex.Count == 0)
            {
                // Fallback without assets: coloured tiles.
                float sz = s.Height * 0.8f * scale;
                var col = Color.Lerp(new Color(120, 90, 220), new Color(80, 170, 255), (s.Tex * 37 % 100) / 100f);
                sb.Draw(_pixel, pos, null, col * alpha, rot, new Vector2(0.5f), new Vector2(sz), SpriteEffects.None, 0f);
                continue;
            }

            var tex = _stickerTex[s.Tex % _stickerTex.Count];
            float ts = s.Height * scale / tex.Height;
            var origin = new Vector2(tex.Width / 2f, tex.Height / 2f);
            // Soft drop shadow, then the sticker.
            sb.Draw(tex, pos + new Vector2(sh * 0.004f, sh * 0.007f), null, Color.Black * (0.35f * alpha), rot, origin, ts, SpriteEffects.None, 0f);
            sb.Draw(tex, pos, null, Color.White * alpha, rot, origin, ts, SpriteEffects.None, 0f);
        }

        if (_font != null && _uiAlpha > 0f)
            DrawCard(sb, sw, sh, card);
    }

    /// <summary>AnkushCat as a polaroid: shadow, white frame (wider at the bottom), photo.</summary>
    private void DrawPolaroid(SpriteBatch sb, Vector2 center, float photoH, float rot, float alpha)
    {
        if (_catTex == null) return;
        float photoW = photoH * _catTex.Width / _catTex.Height;
        float border = photoH * 0.06f;
        float frameW = photoW + border * 2f;
        float frameH = photoH + border * 3.2f;
        var unit = new Vector2(0.5f);
        // The photo sits in the upper part of the frame.
        var photoOff = new Vector2(0f, -(frameH - photoH) / 2f + border);
        float c = MathF.Cos(rot), s = MathF.Sin(rot);
        var photoCenter = center + new Vector2(photoOff.X * c - photoOff.Y * s, photoOff.X * s + photoOff.Y * c);

        sb.Draw(_pixel, center + new Vector2(photoH * 0.02f, photoH * 0.035f), null, Color.Black * (0.45f * alpha), rot, unit, new Vector2(frameW, frameH), SpriteEffects.None, 0f);
        sb.Draw(_pixel, center, null, new Color(250, 247, 240) * alpha, rot, unit, new Vector2(frameW, frameH), SpriteEffects.None, 0f);
        sb.Draw(_catTex, photoCenter, null, Color.White * alpha, rot,
            new Vector2(_catTex.Width / 2f, _catTex.Height / 2f), photoH / _catTex.Height, SpriteEffects.None, 0f);
    }

    // ── Info card (title, status, progress / players) ────────────────────────
    private const float TitleScale  = 1.0f;
    private const float StatusScale = 0.72f;

    private Rectangle MeasureCard(int sw, int sh)
    {
        if (_font == null) return new Rectangle(sw / 2, sh, 0, 0);
        float line = _font.LineSpacing;
        float contentW = Math.Max(440f, Math.Max(_font.MeasureUi(Safe(LevelName)).X * TitleScale,
                                                 _font.MeasureUi(StatusText()).X * StatusScale));
        float extraH;
        if (_isMultiplayer && RoomPlayers != null && RoomPlayers.Count > 0)
        {
            int cols = RoomPlayers.Count > 4 ? 2 : 1;
            int rows = (RoomPlayers.Count + cols - 1) / cols;
            contentW = Math.Max(contentW, cols * 380f);
            extraH = rows * 30f + (CurrentPhase == Phase.Loading ? 34f : 8f);
        }
        else if (_isMultiplayer && CurrentPhase != Phase.Loading) extraH = 40f;
        else extraH = CurrentPhase == Phase.Loading ? 30f : 0f;

        float pad = 22f;
        int w = (int)Math.Min(sw * 0.94f, contentW + pad * 2f);
        int h = (int)(pad * 2f + line * TitleScale + 6f + line * StatusScale + extraH);
        int y = (int)(sh - h - sh * 0.06f);
        return new Rectangle(sw / 2 - w / 2, y, w, h);
    }

    private void DrawCard(SpriteBatch sb, int sw, int sh, Rectangle card)
    {
        if (_font == null) return;
        float a = _uiAlpha;
        int scx = sw / 2;

        sb.Draw(_pixel, new Rectangle(card.X + 5, card.Y + 7, card.Width, card.Height), Color.Black * (0.45f * a));
        sb.Draw(_pixel, card, new Color(18, 14, 30) * (0.94f * a));
        var accent = CurrentPhase == Phase.Loading
            ? Color.Lerp(new Color(0, 180, 255), Color.Yellow, LoadingProgress)
            : Color.Lerp(Color.Yellow, Color.White, 0.5f + 0.5f * MathF.Sin(_pulse));
        sb.Draw(_pixel, new Rectangle(card.X, card.Y, card.Width, 5), accent * a);
        DrawBorder(sb, card, Color.White * (0.12f * a));

        float y = card.Y + 22f;

        // Level title: shrinks to fit the card.
        string title = Safe(LevelName);
        float tScale = TitleScale;
        float maxW = card.Width - 44f;
        float tw = _font.MeasureUi(title).X;
        if (tw * tScale > maxW) tScale = Math.Max(0.45f, maxW / tw);
        DrawCentered(sb, title, scx, y, tScale, Color.Yellow * a);
        y += _font.LineSpacing * TitleScale + 6f;

        // Status line.
        string status = StatusText();
        Color statusColor = CurrentPhase == Phase.Ready
            ? Color.Lerp(Color.White, Color.Yellow, 0.5f + 0.5f * MathF.Sin(_pulse))
            : Color.White * 0.8f;
        DrawCentered(sb, status, scx, y, StatusScale, statusColor * a);
        y += _font.LineSpacing * StatusScale + 8f;

        // Progress bar (only while loading).
        if (CurrentPhase == Phase.Loading)
        {
            int barW = card.Width - 44, barH = 14;
            var bar = new Rectangle(scx - barW / 2, (int)y, barW, barH);
            sb.Draw(_pixel, bar, Color.Black * (0.6f * a));
            int fill = (int)((barW - 4) * Math.Clamp(LoadingProgress, 0f, 1f));
            if (fill > 0)
                sb.Draw(_pixel, new Rectangle(bar.X + 2, bar.Y + 2, fill, barH - 4),
                    Color.Lerp(new Color(0, 180, 255), Color.Yellow, LoadingProgress) * a);
            DrawBorder(sb, bar, Color.White * (0.35f * a));
            y += barH + 12f;
        }

        // Room matches: who has loaded.
        if (_isMultiplayer && RoomPlayers != null && RoomPlayers.Count > 0)
        {
            DrawRoomPlayers(sb, scx, (int)y);
        }
        // Old two-player matches: ready indicators.
        else if (_isMultiplayer && CurrentPhase != Phase.Loading)
        {
            DrawReadyChip(sb, "Player 1 (Boyfriend)", Player1Ready, scx - 150, (int)y);
            DrawReadyChip(sb, "Player 2 (Enemy)",     Player2Ready, scx + 150, (int)y);
        }
    }

    private void DrawReadyChip(SpriteBatch sb, string text, bool ready, int cx, int y)
    {
        if (_font == null) return;
        const float scale = 0.6f;
        var box = new Rectangle(0, y + 4, 22, 22);
        float tw = _font.MeasureUi(text).X * scale;
        box.X = (int)(cx - (tw + 32f) / 2f);
        sb.Draw(_pixel, box, (ready ? Color.LimeGreen : Color.Gray * 0.5f) * _uiAlpha);
        string mark = ready ? "OK" : "...";
        var msz = _font.MeasureUi(mark) * 0.45f;
        sb.DrawUiString(_font, mark, new Vector2(box.Center.X - msz.X / 2f, box.Center.Y - msz.Y / 2f), Color.White * _uiAlpha,
            0f, Vector2.Zero, 0.45f, SpriteEffects.None, 0f);
        sb.DrawUiString(_font, text, new Vector2(box.Right + 10, y + (30 - _font.LineSpacing * scale) / 2f),
            (ready ? Color.LimeGreen : Color.Gray) * _uiAlpha, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
    }

    private string StatusText()
    {
        if (CurrentPhase == Phase.Loading)
            return $"{Safe(CurrentStep)} ({(int)(LoadingProgress * 100f)}%)";

        if (_isMultiplayer && RoomPlayers != null)
        {
            var waiting = RoomPlayers.Where(p => !p.Loaded).ToList();
            if (waiting.Count == 0)
                return "Everyone is ready! Starting...";
            if (RoomMode == Multiplayer.Rooms.Protocol.ModeVersus && waiting.Count == 1 && !waiting[0].IsMe)
                return $"Waiting for {Safe(waiting[0].Name)} ({waiting[0].Side})...";
            return waiting.Count == 1 ? "Waiting for 1 player to load..." : $"Waiting for {waiting.Count} players to load...";
        }

        if (_isMultiplayer)
        {
            if (MyPlayerRole == 1)
                return !Player1Ready ? "Loading level..." : !Player2Ready ? "Waiting for Player 2 (Enemy)..." : "Both players ready! Starting...";
            if (MyPlayerRole == 2)
                return !Player2Ready ? "Loading level..." : !Player1Ready ? "Waiting for Player 1 (Boyfriend)..." : "Both players ready! Starting...";
            if (!Player1Ready && !Player2Ready) return "Waiting for both players...";
            if (!Player1Ready) return "Waiting for Player 1...";
            if (!Player2Ready) return "Waiting for Player 2...";
            return "Both players ready!";
        }

        return UI.PointerInput.IsTouch ? "Tap to play" : "Press ENTER or click to play";
    }

    private void DrawCentered(SpriteBatch sb, string text, float cx, float y, float scale, Color color)
    {
        if (_font == null) return;
        float w = _font.MeasureUi(text).X * scale;
        var pos = new Vector2(cx - w / 2f, y);
        sb.DrawUiString(_font, text, pos + new Vector2(2, 2), Color.Black * (color.A / 255f), 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
        sb.DrawUiString(_font, text, pos, color, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
    }

    private void DrawBorder(SpriteBatch sb, Rectangle r, Color c)
    {
        sb.Draw(_pixel, new Rectangle(r.X, r.Y, r.Width, 2), c);
        sb.Draw(_pixel, new Rectangle(r.X, r.Bottom - 2, r.Width, 2), c);
        sb.Draw(_pixel, new Rectangle(r.X, r.Y, 2, r.Height), c);
        sb.Draw(_pixel, new Rectangle(r.Right - 2, r.Y, 2, r.Height), c);
    }

    /// <summary>Participants in two columns: name (their colour), side, and OK / ... for loaded.</summary>
    private void DrawRoomPlayers(SpriteBatch sb, int scx, int top)
    {
        if (_font == null || RoomPlayers == null) return;
        var list = RoomPlayers;
        int cols = list.Count > 4 ? 2 : 1;
        int colW = 380;
        int rowH = 30;
        float scale = 0.6f;
        int rows = (list.Count + cols - 1) / cols;
        int left = scx - cols * colW / 2;
        for (int i = 0; i < list.Count; i++)
        {
            var e = list[i];
            int col = i / rows, row = i % rows;
            int x = left + col * colW + 10;
            int y = top + row * rowH;
            var box = new Rectangle(x, y + 3, 22, 22);
            sb.Draw(_pixel, box, (e.Loaded ? Color.LimeGreen : Color.Gray * 0.5f) * _uiAlpha);
            string mark = e.Loaded ? "OK" : "...";
            var msz = _font.MeasureUi(mark) * 0.45f;
            sb.DrawUiString(_font, mark, new Vector2(box.Center.X - msz.X / 2f, box.Center.Y - msz.Y / 2f), Color.White * _uiAlpha,
                0f, Vector2.Zero, 0.45f, SpriteEffects.None, 0f);

            string text = Safe(e.Name) + (e.IsMe ? " (you)" : "");
            string side = string.IsNullOrEmpty(e.Side) ? "" : "  " + e.Side;
            float maxW = colW - 50 - _font.MeasureUi(side).X * scale;
            while (text.Length > 1 && _font.MeasureUi(text).X * scale > maxW) text = text[..^1];
            var pos = new Vector2(x + 32, y + (rowH - _font.LineSpacing * scale) / 2f);
            Color nameColor = Color.Lerp(e.Color, Color.White, 0.35f) * (e.Loaded ? 1f : 0.6f);
            sb.DrawUiString(_font, text, pos + new Vector2(1, 1), Color.Black * _uiAlpha, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
            sb.DrawUiString(_font, text, pos, nameColor * _uiAlpha, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
            if (side.Length > 0)
            {
                var spos = pos + new Vector2(_font.MeasureUi(text).X * scale, 0);
                sb.DrawUiString(_font, side, spos, Color.Gray * _uiAlpha, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
            }
        }
    }

    private static string Safe(string? s)
    {
        if (s == null) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
            sb.Append(c >= 32 && c <= 126 ? c : '?');
        return sb.ToString();
    }
}
