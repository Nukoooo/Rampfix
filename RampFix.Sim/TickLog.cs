using System.Numerics;

namespace RampFix.Sim;

// A detail row in cases.csv identifies the item, map, profile and directed edge.
// An optional phase changes only where within tick 3 the reference crosses it.
internal sealed class TickLog(int edge, Course course)
{
    private string prefix = "";
    private static string V(Vector3 v) => $"{v.X:R},{v.Y:R},{v.Z:R}";
    private string Velocity(Vector3 v) => $"{V(v)},{Vector3.Dot(v, course.Edge.Along):R},{v.Length():R}";

    internal void Begin(int frame, bool enabled, in Body body, Vector3 previous)
    {
        prefix = $"{edge},{course.Profile.Name},{course.Profile.Phase:R},{course.Surface},{(enabled ? "fix" : "stock")},{frame + 1}";
        State("input", body, previous);
    }

    // Position at contact, incoming velocity, raw normal and both fractions.
    internal void Cast(in Body body, Vector3 end, Physics.Hit hit, float travel)
    {
        var point = hit.EndPosition(body.Origin, end);
        Console.WriteLine($"{prefix},{(hit.DidHit ? "hit" : "clear")},{V(point)},{Velocity(body.Velocity)},{V(hit.Normal)}," +
                          $"{hit.Fraction:R},{travel:R},{hit.Triangle},{hit.StartSolid},,");
    }

    // On movement states the normal is RampFix's cached plane, not a new hit.
    internal void State(string action, in Body body, Vector3 previous, int extra = 0) =>
        Console.WriteLine($"{prefix},{action},{V(body.Origin)},{Velocity(body.Velocity)},{V(previous)},,,,,{body.Grounded},{extra}");

    internal static int Run(World world, string profileName, ReadOnlySpan<string> samples)
    {
        Console.WriteLine("edge,profile,phase,surface,variant,tick,event,x,y,z,vx,vy,vz,along,speed,nx,ny,nz,fraction,travel,triangle,start_solid,grounded,extra_traces");
        bool any = false;
        foreach (string sample in samples)
        {
            int colon = sample.IndexOf(':');
            var index = colon < 0 ? sample.AsSpan() : sample.AsSpan(0, colon);
            if (!int.TryParse(index, out int edge) || (uint)edge >= world.Edges.Count)
            {
                Console.Error.WriteLine($"Invalid directed edge: {sample}");
                return 2;
            }
            var profile = profileName == "spread" ? Experiment.Distributed(edge)
                : Array.Find(Experiment.Profiles, p => p.Name == profileName);
            if (profile.Name == null)
            {
                Console.Error.WriteLine($"Unknown profile: {profileName}");
                return 2;
            }
            if (colon >= 0)
            {
                if (!float.TryParse(sample.AsSpan(colon + 1), out float phase) || !(phase is >= 0 and <= 1))
                {
                    Console.Error.WriteLine($"Expected <edge>:<phase in [0,1]>, got {sample}");
                    return 2;
                }
                profile = profile with { Phase = phase };
            }
            if (!Course.TryCreate(world, world.Edges[edge], profile, out var course))
            {
                Console.Error.WriteLine($"{sample}: no valid supported start");
                continue;
            }
            Experiment.Compare(world, course, new TickLog(edge, course));
            any = true;
        }
        return any ? 0 : 1;
    }
}
