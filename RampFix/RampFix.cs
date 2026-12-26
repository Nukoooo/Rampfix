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

public partial class RampFix : IModSharpModule, IGameListener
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
    private static TraceShapeRay CreatePlayerHullRay(bool ducked)
        => new (new TraceShapeHull
        {
            Mins = new (-16, -16, 0),
            Maxs = new (16, 16, ducked ? 54.0f : 72.0f),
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
    private const float MovementSkin = 1.0f / 32;
    private const float SkinSquared = MovementSkin * MovementSkin;
    private const float MinForwardFraction = 0.8f;
    private const float GlancingSpeedFraction = 0.9f;
    private const float SupportDepth = 2.0f;
    private const int MaxSearchTraces = 48;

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

        EndMovement(ref Moves[slot], obj.AbsOrigin);
    }

    private static void EndMovement(ref RampMove move, Vector origin)
    {
        if (!move.DidTpm) move.Next = default;
        if (move.HitSlope && !move.ContactEnd.Equals(origin)) move.HitSlope = false;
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
        else if (!IsTraceBasicallyValid(probe) || probe->PlaneNormal.LengthSqr() <= 0.99f * 0.99f)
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
        if (trace->StartInSolid || !(trace->Fraction is >= 0 and <= 1))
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

        if (trace->EndPosition.Equals(trace->StartPosition)) return true;
        TracePlayerBBox(&trace->EndPosition, &trace->StartPosition, ray, filter, stuck);

        return !stuck->StartInSolid;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClipVelocity(in Vector @in, in Vector normal, out Vector @out)
    {
        var backoff = -((@in.X * normal.X) + ((normal.Z * @in.Z) + (@in.Y * normal.Y)));

        backoff = MathF.Max(backoff, 0.0f) + MovementSkin;

        @out = normal * backoff + @in;
    }

    // Every accepted path has three connected hull sweeps: lift, advance,
    // then return to the intended line or clip against the next ramp face.
    private unsafe ref struct RampSearch(Vector start, Vector end, Vector slope, Vector impact,
                                         TraceShapeRay* ray, CTraceFilter* filter, CGameTrace* hit)
    {
        internal int Remaining = MaxSearchTraces;

        private bool Cast(Vector from, Vector to, CGameTrace* result)
        {
            if (Remaining == 0) return false;
            Remaining--;
            TracePlayerBBox(&from, &to, ray, filter, result);
            return IsTraceBasicallyValid(result);
        }

        private bool ClearEnd(CGameTrace* trace)
        {
            if (Remaining < 2) return false;
            Remaining -= 2;
            return VerifyTraceEndNotStuck(trace, ray, filter);
        }

        private bool TryOffset(Vector offset, bool shortTurn, bool extended, CGameTrace* sweep, CGameTrace* link)
        {
            var lifted = start + offset;
            if (!Cast(lifted, end + offset, sweep)) return false;

            if (sweep->Fraction < 1)
            {
                if (!(sweep->PlaneNormal.LengthSqr() > 0.99f * 0.99f)) return false;
                var face = sweep->PlaneNormal.Normalized();
                if (!IsSlope(face) || face.Dot(slope) < RAMP_BUG_THRESHOLD) return false;

                if (extended)
                {
                    // A vertical lip needs positive evidence just behind it, not
                    // merely a clear path higher up. Never extend through a wall.
                    var depth = (hit->EndPosition - sweep->EndPosition).Dot(impact);
                    if (sweep->Fraction <= hit->Fraction || face.Dot(impact) <= slope.Dot(impact)
                        || !(depth is > 0 and <= RAMP_PIERCE_DISTANCE)) return false;
                }
                else if (sweep->Fraction <= 0.1f)
                {
                    // A short hit must actually turn the path. Accepting a
                    // grazing repeat of the same face just consumes a bump.
                    if (!shortTurn || sweep->Fraction <= 0 || face.Z <= STRAIGHT_WALL_Z
                        || (end - start).Dot(face) >= -MovementSkin
                        || (sweep->EndPosition - lifted).LengthSqr() <= SkinSquared) return false;
                }
            }
            else if (extended) return false;

            if (!Cast(start, lifted, link) || link->Fraction != 1) return false;

            if (sweep->Fraction == 1 || extended)
            {
                if (!Cast(sweep->EndPosition, end, link)) return false;
                if (link->Fraction < 1)
                {
                    var normal = link->PlaneNormal.Normalized();
                    if (!IsSlope(normal) || normal.Dot(slope) < RAMP_BUG_THRESHOLD) return false;
                }
                else if (impact.Z >= GROUND_PLANE_Z && sweep->Fraction == 1)
                {
                    // Do not skip a walkable obstruction on empty space alone.
                    return false;
                }
                if (!ClearEnd(sweep) || !ClearEnd(link)) return false;
                if (sweep->Fraction == 1) sweep->EndPosition = link->EndPosition;
            }
            else if (!ClearEnd(sweep)) return false;

            // A parallel translation preserves the time fraction. On a turn
            // keep the actual impact point and spend only the remaining time.
            return true;
        }

        private const float StepSize = RAMP_PIERCE_DISTANCE / RAMP_PIERCE_STEPS;

        internal bool TryNormal(bool shortTurn, CGameTrace* sweep, CGameTrace* link)
        {
            for (int i = 1; i <= RAMP_PIERCE_STEPS && Remaining > 0; i++)
                if (TryOffset(slope * (i * StepSize), shortTurn, false, sweep, link)) return true;
            return false;
        }

        internal bool TryRepair(bool blockedSlope, bool adjacentWall, CGameTrace* sweep, CGameTrace* link)
        {
            if (TryNormal(blockedSlope || adjacentWall, sweep, link)) return true;

            if (adjacentWall)
            {
                for (int i = 1; i <= RAMP_PIERCE_STEPS && Remaining > 0; i++)
                {
                    var height = RAMP_PIERCE_DISTANCE + i * StepSize;
                    if (TryOffset(slope * height, false, true, sweep, link)) return true;
                    // Empty space above the lip proves nothing. If one step
                    // overshot the depth window on a shallow ramp, bisect it
                    // once rather than accepting a more distant landing.
                    if (sweep->Fraction == 1) break;
                    if (sweep->PlaneNormal.Dot(slope) >= RAMP_BUG_THRESHOLD
                        && (hit->EndPosition - sweep->EndPosition).Dot(impact) > RAMP_PIERCE_DISTANCE)
                    {
                        if (TryOffset(slope * (height - StepSize * 0.5f), false, true, sweep, link)) return true;
                        break;
                    }
                }
            }

            // Coarse lateral fallback, not another ten probes per direction.
            // The normal is already exhausted and the opposite hemisphere
            // points into the slope.
            for (int i = 1; i < OffsetDirections.Length && Remaining > 0; i++)
            {
                var direction = OffsetDirections[i];
                if (slope.Dot(direction) is <= 0 or >= 0.9999f) continue;
                if (TryOffset(direction * (RAMP_PIERCE_DISTANCE * 0.5f), false, false, sweep, link)
                    || TryOffset(direction * RAMP_PIERCE_DISTANCE, false, false, sweep, link)) return true;
            }
            return false;
        }
    }

    private struct Prediction
    {
        public Vector Start, Incoming, End, Velocity;
        public float Duration;
        public bool Repaired, BlockedSlope, TangentExit, Obstacle, FirstImpact;
    }

    [SkipLocalsInit]
    private static unsafe Prediction PreTryPlayerMove(ref RampMove move, MoveData* mv, Vector* pFirstDest,
                                                       CGameTrace* pFirstTrace, float timeLeft,
                                                       TraceShapeRay* ray, CTraceFilter* filter)
    {
        var duration = timeLeft;
        var start = mv->AbsOrigin;

        var velocity       = mv->Velocity;
        var primalVelocity = velocity;

        var potentiallyStuck = false;

        // Each trace is 192 bytes, so all three share the same alignment.
        var storage = stackalloc byte[3 * sizeof(CGameTrace) + TracePadding];
        var pm     = AlignTrace(storage);
        var pierce = pm + 1;
        var test   = pm + 2;

        var numPlanes = 0;

        var planes = stackalloc Vector[5];

        var lastPlane = move.Previous;

        Prediction prediction = default;
        var followBudget = 0;
        var touchedSlope = false;
        var crossedLip = false;

        // Use prior contact for the first sweep only, while moving into the
        // slope. HasRampSupport must still verify the hull at this origin.
        var continued = move.ContinuedSlope && start.Equals(move.Origin) && velocity.Dot(lastPlane) <= 0;
        move.ContinuedSlope = false;
        move.HitSlope = false;

        for (var bumpCount = 0u; bumpCount < 4; bumpCount++)
        {
            var end = start + (velocity * timeLeft);

            var supplied = bumpCount == 0 && pFirstDest != null && pFirstTrace != null && *pFirstDest == end;
            if (supplied)
            {
                *pm = *pFirstTrace;
            }
            else
            {
                TracePlayerBBox(&start, &end, ray, filter, pm);
            }

            if (move.Result == Support.NoSlope && pm->Fraction >= 1.0f)
                break;

            // Follow curved slopes, but never learn a normal from an offset sweep.
            var basicValid = IsTraceBasicallyValid(pm);
            var pmN = pm->PlaneNormal.Normalized();
            if (!prediction.Repaired && basicValid && pm->Fraction < 1
                && pm->PlaneNormal.LengthSqr() > 0.99f * 0.99f)
            {
                move.Next = IsSlope(pmN) ? pmN : default;
                move.HitSlope = pmN.Z is > STRAIGHT_WALL_Z and < GROUND_PLANE_Z;
            }

            if (move.Result == Support.NoSlope)
                break;

            if (prediction.Repaired)
            {
                if (!basicValid) return default;
                if (crossedLip)
                {
                    // Only the very next, unmodified sweep can prove a free exit.
                    prediction.TangentExit = pm->Fraction == 1
                        && MathF.Abs(velocity.Dot(move.Previous)) <= 2 * MovementSkin;
                    crossedLip = false;
                }
                // Reuse native clip separation only on immediate re-contact.
                // A successful tangent sweep needs no additional displacement.
                if (numPlanes == 1 && pm->Fraction < 1 && pmN.Dot(planes[0]) >= RAMP_BUG_THRESHOLD
                    && (pm->EndPosition - start).LengthSqr() <= SkinSquared)
                {
                    end += planes[0] * MovementSkin;
                    TracePlayerBBox(&start, &end, ray, filter, pm);
                    if (!IsTraceBasicallyValid(pm)) return default;
                    pmN = pm->PlaneNormal.Normalized();
                }
                if (pm->Fraction < 1 && (!IsSlope(pmN) || pmN.Dot(move.Previous) < RAMP_BUG_THRESHOLD))
                {
                    // A second lip is possible only after real travel on the
                    // verified face. Spend the first search's unspent traces
                    // on the normal only: never stack two lateral offsets.
                    if (followBudget == 0 || MathF.Abs(pmN.Z) >= STRAIGHT_WALL_Z
                        || (pm->EndPosition - start).LengthSqr() <= RAMP_PIERCE_DISTANCE * RAMP_PIERCE_DISTANCE)
                        return default;
                    var next = new RampSearch(start, end, lastPlane, pmN, ray, filter, pm) { Remaining = followBudget };
                    if (!next.TryNormal(true, pierce, test)) return default;
                    pm = pierce;
                    prediction.Obstacle = true;
                    prediction.BlockedSlope = false;
                    pmN = pm->PlaneNormal.Normalized();
                }
                followBudget = 0;
            }
            else if (!supplied)
            {
                if (start == end || lastPlane == default) break;
                var normalChanged = pmN.Dot(lastPlane) < RAMP_BUG_THRESHOLD;
                var sameSlope = touchedSlope && basicValid && !normalChanged
                                && pm->Fraction < 1 && pmN.Z is > STRAIGHT_WALL_Z and < GROUND_PLANE_Z;
                // A positive fraction can still round back to the same hull
                // position. Measure the displacement of this bump, not the tick.
                var blockedSlope = sameSlope && (pm->EndPosition - start).LengthSqr() <= SkinSquared
                                   && (end - start).LengthSqr() > SkinSquared
                                   && lastPlane.Dot(move.Previous) >= RAMP_BUG_THRESHOLD;
                var stuck = potentiallyStuck && pm->Fraction == 0;

                if (basicValid && pm->Fraction == 1)
                {
                    // No contact to resolve. Retain the end-overlap check for
                    // sweeps that finish inside geometry despite reporting clear.
                    TracePlayerBBox(&pm->EndPosition, &pm->EndPosition, ray, filter, test);
                    if (!test->StartInSolid && test->Fraction == 1) break;
                    basicValid = false;
                }

                if (blockedSlope || stuck || !basicValid
                    || (normalChanged && lastPlane.Z >= STRAIGHT_WALL_Z)
                    || !VerifyTraceEndNotStuck(pm, ray, filter))
                {
                    if (move.Previous.Z <= STRAIGHT_WALL_Z || !HasRampSupport(ref move, ray, filter, test)) break;

                    var adjacentWall = basicValid && (touchedSlope || (bumpCount == 0 && continued))
                                       && pm->Fraction is > 0 and < 1 && MathF.Abs(pmN.Z) < STRAIGHT_WALL_Z
                                       && pm->PlaneNormal.LengthSqr() > 0.99f * 0.99f
                                       && lastPlane.Dot(move.Previous) >= RAMP_BUG_THRESHOLD;
                    var search = new RampSearch(start, end, lastPlane, pmN, ray, filter, pm);
                    if (!search.TryRepair(blockedSlope, adjacentWall, pierce, test)) break;
                    var raw = pm;
                    pm = pierce;
                    pierce = raw;
                    prediction.Repaired = true;
                    prediction.BlockedSlope = blockedSlope;
                    prediction.Obstacle = !IsSlope(pmN);
                    prediction.FirstImpact = bumpCount == 0;
                    // A ramp end cap can report a wall. Require a skin-sized
                    // offset to hit the continuing face beyond that wall plane.
                    crossedLip = adjacentWall && pm->Fraction > raw->Fraction && pm->Fraction < 1
                        && pm->PlaneNormal.Z > STRAIGHT_WALL_Z
                        && (pm->StartPosition - start).LengthSqr() <= SkinSquared
                        && (raw->EndPosition - pm->EndPosition).Dot(pmN) > MovementSkin;
                    // A clean continuation of the actual clip can run off a
                    // crest. No lift, new direction or launch is allowed there.
                    prediction.TangentExit = touchedSlope && !prediction.Obstacle
                        && pm->Fraction == 1 && pm->EndPosition.Equals(end)
                        && MathF.Abs(velocity.Dot(lastPlane)) <= 2 * MovementSkin;
                    pmN = pm->PlaneNormal.Normalized();
                    if (pm->Fraction < 1 && pmN.Dot(move.Previous) >= RAMP_BUG_THRESHOLD)
                        followBudget = search.Remaining;
                }
                if (pm->PlaneNormal.LengthSqr() > 0.99f * 0.99f) lastPlane = pmN;
                potentiallyStuck = pm->Fraction == 0;
            }

            touchedSlope = basicValid && !prediction.Repaired && pm->Fraction < 1
                           && pm->PlaneNormal.LengthSqr() > 0.99f * 0.99f
                           && pmN.Z is > STRAIGHT_WALL_Z and < GROUND_PLANE_Z;
            var fraction = pm->Fraction;

            if (fraction * fraction * velocity.LengthSqr() > SkinSquared || fraction > MovementSkin)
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

            // The hook only predicts airborne Walk movement.
            if (numPlanes == 1)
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

        if (prediction.Repaired)
        {
            prediction.Start = mv->AbsOrigin;
            prediction.Incoming = primalVelocity;
            prediction.Duration = duration;
            prediction.End = pm->EndPosition;
            prediction.Velocity = velocity;
        }
        return prediction;
    }

    private static unsafe bool ImprovesMovement(MoveData* mv, in Prediction p, Vector slope,
                                                 TraceShapeRay* ray, CTraceFilter* filter, out bool leftRamp)
    {
        leftRamp = false;
        var speedSq = p.Velocity.LengthSqr();
        var nativeSq = mv->Velocity.LengthSqr();
        var inputSq = p.Incoming.LengthSqr();
        if (!(speedSq > 0 && speedSq <= inputSq)) return false;

        // A solver can consume all bumps while retaining the incoming speed.
        // Only a witnessed repeated contact may repair this loss of distance.
        var tangent = p.Incoming - slope * p.Incoming.Dot(slope);
        var tangentSpeed = MathF.Sqrt(tangent.LengthSqr());
        if (!(tangentSpeed > 0)) return false;
        var expected = tangentSpeed * p.Duration;
        var along = tangent * (1 / tangentSpeed);
        var travel = p.End - p.Start;
        var advance = travel.Dot(along);
        var nativeAdvance = (mv->AbsOrigin - p.Start).Dot(along);
        var forward = p.Velocity.Dot(along);
        var nativeForward = mv->Velocity.Dot(along);
        var limit = MathF.Sqrt(inputSq) * p.Duration + 2 * RAMP_PIERCE_DISTANCE;
        if (!(advance > MovementSkin && advance >= MinForwardFraction * expected
              && advance >= nativeAdvance - MovementSkin && travel.LengthSqr() <= limit * limit
              && forward >= RAMP_BUG_THRESHOLD * MathF.Sqrt(speedSq))) return false;

        var stalled = p.BlockedSlope && nativeAdvance < 0.5f * advance
                      && speedSq >= RAMP_BUG_VELOCITY_THRESHOLD * RAMP_BUG_VELOCITY_THRESHOLD * nativeSq;
        if (!stalled)
        {
            // A glancing wall or walkable landing is not a seam just because
            // a nearby offset retains a little more speed.
            if ((p.Obstacle || p.FirstImpact) && nativeSq >= GlancingSpeedFraction * GlancingSpeedFraction * speedSq)
                return false;
            if (forward <= nativeForward + MovementSkin) return false;
            if (p.Velocity.Dot(mv->Velocity) >= RAMP_BUG_THRESHOLD * MathF.Sqrt(speedSq * nativeSq)
                && (speedSq <= 50 * 50
                    || nativeSq >= RAMP_BUG_VELOCITY_THRESHOLD * RAMP_BUG_VELOCITY_THRESHOLD * speedSq)) return false;
        }

        // Only pay for final support when the displacement and velocity win.
        // The old contact cannot prove a new position safe beyond a ledge.
        var storage = stackalloc byte[sizeof(CGameTrace) + TracePadding];
        var support = AlignTrace(storage);
        if (p.Obstacle)
        {
            // A lateral offset can slip around the corner of a real wall.
            // The same chord above the seam must be free of that obstruction.
            var lift = slope * SupportDepth;
            var raisedStart = p.Start + lift;
            var raisedEnd = p.End + lift;
            TracePlayerBBox(&raisedStart, &raisedEnd, ray, filter, support);
            if (!IsTraceBasicallyValid(support) || support->Fraction < 1) return false;
        }
        var from = p.End;
        var to = from - slope * SupportDepth;
        TracePlayerBBox(&from, &to, ray, filter, support);
        if (!IsTraceBasicallyValid(support)) return false;
        if (support->Fraction == 1)
        {
            if (!p.TangentExit || !(MathF.Abs(travel.Dot(slope)) <= RAMP_PIERCE_DISTANCE)) return false;
            if (p.Obstacle)
            {
                // With no landing to verify, the corrected chord itself must
                // clear the lip at player height, not just on the raised sweep.
                var start = p.Start;
                TracePlayerBBox(&start, &from, ray, filter, support);
                if (!IsTraceBasicallyValid(support) || support->Fraction < 1) return false;
            }
            leftRamp = true;
            return true;
        }
        var face = support->PlaneNormal.Normalized();
        var separation = p.Velocity.Dot(face);
        return IsSlope(face) && face.Dot(slope) >= RAMP_BUG_THRESHOLD
               && separation * separation <= (1 - RAMP_BUG_THRESHOLD * RAMP_BUG_THRESHOLD) * speedSq;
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
        var ray = CreatePlayerHullRay(CCSPlayer_MovementServices_IsDucked(servicePtr));
        var filter = stackalloc CTraceFilter[1];
        InitPlayerMovementFilter(filter, outer, iterateEntities: false);

        var prediction = PreTryPlayerMove(ref move, mv, pFirstDest, pFirstTrace,
                                          *(float*) (g_pGlobalVars + CGlobalVars_FrametimeOffset), &ray, filter);

        CCSPlayer_MovementService_TryPlayerMoveOriginal(servicePtr, mv, pFirstDest, pFirstTrace, pIsSurfing);

        FinishTryPlayerMove(ref move, mv, prediction, &ray, filter);
    }

    private static unsafe bool FinishTryPlayerMove(ref RampMove move, MoveData* mv, in Prediction prediction,
                                                   TraceShapeRay* ray, CTraceFilter* filter)
    {
        if (!prediction.Repaired)
        {
            if (move.HitSlope) move.ContactEnd = mv->AbsOrigin;
            return false;
        }

        // Never carry a speculative repair into the next move as a real hit.
        move.HitSlope = false;
        if (!ImprovesMovement(mv, prediction, move.Previous, ray, filter, out var leftRamp)) return false;

        mv->AbsOrigin = prediction.End;
        mv->Velocity = prediction.Velocity;
        move.Next = leftRamp ? default : move.Previous;
        return true;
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

        var ray = CreatePlayerHullRay(CCSPlayer_MovementServices_IsDucked(servicePtr));
        var filter = stackalloc CTraceFilter[1];
        InitPlayerMovementFilter(filter, outer, iterateEntities: true);
        var storage = stackalloc byte[sizeof(CGameTrace) + TracePadding];
        var trace = AlignTrace(storage);
        if (HitDifferentGround(mv->AbsOrigin, lastN, &ray, filter, trace))
        {
            var supportFilter = stackalloc CTraceFilter[1];
            InitPlayerMovementFilter(supportFilter, outer, iterateEntities: false);
            if (HasRampSupport(ref Moves[slot], &ray, supportFilter, trace))
                AdjustGroundOrigin(mv, lastN, &ray, filter, trace);
        }

    original:
        CCSPlayer_MovementService_CategorizePositionOrigin(servicePtr, mv, stayOnGround);
    }

    private static unsafe bool HitDifferentGround(Vector origin, Vector lastN, TraceShapeRay* ray,
                                                  CTraceFilter* filter, CGameTrace* trace)
    {
        var groundOrigin = origin;
        groundOrigin.Z -= SupportDepth;
        TracePlayerBBox(&origin, &groundOrigin, ray, filter, trace);

        return trace->Fraction < 0.95f
               && trace->PlaneNormal.Z > GROUND_PLANE_Z
               && lastN.Dot(trace->PlaneNormal.Normalized()) < RAMP_BUG_THRESHOLD;
    }

    private static unsafe void AdjustGroundOrigin(MoveData* mv, Vector lastN, TraceShapeRay* ray,
                                                  CTraceFilter* filter, CGameTrace* trace)
    {
        var origin = mv->AbsOrigin + lastN * 0.0625f;
        var groundOrigin = origin;
        groundOrigin.Z -= SupportDepth;
        TracePlayerBBox(&origin, &groundOrigin, ray, filter, trace);

        if (!trace->StartInSolid
            && (MathF.Abs(trace->Fraction - 1.0f) < FLT_EPSILON
                || lastN.Dot(trace->PlaneNormal.Normalized()) >= RAMP_BUG_THRESHOLD))
        {
            mv->AbsOrigin = origin;
        }
    }

    public int ListenerVersion  => IGameListener.ApiVersion;
    public int ListenerPriority => 1;
}
