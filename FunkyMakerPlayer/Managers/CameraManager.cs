using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoGame.Extended;

namespace FunkyMakerPlayer.Managers;

/// <summary>
/// Manages camera positioning, zoom, and beat-synced effects.
/// Handles both automatic camera following and manual zoom override.
/// </summary>
public class CameraManager
{
    // ── Camera State ──────────────────────────────────────────────────────────
    private float _camScaleOverride = 0f;  // Manual zoom override (0 = use auto)
    private float _camZoom = 1.0f;         // Current zoom level (beat-synced)
    private int   _lastBeat = -1;          // Last beat that triggered zoom
    private Matrix _lastCameraMatrix = Matrix.Identity;
    
    // ── Constants ─────────────────────────────────────────────────────────────
    // Measured in the real FMM 1.12.9: the view is 1% closer on the beat and loses 10% of that each 1/60 s
    private const float ZOOM_BEAT_AMOUNT = 0.01f;
    private const float ZOOM_DECAY_RATE = 6.32f;    // -60 * ln(0.9), per second
    private const float CAM_W = 1920f;              // Camera viewport width
    private const float CAM_H = 1080f;              // Camera viewport height

    // ── Properties ────────────────────────────────────────────────────────────
    public float ScaleOverride
    {
        get => _camScaleOverride;
        set => _camScaleOverride = Math.Clamp(value, 0f, 5f);
    }

    public float CurrentZoom => _camZoom;
    public Matrix LastCameraMatrix => _lastCameraMatrix;
    public bool HasManualOverride => _camScaleOverride > 0f;

    // ── Initialization ────────────────────────────────────────────────────────

    public CameraManager()
    {
        Console.WriteLine("[CameraManager] Initialized");
    }
    
    /// <summary>
    /// Resets camera state (called when loading new level or restarting).
    /// </summary>
    public void Reset(bool quiet = false)
    {
        _camZoom = 1.0f;
        _lastBeat = -1;
        _camScaleOverride = 0f;
        _lastCameraMatrix = Matrix.Identity;

        if (!quiet) Console.WriteLine("[CameraManager] Reset");
    }

    // ── Beat-Synced Zoom ──────────────────────────────────────────────────────

    /// <summary>
    /// Updates camera zoom with beat detection and lerp.
    /// Call this every frame during gameplay.
    /// </summary>
    public void UpdateBeatZoom(int currentBeat, float deltaTime)
    {
        // Trigger beat zoom every 4 beats (every measure)
        if (currentBeat != _lastBeat && currentBeat % 4 == 0)
        {
            _lastBeat = currentBeat;
            _camZoom = 1f + ZOOM_BEAT_AMOUNT;
            return;
        }
        
        _camZoom = 1f + (_camZoom - 1f) * MathF.Exp(-ZOOM_DECAY_RATE * deltaTime);
    }
    
    // ── Manual Zoom Control ───────────────────────────────────────────────────

    /// <summary>
    /// Resets manual zoom override to use automatic camera scale.
    /// </summary>
    public void ResetScaleOverride()
    {
        _camScaleOverride = 0f;
        Console.WriteLine("[CameraManager] Manual zoom reset to auto");
    }

    // ── Camera Matrix Building ────────────────────────────────────────────────

    /// <summary>
    /// Builds the camera transformation matrix for world-space objects.
    /// Applies camera position, scale, shake offsets, and beat-synced zoom.
    /// </summary>
    /// <param name="freeView">Editor overview: no beat zoom and no world limits.</param>
    public Matrix BuildCameraMatrix(int screenWidth, int screenHeight, CameraState camera, bool freeView = false)
    {
        // Manual override ALWAYS takes priority if set (even with camera events)
        float scale = (_camScaleOverride > 0f) ? _camScaleOverride : camera.Scale;

        // Beat zoom, like FMM: always (also with camera events), and a smaller scale = closer
        float finalScale = freeView ? scale : scale / _camZoom;
        // The world limits apply to the view really shown (beat zoom included); the shake goes on top
        var centre = freeView || _camScaleOverride > 0f
            ? new Vector2(camera.X, camera.Y)
            : CameraState.LimitToWorld(camera.X, camera.Y, finalScale, camera.Vertical);

        float pixelScale = Math.Min(
            (float)screenWidth / (camera.ViewWidth * finalScale),
            (float)screenHeight / (camera.ViewHeight * finalScale));

        // Build matrix: translate by camera position (with shake), scale, then center on screen
        var matrix = Matrix.CreateTranslation(-(centre.X + camera.ShakeOffsetX), -(centre.Y + camera.ShakeOffsetY), 0f)
                   * Matrix.CreateScale(pixelScale, pixelScale, 1f)
                   * Matrix.CreateTranslation(screenWidth / 2f, screenHeight / 2f, 0f);

        _lastCameraMatrix = matrix;
        return matrix;
    }

    /// <summary>
    /// Builds a fixed zoom matrix for objects that should zoom with beat
    /// but not follow camera movement.
    /// </summary>
    public Matrix BuildFixedZoomMatrix(int screenWidth, int screenHeight, bool isLandscape)
    {
        float worldW = isLandscape ? 2160f : 1920f;
        float worldH = isLandscape ? 1920f : 2160f;
        float scale = _camScaleOverride > 0f ? _camScaleOverride : 1f;

        float pixelScale = Math.Min(
            (float)screenWidth / (worldW * scale),
            (float)screenHeight / (worldH * scale));

        // Center the world in screen space (fixed position, no camera offset)
        float offsetX = (screenWidth - worldW * pixelScale) * 0.5f;
        float offsetY = (screenHeight - worldH * pixelScale) * 0.5f;

        return Matrix.CreateScale(pixelScale)
             * Matrix.CreateTranslation(offsetX, offsetY, 0);
    }

    /// <summary>
    /// Builds a fixed matrix for objects that don't move with camera.
    /// Uses same pixel scale as camera matrix for consistency.
    /// </summary>
    public Matrix BuildFixedMatrix(int screenWidth, int screenHeight, bool isLandscape, float camScale)
    {
        float worldW = isLandscape ? 2160f : 1920f;
        float worldH = isLandscape ? 1920f : 2160f;
        
        float effectiveScale = _camScaleOverride > 0f ? _camScaleOverride : camScale;

        float pixelScale = Math.Min(
            (float)screenWidth / ((isLandscape ? CAM_W : CAM_H) * effectiveScale),
            (float)screenHeight / ((isLandscape ? CAM_H : CAM_W) * effectiveScale));

        // Pivot around world center (worldW/2, worldH/2) so fixed objects stay centered
        return Matrix.CreateTranslation(-worldW / 2f, -worldH / 2f, 0f)
             * Matrix.CreateScale(pixelScale, pixelScale, 1f)
             * Matrix.CreateTranslation(screenWidth / 2f, screenHeight / 2f, 0f);
    }

    /// <summary>
    /// Gets the current effective camera scale (manual or auto).
    /// </summary>
    public float GetEffectiveScale(CameraState? camera)
    {
        if (_camScaleOverride > 0f)
            return _camScaleOverride;
        
        return camera?.Scale ?? 1f;
    }

    /// <summary>
    /// Gets pixel scale for debug display calculations.
    /// </summary>
    public float GetPixelScale(int screenWidth, int screenHeight, CameraState? camera, bool isLandscape)
    {
        float worldW = isLandscape ? 2160f : 1920f;
        float worldH = isLandscape ? 1920f : 2160f;
        float scale = GetEffectiveScale(camera);

        return Math.Min(
            (float)screenWidth / (worldW * scale),
            (float)screenHeight / (worldH * scale));
    }

    /// <summary>
    /// Checks if camera zoom can be manually overridden.
    /// (Only allowed when no camera events are active)
    /// </summary>
    public bool CanOverrideZoom(bool hasCameraEvents)
    {
        return !hasCameraEvents;
    }
}
