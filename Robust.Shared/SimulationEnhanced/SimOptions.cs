namespace Robust.Shared.SimulationEnhanced;

/// <summary>
/// Process-wide state of the Simulation Enhanced switches. Defaults are the stock engine behaviour; the client
/// applies <see cref="SimCVars"/> at startup. A dedicated server never changes them.
/// </summary>
public static class SimOptions
{
    /// <see cref="SimCVars.LookupInPlaceRefit"/>
    public static volatile bool LookupInPlaceRefit;

    /// <see cref="SimCVars.EventTypeHandleKeys"/>
    public static volatile bool EventTypeHandleKeys;

    /// <see cref="SimCVars.EventCachedHandlers"/>
    public static volatile bool EventCachedHandlers;

    /// <see cref="SimCVars.StateDeltaPooling"/>
    public static volatile bool StateDeltaPooling;

    /// <see cref="SimCVars.EntityStatePooling"/>
    public static volatile bool EntityStatePooling;

    /// <see cref="SimCVars.DenseCoreComponentIndex"/>
    public static volatile bool DenseCoreComponentIndex;
}
