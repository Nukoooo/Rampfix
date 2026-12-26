using System.Numerics;

namespace RampFix.Sim;

internal readonly record struct Profile(string Name, int Speed, float AirAccel, bool Duck, bool Precision, float Phase);

internal struct Body(Vector3 origin, Vector3 velocity)
{
    internal Vector3 Origin = origin, Velocity = velocity;
    internal float CarryZ, Friction = 1;
    internal int Traces;
    internal bool Grounded;
}

// Windows server.dll 27459479, airborne WALK with no base velocity, water, jump or other players.
internal static class Stock
{
    internal const float Dt = 1f / 64;
    private const float Skin = 1f / 32;

    private static float Dot(Vector3 a, Vector3 b) => a.X * b.X + (a.Y * b.Y + a.Z * b.Z);
    private static Vector3 Clip(Vector3 v, Vector3 n) => v + n * (MathF.Max(-Dot(v, n), 0) + Skin);

    // Source1AirMove (0xAE0940) splits both acceleration and gravity around TPM.
    internal static Vector3 Air(ref Body body, Vector3 wish, float accel)
    {
        float add = MathF.Max(0, 30 - Dot(wish, body.Velocity));
        float half = 250 * accel * body.Friction * Dt * 0.5f;
        body.Velocity += wish * MathF.Min(add, half);
        body.Velocity.Z -= 800 * Dt * 0.5f;
        var deferred = wish * Math.Clamp(add - half, 0, half);
        deferred.Z = -800 * Dt * 0.5f;
        return deferred;
    }

    // TryPlayerMove (0xAE42E0). In particular the first tiny hit, second sweep
    // separation, and per-bump Z carry are NOT the RampFix prediction rules.
    internal static void Move(World world, Box box, ref Body body, bool precision, ref Vector3 deferred, TickLog? log,
                              float interval = Dt, Span<float> solverFractions = default)
    {
        var primal = body.Velocity;
        var incident = primal;
        float initialSpeed = MathF.Max(1, MathF.Sqrt(Dot(primal, primal)));
        float remaining = interval, moved = 0;
        Span<Vector3> planes = stackalloc Vector3[4];
        int count = 0;
        for (int bump = 0; bump < 4; bump++)
        {
            var v = body.Velocity;
            float speed = MathF.Sqrt(Dot(v, v));
            if (speed == 0) break;
            var delta = v * remaining;
            var end = body.Origin + delta;
            if (precision && remaining != 0)
            {
                const float bias = 196608;
                float rounded = (delta.Z + bias) - bias;
                float wanted = delta.Z + body.CarryZ;
                end.Z = ((wanted - rounded) + (rounded + bias) + body.Origin.Z) - bias;
                body.CarryZ = wanted - (end.Z - body.Origin.Z);
            }
            if (count == 1) end += planes[0] * Skin;
            var hit = world.Sweep(body.Origin, end, box);
            body.Traces++;
            float fraction = hit.Fraction;
            float length = speed * remaining;
            if (moved == 0 && fraction < 1 && length >= Skin && fraction * length < Skin)
                fraction = 0;
            if (!solverFractions.IsEmpty) solverFractions[bump] = fraction;
            log?.Cast(body, end, hit, fraction);
            if (fraction * initialSpeed > Skin)
            {
                body.Origin = hit.EndPosition(body.Origin, end);
                incident = v;
                count = 0;
            }
            moved += fraction;
            if (fraction == 1) break;
            remaining -= remaining * fraction;
            if (v.Z < 0 && hit.Normal.Z >= 0.7f && !hit.StartSolid && v.X * v.X + v.Y * v.Y < 1)
                goto stop;

            planes[count++] = hit.Normal;
            if (count == 1)
            {
                body.Velocity = incident = Clip(incident, hit.Normal);
                continue;
            }

            bool accepted = false;
            for (int i = 0; i < count; i++)
            {
                body.Velocity = Clip(incident, planes[i]);
                int j = 0;
                for (; j < count; j++)
                    if (i != j && Dot(body.Velocity, planes[j]) < 0) break;
                if (j == count) { accepted = true; break; }
            }
            if (!accepted)
            {
                if (count != 2) goto stop;
                var crease = Vector3.Cross(planes[0], planes[1]);
                float lengthSq = Dot(crease, crease);
                if (lengthSq == 0) goto stop;
                crease *= 1 / MathF.Sqrt(lengthSq);
                body.Velocity = crease * Dot(body.Velocity, crease);
            }
            if (Dot(body.Velocity, primal) <= 0) goto stop;
        }
        if (moved != 0 || count == 0) return;
    stop:
        body.Velocity = deferred = default;
    }

    // CategorizePosition (0xAB8600) starts 4 units higher with a shortened box;
    // TryTouchGroundInQuadrants (0xAE3290) then uses four full-height corners.
    internal static void Categorize(World world, Box box, ref Body body)
    {
        body.Friction = 1;
        if (body.Velocity.Z > 140) return;
        var p = body.Origin;
        var end = p - 2 * Vector3.UnitZ;
        var shrink = Vector3.UnitZ * 2;
        var hit = world.Sweep(p + 4 * Vector3.UnitZ, end, new(box.Center - shrink, box.Half - shrink));
        body.Traces++;
        if (!hit.DidHit || hit.StartSolid || hit.Normal.Z < 0.7f)
        {
            foreach (var quadrant in (ReadOnlySpan<Vector2>)[new(-8, -8), new(8, 8), new(-8, 8), new(8, -8)])
            {
                hit = world.Sweep(p, end, new(new(quadrant, box.Center.Z), new(8, 8, box.Half.Z)));
                body.Traces++;
                if (hit.DidHit && hit.Normal.Z >= 0.7f) break;
            }
        }
        body.Grounded = hit.DidHit && !hit.StartSolid && hit.Normal.Z >= 0.7f;
        if (body.Grounded) body.Velocity.Z = 0;
        else if (body.Velocity.Z > 0) body.Friction = 0.25f;
    }
}
