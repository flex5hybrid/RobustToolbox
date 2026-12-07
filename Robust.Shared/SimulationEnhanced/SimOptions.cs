namespace Robust.Shared.SimulationEnhanced;

/// <summary>
/// Process-wide state of the Simulation Enhanced switches. Defaults are the stock engine behaviour; the client
/// applies <see cref="SimCVars"/> at startup. A dedicated server never changes them.
/// </summary>
public static class SimOptions
{
    /// <see cref="SimCVars.LookupInPlaceRefit"/>
    public static bool LookupInPlaceRefit;

    /// <see cref="SimCVars.EventTypeHandleKeys"/>
    public static bool EventTypeHandleKeys;

    /// <see cref="SimCVars.EventCachedHandlers"/>
    public static bool EventCachedHandlers;

    /// <see cref="SimCVars.StateDeltaPooling"/>
    public static bool StateDeltaPooling;

    /// <see cref="SimCVars.LerpRollbackExempt"/>
    public static bool LerpRollbackExempt;

    /// <see cref="SimCVars.LerpRestoreDeferred"/>
    public static bool LerpRestoreDeferred;

    /// <see cref="SimCVars.EntityStatePooling"/>
    public static bool EntityStatePooling;
}
