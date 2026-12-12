using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FunkyMakerPlayer;

/// <summary>
/// End-of-song transition (after the results screen, game over → menu, end of an online match):
/// the same FNF-style sticker cover as the loading screen (<see cref="StickerCover"/>).
///
/// Phases:
///   Filling  — stickers are slapped over the screen (the song / results stay visible in the gaps).
///   Full     — everything covered: Game1 switches to the menu now (unseen), then a short hold.
///   Clearing — the stickers peel off, revealing the menu.
///   Done     — Game1 drops the transition.
/// </summary>
public class SongTransition
{
    public enum Phase { Filling, Full, Clearing, Done }
    public Phase CurrentPhase { get; private set; } = Phase.Filling;

    private const float FULL_HOLD = 0.35f;  // how long to stay fully covered

    private readonly Texture2D _pixel;
    private readonly StickerCover _cover;
    private float _fullTimer;
    private int _lastW, _lastH;

    /// <param name="catTex">Unused (kept for the callers); the polaroid comes from <see cref="StickerCover"/>.</param>
    public SongTransition(Texture2D? catTex, Texture2D pixel)
    {
        _pixel = pixel;
        _cover = new StickerCover(pixel.GraphicsDevice, pixel, Game1.FindAssetsRoot());
    }

    public void Start(int sw, int sh)
    {
        _lastW = sw;
        _lastH = sh;
        CurrentPhase = Phase.Filling;
        _fullTimer = 0f;
        _cover.Update(0f, sw, sh); // builds the layout
    }

    public void Update(float dt)
    {
        _cover.Update(dt, _lastW, _lastH);
        switch (CurrentPhase)
        {
            case Phase.Filling:
                if (_cover.Covered)
                {
                    CurrentPhase = Phase.Full;
                    _fullTimer = 0f;
                }
                break;

            case Phase.Full:
                _fullTimer += dt;
                if (_fullTimer >= FULL_HOLD)
                {
                    CurrentPhase = Phase.Clearing;
                    _cover.StartPeel();
                }
                break;

            case Phase.Clearing:
                if (_cover.Gone)
                    CurrentPhase = Phase.Done;
                break;
        }
    }

    public void Draw(SpriteBatch sb, int sw, int sh)
    {
        if (CurrentPhase == Phase.Done || sw <= 0 || sh <= 0) return;
        _lastW = sw;
        _lastH = sh;

        // While covered, fill the small gaps between stickers so the menu swap behind is never seen;
        // the fill goes away as soon as the peel starts.
        float bgAlpha = CurrentPhase == Phase.Full ? 1f
            : CurrentPhase == Phase.Clearing ? Math.Max(0f, 1f - _cover.PeelTimer / 0.12f) : 0f;
        if (bgAlpha > 0f)
            sb.Draw(_pixel, new Rectangle(0, 0, sw, sh), new Color(14, 11, 24) * bgAlpha);

        _cover.Draw(sb, sw, sh, new Vector2(sw / 2f, sh * 0.47f), sh * 0.42f);
    }
}
