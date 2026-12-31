using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace FunkyMakerPlayer.Multiplayer
{
    /// <summary>
    /// Player profile window (fork, 2026-12-23): picture, name, rank, ELO, record, best results and the
    /// player's last matches, from the leaderboard and match history the game already keeps. Opened from
    /// the hub's player card (you) and from a TOP PLAYERS row (anyone). ESC / ENTER / a click closes it.
    /// </summary>
    public partial class MultiplayerMenu
    {
        private sealed class ProfileView
        {
            public string PlayerId = "";
            public string Name = "";
            public string Avatar = "";
            public int Hue = 180;
        }

        /// <summary>Profile open on top of the hub or the leaderboard (null = none).</summary>
        private ProfileView? _profile;

        private void OpenProfile(LeaderboardEntry e)
        {
            _profile = new ProfileView { PlayerId = e.PlayerId, Name = e.Username, Avatar = e.Avatar, Hue = e.ColorHue };
            _inputCooldown = INPUT_COOLDOWN_TIME;
        }

        private void OpenOwnProfile()
        {
            var st = MultiplayerSettings.Instance;
            _profile = new ProfileView
            {
                PlayerId = st.AccountId,
                Name = string.IsNullOrWhiteSpace(st.AccountName) ? st.Username : st.AccountName,
                Avatar = st.AccountAvatar,
                Hue = st.PlayerColorHue,
            };
            _inputCooldown = INPUT_COOLDOWN_TIME;
        }

        /// <summary>True while the profile is open (it takes all input).</summary>
        private bool UpdateProfilePopup(KeyboardState kb, MouseState mouse)
        {
            if (_profile == null) return false;
            if (IsKeyPressed(kb, Keys.Escape) || IsKeyPressed(kb, Keys.Enter) || IsKeyPressed(kb, Keys.Space) || IsLeftClickReleased(mouse))
            {
                _profile = null;
                _inputCooldown = INPUT_COOLDOWN_TIME;
            }
            return true;
        }

        private void DrawProfilePopup(SpriteBatch sb, SpriteFont font, Texture2D pixel, float s, int sw, int sh)
        {
            var p = _profile;
            if (p == null) return;
            var stats = LeaderboardManager.Instance.GetPlayerStats(p.PlayerId, string.IsNullOrWhiteSpace(p.PlayerId) ? p.Name : null);
            var matches = LeaderboardManager.Instance.GetPlayerMatchHistory(p.PlayerId, 5, string.IsNullOrWhiteSpace(p.PlayerId) ? p.Name : null);
            Color col = MultiplayerSettings.ColorFromHue(p.Hue);

            sb.Draw(pixel, new Rectangle(0, 0, sw, sh), Color.Black * (0.62f * _fadeAlpha));
            int w = Math.Min(Px(760, s), sw - 32);
            // As tall as its content: header, 2 rows of tiles, the match rows, the hint
            int rowsShown = stats == null ? 0 : Math.Max(1, matches.Count);
            int needed = Px(22, s, 12) * 2 + Px(84, s, 52) + Px(18, s) + (stats == null ? Px(80, s)
                : Px(48, s, 36) * 2 + Px(10, s, 6) + Px(18, s) + Px(26, s) + rowsShown * ((int)MeasureText(font, "Ag", FontPx(14, s, 11, 20)).Y + Px(12, s, 8) + Px(4, s)))
                + Px(30, s);
            int h = Math.Min(needed, sh - 32);
            int x = (sw - w) / 2, y = (sh - h) / 2;
            DrawPanel(sb, pixel, x, y, w, h, BG_MEDIUM, col * 0.9f, 2, col);
            Hit("profile-panel", new Rectangle(x, y, w, h));
            int pad = Px(22, s, 12);

            // Header: picture, name, rank / ELO, last played
            int av = Px(84, s, 52);
            DrawAvatar(sb, font, p.Avatar, new Rectangle(x + pad, y + pad, av, av), p.Hue, p.Name, _fadeAlpha);
            int nameF = FontPx(28, s, 17, 40);
            int tx = x + pad + av + Px(16, s);
            string name = TruncateToWidth(font, string.IsNullOrWhiteSpace(p.Name) ? "Player" : p.Name, w - (tx - x) - pad, nameF);
            Vector2 nsz = MeasureText(font, name, nameF);
            DrawText(sb, font, name, new Vector2(tx, y + pad), NameColor(p.Hue) * _fadeAlpha, nameF, shadow: true);
            int pillF = FontPx(13, s, 10, 18);
            int pillH = Px(26, s, 20);
            int py = y + pad + (int)nsz.Y + Px(8, s);
            int smallF = FontPx(13, s, 10, 18);
            if (stats != null)
            {
                int px = tx;
                px += DrawPillBadge(sb, font, pixel, px, py, pillH, stats.Rank > 0 ? $"RANK #{stats.Rank}" : "UNRANKED", RankColor(stats.Rank), pillF, Px(10, s), filledStrong: stats.Rank is > 0 and <= 3) + Px(8, s);
                px += DrawPillBadge(sb, font, pixel, px, py, pillH, $"ELO {stats.EloRating}", ACCENT_SECONDARY, pillF, Px(10, s), filledStrong: true) + Px(12, s);
                if (stats.LastPlayedTimestamp > 0)
                {
                    string last = $"Last played: {MatchHistoryEntry.FormatTimeAgo(stats.LastPlayedTimestamp)}";
                    Vector2 lsz = MeasureText(font, last, smallF);
                    if (px + lsz.X < x + w - pad)
                        DrawText(sb, font, last, new Vector2(px, py + (pillH - lsz.Y) / 2f), TEXT_SECONDARY * _fadeAlpha, smallF);
                }
            }

            int contentY = y + pad + Math.Max(av, (int)nsz.Y + Px(8, s) + pillH) + Px(18, s);
            int footF = FontPx(12, s, 10, 16);
            string hint = FunkyMakerPlayer.UI.PointerInput.IsTouch ? "Tap to close" : "ESC / ENTER / CLICK: Close";
            Vector2 hsz = MeasureText(font, hint, footF);
            int bottom = y + h - pad - (int)hsz.Y - Px(8, s);
            DrawText(sb, font, hint, new Vector2(x + (w - hsz.X) / 2f, y + h - pad - hsz.Y), TEXT_DISABLED * _fadeAlpha, footF);

            if (stats == null)
            {
                DrawCenteredTextInPanel(sb, font, "No online matches yet", x, contentY + Px(20, s), w, TEXT_SECONDARY, FontPx(18, s, 13, 26));
                return;
            }

            // Stats: 3 x 2 tiles
            int colGap = Px(10, s, 6);
            int tileW = (w - pad * 2 - colGap * 2) / 3;
            int tileH = Px(48, s, 36);
            (string Label, string Value, Color Color)[] tiles =
            {
                ("MATCHES", stats.TotalMatches.ToString(), ACCENT_PRIMARY),
                ("WIN RATE", $"{stats.WinRate:F1}%", stats.WinRate >= 50 ? ACCENT_SUCCESS : ACCENT_WARNING),
                ("W / D / L", $"{stats.Wins} / {stats.Draws} / {stats.Losses}", ACCENT_SUCCESS),
                ("BEST SCORE", FormatScore(stats.HighestScore), ACCENT_PRIMARY),
                ("BEST COMBO", $"{stats.HighestCombo}x", ACCENT_SECONDARY),
                ("BEST ACC", $"{stats.BestAccuracy:F1}%", ACCENT_SECONDARY),
            };
            for (int i = 0; i < tiles.Length; i++)
            {
                int tx2 = x + pad + (i % 3) * (tileW + colGap);
                int ty2 = contentY + (i / 3) * (tileH + colGap);
                DrawStatTile(sb, font, pixel, s, tx2, ty2, tileW, tileH, tiles[i].Label, tiles[i].Value, tiles[i].Color);
            }

            // Last matches
            int listY = contentY + tileH * 2 + colGap + Px(18, s);
            int headF = FontPx(13, s, 10, 18);
            DrawText(sb, font, "RECENT MATCHES", new Vector2(x + pad, listY), ACCENT_WARNING * _fadeAlpha, headF);
            listY += (int)MeasureText(font, "Ag", headF).Y + Px(6, s);
            int rowF = FontPx(14, s, 11, 20);
            int rowH = (int)MeasureText(font, "Ag", rowF).Y + Px(12, s, 8);
            if (matches.Count == 0)
            {
                DrawText(sb, font, "None yet", new Vector2(x + pad, listY), TEXT_DISABLED * _fadeAlpha, rowF);
                return;
            }
            foreach (var m in matches)
            {
                if (listY + rowH > bottom) break;
                DrawProfileMatchRow(sb, font, pixel, s, new Rectangle(x + pad, listY, w - pad * 2, rowH), m, p, rowF);
                listY += rowH + Px(4, s);
            }
        }

        private void DrawProfileMatchRow(SpriteBatch sb, SpriteFont font, Texture2D pixel, float s, Rectangle r, MatchHistoryEntry m, ProfileView p, int f)
        {
            sb.Draw(pixel, r, BG_DARK * _fadeAlpha);
            var parts = m.Participants;
            var me = parts.FirstOrDefault(q => !string.IsNullOrWhiteSpace(p.PlayerId) && q.PlayerId == p.PlayerId)
                     ?? parts.FirstOrDefault(q => string.Equals(q.Username, p.Name, StringComparison.OrdinalIgnoreCase));
            int pad = Px(10, s, 6);
            int pillF = FontPx(11, s, 10, 15);
            int pillH = Math.Min(r.Height - Px(6, s), Px(22, s, 16));

            // Right: time ago, ELO change, place
            float right = r.Right - pad;
            string ago = m.TimeAgo;
            Vector2 asz = MeasureText(font, ago, f);
            right -= asz.X;
            DrawText(sb, font, ago, new Vector2(right, r.Y + (r.Height - asz.Y) / 2f), TEXT_DISABLED * _fadeAlpha, f);
            if (me != null)
            {
                string elo = EloText(me.EloChange);
                Vector2 esz = MeasureText(font, elo, f);
                right -= esz.X + Px(16, s);
                DrawText(sb, font, elo, new Vector2(right, r.Y + (r.Height - esz.Y) / 2f),
                    (me.EloChange > 0 ? ACCENT_SUCCESS : me.EloChange < 0 ? ACCENT_ERROR : TEXT_SECONDARY) * _fadeAlpha, f);
                if (me.Place > 0)
                {
                    string place = $"#{me.Place} / {parts.Count}";
                    Vector2 psz = MeasureText(font, place, f);
                    right -= psz.X + Px(16, s);
                    DrawText(sb, font, place, new Vector2(right, r.Y + (r.Height - psz.Y) / 2f), (me.Place == 1 ? new Color(255, 215, 0) : TEXT_PRIMARY) * _fadeAlpha, f);
                }
            }

            // Left: mode pill + level name
            int lx = r.X + pad;
            lx += DrawPillBadge(sb, font, pixel, lx, r.Y + (r.Height - pillH) / 2, pillH, MatchModeName(m).ToUpperInvariant(), MatchModeColor(m), pillF, Px(8, s)) + Px(10, s);
            string level = TruncateToWidth(font, string.IsNullOrWhiteSpace(m.LevelName) ? "Unknown level" : m.LevelName, Math.Max(30f, right - Px(16, s) - lx), f);
            Vector2 lsz = MeasureText(font, level, f);
            DrawText(sb, font, level, new Vector2(lx, r.Y + (r.Height - lsz.Y) / 2f), TEXT_PRIMARY * _fadeAlpha, f);
        }
    }
}
