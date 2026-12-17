using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Sharp.Shared;
using Sharp.Shared.Enums;
using Sharp.Shared.HookParams;
using Sharp.Shared.Hooks;
using Sharp.Shared.Listeners;
using Sharp.Shared.Managers;
using Sharp.Shared.Types;
using Sharp.Shared.Units;

[assembly: DisableRuntimeMarshalling]

namespace RampFix;

public class RampFix : IModSharpModule, IGameListener
{
    string IModSharpModule.DisplayName   => "RampFix";
    string IModSharpModule.DisplayAuthor => "zer0.k, ported by Nukoooo";

    private readonly IDetourHook      _tryPlayerMoveHook;
    private readonly IDetourHook      _categorizePositionHook;
    private readonly ILogger<RampFix> _logger;

    private static unsafe delegate* unmanaged<nint, MoveData*, Vector*, CGameTrace*, bool*, void>
        CCSPlayer_MovementService_TryPlayerMoveOriginal;
    private static unsafe delegate* unmanaged<nint, MoveData*, bool, void> CCSPlayer_MovementService_CategorizePositionOrigin;

    private static unsafe delegate* unmanaged<IntPtr, TraceShapeRay*, Vector*, Vector*,
        CTraceFilter*, CGameTrace*, bool> TraceShape;

    private static nint g_pPhysicsQuery = 0;

    private readonly IGameData    _gameData;
    private readonly IHookManager _hookManager;

    private static IModSharp _modSharp;

    private static nint CTraceFilterPlayerMovementCS_vtable;

    private static int CPlayerPawnComponent_ChainEntityOffset;
    private static int CBaseEntity_m_lifestateOffset;
    private static int CBaseEntity_m_MoveTypeOffset;
    private static int CBaseEntity_m_hGroundEntityOffset;
    private static int CBaseEntity_m_pCollisionOffset;
    private static int CCollisionProperty_m_collisionAttributeOffset;
    private static int VPhysicsCollisionAttribute_t_m_nInteractsWithOffset;
    private static int VPhysicsCollisionAttribute_t_m_nHierarchyIdOffset;
    private static int CBasePlayerPawn_m_hControllerOffset;
    private static int CCSPlayer_MovementServices_m_bDuckedOffset;

    private const  int  CGlobalVars_FrametimeOffset = 0x34;
    private static nint g_pGlobalVars               = 0;

    public RampFix(
        ISharedSystem  sharedSystem,
        string         dllPath,
        string         sharpPath,
        Version        version,
        IConfiguration configuration,
        bool           hotReload)
    {
        var factory = sharedSystem.GetLoggerFactory();
        _logger = factory.CreateLogger<RampFix>();

        _hookManager = sharedSystem.GetHookManager();

        _modSharp = sharedSystem.GetModSharp();
        _gameData = _modSharp.GetGameData();

        CTraceFilterPlayerMovementCS_vtable = sharedSystem.GetLibraryModuleManager()
                                                          .Server
                                                          .GetVirtualTableByName("CTraceFilterPlayerMovementCS");

        _tryPlayerMoveHook      = _hookManager.CreateDetourHook();
        _categorizePositionHook = _hookManager.CreateDetourHook();

        var schemaManager = sharedSystem.GetSchemaManager();

        CPlayerPawnComponent_ChainEntityOffset = schemaManager.GetNetVarOffset("CPlayerPawnComponent", "__m_pChainEntity");
        CBaseEntity_m_lifestateOffset          = schemaManager.GetNetVarOffset("CBaseEntity", "m_lifeState");
        CBaseEntity_m_MoveTypeOffset           = schemaManager.GetNetVarOffset("CBaseEntity", "m_MoveType");
        CBaseEntity_m_hGroundEntityOffset      = schemaManager.GetNetVarOffset("CBaseEntity", "m_hGroundEntity");
        CBaseEntity_m_pCollisionOffset         = schemaManager.GetNetVarOffset("CBaseEntity", "m_pCollision");
        CBasePlayerPawn_m_hControllerOffset    = schemaManager.GetNetVarOffset("CBasePlayerPawn", "m_hController");

        CCollisionProperty_m_collisionAttributeOffset
            = schemaManager.GetNetVarOffset("CCollisionProperty", "m_collisionAttribute");

        VPhysicsCollisionAttribute_t_m_nInteractsWithOffset
            = schemaManager.GetNetVarOffset("VPhysicsCollisionAttribute_t", "m_nInteractsWith");

        VPhysicsCollisionAttribute_t_m_nHierarchyIdOffset
            = schemaManager.GetNetVarOffset("VPhysicsCollisionAttribute_t", "m_nHierarchyId");

        CCSPlayer_MovementServices_m_bDuckedOffset
            = schemaManager.GetNetVarOffset("CCSPlayer_MovementServices", "m_bDucked");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe nint CPlayerPawnComponent_GetOuter(nint component)
        => *(nint*) (component + CPlayerPawnComponent_ChainEntityOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool CCSPlayer_MovementServices_IsDucked(nint service)
        => *(bool*) (service + CCSPlayer_MovementServices_m_bDuckedOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe byte CBasePlayerPawn_GetPlayerSlot(nint pawn)
    {
        var handle = *(uint*) (pawn + CBasePlayerPawn_m_hControllerOffset);

        if (handle == uint.MaxValue)
            return byte.MaxValue;

        return (byte) ((handle & 0x7FFF) - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool CBaseEntity_IsAlive(nint entity)
        => *(LifeState*) (entity + CBaseEntity_m_lifestateOffset) == LifeState.Alive;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe MoveType CBaseEntity_GetMovetype(nint entity)
        => *(MoveType*) (entity + CBaseEntity_m_MoveTypeOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool CBaseEntity_IsOnGround(nint entity)
        => *(uint*) (entity + CBaseEntity_m_hGroundEntityOffset) != uint.MaxValue;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe nint CBaseEntity_GetCollisionAttribute(nint entity)
        => *(nint*) (entity + CBaseEntity_m_pCollisionOffset) + CCollisionProperty_m_collisionAttributeOffset;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe uint CBaseEntity_GetRefHandle(nint entity)
    {
        var identity = *(nint*) (entity + 0x10);

        if (identity == nint.Zero)
            return uint.MaxValue;

        var handle = *(uint*) (identity + 0x10);
        var flags  = *(uint*) (identity + 0x30);

        var lo     = handle != 0xFFFFFFFF ? handle & 0x7FFF : 0x7FFF;
        var hi     = (handle >> 15) - (flags & 0x1) << 15;
        var result = lo | hi;

        return result;
    }

    public unsafe bool Init()
    {
        _gameData.Register("rampfix.games");

        if (!_modSharp.GetGameData().GetAddress("CGamePhysicsQueryInterface::TraceShape", out var address))
        {
            _logger.LogInformation("Failed to get address for CGamePhysicsQueryInterface::TraceShape");

            return false;
        }

        TraceShape = (delegate* unmanaged<IntPtr, TraceShapeRay*, Vector*, Vector*, CTraceFilter*,
            CGameTrace*, bool>) address;

        if (!_modSharp.GetGameData().GetAddress("g_pPhysicsQuery", out address))
        {
            _logger.LogInformation("Failed to get address for g_pPhysicsQuery");

            return false;
        }

        g_pPhysicsQuery = address;

        _tryPlayerMoveHook.Prepare("CCSPlayer_MovementService::TryPlayerMove",
                                   (nint) (delegate* unmanaged<nint, MoveData*, Vector*, CGameTrace*, bool*, void>)
                                   (&hk_CCSPlayer_MovementService_TryPlayerMove));

        _categorizePositionHook.Prepare("CCSPlayer_MovementService::CategorizePosition",
                                        (nint) (delegate* unmanaged<nint, MoveData*, bool, void>)
                                        (&hk_CCSPlayer_MovementService_CategorizePosition));

        if (_tryPlayerMoveHook.Install())
        {
            CCSPlayer_MovementService_TryPlayerMoveOriginal
                = (delegate* unmanaged<nint, MoveData*, Vector*, CGameTrace*, bool*, void>) _tryPlayerMoveHook.Trampoline;
        }

        if (_categorizePositionHook.Install())
        {
            CCSPlayer_MovementService_CategorizePositionOrigin
                = (delegate* unmanaged<nint, MoveData*, bool, void>) _categorizePositionHook.Trampoline;

            _hookManager.PlayerProcessMovePre.InstallForward(OnPreProcessMovement);
            _hookManager.PlayerProcessMovePost.InstallForward(OnPostProcessMovement);

            _modSharp.InstallGameListener(this);

            return true;
        }

        return false;
    }

    // Native hull traces can write aligned SIMD data. A CGameTrace local
    // can be only 8-byte aligned, so reserve room to round up on the stack.
    private const int TracePadding = 16 - 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe CGameTrace* AlignTrace(byte* storage)
        => (CGameTrace*) (((nuint) storage + TracePadding) & ~(nuint) TracePadding);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void TracePlayerBBox(Vector*        start,
                                               Vector*        end,
                                               TraceShapeRay* ray,
                                               CTraceFilter*  filter,
                                               CGameTrace*    trace)
    {
        TraceShape(g_pPhysicsQuery, ray, start, end, filter, trace);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TraceShapeRay CreatePlayerHullRay(nint service)
        => new (new TraceShapeHull
        {
            Mins = new (-16, -16, 0),
            Maxs = new (16, 16, CCSPlayer_MovementServices_IsDucked(service) ? 54.0f : 72.0f),
        });

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void InitPlayerMovementFilter(CTraceFilter* filter, nint pawn, bool iterateEntities)
    {
        var collisionAttribute = CBaseEntity_GetCollisionAttribute(pawn);

        *filter = default;

        filter->QueryAttribute = RnQueryShapeAttr.PlayerMovement(
            *(InteractionLayers*) (collisionAttribute + VPhysicsCollisionAttribute_t_m_nInteractsWithOffset));

        filter->QueryAttribute.m_nEntityIdsToIgnore[0] = CBaseEntity_GetRefHandle(pawn);
        filter->QueryAttribute.m_nHierarchyIds[0]
            = *(ushort*) (collisionAttribute + VPhysicsCollisionAttribute_t_m_nHierarchyIdOffset);

        filter->Vtable             = (CTraceFilterVirtualTableDescriptor*) CTraceFilterPlayerMovementCS_vtable;
        filter->m_bIterateEntities = iterateEntities;
    }

    public void OnServerInit()
    {
        Array.Clear(Moves);
        g_pGlobalVars = _modSharp.GetGlobals().GetAbsPtr();
    }

    public void OnGamePreShutdown()
    {
        g_pGlobalVars = 0;
    }

    public void Shutdown()
    {
        try
        {
            _hookManager.PlayerProcessMovePre.RemoveForward(OnPreProcessMovement);
        }
        catch (Exception)
        {
            // ignored
        }

        try
        {
            _hookManager.PlayerProcessMovePost.RemoveForward(OnPostProcessMovement);
        }
        catch (Exception)
        {
            // ignored
        }

        _tryPlayerMoveHook.Uninstall();
        _categorizePositionHook.Uninstall();

        _tryPlayerMoveHook.Dispose();
        _categorizePositionHook.Dispose();

        _modSharp.RemoveGameListener(this);
    }

    private static readonly RampMove[] Moves = new RampMove[PlayerSlot.MaxPlayerCount];

    private const float RAMP_BUG_THRESHOLD = 0.98f;

    private const float GROUND_PLANE_Z = 0.7f;
    private const float STRAIGHT_WALL_Z = 0.03125f;

    private const float RAMP_BUG_VELOCITY_THRESHOLD = 0.95f;
    private const float RAMP_PIERCE_DISTANCE        = 0.15f;
    private const int   RAMP_PIERCE_STEPS           = 10;
    private const float NEW_RAMP_THRESHOLD          = 0.95f;

    private const           float    FLT_EPSILON      = 1.19209e-07f;
    private static readonly Vector[] OffsetDirections = BuildOffsetDirections();

    private static Vector[] BuildOffsetDirections()
    {
        ReadOnlySpan<float> offsets = [0.0f, -1.0f, 1.0f];

        var dirs = new Vector[27];

        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 3; j++)
            {
                for (var k = 0; k < 3; k++)
                {
                    dirs[i * 9 + j * 3 + k] = new Vector(offsets[i], offsets[j], offsets[k]).Normalized();
                }
            }
        }

        return dirs;
    }

    private enum Support { Unchecked, NoSlope, Clear, StartSolid, Invalid, DifferentPlane, Matched }

    private struct RampMove
    {
        public uint    Pawn;
        public bool    Active, DidTpm, ContinuedSlope, HitSlope;
        public Vector  Origin, Previous, Next, ContactEnd;
        public Support Result;
    }

    private static bool IsSlope(Vector normal)
        => MathF.Abs(normal.Z) is > STRAIGHT_WALL_Z and < GROUND_PLANE_Z;

    private static void BeginMovement(ref RampMove move, uint pawn, Vector origin)
    {
        // Freeze the original position and direction across all trial moves.
        // A newly encountered face cannot authorize its own correction.
        var samePawn = !move.Active && move.Pawn == pawn;
        var previous = samePawn ? move.Next : default;

        // A seam can be the very first collision after a movement boundary.
        // A cached normal by itself is insufficient evidence of continuity.
        var continued = samePawn && move.DidTpm && move.HitSlope && move.ContactEnd.Equals(origin);
        move = new RampMove
        {
            Pawn = pawn, Active = true, Origin = origin, ContinuedSlope = continued,
            Previous = previous, Next = previous,
            Result = IsSlope(previous) ? Support.Unchecked : Support.NoSlope
        };
    }

    private static void OnPreProcessMovement(IPlayerProcessMoveForwardParams obj)
    {
        var slot = obj.Client.Slot.AsPrimitive();
        if (slot >= Moves.Length) return;

        BeginMovement(ref Moves[slot], obj.Pawn.Handle.GetValue(), obj.AbsOrigin);
    }

    private static void OnPostProcessMovement(IPlayerProcessMoveForwardParams obj)
    {
        var slot = obj.Client.Slot.AsPrimitive();
        if (slot >= Moves.Length) return;

        ref var move = ref Moves[slot];
        if (!move.DidTpm) move.Next = default;
        if (move.HitSlope && !move.ContactEnd.Equals(obj.AbsOrigin)) move.HitSlope = false;
        move.Active = false;
    }

    // A cached normal is only a search direction. Require actual geometry at
    // the original hull position before either hook can correct movement.
    private static unsafe bool HasRampSupport(ref RampMove move, TraceShapeRay* ray, CTraceFilter* filter,
                                              CGameTrace* probe)
    {
        if (move.Result != Support.Unchecked)
            return move.Result == Support.Matched;

        var start = move.Origin;
        var end = start - move.Previous * RAMP_PIERCE_DISTANCE;
        *probe = default;
        TracePlayerBBox(&start, &end, ray, filter, probe);

        if (probe->StartInSolid)
            move.Result = Support.StartSolid;
        else if (probe->Fraction >= 1.0f)
            move.Result = Support.Clear;
        else if (!float.IsFinite(probe->Fraction) || probe->Fraction < 0.0f
                 || !IsTraceBasicallyValid(probe) || probe->PlaneNormal.LengthSqr() <= 0.99f * 0.99f)
            move.Result = Support.Invalid;
        else
        {
            var normal = probe->PlaneNormal.Normalized();
            move.Result = IsSlope(normal) && normal.Dot(move.Previous) >= RAMP_BUG_THRESHOLD
                ? Support.Matched : Support.DifferentPlane;
        }

        return move.Result == Support.Matched;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool IsTraceBasicallyValid(CGameTrace* trace)
    {
        if (trace->StartInSolid)
        {
            return false;
        }

        if (trace->Fraction                    < 1.0f
            && MathF.Abs(trace->PlaneNormal.X) < FLT_EPSILON
            && MathF.Abs(trace->PlaneNormal.Y) < FLT_EPSILON
            && MathF.Abs(trace->PlaneNormal.Z) < FLT_EPSILON)
        {
            return false;
        }

        if (MathF.Abs(trace->PlaneNormal.X)    > 1.0f
            || MathF.Abs(trace->PlaneNormal.Y) > 1.0f
            || MathF.Abs(trace->PlaneNormal.Z) > 1.0f)
        {
            return false;
        }

        return true;
    }

    // The expensive half: two extra native traces verifying the end position
    // isn't stuck. Split out so hot loops can defer / skip it.
    [SkipLocalsInit]
    private static unsafe bool VerifyTraceEndNotStuck(CGameTrace* trace, TraceShapeRay* ray, CTraceFilter* filter)
    {
        var storage = stackalloc byte[sizeof(CGameTrace) + TracePadding];
        var stuck = AlignTrace(storage);

        TracePlayerBBox(&trace->EndPosition, &trace->EndPosition, ray, filter, stuck);

        if (stuck->StartInSolid || stuck->Fraction < 1.0f - FLT_EPSILON)
        {
            return false;
        }

        TracePlayerBBox(&trace->EndPosition, &trace->StartPosition, ray, filter, stuck);

        return !stuck->StartInSolid;
    }

    private static unsafe bool IsValidMovementTrace(CGameTrace* trace, TraceShapeRay* ray, CTraceFilter* filter)
        => IsTraceBasicallyValid(trace) && VerifyTraceEndNotStuck(trace, ray, filter);

    // -1 = not traced yet, 0 = stuck, 1 = clear.
    // Lets the caller put the two traces last in a || chain without ever paying for them twice.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool IsTraceEndVerified(CGameTrace*   trace,
                                                  TraceShapeRay* ray,
                                                  CTraceFilter*  filter,
                                                  ref int        cached)
    {
        if (cached < 0)
        {
            cached = VerifyTraceEndNotStuck(trace, ray, filter) ? 1 : 0;
        }

        return cached != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClipVelocity(in Vector @in, in Vector normal, out Vector @out)
    {
        var backoff = -((@in.X * normal.X) + ((normal.Z * @in.Z) + (@in.Y * normal.Y)));

        backoff = MathF.Max(backoff, 0.0f) + 0.03125f;

        @out = normal * backoff + @in;
    }

    // After the regular search fails, extend it by one pierce distance
    // along the verified slope normal only. A clear path alone cannot
    // establish that there is a second ramp face beyond the lip.
    private static unsafe bool TryAdjacentRamp(Vector start, Vector end, Vector slope,
                                                CGameTrace* wall, TraceShapeRay* ray, CTraceFilter* filter,
                                                CGameTrace* pierce, CGameTrace* connection)
    {
        var wallNormal = wall->PlaneNormal.Normalized();
        var stepSize = RAMP_PIERCE_DISTANCE / RAMP_PIERCE_STEPS;
        for (var step = 1; step <= RAMP_PIERCE_STEPS; step++)
        {
            var distance = RAMP_PIERCE_DISTANCE + step * stepSize;
            var offset = slope * distance;
            var liftedStart = start + offset;
            var liftedEnd = end + offset;
            TracePlayerBBox(&liftedStart, &liftedEnd, ray, filter, pierce);

            if (!IsTraceBasicallyValid(pierce) || !(pierce->Fraction > wall->Fraction && pierce->Fraction < 1)
                || !(pierce->PlaneNormal.LengthSqr() > 0.99f * 0.99f))
                continue;

            var face = pierce->PlaneNormal.Normalized();
            var depth = (wall->EndPosition - pierce->EndPosition).Dot(wallNormal);

            // Require a continuous surfable face turning into the path, just
            // behind the wall. Never extend the allowance through the wall.
            if (!IsSlope(face) || face.Dot(slope) < RAMP_BUG_THRESHOLD
                || face.Dot(wallNormal) <= slope.Dot(wallNormal)
                || !(depth is > 0 and <= RAMP_PIERCE_DISTANCE))
                continue;

            TracePlayerBBox(&start, &liftedStart, ray, filter, connection);
            if (connection->StartInSolid || connection->Fraction != 1.0f)
                return false;
            if (!VerifyTraceEndNotStuck(pierce, ray, filter))
                continue;

            TracePlayerBBox(&pierce->EndPosition, &end, ray, filter, connection);
            if (!IsValidMovementTrace(connection, ray, filter)
                || (connection->Fraction < 1 && connection->PlaneNormal.Normalized().Dot(face) < RAMP_BUG_THRESHOLD))
                continue;

            return true;
        }
        return false;
    }

    [SkipLocalsInit]
    private static unsafe bool PreTryPlayerMove(nint        service,
                                                nint        pawn,
                                                ref RampMove move,
                                                MoveData*   mv,
                                                Vector*     pFirstDest,
                                                CGameTrace* pFirstTrace,
                                                out Vector  tpmOrigin,
                                                out Vector  tpmVelocity)
    {
        var timeLeft = *(float*) (g_pGlobalVars + CGlobalVars_FrametimeOffset);
        var start    = mv->AbsOrigin;
        var end      = new Vector();

        var velocity       = mv->Velocity;
        var primalVelocity = velocity;

        var potentiallyStuck = false;

        // Each trace is 192 bytes, so all three share the same alignment.
        var storage = stackalloc byte[3 * sizeof(CGameTrace) + TracePadding];
        var pm     = AlignTrace(storage);
        var pierce = pm + 1;
        var test   = pm + 2;

        var ray = CreatePlayerHullRay(service);

        var filter = stackalloc CTraceFilter[1];
        InitPlayerMovementFilter(filter, pawn, iterateEntities: false);

        var numPlanes = 0;

        var planes = stackalloc Vector[5];

        var lastPlane = move.Previous;

        // The hook rejects grounded pawns before entering this method, and we do not re-enter
        // engine movement code while simulating.
        var isWalkingInAir = CBaseEntity_GetMovetype(pawn) == MoveType.Walk;

        var overrodeTpm = false;
        var touchedSlope = false;

        // Use prior contact for the first sweep only, while moving into the
        // slope. HasRampSupport must still verify the hull at this origin.
        var continued = move.ContinuedSlope && start.Equals(move.Origin) && velocity.Dot(lastPlane) <= 0;
        move.ContinuedSlope = false;
        move.HitSlope = false;

        for (var bumpCount = 0u; bumpCount < 4; bumpCount++)
        {
            end = start + (velocity * timeLeft);

            var supplied = pFirstDest != null && pFirstTrace != null && *pFirstDest == end;
            if (supplied)
            {
                *pm = *pFirstTrace;
            }
            else
            {
                TracePlayerBBox(&start, &end, &ray, filter, pm);
            }

            if (move.Result == Support.NoSlope && pm->Fraction >= 1.0f)
                break;

            // Follow curved slopes, but never learn a normal from an offset sweep.
            var basicValid = IsTraceBasicallyValid(pm);
            var pmN = pm->PlaneNormal.Normalized();
            if (!overrodeTpm && basicValid && pm->Fraction is >= 0 and < 1
                && pm->PlaneNormal.LengthSqr() > 0.99f * 0.99f)
            {
                move.Next = IsSlope(pmN) ? pmN : default;
                move.HitSlope = pmN.Z is > STRAIGHT_WALL_Z and < GROUND_PLANE_Z;
            }

            if (move.Result == Support.NoSlope)
                break;

            if (!supplied)
            {
                if (start == end)
                {
                    // Nothing left to sweep. start/velocity/timeLeft can no longer change, so every
                    // remaining bump would re-run this exact degenerate trace and land on the same
                    // pm - break out instead of burning three more traces on it.
                    break;
                }

                var verified = -1;

                if (basicValid && MathF.Abs(pm->Fraction - 1.0f) < FLT_EPSILON)
                {
                    if (lastPlane == default && pm->PlaneNormal.LengthSqr() <= 0.99f * 0.99f)
                    {
                        break;
                    }

                    verified = VerifyTraceEndNotStuck(pm, &ray, filter) ? 1 : 0;

                    if (verified == 1)
                    {
                        break;
                    }
                }

                var lastN = lastPlane; // already unit-length, no sqrt

                var normalChanged = pmN.Dot(lastN) < RAMP_BUG_THRESHOLD;
                var stuck         = potentiallyStuck && pm->Fraction == 0.0f;

                // A vertical wall is never the ramp we are trying to dodge.
                var lastValidPlaneWasStraightWall = lastN.Z < STRAIGHT_WALL_Z;

                // (normalChanged && !straightWall) || stuck is the reference trigger; an invalid
                // trace counts as a candidate too. The verification traces are the expensive half
                // of IsValidMovementTrace, so they go last in the chain - every cheaper term that
                // short-circuits first now skips them entirely, with the same accept/reject result.
                if (lastN != default
                    && (normalChanged && !lastValidPlaneWasStraightWall
                        || stuck
                        || !basicValid
                        || !IsTraceEndVerified(pm, &ray, filter, ref verified)))
                {
                    if (!HasRampSupport(ref move, &ray, filter, test))
                        break;

                    test[0] = default;

                    var offsetDirections = OffsetDirections;
                    var found = false;

                    for (var d = 0; d < offsetDirections.Length; d++)
                    {
                        Vector offsetDirection;

                        if (d == 0)
                        {
                            offsetDirection = lastN;
                        }
                        else
                        {
                            offsetDirection = offsetDirections[d]; // precomputed unit vector

                            if (lastN.Dot(offsetDirection) <= 0.0f)
                            {
                                continue;
                            }

                            var testStart = start + offsetDirection * RAMP_PIERCE_DISTANCE;
                            TracePlayerBBox(&testStart, &start, &ray, filter, test);

                            if (!IsValidMovementTrace(test, &ray, filter))
                            {
                                continue;
                            }
                        }

                        var goodTrace   = false;
                        var hitNewPlane = false;

                        for (var step = 1; step <= RAMP_PIERCE_STEPS; step++)
                        {
                            var ratio        = step * (1.0f / RAMP_PIERCE_STEPS);
                            var pierceOffset = offsetDirection * (ratio * RAMP_PIERCE_DISTANCE);
                            var ratioStart   = start + pierceOffset;
                            var ratioEnd     = end   + pierceOffset;

                            TracePlayerBBox(&ratioStart,
                                            &ratioEnd,
                                            &ray,
                                            filter,
                                            pierce);

                            // Cheap, trace-free checks first...
                            if (!IsTraceBasicallyValid(pierce))
                            {
                                continue;
                            }

                            var pierceFraction = pierce->Fraction;

                            if (MathF.Abs(pierceFraction - 1.0f) < FLT_EPSILON * 4.0f)
                            {
                                if (VerifyTraceEndNotStuck(pierce, &ray, filter))
                                {
                                    goodTrace = true;
                                    break;
                                }

                                continue;
                            }

                            var pierceN = pierce->PlaneNormal.Normalized();
                            var lastPlaneDot = pierceN.Dot(lastN);

                            var validPlane = pierceFraction < 1.0f
                                             && pierceFraction > 0.1f
                                             && lastPlaneDot  >= RAMP_BUG_THRESHOLD;

                            var wouldHitNewPlane = lastPlaneDot       > NEW_RAMP_THRESHOLD
                                                   && pmN.Dot(pierceN) < NEW_RAMP_THRESHOLD;

                            var wouldBeGood = validPlane;

                            // Verify only to accept a good trace or change the fallback flag.
                            // When the flag stays set, retain its already verified candidate.
                            if (!wouldBeGood && wouldHitNewPlane == hitNewPlane)
                            {
                                continue;
                            }

                            if (!VerifyTraceEndNotStuck(pierce, &ray, filter))
                            {
                                continue;
                            }

                            hitNewPlane = wouldHitNewPlane;
                            goodTrace   = wouldBeGood;

                            if (goodTrace)
                            {
                                break;
                            }

                            if (hitNewPlane)
                            {
                                // test is free until the final connecting trace. Keep the candidate
                                // there and use the other buffer for subsequent pierce attempts.
                                var scratch = test;
                                test   = pierce;
                                pierce = scratch;
                            }
                        }

                        if (goodTrace || hitNewPlane)
                        {
                            if (!goodTrace)
                            {
                                // Restore the saved candidate before test becomes scratch again.
                                var scratch = pierce;
                                pierce = test;
                                test   = scratch;
                            }

                            TracePlayerBBox(&pierce->EndPosition, &end, &ray, filter, test);

                            if (!IsValidMovementTrace(test, &ray, filter))
                            {
                                continue;
                            }

                            found = true;
                            break;
                        }
                    }

                    // The preceding contact may be on either side of the move boundary.
                    if (!found && !overrodeTpm && basicValid
                        && (touchedSlope || (bumpCount == 0 && continued))
                        && pm->Fraction is > 0 and < 1 && MathF.Abs(pmN.Z) < STRAIGHT_WALL_Z
                        && pm->PlaneNormal.LengthSqr() > 0.99f * 0.99f
                        && lastN.Dot(move.Previous) >= RAMP_BUG_THRESHOLD)
                    {
                        found = TryAdjacentRamp(start, end, lastN, pm, &ray, filter, pierce, test);
                    }

                    if (found)
                    {
                        *pm = *pierce;

                        var denomSq = (end - start).LengthSqr();

                        if (denomSq > 1e-12f)
                        {
                            var deltaSq = (pierce->EndPosition - pierce->StartPosition).LengthSqr();

                            // sqrt(a)/sqrt(b) == sqrt(a/b): one sqrt instead of two
                            pm->Fraction = Math.Clamp(MathF.Sqrt(deltaSq / denomSq), 0.0f, 1.0f);
                        }
                        else
                        {
                            pm->Fraction = 0.0f;
                        }

                        pm->EndPosition = test->EndPosition;

                        if (pierce->PlaneNormal.LengthSqr() > 0.0f)
                        {
                            pm->PlaneNormal = pierce->PlaneNormal;
                            lastPlane       = pierce->PlaneNormal.Normalized();
                        }
                        else
                        {
                            pm->PlaneNormal = test->PlaneNormal;
                            lastPlane       = test->PlaneNormal.Normalized();
                        }

                        overrodeTpm = true;

                        // *pm's normal was just replaced; lastPlane already holds its unit form.
                        pmN = lastPlane;
                    }
                }

                // Gate on the RAW normal being near unit-length: a shorter one is a deformed plane
                // we must not start tracking. (Length() > 0.99f, squared to avoid the sqrt.)
                if (pm->PlaneNormal.LengthSqr() > 0.99f * 0.99f)
                {
                    lastPlane = pmN;
                }

                potentiallyStuck = pm->Fraction == 0.0f;
            }

            touchedSlope = basicValid && !overrodeTpm && pm->Fraction is >= 0 and < 1
                           && pm->PlaneNormal.LengthSqr() > 0.99f * 0.99f
                           && pmN.Z is > STRAIGHT_WALL_Z and < GROUND_PLANE_Z;
            var fraction = pm->Fraction;

            // original: fraction * |velocity| > 0.03125 - squared to avoid the sqrt
            if (fraction * fraction * velocity.LengthSqr() > 0.03125f * 0.03125f || fraction > 0.03125f)
            {
                start     = pm->EndPosition;
                numPlanes = 0;
            }

            if (MathF.Abs(fraction - 1.0f) < FLT_EPSILON)
            {
                break;
            }

            // Fraction is relative to this sweep's remaining time.
            timeLeft -= timeLeft * fraction;

            if (numPlanes >= 5 || (pm->PlaneNormal.Z >= 0.7f && velocity.Length2DSqr() < 1.0f))
            {
                velocity = default;

                break;
            }

            planes[numPlanes] = pmN;
            numPlanes++;

            if (numPlanes == 1 && isWalkingInAir)
            {
                ClipVelocity(velocity, planes[0], out velocity);
            }
            else
            {
                int i;

                for (i = 0; i < numPlanes; i++)
                {
                    ClipVelocity(velocity, planes[i], out velocity);

                    int j;

                    for (j = 0; j < numPlanes; j++)
                    {
                        if (j == i)
                        {
                            continue;
                        }

                        // Are we now moving against this plane?
                        if (velocity.Dot(planes[j]) < 0)
                        {
                            break; // not ok
                        }
                    }

                    if (j == numPlanes) // Didn't have to clip, so we're ok
                    {
                        break;
                    }
                }

                // Did we go all the way through plane set
                if (i != numPlanes)
                {
                    // go along this plane
                    // pmove.velocity is set in clipping call, no need to set again.
                }
                else
                {
                    // go along the crease
                    if (numPlanes != 2)
                    {
                        velocity = default;

                        break;
                    }

                    var dir = planes[0].Cross(planes[1]).Normalized();
                    velocity = dir * dir.Dot(velocity);

                    if (velocity.Dot(primalVelocity) <= 0)
                    {
                        velocity = default;

                        break;
                    }
                }
            }
        }

        tpmOrigin   = pm->EndPosition;
        tpmVelocity = velocity;

        return overrodeTpm;
    }

    private static unsafe bool PostTryPlayerMove(MoveData* mv, ref Vector tpmOrigin, ref Vector tpmVelocity)
    {
        if (tpmOrigin == default || tpmVelocity == default)
        {
            return false;
        }

        var tpmLenSq = tpmVelocity.LengthSqr();
        var mvLenSq  = mv->Velocity.LengthSqr();
        var denomSq  = tpmLenSq * mvLenSq;

        var cos = denomSq > 1e-24f
            ? tpmVelocity.Dot(mv->Velocity) / MathF.Sqrt(denomSq)
            : 0.0f;

        var velocityHeavilyModified =
            cos < RAMP_BUG_THRESHOLD
            || tpmLenSq > 50.0f                       * 50.0f
            && mvLenSq  < RAMP_BUG_VELOCITY_THRESHOLD * RAMP_BUG_VELOCITY_THRESHOLD * tpmLenSq;

        if (velocityHeavilyModified)
        {
            mv->AbsOrigin = tpmOrigin;
            mv->Velocity  = tpmVelocity;
        }
        return velocityHeavilyModified;
    }

    [UnmanagedCallersOnly]
    private static unsafe void hk_CCSPlayer_MovementService_TryPlayerMove(nint        servicePtr,
                                                                          MoveData*   mv,
                                                                          Vector*     pFirstDest,
                                                                          CGameTrace* pFirstTrace,
                                                                          bool*       pIsSurfing)
    {
        var outer = CPlayerPawnComponent_GetOuter(servicePtr);

        if (outer == nint.Zero || !CBaseEntity_IsAlive(outer))
        {
            CCSPlayer_MovementService_TryPlayerMoveOriginal(servicePtr, mv, pFirstDest, pFirstTrace, pIsSurfing);

            return;
        }

        var slot = CBasePlayerPawn_GetPlayerSlot(outer);

        if (slot >= Moves.Length)
        {
            CCSPlayer_MovementService_TryPlayerMoveOriginal(servicePtr, mv, pFirstDest, pFirstTrace, pIsSurfing);

            return;
        }

        ref var move = ref Moves[slot];
        if (!move.Active || g_pGlobalVars == 0 || mv->Velocity.LengthSqr() == 0
            || CBaseEntity_IsOnGround(outer) || CBaseEntity_GetMovetype(outer) != MoveType.Walk)
        {
            move = default;

            CCSPlayer_MovementService_TryPlayerMoveOriginal(servicePtr, mv, pFirstDest, pFirstTrace, pIsSurfing);

            return;
        }

        move.DidTpm = true;
        var overrode = PreTryPlayerMove(servicePtr,
                                        outer,
                                        ref move,
                                        mv,
                                        pFirstDest,
                                        pFirstTrace,
                                        out var tpmOrigin,
                                        out var tpmVelocity);

        CCSPlayer_MovementService_TryPlayerMoveOriginal(servicePtr, mv, pFirstDest, pFirstTrace, pIsSurfing);

        // Never carry a speculative repair into the next move as a real hit.
        if (overrode) move.HitSlope = false;
        if (move.HitSlope) move.ContactEnd = mv->AbsOrigin;

        if (overrode && PostTryPlayerMove(mv, ref tpmOrigin, ref tpmVelocity))
        {
            // A repaired seam can have a vertical raw normal. Keep the slope
            // that was verified at the start as the next search direction.
            move.Next = move.Previous;
        }
    }

    [UnmanagedCallersOnly]
    [SkipLocalsInit]
    private static unsafe void hk_CCSPlayer_MovementService_CategorizePosition(nint      servicePtr,
                                                                               MoveData* mv,
                                                                               bool      stayOnGround)
    {
        if (stayOnGround || mv->Velocity.Z > -64.0f)
        {
            CCSPlayer_MovementService_CategorizePositionOrigin(servicePtr, mv, stayOnGround);

            return;
        }

        var outer = CPlayerPawnComponent_GetOuter(servicePtr);

        if (outer == nint.Zero || !CBaseEntity_IsAlive(outer))
        {
            goto original;
        }

        var slot = CBasePlayerPawn_GetPlayerSlot(outer);

        if (slot >= Moves.Length || !Moves[slot].Active)
        {
            goto original;
        }

        var lastN = Moves[slot].Previous;
        if (!IsSlope(lastN))
        {
            goto original;
        }

        var ray = CreatePlayerHullRay(servicePtr);

        var filter = stackalloc CTraceFilter[1];
        InitPlayerMovementFilter(filter, outer, iterateEntities: true);

        var origin       = mv->AbsOrigin;
        var groundOrigin = origin;
        groundOrigin.Z -= 2.0f;

        var storage = stackalloc byte[sizeof(CGameTrace) + TracePadding];
        var trace = AlignTrace(storage);

        TracePlayerBBox(&origin, &groundOrigin, &ray, filter, trace);

        if (MathF.Abs(trace->Fraction - 1.0f) < FLT_EPSILON)
        {
            goto original;
        }

        if (trace->Fraction                               < 0.95f
            && trace->PlaneNormal.Z                       > GROUND_PLANE_Z
            && lastN.Dot(trace->PlaneNormal.Normalized()) < RAMP_BUG_THRESHOLD)
        {
            var supportFilter = stackalloc CTraceFilter[1];
            InitPlayerMovementFilter(supportFilter, outer, iterateEntities: false);
            if (!HasRampSupport(ref Moves[slot], &ray, supportFilter, trace))
                goto original;

            origin         += lastN * 0.0625f;
            groundOrigin   =  origin;
            groundOrigin.Z -= 2.0f;

            TracePlayerBBox(&origin, &groundOrigin, &ray, filter, trace);

            if (trace->StartInSolid)
            {
                goto original;
            }

            if (MathF.Abs(trace->Fraction - 1.0f)             < FLT_EPSILON
                || lastN.Dot(trace->PlaneNormal.Normalized()) >= RAMP_BUG_THRESHOLD)
            {
                mv->AbsOrigin = origin;
            }
        }

    original:
        CCSPlayer_MovementService_CategorizePositionOrigin(servicePtr, mv, stayOnGround);
    }

    public int ListenerVersion  => IGameListener.ApiVersion;
    public int ListenerPriority => 1;
}
