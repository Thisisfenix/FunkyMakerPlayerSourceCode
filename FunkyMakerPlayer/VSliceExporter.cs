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
        public string? DedupKey { get; set; }

        public void Dispose() => Image?.Dispose();
    }

    private sealed class HudSpriteSpec
    {
        public string Name { get; set; } = "";
        public string AssetPath { get; set; } = "";
        public List<string> ExtraAssetPaths { get; set; } = new();
        public bool IsAnim { get; set; }
        public string StartAnim { get; set; } = "idle";
        public List<(string Name, string Prefix, int Fps, bool Looped)> Anims { get; set; } = new();
        public double X { get; set; }
        public double Y { get; set; }
        public double ScaleX { get; set; } = 1.0;
        public double ScaleY { get; set; } = 1.0;
        public bool FlipX { get; set; }
        public bool IsPixel { get; set; }
        public double Alpha { get; set; } = 1.0;
        public bool Visible { get; set; } = true;
        public int R { get; set; } = 255;
        public int G { get; set; } = 255;
        public int B { get; set; } = 255;
    }

    private sealed class MultiPagePropSpec
    {
        public string Name { get; set; } = "";
        public string AssetPath { get; set; } = "";
        public List<string> ExtraAssetPaths { get; set; } = new();
        public string StartAnim { get; set; } = "idle";
        public List<(string Name, string Prefix, int Fps, bool Looped)> Anims { get; set; } = new();
    }

    private sealed class InitialTargetState
    {
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Visible { get; set; } = true;
        public double Alpha { get; set; } = 1.0;
        public int R { get; set; } = 255;
        public int G { get; set; } = 255;
        public int B { get; set; } = 255;
    }

    private sealed class ExtraCharSpec
    {
        public string Name { get; set; } = "";
        public string CharId { get; set; } = "";
        public double FeetX { get; set; }
        public double FeetY { get; set; }
        public int ZIndex { get; set; }
        public double ScrollX { get; set; } = 1.0;
        public double ScrollY { get; set; } = 1.0;
        public bool Visible { get; set; } = true;
        public double Alpha { get; set; } = 1.0;
        public int R { get; set; } = 255;
        public int G { get; set; } = 255;
        public int B { get; set; } = 255;
    }

    private sealed class SwapCharInfo
    {
        public string CharId { get; set; } = "";
        public float OrigW { get; set; }
        public float OrigH { get; set; }
        public float EffOX { get; set; }
        public float EffOY { get; set; }
        public float AvgScale { get; set; }
    }

    private sealed class SwapPropInfo
    {
        public string AssetPath { get; set; } = "";
        public List<string> ExtraAssetPaths { get; set; } = new();
        public bool IsAnim { get; set; }
        public int OrigW { get; set; }
        public int OrigH { get; set; }
        public float AnimScale { get; set; } = 1f;
        public float AnimOffX { get; set; }
        public float AnimOffY { get; set; }
        public float AtlasDownscale { get; set; } = 1f;
        public bool IsPixel { get; set; }
        public List<(string Name, string Prefix, int Fps, bool Looped)> Anims { get; set; } = new();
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
                var charSwaps = new Dictionary<(int ObjIdx, string SprName), SwapCharInfo>();
                var sprToCharInfo = new Dictionary<string, SwapCharInfo>(StringComparer.OrdinalIgnoreCase);

                // Exclude Fixed (HUD) objects from world-space bf/dad/gf slots; Fixed objects always live on camHUD!
                int playerObjIdx = level.Scene.Objects.FindIndex(o => !o.Fixed && (int)o.StrumLine == 0 && o.Visible && !string.IsNullOrWhiteSpace(o.Spr));
                if (playerObjIdx < 0) playerObjIdx = level.Scene.Objects.FindIndex(o => !o.Fixed && (int)o.StrumLine == 0 && !string.IsNullOrWhiteSpace(o.Spr));
                int oppObjIdx = level.Scene.Objects.FindIndex(o => !o.Fixed && (int)o.StrumLine == 1 && o.Visible && !string.IsNullOrWhiteSpace(o.Spr));
                if (oppObjIdx < 0) oppObjIdx = level.Scene.Objects.FindIndex(o => !o.Fixed && (int)o.StrumLine == 1 && !string.IsNullOrWhiteSpace(o.Spr));
                int gfObjIdx = level.Scene.Objects.FindIndex(o => !o.Fixed && (int)o.StrumLine == 2 && o.Visible && !string.IsNullOrWhiteSpace(o.Spr));
                if (gfObjIdx < 0) gfObjIdx = level.Scene.Objects.FindIndex(o => !o.Fixed && (int)o.StrumLine == 2 && !string.IsNullOrWhiteSpace(o.Spr));

                var playerObj = playerObjIdx >= 0 ? level.Scene.Objects[playerObjIdx] : null;
                var oppObj = oppObjIdx >= 0 ? level.Scene.Objects[oppObjIdx] : null;
                var gfObj = gfObjIdx >= 0 ? level.Scene.Objects[gfObjIdx] : null;

                var usedCharIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string MakeUniqueCharId(string? sprName, string fallbackRole)
                {
                    string baseId = $"{slug}-{ToSlug(string.IsNullOrWhiteSpace(sprName) ? fallbackRole : sprName)}";
                    string id = baseId;
                    int n = 2;
                    while (!usedCharIds.Add(id)) id = $"{baseId}-{n++}";
                    return id;
                }

                string playerCharId = playerObj != null ? MakeUniqueCharId(playerObj.Spr, "player") : "bf";
                string oppCharId = oppObj != null ? MakeUniqueCharId(oppObj.Spr, "opponent") : "dad";
                string gfCharId = gfObj != null ? MakeUniqueCharId(gfObj.Spr, "gf") : "";

                float bpm = level.Data.EffectiveBpm > 0 ? level.Data.EffectiveBpm : 120f;
                const float WorldToVSlice = 1280f / 1920f; // FMM 1920x1080 -> V-Slice 1280x720

                (float OrigW, float OrigH, float EffOX, float EffOY, float AvgScale) bfMetrics = default, dadMetrics = default, gfMetrics = default;
                if (playerObj != null)
                {
                    await Report(0.24f, $"Exportando personaje jugador ({playerObj.Spr})...");
                    bfMetrics = ExportCharacter(zip, level, fmlPages, playerObj.Spr, playerObj.GetScale(), playerCharId, isPlayer: true, bpm, level.Scene.Icons.ElementAtOrDefault(1), WorldToVSlice);
                    exportedSprites.Add(playerObj.Spr);
                    var info = new SwapCharInfo { CharId = playerCharId, OrigW = bfMetrics.OrigW, OrigH = bfMetrics.OrigH, EffOX = bfMetrics.EffOX, EffOY = bfMetrics.EffOY, AvgScale = bfMetrics.AvgScale };
                    charSwaps[(playerObjIdx, playerObj.Spr)] = info;
                    sprToCharInfo[playerObj.Spr] = info;
                }
                if (oppObj != null)
                {
                    await Report(0.34f, $"Exportando oponente ({oppObj.Spr})...");
                    dadMetrics = ExportCharacter(zip, level, fmlPages, oppObj.Spr, oppObj.GetScale(), oppCharId, isPlayer: false, bpm, level.Scene.Icons.ElementAtOrDefault(0), WorldToVSlice);
                    exportedSprites.Add(oppObj.Spr);
                    var info = new SwapCharInfo { CharId = oppCharId, OrigW = dadMetrics.OrigW, OrigH = dadMetrics.OrigH, EffOX = dadMetrics.EffOX, EffOY = dadMetrics.EffOY, AvgScale = dadMetrics.AvgScale };
                    charSwaps[(oppObjIdx, oppObj.Spr)] = info;
                    sprToCharInfo[oppObj.Spr] = info;
                }
                if (gfObj != null)
                {
                    await Report(0.42f, $"Exportando GF ({gfObj.Spr})...");
                    gfMetrics = ExportCharacter(zip, level, fmlPages, gfObj.Spr, gfObj.GetScale(), gfCharId, isPlayer: false, bpm, null, WorldToVSlice);
                    exportedSprites.Add(gfObj.Spr);
                    var info = new SwapCharInfo { CharId = gfCharId, OrigW = gfMetrics.OrigW, OrigH = gfMetrics.OrigH, EffOX = gfMetrics.EffOX, EffOY = gfMetrics.EffOY, AvgScale = gfMetrics.AvgScale };
                    charSwaps[(gfObjIdx, gfObj.Spr)] = info;
                    sprToCharInfo[gfObj.Spr] = info;
                }

                foreach (var ic in level.Scene.Icons)
                    if (!string.IsNullOrWhiteSpace(ic)) exportedSprites.Add(ic);

                // Export any extra icons referenced by BarIconChange events (including ActionPacks)
                // and collect EVERY (objIdx, sprite) referenced by ObjectSpriteSet
                var swapCharRequests = new List<(int ObjIdx, string SprName, Vec2 Scale, bool IsPlayer)>();
                var swapCharReqSeen = new HashSet<(int, string)>();
                var swapPropSprites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var singingSwapPropSprites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                        if (oi >= 0 && oi < level.Scene.Objects.Count)
                        {
                            var scObj = level.Scene.Objects[oi];
                            bool isCharObj = oi == playerObjIdx || oi == oppObjIdx || oi == gfObjIdx ||
                                ((int)scObj.StrumLine >= 0 && !scObj.Fixed && level.Sprites.TryGetValue(scObj.Spr, out var initSp) && initSp.Def.Data.Count >= 4);
                            if (isCharObj)
                            {
                                string keySpr = a.Props.Sprite;
                                if (swapCharReqSeen.Add((oi, keySpr.ToLowerInvariant())))
                                    swapCharRequests.Add((oi, keySpr, scObj.GetScale(), oi == playerObjIdx || (int)scObj.StrumLine == 0));
                            }
                            else
                            {
                                swapPropSprites.Add(a.Props.Sprite);
                                if (!string.IsNullOrWhiteSpace(scObj.Spr)) swapPropSprites.Add(scObj.Spr);
                                if ((int)scObj.StrumLine >= 0)
                                {
                                    singingSwapPropSprites.Add(a.Props.Sprite);
                                    if (!string.IsNullOrWhiteSpace(scObj.Spr)) singingSwapPropSprites.Add(scObj.Spr);
                                }
                            }
                        }
                    }
                }

                await Report(0.52f, "Exportando escenario y props...");
                var objTargets = new Dictionary<int, (string Kind, string Name, float OrigW, float OrigH, float EffOX, float EffOY, float AnimScale, float AtlasDownscale)>();
                if (playerObjIdx >= 0) objTargets[playerObjIdx] = ("bf", "boyfriend", bfMetrics.OrigW, bfMetrics.OrigH, bfMetrics.EffOX, bfMetrics.EffOY, 1f, 1f);
                if (oppObjIdx >= 0) objTargets[oppObjIdx] = ("dad", "dad", dadMetrics.OrigW, dadMetrics.OrigH, dadMetrics.EffOX, dadMetrics.EffOY, 1f, 1f);
                if (gfObjIdx >= 0) objTargets[gfObjIdx] = ("gf", "gf", gfMetrics.OrigW, gfMetrics.OrigH, gfMetrics.EffOX, gfMetrics.EffOY, 1f, 1f);
                var initialStates = new List<InitialTargetState>();
                var singingProps = new List<string>();
                var hudSprites = new List<HudSpriteSpec>();
                var multiPageProps = new List<MultiPagePropSpec>();
                var extraChars = new List<ExtraCharSpec>();
                var sharedPropCache = new Dictionary<(string SprLower, bool IsSinger), SwapPropInfo>();

                static void TryAddCharInitialState(List<InitialTargetState> states, string kind, SceneObject? obj)
                {
                    if (obj == null) return;
                    int r = Math.Clamp((int)Math.Round(obj.Color?.R ?? 255f), 0, 255);
                    int g = Math.Clamp((int)Math.Round(obj.Color?.G ?? 255f), 0, 255);
                    int b = Math.Clamp((int)Math.Round(obj.Color?.B ?? 255f), 0, 255);
                    double alpha = Math.Round(obj.Opacity ?? 1f, 3);
                    if (!obj.Visible || alpha < 0.999 || r < 255 || g < 255 || b < 255)
                    {
                        states.Add(new InitialTargetState { Kind = kind, Name = kind, Visible = obj.Visible, Alpha = alpha, R = r, G = g, B = b });
                    }
                }
                TryAddCharInitialState(initialStates, "bf", playerObj);
                TryAddCharInitialState(initialStates, "dad", oppObj);
                TryAddCharInitialState(initialStates, "gf", gfObj);
                if (playerObj == null)
                    initialStates.Add(new InitialTargetState { Kind = "bf", Name = "bf", Visible = false, Alpha = 0.0, R = 255, G = 255, B = 255 });
                if (oppObj == null)
                    initialStates.Add(new InitialTargetState { Kind = "dad", Name = "dad", Visible = false, Alpha = 0.0, R = 255, G = 255, B = 255 });

                ExportStage(zip, level, fmlPages, slug, songTitle, playerObj, oppObj, gfObj, playerObjIdx, oppObjIdx, gfObjIdx, bfMetrics, dadMetrics, gfMetrics, bpm, WorldToVSlice, exportedSprites, objTargets, initialStates, singingProps, hudSprites, multiPageProps, extraChars, usedCharIds, charSwaps, sprToCharInfo, sharedPropCache);

                // Explicitly export EVERY (objIdx, sprName) character swap requested by ObjectSpriteSet
                // (even if sprName was already used by another object or has < 4 animations!)
                for (int si = 0; si < swapCharRequests.Count; si++)
                {
                    var req = swapCharRequests[si];
                    if (charSwaps.ContainsKey((req.ObjIdx, req.SprName))) continue;
                    string swapId = MakeUniqueCharId(req.SprName, $"swap{si}");
                    var m = ExportCharacter(zip, level, fmlPages, req.SprName, req.Scale, swapId, isPlayer: req.IsPlayer, bpm, null, WorldToVSlice);
                    if (m.OrigW > 0f)
                    {
                        var info = new SwapCharInfo { CharId = swapId, OrigW = m.OrigW, OrigH = m.OrigH, EffOX = m.EffOX, EffOY = m.EffOY, AvgScale = m.AvgScale };
                        charSwaps[(req.ObjIdx, req.SprName)] = info;
                        if (!sprToCharInfo.ContainsKey(req.SprName)) sprToCharInfo[req.SprName] = info;
                        exportedSprites.Add(req.SprName);
                    }
                }

                // Explicitly export EVERY prop/HUD swap requested by ObjectSpriteSet (reusing sharedPropCache!)
                var swapPropAssets = new Dictionary<string, SwapPropInfo>(StringComparer.OrdinalIgnoreCase);
                foreach (var spName in swapPropSprites)
                {
                    bool isSinger = singingSwapPropSprites.Contains(spName);
                    var res = ExportSharedPropAsset(zip, level, fmlPages, slug, spName, bpm, isSinger, sharedPropCache);
                    if (res != null) swapPropAssets[spName] = res;
                    exportedSprites.Add(spName);
                }

                // Export ALL remaining unreferenced sprites in level.Sprites
                var remaining = level.Sprites.Keys.Where(k => !exportedSprites.Contains(k)).ToList();
                for (int ri = 0; ri < remaining.Count; ri++)
                {
                    string sprName = remaining[ri];
                    float pct = 0.62f + 0.22f * ((float)(ri + 1) / Math.Max(1, remaining.Count));
                    await Report(pct, $"Exportando sprite extra ({ri + 1}/{remaining.Count}): {sprName}");

                    if (level.Sprites.TryGetValue(sprName, out var pair) && pair.Def.Data.Count >= 4)
                    {
                        string extraCharId = MakeUniqueCharId(sprName, $"char{ri}");
                        var m = ExportCharacter(zip, level, fmlPages, sprName, oppObj?.GetScale() ?? new Vec2 { X = 1f, Y = 1f }, extraCharId, isPlayer: false, bpm, null, WorldToVSlice);
                        if (m.OrigW > 0f)
                            sprToCharInfo[sprName] = new SwapCharInfo { CharId = extraCharId, OrigW = m.OrigW, OrigH = m.OrigH, EffOX = m.EffOX, EffOY = m.EffOY, AvgScale = m.AvgScale };
                    }
                    else
                    {
                        var res = ExportSharedPropAsset(zip, level, fmlPages, slug, sprName, bpm, isSingingProp: false, sharedPropCache);
                        if (res != null) swapPropAssets[sprName] = res;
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

                // Compute smart Freeplay previewStart from first note (so preview doesn't play intro silence)
                int previewStartMs = 0;
                double firstNoteSec = double.MaxValue;
                foreach (var slLanes in level.Data.Strumlines)
                    foreach (var laneNotes in slLanes)
                        foreach (var fn in laneNotes)
                        {
                            double sec = level.Data.ToSeconds(fn.Start);
                            if (sec >= 0 && sec < firstNoteSec) firstNoteSec = sec;
                        }
                if (firstNoteSec < double.MaxValue && firstNoteSec > 1.0)
                    previewStartMs = (int)Math.Round(Math.Max(0.0, firstNoteSec - 0.5) * 1000.0);

                WriteJson(zip, $"data/songs/{slug}/{slug}-metadata.json", new
                {
                    version = "2.2.4",
                    songName = songTitle,
                    artist = "Funky Maker: Mobile!",
                    charter = "FunkyMakerPlayer",
                    generatedBy = "Friday Night Funkin' - v0.5.0",
                    timeFormat = "ms",
                    previewStart = previewStartMs,
                    previewEnd = previewStartMs + 15000,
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

                // Map extra singers:
                // - Secondary sl == 0 objects (HUD facecams like mark/gun, extraChars, or props) sing via onNoteHit
                // - Secondary sl >= 1 objects (including sl >= 2, extraChars, HUD, props) sing via extraSingEvents
                var playerSingers = new List<(string Kind, string Name)>();
                var strumTargets = new Dictionary<int, List<(string Kind, string Name)>>();
                for (int oi = 0; oi < level.Scene.Objects.Count; oi++)
                {
                    if (oi == playerObjIdx || oi == oppObjIdx || oi == gfObjIdx) continue;
                    int sl = (int)level.Scene.Objects[oi].StrumLine;
                    if (sl < 0 || !objTargets.TryGetValue(oi, out var tgt)) continue;
                    if (sl == 0)
                    {
                        playerSingers.Add((tgt.Kind, tgt.Name));
                    }
                    else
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
                var usedNotePacks = new HashSet<int>();
                var oppPressPacks = new List<(double TimeMs, int PackIdx)>();
                var seenOppPacks = new HashSet<(long TimeMs, int PackIdx)>();
                var autoCamNotes = new List<(double TimeMs, int StrumLine)>();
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
                            if (sl == 0 || sl == 1) autoCamNotes.Add((tMs, sl));

                            int onPress = n.Props != null ? (int)Math.Round(n.Props.OnPressEvent) : -1;
                            int onMiss = n.Props != null ? (int)Math.Round(n.Props.OnMissEvent) : -1;
                            bool isNeg = n.Props?.IsNegative ?? false;
                            if (onPress < 0 || onPress >= level.Events.ActionPacks.Count) onPress = -1;
                            if (onMiss < 0 || onMiss >= level.Events.ActionPacks.Count) onMiss = -1;

                            string noteKind = "";
                            if (sl == 0)
                            {
                                // Player notes: fire onPressEvent on hit & onMissEvent on miss via noteData.kind
                                if (onPress >= 0) usedNotePacks.Add(onPress);
                                if (onMiss >= 0) usedNotePacks.Add(onMiss);
                                if (onPress >= 0 || onMiss >= 0 || isNeg)
                                {
                                    var kParts = new List<string> { "fmm" };
                                    if (onPress >= 0) kParts.Add($"p{onPress}");
                                    if (onMiss >= 0) kParts.Add($"m{onMiss}");
                                    if (isNeg) kParts.Add("neg");
                                    noteKind = string.Join("_", kParts);
                                }
                            }
                            else if (onPress >= 0)
                            {
                                // Opponent / extra-strumline notes: CPU always hits at tMs, so emit directly as native timed chart events!
                                // This guarantees 100% execution even when sl>=2 notes overlap sl==1 at the same (tMs, dir).
                                if (seenOppPacks.Add(((long)Math.Round(tMs), onPress)))
                                    oppPressPacks.Add((tMs, onPress));
                            }

                            if (seenNotes.Add(((long)Math.Round(tMs), dir)))
                            {
                                var noteDict = new Dictionary<string, object>
                                {
                                    ["t"] = tMs,
                                    ["d"] = dir,
                                    ["l"] = lMs,
                                    ["p"] = Array.Empty<object>()
                                };
                                if (!string.IsNullOrEmpty(noteKind)) noteDict["k"] = noteKind;
                                chartNotes.Add(noteDict);
                            }
                            if (strumTargets.TryGetValue(sl, out var singers))
                            {
                                foreach (var (sKind, sName) in singers)
                                {
                                    string animName = (sKind == "prop" || sKind == "hud") ? $"anim_{lane + 1}" : CharAnimNames[lane + 1];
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
                var curObjTransform = new Dictionary<int, (Vec2 Pos, Vec2 Scale)>();
                for (int oi = 0; oi < level.Scene.Objects.Count; oi++)
                    curObjTransform[oi] = (level.Scene.Objects[oi].GetPosition(), level.Scene.Objects[oi].GetScale());

                int defaultCamIdx = level.Scene.Cameras.Count >= 2 ? 1 : 0;
                float lastCamScale = level.Scene.Cameras.Count > 0 && level.Scene.Cameras[defaultCamIdx].Scale > 0
                    ? level.Scene.Cameras[defaultCamIdx].Scale
                    : 1f;
                var camModeRanges = new List<(double TimeMs, bool IsAuto)>();
                bool hasManualCameraEvent = false;
                foreach (var ev in level.Events.Events.OrderBy(e => e.Time))
                {
                    double tMs = Math.Max(0, Math.Round(data.ToSeconds(ev.Time) * 1000.0, 2));
                    bool hasExplicitZoom = ev.Actions.Any(a => a.Type == "CameraZoom");
                    foreach (var act in ev.Actions)
                    {
                        if (act.Type == "CameraSet")
                        {
                            bool isAuto = string.Equals(act.Props.Mode, "auto", StringComparison.OrdinalIgnoreCase);
                            camModeRanges.Add((tMs, isAuto));
                            if (!isAuto) hasManualCameraEvent = true;
                        }
                        EmitVSliceAction(level, slug, chartEvents, objTargets, charSwaps, sprToCharInfo, swapPropAssets, curObjTransform, playerObj, oppObj, bpm, WorldToVSlice, tMs, act, 0, ref lastCamScale, skipCameraSetZoom: hasExplicitZoom);
                    }
                }

                // Emit opponent / extra-strumline note onPressEvent ActionPacks as native timed chart events
                if (oppPressPacks.Count > 0)
                {
                    oppPressPacks.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
                    var oppTransform = new Dictionary<int, (Vec2 Pos, Vec2 Scale)>(curObjTransform);
                    float oppCamScale = lastCamScale;
                    foreach (var (packT, packIdx) in oppPressPacks)
                    {
                        var packActs = level.Events.ActionPacks[packIdx].Actions;
                        bool packHasZoom = packActs.Any(a => a.Type == "CameraZoom");
                        foreach (var act in packActs)
                            EmitVSliceAction(level, slug, chartEvents, objTargets, charSwaps, sprToCharInfo, swapPropAssets, oppTransform, playerObj, oppObj, bpm, WorldToVSlice, packT, act, 0, ref oppCamScale, skipCameraSetZoom: packHasZoom);
                    }
                }

                // Also check ActionPacks for manual CameraSet (e.g. arrow cameras on onPressEvent)
                // so auto-camera doesn't fight with note-triggered camera events!
                if (!hasManualCameraEvent)
                {
                    foreach (var a in EnumerateAllActions(level))
                    {
                        if (a.Type == "CameraSet" && !string.Equals(a.Props.Mode, "auto", StringComparison.OrdinalIgnoreCase))
                        {
                            hasManualCameraEvent = true;
                            break;
                        }
                    }
                }

                // Auto-camera generation for levels without CameraSet events (or during mode="auto" segments)
                var autoCamEvents = new List<(double TimeMs, object EventObj)>();
                if (level.Scene.Cameras.Count >= 2 && (!hasManualCameraEvent || camModeRanges.Any(r => r.IsAuto)))
                {
                    autoCamNotes.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
                    int lastAutoSl = -1;
                    double lastSwitchMs = -9999.0;
                    int rangeIdx = 0;
                    bool isAutoNow = true;
                    foreach (var (noteT, noteSl) in autoCamNotes)
                    {
                        while (rangeIdx < camModeRanges.Count && camModeRanges[rangeIdx].TimeMs <= noteT)
                        {
                            isAutoNow = camModeRanges[rangeIdx].IsAuto;
                            rangeIdx++;
                        }
                        if (!isAutoNow) { lastAutoSl = -1; continue; }
                        if (noteSl == lastAutoSl) { lastSwitchMs = noteT; continue; }
                        if (lastAutoSl >= 0 && (noteT - lastSwitchMs) < 350.0) continue;

                        lastAutoSl = noteSl;
                        lastSwitchMs = noteT;
                        int targetCamIdx = noteSl == 0 ? 1 : 0;
                        if (targetCamIdx >= level.Scene.Cameras.Count) targetCamIdx = 0;
                        var cam = level.Scene.Cameras[targetCamIdx];
                        autoCamEvents.Add((noteT, new
                        {
                            t = noteT,
                            e = "FocusCamera",
                            v = new
                            {
                                @char = -1,
                                x = Math.Round(cam.X * WorldToVSlice, 1),
                                y = Math.Round(cam.Y * WorldToVSlice, 1),
                                duration = 4,
                                ease = "CLASSIC"
                            }
                        }));
                    }
                }
                else if (level.Scene.Cameras.Count == 1 && !hasManualCameraEvent)
                {
                    var cam0 = level.Scene.Cameras[0];
                    autoCamEvents.Add((0.0, new
                    {
                        t = 0.0,
                        e = "FocusCamera",
                        v = new
                        {
                            @char = -1,
                            x = Math.Round(cam0.X * WorldToVSlice, 1),
                            y = Math.Round(cam0.Y * WorldToVSlice, 1),
                            duration = 4,
                            ease = "INSTANT"
                        }
                    }));
                }

                if (extraSingEvents.Count > 0 || autoCamEvents.Count > 0 || oppPressPacks.Count > 0)
                {
                    var merged = new List<(double T, object Ev)>();
                    foreach (var ce in chartEvents)
                    {
                        var tProp = ce.GetType().GetProperty("t");
                        double tVal = tProp != null ? Convert.ToDouble(tProp.GetValue(ce)) : 0.0;
                        merged.Add((tVal, ce));
                    }
                    merged.AddRange(extraSingEvents);
                    merged.AddRange(autoCamEvents);
                    merged.Sort((a, b) => a.T.CompareTo(b.T));
                    chartEvents = merged.Select(x => x.Ev).ToList();
                }

                // Pre-translate any ActionPacks referenced by note onPressEvent / onMissEvent
                var notePackActions = new Dictionary<int, List<object>>();
                foreach (int packIdx in usedNotePacks.OrderBy(i => i))
                {
                    var packList = new List<object>();
                    float dummyScale = lastCamScale;
                    var packTransform = new Dictionary<int, (Vec2 Pos, Vec2 Scale)>(curObjTransform);
                    foreach (var act in level.Events.ActionPacks[packIdx].Actions)
                        EmitVSliceAction(level, slug, packList, objTargets, charSwaps, sprToCharInfo, swapPropAssets, packTransform, playerObj, oppObj, bpm, WorldToVSlice, 0.0, act, 0, ref dummyScale, skipCameraSetZoom: false);
                    notePackActions[packIdx] = packList;
                }

                // Emit Stage script (scripts/stages/<slug>.hxc) for initial state, extra characters, HUD sprites, note packs & FMM events
                // (Official FNF v0.8.1 pattern used by sserafim.hxc & tankmanBattlefieldErect.hxc)
                WriteText(zip, $"scripts/stages/{slug}.hxc", BuildFmmStageScript(slug, bpm, initialStates, singingProps, hudSprites, multiPageProps, extraChars, playerSingers, notePackActions));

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
            // In V-Slice, anim offsets are in UNSCALED sprite pixels (V-Slice multiplies them by character.scale)
            float ox = ai == 0 ? 0f : (effOX - idleEffOX);
            float oy = ai == 0 ? 0f : (effOY - idleEffOY);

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
            // Partition animations into 4096x4096 pages WITHOUT downscaling (V-Slice Issue #6176: >4096px turns black).
            // If 2+ pages are needed, use V-Slice's native "renderType": "multisparrow" so sprites stay 100% full-res!
            var pages = PartitionAnimGroupsForAtlas(animGroups.Select(g => (g.Prefix, g.Frames)).ToList(), 4096);
            bool isMultiSparrow = pages.Count > 1;
            var animAssetPath = new Dictionary<string, string>(StringComparer.Ordinal);
            float page0Downscale = 1f;

            for (int pi = 0; pi < pages.Count; pi++)
            {
                string pageId = pi == 0 ? charId : $"{charId}_p{pi}";
                string pageAssetPath = $"characters/{pageId}";
                var (pngBytes, xmlText, ds) = PackSparrowAtlas($"{pageId}.png", pages[pi]);
                if (pi == 0) page0Downscale = ds;
                WriteBytes(zip, $"images/{pageAssetPath}.png", pngBytes);
                WriteText(zip, $"images/{pageAssetPath}.xml", xmlText);
                foreach (var (pref, _) in pages[pi])
                    animAssetPath[pref] = pageAssetPath;
            }

            var animJson = animGroups.Select(g =>
            {
                var d = new Dictionary<string, object>
                {
                    ["name"] = g.Prefix,
                    ["prefix"] = $"{g.Prefix}_",
                    ["frameRate"] = (int)Math.Round(g.Fps),
                    ["looped"] = g.Loop,
                    ["offsets"] = new[] { MathF.Round(g.Offsets[0] * page0Downscale, 1), MathF.Round(g.Offsets[1] * page0Downscale, 1) }
                };
                if (isMultiSparrow && animAssetPath.TryGetValue(g.Prefix, out var ap) && ap != $"characters/{charId}")
                    d["assetPath"] = ap;
                return (object)d;
            }).ToList();

            // Playable characters need firstDeath / deathLoop / deathConfirm so V-Slice GameOverSubState never freezes
            if (isPlayer)
            {
                string deathPrefix = $"{animGroups[0].Prefix}_";
                animJson.Add(new { name = "firstDeath", prefix = deathPrefix, frameRate = 24, looped = false, offsets = new[] { 0f, 0f } });
                animJson.Add(new { name = "deathLoop", prefix = deathPrefix, frameRate = 24, looped = true, offsets = new[] { 0f, 0f } });
                animJson.Add(new { name = "deathConfirm", prefix = deathPrefix, frameRate = 24, looped = false, offsets = new[] { 0f, 0f } });
            }

            bool isPixelChar = idleOrigW > 0f && idleOrigW <= 128f && idleOrigH <= 128f && avgScale >= 2.0f;
            int charDanceEvery = (def.Data.Count > 0 && !def.Data[0].Loop) ? 0 : 1;
            WriteJson(zip, $"data/characters/{charId}.json", new
            {
                version = "1.0.0",
                name = sprName,
                renderType = isMultiSparrow ? "multisparrow" : "sparrow",
                assetPath = $"characters/{charId}",
                scale = Math.Round(avgScale / Math.Max(0.05f, page0Downscale), 3),
                isPixel = isPixelChar,
                singTime = 6.1,
                // In V-Slice, flipX=true means the character naturally faces LEFT (like BF)
                flipX = isPlayer ? (scl.X >= 0) : (scl.X < 0),
                danceEvery = charDanceEvery,
                offsets = new[] { 0.0, 0.0 },
                cameraOffsets = new[] { 0, 0 },
                healthIcon = new { id = charId, scale = 1.0, flipX = false, isPixel = isPixelChar },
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

    private static SwapPropInfo? ExportSharedPropAsset(
        ZipArchive zip,
        FnmmLevel level,
        List<Image<Rgba32>?> fmlPages,
        string slug,
        string sprName,
        float bpm,
        bool isSingingProp,
        Dictionary<(string SprLower, bool IsSinger), SwapPropInfo> sharedCache)
    {
        var cacheKey = (sprName.ToLowerInvariant(), isSingingProp);
        if (sharedCache.TryGetValue(cacheKey, out var cached))
            return cached;

        float animScale = 1f;
        float animOffX = 0f, animOffY = 0f;
        var groups = new List<(string Prefix, List<ExtractedFrame> Frames, int Fps, bool Loop)>();

        if (level.Sprites.TryGetValue(sprName, out var pair))
        {
            if (pair.Def.Data.Count > 0)
            {
                if (pair.Def.Data[0].Scale > 0) animScale = pair.Def.Data[0].Scale;
                animOffX = pair.Def.Data[0].Offset.X;
                animOffY = pair.Def.Data[0].Offset.Y;
            }
            for (int ai = 0; ai < pair.Def.Data.Count; ai++)
            {
                var ad = pair.Def.Data[ai];
                var frames = ExtractAnimFrames(level, fmlPages, sprName, ai);
                if (frames.Count == 0) continue;
                float adScale = ad.Scale > 0 ? ad.Scale : animScale;
                float ratio = Math.Clamp(adScale / Math.Max(0.01f, animScale), 0.1f, 10f);
                if (MathF.Abs(ratio - 1f) > 0.01f) ScaleExtractedFrames(frames, ratio);
                float fps = ad.SpdFps
                    ? Math.Clamp(ad.Spd, 1f, 60f)
                    : Math.Clamp(frames.Count / (Math.Max(0.05f, ad.Spd) * (60f / Math.Max(1f, bpm))), 4f, 60f);
                bool propLooped = (isSingingProp && ai >= 1 && ai <= 4) ? false : ad.Loop;
                groups.Add((ai == 0 ? "idle" : $"anim_{ai}", frames, (int)Math.Round(fps), propLooped));
            }
        }
        else
        {
            var frames = ExtractAnimFrames(level, fmlPages, sprName, 0);
            if (frames.Count > 0) groups.Add(("idle", frames, 24, true));
        }

        if (groups.Count == 0) return null;

        string safe = ToSlug(sprName) + (isSingingProp ? "_s" : "");
        string assetPath = $"stages/{slug}/shared/{safe}";
        int origW = groups[0].Frames[0].OrigW;
        int origH = groups[0].Frames[0].OrigH;
        try
        {
            bool isAnim = groups.Count > 1 || groups[0].Frames.Count > 1;
            float atlasDownscale = 1f;
            var extraAssetPaths = new List<string>();
            if (!isAnim)
            {
                using var pngMs = new MemoryStream();
                groups[0].Frames[0].Image.SaveAsPng(pngMs);
                WriteBytes(zip, $"images/{assetPath}.png", pngMs.ToArray());
            }
            else
            {
                // Partition into up to 4 pages of 4096x4096 for huge cinematics (e.g. intro1 with 1500+ frames)
                // so they stay crisp without blowing up GPU VRAM.
                const int maxPages = 4;
                var packInput = groups.Select(g => (g.Prefix, g.Frames)).ToList();
                var pages = PartitionAnimGroupsForAtlas(packInput, 4096);
                for (int shrink = 0; shrink < 8 && pages.Count > maxPages; shrink++)
                {
                    float ratio = Math.Clamp(MathF.Sqrt((float)maxPages / pages.Count) * 0.90f, 0.35f, 0.85f);
                    foreach (var g in groups) ScaleExtractedFrames(g.Frames, ratio);
                    atlasDownscale *= ratio;
                    pages = PartitionAnimGroupsForAtlas(packInput, 4096);
                }

                for (int pi = 0; pi < pages.Count; pi++)
                {
                    string pageFile = pi == 0 ? safe : $"{safe}_p{pi}";
                    string pageAssetPath = $"stages/{slug}/shared/{pageFile}";
                    var (pngBytes, xmlText, ds) = PackSparrowAtlas($"{pageFile}.png", pages[pi]);
                    if (pi == 0) atlasDownscale *= ds;
                    else extraAssetPaths.Add(pageAssetPath);
                    WriteBytes(zip, $"images/{pageAssetPath}.png", pngBytes);
                    WriteText(zip, $"images/{pageAssetPath}.xml", xmlText);
                }
            }

            var info = new SwapPropInfo
            {
                AssetPath = assetPath,
                ExtraAssetPaths = extraAssetPaths,
                IsAnim = isAnim,
                OrigW = origW,
                OrigH = origH,
                AnimScale = animScale,
                AnimOffX = animOffX,
                AnimOffY = animOffY,
                AtlasDownscale = atlasDownscale,
                IsPixel = origW > 0 && origW <= 128 && origH <= 128,
                Anims = isAnim
                    ? groups.Select(g => (g.Prefix, $"{g.Prefix}_", g.Fps, g.Loop)).ToList()
                    : new List<(string, string, int, bool)>()
            };
            sharedCache[cacheKey] = info;
            return info;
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
        var sampler = (src.Width <= 48 && src.Height <= 48 && sc >= 2f) ? KnownResamplers.NearestNeighbor : KnownResamplers.Bicubic;
        using var resized = src.Clone(ctx =>
        {
            ctx.Resize(nw, nh, sampler);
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
        Dictionary<int, (string Kind, string Name, float OrigW, float OrigH, float EffOX, float EffOY, float AnimScale, float AtlasDownscale)> objTargets,
        List<InitialTargetState> initialStates,
        List<string> singingProps,
        List<HudSpriteSpec> hudSprites,
        List<MultiPagePropSpec> multiPageProps,
        List<ExtraCharSpec> extraChars,
        HashSet<string> usedCharIds,
        Dictionary<(int ObjIdx, string SprName), SwapCharInfo> charSwaps,
        Dictionary<string, SwapCharInfo> sprToCharInfo,
        Dictionary<(string SprLower, bool IsSinger), SwapPropInfo> sharedPropCache)
    {
        var props = new List<object>();
        int propIdx = 0;

        for (int i = 0; i < level.Scene.Objects.Count; i++)
        {
            var o = level.Scene.Objects[i];
            if (i == playerObjIdx || i == oppObjIdx || i == gfObjIdx || string.IsNullOrWhiteSpace(o.Spr)) continue;

            // Secondary singing characters (StrumLine >= 0, non-Fixed, with character animations):
            // Export as real V-Slice BaseCharacter (CharacterType.OTHER) just like official sserafim.hxc!
            if (!o.Fixed && (int)o.StrumLine >= 0 && level.Sprites.TryGetValue(o.Spr, out var extraCharSpr) && extraCharSpr.Def.Data.Count >= 4)
            {
                string baseId = $"{slug}-{ToSlug(o.Spr)}";
                string extraCharId = baseId;
                int n = 2;
                while (!usedCharIds.Add(extraCharId)) extraCharId = $"{baseId}-{n++}";

                bool isExtraPlayer = (int)o.StrumLine == 0;
                var ecMetrics = ExportCharacter(zip, level, fmlPages, o.Spr, o.GetScale(), extraCharId, isPlayer: isExtraPlayer, bpm, null, worldToVSlice);
                if (ecMetrics.OrigW > 0f)
                {
                    exportedSprites.Add(o.Spr);
                    var ecInfo = new SwapCharInfo { CharId = extraCharId, OrigW = ecMetrics.OrigW, OrigH = ecMetrics.OrigH, EffOX = ecMetrics.EffOX, EffOY = ecMetrics.EffOY, AvgScale = ecMetrics.AvgScale };
                    charSwaps[(i, o.Spr)] = ecInfo;
                    if (!sprToCharInfo.ContainsKey(o.Spr)) sprToCharInfo[o.Spr] = ecInfo;
                    var ecPos = o.GetPosition();
                    var ecSf = o.GetScrollFactor();
                    float topX = ecPos.X * worldToVSlice - ecMetrics.EffOX * ecMetrics.AvgScale;
                    float topY = ecPos.Y * worldToVSlice - ecMetrics.EffOY * ecMetrics.AvgScale;
                    double feetX = Math.Round(topX + (ecMetrics.OrigW * ecMetrics.AvgScale) * 0.5f, 1);
                    double feetY = Math.Round(topY + (ecMetrics.OrigH * ecMetrics.AvgScale), 1);

                    string ecName = $"extra_{i}_{ToSlug(o.Spr)}";
                    objTargets[i] = ("extraChar", ecName, ecMetrics.OrigW, ecMetrics.OrigH, ecMetrics.EffOX, ecMetrics.EffOY, 1f, 1f);
                    extraChars.Add(new ExtraCharSpec
                    {
                        Name = ecName,
                        CharId = extraCharId,
                        FeetX = feetX,
                        FeetY = feetY,
                        ZIndex = i * 10,
                        ScrollX = Math.Round(ecSf.X, 3),
                        ScrollY = Math.Round(ecSf.Y, 3),
                        Visible = o.Visible,
                        Alpha = Math.Round(o.Opacity ?? 1f, 3),
                        R = Math.Clamp((int)Math.Round(o.Color?.R ?? 255f), 0, 255),
                        G = Math.Clamp((int)Math.Round(o.Color?.G ?? 255f), 0, 255),
                        B = Math.Clamp((int)Math.Round(o.Color?.B ?? 255f), 0, 255)
                    });
                    continue;
                }
            }

            // Share exported sprite assets across objects that reference the same sprite name
            // (so 17 objects using "penenota" share 1 single PNG/XML instead of 17 duplicates!)
            bool isExtraSinger = (int)o.StrumLine >= 0;
            var sharedAsset = ExportSharedPropAsset(zip, level, fmlPages, slug, o.Spr, bpm, isExtraSinger, sharedPropCache);
            if (sharedAsset == null) continue;
            exportedSprites.Add(o.Spr);

            string propName = o.Fixed ? $"hud_{propIdx++}_{ToSlug(o.Spr)}" : $"prop_{propIdx++}_{ToSlug(o.Spr)}";
            int firstOrigW = sharedAsset.OrigW;
            int firstOrigH = sharedAsset.OrigH;
            float animScale = sharedAsset.AnimScale;
            float animOffX = sharedAsset.AnimOffX;
            float animOffY = sharedAsset.AnimOffY;
            float atlasDownscale = sharedAsset.AtlasDownscale;
            bool isAnim = sharedAsset.IsAnim;

            // Exact SpriteAnimator formula: drawPos = Position - effOffset * absScale * animScale
            var pos = o.GetPosition();
            var scl = o.GetScale();
            var sf = o.GetScrollFactor();
            float vsScaleX = Math.Abs(scl.X) * animScale * worldToVSlice;
            float vsScaleY = Math.Abs(scl.Y) * animScale * worldToVSlice;
            float effOX = scl.X < 0 ? (firstOrigW - animOffX) : animOffX;
            float effOY = scl.Y < 0 ? (firstOrigH - animOffY) : animOffY;

            // Fixed objects ALWAYS use normalized screen coords (even when off-screen like -0.1 or 1.45)
            bool isNormFixed = o.Fixed && MathF.Abs(pos.X) <= 20f && MathF.Abs(pos.Y) <= 20f;
            float baseX = isNormFixed ? pos.X * 1280f : pos.X * worldToVSlice;
            float baseY = isNormFixed ? pos.Y * 720f : pos.Y * worldToVSlice;
            float vsX = baseX - effOX * vsScaleX;
            float vsY = baseY - effOY * vsScaleY;

            int initR = Math.Clamp((int)Math.Round(o.Color?.R ?? 255f), 0, 255);
            int initG = Math.Clamp((int)Math.Round(o.Color?.G ?? 255f), 0, 255);
            int initB = Math.Clamp((int)Math.Round(o.Color?.B ?? 255f), 0, 255);
            double alphaVal = Math.Round(o.Opacity ?? 1f, 3);
            float outScaleX = vsScaleX / Math.Max(0.05f, atlasDownscale);
            float outScaleY = vsScaleY / Math.Max(0.05f, atlasDownscale);
            bool isPixelProp = sharedAsset.IsPixel && Math.Max(vsScaleX, vsScaleY) >= 2.0f;

            if (o.Fixed)
            {
                objTargets[i] = ("hud", propName, firstOrigW, firstOrigH, effOX, effOY, animScale, atlasDownscale);
                if (isExtraSinger && isAnim) singingProps.Add(propName);
                int startAnimIdx = isAnim && sharedAsset.Anims.Count > 0 ? Math.Clamp((int)(o.Anim ?? 0), 0, sharedAsset.Anims.Count - 1) : 0;
                hudSprites.Add(new HudSpriteSpec
                {
                    Name = propName,
                    AssetPath = sharedAsset.AssetPath,
                    ExtraAssetPaths = sharedAsset.ExtraAssetPaths,
                    IsAnim = isAnim,
                    StartAnim = isAnim && sharedAsset.Anims.Count > 0 ? sharedAsset.Anims[startAnimIdx].Name : "idle",
                    Anims = sharedAsset.Anims,
                    X = Math.Round(vsX, 1),
                    Y = Math.Round(vsY, 1),
                    ScaleX = Math.Round(outScaleX, 3),
                    ScaleY = Math.Round(outScaleY, 3),
                    FlipX = scl.X < 0,
                    IsPixel = isPixelProp,
                    Alpha = alphaVal,
                    Visible = o.Visible,
                    R = initR,
                    G = initG,
                    B = initB
                });
                continue;
            }

            objTargets[i] = ("prop", propName, firstOrigW, firstOrigH, effOX, effOY, animScale, atlasDownscale);

            if (!o.Visible || alphaVal < 0.999 || initR < 255 || initG < 255 || initB < 255)
            {
                initialStates.Add(new InitialTargetState
                {
                    Kind = "prop",
                    Name = propName,
                    Visible = o.Visible,
                    Alpha = alphaVal,
                    R = initR,
                    G = initG,
                    B = initB
                });
            }
            if (isExtraSinger && isAnim) singingProps.Add(propName);

            var propDict = new Dictionary<string, object>
            {
                ["name"] = propName,
                ["assetPath"] = sharedAsset.AssetPath,
                ["position"] = new[] { Math.Round(vsX, 1), Math.Round(vsY, 1) },
                ["scale"] = new[] { Math.Round(outScaleX, 3), Math.Round(outScaleY, 3) },
                ["scroll"] = new[] { Math.Round(sf.X, 3), Math.Round(sf.Y, 3) },
                ["zIndex"] = i * 10,
                ["alpha"] = alphaVal,
                ["color"] = $"#{initR:X2}{initG:X2}{initB:X2}",
                ["flipX"] = scl.X < 0,
                ["flipY"] = scl.Y < 0,
                ["isPixel"] = isPixelProp,
                ["danceEvery"] = 0,
                ["animType"] = "sparrow"
            };
            if (isAnim && sharedAsset.Anims.Count > 0)
            {
                int startAnim = Math.Clamp((int)(o.Anim ?? 0), 0, sharedAsset.Anims.Count - 1);
                if (sharedAsset.ExtraAssetPaths.Count > 0)
                {
                    // Multi-page prop: attach extra Sparrow pages & animations via HScript addAtlas() in buildStage()
                    propDict["animations"] = Array.Empty<object>();
                    multiPageProps.Add(new MultiPagePropSpec
                    {
                        Name = propName,
                        AssetPath = sharedAsset.AssetPath,
                        ExtraAssetPaths = sharedAsset.ExtraAssetPaths,
                        StartAnim = sharedAsset.Anims[startAnim].Name,
                        Anims = sharedAsset.Anims
                    });
                }
                else
                {
                    propDict["startingAnimation"] = sharedAsset.Anims[startAnim].Name;
                    propDict["animations"] = sharedAsset.Anims.Select(a => new
                    {
                        name = a.Name,
                        prefix = a.Prefix,
                        frameRate = a.Fps,
                        looped = a.Looped,
                        flipX = false,
                        flipY = false
                    }).ToList();
                }
            }
            else
            {
                propDict["animations"] = Array.Empty<object>();
            }
            props.Add(propDict);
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

        int initCamIdx = level.Scene.Cameras.Count >= 2 ? 1 : 0;
        double baseZoom = level.Scene.Cameras.Count > 0 && level.Scene.Cameras[initCamIdx].Scale > 0
            ? Math.Round(Math.Clamp(1.0 / level.Scene.Cameras[initCamIdx].Scale, 0.4, 2.5), 3)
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

        var bfSf = playerObj?.GetScrollFactor() ?? new Vec2 { X = 1f, Y = 1f };
        var dadSf = oppObj?.GetScrollFactor() ?? new Vec2 { X = 1f, Y = 1f };
        var gfSf = gfObj?.GetScrollFactor() ?? new Vec2 { X = 1f, Y = 1f };

        WriteJson(zip, $"data/stages/{slug}.json", new
        {
            version = "1.0.0",
            name = songTitle,
            directory = "shared",
            cameraZoom = baseZoom,
            props,
            characters = new
            {
                dad = new { zIndex = oppObjIdx >= 0 ? oppObjIdx * 10 : 200, position = dadFeet, scroll = new[] { Math.Round(dadSf.X, 3), Math.Round(dadSf.Y, 3) }, cameraOffsets = new[] { 0, 0 } },
                bf = new { zIndex = playerObjIdx >= 0 ? playerObjIdx * 10 : 300, position = bfFeet, scroll = new[] { Math.Round(bfSf.X, 3), Math.Round(bfSf.Y, 3) }, cameraOffsets = new[] { 0, 0 } },
                gf = new { zIndex = gfObjIdx >= 0 ? gfObjIdx * 10 : 100, position = gfFeet, scroll = new[] { Math.Round(gfSf.X, 3), Math.Round(gfSf.Y, 3) }, cameraOffsets = new[] { 0, 0 } }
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
                    OrigH = r.OrigHeight > 0 ? r.OrigHeight : rh,
                    DedupKey = $"{r.AtlasIndex}:{rx},{ry},{rw},{rh}"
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
                result.Add(TrimExtractedFrame(frameImg, cw, fh));
            }
        }
        catch { }

        return result;
    }

    /// <summary>
    /// Losslessly crops empty transparent borders from a frame while preserving OrigW/OrigH/TrimX/TrimY
    /// for Sparrow XML (frameX/frameY/frameWidth/frameHeight), cutting atlas area 50-75% with zero quality loss.
    /// </summary>
    private static ExtractedFrame TrimExtractedFrame(Image<Rgba32> img, int origW, int origH)
    {
        int w = img.Width, h = img.Height;
        int minX = w, minY = h, maxX = -1, maxY = -1;
        img.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < h; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < w; x++)
                {
                    if (row[x].A > 0)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
        });

        if (maxX < minX || maxY < minY)
        {
            img.Dispose();
            return new ExtractedFrame { Image = new Image<Rgba32>(1, 1), TrimX = 0, TrimY = 0, OrigW = origW, OrigH = origH };
        }

        int tw = maxX - minX + 1;
        int th = maxY - minY + 1;
        if (minX == 0 && minY == 0 && tw == w && th == h)
            return new ExtractedFrame { Image = img, TrimX = 0, TrimY = 0, OrigW = origW, OrigH = origH };

        var cropped = img.Clone(ctx => ctx.Crop(new Rectangle(minX, minY, tw, th)));
        img.Dispose();
        return new ExtractedFrame { Image = cropped, TrimX = minX, TrimY = minY, OrigW = origW, OrigH = origH };
    }

    private static bool FitsInAtlas(List<(string Prefix, List<ExtractedFrame> Frames)> groups, int maxDim)
    {
        const int pad = 2;
        int curX = 0, curY = 0, shelfH = 0, atlasW = 1, atlasH = 1;
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, frames) in groups)
        {
            foreach (var f in frames)
            {
                if (!string.IsNullOrEmpty(f.DedupKey) && !seenKeys.Add(f.DedupKey))
                    continue;
                int w = Math.Max(1, f.Image.Width);
                int h = Math.Max(1, f.Image.Height);
                if (w > maxDim || h > maxDim) return false;
                if (curX > 0 && curX + w > maxDim)
                {
                    curX = 0;
                    curY += shelfH + pad;
                    shelfH = 0;
                }
                atlasW = Math.Max(atlasW, curX + w);
                atlasH = Math.Max(atlasH, curY + h);
                if (atlasW > maxDim || atlasH > maxDim) return false;
                curX += w + pad;
                if (h > shelfH) shelfH = h;
            }
        }
        return true;
    }

    private static List<List<(string Prefix, List<ExtractedFrame> Frames)>> PartitionAnimGroupsForAtlas(
        List<(string Prefix, List<ExtractedFrame> Frames)> groups,
        int maxDim)
    {
        var pages = new List<List<(string Prefix, List<ExtractedFrame> Frames)>>();
        var current = new List<(string Prefix, List<ExtractedFrame> Frames)>();
        foreach (var g in groups)
        {
            if (current.Count == 0)
            {
                current.Add(g);
                continue;
            }
            current.Add(g);
            if (!FitsInAtlas(current, maxDim))
            {
                current.RemoveAt(current.Count - 1);
                pages.Add(current);
                current = new List<(string Prefix, List<ExtractedFrame> Frames)> { g };
            }
        }
        if (current.Count > 0) pages.Add(current);
        return pages;
    }

    private static (byte[] PngBytes, string XmlText, float AtlasDownscale) PackSparrowAtlas(
        string imagePath,
        List<(string Prefix, List<ExtractedFrame> Frames)> groups)
    {
        const int maxDim = 4096;
        const int pad = 2;

        float totalDownscale = 1f;
        int atlasW = 1, atlasH = 1;
        var placements = new List<(string SubName, ExtractedFrame Frame, int X, int Y, bool DrawImage)>();

        for (int attempt = 0; attempt < 8; attempt++)
        {
            placements.Clear();
            var dedupRects = new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal);
            int curX = 0, curY = 0, shelfH = 0;
            atlasW = 1;
            atlasH = 1;

            foreach (var (prefix, frames) in groups)
            {
                for (int i = 0; i < frames.Count; i++)
                {
                    var f = frames[i];
                    if (!string.IsNullOrEmpty(f.DedupKey) && dedupRects.TryGetValue(f.DedupKey, out var existing))
                    {
                        placements.Add(($"{prefix}_{i:D4}", f, existing.X, existing.Y, false));
                        continue;
                    }
                    int w = Math.Max(1, f.Image.Width);
                    int h = Math.Max(1, f.Image.Height);
                    if (curX > 0 && curX + w > maxDim)
                    {
                        curX = 0;
                        curY += shelfH + pad;
                        shelfH = 0;
                    }
                    if (!string.IsNullOrEmpty(f.DedupKey))
                        dedupRects[f.DedupKey] = (curX, curY);
                    placements.Add(($"{prefix}_{i:D4}", f, curX, curY, true));
                    atlasW = Math.Max(atlasW, curX + w);
                    atlasH = Math.Max(atlasH, curY + h);
                    curX += w + pad;
                    if (h > shelfH) shelfH = h;
                }
            }

            if (atlasW <= maxDim && atlasH <= maxDim) break;

            // Uniformly downscale frames so the packed atlas fits within GPU maxDim x maxDim (4096x4096)
            float areaRatio = MathF.Sqrt(((float)maxDim * maxDim) / Math.Max(1f, (float)atlasW * atlasH));
            float dimRatio = (float)maxDim / Math.Max(atlasW, atlasH);
            float stepScale = Math.Clamp(Math.Min(areaRatio, dimRatio) * 0.92f, 0.25f, 0.85f);
            foreach (var (_, frames) in groups)
                ScaleExtractedFrames(frames, stepScale);
            totalDownscale *= stepScale;
        }

        using var atlas = new Image<Rgba32>(Math.Min(atlasW, maxDim), Math.Min(atlasH, maxDim));
        var xml = new StringBuilder();
        xml.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        xml.AppendLine($"<TextureAtlas imagePath=\"{EscapeXml(imagePath)}\">");

        foreach (var (subName, f, x, y, drawImg) in placements)
        {
            if (x >= atlas.Width || y >= atlas.Height) continue;
            if (drawImg)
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
        return (pngMs.ToArray(), xml.ToString(), totalDownscale);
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
        string slug,
        List<object> chartEvents,
        Dictionary<int, (string Kind, string Name, float OrigW, float OrigH, float EffOX, float EffOY, float AnimScale, float AtlasDownscale)> objTargets,
        Dictionary<(int ObjIdx, string SprName), SwapCharInfo> charSwaps,
        Dictionary<string, SwapCharInfo> sprToCharInfo,
        Dictionary<string, SwapPropInfo> swapPropAssets,
        Dictionary<int, (Vec2 Pos, Vec2 Scale)> curObjTransform,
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
                    EmitVSliceAction(level, slug, chartEvents, objTargets, charSwaps, sprToCharInfo, swapPropAssets, curObjTransform, playerObj, oppObj, bpm, worldToVSlice, tMs, sub, depth + 1, ref lastCamScale, packHasZoom);
            }
            return;
        }

        if (act.Type == "CameraSet")
        {
            if (string.Equals(p.Mode, "auto", StringComparison.OrdinalIgnoreCase))
                return;

            int camIdx = Math.Clamp((int)Math.Round(p.Target ?? 0f), 0, Math.Max(0, level.Scene.Cameras.Count - 1));
            float durSec = ResolveActionDuration(p, bpm, 0.5f);
            bool isInstant = durSec <= 0.01f;
            int steps = Math.Clamp((int)Math.Round(durSec / (15f / bpm)), 1, 64);
            var (camEase, camEaseDir) = isInstant
                ? ("INSTANT", (string?)null)
                : (string.IsNullOrEmpty(p.EasingType) || p.EasingType == "default"
                    ? ("CLASSIC", (string?)null)
                    : SplitVSliceEase(p.EasingType));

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
                        duration = camEase == "CLASSIC" ? 4 : steps,
                        ease = camEase,
                        easeDir = camEaseDir
                    }
                });
                // Only emit ZoomCamera from CameraSet if the camera preset's Scale actually changed,
                // so panning between two cameras with the same Scale never overrides an active CameraZoom!
                if (!skipCameraSetZoom && cam.Scale > 0f && MathF.Abs(cam.Scale - lastCamScale) > 0.01f)
                {
                    lastCamScale = cam.Scale;
                    var (zEase, zEaseDir) = isInstant ? ("INSTANT", (string?)null) : SplitVSliceEase(p.EasingType);
                    chartEvents.Add(new
                    {
                        t = tMs,
                        e = "ZoomCamera",
                        v = new
                        {
                            zoom = Math.Round(Math.Clamp(1.0 / cam.Scale, 0.4, 2.5), 3),
                            duration = steps,
                            mode = "direct",
                            ease = zEase,
                            easeDir = zEaseDir
                        }
                    });
                }
            }
            else
            {
                int targetChar = GuessCameraCharacter(level, camIdx, playerObj, oppObj);
                chartEvents.Add(new { t = tMs, e = "FocusCamera", v = new { @char = targetChar, duration = camEase == "CLASSIC" ? 4 : steps, ease = camEase, easeDir = camEaseDir } });
            }
            return;
        }

        if (act.Type == "CameraZoom")
        {
            float zv = Math.Max(0.1f, p.ValueFloat ?? 1f);
            float effectiveScale = Math.Max(0.1f, lastCamScale * zv);
            double vsliceZoom = Math.Round(Math.Clamp(1.0 / effectiveScale, 0.4, 2.5), 3);
            float durSec = ResolveActionDuration(p, bpm, 0f);
            bool isInstant = durSec <= 0.01f;
            int steps = Math.Clamp((int)Math.Round(durSec / (15f / bpm)), 1, 64);
            var (zEase, zEaseDir) = isInstant ? ("INSTANT", (string?)null) : SplitVSliceEase(p.EasingType);
            chartEvents.Add(new
            {
                t = tMs,
                e = "ZoomCamera",
                v = new { zoom = vsliceZoom, duration = steps, mode = "direct", ease = zEase, easeDir = zEaseDir }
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
                    float alpha = ReadOpacityValue(p);
                    float dur = ResolveActionDuration(p, bpm, 0f);
                    chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "alpha", tKind, tName, val = Math.Round(alpha, 3), dur = Math.Round(dur, 3), ease = MapVSliceEase(p.EasingType) } });
                }
                break;

            case "ObjectAnimationSet":
                if (!string.IsNullOrEmpty(tKind))
                {
                    int ai = Math.Max(0, (int)(p.Anim ?? 0f));
                    string animName = (tKind == "prop" || tKind == "hud")
                        ? (ai == 0 ? "idle" : $"anim_{ai}")
                        : (ai < CharAnimNames.Length ? CharAnimNames[ai] : $"extra_{ai}");
                    bool holdLast = false;
                    int origDance = 1;
                    if (objIdx >= 0 && objIdx < level.Scene.Objects.Count &&
                        level.Sprites.TryGetValue(level.Scene.Objects[objIdx].Spr, out var animSpr))
                    {
                        if (animSpr.Def.Data.Count > 0)
                            origDance = animSpr.Def.Data[0].Loop ? 1 : 0;
                        if (ai < animSpr.Def.Data.Count)
                            holdLast = !animSpr.Def.Data[ai].Loop;
                    }
                    chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "anim", tKind, tName, anim = animName, holdLast, origDance } });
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
                        curObjTransform[objIdx] = (tr.Position, tr.Scale);
                        float dur = ResolveActionDuration(p, bpm, 0f);
                        bool isCharTarget = tKind == "bf" || tKind == "dad" || tKind == "gf" || tKind == "extraChar";
                        if (isCharTarget)
                        {
                            float baseX = scObj.Fixed ? tr.Position.X * 1280f : tr.Position.X * worldToVSlice;
                            float baseY = scObj.Fixed ? tr.Position.Y * 720f : tr.Position.Y * worldToVSlice;
                            float avgScl = charSwaps.TryGetValue((objIdx, scObj.Spr), out var ci)
                                ? ci.AvgScale
                                : (((Math.Abs(tr.Scale.X) + Math.Abs(tr.Scale.Y)) * 0.5f) * worldToVSlice);
                            float topX = baseX - target.EffOX * avgScl;
                            float topY = baseY - target.EffOY * avgScl;
                            double fx = Math.Round(topX + (target.OrigW * avgScl) * 0.5f, 1);
                            double fy = Math.Round(topY + (target.OrigH * avgScl), 1);
                            chartEvents.Add(new
                            {
                                t = tMs,
                                e = "FmmEvent",
                                v = new
                                {
                                    kind = "move",
                                    tKind,
                                    tName,
                                    isChar = true,
                                    fx,
                                    fy,
                                    dur = Math.Round(dur, 3),
                                    ease = MapVSliceEase(p.Interpolation ?? p.EasingType)
                                }
                            });
                        }
                        else
                        {
                            float vsScaleX = Math.Abs(tr.Scale.X) * target.AnimScale * worldToVSlice;
                            float vsScaleY = Math.Abs(tr.Scale.Y) * target.AnimScale * worldToVSlice;
                            float outSx = vsScaleX / Math.Max(0.05f, target.AtlasDownscale);
                            float outSy = vsScaleY / Math.Max(0.05f, target.AtlasDownscale);
                            bool isNormFixed = scObj.Fixed && MathF.Abs(tr.Position.X) <= 20f && MathF.Abs(tr.Position.Y) <= 20f;
                            float baseX = isNormFixed ? tr.Position.X * 1280f : tr.Position.X * worldToVSlice;
                            float baseY = isNormFixed ? tr.Position.Y * 720f : tr.Position.Y * worldToVSlice;
                            float vsX = baseX - target.EffOX * vsScaleX;
                            float vsY = baseY - target.EffOY * vsScaleY;
                            chartEvents.Add(new
                            {
                                t = tMs,
                                e = "FmmEvent",
                                v = new
                                {
                                    kind = "move",
                                    tKind,
                                    tName,
                                    isChar = false,
                                    x = Math.Round(vsX, 1),
                                    y = Math.Round(vsY, 1),
                                    sx = Math.Round(outSx, 3),
                                    sy = Math.Round(outSy, 3),
                                    dur = Math.Round(dur, 3),
                                    ease = MapVSliceEase(p.Interpolation ?? p.EasingType)
                                }
                            });
                        }
                    }
                }
                break;

            case "ScreenFlash":
            {
                int r = Math.Clamp((int)Math.Round(p.ColorR ?? 255f), 0, 255);
                int g = Math.Clamp((int)Math.Round(p.ColorG ?? 255f), 0, 255);
                int b = Math.Clamp((int)Math.Round(p.ColorB ?? 255f), 0, 255);
                int a = Math.Clamp((int)Math.Round((p.Alpha ?? 0.5f) * 255f), 1, 255);
                float dur = Math.Clamp(ResolveActionDuration(p, bpm, 0.25f), 0.05f, 4f);
                chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "flash", r, g, b, a, dur = Math.Round(dur, 3) } });
                break;
            }

            case "CameraShake":
            {
                float strength = Math.Clamp((p.Strength ?? 10f) / 1000f, 0.002f, 0.06f);
                float dur;
                if (p.Delay.HasValue || p.Shakes.HasValue)
                {
                    float delay = p.Delay ?? 0.05f;
                    if ((p.TimeUnit ?? "seconds") == "beats") delay *= 60f / Math.Max(1f, bpm);
                    dur = Math.Clamp(delay * Math.Max(1f, p.Shakes ?? 3f), 0.05f, 4f);
                }
                else
                {
                    dur = Math.Clamp(ResolveActionDuration(p, bpm, 0.25f), 0.05f, 4f);
                }
                chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "shake", intensity = Math.Round(strength, 4), dur = Math.Round(dur, 3) } });
                break;
            }

            case "PlayerHealth":
            {
                float delta = (p.ValueFloat ?? 0f) / 15f; // FMM 0..30 -> FNF 0..2
                float minH = p.MinHealth.HasValue ? Math.Clamp(p.MinHealth.Value / 15f, 0f, 2f) : 0f;
                string op = p.Operation ?? "remove";
                chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "health", op, val = Math.Round(delta, 3), minH = Math.Round(minH, 3) } });
                break;
            }

            case "GUI":
                chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "gui", val = p.Value ?? p.VisibleBool ?? true } });
                break;

            case "BarIconChange":
                if (!string.IsNullOrWhiteSpace(p.Sprite))
                {
                    int slot = (int)Math.Round(p.Target ?? 0f);
                    string icId = $"{slug}-{ToSlug(p.Sprite)}";
                    chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "icon", slot, id = icId } });
                }
                break;

            case "ObjectChartChange":
                if (tKind == "bf" || tKind == "dad" || tKind == "gf" || tKind == "extraChar")
                {
                    int newSl = (int)Math.Round(p.StrumLine ?? -1f);
                    chartEvents.Add(new { t = tMs, e = "FmmEvent", v = new { kind = "chartChange", tKind, tName, sl = newSl } });
                }
                break;

            case "ObjectSpriteSet":
                if (!string.IsNullOrWhiteSpace(p.Sprite) && objIdx >= 0 && objIdx < level.Scene.Objects.Count)
                {
                    var scObj = level.Scene.Objects[objIdx];
                    var (curPos, curScl) = curObjTransform.TryGetValue(objIdx, out var ct)
                        ? ct
                        : (scObj.GetPosition(), scObj.GetScale());

                    if (tKind == "bf" || tKind == "dad" || tKind == "gf" || tKind == "extraChar")
                    {
                        SwapCharInfo? swapInfo = null;
                        foreach (var kv in charSwaps)
                        {
                            if (kv.Key.ObjIdx == objIdx && string.Equals(kv.Key.SprName, p.Sprite, StringComparison.OrdinalIgnoreCase))
                            {
                                swapInfo = kv.Value;
                                break;
                            }
                        }
                        if (swapInfo == null)
                            sprToCharInfo.TryGetValue(p.Sprite, out swapInfo);

                        if (swapInfo != null)
                        {
                            // Exact FMM SpriteAnimator anchor -> V-Slice feet conversion so swapped sprite
                            // lands on the EXACT same FMM anchor position as the main sprite!
                            float baseX = scObj.Fixed ? curPos.X * 1280f : curPos.X * worldToVSlice;
                            float baseY = scObj.Fixed ? curPos.Y * 720f : curPos.Y * worldToVSlice;
                            float topX = baseX - swapInfo.EffOX * swapInfo.AvgScale;
                            float topY = baseY - swapInfo.EffOY * swapInfo.AvgScale;
                            double fx = Math.Round(topX + (swapInfo.OrigW * swapInfo.AvgScale) * 0.5f, 1);
                            double fy = Math.Round(topY + (swapInfo.OrigH * swapInfo.AvgScale), 1);

                            chartEvents.Add(new
                            {
                                t = tMs,
                                e = "FmmEvent",
                                v = new { kind = "swapChar", tKind, tName, charId = swapInfo.CharId, fx, fy }
                            });
                        }
                    }
                    else if ((tKind == "prop" || tKind == "hud") &&
                        swapPropAssets.TryGetValue(p.Sprite, out var propInfo))
                    {
                        float vsScaleX = Math.Abs(curScl.X) * propInfo.AnimScale * worldToVSlice;
                        float vsScaleY = Math.Abs(curScl.Y) * propInfo.AnimScale * worldToVSlice;
                        float effOX = curScl.X < 0 ? (propInfo.OrigW - propInfo.AnimOffX) : propInfo.AnimOffX;
                        float effOY = curScl.Y < 0 ? (propInfo.OrigH - propInfo.AnimOffY) : propInfo.AnimOffY;
                        bool isNormFixed = scObj.Fixed && MathF.Abs(curPos.X) <= 20f && MathF.Abs(curPos.Y) <= 20f;
                        float baseX = isNormFixed ? curPos.X * 1280f : curPos.X * worldToVSlice;
                        float baseY = isNormFixed ? curPos.Y * 720f : curPos.Y * worldToVSlice;
                        float vsX = baseX - effOX * vsScaleX;
                        float vsY = baseY - effOY * vsScaleY;
                        float outScaleX = vsScaleX / Math.Max(0.05f, propInfo.AtlasDownscale);
                        float outScaleY = vsScaleY / Math.Max(0.05f, propInfo.AtlasDownscale);
                        bool isPix = propInfo.IsPixel && Math.Max(vsScaleX, vsScaleY) >= 2.0f;

                        chartEvents.Add(new
                        {
                            t = tMs,
                            e = "FmmEvent",
                            v = new
                            {
                                kind = "swapProp",
                                tKind,
                                tName,
                                asset = propInfo.AssetPath,
                                extraAssets = propInfo.ExtraAssetPaths.Count > 0 ? propInfo.ExtraAssetPaths : null,
                                isAnim = propInfo.IsAnim,
                                x = Math.Round(vsX, 1),
                                y = Math.Round(vsY, 1),
                                sx = Math.Round(outScaleX, 3),
                                sy = Math.Round(outScaleY, 3),
                                isPixel = isPix,
                                anims = propInfo.Anims.Select(a => new { name = a.Name, prefix = a.Prefix, fps = a.Fps, looped = a.Looped }).ToList()
                            }
                        });
                    }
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

    private static float ReadOpacityValue(EventActionProps p)
    {
        float? raw = p.ValueFloat;
        if (!raw.HasValue && p.ValueRaw.HasValue && p.ValueRaw.Value.ValueKind == JsonValueKind.String &&
            float.TryParse(p.ValueRaw.Value.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float parsedVal))
        {
            raw = parsedVal;
        }
        raw ??= p.Alpha;
        if (!raw.HasValue && p.Extra != null)
        {
            foreach (var key in new[] { "opacity", "valueFloat", "alpha", "value" })
            {
                if (p.Extra.TryGetValue(key, out var el))
                {
                    if (el.ValueKind == JsonValueKind.Number) { raw = (float)el.GetDouble(); break; }
                    if (el.ValueKind == JsonValueKind.String &&
                        float.TryParse(el.GetString(), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out float pf))
                    { raw = pf; break; }
                }
            }
        }
        float val = raw ?? 1f;
        if (val > 1.001f) val /= 100f;
        return Math.Clamp(val, 0f, 1f);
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

    private static string BuildFmmStageScript(
        string slug,
        float bpm,
        List<InitialTargetState> initialStates,
        List<string> singingProps,
        List<HudSpriteSpec> hudSprites,
        List<MultiPagePropSpec> multiPageProps,
        List<ExtraCharSpec> extraChars,
        List<(string Kind, string Name)> playerSingers,
        Dictionary<int, List<object>> notePackActions)
    {
        string clsName = ToPascalId(slug) + "Stage";
        string singingArr = singingProps.Count == 0
            ? "[]"
            : "[" + string.Join(", ", singingProps.Select(n => $"'{n}'")) + "]";
        string playerSingerKindArr = playerSingers.Count == 0
            ? "[]"
            : "[" + string.Join(", ", playerSingers.Select(s => $"'{s.Kind}'")) + "]";
        string playerSingerNameArr = playerSingers.Count == 0
            ? "[]"
            : "[" + string.Join(", ", playerSingers.Select(s => $"'{s.Name}'")) + "]";

        var initSb = new StringBuilder();
        foreach (var st in initialStates)
        {
            initSb.AppendLine($"    applyInit('{st.Kind}', '{st.Name}', {(st.Visible ? "true" : "false")}, {st.Alpha.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {st.R}, {st.G}, {st.B});");
        }

        var extraBuildSb = new StringBuilder();
        var extraResetSb = new StringBuilder();
        foreach (var ec in extraChars)
        {
            string varName = "ec_" + ToPascalId(ec.Name);
            extraBuildSb.AppendLine($"    var {varName} = CharacterDataParser.fetchCharacter('{ec.CharId}');");
            extraBuildSb.AppendLine($"    if ({varName} != null) {{");
            extraBuildSb.AppendLine($"      addCharacter({varName}, CharacterType.OTHER);");
            extraBuildSb.AppendLine($"      try {{ {varName}.playAnimation('idle', true, false); }} catch (e:Dynamic) {{}}");
            extraBuildSb.AppendLine($"      {varName}.zIndex = {ec.ZIndex};");
            extraBuildSb.AppendLine($"      {varName}.scrollFactor.set({ec.ScrollX.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {ec.ScrollY.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
            extraBuildSb.AppendLine($"      {varName}.setPosition({ec.FeetX.ToString(System.Globalization.CultureInfo.InvariantCulture)} - {varName}.characterOrigin.x, {ec.FeetY.ToString(System.Globalization.CultureInfo.InvariantCulture)} - {varName}.characterOrigin.y);");
            extraBuildSb.AppendLine($"      {varName}.visible = {(ec.Visible ? "true" : "false")};");
            extraBuildSb.AppendLine($"      {varName}.alpha = {ec.Alpha.ToString(System.Globalization.CultureInfo.InvariantCulture)};");
            extraBuildSb.AppendLine($"      {varName}.color = FlxColor.fromRGB({ec.R}, {ec.G}, {ec.B}, 255);");
            extraBuildSb.AppendLine($"      extraCharNames.push('{ec.Name}');");
            extraBuildSb.AppendLine($"      extraChars.push({varName});");
            extraBuildSb.AppendLine($"    }}");

            extraResetSb.AppendLine($"    var r_{varName} = getExtraChar('{ec.Name}'); if (r_{varName} != null) {{ FlxTween.cancelTweensOf(r_{varName}); r_{varName}.setPosition({ec.FeetX.ToString(System.Globalization.CultureInfo.InvariantCulture)} - r_{varName}.characterOrigin.x, {ec.FeetY.ToString(System.Globalization.CultureInfo.InvariantCulture)} - r_{varName}.characterOrigin.y); r_{varName}.visible = {(ec.Visible ? "true" : "false")}; r_{varName}.alpha = {ec.Alpha.ToString(System.Globalization.CultureInfo.InvariantCulture)}; r_{varName}.color = FlxColor.fromRGB({ec.R}, {ec.G}, {ec.B}, 255); }}");
        }
        if (extraChars.Count > 0)
            extraBuildSb.AppendLine("    refresh();");

        var hudBuildSb = new StringBuilder();
        var hudResetSb = new StringBuilder();
        int hudOrder = 0;
        foreach (var hs in hudSprites)
        {
            string varName = "hud_" + ToPascalId(hs.Name);
            int hudZ = 50 + (hudOrder++);
            hudBuildSb.AppendLine($"    var {varName} = new FlxSprite({hs.X.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {hs.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
            if (!hs.IsAnim)
            {
                hudBuildSb.AppendLine($"    {varName}.loadGraphic(Paths.image('{hs.AssetPath}'));");
            }
            else
            {
                if (hs.ExtraAssetPaths.Count > 0)
                {
                    hudBuildSb.AppendLine($"    var {varName}_fr = Paths.getSparrowAtlas('{hs.AssetPath}');");
                    foreach (var ep in hs.ExtraAssetPaths)
                        hudBuildSb.AppendLine($"    if ({varName}_fr != null) {varName}_fr.addAtlas(Paths.getSparrowAtlas('{ep}'));");
                    hudBuildSb.AppendLine($"    {varName}.frames = {varName}_fr;");
                }
                else
                {
                    hudBuildSb.AppendLine($"    {varName}.frames = Paths.getSparrowAtlas('{hs.AssetPath}');");
                }
                foreach (var an in hs.Anims)
                    hudBuildSb.AppendLine($"    {varName}.animation.addByPrefix('{an.Name}', '{an.Prefix}', {an.Fps}, {(an.Looped ? "true" : "false")});");
                hudBuildSb.AppendLine($"    {varName}.animation.play('{hs.StartAnim}');");
            }
            hudBuildSb.AppendLine($"    {varName}.scale.set({hs.ScaleX.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {hs.ScaleY.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
            hudBuildSb.AppendLine($"    {varName}.updateHitbox();");
            hudBuildSb.AppendLine($"    {varName}.setPosition({hs.X.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {hs.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
            hudBuildSb.AppendLine($"    {varName}.scrollFactor.set(0, 0);");
            hudBuildSb.AppendLine($"    {varName}.zIndex = {hudZ};");
            hudBuildSb.AppendLine($"    {varName}.flipX = {(hs.FlipX ? "true" : "false")};");
            hudBuildSb.AppendLine($"    {varName}.antialiasing = {(hs.IsPixel ? "false" : "true")};");
            hudBuildSb.AppendLine($"    {varName}.alpha = {hs.Alpha.ToString(System.Globalization.CultureInfo.InvariantCulture)};");
            hudBuildSb.AppendLine($"    {varName}.visible = {(hs.Visible ? "true" : "false")};");
            hudBuildSb.AppendLine($"    {varName}.color = FlxColor.fromRGB({hs.R}, {hs.G}, {hs.B}, 255);");
            hudBuildSb.AppendLine($"    hudNames.push('{hs.Name}');");
            hudBuildSb.AppendLine($"    hudSprites.push({varName});");

            hudResetSb.AppendLine($"    var r_{varName} = getHudSprite('{hs.Name}'); if (r_{varName} != null) {{ FlxTween.cancelTweensOf(r_{varName}); r_{varName}.setPosition({hs.X.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {hs.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)}); r_{varName}.alpha = {hs.Alpha.ToString(System.Globalization.CultureInfo.InvariantCulture)}; r_{varName}.visible = {(hs.Visible ? "true" : "false")}; r_{varName}.color = FlxColor.fromRGB({hs.R}, {hs.G}, {hs.B}, 255); }}");
        }

        var mpPropSb = new StringBuilder();
        foreach (var mp in multiPageProps)
        {
            string varName = "mp_" + ToPascalId(mp.Name);
            mpPropSb.AppendLine($"    var {varName}:Dynamic = getNamedProp('{mp.Name}');");
            mpPropSb.AppendLine($"    if ({varName} != null) {{");
            mpPropSb.AppendLine($"      var {varName}_fr = Paths.getSparrowAtlas('{mp.AssetPath}');");
            foreach (var ep in mp.ExtraAssetPaths)
                mpPropSb.AppendLine($"      if ({varName}_fr != null) {varName}_fr.addAtlas(Paths.getSparrowAtlas('{ep}'));");
            mpPropSb.AppendLine($"      {varName}.frames = {varName}_fr;");
            foreach (var an in mp.Anims)
                mpPropSb.AppendLine($"      {varName}.animation.addByPrefix('{an.Name}', '{an.Prefix}', {an.Fps}, {(an.Looped ? "true" : "false")});");
            mpPropSb.AppendLine($"      {varName}.animation.play('{mp.StartAnim}');");
            mpPropSb.AppendLine($"    }}");
        }

        var packSb = new StringBuilder();
        double stepSec = 15.0 / Math.Max(1.0, bpm);
        foreach (var kv in notePackActions.OrderBy(k => k.Key))
        {
            packSb.AppendLine($"      case {kv.Key}:");
            foreach (var evObj in kv.Value)
            {
                var eProp = evObj.GetType().GetProperty("e");
                var vProp = evObj.GetType().GetProperty("v");
                string? eKind = eProp?.GetValue(evObj)?.ToString();
                if (vProp == null || string.IsNullOrEmpty(eKind)) continue;
                var vObj = vProp.GetValue(evObj);
                if (vObj == null) continue;

                if (eKind == "FmmEvent")
                {
                    string vJson = JsonSerializer.Serialize(vObj);
                    string vHaxe = System.Text.RegularExpressions.Regex.Replace(vJson, "\"([a-zA-Z_][a-zA-Z0-9_]*)\":", "$1:");
                    packSb.AppendLine($"        applyFmmValue({vHaxe});");
                }
                else if (eKind == "FocusCamera")
                {
                    var vt = vObj.GetType();
                    var chObj = vt.GetProperty("char")?.GetValue(vObj);
                    int ch = chObj != null ? Convert.ToInt32(chObj) : -1;
                    var xObj = vt.GetProperty("x")?.GetValue(vObj);
                    var yObj = vt.GetProperty("y")?.GetValue(vObj);
                    double durSteps = Convert.ToDouble(vt.GetProperty("duration")?.GetValue(vObj) ?? 4);
                    string easeStr = vt.GetProperty("ease")?.GetValue(vObj)?.ToString() ?? "CLASSIC";
                    string? easeDirStr = vt.GetProperty("easeDir")?.GetValue(vObj)?.ToString();
                    double durSec = easeStr == "INSTANT" ? 0.0 : (easeStr == "CLASSIC" ? 0.5 : Math.Round(durSteps * stepSec, 3));
                    string haxeEase = easeStr == "CLASSIC" ? "expoOut" : (easeStr == "INSTANT" ? "linear" : (easeDirStr != null ? easeStr + easeDirStr : easeStr));
                    string xLit = xObj != null ? Convert.ToDouble(xObj).ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
                    string yLit = yObj != null ? Convert.ToDouble(yObj).ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
                    packSb.AppendLine($"        applyPackCam({xLit}, {yLit}, {ch}, {durSec.ToString(System.Globalization.CultureInfo.InvariantCulture)}, '{haxeEase}');");
                }
                else if (eKind == "ZoomCamera")
                {
                    var vt = vObj.GetType();
                    double zoomVal = Convert.ToDouble(vt.GetProperty("zoom")?.GetValue(vObj) ?? 1.0);
                    double durSteps = Convert.ToDouble(vt.GetProperty("duration")?.GetValue(vObj) ?? 4);
                    string easeStr = vt.GetProperty("ease")?.GetValue(vObj)?.ToString() ?? "linear";
                    string? easeDirStr = vt.GetProperty("easeDir")?.GetValue(vObj)?.ToString();
                    double durSec = easeStr == "INSTANT" ? 0.0 : Math.Round(durSteps * stepSec, 3);
                    string haxeEase = easeStr == "INSTANT" ? "linear" : (easeDirStr != null ? easeStr + easeDirStr : easeStr);
                    packSb.AppendLine($"        applyPackZoom({zoomVal.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {durSec.ToString(System.Globalization.CultureInfo.InvariantCulture)}, '{haxeEase}');");
                }
            }
        }

        return $$"""
import funkin.play.stage.Stage;
import funkin.play.PlayState;
import funkin.data.character.CharacterDataParser;
import funkin.play.character.CharacterType;
import flixel.FlxSprite;
import flixel.tweens.FlxTween;
import flixel.tweens.FlxEase;
import flixel.util.FlxColor;

class {{clsName}} extends Stage {
  var singingProps:Array<String> = {{singingArr}};
  var playerSingerKinds:Array<String> = {{playerSingerKindArr}};
  var playerSingerNames:Array<String> = {{playerSingerNameArr}};
  var hudNames:Array<String> = [];
  var hudSprites:Array<FlxSprite> = [];
  var hudAttached:Bool = false;
  var extraCharNames:Array<String> = [];
  var extraChars:Array<Dynamic> = [];
  var activeBf:Dynamic = null;
  var activeDad:Dynamic = null;
  var activeGf:Dynamic = null;
  var bfOrigDance:Int = -1;
  var dadOrigDance:Int = -1;
  var alphaKeys:Array<String> = [];
  var alphaTargets:Array<Float> = [];
  var alphaEndTimes:Array<Float> = [];
  var alphaEases:Array<String> = [];
  var alphaTweens:Array<Dynamic> = [];
  var moveKeys:Array<String> = [];
  var moveTweens:Array<Dynamic> = [];
  var moveScaleTweens:Array<Dynamic> = [];
  var stageElapsed:Float = 0.0;

  public function new() {
    super('{{slug}}');
  }

  public override function onUpdate(event):Void {
    super.onUpdate(event);
    if (event != null && event.elapsed != null) stageElapsed += event.elapsed;
  }

  function targetKey(tKind:String, tName:String):String {
    return (tKind != null ? tKind : '') + ':' + (tName != null ? tName : '');
  }

  function cancelAlphaTween(key:String):Void {
    for (i in 0...alphaKeys.length) {
      if (alphaKeys[i] == key) {
        if (alphaTweens[i] != null) {
          try { alphaTweens[i].cancel(); } catch (e:Dynamic) {}
        }
        alphaKeys.splice(i, 1);
        alphaTargets.splice(i, 1);
        alphaEndTimes.splice(i, 1);
        alphaEases.splice(i, 1);
        alphaTweens.splice(i, 1);
        return;
      }
    }
  }

  function setActiveAlphaFade(key:String, targetVal:Float, dur:Float, easeName:String, tw:Dynamic):Void {
    var endT:Float = stageElapsed + dur;
    for (i in 0...alphaKeys.length) {
      if (alphaKeys[i] == key) {
        alphaTargets[i] = targetVal;
        alphaEndTimes[i] = endT;
        alphaEases[i] = easeName;
        alphaTweens[i] = tw;
        return;
      }
    }
    alphaKeys.push(key);
    alphaTargets.push(targetVal);
    alphaEndTimes.push(endT);
    alphaEases.push(easeName);
    alphaTweens.push(tw);
  }

  function clearActiveAlphaFade(key:String):Void {
    for (i in 0...alphaKeys.length) {
      if (alphaKeys[i] == key) {
        alphaKeys.splice(i, 1);
        alphaTargets.splice(i, 1);
        alphaEndTimes.splice(i, 1);
        alphaEases.splice(i, 1);
        alphaTweens.splice(i, 1);
        return;
      }
    }
  }

  function findActiveAlphaFade(key:String):Int {
    for (i in 0...alphaKeys.length) {
      if (alphaKeys[i] == key) return i;
    }
    return -1;
  }

  function cancelMoveTween(key:String):Void {
    for (i in 0...moveKeys.length) {
      if (moveKeys[i] == key) {
        if (moveTweens[i] != null) { try { moveTweens[i].cancel(); } catch (e:Dynamic) {} }
        if (moveScaleTweens[i] != null) { try { moveScaleTweens[i].cancel(); } catch (e:Dynamic) {} }
        moveKeys.splice(i, 1);
        moveTweens.splice(i, 1);
        moveScaleTweens.splice(i, 1);
        return;
      }
    }
  }

  function setMoveTween(key:String, twPos:Dynamic, twScl:Dynamic):Void {
    cancelMoveTween(key);
    moveKeys.push(key);
    moveTweens.push(twPos);
    moveScaleTweens.push(twScl);
  }

  function cancelAllTrackedTweens():Void {
    for (tw in alphaTweens) { if (tw != null) { try { tw.cancel(); } catch (e:Dynamic) {} } }
    for (tw in moveTweens) { if (tw != null) { try { tw.cancel(); } catch (e:Dynamic) {} } }
    for (tw in moveScaleTweens) { if (tw != null) { try { tw.cancel(); } catch (e:Dynamic) {} } }
    alphaKeys = [];
    alphaTargets = [];
    alphaEndTimes = [];
    alphaEases = [];
    alphaTweens = [];
    moveKeys = [];
    moveTweens = [];
    moveScaleTweens = [];
  }

  function getHudSprite(name:String):FlxSprite {
    for (i in 0...hudNames.length) {
      if (hudNames[i] == name) return hudSprites[i];
    }
    return null;
  }

  function getExtraChar(name:String):Dynamic {
    for (i in 0...extraCharNames.length) {
      if (extraCharNames[i] == name) return extraChars[i];
    }
    return null;
  }

  function setExtraChar(name:String, ch:Dynamic):Void {
    for (i in 0...extraCharNames.length) {
      if (extraCharNames[i] == name) {
        extraChars[i] = ch;
        return;
      }
    }
  }

  function applyInit(tKind:String, tName:String, vis:Bool, alpha:Float, r:Int, g:Int, b:Int):Void {
    var obj:Dynamic = resolveTarget(tKind, tName);
    if (obj == null) return;
    FlxTween.cancelTweensOf(obj);
    obj.visible = vis;
    obj.alpha = alpha;
    obj.color = FlxColor.fromRGB(r, g, b, 255);
  }

  function ensureHudAttached():Void {
    if (hudAttached || hudSprites.length == 0) return;
    if (PlayState.instance == null || PlayState.instance.camHUD == null) return;
    for (spr in hudSprites) {
      if (spr != null) {
        spr.cameras = [PlayState.instance.camHUD];
        PlayState.instance.add(spr);
      }
    }
    hudAttached = true;
    try { PlayState.instance.refresh(); } catch (e:Dynamic) {}
  }

  function setGuiVisible(vis:Bool):Void {
    var ps = PlayState.instance;
    if (ps == null) return;
    try { if (ps.playerStrumline != null) ps.playerStrumline.visible = vis; } catch (e:Dynamic) {}
    try { if (ps.opponentStrumline != null) ps.opponentStrumline.visible = vis; } catch (e:Dynamic) {}
    try { if (ps.healthBar != null) ps.healthBar.visible = vis; } catch (e:Dynamic) {}
    try { if (ps.healthBarBG != null) ps.healthBarBG.visible = vis; } catch (e:Dynamic) {}
    try { if (ps.iconP1 != null) ps.iconP1.visible = vis; } catch (e:Dynamic) {}
    try { if (ps.iconP2 != null) ps.iconP2.visible = vis; } catch (e:Dynamic) {}
    try { if (ps.scoreText != null) ps.scoreText.visible = vis; } catch (e:Dynamic) {}
    try { if (ps.comboPopUps != null) ps.comboPopUps.visible = vis; } catch (e:Dynamic) {}
  }

  function applyInitialState():Void {
    stageElapsed = 0.0;
    activeBf = null;
    activeDad = null;
    activeGf = null;
    bfOrigDance = -1;
    dadOrigDance = -1;
    cancelAllTrackedTweens();
    ensureHudAttached();
    setGuiVisible(true);
{{initSb}}{{extraResetSb}}{{hudResetSb}}  }

  public override function buildStage():Void {
    super.buildStage();
    activeBf = null;
    activeDad = null;
    activeGf = null;
    hudNames = [];
    hudSprites = [];
    hudAttached = false;
    extraCharNames = [];
    extraChars = [];
{{mpPropSb}}{{extraBuildSb}}{{hudBuildSb}}    ensureHudAttached();
    applyInitialState();
  }

  public override function onDestroy(event):Void {
    super.onDestroy(event);
    cancelAllTrackedTweens();
    for (spr in hudSprites) {
      if (spr != null) {
        FlxTween.cancelTweensOf(spr);
        if (PlayState.instance != null) PlayState.instance.remove(spr);
      }
    }
    hudNames = [];
    hudSprites = [];
  }

  public override function onCountdownStart(event):Void {
    super.onCountdownStart(event);
    applyInitialState();
  }

  public override function onSongRetry(event):Void {
    super.onSongRetry(event);
    applyInitialState();
  }

  public override function onBeatHit(event):Void {
    super.onBeatHit(event);
    for (pName in singingProps) {
      var p:Dynamic = getNamedProp(pName);
      if (p == null) p = getHudSprite(pName);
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
    if (tKind == 'bf') return (activeBf != null) ? activeBf : getBoyfriend();
    if (tKind == 'dad') return (activeDad != null) ? activeDad : getDad();
    if (tKind == 'gf') return (activeGf != null) ? activeGf : getGirlfriend();
    if (tKind == 'extraChar') return getExtraChar(tName);
    if (tKind == 'prop') return getNamedProp(tName);
    if (tKind == 'hud') return getHudSprite(tName);
    return null;
  }

  function applyPackCam(x:Dynamic, y:Dynamic, ch:Int, durSec:Float, easeName:String):Void {
    var ps = PlayState.instance;
    if (ps == null) return;
    var tx:Dynamic = x;
    var ty:Dynamic = y;
    if (tx == null || ty == null) {
      var cObj:Dynamic = (ch == 0) ? resolveTarget('bf', '') : ((ch == 2) ? resolveTarget('gf', '') : resolveTarget('dad', ''));
      if (cObj != null && cObj.cameraFocusPoint != null) {
        tx = cObj.cameraFocusPoint.x;
        ty = cObj.cameraFocusPoint.y;
      }
    }
    if (tx != null && ty != null) {
      try {
        ps.tweenCameraToPosition(tx, ty, durSec, resolveEase(easeName));
      } catch (e:Dynamic) {
        if (ps.cameraFollowPoint != null) ps.cameraFollowPoint.setPosition(tx, ty);
      }
    }
  }

  function applyPackZoom(zoom:Float, durSec:Float, easeName:String):Void {
    var ps = PlayState.instance;
    if (ps == null) return;
    try {
      ps.tweenCameraZoom(zoom, durSec, true, resolveEase(easeName));
    } catch (e:Dynamic) {
      if (ps.camGame != null) ps.camGame.zoom = zoom;
    }
  }

  function resolveEase(name:String):Dynamic {
    switch (name) {
      case 'circOut': return FlxEase.circOut;
      case 'quadOut': return FlxEase.quadOut;
      case 'cubicOut': return FlxEase.cubicOut;
      case 'sineOut': return FlxEase.sineOut;
      case 'expoOut': return FlxEase.expoOut;
      case 'bounceOut': return FlxEase.bounceOut;
      case 'elasticOut': return FlxEase.elasticOut;
      case 'backOut': return FlxEase.backOut;
      default: return FlxEase.linear;
    }
  }

  function runPack(packIdx:Int):Void {
    switch (packIdx) {
{{packSb}}      default:
    }
  }

  public override function onNoteHit(event):Void {
    super.onNoteHit(event);
    if (event == null || event.note == null) return;
    if (event.note.noteData != null) {
      var isPlayerNote:Bool = event.note.noteData.getMustHitNote();
      if (isPlayerNote && bfOrigDance >= 0) {
        var bfObj:Dynamic = resolveTarget('bf', '');
        if (bfObj != null) bfObj.danceEvery = bfOrigDance;
        bfOrigDance = -1;
      } else if (!isPlayerNote && dadOrigDance >= 0) {
        var dadObj:Dynamic = resolveTarget('dad', '');
        if (dadObj != null) dadObj.danceEvery = dadOrigDance;
        dadOrigDance = -1;
      }
      if (isPlayerNote && playerSingerNames.length > 0) {
        var dir:Int = event.note.noteData.getDirection();
        if (dir >= 0 && dir <= 3) {
          var charDirs:Array<String> = ['singLEFT', 'singDOWN', 'singUP', 'singRIGHT'];
          var propAnim:String = 'anim_' + (dir + 1);
          for (si in 0...playerSingerNames.length) {
            var sKind:String = playerSingerKinds[si];
            var sObj:Dynamic = resolveTarget(sKind, playerSingerNames[si]);
            if (sObj != null && sObj.visible) {
              if (sKind == 'hud' || sKind == 'prop') {
                if (sObj.animation != null) sObj.animation.play(propAnim, true);
              } else {
                try { sObj.playAnimation(charDirs[dir], true, false); } catch (e:Dynamic) {}
              }
            }
          }
        }
      }
    }
    var k:String = (event.note.noteData != null && event.note.noteData.kind != null) ? event.note.noteData.kind : event.note.kind;
    if (k == null || k == '') return;
    var parts = k.split('_');
    if (parts.length == 0 || parts[0] != 'fmm') return;
    var firedPress:Bool = false;
    var isNeg:Bool = false;
    for (pt in parts) {
      if (pt == 'neg') isNeg = true;
      else if (pt.length > 1 && pt.charAt(0) == 'p') {
        var idx = Std.parseInt(pt.substr(1));
        if (idx != null) { runPack(idx); firedPress = true; }
      }
    }
    if (isNeg && !firedPress && PlayState.instance != null && event.note.noteData != null && event.note.noteData.getMustHitNote()) {
      PlayState.instance.health = Math.max(0.02, PlayState.instance.health - 0.35);
    }
  }

  public override function onNoteMiss(event):Void {
    super.onNoteMiss(event);
    if (event == null || event.note == null) return;
    var k:String = (event.note.noteData != null && event.note.noteData.kind != null) ? event.note.noteData.kind : event.note.kind;
    if (k == null || k == '') return;
    var parts = k.split('_');
    if (parts.length == 0 || parts[0] != 'fmm') return;
    for (pt in parts) {
      if (pt.length > 1 && pt.charAt(0) == 'm') {
        var idx = Std.parseInt(pt.substr(1));
        if (idx != null) runPack(idx);
      }
    }
  }

  function applyFmmValue(v:Dynamic):Void {
    var ps = PlayState.instance;
    if (ps == null || v == null) return;

    var kind:String = v.kind;

    if (kind == 'flash') {
      var fa:Int = (v.a != null) ? Std.int(v.a) : 255;
      if (ps.camGame != null) ps.camGame.flash(FlxColor.fromRGB(Std.int(v.r), Std.int(v.g), Std.int(v.b), fa), v.dur, null, true);
      return;
    }
    if (kind == 'shake') {
      if (ps.camGame != null) ps.camGame.shake(v.intensity, v.dur);
      return;
    }
    if (kind == 'gui') {
      setGuiVisible(v.val == true);
      return;
    }
    if (kind == 'health') {
      var h:Float = ps.health;
      var minH:Float = (v.minH != null) ? v.minH : 0.02;
      if (minH < 0.02) minH = 0.02;
      if (v.op == 'set') h = v.val;
      else if (v.op == 'add') h += v.val;
      else h = Math.max(minH, h - v.val);
      ps.health = Math.max(0.02, Math.min(2.0, h));
      return;
    }
    if (kind == 'icon') {
      var ic:Dynamic = (v.slot == 1) ? ps.iconP1 : ps.iconP2;
      if (ic != null) {
        try {
          ic.configure({ id: v.id, scale: 1.0, flipX: false, isPixel: false, offsets: [0, 0] });
        } catch (e:Dynamic) {
          try { ic.loadCharacter(v.id); } catch (e2:Dynamic) {}
        }
      }
      return;
    }
    if (kind == 'swapChar') {
      var newChar = CharacterDataParser.fetchCharacter(v.charId);
      if (newChar == null) return;
      var tNameStr:String = (v.tName != null) ? v.tName : '';
      var oldChar:Dynamic = resolveTarget(v.tKind, tNameStr);
      var prevColor:Int = (oldChar != null) ? oldChar.color : 0xFFFFFF;
      var prevVis:Bool = (oldChar != null) ? oldChar.visible : true;
      var prevAlpha:Float = (oldChar != null) ? oldChar.alpha : 1.0;
      var prevZ:Int = (oldChar != null) ? oldChar.zIndex : 100;
      var prevSX:Float = (oldChar != null && oldChar.scrollFactor != null) ? oldChar.scrollFactor.x : 1.0;
      var prevSY:Float = (oldChar != null && oldChar.scrollFactor != null) ? oldChar.scrollFactor.y : 1.0;
      var prevCams:Dynamic = (oldChar != null && oldChar.cameras != null) ? oldChar.cameras : [ps.camGame];
      var aKey:String = targetKey(v.tKind, tNameStr);
      var fIdx:Int = findActiveAlphaFade(aKey);
      var hasFade:Bool = fIdx >= 0;
      var fTarget:Float = hasFade ? alphaTargets[fIdx] : prevAlpha;
      var fRem:Float = hasFade ? (alphaEndTimes[fIdx] - stageElapsed) : 0.0;
      var fEase:String = hasFade ? alphaEases[fIdx] : 'linear';
      cancelAlphaTween(aKey);
      cancelMoveTween(aKey);
      if (oldChar != null) {
        try { FlxTween.cancelTweensOf(oldChar); } catch (e:Dynamic) {}
        oldChar.visible = false;
        try { oldChar.characterType = CharacterType.OTHER; } catch (e:Dynamic) {}
        try { characters.remove(oldChar.characterId); } catch (e:Dynamic) {}
        remove(oldChar);
      }
      var cType = (v.tKind == 'bf') ? CharacterType.BF : ((v.tKind == 'gf') ? CharacterType.GF : ((v.tKind == 'dad') ? CharacterType.DAD : CharacterType.OTHER));
      newChar.characterType = cType;
      addCharacter(newChar, cType);
      try { newChar.playAnimation('idle', true, false); } catch (e:Dynamic) {}
      newChar.cameras = prevCams;
      newChar.zIndex = prevZ;
      newChar.scrollFactor.set(prevSX, prevSY);
      if (v.fx != null && v.fy != null) {
        newChar.setPosition(v.fx - newChar.characterOrigin.x, v.fy - newChar.characterOrigin.y);
      }
      newChar.visible = prevVis;
      newChar.alpha = prevAlpha;
      newChar.color = prevColor;
      if (v.tKind == 'bf') activeBf = newChar;
      else if (v.tKind == 'dad') activeDad = newChar;
      else if (v.tKind == 'gf') activeGf = newChar;
      else if (v.tKind == 'extraChar') setExtraChar(tNameStr, newChar);
      if (hasFade) {
        if (fRem > 0.01) {
          var tw = FlxTween.tween(newChar, { alpha: fTarget }, fRem, { ease: resolveEase(fEase), onComplete: function(t) { clearActiveAlphaFade(aKey); } });
          setActiveAlphaFade(aKey, fTarget, fRem, fEase, tw);
        } else {
          newChar.alpha = fTarget;
        }
      }
      refresh();
      return;
    }

    var obj:Dynamic = resolveTarget(v.tKind, v.tName);
    if (obj == null) return;

    if (kind == 'chartChange') {
      if (v.sl == 0) obj.characterType = CharacterType.BF;
      else if (v.sl == 1) obj.characterType = CharacterType.DAD;
      else obj.characterType = CharacterType.OTHER;
      try { obj.playAnimation('idle', true, false); } catch (e:Dynamic) {}
    } else if (kind == 'swapProp') {
      if (v.isAnim == true) {
        var prevAnim:String = (obj.animation != null && obj.animation.curAnim != null) ? obj.animation.curAnim.name : 'idle';
        var swFr = Paths.getSparrowAtlas(v.asset);
        if (swFr != null && v.extraAssets != null) {
          var eaArr:Array<Dynamic> = v.extraAssets;
          for (ep in eaArr) swFr.addAtlas(Paths.getSparrowAtlas(ep));
        }
        obj.frames = swFr;
        if (v.anims != null) {
          var animArr:Array<Dynamic> = v.anims;
          for (an in animArr) {
            obj.animation.addByPrefix(an.name, an.prefix, an.fps, an.looped);
          }
        } else {
          obj.animation.addByPrefix('idle', 'idle_', 24, true);
        }
        if (obj.animation != null && obj.animation.exists(prevAnim)) obj.animation.play(prevAnim, true);
        else obj.animation.play('idle', true);
      } else {
        obj.loadGraphic(Paths.image(v.asset));
      }
      if (v.sx != null && v.sy != null) {
        obj.scale.set(v.sx, v.sy);
        if (obj.updateHitbox != null) obj.updateHitbox();
      }
      if (v.x != null && v.y != null) {
        obj.setPosition(v.x, v.y);
      }
      if (v.isPixel != null) obj.antialiasing = (v.isPixel != true);
    } else if (kind == 'vis') {
      obj.visible = (v.val == true);
    } else if (kind == 'alpha') {
      var aKey:String = targetKey(v.tKind, v.tName);
      cancelAlphaTween(aKey);
      if (v.dur > 0.01) {
        var tw = FlxTween.tween(obj, { alpha: v.val }, v.dur, { ease: resolveEase(v.ease), onComplete: function(t) { clearActiveAlphaFade(aKey); } });
        setActiveAlphaFade(aKey, v.val, v.dur, v.ease, tw);
      } else {
        obj.alpha = v.val;
      }
    } else if (kind == 'sing') {
      try {
        obj.playAnimation(v.anim, true, false);
      } catch (e:Dynamic) {
        if (obj.animation != null) obj.animation.play(v.anim, true);
      }
    } else if (kind == 'anim') {
      var isCharKind:Bool = (v.tKind == 'bf' || v.tKind == 'dad' || v.tKind == 'gf' || v.tKind == 'extraChar');
      if (isCharKind) {
        var origD:Int = (v.origDance != null) ? Std.int(v.origDance) : 1;
        if (v.anim == 'idle') {
          obj.danceEvery = origD;
          if (v.tKind == 'bf') bfOrigDance = -1;
          else if (v.tKind == 'dad') dadOrigDance = -1;
        } else if (v.holdLast == true) {
          if (v.tKind == 'bf' && bfOrigDance < 0) bfOrigDance = origD;
          else if (v.tKind == 'dad' && dadOrigDance < 0) dadOrigDance = origD;
          obj.danceEvery = 0;
        }
      }
      try {
        obj.playAnimation(v.anim, true, v.anim != 'idle');
      } catch (e:Dynamic) {
        if (obj.animation != null) obj.animation.play(v.anim, true);
      }
    } else if (kind == 'tint') {
      obj.color = FlxColor.fromRGB(Std.int(v.r), Std.int(v.g), Std.int(v.b), 255);
    } else if (kind == 'move') {
      var mKey:String = targetKey(v.tKind, v.tName);
      cancelMoveTween(mKey);
      if (v.isChar == true && v.fx != null && v.fy != null) {
        var tx:Float = v.fx - obj.characterOrigin.x;
        var ty:Float = v.fy - obj.characterOrigin.y;
        if (v.dur > 0.01) {
          var twP = FlxTween.tween(obj, { x: tx, y: ty }, v.dur, { ease: resolveEase(v.ease) });
          setMoveTween(mKey, twP, null);
        } else {
          obj.setPosition(tx, ty);
        }
      } else {
        var scaleChanged:Bool = obj.scale != null && v.sx != null && v.sy != null && (Math.abs(obj.scale.x - v.sx) > 0.005 || Math.abs(obj.scale.y - v.sy) > 0.005);
        if (v.dur > 0.01) {
          var twP = FlxTween.tween(obj, { x: v.x, y: v.y }, v.dur, { ease: resolveEase(v.ease) });
          var twS:Dynamic = scaleChanged ? FlxTween.tween(obj.scale, { x: v.sx, y: v.sy }, v.dur, { ease: resolveEase(v.ease), onUpdate: function(t) { if (obj.updateHitbox != null) obj.updateHitbox(); } }) : null;
          setMoveTween(mKey, twP, twS);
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

  public override function onSongEvent(scriptEvent):Void {
    super.onSongEvent(scriptEvent);
    if (scriptEvent == null || scriptEvent.eventData == null) return;
    if (scriptEvent.eventData.eventKind != 'FmmEvent') return;
    applyFmmValue(scriptEvent.eventData.value);
  }
}
""";
    }

    private static (string Ease, string? EaseDir) SplitVSliceEase(string? fmmEase) => (fmmEase ?? "linear").ToLowerInvariant() switch
    {
        "circ" => ("circ", "Out"),
        "quad" => ("quad", "Out"),
        "cubic" => ("cubic", "Out"),
        "sine" => ("sine", "Out"),
        "expo" => ("expo", "Out"),
        "bounce" => ("bounce", "Out"),
        "elastic" => ("elastic", "Out"),
        "back" => ("back", "Out"),
        "default" => ("expo", "Out"),
        _ => ("linear", null)
    };

    private static string MapVSliceEase(string? fmmEase) => (fmmEase ?? "linear").ToLowerInvariant() switch
    {
        "circ" => "circOut",
        "quad" => "quadOut",
        "cubic" => "cubicOut",
        "sine" => "sineOut",
        "expo" => "expoOut",
        "bounce" => "bounceOut",
        "elastic" => "elasticOut",
        "back" => "backOut",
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
