using System.Numerics;
using ValveResourceFormat.ResourceTypes;
using static RampFix.Sim.Physics;

namespace RampFix.Sim;

internal readonly record struct Box(Vector3 Center, Vector3 Half)
{
    internal static Box Player(bool ducked)
    {
        float h = ducked ? 27 : 36;
        return new(new(0, 0, h), new(16, 16, h));
    }
}

internal readonly record struct Edge(Vector3 Midpoint, Vector3 Normal, Vector3 Along, bool Hull);

internal sealed class World
{
    private readonly record struct Node(Vector3 Min, Vector3 Max, int Skip, Collider? Shape);
    private readonly Node[] tree;
    internal readonly List<Edge> Edges = [];
    internal readonly int Brushes;
    internal int Meshes { get; private set; }
    internal int Hulls { get; private set; }
    internal int Triangles { get; private set; }
    internal int WithWings { get; private set; }
    internal int SkippedShapes { get; private set; }
    internal readonly HashSet<string> Tags = [];
    internal List<(Vector3 Start, Vector3 To, Hit Hit)>? Queries;

    internal World(PhysAggregateData data, IEnumerable<(PhysAggregateData Data, Placement Pose)> brushes)
    {
        var shapes = new List<Collider>();
        AddShapes(shapes, data, Placement.Identity);
        foreach (var brush in brushes)
        {
            AddShapes(shapes, brush.Data, brush.Pose);
            Brushes++;
        }
        tree = BuildTree(shapes);
    }

    private void AddShapes(List<Collider> shapes, PhysAggregateData data, Placement pose)
    {
        bool PlayerSolid(int index)
        {
            var tags = data.GetInteractAsTags(index);
            Tags.Add(string.Join('+', tags));
            // CCSPlayerPawn::vfunc[369] (server + B652B0) supplies 0xC3011
            // to the collision attribute: the four world bits plus players/NPCs.
            return tags.Length == 0 || tags.Any(t => t is "solid" or "playerclip" or "window" or "passbullets");
        }

        foreach (var part in data.Parts)
        {
            foreach (var desc in part.Shape.GetAllMeshes())
            {
                if (!PlayerSolid(desc.CollisionAttributeIndex)) { SkippedShapes++; continue; }
                var mesh = desc.Shape;
                var v = mesh.GetVertices();
                var triangles = mesh.GetTriangles();
                if (triangles.IsEmpty) continue;
                var shape = new Collider(mesh, v, triangles, pose);
                shapes.Add(shape);
                Meshes++;
                if (shape.HasWings) WithWings++;
                Triangles += triangles.Length;
                foreach (ref readonly var f in triangles)
                {
                    var a = v[f.X];
                    var b = v[f.Y];
                    var c = v[f.Z];
                    var cross = Vector3.Cross(b - a, c - a);
                    if (pose != Placement.Identity)
                    {
                        cross = pose.Direction(cross);
                        a = pose.Point(a);
                        b = pose.Point(b);
                        c = pose.Point(c);
                    }
                    if (cross.Z <= 0 || cross.LengthSquared() < 256 * 256) continue;
                    var n = Vector3.Normalize(cross);
                    AddEdge(a, b, n, false);
                    AddEdge(b, c, n, false);
                    AddEdge(c, a, n, false);
                }
            }
            foreach (var desc in part.Shape.GetAllHulls())
            {
                if (!PlayerSolid(desc.CollisionAttributeIndex)) { SkippedShapes++; continue; }
                var hull = desc.Shape;
                var v = hull.GetVertexPositions();
                if (v.IsEmpty) continue;
                shapes.Add(new Collider(v, hull.Min, hull.Max, hull.Centroid, pose));
                Hulls++;
                var edges = hull.GetEdges();
                var planes = hull.GetPlanes();
                foreach (ref readonly var e in edges)
                {
                    var a = v[e.Origin];
                    var b = v[edges[e.Next].Origin];
                    var n = planes[e.Face].Normal;
                    if (pose == Placement.Identity) AddEdge(a, b, n, true);
                    else AddEdge(pose.Point(a), pose.Point(b), pose.Direction(n), true);
                }
            }
            SkippedShapes += part.Shape.GetAllSpheres().Count() + part.Shape.GetAllCapsules().Count();
        }
    }

    internal World(List<Collider> shapes) => tree = BuildTree(shapes);

    private void AddEdge(Vector3 a, Vector3 b, Vector3 n, bool hull)
    {
        if (n.Z is <= 0.03125f or >= 0.7f) return;
        var edge = b - a;
        if (edge.LengthSquared() < 24 * 24) return;
        var along = Vector3.Normalize(new Vector3(-n.Y, n.X, 0));
        var inward = Vector3.Cross(n, edge);
        var across = Vector3.Dot(inward, along);
        if (across * across < 0.04f * edge.LengthSquared()) return;
        // Both sides of a welded edge are useful: the incident face and direction differ.
        Edges.Add(new((a + b) * 0.5f, n, across < 0 ? along : -along, hull));
    }

    // A small top-level tree over world shapes. Within a mesh the engine traverses
    // the map's original tree in its own order, including ties at triangle edges.
    private static Node[] BuildTree(List<Collider> shapes)
    {
        if (shapes.Count == 0) return [];
        var tree = new Node[2 * shapes.Count - 1];
        var next = 0;
        void Add(int lo, int count)
        {
            int index = next++;
            var min = shapes[lo].Min;
            var max = shapes[lo].Max;
            for (int i = lo + 1; i < lo + count; i++)
            {
                min = Vector3.Min(min, shapes[i].Min);
                max = Vector3.Max(max, shapes[i].Max);
            }
            if (count > 1)
            {
                var size = max - min;
                int axis = size.X > size.Y ? 0 : 1;
                if (size.Z > size[axis]) axis = 2;
                shapes.Sort(lo, count, AxisOrder[axis]);
                Add(lo, count / 2);
                Add(lo + count / 2, count - count / 2);
            }
            tree[index] = new(min, max, next, count == 1 ? shapes[lo] : null);
        }
        Add(0, shapes.Count);
        return tree;
    }

    private static readonly IComparer<Collider>[] AxisOrder = Enumerable.Range(0, 3).Select(axis =>
        (IComparer<Collider>)Comparer<Collider>.Create((a, b) =>
            (a.Min[axis] + a.Max[axis]).CompareTo(b.Min[axis] + b.Max[axis]))).ToArray();

    internal Hit Sweep(Vector3 start, Vector3 end, Box box)
    {
        var result = new Hit { Fraction = 1, Triangle = -1 };
        var center = start + box.Center;
        var delta = end - start;
        var padding = box.Half + new Vector3(0.03125f);
        var min = Vector3.Min(center, center + delta) - padding;
        var max = Vector3.Max(center, center + delta) + padding;
        for (int i = 0; i < tree.Length;)
        {
            ref readonly var node = ref tree[i];
            if (node.Min.X > max.X || node.Max.X < min.X || node.Min.Y > max.Y || node.Max.Y < min.Y
                || node.Min.Z > max.Z || node.Max.Z < min.Z)
            {
                i = node.Skip;
                continue;
            }
            i++;
            if (node.Shape is null) continue;
            var hit = node.Shape.Cast(center, delta, box.Half, result.Fraction);
            if (hit.Fraction >= result.Fraction) continue;
            result = hit;
            if (hit.Fraction == 0) break;
        }
        // server.dll's trace conversion suppresses zero-length touches, but not overlaps.
        if (delta == default && !result.StartSolid) result = new Hit { Fraction = 1, Triangle = -1 };
        Queries?.Add((start, end, result));
        return result;
    }
}
