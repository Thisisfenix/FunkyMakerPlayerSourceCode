#if !ANDROID
namespace FunkyMakerPlayer.Multiplayer
{
    public partial class MultiplayerMenu
    {
        /// <summary>
        /// Developer harness (Game1.DevShot.cs, <c>FMP_OPEN=online:&lt;screen&gt;</c>): opens an online
        /// screen that works without a server, to check its layout.
        /// </summary>
        internal void DevOpen(string what)
        {
            switch (what)
            {
                case "create": OpenRoomSettings(RoomSettingsMode.Create); break;
                case "browser": TransitionToState(MenuState.RoomBrowser); break;
                case "settings": SettingsRequest = true; break;
                case "settings-matches": SettingsRequest = true; SettingsRequestTab = 1; break;
                case "settings-connection": SettingsRequest = true; SettingsRequestTab = 2; break;
                case "top": _leaderboardTab = 0; TransitionToState(MenuState.Leaderboard); break;
                case "recent": _leaderboardTab = 1; TransitionToState(MenuState.Leaderboard); break;
                case "stats": _leaderboardTab = 2; TransitionToState(MenuState.Leaderboard); break;
                case "rooms": Room.DevFill(); TransitionToState(MenuState.RoomBrowser); break;
                case "room": Room.DevFill(); EnterWaitingRoom(); _awaitingRoomState = 0f; break;
                case "login": OpenLoginDialog(); break;
                case "loginconfirm":
                    DiscordLogin.Instance.DevPending(new Rooms.AccountInfo { PlayerId = "80351110224678912", Username = "Abelito", DiscordUsername = "abelito_gamer", Avatar = "https://cdn.discordapp.com/embed/avatars/1.png" });
                    OpenLoginDialog();
                    break;
                case "songs": Room.DevFill(songSelect: true); EnterWaitingRoom(); _awaitingRoomState = 0f; OpenSongSelect(); break;
                case "sidebar": OpenSidebar(); _sidebarAnim = 1f; _inputCooldown = 0f; break;
                case "profile": OpenOwnProfile(); break;
                case "topprofile":
                    _leaderboardTab = 0;
                    TransitionToState(MenuState.Leaderboard);
                    var top = LeaderboardManager.Instance.GetTopPlayers(50);
                    if (top.Count > 0) OpenProfile(top[0]);
                    break;
                case "detail":
                    _leaderboardTab = 1;
                    TransitionToState(MenuState.Leaderboard);
                    DevOpenFirstMatchDetail();
                    break;
            }
        }

        private void DevOpenFirstMatchDetail()
        {
            var m = LeaderboardManager.Instance.GetRecentMatches(50);
            if (m.Count == 0) return;
            _matchDetail = m[0];
            // FMP_FAKE_REPLAY=1: show WATCH REPLAY with any saved replay (layout checks).
            _matchDetailReplay = Replay.ReplayStore.FindByMatch(m[0].MatchId)
                ?? (System.Environment.GetEnvironmentVariable("FMP_FAKE_REPLAY") != null ? System.Linq.Enumerable.FirstOrDefault(Replay.ReplayStore.List()) : null);
        }
    }
}
#endif
