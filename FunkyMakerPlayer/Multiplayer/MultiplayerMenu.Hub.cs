using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace FunkyMakerPlayer.Multiplayer
{
    /// <summary>
    /// Online hub (fork, 2026-12-23; was a list of CONNECT / LEADERBOARD / SETTINGS / BACK): big tiles for
    /// ROOMS and LEADERBOARDS, three locked "???" tiles for what is coming (online levels, weekly challenge,
    /// marathon: "Coming soon"), your player card on the right and ≡ (the sidebar every online screen
    /// shares, .Sidebar.cs). The server connection starts in the background when the hub opens, so ROOMS
    /// usually opens the room browser at once; leaving the online menu disconnects.
    /// </summary>
    public partial class MultiplayerMenu
    {
        // Hub items: 0 ROOMS, 1 LEADERBOARDS, 2-4 locked, 5 player card, 6 ≡ menu button, 7 EXIT
        private const int HubRooms = 0, HubLeaderboards = 1, HubCard = 5, HubMenuButton = 6, HubExit = 7;
        private int _hubSelection;
        /// <summary>The automatic connection was started for this visit (reset when the online menu is entered again or on Retry).</summary>
        private bool _hubConnectTried;

        private static readonly Color HUB_ROOMS = new Color(28, 160, 142);
        private static readonly Color HUB_LEADERBOARDS = new Color(132, 88, 226);
        private static readonly Color HUB_LOCKED = new Color(44, 46, 68);
        private static readonly Color[] NoteColors =
        {
            new Color(194, 75, 153), new Color(0, 255, 255), new Color(18, 250, 5), new Color(249, 57, 63)
        };


        // ══════════════════════════════════════════════════════════════════
        // Connection
        // ══════════════════════════════════════════════════════════════════

        /// <summary>One background connection attempt per visit to the hub (no screen; failures show as "Offline").</summary>
        private void UpdateHubConnection()
        {
            var net = NetworkManager.Instance;
            if (_hubConnectTried || net.IsConnected || net.IsConnecting) return;
            _hubConnectTried = true;
            Interlocked.Exchange(ref _pendingConnectedSignal, 0);
            Interlocked.Exchange(ref _pendingConnectionError, null);
            Console.WriteLine("[Multiplayer] Hub: connecting in the background");
            StartConnection();
        }

        /// <summary>ROOMS: the room browser when connected, else the "Connecting" screen (it retries).</summary>
        private void OpenRoomsFromHub()
        {
            if (NetworkManager.Instance.IsConnected) OpenRoomBrowser();
            else ConnectToServer();
        }

        /// <summary>Leaves the online menu: the connection ends with it.</summary>
        private void ExitOnline()
        {
            NetworkManager.Instance.EnableAutoReconnect(false);
            if (NetworkManager.Instance.IsConnected || NetworkManager.Instance.IsConnecting)
                NetworkManager.Instance.Disconnect();
            _sidebarOpen = false;
            _wantsExit = true;
        }

        // ══════════════════════════════════════════════════════════════════
        // Input
        // ══════════════════════════════════════════════════════════════════

        private void UpdateMainMenu(KeyboardState kb, MouseState mouse, float dt)
        {
            UpdateHubConnection();
            if (_inputCooldown > 0f) return;

            string? hover = HoverHit();
            if (_mouseMovedThisFrame && hover != null && hover.StartsWith("hub:") && int.TryParse(hover[4..], out int hv))
                _hubSelection = hv;

            int next = -1;
            if (IsKeyPressed(kb, Keys.Left)) next = HubNeighbour(_hubSelection, 0);
            else if (IsKeyPressed(kb, Keys.Right)) next = HubNeighbour(_hubSelection, 1);
            else if (IsKeyPressed(kb, Keys.Up)) next = HubNeighbour(_hubSelection, 2);
            else if (IsKeyPressed(kb, Keys.Down)) next = HubNeighbour(_hubSelection, 3);
            if (next >= 0)
            {
                _hubSelection = next;
                _inputCooldown = INPUT_COOLDOWN_TIME;
                return;
            }

            if (IsKeyPressed(kb, Keys.Enter) || IsKeyPressed(kb, Keys.Space))
            {
                ActivateHub(_hubSelection);
                return;
            }

            string? clicked = ClickedHit(mouse);
            if (clicked == "login" || clicked == "hub-login") { OpenLoginDialog(); return; }
            if (clicked == "hub-retry")
            {
                _hubConnectTried = false; // UpdateHubConnection tries again next frame
                _inputCooldown = INPUT_COOLDOWN_TIME;
                return;
            }
            if (clicked != null && clicked.StartsWith("hub:") && int.TryParse(clicked[4..], out int ci))
            {
                _hubSelection = ci;
                ActivateHub(ci);
                return;
            }

            if (IsKeyPressed(kb, Keys.Escape)) ExitOnline();
        }

        /// <summary>Arrow-key neighbour of a hub item (dir: 0 left, 1 right, 2 up, 3 down); -1 = none.</summary>
        private static int HubNeighbour(int item, int dir) => (item, dir) switch
        {
            (0, 1) => 1, (0, 2) => HubExit, (0, 3) => 2,
            (1, 0) => 0, (1, 1) => HubCard, (1, 2) => HubMenuButton, (1, 3) => 3,
            (2, 1) => 3, (2, 2) => 0, (2, 3) => 4,
            (3, 0) => 2, (3, 1) => HubCard, (3, 2) => 1, (3, 3) => 4,
            (4, 1) => HubCard, (4, 2) => 2,
            (HubCard, 0) => 1, (HubCard, 2) => HubMenuButton,
            (HubExit, 1) => HubMenuButton, (HubExit, 3) => 0,
            (HubMenuButton, 0) => HubExit, (HubMenuButton, 3) => HubCard,
            _ => -1,
        };

        private void ActivateHub(int item)
        {
            _inputCooldown = INPUT_COOLDOWN_TIME;
            switch (item)
            {
                case HubRooms: OpenRoomsFromHub(); break;
                case HubLeaderboards: OpenLeaderboard(); break;
                case 2: case 3: case 4: ShowInfo("Coming soon", 2.5f); break;
                case HubCard:
                    if (MultiplayerSettings.Instance.IsLoggedIn) OpenOwnProfile();
                    else OpenLoginDialog();
                    break;
                case HubMenuButton: OpenSidebar(); break;
                case HubExit: ExitOnline(); break;
            }
        }

        // ══════════════════════════════════════════════════════════════════
        // Draw
        // ══════════════════════════════════════════════════════════════════

        private void DrawMainMenuModern(SpriteBatch sb, SpriteFont font, Texture2D pixel, int sw, int sh)
        {
            _clickableAreas.Clear();
            float s = GetUiScale(sw, sh);
            DrawHubNotes(sb, pixel, sw, sh, s);

            int margin = Px(28, s, 12);
            // EXIT where BACK is on the other screens, your name chip next to it
            var exit = DrawHubExitButton(sb, font, pixel, margin, sw, s);
            DrawPlayerIdentityChip(sb, font, pixel, exit.Right + Px(14, s, 8), exit.Y + (exit.Height - Px(38, s, 28)) / 2, s);

            // ≡ (top right, the shared top bar; the hub draws its own EXIT)
            int barBottom = DrawTopBar(sb, font, pixel, sw, s, null, _hubSelection == HubMenuButton && !_sidebarOpen);

            int footerY = DrawFooterBar(sb, font, pixel, sw, sh, s,
                FunkyMakerPlayer.UI.PointerInput.IsTouch
                    ? "Tap a tile or your card  |  Back gesture: return"
                    : "ARROWS or MOUSE: Navigate  |  ENTER or CLICK: Select  |  ESC: Back");

            // Player card on the right, tiles in the rest
            int top = barBottom + Px(26, s, 14);
            int bottom = footerY - Px(22, s, 12);
            int cardW = ClampUi(Px(230, s), 150, sw / 4);
            int cardX = sw - margin - cardW;

            int areaL = margin, areaR = cardX - Px(34, s, 16);
            int gridW = Math.Min(areaR - areaL, Px(860, s));
            int gridX = areaL + (areaR - areaL - gridW) / 2;
            int gap = Px(24, s, 12);
            int colW = (gridW - gap) / 2;

            int titleF = FontPx(46, s, 26, 72);
            Vector2 titleSz = MeasureText(font, "ONLINE", titleF);
            int statusF = FontPx(14, s, 11, 20);
            int titleBand = (int)titleSz.Y + (int)MeasureText(font, "Ag", statusF).Y + Px(26, s, 14);
            int availH = bottom - top;
            int tileH = ClampUi((int)((availH - titleBand - gap * 2) / 2.7f), Px(64, s, 48), Px(138, s));
            int wideH = (int)(tileH * 0.7f);
            int blockH = tileH * 2 + titleBand + wideH + gap * 2;
            int y0 = top + Math.Max(0, (availH - blockH) / 2);

            DrawHubTile(sb, font, pixel, s, 0, new Rectangle(gridX, y0, colW, tileH), "ROOMS", "Play with others in real time", 6, HUB_ROOMS);
            DrawHubTile(sb, font, pixel, s, 1, new Rectangle(gridX + colW + gap, y0, colW, tileH), "LEADERBOARDS", "Top players & recent matches", 1, HUB_LEADERBOARDS);

            // Title band between the rows, with the connection status under it
            int titleY = y0 + tileH + Px(10, s, 6);
            float tcx = gridX + gridW / 2f;
            DrawText(sb, font, "ONLINE", new Vector2(tcx - titleSz.X / 2f + 3, titleY + 3), new Color(255, 68, 136) * (0.25f * _fadeAlpha), titleF);
            DrawText(sb, font, "ONLINE", new Vector2(tcx - titleSz.X / 2f, titleY), Color.White * _fadeAlpha, titleF, shadow: true);
            DrawHubStatus(sb, font, pixel, s, tcx, titleY + (int)titleSz.Y + Px(4, s, 2), statusF);

            int y1 = y0 + tileH + titleBand;
            // Player card: from the first row of tiles to the end of the second
            DrawHubPlayerCard(sb, font, pixel, s, new Rectangle(cardX, y0, cardW, y1 + tileH - y0), _hubSelection == HubCard);
            DrawHubTile(sb, font, pixel, s, 2, new Rectangle(gridX, y1, colW, tileH), null, null, 4, HUB_LOCKED);
            DrawHubTile(sb, font, pixel, s, 3, new Rectangle(gridX + colW + gap, y1, colW, tileH), null, null, 4, HUB_LOCKED);
            int wideW = (int)(gridW * 0.62f);
            DrawHubTile(sb, font, pixel, s, 4, new Rectangle(gridX + (gridW - wideW) / 2, y1 + tileH + gap, wideW, wideH), null, null, 4, HUB_LOCKED);

        }

        /// <summary>Red EXIT button (top left): leaves the online menu, like ESC and the sidebar's EXIT ONLINE.</summary>
        private Rectangle DrawHubExitButton(SpriteBatch sb, SpriteFont font, Texture2D pixel, int x, int sw, float s)
        {
            string label = "<  EXIT";
            int f = FontPx(16, s, 12, 23);
            Vector2 sz = MeasureText(font, label, f);
            var bar = MenuButtonRect(sw, s);
            var r = new Rectangle(x, bar.Y, Math.Max(Px(120, s), (int)sz.X + Px(32, s)), bar.Height);
            bool selected = _hubSelection == HubExit && !_sidebarOpen;
            bool lit = selected || (r.Contains(_lastMousePos) && !_sidebarOpen);
            DrawPanel(sb, pixel, r.X, r.Y, r.Width, r.Height, Color.Lerp(BG_MEDIUM, ACCENT_ERROR, lit ? 0.75f : 0.45f),
                selected ? Color.White : ACCENT_ERROR, lit ? 2 : 1);
            DrawText(sb, font, label, new Vector2(r.X + (r.Width - sz.X) / 2f, r.Y + (r.Height - sz.Y) / 2f), Color.White * _fadeAlpha, f);
            Hit($"hub:{HubExit}", r);
            return r;
        }

        /// <summary>Notes drifting up behind the hub, in the four arrow colours.</summary>
        private void DrawHubNotes(SpriteBatch sb, Texture2D pixel, int sw, int sh, float s)
        {
            const int count = 22;
            for (int i = 0; i < count; i++)
            {
                // Fixed pseudo-random lane, speed, size and phase per note
                float rx = (i * 0.618034f) % 1f;
                float speed = 14f + (i * 37 % 23);
                float size = Px(10 + (i * 13 % 14), s, 6);
                float cycle = sh + size * 4;
                float y = sh + size * 2 - ((_searchTimer * speed * s + i * 97f) % cycle);
                float x = rx * sw + MathF.Sin(_searchTimer * 0.6f + i) * Px(18, s);
                var c = NoteColors[i % 4] * (0.10f * _fadeAlpha);
                sb.Draw(pixel, new Vector2(x, y), null, c, MathF.PI / 4f + MathF.Sin(_searchTimer * 0.4f + i) * 0.3f,
                    new Vector2(0.5f, 0.5f), new Vector2(size, size), SpriteEffects.None, 0f);
            }
        }

        private void DrawHubTile(SpriteBatch sb, SpriteFont font, Texture2D pixel, float s, int index, Rectangle r,
            string? title, string? subtitle, int iconKind, Color color)
        {
            bool locked = title == null;
            bool selected = _hubSelection == index && !_sidebarOpen && _profile == null;
            bool hovered = r.Contains(_lastMousePos) && !_sidebarOpen && _profile == null;
            int lift = selected || hovered ? Px(3, s, 2) : 0;
            var body = new Rectangle(r.X, r.Y - lift, r.Width, r.Height);
            int depth = Px(5, s, 3);

            // Body with a darker base under it (a slight 3D press), a highlight band on top
            Color baseCol = Color.Lerp(color, Color.Black, 0.45f);
            sb.Draw(pixel, new Rectangle(body.X + 3, body.Y + depth + 5, body.Width, body.Height), Color.Black * (0.3f * _fadeAlpha));
            sb.Draw(pixel, new Rectangle(body.X, body.Y + depth, body.Width, body.Height), baseCol * _fadeAlpha);
            Color face = selected || hovered ? Color.Lerp(color, Color.White, locked ? 0.06f : 0.12f) : color;
            sb.Draw(pixel, body, face * _fadeAlpha);
            sb.Draw(pixel, new Rectangle(body.X, body.Y, body.Width, Math.Max(2, body.Height / 9)), Color.White * (0.07f * _fadeAlpha));
            if (selected)
            {
                float pulse = MathF.Sin(_pulseTimer * 1.4f) * 0.2f + 0.8f;
                DrawBorder(sb, pixel, body.X - 3, body.Y - 3, body.Width + 6, body.Height + 6, Color.White * (pulse * _fadeAlpha), 3);
            }

            // Icon above the title, both centred
            Color ink = locked ? TEXT_DISABLED : Color.White;
            int titleF = FontPx(locked ? 30 : 26, s, 16, 40);
            string shown = title ?? "???";
            Vector2 tSz = MeasureText(font, shown, titleF);
            int subF = FontPx(13, s, 10, 18);
            bool showSub = !string.IsNullOrEmpty(subtitle) && body.Height > Px(96, s);
            float subH = showSub ? MeasureText(font, subtitle!, subF).Y + Px(2, s) : 0f;
            int icon = ClampUi((int)(body.Height * 0.34f), 18, Px(48, s));
            float blockH = icon + Px(6, s) + tSz.Y + subH;
            float yy = body.Y + (body.Height - blockH) / 2f;
            DrawMenuIcon(sb, pixel, body.X + body.Width / 2, (int)(yy + icon / 2f), icon, iconKind, ink * 0.95f);
            yy += icon + Px(6, s);
            DrawText(sb, font, shown, new Vector2(body.X + (body.Width - tSz.X) / 2f, yy), ink * _fadeAlpha, titleF, shadow: !locked);
            if (showSub)
            {
                string sub = TruncateToWidth(font, subtitle!, body.Width - Px(24, s), subF);
                Vector2 sSz = MeasureText(font, sub, subF);
                DrawText(sb, font, sub, new Vector2(body.X + (body.Width - sSz.X) / 2f, yy + tSz.Y + Px(2, s)), Color.White * (0.82f * _fadeAlpha), subF);
            }

            Hit($"hub:{index}", new Rectangle(r.X, r.Y - lift, r.Width, r.Height + depth));
        }

        private void DrawHubStatus(SpriteBatch sb, SpriteFont font, Texture2D pixel, float s, float cx, int y, int f)
        {
            var net = NetworkManager.Instance;
            string text;
            Color col;
            bool retry = false;
            if (net.IsConnected) { text = "Connected"; col = ACCENT_SUCCESS; }
            else if (net.IsConnecting || !_hubConnectTried) { text = "Connecting" + new string('.', (int)(_searchTimer * 2.5f) % 4); col = ACCENT_WARNING; }
            else { text = FunkyMakerPlayer.UI.PointerInput.IsTouch ? "Offline  ·  Tap to retry" : "Offline  ·  Click to retry"; col = ACCENT_ERROR; retry = true; }

            Vector2 sz = MeasureText(font, "Connecting...", f);
            Vector2 tsz = MeasureText(font, text, f);
            float w = Math.Max(sz.X, tsz.X);
            int dot = Px(7, s, 5);
            float x = cx - (w + dot + Px(8, s)) / 2f;
            var r = new Rectangle((int)x - Px(8, s), y - Px(3, s), (int)(w + dot + Px(24, s)), (int)tsz.Y + Px(6, s));
            bool hovered = retry && r.Contains(_lastMousePos);
            if (retry)
            {
                sb.Draw(pixel, r, (hovered ? ACCENT_ERROR * 0.22f : Color.Black * 0.25f) * _fadeAlpha);
                Hit("hub-retry", r);
            }
            sb.Draw(pixel, new Rectangle((int)x, y + (int)(tsz.Y - dot) / 2, dot, dot), col * _fadeAlpha);
            DrawText(sb, font, text, new Vector2(x + dot + Px(8, s), y), (hovered ? Color.White : col) * _fadeAlpha, f);
        }

        /// <summary>Right-hand card: your picture, name, rank and record (guests: a Discord login button).</summary>
        private void DrawHubPlayerCard(SpriteBatch sb, SpriteFont font, Texture2D pixel, float s, Rectangle r, bool selected)
        {
            var settings = MultiplayerSettings.Instance;
            bool loggedIn = settings.IsLoggedIn;
            bool hovered = r.Contains(_lastMousePos) && !_sidebarOpen && _profile == null;
            Color myColor = settings.GetPlayerColor();
            DrawPanel(sb, pixel, r.X, r.Y, r.Width, r.Height, hovered || selected ? BG_LIGHT : BG_MEDIUM,
                selected ? Color.White : hovered ? ACCENT_WARNING : myColor * 0.7f, selected ? 2 : 1);
            Hit(loggedIn ? "hub:5" : "hub-login", r);

            int pad = Px(14, s, 8);
            int headF = FontPx(14, s, 11, 20);
            int headH = (int)MeasureText(font, "PROFILE", headF).Y + Px(10, s);
            sb.Draw(pixel, new Rectangle(r.X, r.Y, r.Width, headH), myColor * (0.28f * _fadeAlpha));
            DrawCenteredTextInPanel(sb, font, "PROFILE", r.X, r.Y + Px(5, s), r.Width, Color.White, headF);

            string name = loggedIn ? (string.IsNullOrWhiteSpace(settings.AccountName) ? settings.Username : settings.AccountName) : "Guest";
            int avatar = ClampUi(Math.Min(r.Width - pad * 4, (int)(r.Height * 0.36f)), 40, Px(130, s));
            int ay = r.Y + headH + Px(14, s);
            DrawAvatar(sb, font, loggedIn ? settings.AccountAvatar : "", new Rectangle(r.X + (r.Width - avatar) / 2, ay, avatar, avatar), settings.PlayerColorHue, name, _fadeAlpha);

            int nameF = FontPx(18, s, 12, 26);
            string shownName = TruncateToWidth(font, name, r.Width - pad * 2, nameF);
            int ny = ay + avatar + Px(10, s);
            DrawCenteredTextInPanel(sb, font, shownName, r.X, ny, r.Width, loggedIn ? NameColor(settings.PlayerColorHue) : TEXT_SECONDARY, nameF, shadow: true);
            int y = ny + (int)MeasureText(font, "Ag", nameF).Y + Px(10, s);

            int lineF = FontPx(13, s, 10, 18);
            int lineH = (int)MeasureText(font, "Ag", lineF).Y + Px(4, s);
            if (!loggedIn)
            {
                DrawCenteredTextInPanel(sb, font, "Log in with Discord", r.X, y, r.Width, ACCENT_WARNING, lineF);
                DrawCenteredTextInPanel(sb, font, "to play and rank up", r.X, y + lineH, r.Width, TEXT_DISABLED, lineF);
                return;
            }
            var stats = LeaderboardManager.Instance.GetPlayerStats(settings.AccountId);
            if (stats == null)
            {
                DrawCenteredTextInPanel(sb, font, "No matches yet", r.X, y, r.Width, TEXT_DISABLED, lineF);
                return;
            }
            int pillF = FontPx(12, s, 10, 17);
            int pillH = Px(24, s, 18);
            string rank = stats.Rank > 0 ? $"#{stats.Rank}" : "-";
            string elo = $"ELO {stats.EloRating}";
            int rw = (int)MeasureText(font, rank, pillF).X + Px(16, s);
            int ew = (int)MeasureText(font, elo, pillF).X + Px(16, s);
            int px = r.X + (r.Width - rw - ew - Px(6, s)) / 2;
            DrawPillBadge(sb, font, pixel, px, y, pillH, rank, RankColor(stats.Rank), pillF, Px(8, s), filledStrong: true);
            DrawPillBadge(sb, font, pixel, px + rw + Px(6, s), y, pillH, elo, ACCENT_SECONDARY, pillF, Px(8, s), filledStrong: true);
            y += pillH + Px(10, s);
            if (y + lineH <= r.Bottom - pad)
                DrawCenteredTextInPanel(sb, font, $"{stats.Wins}W  {stats.Draws}D  {stats.Losses}L", r.X, y, r.Width, TEXT_SECONDARY, lineF);
            y += lineH;
            if (y + lineH <= r.Bottom - pad)
                DrawCenteredTextInPanel(sb, font, $"Win rate {stats.WinRate:F1}%", r.X, y, r.Width, TEXT_DISABLED, lineF);
        }

        private static Color RankColor(int rank) => rank switch
        {
            1 => new Color(255, 215, 0),
            2 => new Color(205, 212, 224),
            3 => new Color(218, 138, 65),
            _ => new Color(185, 190, 212),
        };
    }
}
