using System;
using System.Collections.Generic;

namespace PixelPerfectPlacement;

/// <summary>Plain double-precision 2D vector in simulation (map) coordinates.</summary>
public readonly struct V
{
    public readonly double X, Y;

    public V(double x, double y)
    {
        X = x;
        Y = y;
    }

    public static V operator +(V a, V b) => new(a.X + b.X, a.Y + b.Y);
    public static V operator -(V a, V b) => new(a.X - b.X, a.Y - b.Y);
    public static V operator *(V a, double s) => new(a.X * s, a.Y * s);
    public static V operator *(double s, V a) => new(a.X * s, a.Y * s);
    public static V operator -(V a) => new(-a.X, -a.Y);

    public double Dot(V o) => X * o.X + Y * o.Y;
    public double Cross(V o) => X * o.Y - Y * o.X;
    public double LengthSq => X * X + Y * Y;
    public double Length => Math.Sqrt(LengthSq);
    public V Perp => new(-Y, X);

    public V Normalized()
    {
        var l = Length;
        return l < 1e-12 ? new V(1, 0) : new V(X / l, Y / l);
    }

    public static double Dist(V a, V b) => (a - b).Length;

    public static double SegmentDistSq(V p, V a, V b)
    {
        var ab = b - a;
        var len = ab.LengthSq;
        var t = len < 1e-12 ? 0 : Math.Clamp((p - a).Dot(ab) / len, 0, 1);
        return (p - (a + ab * t)).LengthSq;
    }

    /// <summary>
    /// Does segment p0-p1 cross segment a-b? Endpoints exactly on the line count on one side only, so crossings
    /// of a closed loop always come out with the right parity.
    /// </summary>
    public static bool Crosses(V p0, V p1, V a, V b)
    {
        var d = p1 - p0;
        var sa = d.Cross(a - p0) > 0;
        var sb = d.Cross(b - p0) > 0;
        if (sa == sb) return false;
        var e = b - a;
        var s0 = e.Cross(p0 - a) > 0;
        var s1 = e.Cross(p1 - a) > 0;
        return s0 != s1;
    }

    public override string ToString() => $"({X:0.####}, {Y:0.####})";
}

/// <summary>
/// A circle around a tower (Silas, Arctic Wind Ice Monkey, ...) inside which an area type stops being forbidden,
/// e.g. land towers may stand on frozen water. Like the game, only the placed tower's center has to be inside.
/// </summary>
public sealed class Zone
{
    public readonly V C;
    public readonly double R;

    public Zone(V c, double r)
    {
        C = c;
        R = r;
    }

    public bool Covers(V p, double margin) => R + margin > 0 && (p - C).LengthSq <= (R + margin) * (R + margin);

    public override string ToString() => $"zone {C} r={R:0.##}";
}

/// <summary>
/// Something that limits where the tower can go: another tower (circle), an area edge, an area corner (point),
/// or the rim of a placement zone.
/// </summary>
public sealed class Feature
{
    public enum Kind
    {
        Circle,  // another tower: center C, radius Rad (contact distance = tower footprint radius + Rad)
        Edge,    // area edge A-B (contact distance = area radius, or 0 for Center edges)
        Point,   // corner of an area at C (contact distance = area radius)
        ZoneRim  // edge of a placement zone (center C, radius Rad): the tower's center must stay inside
    }

    public Kind K;
    public V A, B, C;
    public double Rad;

    /// <summary>Edge: unit normal pointing to the side the tower may be on.</summary>
    public V Out;

    /// <summary>Edge: only the tower's center may not cross it (its footprint may hang over).</summary>
    public bool Center;

    /// <summary>For a rim: the zone it belongs to.</summary>
    public Zone Zone;

    public bool IsRim => K == Kind.ZoneRim;

    /// <summary>How far the tower at p is from touching this (negative = overlapping / outside the zone).</summary>
    public double Gap(V p, double rTower, double rArea)
    {
        switch (K)
        {
            case Kind.Circle:
                return (p - C).Length - Rad - rTower;
            case Kind.ZoneRim:
                return Rad - (p - C).Length;
            case Kind.Point:
                return (p - C).Length - rArea;
            default:
                return Math.Sqrt(V.SegmentDistSq(p, A, B)) - (Center ? 0 : rArea);
        }
    }
}

/// <summary>An area outline with optional holes (same inside rule as the game: inside the outline, not in a hole).</summary>
public sealed class Region
{
    public V[] Outer;
    public readonly List<V[]> Holes = new();
    public double MinX, MinY, MaxX, MaxY;

    public static Region Create(V[] outer, IEnumerable<V[]> holes)
    {
        outer = Clean(outer);
        if (outer == null) return null;

        var region = new Region
        {
            Outer = outer,
            MinX = double.MaxValue, MinY = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue
        };
        foreach (var p in outer)
        {
            region.MinX = Math.Min(region.MinX, p.X);
            region.MinY = Math.Min(region.MinY, p.Y);
            region.MaxX = Math.Max(region.MaxX, p.X);
            region.MaxY = Math.Max(region.MaxY, p.Y);
        }
        if (holes != null)
        {
            foreach (var h in holes)
            {
                var hole = Clean(h);
                if (hole != null) region.Holes.Add(hole);
            }
        }
        return region;
    }

    public IEnumerable<V[]> Loops()
    {
        yield return Outer;
        foreach (var h in Holes) yield return h;
    }

    public bool NearBox(V p, double margin) =>
        p.X >= MinX - margin && p.X <= MaxX + margin && p.Y >= MinY - margin && p.Y <= MaxY + margin;

    public bool Contains(V p)
    {
        if (!NearBox(p, 0)) return false;
        if (!InLoop(p, Outer)) return false;
        foreach (var hole in Holes)
        {
            if (InLoop(p, hole)) return false;
        }
        return true;
    }

    public double EdgeDistSq(V p)
    {
        var best = double.MaxValue;
        foreach (var loop in Loops())
        {
            for (int i = 0, j = loop.Length - 1; i < loop.Length; j = i++)
            {
                best = Math.Min(best, V.SegmentDistSq(p, loop[j], loop[i]));
            }
        }
        return best;
    }

    public static bool InLoop(V p, V[] poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
        {
            if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y) &&
                p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X)
            {
                inside = !inside;
            }
        }
        return inside;
    }

    private static V[] Clean(V[] pts)
    {
        if (pts == null) return null;
        var list = new List<V>(pts.Length);
        foreach (var p in pts)
        {
            if (list.Count == 0 || V.Dist(list[^1], p) > 1e-4) list.Add(p);
        }
        while (list.Count > 1 && V.Dist(list[0], list[^1]) <= 1e-4) list.RemoveAt(list.Count - 1);
        return list.Count >= 3 ? list.ToArray() : null;
    }
}

/// <summary>One of the map's areas, as the placement rule sees it for the tower being placed.</summary>
public sealed class AreaLayer
{
    public Region Region;
    public double Height;
    public int Type;
    public bool IsTrack;

    /// <summary>The tower may stand on this area type.</summary>
    public bool Placeable;

    /// <summary>Zones inside which the tower may stand on it anyway (only the tower's center counts).</summary>
    public List<Zone> Zones;

    /// <summary>When this is the area under the tower, track blocks no matter its height.</summary>
    public bool ProhibitTrack;

    public bool PlaceableAt(V p)
    {
        if (Placeable) return true;
        if (Zones == null) return false;
        foreach (var z in Zones)
        {
            if (z.Covers(p, 0)) return true;
        }
        return false;
    }

    public override string ToString() =>
        $"type {Type} height {Height:0.##} {(Placeable ? "placeable" : Zones != null ? $"blocked except {Zones.Count} zone(s)" : "blocked")}" +
        $" box ({Region.MinX:0.#},{Region.MinY:0.#})-({Region.MaxX:0.#},{Region.MaxY:0.#}) {Region.Outer.Length} pts" +
        (Region.Holes.Count > 0 ? $" {Region.Holes.Count} holes" : "") + (ProhibitTrack ? " no-track" : "");
}

/// <summary>
/// The map's areas in the game's order plus the game's placement rule for areas (Map.CanPlace):
/// 1. The area under the tower's center is the first area in the list containing it; the tower must be allowed on
///    it (directly or through a zone). No area under the center = not placeable.
/// 2. Every other area at the same height or up to 5 higher that the tower isn't allowed on must not touch the
///    tower's area footprint, a circle of 0.75x the tower's radius. Lower or much higher areas are ignored.
/// 3. If the area under the center prohibits track placement, track blocks regardless of height.
/// 4. If the footprint hangs over the edge of the area under the center, another area within 5 up or down must hold
///    it: the first such area (in list order) that contains the center decides. Not allowed on it = not placeable;
///    allowed and the footprint fits inside it = fine; allowed but the footprint crosses its edge too = keep looking.
///    Nothing found = not placeable. This is what keeps a Buccaneer's footprint fully on the water.
/// </summary>
public sealed class Terrain
{
    public const double HeightWindow = 5;

    /// <summary>Areas within this height (up or down) of the area under the tower may hold an overhanging footprint.</summary>
    public const double HoldWindow = 5;

    public static bool CanHold(AreaLayer other, AreaLayer baseLayer)
    {
        if (other == baseLayer) return false;
        var dh = other.Height - baseLayer.Height;
        return dh >= -HoldWindow - 1e-4 && dh <= HoldWindow + 1e-4;
    }

    public readonly List<AreaLayer> Layers = new();

    /// <summary>Radius of the tower's footprint as checked against areas.</summary>
    public double R;

    public AreaLayer BaseAt(V p)
    {
        foreach (var l in Layers)
        {
            if (l.Region.Contains(p)) return l;
        }
        return null;
    }

    /// <summary>Does area <paramref name="other"/> count for a tower whose center is on <paramref name="baseLayer"/>?</summary>
    public static bool Counts(AreaLayer other, AreaLayer baseLayer)
    {
        if (other == baseLayer) return false;
        if (other.IsTrack && baseLayer.ProhibitTrack) return true;
        var dh = other.Height - baseLayer.Height;
        return dh >= -1e-4 && dh <= HeightWindow + 1e-4;
    }

    /// <summary>Full (slow) check of the area rule at p.</summary>
    public bool Legal(V p) => Around(p, R + 1).Legal(p);

    /// <summary>Fast view for checks near q (within <paramref name="radius"/>).</summary>
    public LocalTerrain Around(V q, double radius) => new(this, q, radius);
}

/// <summary>
/// The terrain cut down to a disc around the cursor. Inside/outside is tracked by counting edge crossings along the
/// line from the cursor, so each check only looks at nearby edges.
/// </summary>
public sealed class LocalTerrain
{
    private readonly Terrain terrain;
    private readonly V q;
    private readonly bool[] inQ;
    private readonly List<V>[] edges; // pairs a0, b0, a1, b1, ...

    public LocalTerrain(Terrain terrain, V q, double radius)
    {
        this.terrain = terrain;
        var n = terrain.Layers.Count;
        inQ = new bool[n];
        edges = new List<V>[n];
        var near = new bool[n];
        var r2 = radius * radius;
        var closest = double.MaxValue;
        for (var i = 0; i < n; i++)
        {
            var region = terrain.Layers[i].Region;
            var list = new List<V>();
            edges[i] = list;
            if (!region.NearBox(q, radius)) continue;
            near[i] = true;
            foreach (var loop in region.Loops())
            {
                for (int a = loop.Length - 1, b = 0; b < loop.Length; a = b++)
                {
                    var d2 = V.SegmentDistSq(q, loop[a], loop[b]);
                    if (d2 <= r2)
                    {
                        list.Add(loop[a]);
                        list.Add(loop[b]);
                        closest = Math.Min(closest, d2);
                    }
                }
            }
        }

        // Counting crossings needs a starting point that isn't right on an edge
        for (var k = 1; k <= 4 && closest < 1e-10; k++)
        {
            var shifted = q + new V(1.3e-4 * k, 0.7e-4 * k);
            closest = double.MaxValue;
            for (var i = 0; i < n; i++)
            {
                var e = edges[i];
                for (var j = 0; j < e.Count; j += 2) closest = Math.Min(closest, V.SegmentDistSq(shifted, e[j], e[j + 1]));
            }
            q = shifted;
        }
        this.q = q;
        for (var i = 0; i < n; i++)
        {
            if (near[i]) inQ[i] = terrain.Layers[i].Region.Contains(q);
        }
    }

    private bool Inside(int i, V p)
    {
        var inside = inQ[i];
        var e = edges[i];
        for (var k = 0; k < e.Count; k += 2)
        {
            if (V.Crosses(q, p, e[k], e[k + 1])) inside = !inside;
        }
        return inside;
    }

    private bool Touches(int i, V p, double r)
    {
        var e = edges[i];
        var r2 = r * r;
        for (var k = 0; k < e.Count; k += 2)
        {
            if (V.SegmentDistSq(p, e[k], e[k + 1]) < r2) return true;
        }
        return false;
    }

    public AreaLayer BaseAt(V p)
    {
        for (var i = 0; i < terrain.Layers.Count; i++)
        {
            if (Inside(i, p)) return terrain.Layers[i];
        }
        return null;
    }

    public bool Legal(V p)
    {
        var layers = terrain.Layers;
        var baseIndex = -1;
        for (var i = 0; i < layers.Count; i++)
        {
            if (Inside(i, p))
            {
                baseIndex = i;
                break;
            }
        }
        if (baseIndex < 0) return false;

        var baseLayer = layers[baseIndex];
        if (!baseLayer.PlaceableAt(p)) return false;

        for (var i = 0; i < layers.Count; i++)
        {
            if (i == baseIndex) continue;
            var l = layers[i];
            if (!Terrain.Counts(l, baseLayer)) continue;
            if (l.IsTrack && baseLayer.ProhibitTrack)
            {
                if (Inside(i, p) || Touches(i, p, terrain.R)) return false;
                continue;
            }
            if (l.PlaceableAt(p)) continue;
            if (Touches(i, p, terrain.R)) return false;
        }

        // Footprint over the edge of the area under the center: another area has to hold it
        if (Touches(baseIndex, p, terrain.R))
        {
            for (var i = 0; i < layers.Count; i++)
            {
                if (i == baseIndex) continue;
                var l = layers[i];
                if (!Terrain.CanHold(l, baseLayer) || !Inside(i, p)) continue;
                if (!l.PlaceableAt(p)) return false;
                if (Touches(i, p, terrain.R)) continue;
                return true;
            }
            return false;
        }
        return true;
    }
}

/// <summary>Turns the terrain into touchable features.</summary>
public static class ObstacleBuilder
{
    /// <summary>
    /// For every area edge: a footprint wall on the outside of areas the tower can't stand on, one on the inside of
    /// areas it can stand on (the footprint may not hang over unless another area holds it), and a center wall
    /// wherever crossing the edge with the tower's center switches between allowed and not allowed ground (and no
    /// footprint wall already keeps the tower further away). Plus round corners and placement zone rims.
    /// </summary>
    public static void Build(Terrain terrain, List<Feature> features)
    {
        var zones = new List<Zone>();
        foreach (var layer in terrain.Layers)
        {
            AddLoop(terrain, layer, layer.Region.Outer, false, features);
            foreach (var hole in layer.Region.Holes) AddLoop(terrain, layer, hole, true, features);

            if (layer.Zones == null) continue;
            foreach (var z in layer.Zones)
            {
                if (!zones.Contains(z)) zones.Add(z);
            }
        }

        foreach (var z in zones)
        {
            features.Add(new Feature { K = Feature.Kind.ZoneRim, C = z.C, Rad = z.R, Zone = z });
        }
    }

    private static bool StandableAt(Terrain terrain, V p)
    {
        var b = terrain.BaseAt(p);
        return b != null && b.Placeable;
    }

    private static void AddLoop(Terrain terrain, AreaLayer layer, V[] pts, bool isHole, List<Feature> features)
    {
        var n = pts.Length;
        double area2 = 0;
        for (var i = 0; i < n; i++) area2 += pts[i].Cross(pts[(i + 1) % n]);
        var ccw = area2 > 0;

        // Interior of a CCW loop is to the left (Perp). "Out" = away from the area:
        // away from the interior for an outline, into the hole for a hole.
        var sign = (ccw ? -1.0 : 1.0) * (isHole ? -1.0 : 1.0);

        var outs = new V[n];
        for (var i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            var o = (b - a).Perp.Normalized() * sign;
            outs[i] = o;

            if (!layer.Placeable)
            {
                features.Add(new Feature { K = Feature.Kind.Edge, A = a, B = b, Out = o });
            }
            if (layer.Placeable || layer.Zones != null)
            {
                // The footprint may only hang over this edge if another area holds it (rule 4); the model drops
                // this wall wherever one does.
                features.Add(new Feature { K = Feature.Kind.Edge, A = a, B = b, Out = -o });
            }

            // Center wall: does standing just inside vs just outside this edge differ?
            var m = (a + b) * 0.5;
            var legalIn = StandableAt(terrain, m - o * 0.05);
            var legalOut = StandableAt(terrain, m + o * 0.05);
            if (legalIn == legalOut) continue;

            if (!layer.Placeable && legalOut)
            {
                // The footprint wall already keeps the tower off this edge if the area counts from outside
                var outsideBase = terrain.BaseAt(m + o * (terrain.R + 0.05));
                if (outsideBase != null && Terrain.Counts(layer, outsideBase)) continue;
            }

            features.Add(new Feature { K = Feature.Kind.Edge, A = a, B = b, Out = legalOut ? o : -o, Center = true });
        }

        // Corners poking out of a blocked area need a round contact; inward corners are covered by edge crossings.
        // Same for the inside walls of areas the tower stands on: the corners poking into them.
        var standOn = layer.Placeable || layer.Zones != null;
        for (var i = 0; i < n; i++)
        {
            var b = pts[i];
            var c = pts[(i + 1) % n];
            var outPrev = outs[(i - 1 + n) % n];
            var turn = outPrev.Dot((c - b).Normalized());
            if ((!layer.Placeable && turn < -1e-6) || (standOn && turn > 1e-6))
            {
                features.Add(new Feature { K = Feature.Kind.Point, C = b });
            }
        }
    }
}

/// <summary>
/// A curve of positions where the placing tower touches one feature: a circle (around towers / corners / zone rims)
/// or a straight segment (parallel to an edge, on one side of it).
/// </summary>
public readonly struct Contact
{
    public readonly bool IsCircle;
    public readonly V C;      // circle center
    public readonly double R; // circle radius
    public readonly V A, B;   // segment
    public readonly V N;      // segment side normal (points to the allowed side)
    public readonly bool Inner; // circle whose allowed side is the inside (zone rim)
    public readonly Feature F;

    private Contact(bool isCircle, V c, double r, V a, V b, V n, Feature f, bool inner = false)
    {
        IsCircle = isCircle;
        C = c;
        R = r;
        A = a;
        B = b;
        N = n;
        F = f;
        Inner = inner;
    }

    public static Contact Circle(V c, double r, Feature f) => new(true, c, r, default, default, default, f);
    public static Contact InnerCircle(V c, double r, Feature f) => new(true, c, r, default, default, default, f, true);
    public static Contact Segment(V a, V b, V n, Feature f) => new(false, default, 0, a, b, n, f);

    public V Project(V q)
    {
        if (IsCircle) return C + (q - C).Normalized() * R;
        var ab = B - A;
        var t = ab.LengthSq < 1e-12 ? 0 : Math.Clamp((q - A).Dot(ab) / ab.LengthSq, 0, 1);
        return A + ab * t;
    }

    public double DistanceTo(V q) => (Project(q) - q).Length;

    /// <summary>Direction away from the touched obstacle (toward the allowed side) at contact point p.</summary>
    public V Normal(V p) => IsCircle ? (Inner ? (C - p) : (p - C)).Normalized() : N;

    /// <summary>All intersection points of two contact curves.</summary>
    public static void Intersect(in Contact a, in Contact b, List<V> output)
    {
        if (a.IsCircle && b.IsCircle) CircleCircle(a.C, a.R, b.C, b.R, output);
        else if (a.IsCircle) SegmentCircle(b.A, b.B, a.C, a.R, output);
        else if (b.IsCircle) SegmentCircle(a.A, a.B, b.C, b.R, output);
        else SegmentSegment(a.A, a.B, b.A, b.B, output);
    }

    private static void CircleCircle(V c0, double r0, V c1, double r1, List<V> output)
    {
        var d = c1 - c0;
        var dist = d.Length;
        if (dist < 1e-9 || dist > r0 + r1 || dist < Math.Abs(r0 - r1)) return;
        var a = (r0 * r0 - r1 * r1 + dist * dist) / (2 * dist);
        var h2 = r0 * r0 - a * a;
        if (h2 < 0) h2 = 0;
        var h = Math.Sqrt(h2);
        var u = d * (1 / dist);
        var mid = c0 + u * a;
        output.Add(mid + u.Perp * h);
        if (h > 1e-9) output.Add(mid - u.Perp * h);
    }

    private static void SegmentCircle(V p0, V p1, V c, double r, List<V> output)
    {
        var d = p1 - p0;
        var f = p0 - c;
        var a = d.Dot(d);
        if (a < 1e-12) return;
        var b = 2 * f.Dot(d);
        var cc = f.Dot(f) - r * r;
        var disc = b * b - 4 * a * cc;
        if (disc < 0) return;
        var s = Math.Sqrt(disc);
        var t1 = (-b - s) / (2 * a);
        var t2 = (-b + s) / (2 * a);
        if (t1 >= 0 && t1 <= 1) output.Add(p0 + d * t1);
        if (s > 1e-9 && t2 >= 0 && t2 <= 1) output.Add(p0 + d * t2);
    }

    private static void SegmentSegment(V p, V p2, V q, V q2, List<V> output)
    {
        var r = p2 - p;
        var s = q2 - q;
        var denom = r.Cross(s);
        if (Math.Abs(denom) < 1e-9) return; // parallel
        var qp = q - p;
        var t = qp.Cross(s) / denom;
        var u = qp.Cross(r) / denom;
        if (t >= 0 && t <= 1 && u >= 0 && u <= 1) output.Add(p + r * t);
    }
}
