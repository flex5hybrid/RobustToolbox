using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Robust.Shared.GameObjects;

namespace Robust.Shared.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced (B3): reuses <see cref="TransformComponentDeltaState"/> objects received in game states.
/// </summary>
/// <remarks>
/// The game state deserializer takes its delta objects from here; with an empty pool that is exactly the stock
/// <c>GetUninitializedObject</c>. Objects come back only from the client's game state buffer, after the state that
/// carried them has been applied and dropped (see <see cref="SimCVars.StateDeltaPooling"/>). A returned object is
/// cleared to the all-zero state of a freshly created one, so wire format, serializer hash and behaviour are
/// unchanged; only where the object's memory comes from differs.
/// Deserialization may run off the main thread (replay loading), so access is locked.
/// </remarks>
internal static class TransformDeltaStatePool
{
    /// <summary>Upper bound of pooled objects (≈ 0.9 MB); the rest are left to the GC.</summary>
    public const int MaxPooled = 16384;

    private static readonly object Lock = new();
    private static readonly Stack<TransformComponentDeltaState> Free = new();

    public static int Count
    {
        get
        {
            lock (Lock)
            {
                return Free.Count;
            }
        }
    }

    public static TransformComponentDeltaState Rent()
    {
        lock (Lock)
        {
            if (Free.TryPop(out var state))
                return state;
        }

        return (TransformComponentDeltaState) RuntimeHelpers.GetUninitializedObject(typeof(TransformComponentDeltaState));
    }

    public static void Return(TransformComponentDeltaState state)
    {
        state.ResetForPool();
        lock (Lock)
        {
            if (Free.Count < MaxPooled)
                Free.Push(state);
        }
    }

    internal static void Clear()
    {
        lock (Lock)
        {
            Free.Clear();
        }
    }
}
