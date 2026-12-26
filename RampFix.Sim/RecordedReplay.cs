using System.Numerics;
using RampFix.Sim;
using Sharp.Shared.Types;

namespace RampFix;

public partial class RampFix
{
    // Conditional TPM replay, not a fresh run of the player's commands. Start at
    // each recorded solver input so that custom air acceleration, yaw, gravity and
    // sub-tick scheduling are already accounted for. Use the real native return for
    // the hook decision. MoveEnd is the observed post-hook state, NOT the baseline.
    internal static unsafe int ReplayRecording(World world, TextReader input, string output)
    {
        Directory.CreateDirectory(output);
        using var slices = new StreamWriter(Path.Combine(output, "moves.csv"));
        using var casts = new StreamWriter(Path.Combine(output, "queries.csv"));
        slices.WriteLine("tick,move,solver,start_time,dt,ducked,grounded,hits,first_fraction,nx,ny,nz," +
            "x,y,z,vx,vy,vz,in_speed,native_x,native_y,native_z,native_vx,native_vy,native_vz,native_speed," +
            "committed_x,committed_y,committed_z,committed_vx,committed_vy,committed_vz,committed_speed," +
            "model_pos_error,model_velocity_error,model_speed,support,candidate,applied,plugin_traces," +
            "fix_x,fix_y,fix_z,fix_vx,fix_vy,fix_vz,fix_speed,previous_nx,previous_ny,previous_nz,next_nx,next_ny,next_nz," +
            "predicted_x,predicted_y,predicted_z,predicted_vx,predicted_vy,predicted_vz");
        casts.WriteLine("move,solver,source,query,start_x,start_y,start_z,to_x,to_y,to_z,fraction,nx,ny,nz,start_solid,triangle,solver_fraction");
        static string V(Vector3 v) => $"{v.X:R},{v.Y:R},{v.Z:R}";
        int total = 0, replayed = 0, overrides = 0;
        RampMove move = default;
        var queries = world.Queries = [];
        Span<float> solverFractions = stackalloc float[4];
        replayWorld = world;
        try
        {
            foreach (var sample in Recording.Slices(input))
            {
                total++;
                if (!sample.Eligible)
                {
                    move = default;
                    continue;
                }
                replayed++;
                replayBox = Box.Player(sample.Ducked);
                queries.Clear();
                var model = new Body(sample.Start, sample.Incoming);
                Vector3 deferred = default;
                Stock.Move(world, replayBox, ref model, false, ref deferred, null, sample.Dt, solverFractions);
                int modelTraces = queries.Count;

                BeginMovement(ref move, sample.Pawn, Vec(sample.Origin));
                move.DidTpm = true;
                MoveData mv = default;
                mv.AbsOrigin = Vec(sample.Start);
                mv.Velocity = Vec(sample.Incoming);
                var ray = CreatePlayerHullRay(sample.Ducked);
                var prediction = PreTryPlayerMove(ref move, &mv, null, null, sample.Dt, &ray, null);
                mv.AbsOrigin = Vec(sample.NativeEnd);
                mv.Velocity = Vec(sample.NativeVelocity);
                bool applied = FinishTryPlayerMove(ref move, &mv, prediction, &ray, null);
                if (applied) overrides++;
                EndMovement(ref move, Vec(sample.End));

                var fixedVelocity = Vec3(mv.Velocity);
                slices.WriteLine($"{sample.Tick},{sample.Move},{sample.Solver},{sample.Time:R},{sample.Dt:R},{sample.Ducked}," +
                    $"{sample.Grounded},{sample.NativeHits},{sample.Fraction:R},{V(sample.Normal)},{V(sample.Start)}," +
                    $"{V(sample.Incoming)},{sample.Incoming.Length():R},{V(sample.NativeEnd)},{V(sample.NativeVelocity)},{sample.NativeVelocity.Length():R}," +
                    $"{V(sample.End)},{V(sample.Velocity)},{sample.Velocity.Length():R}," +
                    $"{Vector3.Distance(model.Origin, sample.NativeEnd):R},{Vector3.Distance(model.Velocity, sample.NativeVelocity):R}," +
                    $"{model.Velocity.Length():R},{move.Result},{prediction.Repaired},{applied},{queries.Count - modelTraces}," +
                    $"{V(Vec3(mv.AbsOrigin))},{V(fixedVelocity)},{fixedVelocity.Length():R},{V(Vec3(move.Previous))}," +
                    $"{V(Vec3(move.Next))},{V(Vec3(prediction.End))},{V(Vec3(prediction.Velocity))}");
                for (int i = 0; i < queries.Count; i++)
                {
                    var (from, to, hit) = queries[i];
                    bool stock = i < modelTraces;
                    casts.WriteLine($"{sample.Move},{sample.Solver},{(stock ? "model" : "plugin")},{(stock ? i : i - modelTraces) + 1}," +
                        $"{V(from)},{V(to)},{hit.Fraction:R},{V(hit.Normal)},{hit.StartSolid},{hit.Triangle}," +
                        $"{(stock ? solverFractions[i] : hit.Fraction):R}");
                }
            }
        }
        finally
        {
            world.Queries = null;
            replayWorld = null;
        }
        Console.WriteLine($"{total} slices, {replayed} unambiguous airborne replays, {overrides} local TPM overrides");
        return replayed > 0 ? 0 : 1;
    }
}
