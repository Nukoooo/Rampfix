using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RampFix.Sim;
using Sharp.Shared.Types;
using Vector = Sharp.Shared.Types.Vector;

namespace RampFix;

// This partial is compiled only by the offline executable. Engine bindings stop
// at the same hull-trace boundary as the plugin; no plugin or game is installed.
public partial class RampFix
{
    [ThreadStatic] private static World? replayWorld;
    [ThreadStatic] private static Box replayBox;
    [ThreadStatic] private static int extraTraces;

    internal static unsafe void BindReplay() => TraceShape = &ReplayTrace;

    private static Vector Vec(Vector3 v) => Unsafe.BitCast<Vector3, Vector>(v);
    private static Vector3 Vec3(Vector v) => Unsafe.BitCast<Vector, Vector3>(v);

    [UnmanagedCallersOnly]
    private static unsafe bool ReplayTrace(nint query, TraceShapeRay* ray, Vector* start, Vector* end,
                                           CTraceFilter* filter, CGameTrace* trace)
    {
        extraTraces++;
        var from = Vec3(*start);
        var to = Vec3(*end);
        var hit = replayWorld!.Sweep(from, to, replayBox);
        *trace = default;
        trace->StartPosition = *start;
        trace->EndPosition = Vec(hit.EndPosition(from, to));
        trace->PlaneNormal = Vec(hit.Normal);
        trace->Fraction = hit.Fraction;
        trace->StartInSolid = hit.StartSolid;
        return hit.DidHit;
    }

    internal static unsafe Outcome Replay(World world, in Course course, bool enabled, TickLog? log)
    {
        var profile = course.Profile;
        var box = Box.Player(profile.Duck);
        replayWorld = world;
        replayBox = box;
        extraTraces = 0;
        RampMove move = default;
        MoveData mv = default;
        var ray = CreatePlayerHullRay(profile.Duck);
        var storage = stackalloc byte[sizeof(CGameTrace) + TracePadding];
        var probe = AlignTrace(storage);
        var body = new Body(course.Start, course.Velocity);
        var result = new Outcome { MinAlong = profile.Speed };
        for (int frame = 0; frame < Course.Frames; frame++)
        {
            int priorTraces = extraTraces;
            var start = body.Origin;
            if (enabled) BeginMovement(ref move, 1, Vec(body.Origin));
            var deferred = Stock.Air(ref body, course.Wish, profile.AirAccel);
            log?.Begin(frame, enabled, body, Vec3(move.Previous));
            Prediction prediction = default;
            if (enabled)
            {
                mv.AbsOrigin = Vec(body.Origin);
                mv.Velocity = Vec(body.Velocity);
                move.DidTpm = true;
                prediction = PreTryPlayerMove(ref move, &mv, null, null, Stock.Dt, &ray, null);
                if (prediction.Repaired && log != null)
                    log.State("prediction", new Body(Vec3(prediction.End), Vec3(prediction.Velocity)), Vec3(move.Previous));
            }

            Stock.Move(world, box, ref body, profile.Precision, ref deferred, log);
            log?.State("moved", body, Vec3(move.Previous));
            if (enabled)
            {
                mv.AbsOrigin = Vec(body.Origin);
                mv.Velocity = Vec(body.Velocity);
                if (FinishTryPlayerMove(ref move, &mv, prediction, &ray, null))
                {
                    result.Overrides++;
                    body.Origin = Vec3(mv.AbsOrigin);
                    body.Velocity = Vec3(mv.Velocity);
                    log?.State("override", body, Vec3(move.Previous));
                }
            }
            body.Velocity += deferred;
            if (enabled && body.Velocity.Z <= -64 && IsSlope(move.Previous)
                && HitDifferentGround(mv.AbsOrigin, move.Previous, &ray, null, probe)
                && HasRampSupport(ref move, &ray, null, probe))
            {
                AdjustGroundOrigin(&mv, move.Previous, &ray, null, probe);
                var before = body.Origin;
                body.Origin = Vec3(mv.AbsOrigin);
                if (!body.Origin.Equals(before))
                {
                    result.Nudges++;
                    log?.State("nudge", body, Vec3(move.Previous));
                }
            }
            Stock.Categorize(world, box, ref body);
            if (enabled) EndMovement(ref move, Vec(body.Origin));
            result.PeakExtra = Math.Max(result.PeakExtra, extraTraces - priorTraces);
            log?.State("end", body, Vec3(move.Previous), extraTraces - priorTraces);
            if (!float.IsFinite(body.Origin.LengthSquared()) || !float.IsFinite(body.Velocity.LengthSquared()))
                throw new InvalidDataException("Non-finite movement result");
            result.Frames++;
            result.MinAlong = MathF.Min(result.MinAlong, Vector3.Dot(body.Velocity, course.Edge.Along));
            result.Grounded = body.Grounded;
            result.Solid = world.Sweep(body.Origin, body.Origin, box).StartSolid;
            result.WallChord |= course.CrossesBarrier(world, box, start, body.Origin);
            if (result.Grounded || result.Solid || body.Velocity == default) break;
        }
        result.End = body.Origin;
        result.Speed = body.Velocity.Length();
        result.Traces = body.Traces;
        result.ExtraTraces = extraTraces;
        replayWorld = null;
        return result;
    }
}
