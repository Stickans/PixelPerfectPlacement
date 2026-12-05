using System;
using System.Collections.Generic;

namespace PixelPerfectPlacement;

public sealed class Candidate
{
    /// <summary>Final position, confirmed legal by the game's own placement check.</summary>
    public V P;

    /// <summary>True when the tower touches two things at once (corner / pocket).</summary>
    public bool Corner;

    /// <summary>Distance from the cursor.</summary>
    public double Dist;

    /// <summary>Lower is better.</summary>
    public double Score;

    public override string ToString() => $"{P} {(Corner ? "corner" : "edge")} d={Dist:0.###}";
}

/// <summary>
/// Pure snapping math, independent of the game so it can be tested offline.
///
/// 1. Every nearby obstacle (tower, area edge, area corner, zone rim) gets a "contact curve":
///    the positions where the tower exactly touches it.
/// 2. Candidates are the closest point on each curve (one contact) and the crossings of two curves (two contacts).
///    A model of the game's area rule (<see cref="Terrain"/>) keeps only candidates that sit on a real wall:
///    allowed on one side, blocked on the other.
/// 3. Each candidate is checked and tightened with the game's own placement check (the oracle): a binary search
///    along the push-out direction finds the last legal position before the tower would overlap.
/// </summary>
public static class SnapSolver
{
    /// <summary>Normals must differ by more than this for a spot to count as a two-contact corner.</summary>
    private const double CornerMinAngleCos = 0.9659; // cos(15 degrees)

    /// <summary>How far to each side of a wall the model is asked whether it's allowed.</summary>
    private const double ProbeOffset = 0.25;

    private static readonly double[] ProbeSteps = { 0.02, 0.1, 0.3, 0.7, 1.5, 3.0 };
    private const int BisectIterations = 14;

    public static int OracleCalls;

    /// <summary>Raw candidates from the last solve that the model kept (for diagnostics).</summary>
    public static int RawKept;

    private readonly struct Raw
    {
        public readonly V P;
        public readonly V Dir;
        public readonly bool Corner;
        public readonly double Score;
        public readonly V N1, N2;

        public Raw(V p, V dir, bool corner, double score, V n1 = default, V n2 = default)
        {
            P = p;
            Dir = dir;
            Corner = corner;
            Score = score;
            N1 = n1;
            N2 = n2;
        }
    }

    /// <param name="q">Cursor position</param>
    /// <param name="rTower">Footprint radius of the tower being placed, against other towers</param>
    /// <param name="rArea">Footprint radius of the tower being placed, against areas</param>
    /// <param name="features">Obstacles</param>
    /// <param name="terrain">The map's areas, to skip spots that aren't on a real wall (null = no model)</param>
    /// <param name="ok">The game's placement check</param>
    /// <param name="range">Max distance from the cursor to a snap spot</param>
    /// <param name="cornerBonus">Corners win over single contacts that are up to this much closer</param>
    /// <param name="want">Stop after this many good spots</param>
    /// <param name="maxRefine">Max spots to check with the oracle</param>
    /// <param name="useModel">False: don't filter candidates with the model (fallback if the model rules out everything)</param>
    public static List<Candidate> Solve(V q, double rTower, double rArea, List<Feature> features, Terrain terrain,
        Func<V, bool> ok, double range, double cornerBonus, int want, int maxRefine = 40, bool useModel = true)
    {
        OracleCalls = 0;
        RawKept = 0;
        var oracle = new Func<V, bool>(p =>
        {
            OracleCalls++;
            return ok(p);
        });

        // 1. Contact curves near the cursor
        var contacts = new List<Contact>();
        var towers = new List<Feature>();
        foreach (var f in features)
        {
            var gap = f.Gap(q, rTower, rArea);
            if (Math.Abs(gap) > range) continue;

            switch (f.K)
            {
                case Feature.Kind.Circle:
                    contacts.Add(Contact.Circle(f.C, f.Rad + rTower, f));
                    towers.Add(f);
                    break;
                case Feature.Kind.Point:
                    contacts.Add(Contact.Circle(f.C, rArea, f));
                    break;
                case Feature.Kind.ZoneRim:
                    contacts.Add(Contact.InnerCircle(f.C, f.Rad, f));
                    break;
                case Feature.Kind.Edge:
                    var offset = f.Center ? 0 : rArea;
                    contacts.Add(Contact.Segment(f.A + f.Out * offset, f.B + f.Out * offset, f.Out, f));
                    break;
            }
        }

        // Model of the game's rule, used to keep only candidates on real walls
        LocalTerrain local = null;
        if (useModel && terrain != null) local = terrain.Around(q, range + rArea + 1);

        bool Allowed(V p)
        {
            if (local != null && !local.Legal(p)) return false;
            foreach (var t in towers)
            {
                if (t.Gap(p, rTower, rArea) < 0) return false;
            }
            return true;
        }

        // 2. Raw candidates
        var raw = new List<Raw>();
        foreach (var c in contacts)
        {
            var p = c.Project(q);
            var d = V.Dist(p, q);
            if (d > range) continue;
            var n = c.Normal(p);
            if (useModel && !(Allowed(p + n * ProbeOffset) && !Allowed(p - n * ProbeOffset))) continue;
            raw.Add(new Raw(p, n, false, d));
        }

        var tmp = new List<V>(2);
        for (var i = 0; i < contacts.Count; i++)
        {
            for (var j = i + 1; j < contacts.Count; j++)
            {
                if (ReferenceEquals(contacts[i].F, contacts[j].F)) continue;
                tmp.Clear();
                Contact.Intersect(contacts[i], contacts[j], tmp);
                foreach (var p in tmp)
                {
                    var d = V.Dist(p, q);
                    if (d > range) continue;

                    var n1 = contacts[i].Normal(p);
                    var n2 = contacts[j].Normal(p);
                    var corner = n1.Dot(n2) < CornerMinAngleCos;
                    var dir = n1 + n2;
                    dir = dir.Length < 0.2 ? n1 : dir.Normalized();

                    if (useModel)
                    {
                        // Room for the tower right here (a crossing buried in a third obstacle fails this)
                        if (!Allowed(p + dir * ProbeOffset)) continue;

                        // A pocket is blocked across each of the two walls. Two walls that only meet as an outside
                        // corner (one opens up where the other ends, like the edge of the ice reaching the shore)
                        // aren't a pocket, but the tip is still a tight spot touching both.
                        if (corner && (Allowed(p + (n2 - n1) * ProbeOffset) || Allowed(p + (n1 - n2) * ProbeOffset)))
                        {
                            corner = false;
                        }
                        if (!corner && Allowed(p - dir * ProbeOffset)) continue;
                    }

                    raw.Add(new Raw(p, dir, corner, corner ? d - cornerBonus : d, n1, n2));
                }
            }
        }

        RawKept = raw.Count;
        raw.Sort((a, b) => a.Score.CompareTo(b.Score));

        // 3. Tighten with the oracle, best first, until we have enough.
        //    Spots closer together than minSeparation are the same choice; keep the better one.
        var minSeparation = Math.Max(0.05, rTower * 0.8);
        var results = new List<Candidate>();
        var tried = new List<V>();
        var attempts = 0;
        foreach (var c in raw)
        {
            if (results.Count >= want || attempts >= maxRefine) break;

            var duplicate = false;
            foreach (var t in tried)
            {
                if (V.Dist(t, c.P) < 0.02)
                {
                    duplicate = true;
                    break;
                }
            }
            // Already have a better spot right here (raw spots come best-first)
            foreach (var res in results)
            {
                if (V.Dist(res.P, c.P) < minSeparation && res.Score <= c.Score + 0.5)
                {
                    duplicate = true;
                    break;
                }
            }
            if (duplicate) continue;
            tried.Add(c.P);
            attempts++;

            var refined = Refine(c.P, c.Dir, oracle);
            if (refined == null) continue;

            var p = refined.Value;

            // A corner only counts if tightening didn't slide it far away from the crossing point
            var corner = c.Corner && V.Dist(p, c.P) < 3.0;
            if (corner) p = TightenCorner(p, c.N1, c.N2, oracle);

            var dist = V.Dist(p, q);
            if (dist > range) continue;

            var cand = new Candidate { P = p, Corner = corner, Dist = dist, Score = corner ? dist - cornerBonus : dist };

            var merged = false;
            for (var k = 0; k < results.Count; k++)
            {
                if (V.Dist(results[k].P, p) < minSeparation)
                {
                    if (cand.Score < results[k].Score) results[k] = cand;
                    merged = true;
                    break;
                }
            }
            if (!merged) results.Add(cand);
        }

        results.Sort((a, b) => a.Score.CompareTo(b.Score));
        return results;
    }

    /// <summary>
    /// Make a corner spot touch both obstacles even if the game's footprint sizes differ a bit from ours:
    /// zig-zag along each obstacle's wall toward the other one until blocked.
    /// </summary>
    private static V TightenCorner(V p, V n1, V n2, Func<V, bool> ok)
    {
        var t1 = n1.Perp;
        if (t1.Dot(-n2) < 0) t1 = -t1;
        var t2 = n2.Perp;
        if (t2.Dot(-n1) < 0) t2 = -t2;

        for (var i = 0; i < 3; i++)
        {
            var before = p;
            p = SlideUntilBlocked(p, t1, ok);
            p = SlideUntilBlocked(p, t2, ok);
            if (V.Dist(before, p) < 0.0005) break;
        }
        return p;
    }

    /// <summary>Move from legal p along dir as far as possible while staying legal (only if blocked within a short distance).</summary>
    private static V SlideUntilBlocked(V p, V dir, Func<V, bool> ok)
    {
        double lastOk = 0, firstBad = -1;
        foreach (var s in ProbeSteps)
        {
            if (!ok(p + dir * s))
            {
                firstBad = s;
                break;
            }
            lastOk = s;
        }
        if (firstBad < 0) return p;

        double lo = lastOk, hi = firstBad;
        for (var i = 0; i < BisectIterations; i++)
        {
            var mid = (lo + hi) / 2;
            if (ok(p + dir * mid)) lo = mid;
            else hi = mid;
        }
        return p + dir * lo;
    }

    /// <summary>
    /// Find the last legal position along the line through p in direction dir (dir points away from the obstacle).
    /// Returns null if there is no legal/illegal boundary close to p in that direction.
    /// </summary>
    public static V? Refine(V p, V dir, Func<V, bool> ok)
    {
        if (ok(p))
        {
            // Legal already: slide toward the obstacle until it becomes illegal
            double lastOk = 0, firstBad = -1;
            foreach (var s in ProbeSteps)
            {
                if (!ok(p - dir * s))
                {
                    firstBad = s;
                    break;
                }
                lastOk = s;
            }
            if (firstBad < 0) return null; // nothing to touch in this direction

            double lo = lastOk, hi = firstBad;
            for (var i = 0; i < BisectIterations; i++)
            {
                var mid = (lo + hi) / 2;
                if (ok(p - dir * mid)) lo = mid;
                else hi = mid;
            }
            return p - dir * lo;
        }
        else
        {
            // Illegal: push away from the obstacle until it becomes legal
            double lastBad = 0, firstOk = -1;
            foreach (var s in ProbeSteps)
            {
                if (ok(p + dir * s))
                {
                    firstOk = s;
                    break;
                }
                lastBad = s;
            }
            if (firstOk < 0) return null;

            double lo = lastBad, hi = firstOk;
            for (var i = 0; i < BisectIterations; i++)
            {
                var mid = (lo + hi) / 2;
                if (ok(p + dir * mid)) hi = mid;
                else lo = mid;
            }
            return p + dir * hi;
        }
    }
}
