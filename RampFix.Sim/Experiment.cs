using System.Numerics;

namespace RampFix.Sim;

internal enum Surface { Planar, Bend, Wall, Other }

internal readonly record struct Course(Edge Edge, Profile Profile, Vector3 Start, Vector3 Velocity, Vector3 Wish,
                                       Surface Surface, Vector3 Barrier, Vector3 WallNormal)
{
    internal const int Frames = 5;

    // Build a frictionless reference run on the incident infinite plane. No stock or
    // plugin outcomes participate in selecting the test or deciding which group it enters.
    internal static bool TryCreate(World world, Edge edge, Profile profile, out Course course)
    {
        course = default;
        var box = Box.Player(profile.Duck);
        var n = edge.Normal;
        var along = edge.Along;
        var down = Vector3.Cross(along, n);
        if (down.Z > 0) down = -down;
        var velocity = along * profile.Speed + down * 180;
        var wish = -Vector3.Normalize(new Vector3(n.X, n.Y, 0));
        var reference = new Body(default, velocity);
        Span<Vector3> path = stackalloc Vector3[Frames + 1];
        path[0] = default;
        for (int i = 1; i <= Frames; i++)
        {
            var deferred = Stock.Air(ref reference, wish, profile.AirAccel);
            reference.Velocity -= n * MathF.Min(Vector3.Dot(reference.Velocity, n), 0);
            path[i] = path[i - 1] + reference.Velocity * Stock.Dt;
            reference.Velocity += deferred;
        }

        // Place the supporting corner on the edge during tick 3. On axial slopes
        // the entire bottom edge touches, so align its leading corner instead.
        static float Offset(float normal, float direction) =>
            16 * (MathF.Abs(normal) < 1e-6f ? -MathF.Sign(direction) : MathF.Sign(normal));
        var atEdge = edge.Midpoint + new Vector3(Offset(n.X, along.X), Offset(n.Y, along.Y), 0);
        var origin = atEdge - Vector3.Lerp(path[2], path[3], profile.Phase);
        var support = world.Sweep(origin + 4 * n, origin - 4 * n, box);
        float distance = 4 - 8 * support.Fraction;
        if (support.StartSolid || !support.DidHit || MathF.Abs(distance) > 0.25f
            || Vector3.Dot(support.Normal, n) < 0.999f) return false;
        var start = origin + (distance + 0.0625f) * n;
        if (world.Sweep(start, start, box).StartSolid) return false;

        // Independent witness: full-body clearance four units above the planned
        // line, plus support at each tick. Keep walls and uncertain exits separate.
        var surface = Surface.Planar;
        Vector3 barrier = default, wall = default;
        var previous = origin + 4 * n;
        for (int i = 1; i <= Frames; i++)
        {
            var p = origin + path[i];
            var raised = p + 4 * n;
            var block = world.Sweep(previous, raised, box);
            if (block.DidHit)
            {
                if (!block.StartSolid && MathF.Abs(block.Normal.Z) < 0.1f && Vector3.Dot(block.Normal, along) < -0.4f)
                {
                    surface = Surface.Wall;
                    barrier = block.EndPosition(previous, raised);
                    wall = block.Normal;
                }
                else surface = Surface.Other;
                break;
            }
            previous = raised;
            var hit = world.Sweep(raised, p - 4 * n, box);
            float dot = Vector3.Dot(hit.Normal, n);
            float error = MathF.Abs(4 - 8 * hit.Fraction);
            if (!hit.DidHit || hit.StartSolid || hit.Normal.Z is <= 0.03125f or >= 0.7f || dot < 0.98f || error > 3)
                surface = Surface.Other;
            else if (surface == Surface.Planar && (dot < 0.999f || error > 0.25f))
                surface = Surface.Bend;
        }
        course = new(edge, profile, start, velocity, wish, surface, barrier, wall);
        return true;
    }

    internal bool PassedWall(in Outcome result) =>
        Surface == Surface.Wall && Vector3.Dot(result.End - Barrier, WallNormal) < -2;

    // A plane extends beyond the real obstacle. Check the actual per-tick chord
    // too, inset on every side to reject mere contact. A chord is not a bump path.
    internal bool CrossesBarrier(World world, Box box, Vector3 from, Vector3 to)
    {
        if (Surface != Surface.Wall || Vector3.Dot(to - Barrier, WallNormal) >= -2) return false;
        var hit = world.Sweep(from, to, new(box.Center, box.Half - new Vector3(2, 2, 4)));
        return hit.DidHit && !hit.StartSolid && MathF.Abs(hit.Normal.Z) < 0.1f
            && Vector3.Dot(hit.Normal, WallNormal) > 0.99f
            && Vector3.Dot(to - from, hit.Normal) * (1 - hit.Fraction) < -0.25f;
    }
}

internal struct Outcome
{
    internal int Frames, Traces, ExtraTraces, PeakExtra, Overrides, Nudges;
    internal bool Grounded, Solid, WallChord;
    internal float MinAlong, Speed;
    internal Vector3 End;
    internal readonly bool Changed => Overrides != 0 || Nudges != 0;
    internal readonly bool Bad(int speed) => MinAlong < 0.8f * speed || Grounded || Solid;
}

internal sealed class Stats
{
    internal const string Header = "trials,stock_bad,fix_bad,recovered,new_bad,stock_loss20,fix_loss20,stock_stop,fix_stop,stock_ground,fix_ground,stock_solid,fix_solid,overrides,nudges,new_wall_pass,new_wall_chord,frames,base_traces,extra_traces,max_extra_per_frame,speed_delta_sum,progress_delta_sum";
    internal long Trials, StockBad, FixBad, Recovered, NewBad, StockLoss, FixLoss, StockStop, FixStop,
                  StockGround, FixGround, StockSolid, FixSolid, Overrides, Nudges, WallPass, WallChord, Frames, BaseTraces, Extra;
    internal int Peak;
    internal double SpeedDelta, ProgressDelta;

    internal void Add(in Course course, in Outcome stock, in Outcome fix)
    {
        Trials++;
        int speed = course.Profile.Speed;
        bool before = stock.Bad(speed), after = fix.Bad(speed);
        if (before) StockBad++;
        if (after) FixBad++;
        if (before && !after) Recovered++;
        if (!before && after) NewBad++;
        if (stock.MinAlong < 0.8f * speed) StockLoss++;
        if (fix.MinAlong < 0.8f * speed) FixLoss++;
        if (stock.MinAlong < 0.1f * speed) StockStop++;
        if (fix.MinAlong < 0.1f * speed) FixStop++;
        if (stock.Grounded) StockGround++;
        if (fix.Grounded) FixGround++;
        if (stock.Solid) StockSolid++;
        if (fix.Solid) FixSolid++;
        if (fix.Overrides > 0) Overrides++;
        if (fix.Nudges > 0) Nudges++;
        if (!course.PassedWall(stock) && course.PassedWall(fix)) WallPass++;
        if (!stock.WallChord && fix.WallChord) WallChord++;
        Frames += fix.Frames;
        BaseTraces += fix.Traces;
        Extra += fix.ExtraTraces;
        Peak = Math.Max(Peak, fix.PeakExtra);
        SpeedDelta += fix.Speed - stock.Speed;
        ProgressDelta += Vector3.Dot(fix.End - stock.End, course.Edge.Along);
    }

    public override string ToString() =>
        $"{Trials},{StockBad},{FixBad},{Recovered},{NewBad},{StockLoss},{FixLoss},{StockStop},{FixStop}," +
        $"{StockGround},{FixGround},{StockSolid},{FixSolid},{Overrides},{Nudges},{WallPass},{WallChord},{Frames}," +
        $"{BaseTraces},{Extra},{Peak},{SpeedDelta:R},{ProgressDelta:R}";
}

internal sealed class Experiment
{
    // surftimer/surf.cfg: sv_airaccelerate 150, sv_jump_precision_enable 0.
    private static readonly Profile Cruise = new("cruise", 1800, 150, false, false, 0.5f);

    // One deterministic phase per directed edge, independent of both replays.
    // The fixed early/late stress cases are not estimates of how often a player hits them.
    internal static Profile Distributed(int edge)
    {
        uint bin = unchecked((uint)edge * 0x9E3779B9u + 0x80000000u) >> 24;
        return Cruise with { Name = "spread", Phase = (bin + 0.5f) / 256 };
    }

    // The middle speed is repeated to vary one factor at a time.
    internal static readonly Profile[] Profiles =
    [
        Cruise with { Name = "slow", Speed = 900 },
        Cruise,
        Cruise with { Name = "fast", Speed = 3000 },
        Cruise with { Name = "duck", Duck = true },
        Cruise with { Name = "aa12", AirAccel = 12 },
        Cruise with { Name = "precision", Precision = true },
        Cruise with { Name = "early", Phase = 0.05f },
        Cruise with { Name = "late", Phase = 0.95f },
    ];
    internal const string DetailHeader = "edge,kind,profile,phase,surface,x,y,z,vx,vy,vz,nx,ny,nz,stock_min_along,fix_min_along,stock_speed,fix_speed,stock_ground,fix_ground,stock_solid,fix_solid,overrides,nudges,wall_pass,wall_chord,stock_end_x,stock_end_y,stock_end_z,fix_end_x,fix_end_y,fix_end_z";
    internal readonly Dictionary<(string, Surface), Stats> Results = [];
    internal readonly List<string> Cases = [];
    internal int Started, Qualified;

    internal void Run(World world)
    {
        for (int i = 0; i < world.Edges.Count; i++)
        {
            bool started = false, qualified = false;
            for (int p = 0; p <= Profiles.Length; p++)
            {
                var profile = p == Profiles.Length ? Distributed(i) : Profiles[p];
                if (!Course.TryCreate(world, world.Edges[i], profile, out var c)) continue;
                started = true;
                qualified |= c.Surface is Surface.Planar or Surface.Bend;
                var (stock, fix) = Compare(world, c);
                var key = (profile.Name, c.Surface);
                if (!Results.TryGetValue(key, out var stats)) Results.Add(key, stats = new());
                stats.Add(c, stock, fix);
                if (fix.Changed || (c.Surface is Surface.Planar or Surface.Bend && stock.Bad(profile.Speed)))
                    Cases.Add(Detail(i, c, stock, fix));
            }
            if (started) Started++;
            if (qualified) Qualified++;
        }
    }

    internal static (Outcome Stock, Outcome Fix) Compare(World world, in Course course, TickLog? log = null)
    {
        var stock = RampFix.Replay(world, course, false, log);
        var fix = RampFix.Replay(world, course, true, log);
        if (!fix.Changed && (stock.End != fix.End || stock.Speed != fix.Speed || stock.Grounded != fix.Grounded))
            throw new InvalidOperationException("Unmodified replay diverged");
        return (stock, fix);
    }

    private static string Detail(int edge, in Course c, in Outcome a, in Outcome b)
    {
        static string V(Vector3 v) => $"{v.X:R},{v.Y:R},{v.Z:R}";
        return $"{edge},{(c.Edge.Hull ? "hull" : "mesh")},{c.Profile.Name},{c.Profile.Phase:R},{c.Surface},{V(c.Start)},{V(c.Velocity)},{V(c.Edge.Normal)}," +
               $"{a.MinAlong:R},{b.MinAlong:R},{a.Speed:R},{b.Speed:R},{a.Grounded},{b.Grounded},{a.Solid},{b.Solid}," +
               $"{b.Overrides},{b.Nudges},{!c.PassedWall(a) && c.PassedWall(b)},{!a.WallChord && b.WallChord},{V(a.End)},{V(b.End)}";
    }
}
