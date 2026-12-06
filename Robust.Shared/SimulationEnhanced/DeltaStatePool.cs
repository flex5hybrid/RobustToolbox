using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Robust.Shared.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced (B3): a component delta state that <see cref="DeltaStatePool{T}"/> may reuse.
/// </summary>
/// <remarks>
/// Only engine delta states whose every consumer copies values out of them qualify: their game state handler,
/// the client's full-state representation (applies deltas in place and never stores them) and replay recording
/// (serializes synchronously). Content delta states are not pooled.
/// </remarks>
internal interface IPooledDeltaState
{
    /// <summary>Set while the object is in its pool. Not a networked field: never serialized.</summary>
    bool Pooled { get; set; }

    /// <summary>Back to the all-zero state of a freshly deserialized object; every data field must be cleared.</summary>
    void ResetForPool();

    /// <summary>Returns this object to <see cref="DeltaStatePool{T}"/> of its own type.</summary>
    bool ReturnToPool();
}

/// <summary>
/// RuCM Simulation Enhanced (B3): reuses delta state objects received in game states.
/// </summary>
/// <remarks>
/// <para>
/// Ownership. A pooled object has exactly one owner at a time:
/// <list type="number">
/// <item>the pool (after <see cref="Return"/>),</item>
/// <item>the <c>GameState</c> it was deserialized into (after <see cref="Rent"/>), while that state is in the client
/// game state buffer, being applied, or retired,</item>
/// <item>the pool again, once the client game state processor releases the retired state one processing call after it
/// left the buffer. By then the state manager has cleared every per-tick collection that referenced it.</item>
/// </list>
/// Only the game state processor returns objects. Replay loading and recording never do.
/// </para>
/// <para>
/// Threading. The free list is per thread (<see cref="ThreadStaticAttribute"/>): objects are returned on the thread
/// that applies game states, and only a deserializer running on that same thread gets them back. Deserialization on
/// any other thread (replay loading) sees an empty pool and allocates as stock does. No locks.
/// </para>
/// <para>
/// When <see cref="SimOptions.StateDeltaPooling"/> is off, <see cref="Rent"/> costs one static field read on top of the
/// stock allocation, and nothing is ever returned.
/// </para>
/// A returned object is cleared to the all-zero state of a freshly created one, so wire format, serializer hash and
/// behaviour are unchanged; only where the object's memory comes from differs.
/// </remarks>
internal static class DeltaStatePool<T> where T : class, IPooledDeltaState
{
    /// <summary>Upper bound of pooled objects per type and thread; the rest are left to the GC.</summary>
    public const int MaxPooled = 16384;

    [ThreadStatic] private static Stack<T>? _free;

    /// <summary>Pooled objects on the calling thread.</summary>
    public static int Count => _free?.Count ?? 0;

    public static T Rent()
    {
        if (SimOptions.StateDeltaPooling && _free is { Count: > 0 } free)
        {
            var state = free.Pop();
            state.Pooled = false;
            return state;
        }

        return (T) RuntimeHelpers.GetUninitializedObject(typeof(T));
    }

    /// <summary>
    /// Gives <paramref name="state"/> back to the calling thread's pool. Returns false if it was not taken: the pool is
    /// full, or the object is already pooled (a double return, which is ignored instead of handing the same object to
    /// two game states).
    /// </summary>
    public static bool Return(T state)
    {
        var free = _free ??= new Stack<T>();

        if (state.Pooled || free.Count >= MaxPooled)
            return false;

        state.ResetForPool();
        state.Pooled = true;
        free.Push(state);
        return true;
    }

    /// <summary>Drops the calling thread's pool.</summary>
    internal static void Clear()
    {
        if (_free == null)
            return;

        foreach (var state in _free)
        {
            state.Pooled = false;
        }

        _free.Clear();
    }
}

/// <summary>RuCM Simulation Enhanced (B3): operations over every pooled delta state type.</summary>
internal static class DeltaStatePools
{
    /// <summary>Drops the calling thread's pools.</summary>
    public static void Clear()
    {
        DeltaStatePool<GameObjects.TransformComponentDeltaState>.Clear();
        DeltaStatePool<Physics.Components.PhysicsComponentDeltaState>.Clear();
    }
}
