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

    /// <summary>
    /// EXPERIMENTAL (rucm/exp-physics-fat-aabb): margin by which physics broadphase leaves are enlarged ("fat"
    /// AABBs, as in Box2D). A moving fixture is reinserted only when its bounds leave the fat box. 0 = stock.
    /// Changes the shape of the physics trees and therefore the order of new contacts: client and server must use
    /// the same value. Process-wide; in SimBench the in-process server and client share it.
    /// </summary>
    public static float PhysicsFatAabbMargin;
}
