using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PixelPerfectPlacement;

// Fake world following the game's placement rule (Map.CanPlace), implemented here independently of the mod's model:
// - the area under the tower's center is the first area in the list containing it; the tower must be allowed on it
//   (or be inside a placement zone if the area is zoned)
// - other areas 0..5 higher that the tower isn't allowed on must not come within the area radius of the center
// - a footprint hanging over the edge of the area under it needs another area (within 5 up or down) to hold it
// - towers may not overlap (footprint radius)

static class Program
{
    static int failures;

    sealed class Layer
    {
        public V[] Outer;
        public V[][] Holes = Array.Empty<V[]>();
        public double H;
        public bool Placeable;
        public bool Zoned;
    }

    static double DistToSeg(V p, V a, V b) => Math.Sqrt(V.SegmentDistSq(p, a, b));

    static bool Inside(V p, V[] poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
        {
            if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y) &&
                p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X)
                inside = !inside;
        }
        return inside;
    }

    static V[] Box(double x0, double y0, double x1, double y1) => new[] { new V(x0, y0), new V(x1, y0), new V(x1, y1), new V(x0, y1) };

    sealed class World
    {
        public List<V[]> Polys = new();         // blocked areas (track, water...) at height 0, listed before the ground
        public HashSet<int> WaterPolys = new(); // Polys that placement zones open up
        public List<Layer> Extra = new();       // more areas, listed first (layering tests)
        public bool Ground = true;              // a placeable ground area under everything, last in the list
        public List<(V c, double r)> Towers = new();
        public List<(V c, double R)> Zones = new();
        public double AreaFactor = 1.0;         // area radius = tower radius * this (the game uses 0.75)

        public List<Layer> Layers()
        {
            var list = new List<Layer>(Extra);
            for (var i = 0; i < Polys.Count; i++)
                list.Add(new Layer { Outer = Polys[i], H = 0, Placeable = false, Zoned = WaterPolys.Contains(i) });
            if (Ground) list.Add(new Layer { Outer = Box(-1000, -1000, 1000, 1000), H = 0, Placeable = true });
            return list;
        }

        bool InZone(V p) => Zones.Any(z => (p - z.c).LengthSq <= z.R * z.R);

        static bool InLayer(Layer l, V p) => Inside(p, l.Outer) && !l.Holes.Any(h => Inside(p, h));

        static double LayerEdgeDist(Layer l, V p)
        {
            var best = double.MaxValue;
            foreach (var loop in new[] { l.Outer }.Concat(l.Holes))
                for (var i = 0; i < loop.Length; i++)
                    best = Math.Min(best, DistToSeg(p, loop[i], loop[(i + 1) % loop.Length]));
            return best;
        }

        public bool CanPlace(V p, double r) => CanPlace(p, r, r * AreaFactor);

        public bool CanPlace(V p, double rTower, double rArea)
        {
            p = new V((float) p.X, (float) p.Y); // the game works in floats
            var zoned = InZone(p);
            bool Standable(Layer l) => l.Placeable || (l.Zoned && zoned);

            var layers = Layers();
            var b = layers.FirstOrDefault(l => InLayer(l, p));
            if (b == null || !Standable(b)) return false;
            foreach (var l in layers)
            {
                if (l == b) continue;
                var dh = l.H - b.H;
                if (dh < 0 || dh > 5) continue;
                if (Standable(l)) continue;
                if (LayerEdgeDist(l, p) < rArea) return false;
            }
            // Footprint over the edge of the area under the center: the first other area within 5 up or down that
            // contains the center must allow the tower and hold the whole footprint (else keep looking)
            if (LayerEdgeDist(b, p) < rArea)
            {
                var held = false;
                foreach (var l in layers)
                {
                    if (l == b || Math.Abs(l.H - b.H) > 5 || !InLayer(l, p)) continue;
                    if (!Standable(l)) return false;
                    if (LayerEdgeDist(l, p) < rArea) continue;
                    held = true;
                    break;
                }
                if (!held) return false;
            }
            foreach (var (c, tr) in Towers)
                if ((p - c).Length < rTower + tr) return false;
            return true;
        }

        // Legal, and blocked within 0.01 in some direction (= as tight as it gets)
        public bool Tight(V p, double r)
        {
            if (!CanPlace(p, r)) return false;
            for (var k = 0; k < 64; k++)
            {
                var a = k * Math.PI * 2 / 64;
                if (!CanPlace(p + new V(Math.Cos(a), Math.Sin(a)) * 0.01, r)) return true;
            }
            return false;
        }

        (double rA, List<Feature> f, Terrain t)? cache;

        public (List<Feature> features, Terrain terrain) Build(double rArea)
        {
            if (cache.HasValue && cache.Value.rA == rArea) return (cache.Value.f, cache.Value.t);
            var zones = Zones.Select(z => new Zone(z.c, z.R)).ToList();
            var t = new Terrain { R = rArea };
            foreach (var l in Layers())
            {
                t.Layers.Add(new AreaLayer
                {
                    Region = Region.Create(l.Outer, l.Holes),
                    Height = l.H,
                    Placeable = l.Placeable,
                    Zones = l.Zoned && zones.Count > 0 ? zones : null
                });
            }
            var list = new List<Feature>();
            ObstacleBuilder.Build(t, list);
            foreach (var (c, tr) in Towers) list.Add(new Feature { K = Feature.Kind.Circle, C = c, Rad = tr });
            cache = (rArea, list, t);
            return (list, t);
        }

        public void Changed() => cache = null;

        // How far p is from touching each blocked poly / tower (min gap); 0 = touching
        public double MinGap(V p, double r)
        {
            var g = double.MaxValue;
            foreach (var poly in Polys)
                for (var i = 0; i < poly.Length; i++)
                    g = Math.Min(g, DistToSeg(p, poly[i], poly[(i + 1) % poly.Length]) - r * AreaFactor);
            foreach (var (c, tr) in Towers) g = Math.Min(g, (p - c).Length - r - tr);
            return g;
        }

        public int Touching(V p, double r, double tol = 0.002)
        {
            var n = 0;
            foreach (var poly in Polys)
            {
                var edges = 0;
                for (var i = 0; i < poly.Length; i++)
                    if (DistToSeg(p, poly[i], poly[(i + 1) % poly.Length]) - r * AreaFactor < tol) edges++;
                n += edges > 0 ? Math.Min(edges, 2) : 0;
            }
            foreach (var (c, tr) in Towers)
                if ((p - c).Length - r - tr < tol) n++;
            return n;
        }
    }

    static void Check(string name, bool cond, string detail)
    {
        Console.WriteLine($"  [{(cond ? "PASS" : "FAIL")}] {name}: {detail}");
        if (!cond) failures++;
    }

    static int lastCalls;
    static bool lastFallback;
    static int fallbacks;

    /// <summary>Same search chain as the mod: model, then without model, then wider.</summary>
    static List<Candidate> SolveLikeMod(World w, V q, double rGame, double rSolver, double range = 25, double bonus = 7.5, int want = 6)
    {
        var (features, terrain) = w.Build(rSolver * w.AreaFactor);
        Func<V, bool> ok = p => w.CanPlace(p, rGame, rGame * w.AreaFactor);
        var rA = rSolver * w.AreaFactor;
        lastCalls = 0;
        lastFallback = false;

        var res = SnapSolver.Solve(q, rSolver, rA, features, terrain, ok, range, bonus, want, 40, true);
        lastCalls += SnapSolver.OracleCalls;
        if (res.Count == 0)
        {
            res = SnapSolver.Solve(q, rSolver, rA, features, terrain, ok, range, bonus, want, 20, false);
            lastCalls += SnapSolver.OracleCalls;
            if (res.Count > 0)
            {
                lastFallback = true;
                fallbacks++;
            }
        }
        if (res.Count == 0 && !ok(q))
        {
            res = SnapSolver.Solve(q, rSolver, rA, features, terrain, ok, range * 2.5, bonus, want, 40, true);
            lastCalls += SnapSolver.OracleCalls;
            if (res.Count == 0)
            {
                res = SnapSolver.Solve(q, rSolver, rA, features, terrain, ok, range * 2.5, bonus, want, 20, false);
                lastCalls += SnapSolver.OracleCalls;
                if (res.Count > 0)
                {
                    lastFallback = true;
                    fallbacks++;
                }
            }
        }
        return res;
    }

    static List<Candidate> Run(World w, V q, double r, double solverR, string label, double range = 25, double bonus = 7.5)
    {
        var sw = Stopwatch.StartNew();
        var res = SolveLikeMod(w, q, r, solverR, range, bonus);
        sw.Stop();
        Console.WriteLine($"{label}: cursor {q}, {res.Count} candidates, {lastCalls} oracle calls, {sw.Elapsed.TotalMilliseconds:0.00} ms{(lastFallback ? " (MODEL FALLBACK)" : "")}");
        foreach (var c in res.Take(4))
            Console.WriteLine($"    {c}  legal={w.CanPlace(c.P, r)} tight={w.Tight(c.P, r)} touching={w.Touching(c.P, r)}");
        return res;
    }

    static string Best(List<Candidate> res) => res.Count > 0 ? res[0].ToString() : "none";

    static void Main()
    {
        const double r = 6;

        // Straight horizontal track band y in [-10, 10]
        var straight = new World();
        straight.Polys.Add(Box(-200, -10, 200, 10));

        var res = Run(straight, new V(0, 25), r, r, "1. above track, legal cursor");
        Check("snaps flush to track", res.Count > 0 && Math.Abs(res[0].P.Y - 16) < 0.002 && Math.Abs(res[0].P.X) < 0.01, Best(res));

        res = Run(straight, new V(3, 12), r, r, "2. overlapping track, illegal cursor");
        Check("pushed out flush", res.Count > 0 && Math.Abs(res[0].P.Y - 16) < 0.002 && straight.CanPlace(res[0].P, r), Best(res));

        res = Run(straight, new V(0, -2), r, r, "3. cursor in the middle of the track");
        Check("snaps to nearest side", res.Count > 0 && Math.Abs(Math.Abs(res[0].P.Y) - 16) < 0.002, Best(res));

        // Track + a tower next to it: pocket between them
        var pocket = new World();
        pocket.Polys.Add(straight.Polys[0]);
        pocket.Towers.Add((new V(20, 16), 6));
        res = Run(pocket, new V(10, 22), r, r, "4. pocket between track and tower");
        Check("picks the corner", res.Count > 0 && res[0].Corner && pocket.Touching(res[0].P, r) >= 2 && pocket.CanPlace(res[0].P, r), Best(res));
        if (res.Count > 0)
            Check("pocket position exact", Math.Abs(res[0].P.Y - 16) < 0.002 && Math.Abs(res[0].P.X - 8) < 0.002, res[0].P.ToString());

        // Two towers: densest packing spot for a third
        var pack = new World();
        pack.Towers.Add((new V(0, 0), 6));
        pack.Towers.Add((new V(12, 0), 6));
        res = Run(pack, new V(6, 14), r, r, "5. third tower packed against two towers");
        var expectY = Math.Sqrt(12 * 12 - 6 * 6);
        Check("hex packing spot", res.Count > 0 && res[0].Corner && Math.Abs(res[0].P.X - 6) < 0.002 && Math.Abs(res[0].P.Y - expectY) < 0.002,
            Best(res) + $" expected (6, {expectY:0.####})");

        // L-shaped track: inside corner
        var L = new World();
        L.Polys.Add(new[] { new V(-100, -10), new V(10, -10), new V(10, 100), new V(-10, 100), new V(-10, 10), new V(-100, 10) });
        res = Run(L, new V(-22, 22), r, r, "6. inside corner of an L-shaped track");
        Check("tucked into the corner", res.Count > 0 && res[0].Corner && Math.Abs(res[0].P.X + 16) < 0.002 && Math.Abs(res[0].P.Y - 16) < 0.002, Best(res));

        // Outside corner (convex): should hug around the corner, single contact
        res = Run(L, new V(25, -25), r, r, "7. outside corner of the L");
        Check("legal and touching", res.Count > 0 && L.CanPlace(res[0].P, r) && Math.Abs(L.MinGap(res[0].P, r)) < 0.002, Best(res));

        // Game uses a slightly bigger radius than the solver thinks: oracle refinement must still make it tight
        res = Run(pocket, new V(10, 22), r + 0.4, r, "8. pocket, game radius 0.4 larger than assumed");
        Check("still legal and tight", res.Count > 0 && pocket.CanPlace(res[0].P, r + 0.4) && Math.Abs(pocket.MinGap(res[0].P, r + 0.4)) < 0.003,
            res.Count > 0 ? res[0] + $" gap {pocket.MinGap(res[0].P, r + 0.4):0.#####}" : "none");

        res = Run(pocket, new V(10, 22), r - 0.4, r, "9. pocket, game radius 0.4 smaller than assumed");
        Check("still legal and tight", res.Count > 0 && pocket.CanPlace(res[0].P, r - 0.4) && Math.Abs(pocket.MinGap(res[0].P, r - 0.4)) < 0.003,
            res.Count > 0 ? res[0] + $" gap {pocket.MinGap(res[0].P, r - 0.4):0.#####}" : "none");

        foreach (var delta in new[] { 0.4, -0.4, 1.0 })
        {
            res = Run(pocket, new V(10, 22), r + delta, r, $"8b. pocket corner with game radius off by {delta}");
            var corner = res.FirstOrDefault(c => c.Corner);
            Check("corner touches both", corner != null && pocket.CanPlace(corner.P, r + delta) && pocket.Touching(corner.P, r + delta, 0.003) >= 2,
                corner != null ? corner + $" touching={pocket.Touching(corner.P, r + delta, 0.003)}" : "none");
        }

        // Cursor right next to the track, a pocket 12 units away: the plain edge spot should win
        res = Run(pocket, new V(-6, 17), r, r, "11. along the track, pocket further away");
        Check("edge spot wins", res.Count > 0 && !res[0].Corner && Math.Abs(res[0].P.Y - 16) < 0.002, Best(res));

        // Nothing nearby: no snap
        res = Run(straight, new V(0, 80), r, r, "10. far from everything");
        Check("no snap", res.Count == 0, $"{res.Count} candidates");

        // Busy scene: curvy track with many vertices + many towers, check speed
        var busy = new World();
        var pts = new List<V>();
        for (var i = 0; i <= 400; i++)
        {
            var x = -200 + i;
            pts.Add(new V(x, 30 * Math.Sin(x / 25.0) + 10));
        }
        for (var i = 400; i >= 0; i--)
        {
            var x = -200 + i;
            pts.Add(new V(x, 30 * Math.Sin(x / 25.0) - 10));
        }
        busy.Polys.Add(pts.ToArray());
        var rng = new Random(1);
        for (var i = 0; i < 80; i++)
        {
            var c = new V(rng.NextDouble() * 300 - 150, rng.NextDouble() * 200 - 100);
            if (busy.CanPlace(c, 6)) busy.Towers.Add((c, 6));
        }
        busy.Changed();
        Console.WriteLine($"busy scene: {busy.Towers.Count} towers, {pts.Count} track vertices");
        var worstMs = 0.0;
        var worstCalls = 0;
        var allLegal = true;
        var busyFallbacks = fallbacks;
        for (var k = 0; k < 200; k++)
        {
            var q = new V(rng.NextDouble() * 300 - 150, rng.NextDouble() * 200 - 100);
            var sw = Stopwatch.StartNew();
            var rr = SolveLikeMod(busy, q, r, r);
            sw.Stop();
            worstMs = Math.Max(worstMs, sw.Elapsed.TotalMilliseconds);
            worstCalls = Math.Max(worstCalls, lastCalls);
            foreach (var c in rr)
                if (!busy.CanPlace(c.P, r) || Math.Abs(busy.MinGap(c.P, r)) > 0.003) allLegal = false;
        }
        Check("busy scene: every candidate legal and touching", allLegal,
            $"worst {worstMs:0.00} ms, worst {worstCalls} oracle calls, {fallbacks - busyFallbacks} model fallbacks");

        // Cursor ON a curvy road (finely subdivided, like real maps): must still find a spot beside the road
        var curvy = new World();
        var cpts = new List<V>();
        for (var i = 0; i <= 800; i++)
        {
            var x = -200 + i * 0.5;
            cpts.Add(new V(x, 30 * Math.Sin(x / 25.0) + 11));
        }
        for (var i = 800; i >= 0; i--)
        {
            var x = -200 + i * 0.5;
            cpts.Add(new V(x, 30 * Math.Sin(x / 25.0) - 11));
        }
        curvy.Polys.Add(cpts.ToArray());
        var misses = 0;
        var roadTests = 0;
        var roadWorstCalls = 0;
        var roadWorstMs = 0.0;
        var roadFallbacks = fallbacks;
        for (var x = -150.0; x <= 150; x += 3.7)
        {
            foreach (var off in new[] { 0.0, 5.0, -5.0, 9.0 })
            {
                var q = new V(x, 30 * Math.Sin(x / 25.0) + off);
                roadTests++;
                var sw = Stopwatch.StartNew();
                var rr = SolveLikeMod(curvy, q, r, r);
                sw.Stop();
                roadWorstMs = Math.Max(roadWorstMs, sw.Elapsed.TotalMilliseconds);
                roadWorstCalls = Math.Max(roadWorstCalls, lastCalls);
                if (rr.Count == 0 || !curvy.CanPlace(rr[0].P, r) || Math.Abs(curvy.MinGap(rr[0].P, r)) > 0.003) misses++;
            }
        }
        Check("cursor on a curvy road always finds a spot", misses == 0,
            $"{misses} of {roadTests} cursor spots found nothing, worst {roadWorstCalls} oracle calls, {roadWorstMs:0.00} ms, {fallbacks - roadFallbacks} model fallbacks");

        // Crossroads: two overlapping roads, cursor in the middle of the crossing
        var cross = new World();
        cross.Polys.Add(Box(-100, -10, 100, 10));
        cross.Polys.Add(Box(-10, -100, 10, 100));
        res = Run(cross, new V(2, 3), r, r, "12. middle of a crossroads");
        Check("finds a corner of the crossing", res.Count > 0 && cross.CanPlace(res[0].P, r) && Math.Abs(Math.Abs(res[0].P.X) - 16) < 0.002 && Math.Abs(Math.Abs(res[0].P.Y) - 16) < 0.002, Best(res));

        // Alternatives should be distinct choices, not a cluster along one edge
        res = Run(curvy, new V(10, 30 * Math.Sin(10 / 25.0) + 20), r, r, "13. spacing of alternatives on a curvy road");
        var minGapBetween = 0.0;
        var first = true;
        for (var i = 0; i < res.Count; i++)
            for (var j = i + 1; j < res.Count; j++)
            {
                var dd = V.Dist(res[i].P, res[j].P);
                minGapBetween = first ? dd : Math.Min(minGapBetween, dd);
                first = false;
            }
        Check("alternatives at least 0.8 radius apart", res.Count > 0 && (res.Count == 1 || minGapBetween >= r * 0.8 - 1e-9), $"{res.Count} spots, closest pair {minGapBetween:0.##} apart");

        // ---- Placement zones (Silas / Arctic Wind): land towers may stand on water while their center is in the zone
        // Lake above y = 10, Silas (radius 7) at the origin with a 40 unit zone
        V Pt(double x, double y) => new V(x, y);
        World Lake()
        {
            var w = new World();
            w.Polys.Add(Box(-150, 10, 150, 150));
            w.WaterPolys.Add(0);
            w.Towers.Add((Pt(0, 0), 7));
            w.Zones.Add((Pt(0, 0), 40));
            return w;
        }

        var lake = Lake();
        res = Run(lake, Pt(0, 12), r, r, "14. on frozen water just past the shore");
        Check("shore ignored inside the zone, hugs Silas instead", res.Count > 0 && lake.Tight(res[0].P, r) && Math.Abs(V.Dist(res[0].P, Pt(0, 0)) - 13) < 0.003, Best(res));

        res = Run(lake, Pt(3, 31), r, r, "15. on frozen water near the zone's edge");
        Check("snaps to the edge of the ice", res.Count > 0 && lake.Tight(res[0].P, r) && Math.Abs(res[0].P.Length - 40) < 0.003, Best(res));

        res = Run(lake, Pt(5, 52), r, r, "16. open water just outside the zone");
        Check("pulled back onto the ice", res.Count > 0 && lake.Tight(res[0].P, r) && Math.Abs(res[0].P.Length - 40) < 0.003, Best(res));

        res = Run(lake, Pt(70, 7), r, r, "17. land far from the zone, next to the lake");
        Check("normal shore snap", res.Count > 0 && lake.Tight(res[0].P, r) && Math.Abs(res[0].P.Y - 4) < 0.003, Best(res));

        var lakeTower = Lake();
        lakeTower.Towers.Add((Pt(20, 30), 6));
        res = Run(lakeTower, Pt(30, 27), r, r, "18. pocket between a tower on the ice and the zone's edge");
        Check("corner touching both", res.Count > 0 && res[0].Corner && lakeTower.Tight(res[0].P, r) &&
                                       Math.Abs(res[0].P.Length - 40) < 0.003 && Math.Abs(V.Dist(res[0].P, Pt(20, 30)) - 12) < 0.003, Best(res));

        res = Run(lake, Pt(39, 12), r, r, "19. where the ice ends at the shore");
        Check("legal and tight", res.Count > 0 && lake.Tight(res[0].P, r), Best(res));

        var twoZones = Lake();
        twoZones.Towers.Add((Pt(60, 0), 7));
        twoZones.Zones.Add((Pt(60, 0), 40));
        res = Run(twoZones, Pt(30, 14), r, r, "20. where two zones overlap");
        Check("no fake wall where the zones overlap", res.Count == 0 || res.All(c => twoZones.Tight(c.P, r)),
            res.Count > 0 ? string.Join(" | ", res.Select(c => c.ToString())) : "none");

        // Silas zone in the game's real proportions: area radius 0.75x
        var lakeReal = Lake();
        lakeReal.AreaFactor = 0.75;
        res = Run(lakeReal, Pt(0, 12), r, r, "21. zone with the game's 0.75 area radius, on the ice");
        Check("hugs Silas", res.Count > 0 && lakeReal.Tight(res[0].P, r) && Math.Abs(V.Dist(res[0].P, Pt(0, 0)) - 13) < 0.003 && !lastFallback, Best(res));
        res = Run(lakeReal, Pt(70, 8), r, r, "22. game's 0.75 area radius, shore outside the zone");
        Check("shore snap at 0.75x radius", res.Count > 0 && lakeReal.Tight(res[0].P, r) && Math.Abs(res[0].P.Y - 5.5) < 0.003 && !lastFallback, Best(res));

        // ---- Layered areas: the area under the center decides; lower areas don't count
        const double boatR = 8;
        World Harbor(bool landHasHole, double waterHeight, bool waterTower)
        {
            var w = new World { Ground = false, AreaFactor = 0.75 };
            var lakePoly = Box(-60, -40, 60, 40);
            w.Extra.Add(new Layer { Outer = lakePoly, H = waterHeight, Placeable = waterTower });
            w.Extra.Add(new Layer
            {
                Outer = Box(-1000, -1000, 1000, 1000), Holes = landHasHole ? new[] { lakePoly } : Array.Empty<V[]>(),
                H = 0, Placeable = !waterTower
            });
            return w;
        }

        var harborA = Harbor(false, 0, true);
        res = Run(harborA, Pt(50, 0), boatR, boatR, "23. Buccaneer on a lake drawn over solid land");
        Check("footprint stays on the water", res.Count > 0 && harborA.Tight(res[0].P, boatR) && Math.Abs(res[0].P.X - (60 - 0.75 * boatR)) < 0.003 && !lastFallback, Best(res));

        var harborB = Harbor(true, 0, true);
        res = Run(harborB, Pt(50, 0), boatR, boatR, "24. Buccaneer on a lake cut out of the land");
        Check("snaps flush to the shore", res.Count > 0 && harborB.Tight(res[0].P, boatR) && Math.Abs(res[0].P.X - (60 - 0.75 * boatR)) < 0.003 && !lastFallback, Best(res));

        res = Run(harborB, Pt(0, 0), boatR, boatR, "25. Buccaneer in the middle of the lake");
        Check("nothing to snap to, no crash", res.Count == 0 || res.All(c => harborB.Tight(c.P, boatR)), $"{res.Count} spots");

        var harborBTower = Harbor(true, 0, true);
        harborBTower.Towers.Add((Pt(40, 20), 8));
        res = Run(harborBTower, Pt(52, 8), boatR, boatR, "26. Buccaneer between a boat and the shore");
        Check("pocket between boat and shore", res.Count > 0 && res[0].Corner && harborBTower.Tight(res[0].P, boatR) && !lastFallback, Best(res));

        var harborC = Harbor(false, -1, false);
        res = Run(harborC, Pt(70, 0), r, r, "27. land tower, water drawn lower than land");
        Check("center may reach the shoreline", res.Count > 0 && harborC.Tight(res[0].P, r) && Math.Abs(res[0].P.X - 60) < 0.003 && !lastFallback, Best(res));

        var harborD = Harbor(false, 0, false);
        res = Run(harborD, Pt(70, 0), r, r, "28. land tower, water at land height");
        Check("footprint stays off the water", res.Count > 0 && harborD.Tight(res[0].P, r) && Math.Abs(res[0].P.X - (60 + 0.75 * r)) < 0.003 && !lastFallback, Best(res));

        // ---- Water towers with the cursor on land: snap into the water
        var flush = 60 - 0.75 * boatR;
        foreach (var (w, name) in new[] { (harborA, "lake over land"), (harborB, "lake cut out of land") })
        {
            res = Run(w, Pt(70, 3), boatR, boatR, $"29. Buccaneer, cursor on land beside a {name}");
            Check("snaps into the water", res.Count > 0 && w.Tight(res[0].P, boatR) && Math.Abs(res[0].P.X - flush) < 0.003 && Math.Abs(res[0].P.Y - 3) < 0.01 && !lastFallback, Best(res));
            res = Run(w, Pt(68, 47), boatR, boatR, $"30. Buccaneer, cursor on land off a corner of a {name}");
            Check("tucked into the lake's corner", res.Count > 0 && res[0].Corner && w.Tight(res[0].P, boatR) &&
                                                   Math.Abs(res[0].P.X - flush) < 0.003 && Math.Abs(res[0].P.Y - (40 - 0.75 * boatR)) < 0.003 && !lastFallback, Best(res));
        }

        // ---- Layering like a real map: a lake (height 1) inside an island nobody may build on
        // (height 0.1), a track ring around it (0), a second lake (0.5), and land (0) last
        World Ring(bool landTower, bool waterTower)
        {
            var w = new World { Ground = false, AreaFactor = 0.75 };
            w.Extra.Add(new Layer { Outer = Box(-30, -30, 30, 30), H = 1, Placeable = waterTower });
            w.Extra.Add(new Layer { Outer = Box(80, -30, 140, 30), H = 0.5, Placeable = waterTower });
            w.Extra.Add(new Layer { Outer = Box(-45, -45, 45, 45), H = 0.1, Placeable = false });
            w.Extra.Add(new Layer { Outer = Box(-60, -60, 60, 60), Holes = new[] { Box(-50, -50, 50, 50) }, H = 0, Placeable = false });
            w.Extra.Add(new Layer { Outer = Box(-200, -200, 200, 200), H = 0, Placeable = landTower });
            return w;
        }

        var ringBoat = Ring(false, true);
        var inner = 30 - 0.75 * boatR;
        res = Run(ringBoat, Pt(26, 5), boatR, boatR, "31. Buccaneer near the edge of a raised lake");
        Check("flush inside the lake", res.Count > 0 && ringBoat.Tight(res[0].P, boatR) && Math.Abs(res[0].P.X - inner) < 0.003 && !lastFallback, Best(res));
        res = Run(ringBoat, Pt(38, 2), boatR, boatR, "32. Buccaneer, cursor on the island beside the lake");
        Check("snaps into the lake", res.Count > 0 && ringBoat.Tight(res[0].P, boatR) && Math.Abs(res[0].P.X - inner) < 0.003 && !lastFallback, Best(res));
        res = Run(ringBoat, Pt(75, 0), boatR, boatR, "33. Buccaneer, cursor on land between the track and a lake");
        Check("snaps into the nearer lake", res.Count > 0 && ringBoat.Tight(res[0].P, boatR) && Math.Abs(res[0].P.X - (80 + 0.75 * boatR)) < 0.003 && !lastFallback, Best(res));

        var ringBoth = Ring(true, true);
        res = Run(ringBoth, Pt(26, 5), r, r, "34. land-and-water tower near the edge of the raised lake");
        Check("can't hang over the island", res.Count > 0 && ringBoth.Tight(res[0].P, r) && Math.Abs(res[0].P.X - (30 - 0.75 * r)) < 0.003 && !lastFallback, Best(res));
        res = Run(ringBoth, Pt(84, 0), r, r, "35. land-and-water tower at the edge of the low lake");
        Check("no wall at the shore (land holds it)", res.All(c => ringBoth.Tight(c.P, r)) && res.All(c => Math.Abs(c.P.X - 80) > 1 && Math.Abs(c.P.X - (80 + 0.75 * r)) > 0.01) && !lastFallback,
            string.Join(" | ", res.Select(c => c.ToString())));

        // L-shaped lake: the corner of land poking into it
        var lLake = new[] { Pt(-60, -40), Pt(60, -40), Pt(60, 0), Pt(0, 0), Pt(0, 40), Pt(-60, 40) };
        var lHarbor = new World { Ground = false, AreaFactor = 0.75 };
        lHarbor.Extra.Add(new Layer { Outer = lLake, H = 0, Placeable = true });
        lHarbor.Extra.Add(new Layer { Outer = Box(-1000, -1000, 1000, 1000), H = 0, Placeable = false });
        res = Run(lHarbor, Pt(6, 6), boatR, boatR, "36. Buccaneer, cursor on the land corner poking into an L-shaped lake");
        Check("legal and tight", res.Count > 0 && lHarbor.Tight(res[0].P, boatR) && !lastFallback, Best(res));

        // Sweeps: every spot found must be legal and tight; count how often the model had to be bypassed
        void Sweep(string name, World w, double rad, double x0, double x1, double y0, double y1)
        {
            var bad = 0;
            var spots = 0;
            var worst = 0;
            var fb = fallbacks;
            for (var x = x0; x <= x1; x += 3.7)
            {
                for (var y = y0; y <= y1; y += 3.3)
                {
                    var found = SolveLikeMod(w, Pt(x, y), rad, rad);
                    worst = Math.Max(worst, lastCalls);
                    if (lastFallback) Console.WriteLine($"    fallback at {Pt(x, y)} legal={w.CanPlace(Pt(x, y), rad)}: {string.Join(" | ", found)}");
                    foreach (var c in found)
                    {
                        spots++;
                        if (!w.Tight(c.P, rad)) bad++;
                    }
                }
            }
            Check(name, bad == 0, $"{spots} spots, {bad} loose/illegal, worst {worst} oracle calls, {fallbacks - fb} model fallbacks");
        }

        Sweep("lake sweep: every spot legal and tight", lakeTower, r, -60, 60, -10, 70);
        var harborSweep = Harbor(true, 0, true);
        harborSweep.Towers.Add((Pt(40, 20), 8));
        harborSweep.Towers.Add((Pt(-30, -10), 8));
        Sweep("harbor sweep (Buccaneer)", harborSweep, boatR, -80, 80, -55, 55);
        var overSweep = Harbor(false, 0, true);
        overSweep.Towers.Add((Pt(40, 20), 8));
        Sweep("lake-over-land sweep (Buccaneer)", overSweep, boatR, -80, 80, -55, 55);
        ringBoat.Towers.Add((Pt(10, 10), 8));
        ringBoat.Changed();
        Sweep("ring map sweep (Buccaneer)", ringBoat, boatR, -70, 150, -45, 45);
        ringBoth.Towers.Add((Pt(10, 10), 6));
        ringBoth.Changed();
        Sweep("ring map sweep (land-and-water tower)", ringBoth, r, -70, 150, -45, 45);
        var ringLand = Ring(true, false);
        Sweep("ring map sweep (land tower)", ringLand, r, -70, 150, -45, 45);
        Sweep("L-shaped lake sweep (Buccaneer)", lHarbor, boatR, -70, 70, -50, 50);

        Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
    }
}
