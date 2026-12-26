using System.Numerics;
using System.Runtime.InteropServices;
using ValveResourceFormat.ResourceTypes.RubikonPhysics.Shapes;
using static RampFix.Sim.Physics;

namespace RampFix.Sim;

// Use the same AABB kernels as workshop geometry, never scripted hit results.
internal static class Controls
{
    private static Collider Prism(float x0, float x1, float height, float gradient, Placement? pose = null)
    {
        const float y = 256, bottom = -1024;
        float low = height - gradient * y, high = height + gradient * y;
        Vector3[] vertices =
        [
            new(x0, -y, bottom), new(x1, -y, bottom), new(x0, y, bottom), new(x1, y, bottom),
            new(x0, -y, low), new(x1, -y, low), new(x0, y, high), new(x1, y, high),
        ];
        return new(vertices, new(x0, -y, bottom), new(x1, y, high), new((x0 + x1) / 2, 0, (bottom + height) / 2),
            pose ?? Placement.Identity);
    }

    private static void CheckRampExit()
    {
        // Two triangles sharing the crest edge: a vertical end cap and its
        // incoming slope. A convex hull would blend the normals at this edge.
        Vector3 min = new(-256, -128, -160), max = new(0, 128, 0);
        ReadOnlySpan<Vector3> points = [default, new(0, -128, -160), new(0, 128, -160), new(-256, 0, 0)];
        ReadOnlySpan<int> indices = [0, 1, 2, 0, 3, 1];
        var faces = MemoryMarshal.Cast<int, Mesh.Triangle>(indices);
        var leaf = new Mesh.Node(min, max, Mesh.NodeType.Leaf, (uint)faces.Length, 0);
        var ramp = new Collider(points, faces, [leaf], min, max, 0, Placement.Identity);
        var open = new World([ramp]);
        var wall = new World([ramp, Prism(8, 10, 128, 0)]);

        var normal = Vector3.Normalize(new Vector3(0, -1.25f, 1));
        var edge = new Edge(default, normal, Vector3.UnitX, false);
        foreach (float phase in (ReadOnlySpan<float>)[0.28125f, 0.3125f, 0.34375f])
        {
            // Establish real contact on tick one, cross the cap and leave
            // support on tick two. The approach must not bypass a wall behind it.
            var profile = new Profile("exit", 3200, 1000, true, false, phase);
            float x = -16 - (1 + phase) * profile.Speed * Stock.Dt;
            var start = new Vector3(x, -30, -17.5f) + normal * 0.0625f;
            var course = new Course(edge, profile, start, new(profile.Speed, 640, 790), default, Surface.Other, default, default);
            var (stock, fix) = Experiment.Compare(open, course);
            if (!stock.Bad(profile.Speed) || fix.Bad(profile.Speed) || fix.MinAlong < 0.99f * profile.Speed || fix.End.X <= 16)
                throw new InvalidDataException($"Ramp exit failed at {phase}: {stock.MinAlong} -> {fix.MinAlong}, {fix.End}");

            var (_, blocked) = Experiment.Compare(wall, course);
            if (blocked.Changed || blocked.End.X > -8)
                throw new InvalidDataException($"Exit bypassed a wall at {phase}: {blocked.End}");
        }
    }

    internal static void Run()
    {
        var floor = new World([Prism(-256, 256, 0, 0)]);
        var player = Box.Player(false);
        var drop = floor.Sweep(new(0, 0, 12), new(0, 0, -12), player);
        if (MathF.Abs(drop.Fraction - 0.5f) > 0.005f || drop.Normal.Z < 0.999f || drop.StartSolid
            || !floor.Sweep(new(0, 0, -5), new(0, 0, -5), player).StartSolid
            || floor.Sweep(new(0, 0, 5), new(0, 0, 5), player).DidHit)
            throw new InvalidDataException($"Invalid AABB floor/overlap result: {drop.Fraction}, {drop.Normal}");

        var from = new Vector3(-7.2339673f, 0, 12);
        var to = new Vector3(6.990821f, 0, 12);
        var clear = floor.Sweep(from, to, player);
        if (clear.DidHit || clear.EndPosition(from, to) != to)
            throw new InvalidDataException("Clear sweep across zero lost its exact endpoint");

        var rotated = Matrix4x4.CreateRotationZ(MathF.PI / 2);
        rotated.Translation = new(2048, -1024, 128);
        var brush = new World([Prism(-128, 128, 0, 2, new Placement(rotated))]);
        var offset = rotated.Translation;
        var contact = brush.Sweep(offset + 44 * Vector3.UnitZ, offset + 20 * Vector3.UnitZ, player);
        if (MathF.Abs(contact.Fraction - 0.5f) > 0.005f || contact.StartSolid
            || Vector3.Dot(contact.Normal, Vector3.Normalize(new Vector3(2, 0, 1))) < 0.999f)
            throw new InvalidDataException($"Invalid transformed ramp: {contact.Fraction}, {contact.Normal}");

        var normal = Vector3.Normalize(new Vector3(0, -2, 1));
        var edge = new Edge(default, normal, Vector3.UnitX, true);
        CheckRampExit();
        Console.WriteLine("normal_step,pairs,stock_bad,fix_bad,recovered,new_bad,overrides,wall_pass");
        foreach (float step in (ReadOnlySpan<float>)[0, 0.01f, 0.03125f, 0.0625f, 0.1f, 0.14f, 0.2f, 0.3f, 0.5f, 32])
        {
            var world = new World([Prism(-512, 0, 0, 2), Prism(0, 512, step / normal.Z, 2)]);
            var stats = new Stats();
            foreach (var profile in Experiment.Profiles.Where(p => p.Phase == 0.5f))
            {
                for (int i = 0; i < 16; i++)
                {
                    var sample = profile with { Phase = (i + 0.5f) / 16 };
                    if (!Course.TryCreate(world, edge, sample, out var course))
                        throw new InvalidDataException($"Invalid start: {step}, {sample}");
                    var (stock, fix) = Experiment.Compare(world, course);
                    stats.Add(course, stock, fix);
                    if (step == 0 && (course.Surface != Surface.Planar || stock.Bad(profile.Speed) || fix.Bad(profile.Speed)))
                        throw new InvalidDataException($"Unobstructed control failed: {course}");
                    if (step is >= 0.0625f and <= 0.14f && (fix.Bad(profile.Speed) || fix.End.X <= -16))
                        throw new InvalidDataException($"Continuous lip stopped the player: {step}, {sample}, {fix.End}");
                    if (step >= 0.2f && (fix.Changed || fix.End.X > -15.9f))
                        throw new InvalidDataException($"Obstacle bypassed: {step}, {sample}, {fix.End}");
                    if (step == 32 && (course.Surface != Surface.Wall || stock.End.X > -15.9f || fix.End.X > -15.9f
                        || stock.WallChord || fix.WallChord
                        || !course.CrossesBarrier(world, Box.Player(profile.Duck), course.Start, course.Start + 256 * edge.Along)))
                        throw new InvalidDataException($"Wall control failed: {course}, {stock.End}, {fix.End}");
                }
            }
            Console.WriteLine($"{step},{stats.Trials},{stats.StockBad},{stats.FixBad},{stats.Recovered},{stats.NewBad},{stats.Overrides},{stats.WallPass}");
        }
    }
}
