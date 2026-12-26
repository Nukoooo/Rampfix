using System.Globalization;
using System.Numerics;
using ValvePak;
using ValveResourceFormat;
using ValveResourceFormat.ResourceTypes;

namespace RampFix.Sim;

internal static class Program
{
    private readonly record struct Report(string Id, string Name, string Geometry, Experiment Run);

    private static IEnumerable<(string Id, string Name, World Geometry)> ReadWorlds(string path, string selector)
    {
        string id = Directory.GetParent(path)!.Name;
        using var package = new Package();
        package.Read(path);
        if (!package.Entries!.TryGetValue("vpk", out var maps)) yield break;
        foreach (var entry in maps)
        {
            string file = entry.GetFullPath();
            if (!file.StartsWith("maps/", StringComparison.OrdinalIgnoreCase)) continue;
            string name = file["maps/".Length..^".vpk".Length];
            if (selector.Length == 0 ? !name.StartsWith("surf_", StringComparison.OrdinalIgnoreCase)
                : selector != "--all" && selector != id && !selector.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;

            using var map = new Package();
            map.SetFileName(file);
            map.Read(package.OpenEntryStream(entry));
            if (!map.Entries!.TryGetValue("vmdl_c", out var models)) continue;
            foreach (var model in models)
            {
                if (model.GetFileName() != "world_physics.vmdl_c") continue;
                using var stream = map.OpenEntryStream(model);
                using var resource = new Resource { FileName = model.GetFullPath() };
                resource.Read(stream);
                var physics = ((Model)resource.DataBlock!).GetEmbeddedPhys();
                if (physics == null)
                {
                    // Some skybox submaps contain a world_physics model with only DATA and RED2.
                    Console.Error.WriteLine($"{id}/{name}: no PHYS block, skipped");
                    continue;
                }
                if (physics.BindPose.Any(p => !p.IsIdentity))
                    throw new InvalidDataException($"{id}/{name}: unexpected non-world bind pose");
                yield return (id, name, new World(physics, ReadBrushes(map)));
            }
        }
    }

    // Maps can put the actual player clips in separate brush models. Restrict
    // this static replay to always-solid, unparented, rigid placements.
    private static IEnumerable<(PhysAggregateData Data, Physics.Placement Pose)> ReadBrushes(Package map)
    {
        if (!map.Entries!.TryGetValue("vents_c", out var lumps)) yield break;
        foreach (var lump in lumps)
        {
            if (lump.GetFileName() != "default_ents.vents_c") continue;
            using var entities = new Resource { FileName = lump.GetFullPath() };
            entities.Read(map.OpenEntryStream(lump));
            foreach (var e in ((EntityLump)entities.DataBlock!).GetEntities())
            {
                if (e.GetStringProperty("classname") != "func_brush" || e.GetInt32Property("Solidity") != 2
                    || e.GetBooleanProperty("StartDisabled") || e.GetBooleanProperty("ScriptedMovement")
                    || !string.IsNullOrEmpty(e.GetStringProperty("parentname"))
                    || e.GetVector3Property("scales", Vector3.One) != Vector3.One)
                    continue;

                var model = e.GetStringProperty("model");
                if (string.IsNullOrEmpty(model)) continue;
                var file = map.FindEntry(model.Replace('\\', '/') + "_c");
                if (file == null) continue;
                using var resource = new Resource { FileName = file.GetFullPath() };
                resource.Read(map.OpenEntryStream(file));
                var physics = ((Model)resource.DataBlock!).GetEmbeddedPhys();
                if (physics == null || physics.BindPose.Any(p => !p.IsIdentity)) continue;
                // Match the entity's quaternion pose. Using the render matrix directly
                // shifts grazing brush contacts by enough to add or lose a hit.
                var transform = EntityTransformHelper.ToRigidTransformationMatrix(e);
                var pose = Matrix4x4.CreateFromQuaternion(Quaternion.CreateFromRotationMatrix(transform));
                pose.Translation = transform.Translation;
                yield return (physics, new Physics.Placement(pose));
            }
        }
    }

    private static Report Measure((string Id, string Name, World Geometry) map)
    {
        var world = map.Geometry;
        var run = new Experiment();
        run.Run(world);
        return new(map.Id, map.Name,
            $"{world.Meshes},{world.WithWings},{world.Triangles},{world.Hulls},{world.SkippedShapes}," +
            $"{world.Edges.Count},{run.Started},{run.Qualified},{Csv(string.Join('|', world.Tags.Order()))},{world.Brushes}", run);
    }

    private static IEnumerable<string> Packages(string folder) =>
        Directory.EnumerateFiles(folder, "*.vpk")
            .Where(p => p.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase)
                        || ulong.TryParse(Path.GetFileNameWithoutExtension(p), out _));

    private static string Csv(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    public static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        bool trace = args.Length >= 3 && args[2] == "--trace";
        bool recording = args.Length >= 3 && args[2] == "--recording";
        if (trace || recording
                ? (trace ? args.Length < 7 : args.Length != 6) || !ulong.TryParse(args[3], out _)
                : args.Length is < 2 or > 4 || (args.Length == 2 && args[1] != "--controls"))
        {
            Console.Error.WriteLine("Usage: RampFix.Sim <depot-27459479> --controls | <depot-27459479> <workshop-730> <output-dir> [map-name | item-id | --all]");
            Console.Error.WriteLine("       RampFix.Sim <depot-27459479> <workshop-730> --trace <item-id> <map-name> <profile> <edge[:phase]> ...");
            Console.Error.WriteLine("       RampFix.Sim <depot-27459479> <workshop-730> --recording <item-id> <LOS-BOARDDEBUG.jsonl> <output-dir>");
            return 2;
        }
        Physics.Load(args[0]);
        RampFix.BindReplay();
        if (args[1] == "--controls")
        {
            Controls.Run();
            return 0;
        }

        if (trace || recording)
        {
            var folder = Path.Combine(args[1], args[3]);
            using var input = recording ? File.OpenText(args[4]) : null;
            string name = input == null ? args[4] : Recording.ReadHeader(input);
            if (Directory.Exists(folder))
                foreach (var path in Packages(folder))
                    foreach (var map in ReadWorlds(path, name))
                        if (map.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                            return input == null ? TickLog.Run(map.Geometry, args[5], args.AsSpan(6))
                                : RampFix.ReplayRecording(map.Geometry, input, args[5]);
            Console.Error.WriteLine($"No world physics for {args[3]}/{name}");
            return 1;
        }
        string selector = args.Length == 4 ? args[3] : "";
        var paths = Directory.EnumerateDirectories(args[1]).SelectMany(Packages).Order(StringComparer.Ordinal).ToArray();
        Directory.CreateDirectory(args[2]);
        using var maps = new StreamWriter(Path.Combine(args[2], "maps.csv"));
        using var results = new StreamWriter(Path.Combine(args[2], "results.csv"));
        using var cases = new StreamWriter(Path.Combine(args[2], "cases.csv"));
        maps.WriteLine("workshop,map,meshes,meshes_with_wings,triangles,hulls,skipped_shapes,edges,edges_started,edges_qualified,tags,brushes");
        results.WriteLine($"workshop,map,profile,surface,{Stats.Header}");
        cases.WriteLine($"workshop,map,{Experiment.DetailHeader}");
        int resources = 0;
        long trials = 0, before = 0, after = 0, recovered = 0, regressions = 0;
        Console.WriteLine($"{paths.Length} packages; selector: {(selector.Length == 0 ? "surf_*" : selector)}");
        var reports = paths.AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Min(6, Environment.ProcessorCount))
            .SelectMany(p => ReadWorlds(p, selector)).Select(Measure);
        foreach (var report in reports)
        {
            string prefix = $"{report.Id},{Csv(report.Name)}";
            maps.WriteLine($"{prefix},{report.Geometry}");
            foreach (var ((profile, surface), stats) in report.Run.Results)
            {
                results.WriteLine($"{prefix},{profile},{surface},{stats}");
                if (surface is not (Surface.Planar or Surface.Bend)) continue;
                trials += stats.Trials;
                before += stats.StockBad;
                after += stats.FixBad;
                recovered += stats.Recovered;
                regressions += stats.NewBad;
            }
            foreach (string row in report.Run.Cases) cases.WriteLine($"{prefix},{row}");
            resources++;
            if (resources % 50 == 0 || selector.Length > 0 && selector != "--all")
                Console.WriteLine($"{resources} resources through {report.Name}: {trials} qualified pairs");
        }
        Console.WriteLine($"{resources} worlds; continuous: {trials}, stock: {before}, RampFix: {after}, recovered: {recovered}, new: {regressions}");
        return trials > 0 ? 0 : 1;
    }
}
