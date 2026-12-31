using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using FunkyMakerPlayer.Managers;

namespace FunkyMakerPlayer.Multiplayer
{
    /// <summary>
    /// The top bar every online screen shares (fork, 2026-12-23) and the sidebar its ≡ button opens.
    /// Top bar: BACK on the left (the hub has a red EXIT and your name chip there), the screen's title in
    /// the middle, ≡ on the right, always the same size in the same place. Sidebar (slides in from the
    /// right): you (picture, name, status), MY PROFILE or LOG IN, ONLINE SETTINGS, GAME SETTINGS,
    /// LEAVE ROOM while in a room, EXIT ONLINE, and the connection (ping) at the bottom.
    /// </summary>
    public partial class MultiplayerMenu : IOnlineSettingsHost
    {
        private Rectangle _menuButtonRect = Rectangle.Empty;
        private bool _sidebarOpen;
        private int _sidebarSelection;
        private float _sidebarAnim;   // 0 = closed, 1 = open (slide)

        /// <summary>Which settings the online menu asked Game1 to open: true = online, false = the game's.</summary>
        public bool? SettingsRequest { get; private set; }
        /// <summary>Tab to open the requested settings on (dev harness; 0 otherwise).</summary>
        public int SettingsRequestTab { get; private set; }
        public void ConsumeSettingsRequest() { SettingsRequest = null; SettingsRequestTab = 0; }

        private readonly record struct SidebarItem(string Key, string Label, string Sub, Color Accent);

        private bool InRoomScreen => Room.State != null && _state is MenuState.WaitingRoom or MenuState.RoomSettings;

        private List<SidebarItem> SidebarItems()
        {
            var items = new List<SidebarItem>();
            if (MultiplayerSettings.Instance.IsLoggedIn)
                items.Add(new("profile", "MY PROFILE", "Rank, stats and recent matches", ACCENT_WARNING));
            else
                items.Add(new("login", "LOG IN WITH DISCORD", "To create and join rooms", ACCENT_WARNING));
            items.Add(new("online-settings", "ONLINE SETTINGS", "Account, matches, connection", ACCENT_PRIMARY));
            items.Add(new("game-settings", "GAME SETTINGS", "Gameplay, HUD, audio, video, controls", ACCENT_PRIMARY));
            if (InRoomScreen)
                items.Add(new("leave-room", "LEAVE ROOM", "Back to the room list", ACCENT_SECONDARY));
            items.Add(new("exit", "EXIT ONLINE", "Back to the main menu", ACCENT_ERROR));
            return items;
        }

        // ── IOnlineSettingsHost ───────────────────────────────────────────────

        void IOnlineSettingsHost.OpenLogin() => OpenLoginDialog();

        void IOnlineSettingsHost.ApplyOnlineSettings(bool profile) => ApplyOnlineSettings(profile);

        /// <summary>Saves the online settings and applies them here (ping indicator, name; profile → server).</summary>
        private void ApplyOnlineSettings(bool profile)
        {
            var settings = MultiplayerSettings.Instance;
            settings.Save();
            _connectionIndicator.Mode = settings.InterfaceMode == MultiplayerSettings.UIMode.Compact
                ? UI.ConnectionIndicator.DisplayMode.Compact
                : UI.ConnectionIndicator.DisplayMode.Detailed;
            _connectionIndicator.Position = (UI.ConnectionIndicator.IndicatorPosition)(int)settings.ConnectionIndicatorPosition;
            _username = settings.Username;
            if (profile && NetworkManager.Instance.IsConnected)
                ResendProfile();
        }

        // ── Top bar ───────────────────────────────────────────────────────────

        private static Rectangle MenuButtonRect(int sw, float s)
        {
            int margin = Px(28, s, 12);
            int size = Px(46, s, 34);
            return new Rectangle(sw - margin - size, Px(16, s, 8), size, size);
        }

        /// <summary>
        /// The shared top bar: BACK on the left (when <paramref name="backLabel"/> is given) and ≡ on the
        /// right. Returns the bar's bottom.
        /// </summary>
        private int DrawTopBar(SpriteBatch sb, SpriteFont font, Texture2D pixel, int sw, float s, string? backLabel, bool menuSelected = false)
        {
            if (backLabel != null) DrawBackButton(sb, font, pixel, sw, s, backLabel);
            DrawMenuButton(sb, pixel, sw, s, menuSelected);
            return _menuButtonRect.Bottom;
        }

        private void DrawMenuButton(SpriteBatch sb, Texture2D pixel, int sw, float s, bool selected)
        {
            var r = _menuButtonRect = MenuButtonRect(sw, s);
            bool hovered = r.Contains(_lastMousePos) && !_sidebarOpen;
            bool lit = hovered || selected || _sidebarOpen;
            DrawPanel(sb, pixel, r.X, r.Y, r.Width, r.Height, lit ? BG_LIGHT : BG_MEDIUM,
                selected ? Color.White : hovered || _sidebarOpen ? ACCENT_PRIMARY : BORDER_SUBTLE, selected ? 2 : 1);
            int lw = r.Width / 2, lh = Math.Max(2, r.Height / 12), lx = r.X + (r.Width - lw) / 2;
            for (int i = -1; i <= 1; i++)
                sb.Draw(pixel, new Rectangle(lx, r.Center.Y + i * lh * 3 - lh / 2, lw, lh), (lit ? Color.White : TEXT_SECONDARY) * _fadeAlpha);
            Hit("menu", r);
        }

        // ── Sidebar: input ────────────────────────────────────────────────────

        private void OpenSidebar()
        {
            _sidebarOpen = true;
            _sidebarSelection = 0;
            _inputCooldown = INPUT_COOLDOWN_TIME;
        }

        private void CloseSidebar()
        {
            _sidebarOpen = false;
            _inputCooldown = INPUT_COOLDOWN_TIME;
        }

        /// <summary>The sidebar takes all input while it is open.</summary>
        private void UpdateSidebar(KeyboardState kb, MouseState mouse, float dt)
        {
            var items = SidebarItems();
            _sidebarSelection = Math.Clamp(_sidebarSelection, 0, items.Count - 1);

            string? hover = HoverHit();
            if (_mouseMovedThisFrame && hover != null && hover.StartsWith("side:") && int.TryParse(hover[5..], out int hv))
                _sidebarSelection = hv;
            if (_inputCooldown > 0f) return;

            if (IsKeyPressed(kb, Keys.Down)) _sidebarSelection = (_sidebarSelection + 1) % items.Count;
            if (IsKeyPressed(kb, Keys.Up)) _sidebarSelection = (_sidebarSelection - 1 + items.Count) % items.Count;

            string? clicked = ClickedHit(mouse);
            int pick = -1;
            if (IsKeyPressed(kb, Keys.Enter) || IsKeyPressed(kb, Keys.Space)) pick = _sidebarSelection;
            else if (clicked != null && clicked.StartsWith("side:") && int.TryParse(clicked[5..], out int ci)) pick = ci;
            else if (IsKeyPressed(kb, Keys.Escape) || clicked == "menu" ||
                     (IsLeftClickReleased(mouse) && clicked != "side-panel"))
            {
                CloseSidebar();
                return;
            }
            if (pick < 0 || pick >= items.Count) return;

            CloseSidebar();
            switch (items[pick].Key)
            {
                case "profile": OpenOwnProfile(); break;
                case "login": OpenLoginDialog(); break;
                case "online-settings": SettingsRequest = true; break;
                case "game-settings": SettingsRequest = false; break;
                case "leave-room":
                    Room.LeaveRoom();
                    OpenRoomBrowser();
                    break;
                case "exit": ExitOnline(); break;
            }
        }

        // ── Sidebar: drawing ──────────────────────────────────────────────────

        /// <summary>Slides in / out with <see cref="_sidebarAnim"/> (advanced in UpdateCore).</summary>
        private void DrawSidebar(SpriteBatch sb, SpriteFont font, Texture2D pixel, int sw, int sh)
        {
            if (_sidebarAnim <= 0f) return;
            float ease = 1f - (1f - _sidebarAnim) * (1f - _sidebarAnim);
            float s = GetUiScale(sw, sh);

            sb.Draw(pixel, new Rectangle(0, 0, sw, sh), Color.Black * (0.55f * ease * _fadeAlpha));
            int w = ClampUi(Px(340, s), 240, sw - Px(40, s));
            int x = sw - (int)(w * ease);
            var panel = new Rectangle(x, 0, w, sh);
            sb.Draw(pixel, panel, new Color(16, 17, 30) * _fadeAlpha);
            sb.Draw(pixel, new Rectangle(x, 0, Px(3, s, 2), sh), ACCENT_PRIMARY * (0.8f * _fadeAlpha));
            if (_sidebarOpen) Hit("side-panel", panel);

            int pad = Px(20, s, 12);

            // You: picture, name and status
            var settings = MultiplayerSettings.Instance;
            bool loggedIn = settings.IsLoggedIn;
            string name = loggedIn ? (string.IsNullOrWhiteSpace(settings.AccountName) ? settings.Username : settings.AccountName) : "Guest";
            int av = Px(54, s, 38);
            int top = Px(22, s, 12);
            DrawAvatar(sb, font, loggedIn ? settings.AccountAvatar : "", new Rectangle(x + pad, top, av, av), settings.PlayerColorHue, name, _fadeAlpha);
            int nameF = FontPx(19, s, 13, 28);
            int subF = FontPx(13, s, 11, 18);
            float tx = x + pad + av + Px(14, s);
            float tw = x + w - pad - tx;
            string shown = TruncateToWidth(font, name, tw, nameF);
            Vector2 nsz = MeasureText(font, shown, nameF);
            float ny = top + (av - nsz.Y - MeasureText(font, "Ag", subF).Y - Px(4, s)) / 2f;
            DrawText(sb, font, shown, new Vector2(tx, ny), (loggedIn ? NameColor(settings.PlayerColorHue) : TEXT_SECONDARY) * _fadeAlpha, nameF);
            string status = loggedIn ? "Discord account" : "Not logged in";
            DrawText(sb, font, status, new Vector2(tx, ny + nsz.Y + Px(4, s)), TEXT_DISABLED * _fadeAlpha, subF);

            int y = top + av + Px(20, s, 12);
            sb.Draw(pixel, new Rectangle(x + pad, y, w - pad * 2, 1), Color.White * (0.08f * _fadeAlpha));
            y += Px(12, s, 8);

            // Items
            var items = SidebarItems();
            int itemH = Px(58, s, 44);
            int labelF = FontPx(16, s, 12, 23);
            int itemSubF = FontPx(12, s, 10, 17);
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (it.Key is "leave-room" or "exit")
                {
                    // the ones that take you somewhere else sit apart
                    if (i == 0 || items[i - 1].Key is not ("leave-room" or "exit"))
                    {
                        y += Px(8, s, 4);
                        sb.Draw(pixel, new Rectangle(x + pad, y, w - pad * 2, 1), Color.White * (0.08f * _fadeAlpha));
                        y += Px(8, s, 4);
                    }
                }
                var r = new Rectangle(x + Px(10, s, 6), y, w - Px(20, s, 12), itemH);
                bool sel = _sidebarOpen && i == _sidebarSelection;
                if (sel)
                {
                    sb.Draw(pixel, r, it.Accent * (0.16f * _fadeAlpha));
                    sb.Draw(pixel, new Rectangle(r.X, r.Y, Px(4, s, 3), r.Height), it.Accent * _fadeAlpha);
                }
                Vector2 lsz = MeasureText(font, it.Label, labelF);
                Vector2 ssz = MeasureText(font, it.Sub, itemSubF);
                float ly = r.Y + (r.Height - lsz.Y - ssz.Y - Px(2, s)) / 2f;
                float lx = r.X + Px(16, s, 10);
                DrawText(sb, font, it.Label, new Vector2(lx, ly), (sel ? Color.White : it.Accent) * _fadeAlpha, labelF);
                DrawText(sb, font, TruncateToWidth(font, it.Sub, r.Right - lx - Px(8, s), itemSubF),
                    new Vector2(lx, ly + lsz.Y + Px(2, s)), TEXT_SECONDARY * ((sel ? 0.95f : 0.7f) * _fadeAlpha), itemSubF);
                if (_sidebarOpen) Hit($"side:{i}", r);
                y += itemH + Px(4, s, 2);
            }

            // Connection at the bottom
            var net = NetworkManager.Instance;
            bool connected = net.IsConnected;
            string conn = connected
                ? (net.HasMeasuredPing ? $"Connected  ·  {net.Ping} ms" : "Connected")
                : _state == MenuState.Connecting ? "Connecting..." : "Offline";
            Color connCol = connected ? (net.HasMeasuredPing && net.Ping > 200 ? ACCENT_WARNING : ACCENT_SUCCESS)
                : _state == MenuState.Connecting ? ACCENT_WARNING : TEXT_DISABLED;
            int connF = FontPx(13, s, 11, 18);
            Vector2 csz = MeasureText(font, conn, connF);
            int cy = sh - pad - (int)csz.Y;
            int dot = Px(7, s, 5);
            sb.Draw(pixel, new Rectangle(x + pad, cy + (int)(csz.Y - dot) / 2, dot, dot), connCol * _fadeAlpha);
            DrawText(sb, font, conn, new Vector2(x + pad + dot + Px(8, s), cy), connCol * _fadeAlpha, connF);
        }
    }
}
