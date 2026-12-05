using System;
using System.Collections.Generic;
using System.Diagnostics;
using BTD_Mod_Helper.Extensions;
using Il2CppAssets.Scripts;
using Il2CppAssets.Scripts.Models.Map;
using Il2CppAssets.Scripts.Models.Towers;
using Il2CppAssets.Scripts.Models.Towers.Behaviors;
using Il2CppAssets.Scripts.Simulation.SMath;
using FreezeNearbyWater = Il2CppAssets.Scripts.Simulation.Towers.Behaviors.FreezeNearbyWater;
using CreateNearbyWater = Il2CppAssets.Scripts.Simulation.Towers.Behaviors.CreateNearbyWater;
using Il2CppAssets.Scripts.Unity.UI_New.InGame;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using static PixelPerfectPlacement.PixelPerfectPlacementMod;
using UIInputManager = Il2CppAssets.Scripts.Unity.UI_New.InGame.InputManager;
using Vector2 = UnityEngine.Vector2;
using Math = System.Math;

namespace PixelPerfectPlacement;

/// <summary>
/// Game glue: decides when to snap, gathers obstacles from the game, runs <see cref="SnapSolver"/> with the game's own
/// placement check, and feeds the chosen spot into the game's placement flow.
///
/// Flow inside the game's InputManager.Update (found by reading the game code):
///   cursor raycast -> cursorPositionWorld -> (CursorUp -> TryPlace) -> entityPositionWorld = cursor (Follow mode)
///   -> bridge.QueryPlacementPosition(entityPositionWorld) positions the ghost and decides valid/invalid.
/// We swap the position handed to QueryPlacementPosition (ghost + validity), then set entityPositionWorld and
/// lastValidPosition afterwards (what TryPlace actually places at).
/// </summary>
internal static class Snapper
{
    // Per-frame state
    public static bool InUpdate;
    private static UIInputManager currentIm;
    private static bool snapActive;
    private static int updateFrame = -10;

    // Result
    private static V? target;
    private static int targetFrame = -10;

    /// <summary>We moved the game's ghost to a snap spot and haven't handed it back to the cursor yet.</summary>
    private static bool entityOverridden;

    // Candidate cache
    private static List<Candidate> candidates = new();
    private static V lastQuery;
    private static int lastComputeFrame = -1000;
    private static string lastModelName;
    private static double lastSolveMs;

    // Scroll selection
    private static int selected;
    private static bool scrolled;
    private static V scrollAnchor;
    private static V selectedPos;
    private static int pendingScroll;
    private static bool legacyScrollBroken;

    // Area obstacles, cached
    private static List<Feature> areaFeatures = new();
    private static Terrain terrain = new();
    private static float areaFeaturesTime = -1000;
    private static string areaFeaturesModel;
    private static long areaSignature;
    private static string lastDumped;

    // Diagnostics (debug logging only): how often the area model disagrees with the game at the cursor
    private static int modelChecks, modelMismatches;
    private static float lastMismatchLog = -100;

    // Placement zones (Silas, Arctic Wind, ...), cached
    private static Dictionary<int, List<Zone>> zones = new();
    private static int zonesFrame = -1000;
    private static int zonesTowerCount = -1;
    private static string zoneSignature = "";

    private static int errorCount;
    private static float lastErrorTime = -100;

    public static void Reset()
    {
        target = null;
        entityOverridden = false;
        candidates = new List<Candidate>();
        lastComputeFrame = -1000;
        lastModelName = null;
        selected = 0;
        scrolled = false;
        pendingScroll = 0;
        areaFeatures = new List<Feature>();
        terrain = new Terrain();
        areaFeaturesTime = -1000;
        areaFeaturesModel = null;
        areaSignature = 0;
        lastDumped = null;
        zones = new Dictionary<int, List<Zone>>();
        zonesFrame = -1000;
        zonesTowerCount = -1;
        zoneSignature = "";
        Ghosts.Clear();
    }

    public static void OnExitPlacement()
    {
        target = null;
        entityOverridden = false;
        candidates = new List<Candidate>();
        lastComputeFrame = -1000;
        scrolled = false;
        selected = 0;
        Ghosts.Clear();
    }

    private static bool IsTowerPlacement(UIInputManager im) =>
        im != null && im.IsInPlacementMode && im.placementModel != null && !im.IsEditorPlacementMode;

    // ---------------------------------------------------------------- hooks

    public static void BeforeUpdate(UIInputManager im)
    {
        InUpdate = true;
        updateFrame = Time.frameCount;
        currentIm = im;
        snapActive = false;

        if (!IsTowerPlacement(im) || InGame.instance == null || InGame.Bridge == null || InGame.Bridge.IsSpectatorMode)
        {
            return;
        }

        var held = SnapKey.IsPressed();
        snapActive = AlwaysSnap ? !held : held;
        if (!snapActive)
        {
            if (entityOverridden) ReleaseGhost(im);
            return;
        }

        var scroll = ReadScroll();
        if (scroll != 0) pendingScroll += scroll;
    }

    /// <summary>
    /// Snapping just stopped: put the game's ghost back under the cursor. The game doesn't always move the ghost to the
    /// cursor by itself: with Nudge Mode, pressing the mouse while the ghost is away from the cursor starts a nudge from
    /// wherever the ghost is, which would still be the snap spot, and the tower would be placed there.
    /// </summary>
    private static void ReleaseGhost(UIInputManager im)
    {
        entityOverridden = false;
        target = null;
        Ghosts.Hide();
        try
        {
            var cursor = im.cursorPositionWorld;
            im.entityPositionWorld = cursor;
            im.lastValidPosition = new Il2CppSystem.Nullable<Vector2>(cursor);
            if (DebugLogging) Log.Msg($"Snap released, ghost back at the cursor {new V(cursor.x, cursor.y)}");
        }
        catch (Exception e)
        {
            ReportError(e);
        }
    }

    /// <summary>Called right before the game asks where the ghost tower goes and whether it's valid.</summary>
    public static void BeforeQuery(ref Vector2 pos, TowerModel tm)
    {
        if (!InUpdate || !snapActive || currentIm == null || tm == null || updateFrame != Time.frameCount) return;
        if (tm.Pointer != currentIm.placementModel.Pointer) return;

        try
        {
            if (target.HasValue && targetFrame == Time.frameCount)
            {
                pos = new Vector2((float) target.Value.X, (float) target.Value.Y);
                return;
            }

            // The real cursor, not pos: pos is the ghost's position, which the game may move on its own
            // (nudge mode, mouse press/release) and which we set to the snapped spot ourselves.
            var cursor = currentIm.cursorPositionWorld;
            var q = new V(cursor.x, cursor.y);
            UpdateCandidates(q, tm, currentIm);

            if (candidates.Count == 0)
            {
                target = null;
                return;
            }

            ApplySelection(q);
            var t = candidates[selected].P;
            target = t;
            targetFrame = Time.frameCount;
            pos = new Vector2((float) t.X, (float) t.Y);
        }
        catch (Exception e)
        {
            ReportError(e);
            target = null;
        }
    }

    public static void AfterUpdate(UIInputManager im)
    {
        InUpdate = false;
        try
        {

            if (snapActive && target.HasValue && targetFrame == Time.frameCount)
            {
                var t = new Vector2((float) target.Value.X, (float) target.Value.Y);
                im.entityPositionWorld = t;
                im.lastValidPosition = new Il2CppSystem.Nullable<Vector2>(t);
                entityOverridden = true;
                Ghosts.Show(im, candidates, selected);
            }
            else
            {
                Ghosts.Hide();
            }
        }
        catch (Exception e)
        {
            ReportError(e);
        }
    }

    /// <summary>TryPlace runs inside Update before this frame's query, so it uses last frame's snap.</summary>
    public static void BeforeTryPlace(UIInputManager im)
    {
        try
        {
            if (!target.HasValue || Time.frameCount - targetFrame > 1 || !IsTowerPlacement(im)) return;
            var held = SnapKey.IsPressed();
            if (!(AlwaysSnap ? !held : held)) return;

            var t = new Vector2((float) target.Value.X, (float) target.Value.Y);
            im.entityPositionWorld = t;
            im.lastValidPosition = new Il2CppSystem.Nullable<Vector2>(t);
            entityOverridden = true;

            if (DebugLogging) Log.Msg($"Placing at snapped spot {target.Value}");
        }
        catch (Exception e)
        {
            ReportError(e);
        }
    }

    // ---------------------------------------------------------------- candidates

    private static void UpdateCandidates(V q, TowerModel tm, UIInputManager im)
    {
        var frame = Time.frameCount;
        var modelName = tm.name;
        var moved = V.Dist(q, lastQuery) > 0.01;
        var modelChanged = modelName != lastModelName;
        var age = frame - lastComputeFrame;

        // Throttle when a solve is expensive: recompute at most every 1-3 frames while the cursor moves.
        var minAge = lastSolveMs < 6 ? 1 : lastSolveMs < 12 ? 2 : 3;
        var needed = modelChanged || age >= 20 || (moved && age >= minAge);
        if (!needed) return;

        var sw = Stopwatch.StartNew();

        var r = FootprintRadius(tm);
        var forId = im.placementEntityId;
        var bridge = InGame.Bridge;
        var inputId = bridge.GetInputId();

        var features = GatherFeatures(tm, r, forId, frame);
        var rArea = terrain.R;

        bool Ok(V p) => bridge.CanPlaceTowerAt(new Vector2((float) p.X, (float) p.Y), tm, inputId, forId);

        var want = 1 + (ShowGhosts ? Math.Max(0, (int) GhostCount) : 0) + 2;
        var range = (double) SnapRange;
        var bonus = (double) CornerMagnet * r;
        var calls = 0;
        var kept = 0;
        var notes = "";

        List<Candidate> Run(double searchRange, bool useModel)
        {
            var found = SnapSolver.Solve(q, r, rArea, features, terrain, Ok, searchRange, bonus, want,
                useModel ? 40 : 20, useModel);
            calls += SnapSolver.OracleCalls;
            if (useModel) kept += SnapSolver.RawKept;
            return found;
        }

        candidates = Run(range, true);

        // Safety net: if the area model ruled out everything, let the game's own check decide
        if (candidates.Count == 0)
        {
            candidates = Run(range, false);
            if (candidates.Count > 0) notes += " (found without area model)";
        }

        // Cursor in the middle of a wide road / water: look further out rather than showing nothing
        if (candidates.Count == 0 && !Ok(q))
        {
            candidates = Run(range * 2.5, true);
            if (candidates.Count == 0) candidates = Run(range * 2.5, false);
            notes += " (wide search)";
        }

        sw.Stop();
        lastSolveMs = sw.Elapsed.TotalMilliseconds;
        lastQuery = q;
        lastComputeFrame = frame;
        lastModelName = modelName;

        if (DebugLogging)
        {
            CheckModel(q, r, features, Ok);
            Log.Msg($"Snap: cursor {q}, radius {r:0.###}/{rArea:0.###}, {features.Count} obstacles, {kept} raw kept, " +
                    $"{candidates.Count} spots, {calls} checks, {lastSolveMs:0.0} ms" +
                    (candidates.Count > 0 ? $", best {candidates[0]}" : "") + notes);
        }
    }

    /// <summary>Debug only: compare the area model with the game at the cursor and log disagreements.</summary>
    private static void CheckModel(V q, double r, List<Feature> features, Func<V, bool> ok)
    {
        var model = terrain.Legal(q);
        if (model)
        {
            foreach (var f in features)
            {
                if (f.K == Feature.Kind.Circle && f.Gap(q, r, terrain.R) < 0)
                {
                    model = false;
                    break;
                }
            }
        }
        var game = ok(q);
        modelChecks++;
        if (model == game) return;
        modelMismatches++;
        if (Time.realtimeSinceStartup - lastMismatchLog < 1) return;
        lastMismatchLog = Time.realtimeSinceStartup;

        var baseLayer = terrain.BaseAt(q);
        Log.Msg($"Area model disagrees at {q}: model says {(model ? "allowed" : "blocked")}, game says " +
                $"{(game ? "allowed" : "blocked")}; area under cursor: " +
                (baseLayer != null ? $"#{terrain.Layers.IndexOf(baseLayer)} {baseLayer}" : "none") +
                $" ({modelMismatches} of {modelChecks} checks so far)");
    }

    private static void ApplySelection(V q)
    {
        var n = candidates.Count;

        if (pendingScroll != 0)
        {
            var current = scrolled ? selected : 0;
            selected = ((current - pendingScroll) % n + n) % n;
            pendingScroll = 0;
            scrolled = true;
            scrollAnchor = q;
            selectedPos = candidates[selected].P;
            return;
        }

        if (scrolled)
        {
            // Keep the spot you scrolled to while the cursor stays near where you scrolled
            if (V.Dist(q, scrollAnchor) > 8)
            {
                scrolled = false;
                selected = 0;
                return;
            }

            var best = -1;
            var bestD = double.MaxValue;
            for (var i = 0; i < n; i++)
            {
                var d = V.Dist(candidates[i].P, selectedPos);
                if (d < bestD)
                {
                    bestD = d;
                    best = i;
                }
            }

            if (best >= 0 && bestD < 1.0)
            {
                selected = best;
                selectedPos = candidates[best].P;
            }
            else
            {
                scrolled = false;
                selected = 0;
            }
            return;
        }

        selected = 0;
    }

    private static int ReadScroll()
    {
        float delta = 0;
        if (!legacyScrollBroken)
        {
            try
            {
                var s = Input.mouseScrollDelta;
                delta = s.y != 0 ? s.y : s.x;
            }
            catch
            {
                legacyScrollBroken = true;
            }
        }

        if (legacyScrollBroken)
        {
            var mouse = UnityEngine.InputSystem.Mouse.current;
            if (mouse != null)
            {
                var s = mouse.scroll.ReadValue();
                delta = s.y != 0 ? s.y : s.x;
            }
        }

        return delta > 0.01f ? 1 : delta < -0.01f ? -1 : 0;
    }

    // ---------------------------------------------------------------- obstacles

    public static float FootprintRadius(TowerModel tm)
    {
        var fp = tm.footprint;
        if (fp != null)
        {
            var circle = fp.TryCast<CircleFootprintModel>();
            if (circle != null && circle.radius > 0) return circle.radius;
            var rect = fp.TryCast<RectangleFootprintModel>();
            if (rect != null) return Math.Max(rect.xWidth, rect.yWidth) / 2f;
        }
        return tm.radius;
    }

    private static List<Feature> GatherFeatures(TowerModel tm, float r, ObjectId forId, int frame)
    {
        var features = new List<Feature>();
        var towers = InGame.instance.GetTowers();
        var modelChanged = areaFeaturesModel != tm.name;
        var rebuild = modelChanged || Time.realtimeSinceStartup - areaFeaturesTime > 30;

        // Zones that make water (or land) placeable (Silas, Arctic Wind, ...) and the map's areas: checked now and
        // then and whenever a tower is placed or sold; the area obstacles are rebuilt when either changes.
        var towerCount = towers?.Count ?? 0;
        if (modelChanged || frame - zonesFrame >= 30 || towerCount != zonesTowerCount)
        {
            var found = GatherZones(tm, forId);
            var signature = ZoneSignature(found);
            if (signature != zoneSignature)
            {
                zoneSignature = signature;
                rebuild = true;
                if (DebugLogging)
                {
                    foreach (var pair in found)
                    {
                        Log.Msg($"Placement zones letting {tm.name} stand on {(AreaType) pair.Key}: {string.Join(", ", pair.Value)}");
                    }
                }
            }
            zones = found;
            zonesFrame = frame;
            zonesTowerCount = towerCount;

            var areaSig = AreaSignature();
            if (areaSig != areaSignature)
            {
                areaSignature = areaSig;
                rebuild = true;
            }
        }

        if (rebuild)
        {
            BuildTerrain(tm, zones, out terrain, out areaFeatures);
            areaFeaturesTime = Time.realtimeSinceStartup;
            areaFeaturesModel = tm.name;
        }
        features.AddRange(areaFeatures);

        // Other towers
        var selfFp = tm.footprint;
        if (towers != null && (selfFp == null || !selfFp.ignoresTowerOverlap))
        {
            foreach (var tower in towers)
            {
                if (tower == null || tower.IsDestroyed) continue;
                if (tower.Id == forId) continue;

                var model = tower.towerModel;
                if (model == null) continue;
                var fp = model.footprint;
                if (fp != null && (fp.doesntBlockTowerPlacement || fp.ignoresTowerOverlap)) continue;

                var pos = tower.Position;
                features.Add(new Feature
                {
                    K = Feature.Kind.Circle,
                    C = new V(pos.X, pos.Y),
                    Rad = FootprintRadius(model)
                });
            }
        }

        return features;
    }

    /// <summary>Radius of the tower's footprint as the game checks it against areas (Map.CanPlace).</summary>
    public static float AreaRadius(TowerModel tm)
    {
        var rect = tm.footprint?.TryCast<RectangleFootprintModel>();
        if (rect != null) return 0.375f * Math.Max(rect.xWidth, rect.yWidth);
        return 0.75f * tm.radius;
    }

    /// <summary>
    /// Towers whose zone lets this tower stand on an area type it normally can't, keyed by that area type.
    /// Same rule as the game's Map.ZoneAllowsPlacement: FreezeNearbyWater (Silas, Arctic Wind, ...) lets towers that
    /// can stand on land stand on water, CreateNearbyWater lets towers that can stand on water stand on land. Only the
    /// placed tower's center has to be inside the zone.
    /// </summary>
    private static Dictionary<int, List<Zone>> GatherZones(TowerModel tm, ObjectId forId)
    {
        var result = new Dictionary<int, List<Zone>>();
        var onLand = tm.ContainsAreaType(AreaType.land) && !tm.IsPlaceableInAreaType(AreaType.water);
        var onWater = tm.ContainsAreaType(AreaType.water) && !tm.IsPlaceableInAreaType(AreaType.land);
        if (!onLand && !onWater) return result;

        var towers = InGame.instance.GetTowers();
        if (towers == null) return result;

        foreach (var tower in towers)
        {
            if (tower == null || tower.IsDestroyed || tower.Id == forId) continue;

            var pos = tower.Position;
            var center = new V(pos.X, pos.Y);
            var simCenter = new Il2CppAssets.Scripts.Simulation.SMath.Vector2(pos.X, pos.Y);

            if (onLand)
            {
                foreach (var b in tower.GetTowerBehaviors<FreezeNearbyWater>())
                {
                    // IsInZone at its own center is false exactly when the game ignores the zone (disabled, suspended)
                    if (b == null || b.isDisabled || !b.IsInZone(simCenter)) continue;
                    var radius = b.GetRange();
                    if (radius > 0) AddZone(result, (int) AreaType.water, new Zone(center, radius));
                }
            }

            if (onWater)
            {
                foreach (var b in tower.GetTowerBehaviors<CreateNearbyWater>())
                {
                    if (b == null || b.isDisabled || !b.IsInZone(simCenter)) continue;
                    var radius = b.GetRange();
                    if (radius > 0) AddZone(result, (int) AreaType.land, new Zone(center, radius));
                }
            }
        }

        return result;
    }

    private static void AddZone(Dictionary<int, List<Zone>> zonesByType, int areaType, Zone zone)
    {
        if (!zonesByType.TryGetValue(areaType, out var list))
        {
            list = new List<Zone>();
            zonesByType[areaType] = list;
        }
        list.Add(zone);
    }

    private static string ZoneSignature(Dictionary<int, List<Zone>> zonesByType)
    {
        if (zonesByType.Count == 0) return "";
        var sb = new System.Text.StringBuilder();
        foreach (var pair in zonesByType)
        {
            sb.Append(pair.Key).Append(':');
            foreach (var z in pair.Value) sb.Append($"{z.C.X:0.##},{z.C.Y:0.##},{z.R:0.##};");
        }
        return sb.ToString();
    }

    /// <summary>Cheap fingerprint of the map's areas, to notice areas appearing, moving or switching on/off.</summary>
    private static long AreaSignature()
    {
        var areas = InGame.instance.GetMap()?.areas;
        if (areas == null) return 0;
        unchecked
        {
            long h = areas.Count;
            for (var i = 0; i < areas.Count; i++)
            {
                var area = areas[i];
                if (area == null) continue;
                h = h * 31 + (area.isActive ? 1 : 2);
                var am = area.areaModel;
                if (am == null) continue;
                h = h * 31 + (int) am.type;
                h = h * 31 + BitConverter.SingleToInt32Bits(am.height);
                var pts = am.polygon?.points;
                if (pts != null && pts.Length > 0)
                {
                    h = h * 31 + BitConverter.SingleToInt32Bits(pts[0].x);
                    h = h * 31 + BitConverter.SingleToInt32Bits(pts[0].y);
                }
            }
            return h;
        }
    }

    /// <summary>
    /// The map's areas in the game's order, with what this tower may stand on (the game's own
    /// TowerModel.IsPlaceableInAreaType, plus zones), turned into touchable edges, corners and zone rims.
    /// </summary>
    private static void BuildTerrain(TowerModel tm, Dictionary<int, List<Zone>> zonesByType, out Terrain built,
        out List<Feature> features)
    {
        built = new Terrain { R = AreaRadius(tm) };
        features = new List<Feature>();
        var areas = InGame.instance.GetMap()?.areas;
        if (areas == null) return;

        var placeable = new Dictionary<int, bool>();
        for (var i = 0; i < areas.Count; i++)
        {
            var area = areas[i];
            var am = area?.areaModel;
            if (am == null || !area.isActive) continue;
            var type = (int) am.type;
            if (am.type == AreaType.removable) continue; // the game skips these when placing

            var outer = ToPoints(am.polygon);
            var holeList = new List<V[]>();
            var holes = am.holes;
            if (holes != null)
            {
                for (var h = 0; h < holes.Length; h++)
                {
                    var hole = ToPoints(holes[h]);
                    if (hole != null) holeList.Add(hole);
                }
            }
            var region = Region.Create(outer, holeList);
            if (region == null) continue;

            if (!placeable.TryGetValue(type, out var canStand))
            {
                canStand = tm.IsPlaceableInAreaType(am.type);
                placeable[type] = canStand;
            }

            // Locked areas ignore zones (game rule)
            List<Zone> zonesHere = null;
            if (!canStand && !am.lockedArea) zonesByType?.TryGetValue(type, out zonesHere);

            built.Layers.Add(new AreaLayer
            {
                Region = region,
                Height = am.height,
                Type = type,
                IsTrack = am.type == AreaType.track,
                Placeable = canStand,
                Zones = zonesHere,
                ProhibitTrack = am.prohibitTrackPlacement
            });
        }

        ObstacleBuilder.Build(built, features);

        if (DebugLogging)
        {
            Log.Msg($"Map areas for {tm.name} (area radius {built.R:0.##}): {built.Layers.Count} areas, " +
                    $"{features.Count} edges/corners/zone rims");
            var dumpKey = $"{tm.name}|{areaSignature}|{zoneSignature}";
            if (dumpKey != lastDumped)
            {
                lastDumped = dumpKey;
                for (var i = 0; i < built.Layers.Count; i++) Log.Msg($"  area #{i}: {built.Layers[i]}");
            }
        }
    }

    private static V[] ToPoints(Polygon polygon)
    {
        if (polygon == null) return null;
        Il2CppStructArray<Il2CppAssets.Scripts.Simulation.SMath.Vector2> points = polygon.points;
        if (points == null || points.Length < 3) return null;

        var pts = new V[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            var p = points[i];
            pts[i] = new V(p.x, p.y);
        }
        return pts;
    }
    // ---------------------------------------------------------------- errors

    public static void ReportError(Exception e)
    {
        errorCount++;
        if (Time.realtimeSinceStartup - lastErrorTime > 5)
        {
            lastErrorTime = Time.realtimeSinceStartup;
            Log.Error($"Snapping error ({errorCount} so far): {e}");
        }
    }
}
