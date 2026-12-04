using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Text.Json.Serialization;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace FunkyMakerPlayer;

/// <summary>
/// Converts a loaded <see cref="FnmmLevel"/> (.fnmm / .fmp / .fml) into a
/// complete Friday Night Funkin' V-Slice (Polymod) mod .zip package.
/// </summary>
public static class VSliceExporter
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly string[] CharAnimNames =
    {
        "idle", "singLEFT", "singDOWN", "singUP", "singRIGHT"
    };

    private sealed class ExtractedFrame : IDisposable
    {
        public Image<Rgba32> Image { get; set; } = null!;
        public int TrimX { get; set; }
        public int TrimY { get; set; }
        public int OrigW { get; set; }
        public int OrigH { get; set; }

        public void Dispose() => Image?.Dispose();
    }

    /// <summary>
    /// Builds a complete V-Slice mod .zip in memory (including all sprites, characters,
    /// props, loose images, icons, audio, chart, metadata, and camera events).
    /// </summary>
    public static byte[] ExportZip(FnmmLevel level, string? fallbackTitle = null, Action<float, string>? onProgress = null)
        => ExportZipCore(level, fallbackTitle, onProgress, null).GetAwaiter().GetResult();

    public static Task<byte[]> ExportZipAsync(FnmmLevel level, string? fallbackTitle = null, Func<float, string, Task>? onProgressAsync = null)
        => ExportZipCore(level, fallbackTitle, null, onProgressAsync);

    private static async Task<byte[]> ExportZipCore(
        FnmmLevel level,
        string? fallbackTitle,
        Action<float, string>? onProgress,
        Func<float, string, Task>? onProgressAsync)
    {
        if (level == null) throw new ArgumentNullException(nameof(level));

        async ValueTask Report(float pct, string msg)
        {
            onProgress?.Invoke(pct, msg);
            if (onProgressAsync != null) await onProgressAsync(pct, msg);
        }

        await Report(0.05f, "Preparando metadatos de V-Slice...");

        string songTitle = !string.IsNullOrWhiteSpace(level.LevelName)
            ? level.LevelName.Trim()
            : (!string.IsNullOrWhiteSpace(fallbackTitle) ? fallbackTitle.Trim() : "FMM Song");
        string slug = ToSlug(songTitle);

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteJson(zip, "_polymod_meta.json", new
            {
                title = songTitle,
                description = "Converted from Funky Maker Mobile (.fnmm/.fmp/.fml) by FunkyMakerPlayer.",
                author = "FunkyMakerPlayer",
                api_version = "0.8.0",
                mod_version = "1.0.0",
                license = "MIT"
            });

            // Decode FML atlas pages once if present
            var fmlPages = new List<Image<Rgba32>?>();
            if (level.Fml != null)
            {
                await Report(0.10f, "Decodificando paginas del atlas .FML...");
                for (int pi = 0; ; pi++)
                {
                    var pageBytes = level.Fml.GetPageBytes(pi);
                    if (pageBytes == null) break;
                    try { fmlPages.Add(SixLabors.ImageSharp.Image.Load<Rgba32>(pageBytes)); }
                    catch { fmlPages.Add(null); }
                    if (onProgressAsync != null) await Report(Math.Min(0.15f, 0.10f + 0.01f * (pi + 1)), $"Decodificando pagina .FML #{pi + 1}...");
                }
            }

            try
            {
                if (level.MusicData is { Length: > 0 })
                {
                    await Report(0.16f, "Empaquetando audio (Inst.ogg)...");
                    WriteBytes(zip, $"songs/{slug}/Inst.ogg", level.MusicData);
                }

                var exportedSprites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var sprToCharId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                int playerObjIdx = level.Scene.Objects.FindIndex(o => (int)o.StrumLine == 0 && o.Visible && !string.IsNullOrWhiteSpace(o.Spr));
                if (playerObjIdx < 0) playerObjIdx = level.Scene.Objects.FindIndex(o => (int)o.StrumLine == 0 && !string.IsNullOrWhiteSpace(o.Spr));
                int oppObjIdx = level.Scene.Objects.FindIndex(o => (int)o.StrumLine == 1 && o.Visible && !string.IsNullOrWhiteSpace(o.Spr));
                if (oppObjIdx < 0) oppObjIdx = level.Scene.Objects.FindIndex(o => (int)o.StrumLine == 1 && !string.IsNullOrWhiteSpace(o.Spr));
                int gfObjIdx = level.Scene.Objects.FindIndex(o => (int)o.StrumLine == 2 && o.Visible && !string.IsNullOrWhiteSpace(o.Spr));
                if (gfObjIdx < 0) gfObjIdx = level.Scene.Objects.FindIndex(o => (int)o.StrumLine == 2 && !string.IsNullOrWhiteSpace(o.Spr));

                var playerObj = playerObjIdx >= 0 ? level.Scene.Objects[playerObjIdx] : null;
                var oppObj = oppObjIdx >= 0 ? level.Scene.Objects[oppObjIdx] : null;
                var gfObj = gfObjIdx >= 0 ? level.Scene.Objects[gfObjIdx] : null;

                string playerCharId = playerObj != null ? $"{slug}-bf" : "bf";
                string oppCharId = oppObj != null ? $"{slug}-dad" : "dad";
                string gfCharId = gfObj != null ? $"{slug}-gf" : "";

                float bpm = level.Data.EffectiveBpm > 0 ? level.Data.EffectiveBpm : 120f;
                const float WorldToVSlice = 1280f / 1920f; // FMM 1920x1080 -> V-Slice 1280x720

                (float OrigW, float OrigH, float EffOX, float EffOY, float AvgScale) bfMetrics = default, dadMetrics = default, gfMetrics = default;
                if (playerObj != null)
                {
                    await Report(0.24f, $"Exportando personaje jugador ({playerObj.Spr})...");
                    bfMetrics = ExportCharacter(zip, level, fmlPages, playerObj.Spr, playerObj.GetScale(), playerCharId, isPlayer: true, bpm, level.Scene.Icons.ElementAtOrDefault(1), WorldToVSlice);
                    exportedSprites.Add(playerObj.Spr);
                    sprToCharId[playerObj.Spr] = playerCharId;
                }
                if (oppObj != null)
                {
                    await Report(0.34f, $"Exportando oponente ({oppObj.Spr})...");
                    dadMetrics = ExportCharacter(zip, level, fmlPages, oppObj.Spr, oppObj.GetScale(), oppCharId, isPlayer: false, bpm, level.Scene.Icons.ElementAtOrDefault(0), WorldToVSlice);
                    exportedSprites.Add(oppObj.Spr);
                    sprToCharId[oppObj.Spr] = oppCharId;
                }
                if (gfObj != null)
                {
                    await Report(0.42f, $"Exportando GF ({gfObj.Spr})...");
                    gfMetrics = ExportCharacter(zip, level, fmlPages, gfObj.Spr, gfObj.GetScale(), gfCharId, isPlayer: false, bpm, null, WorldToVSlice);
                    exportedSprites.Add(gfObj.Spr);
                    sprToCharId[gfObj.Spr] = gfCharId;
                }

                foreach (var ic in level.Scene.Icons)
                    if (!string.IsNullOrWhiteSpace(ic)) exportedSprites.Add(ic);

                // Export any extra icons referenced by BarIconChange events (including ActionPacks)
                // and collect target object info for ObjectSpriteSet character swaps
                var swapCharMeta = new Dictionary<string, (Vec2 Scale, bool IsPlayer, int ObjIdx, string Kind)>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in EnumerateAllActions(level))
                {
                    if (a.Type == "BarIconChange" && !string.IsNullOrWhiteSpace(a.Props.Sprite))
                    {
                        string icId = $"{slug}-{ToSlug(a.Props.Sprite)}";
                        bool isPlayerSlot = (int)Math.Round(a.Props.Target ?? 0f) == 1;
                        ExportHealthIcon(zip, level, fmlPages, a.Props.Sprite, icId, flipHoriz: isPlayerSlot);
                        exportedSprites.Add(a.Props.Sprite);
                    }
                    else if (a.Type == "ObjectSpriteSet" && !string.IsNullOrWhiteSpace(a.Props.Sprite))
                    {
                        int oi = (int)(a.Props.Object ?? -1f);
                        if (oi >= 0 && oi < level.Scene.Objects.Count && !swapCharMeta.ContainsKey(a.Props.Sprite))
                        {
                            var scObj = level.Scene.Objects[oi];
                            if (oi == playerObjIdx) swapCharMeta[a.Props.Sprite] = (scObj.GetScale(), true, oi, "bf");
                            else if (oi == oppObjIdx) swapCharMeta[a.Props.Sprite] = (scObj.GetScale(), false, oi, "dad");
                            else if (oi == gfObjIdx) swapCharMeta[a.Props.Sprite] = (scObj.GetScale(), false, oi, "gf");
                        }
                    }
                }

                await Report(0.52f, "Exportando escenario y props...");
                var objTargets = new Dictionary<int, (string Kind, string Name, float OrigW, float OrigH, float EffOX, float EffOY, float AnimScale)>();
                if (playerObjIdx >= 0) objTargets[playerObjIdx] = ("bf", "boyfriend", bfMetrics.OrigW, bfMetrics.OrigH, bfMetrics.EffOX, bfMetrics.EffOY, 1f);
                if (oppObjIdx >= 0) objTargets[oppObjIdx] = ("dad", "dad", dadMetrics.OrigW, dadMetrics.OrigH, dadMetrics.EffOX, dadMetrics.EffOY, 1f);
                if (gfObjIdx >= 0) objTargets[gfObjIdx] = ("gf", "gf", gfMetrics.OrigW, gfMetrics.OrigH, gfMetrics.EffOX, gfMetrics.EffOY, 1f);
                var hiddenProps = new List<string>();
                var singingProps = new List<string>();
                ExportStage(zip, level, fmlPages, slug, songTitle, playerObj, oppObj, gfObj, playerObjIdx, oppObjIdx, gfObjIdx, bfMetrics, dadMetrics, gfMetrics, bpm, WorldToVSlice, exportedSprites, objTargets, hiddenProps, singingProps);

                // Export ALL remaining sprites in level.Sprites (event swaps, alternate chars, HUD sprites, etc.)
                var remaining = level.Sprites.Keys.Where(k => !exportedSprites.Contains(k)).ToList();
                for (int ri = 0; ri < remaining.Count; ri++)
                {
                    string sprName = remaining[ri];
                    float pct = 0.62f + 0.22f * ((float)(ri + 1) / Math.Max(1, remaining.Count));
                    await Report(pct, $"Exportando sprite extra ({ri + 1}/{remaining.Count}): {sprName}");

                    if (level.Sprites.TryGetValue(sprName, out var pair) && (swapCharMeta.ContainsKey(sprName) || pair.Def.Data.Count >= 4))
                    {
                        string extraCharId = $"{slug}-{ToSlug(sprName)}";
                        (Vec2 Scale, bool IsPlayer, int ObjIdx, string Kind) meta = swapCharMeta.TryGetValue(sprName, out var m)
                            ? m
                            : (oppObj?.GetScale() ?? new Vec2 { X = 1f, Y = 1f }, false, oppObjIdx, "dad");
                        var baseMetrics = meta.Kind == "bf" ? bfMetrics : (meta.Kind == "gf" ? gfMetrics : dadMetrics);
                        var targetSceneObj = meta.ObjIdx >= 0 && meta.ObjIdx < level.Scene.Objects.Count
                            ? level.Scene.Objects[meta.ObjIdx]
                            : oppObj;
                        ExportCharacter(zip, level, fmlPages, sprName, meta.Scale, extraCharId, isPlayer: meta.IsPlayer, bpm, null, WorldToVSlice, baseMetrics, targetSceneObj);
                        sprToCharId[sprName] = extraCharId;
                    }
                    else
                    {
                        ExportExtraSpriteToStage(zip, level, fmlPages, slug, sprName, bpm);
                    }
                    exportedSprites.Add(sprName);
                }

                // Export all loose PNGs
                foreach (var kv in level.LooseImages)
                {
                    if (kv.Value is { Length: > 0 })
                        WriteBytes(zip, $"images/stages/{slug}/loose/{ToSlug(kv.Key)}.png", kv.Value);
                }
                if (level.BackgroundImage is { Length: > 0 })
                    WriteBytes(zip, $"images/stages/{slug}/background.png", level.BackgroundImage);

                await Report(0.88f, "Generando level.json, metadata.json y chart.json...");

                // Required by V-Slice Freeplay: register the song inside data/levels/<slug>.json
                WriteJson(zip, $"data/levels/{slug}.json", new
                {
                    version = "1.0.0",
                    name = songTitle,
                    titleAsset = "storymenu/titles/week1",
                    visible = false,
                    background = "#161522",
                    props = Array.Empty<object>(),
                    songs = new[] { slug }
                });

                WriteJson(zip, $"data/songs/{slug}/{slug}-metadata.json", new
                {
                    version = "2.2.4",
                    songName = songTitle,
                    artist = "Funky Maker: Mobile!",
                    charter = "FunkyMakerPlayer",
                    generatedBy = "Friday Night Funkin' - v0.5.0",
                    timeFormat = "ms",
                    previewStart = 0,
                    previewEnd = 15000,
                    offsets = new
                    {
                        instrumental = 0,
                        altInstrumentals = new Dictionary<string, int>(),
                        vocals = new Dictionary<string, int>(),
                        altVocals = new Dictionary<string, int>()
                    },
                    playData = new
                    {
                        difficulties = new[] { "hard" },
                        songVariations = Array.Empty<string>(),
                        characters = new
                        {
                            player = playerCharId,
                            girlfriend = gfCharId,
                            opponent = oppCharId,
                            instrumental = "",
                            altInstrumentals = Array.Empty<string>(),
                            opponentVocals = Array.Empty<string>(),
                            playerVocals = Array.Empty<string>()
                        },
                        stage = slug,
                        noteStyle = "funkin",
                        album = "volume1",
                        ratings = new Dictionary<string, int> { ["hard"] = 3 }
                    },
                    timeChanges = new[]
                    {
                        new
                        {
                            t = 0.0,
                            b = 0.0,
                            bpm = Math.Round(bpm, 3),
                            n = 4,
                            d = 4,
                            bt = new[] { 4, 4, 4, 4 }
                        }
                    }
                });

                var chartNotes = new List<Dictionary<string, object>>();
                var seenNotes = new HashSet<(long TimeMs, int Dir)>();
                var extraSingEvents = new List<(double TimeMs, object EventObj)>();
                var data = level.Data;

                // Map extra strumlines (sl >= 2) to their scene character targets so they sing their own notes
                var strumTargets = new Dictionary<int, List<(string Kind, string Name)>>();
                for (int oi = 0; oi < level.Scene.Objects.Count; oi++)
                {
                    int sl = (int)level.Scene.Objects[oi].StrumLine;
                    if (sl >= 2 && objTargets.TryGetValue(oi, out var tgt))
                    {
                        if (!strumTargets.TryGetValue(sl, out var list))
                        {
                            list = new List<(string Kind, string Name)>();
                            strumTargets[sl] = list;
                        }
                        list.Add((tgt.Kind, tgt.Name));
                    }
                }

                // Psych-style multi-strumline merge:
                // sl == 0 -> Player strumline (lanes 0..3)
                // sl >= 1 -> Opponent strumline (lanes 4..7), deduplicated, while sl >= 2 characters sing their own notes
                for (int sl = 0; sl < data.Strumlines.Count; sl++)
                {
                    int baseLane = sl == 0 ? 0 : 4;
                    var slLanes = data.Strumlines[sl];
                    for (int lane = 0; lane < Math.Min(4, slLanes.Count); lane++)
                    {
                        foreach (var n in slLanes[lane])
                        {
                            double tMs = Math.Max(0, Math.Round(data.ToSeconds(n.Start) * 1000.0, 2));
                            double lMs = Math.Max(0, Math.Round(data.ToSeconds(n.Duration) * 1000.0, 2));
                            int dir = baseLane + lane;
                            if (seenNotes.Add(((long)Math.Round(tMs), dir)))
                            {
                                chartNotes.Add(new Dictionary<string, object>
                                {
                                    ["t"] = tMs,
                                    ["d"] = dir,
                                    ["l"] = lMs,
                                    ["p"] = Array.Empty<object>()
                                });
                            }
                            if (sl >= 2 && strumTargets.TryGetValue(sl, out var singers))
                            {
                                foreach (var (sKind, sName) in singers)
                                {
                                    string animName = sKind == "prop" ? $"anim_{lane + 1}" : CharAnimNames[lane + 1];
                                    extraSingEvents.Add((tMs, new
                                    {
                                        t = tMs,
                                        e = "FmmEvent",
                                        v = new { kind = "sing", tKind = sKind, tName = sName, anim = animName }
                                    }));
                                }
                            }
                        }
                    }
                }
                chartNotes.Sort((a, b) =>
                {
                    int cmp = ((double)a["t"]).CompareTo((double)b["t"]);
                    return cmp != 0 ? cmp : ((int)a["d"]).CompareTo((int)b["d"]);
                });

                var chartEvents = new List<object>();
                float lastCamScale = level.Scene.Cameras.Count > 0 && level.Scene.Cameras[0].Scale > 0
                    ? level.Scene.Cameras[0].Scale
                    : 1f;
                foreach (var ev in level.Events.Events.OrderBy(e => e.Time))
                {
                    double tMs = Math.Max(0, Math.Round(data.ToSeconds(ev.Time) * 1000.0, 2));
                    bool hasExplicitZoom = ev.Actions.Any(a => a.Type == "CameraZoom");
                    foreach (var act in ev.Actions)
                    {
                        EmitVSliceAction(level, chartEvents, objTargets, sprToCharId, playerObj, oppObj, bpm, WorldToVSlice, tMs, act, 0, ref lastCamScale, skipCameraSetZoom: hasExplicitZoom);
                    }
                }
                if (extraSingEvents.Count > 0)
                {
                    var merged = new List<(double T, object Ev)>();
                    foreach (var ce in chartEvents)
                    {
                        var tProp = ce.GetType().GetProperty("t");
                        double tVal = tProp != null ? Convert.ToDouble(tProp.GetValue(ce)) : 0.0;
                        merged.Add((tVal, ce));
                    }
                    merged.AddRange(extraSingEvents);
                    merged.Sort((a, b) => a.T.CompareTo(b.T));
                    chartEvents = merged.Select(x => x.Ev).ToList();
                }

                // Emit Stage script (scripts/stages/<slug>.hxc) for initial visibility & FMM events
                // (Official FNF v0.8.1 pattern used by sserafim.hxc & tankmanBattlefieldErect.hxc)
                WriteText(zip, $"scripts/stages/{slug}.hxc", BuildFmmStageScript(slug, hiddenProps, singingProps,
                    hideBf: playerObj != null && !playerObj.Visible,
                    hideDad: oppObj != null && !oppObj.Visible,
                    hideGf: gfObj != null && !gfObj.Visible));

                double scrollSpeed = Math.Round(Math.Clamp((data.Speed > 0 ? data.Speed : 1f) * 2.2f, 2.2f, 5.0f), 2);
                WriteJson(zip, $"data/songs/{slug}/{slug}-chart.json", new
                {
                    version = "2.0.0",
                    generatedBy = "Friday Night Funkin' - v0.5.0",
                    scrollSpeed = new Dictionary<string, double> { ["hard"] = scrollSpeed },
                    events = chartEvents,
                    notes = new Dictionary<string, object> { ["hard"] = chartNotes }
                });

                await Report(0.96f, "Finalizando archivo .zip...");
            }
            finally
            {
                foreach (var p in fmlPages) p?.Dispose();
            }
        }

        await Report(1.0f, "¡Exportación completada!");
        return ms.ToArray();
    }

    private static (float OrigW, float OrigH, float EffOX, float EffOY, float AvgScale) ExportCharacter(
        ZipArchive zip,
        FnmmLevel level,
        List<Image<Rgba32>?> fmlPages,
        string sprName,
        Vec2 scl,
        string charId,
        bool isPlayer,
        float bpm,
        string? iconSprName,
        float worldToVSlice,
        (float OrigW, float OrigH, float EffOX, float EffOY, float AvgScale)? alignToBaseMetrics = null,
        SceneObject? alignObj = null)
    {
        if (!level.Sprites.TryGetValue(sprName, out var sprPair)) return default;
        var (def, _) = sprPair;

        float idleAnimScale = def.Data.Count > 0 && def.Data[0].Scale > 0 ? def.Data[0].Scale : 1f;
        float avgScale = Math.Clamp(((Math.Abs(scl.X) + Math.Abs(scl.Y)) * 0.5f) * idleAnimScale * worldToVSlice, 0.05f, 5f);
        float idleOrigW = 0f, idleOrigH = 0f, idleEffOX = 0f, idleEffOY = 0f;

        var animGroups = new List<(string Prefix, List<ExtractedFrame> Frames, float Fps, bool Loop, float[] Offsets)>();
        for (int ai = 0; ai < def.Data.Count; ai++)
        {
            var animData = def.Data[ai];
            var frames = ExtractAnimFrames(level, fmlPages, sprName, ai);
            if (frames.Count == 0) continue;

            float animScale = animData.Scale > 0 ? animData.Scale : idleAnimScale;
            float scaleRatio = Math.Clamp(animScale / Math.Max(0.01f, idleAnimScale), 0.1f, 10f);
            if (MathF.Abs(scaleRatio - 1f) > 0.01f)
                ScaleExtractedFrames(frames, scaleRatio);

            float fw = frames[0].OrigW;
            float fh = frames[0].OrigH;
            float scaledOffX = animData.Offset.X * scaleRatio;
            float scaledOffY = animData.Offset.Y * scaleRatio;
            float effOX = scl.X < 0 ? (fw - scaledOffX) : scaledOffX;
            float effOY = scl.Y < 0 ? (fh - scaledOffY) : scaledOffY;

            if (ai == 0)
            {
                idleOrigW = fw;
                idleOrigH = fh;
                idleEffOX = effOX;
                idleEffOY = effOY;
            }

            float fps = animData.SpdFps
                ? Math.Clamp(animData.Spd, 1f, 60f)
                : Math.Clamp(frames.Count / (Math.Max(0.05f, animData.Spd) * (60f / Math.Max(1f, bpm))), 4f, 60f);

            // Use distinct "extra_N" prefix for ai >= 5 so Sparrow startsWith() never mixes them into singLEFT..singRIGHT
            string animName = ai < CharAnimNames.Length ? CharAnimNames[ai] : $"extra_{ai}";
            // In FMM, Loop=true on character animations means "auto-return to idle after playing once"
            // (and idle is re-triggered by V-Slice danceEvery=1), so V-Slice looped must be false
            bool vsliceLooped = false;
            // In V-Slice, idle offset is [0,0]; other poses shift relative to idle's FMM origin offset
            float ox = ai == 0 ? 0f : (effOX - idleEffOX) * avgScale;
            float oy = ai == 0 ? 0f : (effOY - idleEffOY) * avgScale;

            animGroups.Add((
                animName,
                frames,
                MathF.Round(fps, 1),
                vsliceLooped,
                new[] { MathF.Round(ox, 1), MathF.Round(oy, 1) }
            ));
        }

        if (animGroups.Count == 0) return default;

        try
        {
            var (pngBytes, xmlText) = PackSparrowAtlas($"{charId}.png", animGroups.Select(g => (g.Prefix, g.Frames)).ToList());
            WriteBytes(zip, $"images/characters/{charId}.png", pngBytes);
            WriteText(zip, $"images/characters/{charId}.xml", xmlText);

            var animJson = animGroups.Select(g => new
            {
                name = g.Prefix,
                prefix = $"{g.Prefix}_",
                frameRate = (int)Math.Round(g.Fps),
                looped = g.Loop,
                offsets = g.Offsets
            }).ToList();

            // If this is a swapped character sprite (ObjectSpriteSet), align its feet to the exact
            // FMM anchor position relative to the base character's feet in stage.json
            double globalOffX = 0.0, globalOffY = 0.0;
            if (alignToBaseMetrics is { OrigW: > 0f } bm && alignObj != null && idleOrigW > 0f)
            {
                float baseTopX = -bm.EffOX * bm.AvgScale;
                float baseTopY = -bm.EffOY * bm.AvgScale;
                float baseFeetX = baseTopX + (bm.OrigW * bm.AvgScale) * 0.5f;
                float baseFeetY = baseTopY + (bm.OrigH * bm.AvgScale);

                float newTopX = -idleEffOX * avgScale;
                float newTopY = -idleEffOY * avgScale;
                float newFeetX = newTopX + (idleOrigW * avgScale) * 0.5f;
                float newFeetY = newTopY + (idleOrigH * avgScale);

                globalOffX = Math.Round(newFeetX - baseFeetX, 1);
                globalOffY = Math.Round(newFeetY - baseFeetY, 1);
            }

            WriteJson(zip, $"data/characters/{charId}.json", new
            {
                version = "1.0.0",
                name = charId,
                renderType = "sparrow",
                assetPath = $"characters/{charId}",
                scale = Math.Round(avgScale, 3),
                isPixel = false,
                // In V-Slice, flipX=true means the character naturally faces LEFT (like BF)
                flipX = isPlayer ? (scl.X >= 0) : (scl.X < 0),
                danceEvery = 1,
                offsets = new[] { globalOffX, globalOffY },
                cameraOffsets = new[] { 0, 0 },
                healthIcon = new { id = charId, scale = 1.0, flipX = false, isPixel = false },
                animations = animJson
            });

            if (!string.IsNullOrWhiteSpace(iconSprName))
                ExportHealthIcon(zip, level, fmlPages, iconSprName, charId, flipHoriz: isPlayer);

            return (idleOrigW, idleOrigH, idleEffOX, idleEffOY, avgScale);
        }
        finally
        {
            foreach (var g in animGroups)
                foreach (var f in g.Frames) f.Dispose();
        }
    }

    private static void ExportExtraSpriteToStage(
        ZipArchive zip,
        FnmmLevel level,
        List<Image<Rgba32>?> fmlPages,
        string slug,
        string sprName,
        float bpm)
    {
        if (!level.Sprites.TryGetValue(sprName, out var pair)) return;
        var groups = new List<(string Prefix, List<ExtractedFrame> Frames)>();
        for (int ai = 0; ai < pair.Def.Data.Count; ai++)
        {
            var frames = ExtractAnimFrames(level, fmlPages, sprName, ai);
            if (frames.Count > 0)
                groups.Add((ai == 0 ? "idle" : $"anim_{ai}", frames));
        }
        if (groups.Count == 0) return;

        string safe = ToSlug(sprName);
        try
        {
            if (groups.Count == 1 && groups[0].Frames.Count == 1)
            {
                using var pngMs = new MemoryStream();
                groups[0].Frames[0].Image.SaveAsPng(pngMs);
                WriteBytes(zip, $"images/stages/{slug}/extra/{safe}.png", pngMs.ToArray());
            }
            else
            {
                var (pngBytes, xmlText) = PackSparrowAtlas($"{safe}.png", groups);
                WriteBytes(zip, $"images/stages/{slug}/extra/{safe}.png", pngBytes);
                WriteText(zip, $"images/stages/{slug}/extra/{safe}.xml", xmlText);
            }
        }
        finally
        {
            foreach (var g in groups)
                foreach (var f in g.Frames) f.Dispose();
        }
    }

    private static void ExportHealthIcon(
        ZipArchive zip,
        FnmmLevel level,
        List<Image<Rgba32>?> fmlPages,
        string iconSprName,
        string charId,
        bool flipHoriz = false)
    {
        var normalFrames = ExtractAnimFrames(level, fmlPages, iconSprName, 0);
        var loseFrames = level.Sprites.TryGetValue(iconSprName, out var pair) && pair.Def.Data.Count > 1
            ? ExtractAnimFrames(level, fmlPages, iconSprName, 1)
            : new List<ExtractedFrame>();

        try
        {
            if (normalFrames.Count == 0) return;
            var f0 = normalFrames[0].Image;
            var f1 = loseFrames.Count > 0
                ? loseFrames[0].Image
                : (normalFrames.Count > 1 ? normalFrames[1].Image : f0);

            using var iconStrip = new Image<Rgba32>(300, 150);
            DrawResizedCentered(iconStrip, f0, 0, 0, 150, 150, flipHoriz);
            DrawResizedCentered(iconStrip, f1, 150, 0, 150, 150, flipHoriz);
            using var outMs = new MemoryStream();
            iconStrip.SaveAsPng(outMs);
            WriteBytes(zip, $"images/icons/icon-{charId}.png", outMs.ToArray());
        }
        finally
        {
            foreach (var f in normalFrames) f.Dispose();
            foreach (var f in loseFrames) f.Dispose();
        }
    }

    private static void DrawResizedCentered(Image<Rgba32> dst, Image<Rgba32> src, int ox, int oy, int boxW, int boxH, bool flipHoriz = false)
    {
        float sc = Math.Min((float)boxW / Math.Max(1, src.Width), (float)boxH / Math.Max(1, src.Height));
        int nw = Math.Max(1, (int)Math.Round(src.Width * sc));
        int nh = Math.Max(1, (int)Math.Round(src.Height * sc));
        using var resized = src.Clone(ctx =>
        {
            ctx.Resize(nw, nh);
            if (flipHoriz) ctx.Flip(FlipMode.Horizontal);
        });
        int dx = ox + (boxW - nw) / 2;
        int dy = oy + (boxH - nh) / 2;
        dst.Mutate(ctx => ctx.DrawImage(resized, new Point(dx, dy), 1f));
    }

    private static void ScaleExtractedFrames(List<ExtractedFrame> frames, float ratio)
    {
        var sampler = ratio >= 2f ? KnownResamplers.NearestNeighbor : KnownResamplers.Bicubic;
        foreach (var f in frames)
        {
            int nw = Math.Max(1, (int)Math.Round(f.Image.Width * ratio));
            int nh = Math.Max(1, (int)Math.Round(f.Image.Height * ratio));
            f.Image.Mutate(ctx => ctx.Resize(nw, nh, sampler));
            f.OrigW = Math.Max(1, (int)Math.Round(f.OrigW * ratio));
            f.OrigH = Math.Max(1, (int)Math.Round(f.OrigH * ratio));
            f.TrimX = (int)Math.Round(f.TrimX * ratio);
            f.TrimY = (int)Math.Round(f.TrimY * ratio);
        }
    }

    private static void ExportStage(
        ZipArchive zip,
        FnmmLevel level,
        List<Image<Rgba32>?> fmlPages,
        string slug,
        string songTitle,
        SceneObject? playerObj,
        SceneObject? oppObj,
        SceneObject? gfObj,
        int playerObjIdx,
        int oppObjIdx,
        int gfObjIdx,
        (float OrigW, float OrigH, float EffOX, float EffOY, float AvgScale) bfMetrics,
        (float OrigW, float OrigH, float EffOX, float EffOY, float AvgScale) dadMetrics,
        (float OrigW, float OrigH, float EffOX, float EffOY, float AvgScale) gfMetrics,
        float bpm,
        float worldToVSlice,
        HashSet<string> exportedSprites,
        Dictionary<int, (string Kind, string Name, float OrigW, float OrigH, float EffOX, float EffOY, float AnimScale)> objTargets,
        List<string> hiddenProps,
        List<string> singingProps)
    {
        var props = new List<object>();
        int propIdx = 0;

        for (int i = 0; i < level.Scene.Objects.Count; i++)
        {
            var o = level.Scene.Objects[i];
            if (i == playerObjIdx || i == oppObjIdx || i == gfObjIdx || string.IsNullOrWhiteSpace(o.Spr)) continue;
            // Fixed objects use normalized (0..1) HUD/screen coordinates, not stage world coordinates
            if (o.Fixed) continue;

            float animScale = 1f;
            float animOffX = 0f, animOffY = 0f;
            var groups = new List<(string Prefix, List<ExtractedFrame> Frames, int Fps, bool Loop)>();
            if (level.Sprites.TryGetValue(o.Spr, out var sprPair))
            {
                int startIdx = Math.Clamp((int)(o.Anim ?? 0), 0, Math.Max(0, sprPair.Def.Data.Count - 1));
                if (sprPair.Def.Data.Count > 0)
                {
                    if (sprPair.Def.Data[startIdx].Scale > 0) animScale = sprPair.Def.Data[startIdx].Scale;
                    animOffX = sprPair.Def.Data[startIdx].Offset.X;
                    animOffY = sprPair.Def.Data[startIdx].Offset.Y;
                }

                for (int ai = 0; ai < sprPair.Def.Data.Count; ai++)
                {
                    var ad = sprPair.Def.Data[ai];
                    var frs = ExtractAnimFrames(level, fmlPages, o.Spr, ai);
                    if (frs.Count == 0) continue;
                    float adScale = ad.Scale > 0 ? ad.Scale : animScale;
                    float propRatio = Math.Clamp(adScale / Math.Max(0.01f, animScale), 0.1f, 10f);
                    if (MathF.Abs(propRatio - 1f) > 0.01f)
                        ScaleExtractedFrames(frs, propRatio);
                    float fps = ad.SpdFps
                        ? Math.Clamp(ad.Spd, 1f, 60f)
                        : Math.Clamp(frs.Count / (Math.Max(0.05f, ad.Spd) * (60f / Math.Max(1f, bpm))), 4f, 60f);
                    bool isExtraSinger = (int)o.StrumLine >= 0;
                    bool propLooped = (isExtraSinger && ai >= 1 && ai <= 4) ? false : ad.Loop;
                    groups.Add((ai == 0 ? "idle" : $"anim_{ai}", frs, (int)Math.Round(fps), propLooped));
                }
            }
            else
            {
                var frs = ExtractAnimFrames(level, fmlPages, o.Spr, Math.Max(0, (int)(o.Anim ?? 0)));
                if (frs.Count > 0) groups.Add(("idle", frs, 24, true));
            }

            if (groups.Count == 0) continue;
            exportedSprites.Add(o.Spr);

            string propName = $"prop_{propIdx++}_{ToSlug(o.Spr)}";
            try
            {
                bool isAnim = groups.Count > 1 || groups[0].Frames.Count > 1;
                if (!isAnim)
                {
                    using var pngMs = new MemoryStream();
                    groups[0].Frames[0].Image.SaveAsPng(pngMs);
                    WriteBytes(zip, $"images/stages/{slug}/{propName}.png", pngMs.ToArray());
                }
                else
                {
                    var (pngBytes, xmlText) = PackSparrowAtlas($"{propName}.png", groups.Select(g => (g.Prefix, g.Frames)).ToList());
                    WriteBytes(zip, $"images/stages/{slug}/{propName}.png", pngBytes);
                    WriteText(zip, $"images/stages/{slug}/{propName}.xml", xmlText);
                }

                // Exact SpriteAnimator formula: drawPos = Position - effOffset * absScale * animScale
                var pos = o.GetPosition();
                var scl = o.GetScale();
                var sf = o.GetScrollFactor();
                float vsScaleX = Math.Abs(scl.X) * animScale * worldToVSlice;
                float vsScaleY = Math.Abs(scl.Y) * animScale * worldToVSlice;
                var firstFrame = groups[0].Frames[0];
                float effOX = scl.X < 0 ? (firstFrame.OrigW - animOffX) : animOffX;
                float effOY = scl.Y < 0 ? (firstFrame.OrigH - animOffY) : animOffY;
                float vsX = pos.X * worldToVSlice - effOX * vsScaleX;
                float vsY = pos.Y * worldToVSlice - effOY * vsScaleY;
                objTargets[i] = ("prop", propName, firstFrame.OrigW, firstFrame.OrigH, effOX, effOY, animScale);

                if (!o.Visible) hiddenProps.Add(propName);
                if ((int)o.StrumLine >= 0 && isAnim) singingProps.Add(propName);
                double alphaVal = Math.Round(o.Opacity ?? 1f, 3);
                var propDict = new Dictionary<string, object>
                {
                    ["name"] = propName,
                    ["assetPath"] = $"stages/{slug}/{propName}",
                    ["position"] = new[] { Math.Round(vsX, 1), Math.Round(vsY, 1) },
                    ["scale"] = new[] { Math.Round(vsScaleX, 3), Math.Round(vsScaleY, 3) },
                    ["scroll"] = new[] { Math.Round(sf.X, 3), Math.Round(sf.Y, 3) },
                    ["zIndex"] = i * 10,
                    ["alpha"] = alphaVal,
                    ["flipX"] = scl.X < 0,
                    ["isPixel"] = false,
                    ["danceEvery"] = 0,
                    ["animType"] = "sparrow"
                };
                if (isAnim)
                {
                    int startAnim = Math.Clamp((int)(o.Anim ?? 0), 0, groups.Count - 1);
                    propDict["startingAnimation"] = groups[startAnim].Prefix;
                    propDict["animations"] = groups.Select(g => new
                    {
                        name = g.Prefix,
                        prefix = $"{g.Prefix}_",
                        frameRate = g.Fps,
                        looped = g.Loop,
                        flipX = false,
                        flipY = false
                    }).ToList();
                }
                else
                {
                    propDict["animations"] = Array.Empty<object>();
                }
                props.Add(propDict);
            }
            finally
            {
                foreach (var g in groups)
                    foreach (var f in g.Frames) f.Dispose();
            }
        }

        if (props.Count == 0 && level.LooseImages.Count > 0)
        {
            var firstBg = level.LooseImages.FirstOrDefault(kv => kv.Value is { Length: > 0 });
            if (firstBg.Value != null)
            {
                props.Add(new Dictionary<string, object>
                {
                    ["name"] = "prop_bg",
                    ["assetPath"] = $"stages/{slug}/loose/{ToSlug(firstBg.Key)}",
                    ["position"] = new[] { 0.0, 0.0 },
                    ["scale"] = new[] { 1.0, 1.0 },
                    ["scroll"] = new[] { 1.0, 1.0 },
                    ["zIndex"] = 0,
                    ["alpha"] = 1.0
                });
            }
        }

        double baseZoom = level.Scene.Cameras.Count > 0 && level.Scene.Cameras[0].Scale > 0
            ? Math.Round(Math.Clamp(1.0 / level.Scene.Cameras[0].Scale, 0.4, 2.5), 3)
            : 1.0;

        // Exact conversion: topLeft = pos * K - effOffset * avgScale; feet = (topLeftX + W/2, topLeftY + H)
        static double[] ToVSliceFeet(SceneObject? obj, (float OrigW, float OrigH, float EffOX, float EffOY, float AvgScale) m, float defX, float defY, float k)
        {
            if (obj == null || m.OrigW <= 0f) return new[] { Math.Round(defX * k, 1), Math.Round(defY * k, 1) };
            var pos = obj.GetPosition();
            float baseX = obj.Fixed ? pos.X * 1280f : pos.X * k;
            float baseY = obj.Fixed ? pos.Y * 720f : pos.Y * k;
            float topX = baseX - m.EffOX * m.AvgScale;
            float topY = baseY - m.EffOY * m.AvgScale;
            return new[]
            {
                Math.Round(topX + (m.OrigW * m.AvgScale) * 0.5f, 1),
                Math.Round(topY + (m.OrigH * m.AvgScale), 1)
            };
        }

        var bfFeet = ToVSliceFeet(playerObj, bfMetrics, 1485, 950, worldToVSlice);
        var dadFeet = ToVSliceFeet(oppObj, dadMetrics, 500, 950, worldToVSlice);
        var gfFeet = ToVSliceFeet(gfObj, gfMetrics, 1080, 850, worldToVSlice);

        WriteJson(zip, $"data/stages/{slug}.json", new
        {
            version = "1.0.0",
            name = songTitle,
            directory = "shared",
            cameraZoom = baseZoom,
            props,
            characters = new
            {
                dad = new { zIndex = oppObjIdx >= 0 ? oppObjIdx * 10 : 200, position = dadFeet, cameraOffsets = new[] { 0, 0 } },
                bf = new { zIndex = playerObjIdx >= 0 ? playerObjIdx * 10 : 300, position = bfFeet, cameraOffsets = new[] { 0, 0 } },
                gf = new { zIndex = gfObjIdx >= 0 ? gfObjIdx * 10 : 100, position = gfFeet, cameraOffsets = new[] { 0, 0 } }
            }
        });
    }

    private static List<ExtractedFrame> ExtractAnimFrames(
        FnmmLevel level,
        List<Image<Rgba32>?> fmlPages,
        string sprName,
        int animIdx)
    {
        var result = new List<ExtractedFrame>();
        if (!level.Sprites.TryGetValue(sprName, out var pair))
        {
            if (animIdx == 0 && level.LooseImages.TryGetValue(sprName, out var looseBytes) && looseBytes is { Length: > 0 })
            {
                try
                {
                    var img = SixLabors.ImageSharp.Image.Load<Rgba32>(looseBytes);
                    result.Add(new ExtractedFrame { Image = img, OrigW = img.Width, OrigH = img.Height });
                }
                catch { }
            }
            return result;
        }
        var (def, rawFrames) = pair;
        if (animIdx < 0 || animIdx >= def.Data.Count) return result;
        var anim = def.Data[animIdx];

        if (level.Fml != null && level.Fml.Owns(sprName, rawFrames))
        {
            var rects = level.Fml.BuildFrameRects(sprName, animIdx);
            foreach (var r in rects)
            {
                if (r.AtlasIndex < 0 || r.AtlasIndex >= fmlPages.Count) continue;
                var page = fmlPages[r.AtlasIndex];
                if (page == null || r.Width <= 0 || r.Height <= 0) continue;
                int rx = Math.Clamp(r.X, 0, Math.Max(0, page.Width - 1));
                int ry = Math.Clamp(r.Y, 0, Math.Max(0, page.Height - 1));
                int rw = Math.Clamp(r.Width, 1, page.Width - rx);
                int rh = Math.Clamp(r.Height, 1, page.Height - ry);
                var crop = page.Clone(ctx => ctx.Crop(new Rectangle(rx, ry, rw, rh)));
                result.Add(new ExtractedFrame
                {
                    Image = crop,
                    TrimX = r.TrimX,
                    TrimY = r.TrimY,
                    OrigW = r.OrigWidth > 0 ? r.OrigWidth : rw,
                    OrigH = r.OrigHeight > 0 ? r.OrigHeight : rh
                });
            }
            return result;
        }

        int texIdx = anim.TextureIndex >= 0
            ? anim.TextureIndex
            : ((int)def.Type == 2 ? 0 : animIdx);
        byte[]? pngBytes = rawFrames.ElementAtOrDefault(texIdx);
        if ((pngBytes == null || pngBytes.Length == 0) && rawFrames.Count == 1)
            pngBytes = rawFrames[0];
        if (pngBytes == null || pngBytes.Length == 0) return result;

        try
        {
            using var strip = SixLabors.ImageSharp.Image.Load<Rgba32>(pngBytes);
            int num = (int)def.Type == 3 ? 1 : Math.Max(1, anim.FrameCount);
            int fw = Math.Max(1, strip.Width / num);
            int fh = strip.Height;
            for (int fi = 0; fi < num; fi++)
            {
                int sx = Math.Min(strip.Width - 1, fi * fw);
                int cw = Math.Clamp(fw, 1, strip.Width - sx);
                var frameImg = strip.Clone(ctx => ctx.Crop(new Rectangle(sx, 0, cw, fh)));
                result.Add(new ExtractedFrame
                {
                    Image = frameImg,
                    TrimX = 0,
                    TrimY = 0,
                    OrigW = cw,
                    OrigH = fh
                });
            }
        }
        catch { }

        return result;
    }

    private static (byte[] PngBytes, string XmlText) PackSparrowAtlas(
        string imagePath,
        List<(string Prefix, List<ExtractedFrame> Frames)> groups)
    {
        const int maxW = 4096;
        const int pad = 2;

        int curX = 0, curY = 0, shelfH = 0, atlasW = 1, atlasH = 1;
        var placements = new List<(string SubName, ExtractedFrame Frame, int X, int Y)>();

        foreach (var (prefix, frames) in groups)
        {
            for (int i = 0; i < frames.Count; i++)
            {
                var f = frames[i];
                int w = Math.Max(1, f.Image.Width);
                int h = Math.Max(1, f.Image.Height);
                if (curX > 0 && curX + w > maxW)
                {
                    curX = 0;
                    curY += shelfH + pad;
                    shelfH = 0;
                }
                placements.Add(($"{prefix}_{i:D4}", f, curX, curY));
                atlasW = Math.Max(atlasW, curX + w);
                atlasH = Math.Max(atlasH, curY + h);
                curX += w + pad;
                if (h > shelfH) shelfH = h;
            }
        }

        using var atlas = new Image<Rgba32>(atlasW, atlasH);
        var xml = new StringBuilder();
        xml.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        xml.AppendLine($"<TextureAtlas imagePath=\"{EscapeXml(imagePath)}\">");

        foreach (var (subName, f, x, y) in placements)
        {
            atlas.Mutate(ctx => ctx.DrawImage(f.Image, new Point(x, y), 1f));
            xml.Append("  <SubTexture name=\"").Append(EscapeXml(subName))
               .Append("\" x=\"").Append(x)
               .Append("\" y=\"").Append(y)
               .Append("\" width=\"").Append(f.Image.Width)
               .Append("\" height=\"").Append(f.Image.Height)
               .Append("\" frameX=\"").Append(-f.TrimX)
               .Append("\" frameY=\"").Append(-f.TrimY)
               .Append("\" frameWidth=\"").Append(f.OrigW)
               .Append("\" frameHeight=\"").Append(f.OrigH)
               .AppendLine("\"/>");
        }

        xml.AppendLine("</TextureAtlas>");

        using var pngMs = new MemoryStream();
        atlas.SaveAsPng(pngMs);
        return (pngMs.ToArray(), xml.ToString());
    }

    private static int GuessCameraCharacter(FnmmLevel level, int camIdx, SceneObject? playerObj, SceneObject? oppObj)
    {
        if (camIdx < 0 || camIdx >= level.Scene.Cameras.Count) return 0;
        if (playerObj == null && oppObj == null) return 0;
        if (playerObj == null) return 1;
        if (oppObj == null) return 0;

        var cam = level.Scene.Cameras[camIdx];
        var pPos = playerObj.GetPosition();
        var oPos = oppObj.GetPosition();
        float dp = MathF.Pow(cam.X - pPos.X, 2) + MathF.Pow(cam.Y - pPos.Y, 2);
        float do2 = MathF.Pow(cam.X - oPos.X, 2) + MathF.Pow(cam.Y - oPos.Y, 2);
        return dp <= do2 ? 0 : 1;
    }

    private static void EmitVSliceAction(
        FnmmLevel level,
        List<object> chartEvents,
        Dictionary<int, (string Kind, string Name, float OrigW, float OrigH, float EffOX, float EffOY, float AnimScale)> objTargets,
        Dictionary<string, string> sprToCharId,
        SceneObject? playerObj,
        SceneObject? oppObj,
        float bpm,
        float worldToVSlice,
        double tMs,
        EventAction act,
        int depth,
        ref float lastCamScale,
        bool skipCameraSetZoom = false)
    {
        if (act == null || string.IsNullOrEmpty(act.Type) || depth > 3) return;
        var p = act.Props;

        if (act.Type == "RunActionPack")
        {
            int packIdx = (int)(p.ActionPack ?? p.Target ?? -1f);
            if (packIdx >= 0 && packIdx < level.Events.ActionPacks.Count)
            {
                var packActs = level.Events.ActionPacks[packIdx].Actions;
                bool packHasZoom = skipCameraSetZoom || packActs.Any(a => a.Type == "CameraZoom");
                foreach (var sub in packActs)
                    EmitVSliceAction(level, chartEvents, objTargets, sprToCharId, playerObj, oppObj, bpm, worldToVSlice, tMs, sub, depth + 1, ref lastCamScale, packHasZoom);
            }
            return;
        }

        if (act.Type == "CameraSet")
        {
            int camIdx = Math.Clamp((int)Math.Round(p.Target ?? 0f), 0, Math.Max(0, level.Scene.Cameras.Count - 1));
            float durSec = ResolveActionDuration(p, bpm, 0.5f);
            int steps = Math.Clamp((int)Math.Round(durSec / (15f / bpm)), 1, 32);
            string ease = string.IsNullOrEmpty(p.EasingType) || p.EasingType == "default" ? "CLASSIC" : MapVSliceEase(p.EasingType);

            if (camIdx >= 0 && camIdx < level.Scene.Cameras.Count)
            {
                var cam = level.Scene.Cameras[camIdx];
                chartEvents.Add(new
                {
                    t = tMs,
                    e = "FocusCamera",
                    v = new
                    {
                        @char = -1,
                        x = Math.Round(cam.X * worldToVSlice, 1),
                        y = Math.Round(cam.Y * worldToVSlice, 1),
                        duration = ease == "CLASSIC" ? 4 : steps,
                        ease
                    }
                });
                // Only emit ZoomCamera from CameraSet if the camera preset's Scale actually changed,
                // so panning between two cameras with the same Scale never overrides an active CameraZoom!
                if (!skipCameraSetZoom && cam.Scale > 0f && MathF.Abs(cam.Scale - lastCamScale) > 0.01f)
                {
                    lastCamScale = cam.Scale;
                    chartEvents.Add(new
                    {
                        t = tMs,
                        e = "ZoomCamera",
                        v = new
                        {
                            zoom = Math.Round(Math.Clamp(1.0 / cam.Scale, 0.4, 2.5), 3),
                            duration = steps,
                            mode = "direct",
                            ease = MapVSliceEase(p.EasingType)
                        }
                    });
                }
            }
            else
            {
                int targetChar = GuessCameraCharacter(level, camIdx, playerObj, oppObj);
                chartEvents.Add(new { t = tMs, e = "FocusCamera", v = new { @char = targetChar, duration = ease == "CLASSIC" ? 4 : steps, ease } });
            }
            return;
        }

        if (act.Type == "CameraZoom")
        {
            float zv = Math.Max(0.25f, p.ValueFloat ?? 1f);
            double vsliceZoom = Math.Round(Math.Clamp(1.0 / zv, 0.4, 2.5), 3);
            float durSec = ResolveActionDuration(p, bpm, 0f);
            int steps = Math.Clamp((int)Math.Round(durSec / (15f / bpm)), 1, 32);
            chartEvents.Add(new
            {
                t = tMs,
                e = "ZoomCamera",
                v = new { zoom = vsliceZoom, duration = steps, mode = "direct", ease = MapVSliceEase(p.EasingType) }
            });
            return;
        }

        int objIdx = (int)(p.Object ?? -1f);
        objTargets.TryGetValue(objIdx, out var target);
        string tKind = target.Kind ?? "";
        string tName = target.Name ?? "";

        switch (act.Type)
        {
            case "ObjectVisibilitySet":
                if (!string.IsNullOrEmpty(tKind))
                    chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "vis", tKind, tName, val = p.Value ?? p.VisibleBool ?? true } });
                break;

            case "ObjectOpacitySet":
                if (!string.IsNullOrEmpty(tKind))
                {
                    float alpha = Math.Clamp(p.ValueFloat ?? p.Alpha ?? 1f, 0f, 1f);
                    float dur = ResolveActionDuration(p, bpm, 0f);
                    chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "alpha", tKind, tName, val = Math.Round(alpha, 3), dur = Math.Round(dur, 3), ease = MapVSliceEase(p.EasingType) } });
                }
                break;

            case "ObjectAnimationSet":
                if (!string.IsNullOrEmpty(tKind))
                {
                    int ai = Math.Max(0, (int)(p.Anim ?? 0f));
                    string animName = tKind == "prop"
                        ? (ai == 0 ? "idle" : $"anim_{ai}")
                        : (ai < CharAnimNames.Length ? CharAnimNames[ai] : $"extra_{ai}");
                    chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "anim", tKind, tName, anim = animName } });
                }
                break;

            case "ObjectBlendColor":
                if (!string.IsNullOrEmpty(tKind))
                {
                    int r = Math.Clamp((int)Math.Round(p.ColorR ?? 255f), 0, 255);
                    int g = Math.Clamp((int)Math.Round(p.ColorG ?? 255f), 0, 255);
                    int b = Math.Clamp((int)Math.Round(p.ColorB ?? 255f), 0, 255);
                    chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "tint", tKind, tName, r, g, b } });
                }
                break;

            case "ObjectTransformSet":
            case "ObjectPositionSet":
                if (!string.IsNullOrEmpty(tKind) && objIdx >= 0 && objIdx < level.Scene.Objects.Count)
                {
                    var scObj = level.Scene.Objects[objIdx];
                    if (scObj.Transform is { Count: > 0 })
                    {
                        int ti = Math.Clamp((int)(p.Transform ?? p.Position ?? 0f), 0, scObj.Transform.Count - 1);
                        var tr = scObj.Transform[ti];
                        float sx = Math.Abs(tr.Scale.X) * target.AnimScale * worldToVSlice;
                        float sy = Math.Abs(tr.Scale.Y) * target.AnimScale * worldToVSlice;
                        float vsX = tr.Position.X * worldToVSlice - target.EffOX * sx;
                        float vsY = tr.Position.Y * worldToVSlice - target.EffOY * sy;
                        float dur = ResolveActionDuration(p, bpm, 0f);
                        chartEvents.Add(new
                        {
                            t = tMs,
                            e = "FmmEvent",
                            v = new
                            {
                                kind = "move",
                                tKind,
                                tName,
                                x = Math.Round(vsX, 1),
                                y = Math.Round(vsY, 1),
                                sx = Math.Round(sx, 3),
                                sy = Math.Round(sy, 3),
                                dur = Math.Round(dur, 3),
                                ease = MapVSliceEase(p.Interpolation ?? p.EasingType)
                            }
                        });
                    }
                }
                break;

            case "ScreenFlash":
            {
                int r = Math.Clamp((int)Math.Round(p.ColorR ?? 255f), 0, 255);
                int g = Math.Clamp((int)Math.Round(p.ColorG ?? 255f), 0, 255);
                int b = Math.Clamp((int)Math.Round(p.ColorB ?? 255f), 0, 255);
                float dur = Math.Clamp(p.Duration ?? 0.4f, 0.05f, 3f);
                chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "flash", r, g, b, dur = Math.Round(dur, 3) } });
                break;
            }

            case "CameraShake":
            {
                float strength = Math.Clamp((p.Strength ?? 10f) / 1000f, 0.002f, 0.06f);
                float dur = Math.Clamp(p.Duration ?? 0.25f, 0.05f, 3f);
                chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "shake", intensity = Math.Round(strength, 4), dur = Math.Round(dur, 3) } });
                break;
            }

            case "PlayerHealth":
            {
                float delta = (p.ValueFloat ?? 0f) / 15f; // FMM 0..30 -> FNF 0..2
                string op = p.Operation ?? "remove";
                chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "health", op, val = Math.Round(delta, 3) } });
                break;
            }

            case "GUI":
                chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "gui", val = p.Value ?? p.VisibleBool ?? true } });
                break;

            case "BarIconChange":
                if (!string.IsNullOrWhiteSpace(p.Sprite))
                {
                    int slot = (int)Math.Round(p.Target ?? 0f);
                    string icId = $"{ToSlug(level.LevelName)}-{ToSlug(p.Sprite)}";
                    chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "icon", slot, id = icId } });
                }
                break;

            case "ObjectSpriteSet":
                if ((tKind == "bf" || tKind == "dad" || tKind == "gf") && !string.IsNullOrWhiteSpace(p.Sprite) &&
                    sprToCharId.TryGetValue(p.Sprite, out var newCharId))
                {
                    chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "swapChar", tKind, charId = newCharId } });
                }
                break;
        }
    }

    private static IEnumerable<EventAction> EnumerateAllActions(FnmmLevel level)
    {
        foreach (var ev in level.Events.Events)
            foreach (var a in ev.Actions)
                yield return a;
        foreach (var pack in level.Events.ActionPacks)
            foreach (var a in pack.Actions)
                yield return a;
    }

    private static float ResolveActionDuration(EventActionProps p, float bpm, float defSec)
    {
        float d = p.TransitionTime ?? p.Duration ?? defSec;
        if (d < 0f) d = defSec;
        if ((p.TransitionTimeUnit ?? p.TimeUnit ?? "seconds") == "beats")
            d *= 60f / Math.Max(1f, bpm);
        return Math.Max(0f, d);
    }

    private static string ToPascalId(string slug)
    {
        var sb = new StringBuilder();
        bool upperNext = true;
        foreach (char c in slug)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(upperNext ? char.ToUpperInvariant(c) : c);
                upperNext = false;
            }
            else upperNext = true;
        }
        return sb.Length > 0 ? sb.ToString() : "FmmSong";
    }

    private static string BuildFmmStageScript(string slug, List<string> hiddenProps, List<string> singingProps, bool hideBf, bool hideDad, bool hideGf)
    {
        string clsName = ToPascalId(slug) + "Stage";
        string hiddenArr = hiddenProps.Count == 0
            ? "[]"
            : "[" + string.Join(", ", hiddenProps.Select(n => $"'{n}'")) + "]";
        string singingArr = singingProps.Count == 0
            ? "[]"
            : "[" + string.Join(", ", singingProps.Select(n => $"'{n}'")) + "]";

        return $$"""
import funkin.play.stage.Stage;
import funkin.play.PlayState;
import funkin.play.character.CharacterDataParser;
import funkin.play.character.CharacterType;
import flixel.tweens.FlxTween;
import flixel.tweens.FlxEase;
import flixel.util.FlxColor;

class {{clsName}} extends Stage {
  var hiddenProps:Array<String> = {{hiddenArr}};
  var singingProps:Array<String> = {{singingArr}};

  public function new() {
    super('{{slug}}');
  }

  function applyInitialVisibility():Void {
    for (pName in hiddenProps) {
      var p = getNamedProp(pName);
      if (p != null) p.visible = false;
    }
    {{(hideBf ? "var bf = getBoyfriend(); if (bf != null) bf.visible = false;" : "")}}
    {{(hideDad ? "var dad = getDad(); if (dad != null) dad.visible = false;" : "")}}
    {{(hideGf ? "var gf = getGirlfriend(); if (gf != null) gf.visible = false;" : "")}}
  }

  public override function buildStage():Void {
    super.buildStage();
    applyInitialVisibility();
  }

  public override function onCountdownStart(event):Void {
    super.onCountdownStart(event);
    applyInitialVisibility();
  }

  public override function onSongRetry(event):Void {
    super.onSongRetry(event);
    applyInitialVisibility();
  }

  public override function onBeatHit(event):Void {
    super.onBeatHit(event);
    for (pName in singingProps) {
      var p:Dynamic = getNamedProp(pName);
      if (p != null && p.visible) {
        var cur = (p.animation != null) ? p.animation.curAnim : null;
        if (cur == null || cur.name == 'idle' || cur.finished) {
          try { p.playAnimation('idle', true, false); } catch (e:Dynamic) {
            if (p.animation != null) p.animation.play('idle', true);
          }
        }
      }
    }
  }

  function resolveTarget(tKind:String, tName:String):Dynamic {
    if (tKind == 'bf') return getBoyfriend();
    if (tKind == 'dad') return getDad();
    if (tKind == 'gf') return getGirlfriend();
    if (tKind == 'prop') return getNamedProp(tName);
    return null;
  }

  function resolveEase(name:String):Float->Float {
    switch (name) {
      case 'circOut': return FlxEase.circOut;
      case 'quadOut': return FlxEase.quadOut;
      case 'cubicOut': return FlxEase.cubicOut;
      case 'sineOut': return FlxEase.sineOut;
      case 'expoOut': return FlxEase.expoOut;
      case 'bounceOut': return FlxEase.bounceOut;
      case 'elasticOut': return FlxEase.elasticOut;
      default: return FlxEase.linear;
    }
  }

  public override function onSongEvent(scriptEvent):Void {
    super.onSongEvent(scriptEvent);
    if (scriptEvent == null || scriptEvent.eventData == null) return;
    if (scriptEvent.eventData.eventKind != 'FmmEvent') return;

    var ps = PlayState.instance;
    var v = scriptEvent.eventData.value;
    if (ps == null || v == null) return;

    var kind:String = v.kind;

    if (kind == 'flash') {
      if (ps.camGame != null) ps.camGame.flash(FlxColor.fromRGB(Std.int(v.r), Std.int(v.g), Std.int(v.b), 255), v.dur, null, true);
      return;
    }
    if (kind == 'shake') {
      if (ps.camGame != null) ps.camGame.shake(v.intensity, v.dur);
      return;
    }
    if (kind == 'gui') {
      if (ps.camHUD != null) ps.camHUD.visible = (v.val == true);
      return;
    }
    if (kind == 'health') {
      var h:Float = ps.health;
      if (v.op == 'set') h = v.val;
      else if (v.op == 'add') h += v.val;
      else h -= v.val;
      ps.health = Math.max(0.02, Math.min(2.0, h));
      return;
    }
    if (kind == 'icon') {
      var ic:Dynamic = (v.slot == 1) ? ps.iconP1 : ps.iconP2;
      if (ic != null) {
        try { ic.configure({ id: v.id, scale: 1.0, flipX: (v.slot == 1), isPixel: false }); } catch (e:Dynamic) {}
      }
      return;
    }
    if (kind == 'swapChar') {
      var newChar = CharacterDataParser.fetchCharacter(v.charId);
      if (newChar == null) return;
      var oldChar:Dynamic = resolveTarget(v.tKind, '');
      var prevColor:Int = (oldChar != null) ? oldChar.color : 0xFFFFFF;
      var cType = (v.tKind == 'bf') ? CharacterType.BF : ((v.tKind == 'gf') ? CharacterType.GF : CharacterType.DAD);
      if (oldChar != null) remove(oldChar);
      addCharacter(newChar, cType);
      newChar.visible = true;
      newChar.alpha = 1.0;
      newChar.color = prevColor;
      refresh();
      return;
    }

    var obj:Dynamic = resolveTarget(v.tKind, v.tName);
    if (obj == null) return;

    if (kind == 'vis') {
      var show:Bool = (v.val == true);
      obj.visible = show;
      if (show && obj.alpha <= 0.001) obj.alpha = 1.0;
    } else if (kind == 'alpha') {
      if (v.dur > 0.01) FlxTween.tween(obj, { alpha: v.val }, v.dur, { ease: resolveEase(v.ease) });
      else obj.alpha = v.val;
    } else if (kind == 'sing') {
      try {
        obj.playAnimation(v.anim, true, false);
      } catch (e:Dynamic) {
        if (obj.animation != null) obj.animation.play(v.anim, true);
      }
    } else if (kind == 'anim') {
      try {
        obj.playAnimation(v.anim, true, v.anim != 'idle');
      } catch (e:Dynamic) {
        if (obj.animation != null) obj.animation.play(v.anim, true);
      }
    } else if (kind == 'tint') {
      obj.color = FlxColor.fromRGB(Std.int(v.r), Std.int(v.g), Std.int(v.b), 255);
    } else if (kind == 'move') {
      var scaleChanged:Bool = obj.scale != null && (Math.abs(obj.scale.x - v.sx) > 0.005 || Math.abs(obj.scale.y - v.sy) > 0.005);
      if (v.dur > 0.01) {
        FlxTween.tween(obj, { x: v.x, y: v.y }, v.dur, { ease: resolveEase(v.ease) });
        if (scaleChanged) FlxTween.tween(obj.scale, { x: v.sx, y: v.sy }, v.dur, { ease: resolveEase(v.ease) });
      } else {
        obj.x = v.x;
        obj.y = v.y;
        if (scaleChanged) {
          obj.scale.set(v.sx, v.sy);
          if (obj.updateHitbox != null) obj.updateHitbox();
        }
      }
    }
  }
}
""";
    }

    private static string MapVSliceEase(string? fmmEase) => (fmmEase ?? "linear").ToLowerInvariant() switch
    {
        "circ" => "circOut",
        "quad" => "quadOut",
        "cubic" => "cubicOut",
        "sine" => "sineOut",
        "expo" => "expoOut",
        "bounce" => "bounceOut",
        "elastic" => "elasticOut",
        "default" => "expoOut",
        _ => "linear"
    };

    private static string ToSlug(string text)
    {
        var sb = new StringBuilder();
        bool lastDash = false;
        foreach (char ch in text.ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        string s = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(s) ? "fmm-song" : s;
    }

    private static string EscapeXml(string s) =>
        s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static void WriteJson(ZipArchive zip, string entryPath, object obj)
    {
        string json = JsonSerializer.Serialize(obj, JsonOpts);
        WriteText(zip, entryPath, json);
    }

    private static void WriteText(ZipArchive zip, string entryPath, string text) =>
        WriteBytes(zip, entryPath, Encoding.UTF8.GetBytes(text));

    private static void WriteBytes(ZipArchive zip, string entryPath, byte[] bytes)
    {
        var entry = zip.CreateEntry(entryPath, CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }
}
