using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using FunkyMakerPlayer.Multiplayer;
using FunkyMakerPlayer.Multiplayer.Rooms;

namespace FunkyMakerPlayer.Managers;

/// <summary>What the online settings need from the online menu (fork, 2026-12-23).</summary>
public interface IOnlineSettingsHost
{
    /// <summary>Opens the Discord login window (the settings close first).</summary>
    void OpenLogin();

    /// <summary>
    /// Saves the online settings and applies them (ping indicator, name); <paramref name="profile"/>:
    /// also send the profile to the server (name colour, osu! videos).
    /// </summary>
    void ApplyOnlineSettings(bool profile);
}

/// <summary>
/// ONLINE SETTINGS (fork, 2026-12-23): the same settings screen as the game's (rows, search, mouse,
/// touch, descriptions, locked rows), with the online menu's colours and three tabs of online options.
/// Opened from the online menu's sidebar with <see cref="Open"/>; closing it goes back to the game
/// settings mode.
/// </summary>
public partial class SettingsManager
{
    /// <summary>Set by the online menu when it is created.</summary>
    public static IOnlineSettingsHost? OnlineHost { get; set; }

    /// <summary>True while this screen shows the online settings instead of the game's.</summary>
    public bool OnlineMode { get; private set; }

    private static readonly string[] OnlineTabNames = { "ACCOUNT", "MATCHES", "CONNECTION" };
    private const int OnlineAccountTab = 0;
    private const int OnlineMatchesTab = 1;
    private const int OnlineConnectionTab = 2;

    private static readonly Color GameAccent = new(0xFF, 0x44, 0x88);
    private static readonly Color OnlineAccent = new(80, 205, 255);   // the online menu's cyan

    /// <summary>Tab names of the current mode.</summary>
    private string[] Tabs => OnlineMode ? OnlineTabNames : TabNames;

    private Color Accent => OnlineMode ? OnlineAccent : GameAccent;

    /// <summary>Value text of the selected row.</summary>
    private Color SelectedValueColor => OnlineMode ? new Color(170, 230, 255) : new Color(0xFF, 0xAA, 0xDD);

    // Cached list of custom characters for Online Settings so Draw() never scans mods/characters/ every frame
    private List<Editors.Character.CharacterSummary>? _onlineCharactersCache;

    /// <summary>Opens the settings screen: the online settings, or the game's.</summary>
    public void Open(bool online)
    {
        if (IsActive && OnlineMode == online) return;
        IsActive = false;
        _onlineCharactersCache = null;
        OnlineMode = online;
        _search = "";
        SetTab(0);
        IsActive = true;
    }

    // A first click on "log out" / "reset" arms it; a second one within a few seconds does it
    private DateTime _logoutArmedUntil = DateTime.MinValue;
    private DateTime _resetArmedUntil = DateTime.MinValue;

    private void BuildOnlineEntries(int tab, List<SettingItem> entries)
    {
        var mp = MultiplayerSettings.Instance;
        switch (tab)
        {
            case OnlineAccountTab: BuildOnlineAccountEntries(mp, entries); break;
            case OnlineMatchesTab: BuildOnlineMatchEntries(mp, entries); break;
            case OnlineConnectionTab: BuildOnlineConnectionEntries(mp, entries); break;
        }
    }

    /// <summary>Saves and applies an online setting.</summary>
    private static SettingsActionResult OnlineChanged(bool profile = false)
    {
        if (OnlineHost != null) OnlineHost.ApplyOnlineSettings(profile);
        else MultiplayerSettings.Instance.Save();
        return new SettingsActionResult();
    }

    // ── ACCOUNT ──────────────────────────────────────────────────────────────

    private void BuildOnlineAccountEntries(MultiplayerSettings mp, List<SettingItem> entries)
    {
        Add(entries, Header("Discord"));
        var login = DiscordLogin.Instance;
        bool loggedIn = mp.IsLoggedIn;
        bool logoutArmed = loggedIn && _logoutArmedUntil > DateTime.UtcNow;
        string notice = NetworkManager.Instance.SessionNotice;
        Add(entries, new SettingItem
        {
            Label = "Discord Account",
            Value = loggedIn
                ? (logoutArmed
                    ? (UI.PointerInput.IsTouch ? "Tap again to log out" : "Click again to log out")
                    : (string.IsNullOrWhiteSpace(mp.AccountName) ? mp.Username : mp.AccountName))
                : login.State switch
                {
                    DiscordLogin.LoginState.Starting => "Opening Discord...",
                    DiscordLogin.LoginState.Waiting => "Waiting for Discord...",
                    _ => "Log in",
                },
            Kind = SettingKind.Action,
            Description = loggedIn
                ? $"Logged in as @{mp.AccountDiscordName}. Your name and picture come from Discord, and your rankings follow you on every device. Select it twice to log out."
                : (string.IsNullOrEmpty(notice) ? "" : notice + " ") +
                  "Log in with Discord to create and join rooms. Without an account you can still look at rooms and leaderboards.",
            OnSelect = () =>
            {
                if (!loggedIn)
                {
                    OnlineHost?.OpenLogin();
                    return new SettingsActionResult { ExitMenu = true };
                }
                if (!logoutArmed)
                {
                    _logoutArmedUntil = DateTime.UtcNow.AddSeconds(4);
                    return new SettingsActionResult();
                }
                _logoutArmedUntil = DateTime.MinValue;
                login.Logout();
                return OnlineChanged();
            }
        });

        Add(entries, Header("Look"));
        Add(entries, new SettingItem
        {
            Label = "Name Color",
            Value = $"Hue {mp.PlayerColorHue}",
            Kind = SettingKind.Adjustable,
            Description = "The colour of your name in rooms, the chat, results and the leaderboards (0-350, in steps of 10). Saved with your account.",
            OnAdjust = (isLeft, _) =>
            {
                mp.PlayerColorHue = (mp.PlayerColorHue + (isLeft ? -10 : 10) + 360) % 360;
                return OnlineChanged(profile: true);
            }
        });
        Add(entries, new SettingItem
        {
            Label = "My Character",
            Value = OnlineCharacterLabel(mp.EquippedCharacter),
            Kind = SettingKind.Adjustable,
            Description = "A character from mods/characters/ that replaces yours in online matches. Only you see it. Level Default = the level's own character. Not used with Chart Only.",
            OnAdjust = (isLeft, _) =>
            {
                var chars = _onlineCharactersCache = Editors.Character.CharacterLibrary.ScanCharacters(bakedOnly: false);
                var options = new List<string>(chars.Count + 1) { "" };
                foreach (var c in chars) options.Add(c.Slug);
                int cur = Math.Max(0, options.FindIndex(s => string.Equals(s, mp.EquippedCharacter ?? "", StringComparison.OrdinalIgnoreCase)));
                mp.EquippedCharacter = options[(cur + (isLeft ? -1 : 1) + options.Count) % options.Count];
                return OnlineChanged();
            }
        });
    }

    private string OnlineCharacterLabel(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return "Level Default";
        var chars = _onlineCharactersCache ??= Editors.Character.CharacterLibrary.ScanCharacters(bakedOnly: false);
        var match = chars.Find(c => string.Equals(c.Slug, slug, StringComparison.OrdinalIgnoreCase));
        return match != null ? match.Name : $"{slug} (missing)";
    }

    // ── MATCHES ──────────────────────────────────────────────────────────────

    private void BuildOnlineMatchEntries(MultiplayerSettings mp, List<SettingItem> entries)
    {
        Add(entries, Header("Other players"));
        Add(entries, Toggle("Opponent's Arrows", mp.ShowOpponentNotes,
            "Shows the other player's arrows and notes in online matches. Same option as HUD > Opponent's Arrows in the game settings.",
            () => mp.ShowOpponentNotes = !mp.ShowOpponentNotes,
            () => new SettingsActionResult { NeedsSave = true }));   // lives in settings.json
        if (BeginIf(mp.ShowOpponentNotes, NeedsOn("Opponent's Arrows", "MATCHES"), out var sOpp))
        {
            Add(entries, PercentRow("  Opponent Opacity", mp.GhostTransparency / 100f,
                "How visible the other player's arrows and notes are in online matches.",
                v => mp.GhostTransparency = (int)MathF.Round(v * 100f),
                () => OnlineChanged()));
            EndIf(sOpp);
        }
        Add(entries, new SettingItem
        {
            Label = "Teams: Rival Strumline",
            Value = mp.TeamsRivalStrumline == MultiplayerSettings.RivalStrumlineMode.Cpu ? "CPU" : "Real player",
            Kind = SettingKind.Adjustable,
            Description = "In Teams matches, the other team's strumline shows the presses of one of its players (Real player) or is played by the CPU.",
            OnAdjust = (_, _) =>
            {
                mp.TeamsRivalStrumline = mp.TeamsRivalStrumline == MultiplayerSettings.RivalStrumlineMode.Cpu
                    ? MultiplayerSettings.RivalStrumlineMode.RealPlayer : MultiplayerSettings.RivalStrumlineMode.Cpu;
                return OnlineChanged();
            }
        });

        Add(entries, Header("Scores"));
        Add(entries, Toggle("Live Scores List", mp.ShowOpponentScore,
            "During online matches, a small list of the players and their scores as they play.",
            () => mp.ShowOpponentScore = !mp.ShowOpponentScore,
            () => OnlineChanged()));
        if (BeginIf(mp.ShowOpponentScore, NeedsOn("Live Scores List", "MATCHES"), out var sScores))
        {
            Add(entries, new SettingItem
            {
                Label = "  Side",
                Value = mp.ScoreListPosition == MultiplayerSettings.ScoreListSide.Right ? "Right" : "Left",
                Kind = SettingKind.Adjustable,
                Description = "Side of the screen where the live scores list is drawn.",
                OnAdjust = (_, _) =>
                {
                    mp.ScoreListPosition = mp.ScoreListPosition == MultiplayerSettings.ScoreListSide.Right
                        ? MultiplayerSettings.ScoreListSide.Left : MultiplayerSettings.ScoreListSide.Right;
                    return OnlineChanged();
                }
            });
            EndIf(sScores);
        }

        Add(entries, Header("Downloads"));
        Add(entries, Toggle("Chart Only", mp.ChartOnlyMode,
            "FNF levels from other players: only the chart and the music are downloaded and loaded (no characters or stage). Much faster, and it avoids running out of memory on low-end phones.",
            () => { mp.ChartOnlyMode = !mp.ChartOnlyMode; RoomClient.Instance.OnChartOnlyModeChanged(); },
            () => OnlineChanged()));
        Add(entries, Toggle("Skip osu! Videos", mp.OsuSkipVideo,
            "osu! songs you get from other players come without their background video: much smaller downloads. Songs you already have keep theirs.",
            () => mp.OsuSkipVideo = !mp.OsuSkipVideo,
            () => OnlineChanged(profile: true)));   // the server picks the variant it sends
    }

    // ── CONNECTION ───────────────────────────────────────────────────────────

    private static readonly string[] CornerNames = { "Top Left", "Top Right", "Bottom Left", "Bottom Right" };

    private void BuildOnlineConnectionEntries(MultiplayerSettings mp, List<SettingItem> entries)
    {
        Add(entries, Header("Ping indicator"));
        Add(entries, Toggle("Ping Indicator", mp.ShowConnectionQuality,
            "Shows your ping (how long the server takes to answer) in a corner during online matches.",
            () => mp.ShowConnectionQuality = !mp.ShowConnectionQuality,
            () => OnlineChanged()));
        if (BeginIf(mp.ShowConnectionQuality, NeedsOn("Ping Indicator", "CONNECTION"), out var sPing))
        {
            Add(entries, new SettingItem
            {
                Label = "  Corner",
                Value = CornerNames[Math.Clamp((int)mp.ConnectionIndicatorPosition, 0, CornerNames.Length - 1)],
                Kind = SettingKind.Adjustable,
                Description = "Corner of the screen where the ping indicator is drawn.",
                OnAdjust = (isLeft, _) =>
                {
                    int n = CornerNames.Length;
                    mp.ConnectionIndicatorPosition = (MultiplayerSettings.IndicatorPosition)
                        (((int)mp.ConnectionIndicatorPosition + (isLeft ? -1 : 1) + n) % n);
                    return OnlineChanged();
                }
            });
            Add(entries, new SettingItem
            {
                Label = "  Detail",
                Value = mp.InterfaceMode == MultiplayerSettings.UIMode.Compact ? "Ping only" : "Ping + quality",
                Kind = SettingKind.Adjustable,
                Description = "Ping only: just the number. Ping + quality: also how good the connection is.",
                OnAdjust = (_, _) =>
                {
                    mp.InterfaceMode = mp.InterfaceMode == MultiplayerSettings.UIMode.Compact
                        ? MultiplayerSettings.UIMode.Full : MultiplayerSettings.UIMode.Compact;
                    return OnlineChanged();
                }
            });
            EndIf(sPing);
        }

        Add(entries, Header("Reset"));
        bool armed = _resetArmedUntil > DateTime.UtcNow;
        Add(entries, new SettingItem
        {
            Label = "Reset Online Settings",
            Value = armed ? "Select again to reset" : "",
            Kind = SettingKind.Action,
            Description = "Puts every online setting back to its default. You stay logged in.",
            OnSelect = () =>
            {
                if (!armed)
                {
                    _resetArmedUntil = DateTime.UtcNow.AddSeconds(4);
                    return new SettingsActionResult();
                }
                _resetArmedUntil = DateTime.MinValue;
                mp.ResetToDefaults();
                return OnlineChanged(profile: true);
            }
        });
    }
}
