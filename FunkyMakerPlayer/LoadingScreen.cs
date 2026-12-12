using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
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
/// The stickers themselves (layout, polaroid, sounds, shared textures) live in <see cref="StickerCover"/>,
/// which the end-of-song <see cref="SongTransition"/> uses too.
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

    // ── Stickers (shared with the end-of-song transition) ────────────────────
    private readonly StickerCover _cover;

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
        _cover = new StickerCover(gd, pixel, assetsRoot);
    }

    // ── Update ───────────────────────────────────────────────────────────────
    public void Update(float dt, bool loadComplete, bool enterPressed, int sw, int sh, bool startCountdown = false)
    {
        _cover.Update(dt, sw, sh);
        _pulse += dt * 4f;

        switch (CurrentPhase)
        {
            case Phase.Loading:
            {
                _uiAlpha = Math.Min(1f, _uiAlpha + dt * 6f);
                if (_cover.Covered) _covered = true;
                if (loadComplete && _covered)
                    CurrentPhase = Phase.Ready;
                break;
            }

            case Phase.Ready:
            {
                _uiAlpha = Math.Min(1f, _uiAlpha + dt * 6f);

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
                        _cover.StartPeel();
                    }
                }
                else if (enterPressed)
                {
                    CurrentPhase = Phase.Clearing;
                    _cover.StartPeel();
                }
                break;
            }

            case Phase.Clearing:
            {
                _uiAlpha = Math.Max(0f, _uiAlpha - dt * 8f);
                if (_cover.Gone)
                    CurrentPhase = Phase.Done;
                break;
            }
        }
    }

    // ── Draw ─────────────────────────────────────────────────────────────────
    public void Draw(SpriteBatch sb, int sw, int sh)
    {
        if (CurrentPhase == Phase.Done) return;

        // Background: dark while covered, gone as soon as the peeling starts (the scene shows through).
        float bgAlpha = CurrentPhase == Phase.Clearing ? Math.Max(0f, 1f - _cover.PeelTimer / 0.12f) : 1f;
        if (bgAlpha > 0f)
            sb.Draw(_pixel, new Rectangle(0, 0, sw, sh), new Color(14, 11, 24) * bgAlpha);

        // Card geometry first: the polaroid is placed above it.
        var card = MeasureCard(sw, sh);
        float heroH = Math.Clamp(card.Y - sh * 0.12f, sh * 0.2f, sh * 0.42f);
        var heroPos = new Vector2(sw / 2f, card.Y / 2f + sh * 0.015f);
        // Gentle idle motion while loading, a bounce when ready.
        float heroRot = CurrentPhase == Phase.Loading ? MathF.Sin(_cover.Time * 2.6f) * 0.05f : 0f;
        float heroScale = CurrentPhase == Phase.Ready ? 1f + 0.025f * MathF.Sin(_pulse) : 1f;
        _cover.Draw(sb, sw, sh, heroPos, heroH, heroRot, heroScale);

        if (_font != null && _uiAlpha > 0f)
            DrawCard(sb, sw, sh, card);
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
