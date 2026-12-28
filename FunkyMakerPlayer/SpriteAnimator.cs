using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FunkyMakerPlayer;

/// <summary>
/// Handles a single scene sprite with its animation data.
///
/// Sprite types:
///   1 – Multi-anim spritesheet: N PNGs (0.png…), each a horizontal strip of M frames.
///   2 – Single-anim spritesheet: 1 PNG, horizontal strip of N frames.
///   3 – Multi-frame: N PNGs, one per animation index, each a single frame.
///
/// Position semantics (Funky Maker):
///   Position is the world-space anchor point of the sprite.
///   The sprite.json offset defines how many pixels to shift the draw position
///   relative to that anchor, scaled by the final scale.
///   Draw position = Position - offset * |finalScale|
///
/// Animation speed:
///   spd_fps = true  → spd is literal FPS (frames per second).
///   spd_fps = false → spd is step-based: fps = spd * (bpm/60) * 4
///                     1 step = 1/4 beat. spd=2 at 120bpm → 16fps.
/// </summary>
public class SpriteAnimator
{
    // ── Public state ─────────────────────────────────────────────────────────
    /// <summary>Position from the scene / events, WITHOUT parallax (movements start from it).</summary>
    public Vector2 Position;
    /// <summary>Parallax shift of this frame, set by the scene renderer and added only when drawing. Never put it in <see cref="Position"/>.</summary>
    public Vector2 ParallaxOffset;
    /// <summary>scrollFactor in use: the transform's, or in between two while the object moves (like FMM).</summary>
    public Vector2 ScrollFactor = Vector2.One;
    private Vector2 DrawPosition => Position + ParallaxOffset;
    public Vector2 Scale;
    public bool    Visible     = true;
    public Color   TintColor   = Color.White;  // Color tint (from ObjectBlendColor)
    public float   Opacity     = 1.0f;         // Alpha/opacity (from ObjectOpacitySet)
    public string  SpriteName;
    public int     AnimCount        => _def.Data.Count;
    public int     CurrentAnimIndex => _currentAnim;
    public int     CurrentCell      => (int)Math.Max(0f, _currentFrame);
    public bool    IsSetByEvent => _setByEvent;  // Check if current animation was set by an event
    /// <summary>Song time an event last set the animation at (-1 = never). Used by seeking.</summary>
    public float   LastEventTime { get; private set; } = -1f;
    /// <summary>A hold is active on the character's strumline (set every frame by <see cref="CharacterSing.Apply"/>).</summary>
    public bool    Holding;
    public float   CurrentSprScale  => _def.Data.Count > 0 ? _def.Data[_currentAnim].Scale : 1f;
    public Vector2 CurrentFrameSize
    {
        get
        {
            if (_def.Data.Count == 0 || _textures.Count == 0) return new Vector2(64, 64);
            var anim = _def.Data[_currentAnim];
            float dc = anim.DownscaleCompensation > 0f ? anim.DownscaleCompensation : 1f;
            if (anim.UsesPackedAtlas && anim.AtlasFrameRects != null && anim.AtlasFrameRects.Count > 0)
            {
                var r = anim.AtlasFrameRects[0];
                int fw = r.OrigWidth > 0 ? r.OrigWidth : r.Width;
                int fh = r.OrigHeight > 0 ? r.OrigHeight : r.Height;
                return new Vector2(fw * dc, fh * dc);
            }
            if (anim.IsSplit && anim.SplitOffset >= 0 && anim.SplitOffset < _textures.Count)
            {
                int w = anim.FrameWidth > 0 ? anim.FrameWidth : _textures[anim.SplitOffset].Width;
                return new Vector2(w * dc, _textures[anim.SplitOffset].Height * dc);
            }
            int sprType = (int)_def.Type;
            int texIdx  = sprType == 2 ? 0 : (anim.TextureIndex >= 0 ? anim.TextureIndex : _currentAnim);
            if (texIdx >= _textures.Count) return new Vector2(64, 64);
            var tex = _textures[texIdx];
            int fc  = GetFrameCount(_currentAnim);
            return new Vector2((fc > 0 ? tex.Width / fc : tex.Width) * dc, tex.Height * dc);
        }
    }
    public float   Bpm         = 120f;
    
    /// <summary>
    /// When false, SetAnimation never activates the sing-hold timer.
    /// Set to false for background/prop objects (strumLine = -1).
    /// </summary>
    public bool IsCharacter = false;
    
    /// <summary>
    /// When true, the sprite is a background object that needs offset subtraction.
    /// Set based on sprite definition type (def.Type == 2 or background detection).
    /// </summary>
    public bool IsBG = false;
    
    /// <summary>
    /// Level format version. Always use V3 behavior.
    /// V3: All sprites apply offset subtraction (correct for scrollFactor coordinates).
    /// </summary>
    public float LevelVersion = 3.0f;
    
    /// <summary>
    /// When true, the sprite is a fixed (screen-space) overlay.
    /// The offset is applied without scaling — it's a direct screen-pixel anchor.
    /// </summary>
    public bool IsFixed = false;

    /// <summary>
    /// Scale multiplier applied to fixed objects to match the camera's pixel scale.
    /// Set this to pixelScale = sw / (CAM_W * cam.scale) each frame for fixed objects.
    /// When 0, fixed objects use their raw Scale without camera adaptation.
    /// </summary>
    public float FixedPixelScale = 0f;
    
    // Debug flag to log offset only once per sprite
    private bool _offsetLogged = false;

    /// <summary>Render target dimensions — used for fixed object stretch-to-fit when scale > 1.</summary>
    public int RenderWidth  = 1280;
    public int RenderHeight = 720;
    
    /// <summary>Final blend color combining tint, miss tint and opacity.</summary>
    public Color BlendColor => (_missTintAnim == _currentAnim && _missTintTimer > 0f
        ? new Color(TintColor.R * _missTint.R / 255, TintColor.G * _missTint.G / 255, TintColor.B * _missTint.B / 255, TintColor.A)
        : TintColor) * Opacity;

    // Miss tint (multiplied over TintColor). Lasts while the animation it was set on is playing (capped by _missTintTimer for loop=false poses).
    private Color _missTint = Color.White;
    private int _missTintAnim = -1;
    private float _missTintTimer = 0f;

    /// <summary>
    /// Tints the current animation (used for non-player characters that miss: they play the
    /// sing animation in this colour instead of a miss animation). Cleared by the next animation or when the hold timer expires.
    /// </summary>
    public void SetMissTint(Color tint)
    {
        _missTint = tint;
        _missTintAnim = _currentAnim;
        _missTintTimer = 0.75f; // only matters for loop=false poses, the others return to idle before
    }

    /// <summary>Current animation data (offset, scale, etc.)</summary>
    public SpriteAnimData CurrentAnimData =>
        _def.Data.Count > 0 ? _def.Data[_currentAnim] : new SpriteAnimData();

    /// <summary>
    /// Returns the current frame's texture and source rectangle.
    /// Useful for custom drawing (e.g. health bar icons).
    /// </summary>
    public (Texture2D? tex, Rectangle src) GetCurrentFrameTexture() => GetCurrentFrameTextureCore();

    /// <summary>
    /// <see cref="GetCurrentFrameTexture"/> plus the size of the whole frame and where <c>src</c> sits in it:
    /// trimmed atlas frames (.FML levels, packed sprites) are smaller than their frame.
    /// </summary>
    public (Texture2D? tex, Rectangle src, Point frameSize, Point trim) GetCurrentFrameLayout()
    {
        var (tex, src) = GetCurrentFrameTextureCore();
        if (tex != null && _def.Data.Count > 0)
        {
            var anim = _def.Data[_currentAnim];
            if (anim.UsesPackedAtlas && anim.AtlasFrameRects is { Count: > 0 } rects)
            {
                var r = rects[Math.Clamp((int)Math.Max(0, _currentFrame), 0, rects.Count - 1)];
                return (tex, src, new Point(Math.Max(r.OrigWidth, src.Width), Math.Max(r.OrigHeight, src.Height)),
                        new Point(r.TrimX, r.TrimY));
            }
        }
        return (tex, src, new Point(src.Width, src.Height), Point.Zero);
    }

    private (Texture2D? tex, Rectangle src) GetCurrentFrameTextureCore()
    {
        if (_def.Data.Count == 0 || _textures.Count == 0) return (null, Rectangle.Empty);
        int sprType = (int)_def.Type;
        int frame   = (int)Math.Max(0, _currentFrame);
        var anim    = _def.Data[_currentAnim];

        // Packed 2D atlas (single or multi-atlas)
        if (anim.UsesPackedAtlas && anim.AtlasFrameRects != null && anim.AtlasFrameRects.Count > 0)
        {
            int clamped = Math.Clamp(frame, 0, anim.AtlasFrameRects.Count - 1);
            var rect    = anim.AtlasFrameRects[clamped];
            int texIdx  = anim.SplitOffset + rect.AtlasIndex;
            if (texIdx < 0 || texIdx >= _textures.Count) return (null, Rectangle.Empty);
            return (_textures[texIdx], AtlasPacker.GetFrameSourceRect(rect));
        }

        // Split strip: chunk mode or per-frame mode
        if (anim.IsSplit)
        {
            if (anim.ChunkFrames > 0)
            {
                int chunk   = frame / anim.ChunkFrames;
                int inChunk = frame % anim.ChunkFrames;
                int texIdx  = anim.SplitOffset + chunk;
                if (texIdx < 0 || texIdx >= _textures.Count) return (null, Rectangle.Empty);
                var t = _textures[texIdx];
                int fw = anim.FrameWidth > 0 ? anim.FrameWidth : t.Width;
                int framesInChunk = fw > 0 ? Math.Max(1, t.Width / fw) : 1;
                inChunk = Math.Clamp(inChunk, 0, framesInChunk - 1);
                return (t, new Rectangle(inChunk * fw, 0, fw, t.Height));
            }
            else
            {
                int texIdx = anim.SplitOffset + Math.Clamp(frame, 0, Math.Max(0, anim.FrameCount - 1));
                if (texIdx < 0 || texIdx >= _textures.Count) return (null, Rectangle.Empty);
                var t = _textures[texIdx];
                return (t, new Rectangle(0, 0, t.Width, t.Height));
            }
        }

        switch (sprType)
        {
            case 0:
            case 1:
            {
                // Use TextureIndex if set — fixes type=0 with mixed split/non-split anims
                int texIdx = anim.TextureIndex >= 0 ? anim.TextureIndex : Math.Min(_currentAnim, _textures.Count - 1);
                var tex    = _textures[texIdx];
                int fc     = GetFrameCount(_currentAnim);
                int fw     = fc > 0 ? tex.Width / fc : tex.Width;
                frame      = Math.Clamp(frame, 0, fc - 1);
                return (tex, new Rectangle(frame * fw, 0, fw, tex.Height));
            }
            case 2:
            {
                var tex = _textures[0];
                int fc  = GetFrameCount(_currentAnim);
                int fw  = fc > 0 ? tex.Width / fc : tex.Width;
                frame   = Math.Clamp(frame, 0, fc - 1);
                return (tex, new Rectangle(frame * fw, 0, fw, tex.Height));
            }
            case 3:
            {
                int texIdx = Math.Min(_currentAnim, _textures.Count - 1);
                var tex    = _textures[texIdx];
                // Type 3: each anim is its own PNG. If num > 1, the PNG is a horizontal strip.
                int fc = GetFrameCount(_currentAnim);
                if (fc <= 1)
                    return (tex, new Rectangle(0, 0, tex.Width, tex.Height));
                int fw = tex.Width / fc;
                frame  = Math.Clamp(frame, 0, fc - 1);
                return (tex, new Rectangle(frame * fw, 0, fw, tex.Height));
            }
            default:
                return (null, Rectangle.Empty);
        }
    }

    // ── Private ──────────────────────────────────────────────────────────────
    private readonly FnmmSprite      _def;
    private readonly List<Texture2D> _textures = new();

    private int   _currentAnim  = 0;
    private float _currentFrame = 0f;
    private bool  _playing      = true;
    private bool  _setByEvent   = false;  // the current animation was set by an event (not by a note)

    /// <summary>Cells repeated while a hold is active: 0 and 1.</summary>
    private const int HOLD_LOOP_FRAMES = 2;

    private float _holdExtra = 0f; // seconds of the current lap spent after its last cell ended

    /// <summary>Seconds of a hold lap: the frames of 60 fps FMM needs to add up <paramref name="cells"/> cells (rounding errors included).</summary>
    private static float HoldLap(float fps, int cells)
    {
        double step = fps / 60.0, sum = 0.0;
        if (step <= 0.0) return float.MaxValue;
        int frames = 0;
        do { sum += step; frames++; } while (sum < cells);
        return frames / 60f;
    }

    /// <summary>
    /// For this long after an event sets an animation, every note restarts the current animation instead of playing its own
    /// pose (FMM bug, kept). That is the event's animation, or idle if it was so short that it already ended. Measured at 60 fps: a note 9 frames later is still caught, 10 frames later is not.
    /// </summary>
    private const float EVENT_LOCK_TIME = 0.166f;
    private float _eventLock = 0f;      // seconds left

    // ── Constructor ──────────────────────────────────────────────────────────
    public SpriteAnimator(string name, FnmmSprite def,
                          List<Texture2D> loadedTextures,
                          Vector2 position, Vector2 scale)
    {
        SpriteName = name;
        _def       = def;
        Position   = position;
        Scale      = scale;
        _textures.AddRange(loadedTextures);
    }

    // ── Public API ───────────────────────────────────────────────────────────

    /// <summary>A character's idle is always animation 0 (fixed by the FMM format).</summary>
    public const int IdleAnim = 0;

    /// <summary>Plays an animation from its first cell.</summary>
    public void SetAnimation(int animIndex)
    {
        if (animIndex < 0 || animIndex >= _def.Data.Count) return;
        _currentAnim  = animIndex;
        _currentFrame = 0f;
        _playing      = true;
        _holdExtra    = 0f;
        _missTintAnim = -1;  // a new animation clears the miss tint
        _missTintTimer = 0f;
        _setByEvent   = false;
    }

    /// <summary>ObjectAnimationSet: plays the animation and keeps the notes on it for a moment (<see cref="EVENT_LOCK_TIME"/>).</summary>
    public void SetEventAnimation(int animIndex, float songTime)
    {
        if (animIndex < 0 || animIndex >= _def.Data.Count) return;
        SetAnimation(animIndex);
        _setByEvent    = animIndex != IdleAnim;
        _eventLock     = EVENT_LOCK_TIME;
        LastEventTime  = songTime;
    }

    /// <summary>
    /// A note (or a miss) asks for a pose. <paramref name="restart"/> false = a hold that goes on: nothing happens if the
    /// pose is already playing. An animation the character doesn't have is ignored, like FMM.
    /// </summary>
    public void Sing(int animIndex, bool restart)
    {
        if (_eventLock > 0f) animIndex = _currentAnim;
        if (restart || animIndex != _currentAnim) SetAnimation(animIndex);
    }

    /// <summary>The sprite of an object was swapped (ObjectSpriteSet): the current animation starts over on this one.</summary>
    public void ContinueFrom(SpriteAnimator old)
    {
        if (AnimCount == 0) return;
        SetAnimation(Math.Clamp(old._currentAnim, 0, AnimCount - 1));
        _setByEvent    = old._setByEvent;
        _eventLock     = old._eventLock;
        LastEventTime  = old.LastEventTime;
    }

    /// <summary>Before replaying the events (seeking): forgets the ones that already happened.</summary>
    public void ForgetEvents()
    {
        _setByEvent   = false;
        _eventLock    = 0f;
        LastEventTime = -1f;
    }

    /// <summary>
    /// Call every frame. While a hold is active on the character's strumline (<see cref="Holding"/>), cells 0 and 1 repeat
    /// (whatever the animation is). When it ends, the lap goes on to cell 2 and the rest.
    /// At the end of the last cell a character's <c>loop=true</c> animation goes straight to idle, set by a note or by
    /// an event; <c>loop=false</c> stays on that cell. Other objects repeat or stay.
    /// </summary>
    public void Update(float dt)
    {
        if (_eventLock > 0f) _eventLock -= dt;
        if (_missTintTimer > 0f)
        {
            _missTintTimer -= dt;
            if (_missTintTimer <= 0f)
                _missTintAnim = -1;
        }

        if (_def.Data.Count == 0) return;
        var anim = _def.Data[_currentAnim];
        int fc   = GetFrameCount(_currentAnim);

        float fps = AnimFps(anim);

        if (Holding)
        {
            // One lap lasts what it lasts in FMM at 60 fps, whatever our frame rate: laps of whole frames would
            // drift, and the pose would leave the hold at another moment.
            int cells  = Math.Min(HOLD_LOOP_FRAMES, fc - 1);
            float lap  = HoldLap(fps, cells);
            float time = (fps > 0f ? _currentFrame / fps : 0f) + _holdExtra + dt;
            if (time >= lap - 1e-4f) time = time < 2f * lap ? Math.Max(0f, time - lap) : 0f;
            float last = Math.Max(0f, cells - 0.001f); // the lap may be a bit longer than its cells
            _currentFrame = Math.Min(time * fps, last);
            _holdExtra = fps > 0f ? Math.Max(0f, time - _currentFrame / fps) : 0f;
            _playing = true;
            return;
        }
        _holdExtra = 0f;
        if (_playing) _currentFrame += fps * dt;
        if (!_playing || _currentFrame < fc) return;

        if (!anim.Loop)
        {
            _currentFrame = Math.Max(0, fc - 1);
            _playing = false;
        }
        else if (IsCharacter && _currentAnim != IdleAnim)
            SetAnimation(IdleAnim);
        else
            _currentFrame %= Math.Max(1, fc);
    }

    /// <summary>
    /// Plays the current animation forward by <paramref name="seconds"/> at once, as if that much time had
    /// passed (no hold note). Seeking uses it so an animation set before the new position is where it would
    /// be, not back on frame 0: a finished cutscene stays on its last frame, a loop keeps its phase.
    /// Characters go in small steps until nothing more can change (return to idle).
    /// </summary>
    public void FastForward(float seconds)
    {
        if (_def.Data.Count == 0) return;
        Holding = false;
        int guard = 0;
        while (seconds > 1e-5f)
        {
            bool settled = !IsCharacter || _currentAnim == IdleAnim || !_playing;
            float step = settled || ++guard > 4000 ? seconds : Math.Min(seconds, 1f / 60f);
            Update(step);
            seconds -= step;
        }
    }

    public void Draw(SpriteBatch sb)
    {
        if (!Visible || _def.Data.Count == 0) return;
        DrawCurrent(sb);
    }

    private void DrawCurrent(SpriteBatch sb)
    {
        int   sprType  = (int)_def.Type;
        var   anim     = _def.Data[_currentAnim];
        float sprScale = anim.Scale;
        var   offset   = new Vector2(anim.Offset.X, anim.Offset.Y);
        int   frame    = (int)Math.Max(0, _currentFrame);

        // ── Packed Atlas Mode ────────────────────────────────────────────────
        // Draw from 2D atlas coordinates (supports single and multi-atlas strips)
        if (anim.UsesPackedAtlas && anim.AtlasFrameRects != null)
        {
            if (anim.AtlasFrameRects.Count > 0)
            {
                int clamped = Math.Clamp(frame, 0, anim.AtlasFrameRects.Count - 1);
                var rect    = anim.AtlasFrameRects[clamped];
                int texIdx  = anim.SplitOffset + rect.AtlasIndex;
                if (texIdx >= 0 && texIdx < _textures.Count)
                {
                    DrawAtlasFrame(sb, texIdx, clamped, rect, offset, sprScale);
                }
            }
            return;
        }

        // ── Legacy Chunk/Strip Mode ──────────────────────────────────────────
        // If this anim's strip was split into chunk textures,
        // find the right chunk and x-offset within it
        if (anim.IsSplit)
        {
            if (anim.ChunkFrames > 0)
            {
                // Chunk mode: multiple frames per texture
                int chunk        = frame / anim.ChunkFrames;
                int frameInChunk = frame % anim.ChunkFrames;
                int texIdx       = anim.SplitOffset + chunk;
                if (texIdx < _textures.Count)
                {
                    // Use actual texture width to handle last chunk (may have fewer frames)
                    var chunkTex = _textures[texIdx];
                    int fw = anim.FrameWidth;
                    // Clamp frameInChunk to actual frames in this chunk
                    int framesInChunk = fw > 0 ? chunkTex.Width / fw : 1;
                    frameInChunk = Math.Clamp(frameInChunk, 0, framesInChunk - 1);
                    DrawChunkFrame(sb, texIdx, frameInChunk, offset, sprScale, fw);
                }
            }
            else
            {
                // Legacy per-frame mode
                int texIdx = anim.SplitOffset + Math.Clamp(frame, 0, anim.FrameCount - 1);
                if (texIdx < _textures.Count)
                    DrawSingle(sb, texIdx, offset, sprScale);
            }
            return;
        }

        switch (sprType)
        {
            case 0:
            case 1: DrawStrip(sb, _currentAnim, frame, offset, sprScale); break;
            case 2: DrawStrip(sb, 0,            frame, offset, sprScale); break;
            case 3:
            {
                int fc = GetFrameCount(_currentAnim);
                if (fc <= 1)
                    DrawSingle(sb, _currentAnim, offset, sprScale);
                else
                    DrawStrip(sb, _currentAnim, frame, offset, sprScale);
                break;
            }
        }
    }

    /// <summary>
    /// Draws a fixed object. Fixed objects use normalized position (0..1) converted
    /// to world coordinates before calling, and are drawn with the same camera matrix
    /// as world objects — so this is identical to Draw().
    /// </summary>
    public void DrawFixed(SpriteBatch sb, int screenW, int screenH) => Draw(sb);

    /// <summary>Whether the current animation frame wants bilinear filtering.</summary>
    public bool CurrentBilinear =>
        _def.Data.Count > 0 && _def.Data[_currentAnim].Bilinear;

    // ── Helpers ──────────────────────────────────────────────────────────────

    private float AnimFps(SpriteAnimData anim)
    {
        if (anim.SpdFps) return Math.Clamp(anim.Spd, 0.1f, 240f);  // Clamp literal FPS to reasonable range

        // spd_fps=false: beat-based timing
        // Formula: fps = frameCount / (spd * secondsPerBeat)
        // where secondsPerBeat = 60 / BPM
        // This means:
        // - spd=1 (1 beat): animation completes in 1 beat
        // - spd=2 (2 beats): animation completes in 2 beats (slower)
        // - spd=0.5 (half beat): animation completes in 0.5 beat (faster)
        
        float bpm = Math.Max(1f, Bpm);
        float spd = Math.Clamp(anim.Spd, 0.001f, 100f);  // Clamp to prevent division issues
        int frameCount = GetFrameCount(_currentAnim);
        
        float secondsPerBeat = 60f / bpm;
        float animDurationSeconds = spd * secondsPerBeat;
        float calculatedFps = frameCount / animDurationSeconds;
        
        return Math.Clamp(calculatedFps, 0.1f, 240f);  // Cap at reasonable FPS range
    }

    private void DrawStrip(SpriteBatch sb, int texIndex, int frame,
                           Vector2 offset, float sprScale)
    {
        // Use TextureIndex if set — fixes type=0 sprites with mixed split/non-split anims
        var animData = _def.Data.Count > _currentAnim ? _def.Data[_currentAnim] : null;
        if (animData != null && animData.TextureIndex >= 0)
            texIndex = animData.TextureIndex;

        if (texIndex >= _textures.Count) return;
        var tex = _textures[texIndex];
        if (tex == null || tex.IsDisposed) return;  // Skip if texture is null or disposed

        int fc = GetFrameCount(_currentAnim);
        int fw = fc > 0 ? tex.Width / fc : tex.Width;
        int fh = tex.Height;
        frame  = Math.Clamp(frame, 0, fc - 1);

        var src        = new Rectangle(frame * fw, 0, fw, fh);
        float dc       = _def.Data.Count > _currentAnim && _def.Data[_currentAnim].DownscaleCompensation > 0f
            ? _def.Data[_currentAnim].DownscaleCompensation
            : 1.0f;
        var finalScale = Scale * sprScale * dc;
        var effects    = BuildEffects(ref finalScale);
        float scaledOX = offset.X / dc;
        float scaledOY = offset.Y / dc;

        if (IsFixed)
        {
            float absScaleX = Math.Abs(Scale.X);
            float absScaleY = Math.Abs(Scale.Y);
            
            // When FixedPixelScale is 0, use the same scale as non-fixed objects (Scale * sprScale * dc)
            // Otherwise use FixedPixelScale for camera-independent scaling
            float ps = FixedPixelScale > 0f ? FixedPixelScale : 1f;
            bool useNormalScale = FixedPixelScale == 0f;
            
            float ox = Scale.X < 0 ? (fw - scaledOX) : scaledOX;
            float oy = Scale.Y < 0 ? (fh - scaledOY) : scaledOY;
            var origin = new Vector2(ox, oy);
            
            Vector2 fixedScale;
            if (useNormalScale)
            {
                // Same as non-fixed objects: just Scale * sprScale * dc
                fixedScale = new Vector2(absScaleX * sprScale * dc, absScaleY * sprScale * dc);
            }
            else
            {
                // Use FixedPixelScale for camera-independent rendering
                fixedScale = new Vector2(absScaleX * sprScale * dc * ps, absScaleY * sprScale * dc * ps);
            }
            
            Emit(sb, tex, DrawPosition, src, origin, fixedScale, effects, 0f);
        }
        else
        {
            var absObjScale = new Vector2(Math.Abs(Scale.X), Math.Abs(Scale.Y));
            Vector2 drawPos;
            
            // Always apply offset subtraction (V3 behavior)
            // This is correct when positions use scrollFactor coordinate system
            bool applyOffset = true;
            
            if (applyOffset)
            {
                float effOX = Scale.X < 0 ? (fw - scaledOX) : scaledOX;
                float effOY = Scale.Y < 0 ? (fh - scaledOY) : scaledOY;
                drawPos = DrawPosition - new Vector2(effOX, effOY) * absObjScale * sprScale * dc;
            }
            else
            {
                drawPos = DrawPosition;
            }
            
            // Debug log for offset application (only log first frame)
            if (_currentFrame < 1 && !_offsetLogged)
            {
                string mode = applyOffset ? "OFFSET APPLIED (V3)" : "NO OFFSET";
                Console.WriteLine($"[SpriteOffset] Normal Draw: offset=({offset.X},{offset.Y}), Position=({Position.X},{Position.Y}), drawPos=({drawPos.X},{drawPos.Y}) [{mode}]");
                _offsetLogged = true;
            }
            
            Emit(sb, tex, drawPos, src, Vector2.Zero, finalScale, effects, 0f);
        }
    }

    private void DrawSingle(SpriteBatch sb, int texIndex,
                            Vector2 offset, float sprScale)
    {
        // Use TextureIndex if set — fixes type=0 sprites with mixed split/non-split anims
        var animData = _def.Data.Count > _currentAnim ? _def.Data[_currentAnim] : null;
        if (animData != null && animData.TextureIndex >= 0)
            texIndex = animData.TextureIndex;

        if (texIndex >= _textures.Count) return;
        var tex = _textures[texIndex];
        if (tex == null || tex.IsDisposed) return;  // Skip if texture is null or disposed
        float dc = animData != null && animData.DownscaleCompensation > 0f
            ? animData.DownscaleCompensation
            : 1.0f;
        var finalScale = Scale * sprScale * dc;
        var effects    = BuildEffects(ref finalScale);
        float scaledOX = offset.X / dc;
        float scaledOY = offset.Y / dc;

        if (IsFixed)
        {
            float absScaleX = Math.Abs(Scale.X);
            float absScaleY = Math.Abs(Scale.Y);
            
            // When FixedPixelScale is 0, use the same scale as non-fixed objects (Scale * sprScale * dc)
            // Otherwise use FixedPixelScale for camera-independent scaling
            float ps = FixedPixelScale > 0f ? FixedPixelScale : 1f;
            bool useNormalScale = FixedPixelScale == 0f;
            
            float ox = Scale.X < 0 ? (tex.Width  - scaledOX) : scaledOX;
            float oy = Scale.Y < 0 ? (tex.Height - scaledOY) : scaledOY;
            var origin = new Vector2(ox, oy);
            
            Vector2 fixedScale;
            if (useNormalScale)
            {
                // Same as non-fixed objects: just Scale * sprScale * dc
                fixedScale = new Vector2(absScaleX * sprScale * dc, absScaleY * sprScale * dc);
            }
            else
            {
                // Use FixedPixelScale for camera-independent rendering
                fixedScale = new Vector2(absScaleX * sprScale * dc * ps, absScaleY * sprScale * dc * ps);
            }
            
            Emit(sb, tex, DrawPosition, null, origin, fixedScale, effects, 0f);
        }
        else
        {
            var absObjScale = new Vector2(Math.Abs(Scale.X), Math.Abs(Scale.Y));
            Vector2 drawPos;
            
            // Always apply offset subtraction (V3 behavior)
            // This is correct when positions use scrollFactor coordinate system
            bool applyOffset = true;
            
            if (applyOffset)
            {
                float effOX = Scale.X < 0 ? (tex.Width - scaledOX) : scaledOX;
                float effOY = Scale.Y < 0 ? (tex.Height - scaledOY) : scaledOY;
                drawPos = DrawPosition - new Vector2(effOX, effOY) * absObjScale * sprScale * dc;
            }
            else
            {
                drawPos = DrawPosition;
            }
            
            // Debug log for offset application (only log first frame)
            if (_currentFrame < 1 && !_offsetLogged)
            {
                string mode = applyOffset ? $"OFFSET APPLIED (v{LevelVersion})" : "NO OFFSET";
                Console.WriteLine($"[SpriteOffset] Single Draw: offset=({offset.X},{offset.Y}), Position=({Position.X},{Position.Y}), drawPos=({drawPos.X},{drawPos.Y}) [{mode}]");
                _offsetLogged = true;
            }
            
            Emit(sb, tex, drawPos, null, Vector2.Zero, finalScale, effects, 0f);
        }
    }

    /// <summary>
    /// Draws a specific frame from a chunk texture.
    /// frameInChunk = which frame within the chunk (0-based).
    /// fw = width of a single frame in pixels.
    /// </summary>
    private void DrawChunkFrame(SpriteBatch sb, int texIndex, int frameInChunk,
                                Vector2 offset, float sprScale, int fw)
    {
        if (texIndex >= _textures.Count) return;
        var tex = _textures[texIndex];
        if (tex == null || tex.IsDisposed) return;  // Skip if texture is null or disposed
        int fh  = tex.Height;
        var src = new Rectangle(frameInChunk * fw, 0, fw, fh);

        var finalScale  = Scale * sprScale;
        var effects     = BuildEffects(ref finalScale);
        
        var absObjScale = new Vector2(Math.Abs(Scale.X), Math.Abs(Scale.Y));
        Vector2 drawPos;
        
        // V3: All sprites apply offset with subtraction
        // V4: Only IsCharacter and IsBG apply offset
        bool applyOffset = (LevelVersion < 4.0f) || IsCharacter || IsBG;
        
        if (applyOffset)
        {
            float effOX2 = Scale.X < 0 ? (fw - offset.X) : offset.X;
            float effOY2 = Scale.Y < 0 ? (fh - offset.Y) : offset.Y;
            drawPos = DrawPosition - new Vector2(effOX2, effOY2) * absObjScale * sprScale;
        }
        else
        {
            drawPos = DrawPosition;
        }
        
        // Debug log for offset application (only log first few frames)
        if (_currentFrame < 1 && !_offsetLogged)
        {
            string mode = applyOffset ? $"OFFSET APPLIED (v{LevelVersion})" : "NO OFFSET";
            Console.WriteLine($"[SpriteOffset] Strip Draw: offset=({offset.X},{offset.Y}), Position=({Position.X},{Position.Y}), drawPos=({drawPos.X},{drawPos.Y}) [{mode}]");
            _offsetLogged = true;
        }

        Emit(sb, tex, drawPos, src, Vector2.Zero, finalScale, effects, 0f);
    }

    /// <summary>
    /// Draws a frame from a packed 2D atlas.
    /// Used when sprite was auto-converted from giant horizontal strip.
    /// </summary>
    private void DrawAtlasFrame(SpriteBatch sb, int texIndex, int frame,
                                AtlasPacker.FrameRect frameRect, Vector2 offset, float sprScale)
    {
        if (frameRect.IsEmpty) return; // Completely transparent trimmed frame
        if (texIndex >= _textures.Count) return;
        var tex = _textures[texIndex];
        if (tex == null || tex.IsDisposed) return;

        var src = AtlasPacker.GetFrameSourceRect(frameRect);
        int trimX = frameRect.TrimX;
        int trimY = frameRect.TrimY;
        int trimW = frameRect.Width;
        int trimH = frameRect.Height;

        float dc = _def.Data.Count > _currentAnim && _def.Data[_currentAnim].DownscaleCompensation > 0f
            ? _def.Data[_currentAnim].DownscaleCompensation
            : 1.0f;
        var finalScale = Scale * sprScale * dc;
        var effects = BuildEffects(ref finalScale);

        float scaledOX = offset.X / dc;
        float scaledOY = offset.Y / dc;

        // Exact trimmed anchor offset for both normal and flipped draws:
        // - Unflipped: trimmed top-left shifts right/down by +trimX/+trimY -> subtract (scaledO - trim)
        // - Flipped:   trimmed rect [trim, trim+size] mirrors to [full-(trim+size), full-trim],
        //              so (full - scaledO) - (full - trim - size) = trim + size - scaledO.
        float effOX = Scale.X < 0 ? (trimX + trimW - scaledOX) : (scaledOX - trimX);
        float effOY = Scale.Y < 0 ? (trimY + trimH - scaledOY) : (scaledOY - trimY);

        if (IsFixed)
        {
            // Fixed atlas frame: use FixedPixelScale like other draw methods
            float absScaleX = Math.Abs(Scale.X);
            float absScaleY = Math.Abs(Scale.Y);
            
            // When FixedPixelScale is 0, use the same scale as non-fixed objects (Scale * sprScale * dc)
            // Otherwise use FixedPixelScale for camera-independent scaling
            float ps = FixedPixelScale > 0f ? FixedPixelScale : 1f;
            bool useNormalScale = FixedPixelScale == 0f;
            
            var origin = new Vector2(effOX, effOY);
            
            Vector2 fixedScale = useNormalScale
                ? new Vector2(absScaleX * sprScale * dc, absScaleY * sprScale * dc)
                : new Vector2(absScaleX * sprScale * dc * ps, absScaleY * sprScale * dc * ps);
            
            Emit(sb, tex, DrawPosition, src, origin, fixedScale, effects, 0f);
        }
        else
        {
            // Non-fixed: standard positioning with offset applied in compensated space
            var absObjScale = new Vector2(Math.Abs(Scale.X), Math.Abs(Scale.Y));
            var drawPos = DrawPosition - new Vector2(effOX, effOY) * absObjScale * sprScale * dc;
            
            // Debug log for offset application (only log first few frames)
            if (_currentFrame < 1 && !_offsetLogged)
            {
                Console.WriteLine($"[SpriteOffset] Atlas Draw: offset=({offset.X},{offset.Y}), trim=({trimX},{trimY},{trimW}x{trimH}), effOffset=({effOX},{effOY}), dc={dc:0.###}, Position=({Position.X},{Position.Y}), drawPos=({drawPos.X},{drawPos.Y})");
                _offsetLogged = true;
            }
            
            Emit(sb, tex, drawPos, src, Vector2.Zero, finalScale, effects, 0f);
        }
    }

    // ── Drawn bounds (fork: stage strumlines are placed over the character) ──────────
    /// <summary>
    /// Matrix the scene renderer last drew this sprite with (camera, fixed-world or identity,
    /// without the render-target scale). Turns <see cref="TryGetAnchorBounds"/> into screen space.
    /// </summary>
    public Matrix LastDrawMatrix = Matrix.Identity;

    private bool    _hasDrawRect;
    private Vector2 _drawMin, _drawMax;              // last drawn frame, local (pre-matrix) coords
    private bool    _hasIdleRect;
    private Vector2 _idleMin, _idleMax;              // union of the idle (anim 0) frames, relative to DrawPosition
    private Vector3 _idleKey;                        // Scale + FixedPixelScale the idle union was built with

    private bool    _measuring;                      // MeasureIdleBox: Emit only records, no draw
    private const int IdleMeasureMaxFrames = 64;

    /// <summary>Draws one sprite quad and remembers the rectangle it covered.</summary>
    private void Emit(SpriteBatch sb, Texture2D tex, Vector2 pos, Rectangle? src, Vector2 origin,
                      Vector2 scale, SpriteEffects effects, float depth)
    {
        float w = src?.Width ?? tex.Width;
        float h = src?.Height ?? tex.Height;
        var min = pos - origin * scale;
        var max = min + new Vector2(w, h) * scale;

        if (_measuring)
        {
            // Idle frames are merged into one stable box
            if (!_hasIdleRect) { _idleMin = min - DrawPosition; _idleMax = max - DrawPosition; _hasIdleRect = true; }
            else
            {
                _idleMin = Vector2.Min(_idleMin, min - DrawPosition);
                _idleMax = Vector2.Max(_idleMax, max - DrawPosition);
            }
            return;
        }

        sb.Draw(tex, pos, src, BlendColor, 0f, origin, scale, effects, depth);
        _drawMin = min;
        _drawMax = max;
        _hasDrawRect = true;
    }

    /// <summary>
    /// Builds the idle (anim 0) box from the sprite data by running the draw math over its
    /// frames without drawing. It doesn't depend on the idle having been shown: a character
    /// that appears mid-song singing (or sings non-stop) used to fall back to the current
    /// frame's box, so whatever was placed over it jumped on every animation change.
    /// </summary>
    private void MeasureIdleBox(Vector3 key)
    {
        _idleKey = key;
        _hasIdleRect = false;
        if (_def.Data.Count == 0) return;

        int savedAnim = _currentAnim;
        float savedFrame = _currentFrame;
        bool savedLogged = _offsetLogged;
        _measuring = true;
        try
        {
            _currentAnim = IdleAnim;
            int fc = Math.Max(1, GetFrameCount(IdleAnim));
            int samples = Math.Min(fc, IdleMeasureMaxFrames);
            for (int s = 0; s < samples; s++)
            {
                _currentFrame = samples == fc ? s : (int)((long)s * (fc - 1) / Math.Max(1, samples - 1));
                DrawCurrent(null!);
            }
        }
        catch (Exception)
        {
            _hasIdleRect = false;  // bad sprite data: fall back to the drawn frame
        }
        finally
        {
            _measuring = false;
            _currentAnim = savedAnim;
            _currentFrame = savedFrame;
            _offsetLogged = savedLogged;
        }
    }

    /// <summary>
    /// Box of the character in the sprite's local (pre-<see cref="LastDrawMatrix"/>) coordinates:
    /// the idle frames' box at the current position and scale (whatever animation is playing),
    /// or the last drawn frame if the idle has nothing to measure. False until then.
    /// </summary>
    public bool TryGetAnchorBounds(out Vector2 min, out Vector2 max)
    {
        var key = new Vector3(Scale, FixedPixelScale);
        if (!_hasIdleRect || Vector3.DistanceSquared(key, _idleKey) > 1e-8f)
        {
            MeasureIdleBox(key);
        }
        if (_hasIdleRect)
        {
            min = DrawPosition + _idleMin;
            max = DrawPosition + _idleMax;
            return true;
        }
        min = _drawMin;
        max = _drawMax;
        return _hasDrawRect;
    }

    private static SpriteEffects BuildEffects(ref Vector2 scale)
    {
        var fx = SpriteEffects.None;
        if (scale.X < 0) { fx |= SpriteEffects.FlipHorizontally; scale.X = -scale.X; }
        if (scale.Y < 0) { fx |= SpriteEffects.FlipVertically;   scale.Y = -scale.Y; }
        return fx;
    }

    private int GetFrameCount(int animIndex)
    {
        if (animIndex >= _def.Data.Count) return 1;
        return Math.Max(1, _def.Data[animIndex].FrameCount);
    }
}
