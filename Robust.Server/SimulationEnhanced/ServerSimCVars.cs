using Robust.Shared.Configuration;
using Robust.Shared.Profiling;
using Robust.Shared.SimulationEnhanced;

namespace Robust.Server.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced on a dedicated server: the same engine changes as the client switches in
/// <see cref="SimCVars"/>, under separate server-only names so that a server operator opts in explicitly.
/// All are off by default; with them off the server runs the stock code paths.
/// </summary>
/// <remarks>
/// <see cref="SimOptions"/> is process-wide. In a process that hosts both a client and a server (integration tests,
/// SimBench, a listen server) the last writer wins; a dedicated server never registers the client switches.
/// </remarks>
[CVarDefs]
public sealed class ServerSimCVars
{
    /// <summary>
    /// Lookup trees update a moved leaf in place when its new bounds fit inside its parent node (E1). Query result
    /// sets are identical; the order in which <c>QueryAabb</c> enumerates them may differ from stock, so server content
    /// that takes "the first entity found" may pick a different one among equals.
    /// </summary>
    public static readonly CVarDef<bool> LookupInPlaceRefit =
        CVarDef.Create("simserver.lookup_inplace_refit", false, CVar.SERVERONLY);

    /// <summary>Profiler zones cost nothing while the profiler and Tracy are off (E5).</summary>
    public static readonly CVarDef<bool> ProfilerZeroCost =
        CVarDef.Create("simserver.profiler_zero_cost", false, CVar.SERVERONLY);

    /// <summary>Event tables hash <see cref="System.Type"/> keys by type handle (E3). Read once at startup.</summary>
    public static readonly CVarDef<bool> EventTypeHandleKeys =
        CVarDef.Create("simserver.event_type_handle_keys", false, CVar.SERVERONLY);

    /// <summary>Directed event dispatch calls the handler cached in the entity's event table entry (E4).</summary>
    public static readonly CVarDef<bool> EventCachedHandlers =
        CVarDef.Create("simserver.event_cached_handlers", false, CVar.SERVERONLY);
}

internal static class ServerSimulationEnhancedSetup
{
    /// <summary>Called once during server startup, before the entity manager and event bus are created.</summary>
    public static void Apply(IConfigurationManager cfg, ProfManager prof)
    {
        cfg.OnValueChanged(ServerSimCVars.ProfilerZeroCost, v => prof.ZeroCostGuards = v, true);

        // The process-wide switches are only written when the operator enables them (or changes them later), so a
        // server started next to a client in one process does not reset the client's settings at startup.
        cfg.OnValueChanged(ServerSimCVars.LookupInPlaceRefit, v => SimOptions.LookupInPlaceRefit = v);
        cfg.OnValueChanged(ServerSimCVars.EventCachedHandlers, v => SimOptions.EventCachedHandlers = v);
        if (cfg.GetCVar(ServerSimCVars.LookupInPlaceRefit))
            SimOptions.LookupInPlaceRefit = true;
        if (cfg.GetCVar(ServerSimCVars.EventCachedHandlers))
            SimOptions.EventCachedHandlers = true;

        // Event bus tables are built with the comparer chosen here; changing it later has no effect.
        if (cfg.GetCVar(ServerSimCVars.EventTypeHandleKeys))
            SimOptions.EventTypeHandleKeys = true;
    }
}
