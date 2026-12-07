using Robust.Shared.Configuration;

namespace Robust.Shared.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced: switches for the experimental client simulation optimizations.
/// Every option keeps the network protocol and game logic unchanged and can be turned off independently, which
/// restores the stock RobustToolbox code path.
/// </summary>
[CVarDefs]
public sealed class SimCVars
{
    /// <summary>
    /// Lookup trees (<see cref="Physics.DynamicTree{T}"/>): when an entity's new bounds still fit inside the bounds of
    /// its parent node, update the leaf in place instead of removing and reinserting it.
    /// Query results are identical (leaf bounds are exact); only the internal tree shape differs.
    /// Applied to the entity lookup and component trees, not to physics broadphase proxies.
    /// </summary>
    public static readonly CVarDef<bool> LookupInPlaceRefit =
        CVarDef.Create("sim.lookup_inplace_refit", true, CVar.CLIENTONLY);

    /// <summary>
    /// Profiler guards (<see cref="Profiling.ProfManager.Group"/>, <see cref="Profiling.ProfManager.Value"/>) skip the
    /// stopwatch and allocation counter reads when neither the profiler nor Tracy is enabled.
    /// </summary>
    public static readonly CVarDef<bool> ProfilerZeroCost =
        CVarDef.Create("sim.profiler_zero_cost", true, CVar.CLIENTONLY);

    /// <summary>
    /// Event bus: hash event <see cref="System.Type"/> keys by their runtime type handle instead of the object hash
    /// code, avoiding the sync-block hash code slow path in every directed event dispatch.
    /// Read once at startup.
    /// </summary>
    public static readonly CVarDef<bool> EventTypeHandleKeys =
        CVarDef.Create("sim.event_type_handle_keys", true, CVar.CLIENTONLY);

    /// <summary>
    /// Event bus: directed dispatch calls the handler cached in the entity's event table entry instead of looking it
    /// up in the component's subscription table on every raise.
    /// </summary>
    public static readonly CVarDef<bool> EventCachedHandlers =
        CVarDef.Create("sim.event_cached_handlers", true, CVar.CLIENTONLY);

    /// <summary>
    /// Game state graph (B3): transform delta states of applied game states are returned to a pool and reused by the
    /// game state deserializer instead of being left to the GC. Wire format and serializer hash are unchanged.
    /// Experimental, off by default.
    /// </summary>
    public static readonly CVarDef<bool> StateDeltaPooling =
        CVarDef.Create("sim.state_delta_pooling", true, CVar.CLIENTONLY);

    /// <summary>
    /// Prediction rollback (R1): interpolation writes made by the client transform system during a frame no longer
    /// mark the entity as modified by prediction. Such entities get only their transform restored from the last
    /// server state on rollback, instead of a pass over all their networked components. Entities that prediction
    /// really modified keep the stock rollback path. Experimental, off by default.
    /// </summary>
    public static readonly CVarDef<bool> LerpRollbackExempt =
        CVarDef.Create("sim.lerp_rollback_exempt", false, CVar.CLIENTONLY);

    /// <summary>
    /// Prediction rollback (R1(b)), requires <see cref="LerpRollbackExempt"/>: an interpolated entity whose transform
    /// the applied server state moves anyway is not moved back to the previous server position first. Its local
    /// position and rotation are reset to that position without a move, and the state application performs the one
    /// real move (same old position, move event and lerp origin as the stock path). Experimental, off by default.
    /// </summary>
    public static readonly CVarDef<bool> LerpRestoreDeferred =
        CVarDef.Create("sim.lerp_restore_deferred", false, CVar.CLIENTONLY);

    /// <summary>
    /// Prediction rollback (R2): the client records which networked components prediction modified or added, and
    /// the rollback of a dirty entity visits only those instead of every networked component of the entity. The
    /// result is the same as the stock pass, which skips unmodified components anyway. Experimental, off by default.
    /// </summary>
    public static readonly CVarDef<bool> RollbackDirtyComponents =
        CVarDef.Create("sim.rollback_dirty_components", false, CVar.CLIENTONLY);

    /// <summary>
    /// Game state reception (N2): the <c>EntityState</c> objects and component change arrays of received game states
    /// are reused once the state has been applied and retired, instead of being left to the GC. Wire format and
    /// serializer type hash are unchanged. Experimental, off by default.
    /// </summary>
    public static readonly CVarDef<bool> EntityStatePooling =
        CVarDef.Create("sim.entity_state_pooling", false, CVar.CLIENTONLY);
}
