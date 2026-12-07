using Robust.Shared.Configuration;
using Robust.Shared.Profiling;
using Robust.Shared.SimulationEnhanced;

namespace Robust.Client.SimulationEnhanced;

/// <summary>
/// Applies the client-only <see cref="SimCVars"/> switches. Called once during client startup, before the entity
/// manager and event bus are created.
/// </summary>
internal static class SimulationEnhancedSetup
{
    public static void Apply(IConfigurationManager cfg, ProfManager prof)
    {
        cfg.OnValueChanged(SimCVars.LookupInPlaceRefit, v => SimOptions.LookupInPlaceRefit = v, true);
        cfg.OnValueChanged(SimCVars.ProfilerZeroCost, v => prof.ZeroCostGuards = v, true);
        cfg.OnValueChanged(SimCVars.EventCachedHandlers, v => SimOptions.EventCachedHandlers = v, true);
        cfg.OnValueChanged(SimCVars.StateDeltaPooling, v =>
        {
            SimOptions.StateDeltaPooling = v;
            if (!v)
                DeltaStatePools.Clear();
        }, true);
        cfg.OnValueChanged(SimCVars.LerpRollbackExempt, v => SimOptions.LerpRollbackExempt = v, true);
        cfg.OnValueChanged(SimCVars.LerpRestoreDeferred, v => SimOptions.LerpRestoreDeferred = v, true);
        cfg.OnValueChanged(SimCVars.EntityStatePooling, v =>
        {
            SimOptions.EntityStatePooling = v;
            if (!v)
                EntityStatePool.Clear();
        }, true);

        // Event bus tables are built with the comparer chosen here; changing it later has no effect.
        SimOptions.EventTypeHandleKeys = cfg.GetCVar(SimCVars.EventTypeHandleKeys);
    }
}
