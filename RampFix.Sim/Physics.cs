using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ValveResourceFormat.ResourceTypes.RubikonPhysics.Shapes;

namespace RampFix.Sim;

// Standalone Rubikon mesh preprocessing and AABB casts, not a live physics world.
// All layouts and entry points below are specific to CS2 build 27459479.
internal static unsafe class Physics
{
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct Hit
    {
        [FieldOffset(0)] public float Fraction;
        [FieldOffset(16)] public Vector3 Normal;
        [FieldOffset(32)] public int Triangle;
        [FieldOffset(48)] public byte Solid;
        public readonly bool StartSolid => Solid != 0;
        public readonly bool DidHit => Fraction < 1;

        // On a miss the engine keeps the requested endpoint. Interpolating
        // across zero can round it a second time, changing the next sweep.
        public readonly Vector3 EndPosition(Vector3 start, Vector3 end)
            => DidHit ? start + (end - start) * Fraction : end;
    }

    [StructLayout(LayoutKind.Explicit, Size = 232)]
    private struct Shape
    {
        [FieldOffset(184)] public float Scale;
        [FieldOffset(184)] public Vector3 MeshScale;
        [FieldOffset(192)] public HullData* Hull;
        [FieldOffset(200)] public MeshData* Mesh;
        [FieldOffset(180)] public float LinuxScale;
        [FieldOffset(180)] public Vector3 LinuxMeshScale;
        [FieldOffset(184)] public HullData* LinuxHull;
        [FieldOffset(192)] public MeshData* LinuxMesh;
    }

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    private struct MeshData
    {
        [FieldOffset(0)] public Vector3 Min;
        [FieldOffset(12)] public Vector3 Max;
        [FieldOffset(24)] public int NodeCount;
        [FieldOffset(32)] public Mesh.Node* Nodes;
        [FieldOffset(48)] public int VertexCount;
        [FieldOffset(56)] public Vector3* Vertices;
        [FieldOffset(72)] public int TriangleCount;
        [FieldOffset(80)] public Mesh.Triangle* Triangles;
        [FieldOffset(96)] public int WingCount;
        [FieldOffset(104)] public Mesh.Triangle* Wings;
        [FieldOffset(180)] public uint Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 136)]
    private struct HullData
    {
        [FieldOffset(0)] public Vector3 Centroid;
        [FieldOffset(112)] public int VertexCount;
        [FieldOffset(120)] public Vector3* Vertices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeArray(void* data, int length)
    {
        public int Count = length;
        public void* Data = data;
        public int Capacity = length;
        public uint AllocFlags = 0x80000000; // external buffer; never transfer ownership
    }

    private static delegate* unmanaged<NativeArray*, NativeArray*, NativeArray*, byte> buildWings;
    private static delegate* unmanaged<Shape*, Hit*, Vector3*, Vector3*, Vector3*, Vector3*, float, byte> meshCast, hullCast;

    internal static void Load(string depot)
    {
        bool linux = OperatingSystem.IsLinux();
        if ((!OperatingSystem.IsWindows() && !linux) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("This replay requires Windows or Linux x64.");

        var bin = Path.GetFullPath(Path.Combine(depot, "game", "bin", linux ? "linuxsteamrt64" : "win64"));
        using var physics = File.OpenRead(Path.Combine(bin, linux ? "libvphysics2.so" : "vphysics2.dll"));
        using var tier0 = File.OpenRead(Path.Combine(bin, linux ? "libtier0.so" : "tier0.dll"));
        string physicsHash = linux ? "F3DCFD4CF36D709DFCBB299000F837CA12D7015435748AF64851CAEFD57C3E0F"
                                   : "8D999A079ACB11D8E2C1FF891BF6C3AA82F286AD66505B25E3641A3397301750";
        string tier0Hash = linux ? "470C1B578BCC37A13B0BC7969B5F261DBF076E31A2BCB5AF0249B199599367C7"
                                 : "5739DE6115CBE50C8D275EF2C83811A0F84339D3F7D0C019E0670A30D66B20D4";
        if (Convert.ToHexString(SHA256.HashData(physics)) != physicsHash || Convert.ToHexString(SHA256.HashData(tier0)) != tier0Hash)
            throw new InvalidDataException("Wrong physics build. Expected 27459479 (Windows 2347771 or Linux 2347773).");

        // A dlopen handle isn't an ELF load address. Anchor it to the verified export.
        var module = linux ? NativeLibrary.GetExport(NativeLibrary.Load(physics.Name), "CreateInterface") - 0x139C20
            : NativeLibrary.Load(physics.Name, typeof(Physics).Assembly,
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        buildWings = (delegate* unmanaged<NativeArray*, NativeArray*, NativeArray*, byte>)(module + (linux ? 0x29C2C0 : 0x165750));
        meshCast = (delegate* unmanaged<Shape*, Hit*, Vector3*, Vector3*, Vector3*, Vector3*, float, byte>)(module + (linux ? 0x3ABED0 : 0x2421C0));
        hullCast = (delegate* unmanaged<Shape*, Hit*, Vector3*, Vector3*, Vector3*, Vector3*, float, byte>)(module + (linux ? 0x39F6B0 : 0x250540));
    }

    // Rubikon takes three packed basis vectors followed by the translation.
    // Keep the original local vertices, normals and BVH for the narrow phase.
    internal sealed class Placement(Matrix4x4 matrix)
    {
        internal static readonly Placement Identity = new(Matrix4x4.Identity);
        internal readonly Vector3[] Axes =
        [
            Vector3.TransformNormal(Vector3.UnitX, matrix),
            Vector3.TransformNormal(Vector3.UnitY, matrix),
            Vector3.TransformNormal(Vector3.UnitZ, matrix),
            matrix.Translation
        ];

        internal Vector3 Point(Vector3 p) => Vector3.Transform(p, matrix);
        internal Vector3 Direction(Vector3 n) => Vector3.TransformNormal(n, matrix);

        internal (Vector3 Min, Vector3 Max) Bounds(Vector3 min, Vector3 max)
        {
            var center = Point((min + max) * 0.5f);
            var half = (max - min) * 0.5f;
            var extent = Vector3.Abs(Axes[0]) * half.X + Vector3.Abs(Axes[1]) * half.Y + Vector3.Abs(Axes[2]) * half.Z;
            return (center - extent, center + extent);
        }
    }

    internal sealed class Collider
    {
        internal readonly Vector3 Min, Max;
        private readonly Vector3 localMin, localMax;
        private readonly Placement pose;
        private readonly Vector3[] vertices;
        private readonly Vector3 centroid;
        private readonly byte[] nodes = [];
        private readonly int nodeOffset, nodeCount;
        private readonly Mesh.Triangle[] triangles = [], wings = [];
        private readonly uint flags;

        internal Collider(ReadOnlySpan<Vector3> points, Vector3 min, Vector3 max, Vector3 center, Placement placement)
        {
            if (points.IsEmpty) throw new InvalidDataException("Empty collider");
            pose = placement;
            localMin = min;
            localMax = max;
            (Min, Max) = pose == Placement.Identity ? (min, max) : pose.Bounds(min, max);
            centroid = center;
            // Rubikon loads 16 bytes at each 12-byte vertex, including the last.
            vertices = new Vector3[points.Length + 1];
            points.CopyTo(vertices);
        }

        internal bool HasWings => wings.Length > 0;

        internal Collider(Mesh mesh, ReadOnlySpan<Vector3> points, ReadOnlySpan<Mesh.Triangle> faces, Placement placement)
            : this(points, faces, mesh.ParseNodes(), mesh.Min, mesh.Max, mesh.Flags, placement) { }

        internal Collider(ReadOnlySpan<Vector3> points, ReadOnlySpan<Mesh.Triangle> faces, ReadOnlySpan<Mesh.Node> tree,
                          Vector3 min, Vector3 max, uint meshFlags, Placement placement)
            : this(points, min, max, default, placement)
        {
            nodeCount = tree.Length;
            triangles = faces.ToArray();
            flags = meshFlags;
            foreach (var t in triangles)
                if ((uint)t.X >= points.Length || (uint)t.Y >= points.Length || (uint)t.Z >= points.Length)
                    throw new InvalidDataException("Out-of-range mesh vertex");
            if (ValidateTree(tree, 0, 0) != nodeCount) throw new InvalidDataException("Unreachable mesh nodes");

            // Linux Rubikon loads both halves of each 32-byte BVH node with movaps.
            // Pin before aligning: moving the array later can undo that alignment.
            bool align = OperatingSystem.IsLinux();
            nodes = GC.AllocateUninitializedArray<byte>(checked(nodeCount * sizeof(Mesh.Node) + (align ? 15 : 0)), pinned: align);
            fixed (byte* p = nodes)
            {
                nodeOffset = align ? (int)((16 - ((nuint)p & 15)) & 15) : 0;
                tree.CopyTo(new Span<Mesh.Node>(p + nodeOffset, nodeCount));
            }

            // csgo/gameinfo.gi: Physics/BuildMeshWings = 1. The game regenerates
            // opposing vertices at load, even when the PHYS block has no m_Wings.
            wings = GC.AllocateUninitializedArray<Mesh.Triangle>(triangles.Length);
            fixed (Vector3* v = vertices)
            fixed (Mesh.Triangle* t = triangles, w = wings)
            {
                var input = new NativeArray(v, points.Length);
                var indices = new NativeArray(t, triangles.Length);
                var output = new NativeArray(w, wings.Length) { Count = 0 };
                byte ok = buildWings(&output, &input, &indices);
                if (output.Data != w || (output.Count != 0 && output.Count != triangles.Length))
                    throw new InvalidDataException("Unexpected mesh wing layout");
                // On a non-buildable mesh Rubikon clears the array and casts without wings.
                if (ok == 0 && output.Count == 0) wings = [];
                else if (ok == 0 || output.Count == 0) throw new InvalidDataException("Inconsistent mesh wing count");
            }
            foreach (var t in wings)
                if (t.X >= points.Length || t.Y >= points.Length || t.Z >= points.Length)
                    throw new InvalidDataException("Out-of-range adjacent vertex");
        }

        // Reject invalid workshop indices before passing anything to native code. Each subtree
        // is contiguous in preorder; rejecting overlapping subtrees also bounds traversal time.
        private int ValidateTree(ReadOnlySpan<Mesh.Node> tree, int index, int depth)
        {
            if ((uint)index >= tree.Length || depth > 128) throw new InvalidDataException("Invalid mesh tree");
            ref readonly var node = ref tree[index];
            if (node.Type == Mesh.NodeType.Leaf)
            {
                if ((long)node.TriangleOffset + node.ChildOffset > triangles.Length)
                    throw new InvalidDataException("Out-of-range triangle span");
                return index + 1;
            }
            var second = ValidateTree(tree, index + 1, depth + 1);
            if (second - index != node.ChildOffset) throw new InvalidDataException("Invalid mesh split");
            return ValidateTree(tree, second, depth + 1);
        }

        internal Hit Cast(Vector3 center, Vector3 delta, Vector3 half, float limit)
        {
            var hit = new Hit { Fraction = 1, Triangle = -1 };
            fixed (Vector3* transform = pose.Axes)
            fixed (Vector3* v = vertices)
            {
                if (nodeCount == 0)
                {
                    var hull = new HullData { Centroid = centroid, VertexCount = vertices.Length - 1, Vertices = v };
                    var shape = OperatingSystem.IsLinux() ? new Shape { LinuxScale = 1, LinuxHull = &hull }
                                                          : new Shape { Scale = 1, Hull = &hull };
                    hullCast(&shape, &hit, transform, &center, &delta, &half, limit);
                }
                else
                {
                    fixed (byte* n = nodes)
                    fixed (Mesh.Triangle* t = triangles, w = wings)
                    {
                        var mesh = new MeshData
                        {
                            Min = localMin, Max = localMax, Flags = flags, NodeCount = nodeCount, Nodes = (Mesh.Node*)(n + nodeOffset),
                            VertexCount = vertices.Length - 1, Vertices = v, TriangleCount = triangles.Length,
                            Triangles = t, WingCount = wings.Length, Wings = w,
                        };
                        var shape = OperatingSystem.IsLinux()
                            ? new Shape { LinuxMeshScale = Vector3.One, LinuxMesh = &mesh }
                            : new Shape { MeshScale = Vector3.One, Mesh = &mesh };
                        meshCast(&shape, &hit, transform, &center, &delta, &half, limit);
                    }
                }
            }
            return hit;
        }
    }
}
