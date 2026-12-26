using System.Numerics;
using System.Text.Json;

namespace RampFix.Sim;

// LOS-BOARDDEBUG v34: one command may contain several movement slices, and
// multiple tentative ground solvers can belong to one slice. Never key by tick.
internal struct Recording
{
    internal int Move, Tick, Solver, NativeHits;
    internal uint Pawn;
    internal bool Eligible, Ducked, Grounded;
    internal float Time, Dt, Fraction;
    internal Vector3 Origin, Start, Incoming, NativeEnd, NativeVelocity, End, Velocity, Normal;

    internal static string ReadHeader(TextReader reader)
    {
        using var doc = JsonDocument.Parse(reader.ReadLine() ?? throw new InvalidDataException("Empty recording"));
        var header = doc.RootElement.GetProperty("data");
        if (header.GetProperty("format").GetString() != "LOS-BOARDDEBUG" || header.GetProperty("version").GetInt32() != 34)
            throw new InvalidDataException("Expected LOS-BOARDDEBUG v34");
        return header.GetProperty("map").GetString() ?? throw new InvalidDataException("Missing map name");
    }

    private static Vector3 Vector(JsonElement data, string key)
    {
        var p = data.GetProperty(key);
        return new(p.GetProperty("x").GetSingle(), p.GetProperty("y").GetSingle(), p.GetProperty("z").GetSingle());
    }

    internal static IEnumerable<Recording> Slices(TextReader reader)
    {
        int seq = 0, moves = 0;
        bool active = false, solving = false;
        Recording slice = default;
        while (reader.ReadLine() is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("event", out var kind) && kind.ValueEquals("summary"))
            {
                if (active || solving || !root.GetProperty("fault").ValueEquals("None") || root.GetProperty("incompleteSolver").GetBoolean()
                    || root.GetProperty("records").GetInt32() != seq || root.GetProperty("moves").GetInt32() != moves)
                    throw new InvalidDataException("Incomplete recording or recorder fault");
                yield break;
            }
            if (root.GetProperty("seq").GetInt32() != ++seq) throw new InvalidDataException($"Sequence gap at {seq}");
            var d = root.GetProperty("data");
            int move = d.GetProperty("move").GetInt32();
            switch (d.GetProperty("kind").GetString())
            {
                case "MoveBegin":
                    if (active) throw new InvalidDataException($"Overlapping move at {seq}");
                    active = true;
                    var begin = d.GetProperty("movement");
                    slice = new Recording
                    {
                        Move = move, Tick = d.GetProperty("tick").GetInt32(), Pawn = d.GetProperty("pawn").GetUInt32(),
                        Time = d.GetProperty("simulationTime").GetSingle() - d.GetProperty("dt").GetSingle(),
                        Origin = Vector(d, "origin"), Fraction = 1,
                        Eligible = begin.GetProperty("alive").GetBoolean() && !begin.GetProperty("onGround").GetBoolean()
                            && begin.GetProperty("moveType").ValueEquals("Walk")
                    };
                    break;
                case "SolverBegin":
                    if (!active || solving || slice.Move != move) throw new InvalidDataException($"Unpaired solver at {seq}");
                    solving = true;
                    slice.Eligible &= slice.Solver == 0 && !d.GetProperty("ambiguous").GetBoolean()
                        && d.GetProperty("arg3").GetInt64() == 0 && d.GetProperty("arg4").GetInt64() == 0;
                    slice.Solver = d.GetProperty("solver").GetInt32();
                    slice.Start = Vector(d, "origin");
                    slice.Incoming = Vector(d, "velocity");
                    slice.Dt = d.GetProperty("frameTime").GetSingle();
                    break;
                case "ContactResult" when slice.Eligible && solving:
                    if (slice.Solver != d.GetProperty("solver").GetInt32()) throw new InvalidDataException($"Unpaired contact at {seq}");
                    var trace = d.GetProperty("edgeNativeTrace");
                    var height = Vector(trace, "hullMaxs").Z;
                    slice.Eligible &= trace.GetProperty("hullValid").GetBoolean() && height is 54 or 72;
                    if (slice.NativeHits++ == 0)
                    {
                        slice.Ducked = height == 54;
                        slice.Normal = Vector(d, "normal");
                        slice.Fraction = trace.GetProperty("fraction").GetSingle();
                    }
                    break;
                case "SolverEnd":
                    if (!solving || slice.Solver != d.GetProperty("solver").GetInt32() || slice.Move != move)
                        throw new InvalidDataException($"Mismatched solver at {seq}");
                    solving = false;
                    slice.NativeEnd = Vector(d, "origin");
                    slice.NativeVelocity = Vector(d, "velocity");
                    break;
                case "MoveEnd":
                    if (!active || solving || slice.Move != move) throw new InvalidDataException($"Mismatched move at {seq}");
                    active = false;
                    moves++;
                    slice.Eligible &= slice.Solver != 0 && slice.Dt > 0 && slice.Incoming != default;
                    slice.End = Vector(d, "origin");
                    slice.Velocity = Vector(d, "velocity");
                    var end = d.GetProperty("movement");
                    slice.Grounded = end.GetProperty("onGround").GetBoolean();
                    if (slice.NativeHits == 0) slice.Ducked = end.GetProperty("duck").GetProperty("ducked").GetBoolean();
                    yield return slice;
                    break;
            }
        }
        throw new InvalidDataException("Recording missing summary");
    }
}
