using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using FunkyMakerPlayer.Multiplayer;
using FunkyMakerPlayer.Multiplayer.Rooms;

namespace FunkyMakerPlayer;

/// <summary>
/// Fork: free-for-all race bar (online Mirror matches and their replays). The health bar becomes a
/// track to a flag: every player is a small round Discord avatar at score / perfect score
/// (<see cref="UI.HealthBar.Race"/>). Positions ease toward the scores like the score bar does.
/// </summary>
public partial class Game1
{
    /// <summary>A perfect score on the chart everybody plays (the flag).</summary>
    private long _raceTotal = 1;
    private readonly Dictionary<string, float> _raceShown = new();
    /// <summary>Avatars seen during the match, so players who left keep theirs.</summary>
    private readonly Dictionary<string, string> _raceAvatars = new();

    private void ResetRace()
    {
        _raceTotal = 1;
        _raceShown.Clear();
        _raceAvatars.Clear();
        if (_healthBar != null) _healthBar.Race = null;
    }

    /// <summary>One runner per player: (id, name, hue, avatar, score, local, gone).</summary>
    private void UpdateRace(IEnumerable<(string Id, string Name, int Hue, string Avatar, long Score, bool Local, bool Gone)> runners,
        float dt, bool snap)
    {
        if (_healthBar == null) return;
        var list = _healthBar.Race ??= new List<UI.HealthBar.RaceRunner>();
        list.Clear();
        float k = snap ? 1f : 1f - MathF.Exp(-6f * dt);
        foreach (var r in runners)
        {
            float target = Math.Clamp(r.Score / (float)Math.Max(1, _raceTotal), 0f, 1f);
            float shown = _raceShown.TryGetValue(r.Id, out float s) ? MathHelper.Lerp(s, target, k) : target;
            _raceShown[r.Id] = shown;
            list.Add(new UI.HealthBar.RaceRunner(r.Avatar, r.Name, MultiplayerSettings.ColorFromHue(r.Hue), shown, r.Local, r.Gone));
        }
    }

    private readonly List<(string Id, string Name, int Hue, string Avatar, long Score, bool Local, bool Gone)> _raceRunners = new();

    /// <summary>Live match: true in Mirror (UpdateRoomMatch then adds a runner per player).</summary>
    private bool LiveRace => _roomMatch?.Mode == Protocol.ModeMirror;

    /// <summary>A player's avatar URL; remembered so players who left keep theirs.</summary>
    private string RaceAvatar(string playerId)
    {
        string? avatar = RoomClient.Instance.MemberById(playerId)?.Avatar;
        if (!string.IsNullOrEmpty(avatar)) _raceAvatars[playerId] = avatar;
        return _raceAvatars.GetValueOrDefault(playerId, "");
    }
}
