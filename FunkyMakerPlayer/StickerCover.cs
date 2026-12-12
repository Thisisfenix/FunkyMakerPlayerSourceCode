using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Microsoft.Xna.Framework.Graphics;

namespace FunkyMakerPlayer;

/// <summary>
/// FNF-style sticker cover, shared by the loading screen and the end-of-song transition: stickers
/// (Assets/LoadingScreen/Stickers/*.png) are slapped over the screen in loose rows in a random order,
/// AnkushCat lands last as a polaroid, and later they all peel off in a random order. Sounds:
/// Assets/sounds/stickers/sticker1-8.ogg. Textures and sounds are loaded once and shared.
///
/// The layout is kept in screen fractions, so drawing at another size (render target vs. window)
/// just scales it; it is only rebuilt when the aspect ratio changes a lot.
/// </summary>
public sealed class StickerCover
{
    // ── Timing ───────────────────────────────────────────────────────────────
    private const float FILL_WINDOW  = 0.9f;   // stickers land over this many seconds (FNF: ~0.9 s)
    private const float HERO_DELAY   = 0.12f;  // the AnkushCat polaroid lands after the rest
    private const float CLEAR_WINDOW = 0.55f;  // peel start times spread over this many seconds
    private const float POP_TIME     = 0.09f;  // slap "squash" duration
    private const float PEEL_TIME    = 0.16f;  // one sticker's peel animation
    private const float SLAP_GAP     = 0.035f; // minimum time between two sticker sounds

    private struct Sticker
    {
        public int     Tex;        // index into _stickerTex (-1 = the AnkushCat polaroid)
        public Vector2 Pos;        // in screen fractions
        public float   Height;     // in fractions of the screen height
        public float   Rotation;
        public float   AppearAt;   // seconds after the cover started
        public float   PeelAt;     // seconds after the peel started
        public float   PeelDir;    // -1 / +1: which way it twists when peeled
        public bool    Slapped;    // its slap sound was handled
        public bool    Peeled;     // its peel sound was handled
    }

    private readonly Texture2D _pixel;
    private readonly Texture2D? _catTex;
    private readonly List<Texture2D> _stickerTex;
    private Sticker[] _stickers = Array.Empty<Sticker>();
    private float _builtAspect;
    private float _fillEnd, _clearEnd;
    private float _timer, _peelTimer, _sfxCooldown;

    /// <summary>Every sticker (and the polaroid) has landed.</summary>
    public bool Covered { get; private set; }
    public bool Peeling { get; private set; }
    /// <summary>The peel has finished: nothing is drawn any more.</summary>
    public bool Gone { get; private set; }
    /// <summary>Seconds since <see cref="StartPeel"/>.</summary>
    public float PeelTimer => _peelTimer;
    /// <summary>Seconds since the cover started (animation time).</summary>
    public float Time => _timer;

    public StickerCover(GraphicsDevice gd, Texture2D pixel, string? assetsRoot)
    {
        _pixel = pixel;
        _assetsRoot ??= assetsRoot;
        _catTex = GetCatTexture(gd, assetsRoot);
        _stickerTex = GetStickers(gd, assetsRoot).Values.ToList();
    }

    public void StartPeel()
    {
        if (Peeling) return;
        Peeling = true;
        _peelTimer = 0f;
    }

    // ── Layout ───────────────────────────────────────────────────────────────
    private void EnsureLayout(int sw, int sh)
    {
        if (sw <= 0 || sh <= 0) return;
        float aspect = sw / (float)sh;
        if (_stickers.Length > 0 && Math.Abs(aspect - _builtAspect) / _builtAspect < 0.05f) return;
        _builtAspect = aspect;

        var rng = new Random();
        float Rnd(float a, float b) => a + (float)rng.NextDouble() * (b - a);
        // Work in pixels of a virtual sw×sh screen, store as fractions.
        float baseH = sh * 0.27f;
        int texCount = _stickerTex.Count > 0 ? _stickerTex.Count : 1;

        // Walk the screen in loose rows (like FNF): enough overlap that no gap stays open.
        var list = new List<Sticker>();
        for (float y = -baseH * 0.2f; y < sh + baseH * 0.3f; y += baseH * Rnd(0.42f, 0.55f))
        {
            for (float x = -baseH * Rnd(0.1f, 0.5f); x < sw + baseH * 0.4f; x += baseH * Rnd(0.55f, 0.75f))
            {
                list.Add(new Sticker
                {
                    Tex      = rng.Next(texCount),
                    Pos      = new Vector2(x / sw, (y + Rnd(-0.12f, 0.12f) * baseH) / sh),
                    Height   = 0.27f * Rnd(0.85f, 1.15f),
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

        // A rebuild mid-transition must not replay every sound at once.
        for (int i = 0; i < order.Count; i++)
        {
            var s = order[i];
            s.Slapped = _timer >= s.AppearAt;
            s.Peeled  = Peeling && _peelTimer >= s.PeelAt;
            order[i] = s;
        }

        _stickers = order.ToArray();
        _fillEnd  = _stickers.Length > 0 ? _stickers.Max(s => s.AppearAt) + POP_TIME : 0f;
        _clearEnd = _stickers.Length > 0 ? _stickers.Max(s => s.PeelAt) + PEEL_TIME : 0f;
    }

    // ── Update ───────────────────────────────────────────────────────────────
    /// <summary>Advances the animation and plays the sounds. <paramref name="sw"/>/<paramref name="sh"/> build the layout.</summary>
    public void Update(float dt, int sw, int sh)
    {
        EnsureLayout(sw, sh);
        if (_stickers.Length == 0 || Gone) return;

        // A load hitch can give one huge dt: cap it so the animation is still seen.
        float step = Math.Min(dt, 0.05f);
        _sfxCooldown -= dt;

        if (!Peeling)
        {
            _timer += step;
            for (int i = 0; i < _stickers.Length; i++)
            {
                ref var s = ref _stickers[i];
                if (s.Slapped || _timer < s.AppearAt) continue;
                s.Slapped = true;
                PlayThrottled(force: s.Tex == -1);
            }
            if (_timer >= _fillEnd) Covered = true;
        }
        else
        {
            _timer += step;
            _peelTimer += step;
            for (int i = _stickers.Length - 1; i >= 0; i--)
            {
                ref var s = ref _stickers[i];
                if (s.Peeled || _peelTimer < s.PeelAt) continue;
                s.Peeled = true;
                PlayThrottled(force: false, gap: SLAP_GAP * 1.4f);
            }
            if (_peelTimer >= _clearEnd) Gone = true;
        }
    }

    // ── Draw ─────────────────────────────────────────────────────────────────
    /// <summary>
    /// Draws the stickers. <paramref name="heroPos"/> / <paramref name="heroH"/>: where the polaroid
    /// goes and its photo height; <paramref name="heroRot"/> / <paramref name="heroScale"/> add idle motion.
    /// </summary>
    public void Draw(SpriteBatch sb, int sw, int sh, Vector2 heroPos, float heroH, float heroRot = 0f, float heroScale = 1f)
    {
        EnsureLayout(sw, sh);
        if (Gone) return;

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
            var pos = s.Tex == -1 ? heroPos : new Vector2(s.Pos.X * sw, s.Pos.Y * sh);

            if (Peeling)
            {
                float p = Math.Clamp((_peelTimer - s.PeelAt) / PEEL_TIME, 0f, 1f);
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
                DrawPolaroid(sb, pos, heroH * scale * heroScale, rot + heroRot, alpha);
                continue;
            }

            float height = s.Height * sh * scale;
            if (_stickerTex.Count == 0)
            {
                // Fallback without assets: coloured tiles.
                var col = Color.Lerp(new Color(120, 90, 220), new Color(80, 170, 255), (s.Tex * 37 % 100) / 100f);
                sb.Draw(_pixel, pos, null, col * alpha, rot, new Vector2(0.5f), new Vector2(height * 0.8f), SpriteEffects.None, 0f);
                continue;
            }

            var tex = _stickerTex[s.Tex % _stickerTex.Count];
            float ts = height / tex.Height;
            var origin = new Vector2(tex.Width / 2f, tex.Height / 2f);
            // Soft drop shadow, then the sticker.
            sb.Draw(tex, pos + new Vector2(sh * 0.004f, sh * 0.007f), null, Color.Black * (0.35f * alpha), rot, origin, ts, SpriteEffects.None, 0f);
            sb.Draw(tex, pos, null, Color.White * alpha, rot, origin, ts, SpriteEffects.None, 0f);
        }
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

    // ── Shared assets ────────────────────────────────────────────────────────
    /// <summary>Shipped sticker names, for the APK fallback (Android may not have extracted new assets).</summary>
    private static readonly string[] KnownStickers =
    {
        "AnkushSticker1", "AnkushSticker2", "AnkushSticker3",
        "AbelitoSticker1", "AbelitoSticker2", "AbelitoSticker3",
        "AnnaSticker1", "AnnaSticker2", "AnnaSticker3",
    };
    private static Dictionary<string, Texture2D>? _sharedStickers;
    private static Texture2D? _sharedCatTex;
    private static string? _assetsRoot;

    /// <summary>AnkushCat.png (loaded once), or null.</summary>
    public static Texture2D? GetCatTexture(GraphicsDevice gd, string? assetsRoot)
    {
        if (_sharedCatTex != null && !_sharedCatTex.IsDisposed) return _sharedCatTex;
        _sharedCatTex = null;
        try
        {
            string? path = assetsRoot != null ? Path.Combine(assetsRoot, "LoadingScreen", "AnkushCat.png") : null;
            byte[]? bytes = path != null && File.Exists(path) ? File.ReadAllBytes(path) : ReadPackaged("LoadingScreen/AnkushCat.png");
            if (bytes != null)
            {
                using var ms = new MemoryStream(bytes);
                _sharedCatTex = Texture2D.FromStream(gd, ms);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Stickers] Could not load AnkushCat.png: {ex.Message}");
        }
        return _sharedCatTex;
    }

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
                    catch (Exception ex) { Console.WriteLine($"[Stickers] {Path.GetFileName(f)}: {ex.Message}"); }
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
                    catch (Exception ex) { Console.WriteLine($"[Stickers] {name}: {ex.Message}"); }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Stickers] Could not load stickers: {ex.Message}");
        }
        Console.WriteLine($"[Stickers] {list.Count} stickers loaded");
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

    // ── Sounds ───────────────────────────────────────────────────────────────
    private static readonly Dictionary<string, SoundEffect?> _sfxCache = new();
    private static readonly Random _sfxRng = new();
    private static readonly string[] StickerSounds =
        { "sticker1", "sticker2", "sticker3", "sticker4", "sticker5", "sticker6", "sticker7", "sticker8" };

    private void PlayThrottled(bool force, float gap = SLAP_GAP)
    {
        // Dozens of stickers land in under a second: cap the rate so it stays a crisp rattle.
        if (_sfxCooldown > 0f && !force) return;
        _sfxCooldown = gap;
        PlaySound(null, force ? 0.75f : 0.5f);
    }

    /// <summary>Plays one random sticker sound at UI volume (Master × SFX × <paramref name="gain"/>).</summary>
    public static void PlaySound(string? assetsRoot, float gain = 0.6f)
    {
        _assetsRoot ??= assetsRoot;
        float volume = Math.Clamp(Game1.MasterVolume * UI.UiSfx.Volume * gain, 0f, 1f);
        if (volume <= 0.001f) return;
        try { LoadSound(StickerSounds[_sfxRng.Next(StickerSounds.Length)])?.Play(volume, (float)(_sfxRng.NextDouble() * 0.3 - 0.15), 0f); }
        catch (Exception ex) { Console.WriteLine($"[Stickers] Sound failed: {ex.Message}"); }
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
            Console.WriteLine($"[Stickers] Could not load '{name}.ogg': {ex.Message}");
        }
        _sfxCache[name] = fx; // cache failures too
        return fx;
    }
}
