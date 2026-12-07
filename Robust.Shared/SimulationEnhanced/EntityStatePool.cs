using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Robust.Shared.GameObjects;

namespace Robust.Shared.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced (N2, <see cref="SimCVars.EntityStatePooling"/>): reuses the <see cref="EntityState"/>
/// objects and <see cref="ComponentChange"/> arrays the client deserializes from every game state.
/// </summary>
/// <remarks>
/// <para>
/// Same ownership as <see cref="DeltaStatePool{T}"/>: a pooled object belongs to the pool, then to the
/// <c>GameState</c> it was deserialized into, then to the pool again once the client game state processor releases
/// the retired state one processing call after it left the buffer. Only the processor returns objects; the last full
/// state is never returned. Nothing outside the state keeps <see cref="EntityState"/> objects or their arrays: the
/// full-state representation stores component states, the per-tick collections of the state manager are cleared
/// before the next application, and replay recording serializes synchronously.
/// </para>
/// <para>
/// Threading: free lists are per thread, as in <see cref="DeltaStatePool{T}"/>. Deserialization on any other thread
/// sees empty lists and allocates as stock does.
/// </para>
/// <para>
/// Only <see cref="ComponentChange"/> arrays of length 1 to <see cref="MaxPooledLength"/> are pooled (one free list
/// per length, since the array length is the component count the consumers iterate). Empty arrays become
/// <see cref="Array.Empty{T}"/>. Longer arrays are allocated as stock does and never returned.
/// </para>
/// </remarks>
internal static class EntityStatePool
{
    public const int MaxPooledLength = 8;
    public const int MaxPooledStates = 16384;
    public const int MaxPooledArraysPerLength = 16384;

    [ThreadStatic] private static Stack<EntityState>? _states;
    [ThreadStatic] private static Stack<ComponentChange[]>?[]? _arrays;

    /// <summary>Pooled entity states on the calling thread.</summary>
    public static int StateCount => _states?.Count ?? 0;

    /// <summary>Pooled arrays of <paramref name="length"/> on the calling thread.</summary>
    public static int ArrayCount(int length) => _arrays?[length]?.Count ?? 0;

    /// <summary>
    /// Factories for <c>NetSerializer.Settings.ObjectFactories</c> (N1): the library's own reader for
    /// <see cref="EntityState"/> takes the object from <see cref="RentState"/>.
    /// </summary>
    public static Dictionary<Type, MethodInfo> ObjectFactories() => new()
    {
        [typeof(EntityState)] = typeof(EntityStatePool).GetMethod(nameof(RentState))!,
    };

    /// <summary>
    /// Factories for <c>NetSerializer.Settings.ArrayFactories</c> (N1): the library's own reader for
    /// <c>ComponentChange[]</c> takes the array from <see cref="RentChanges"/>.
    /// </summary>
    public static Dictionary<Type, MethodInfo> ArrayFactories() => new()
    {
        [typeof(ComponentChange)] = typeof(EntityStatePool).GetMethod(nameof(RentChanges))!,
    };

    /// <summary>Called by the generated reader instead of <c>GetUninitializedObject</c>.</summary>
    public static EntityState RentState()
    {
        if (SimOptions.EntityStatePooling && _states is { Count: > 0 } free)
        {
            var state = free.Pop();
            state.Pooled = false;
            return state;
        }

        return (EntityState) RuntimeHelpers.GetUninitializedObject(typeof(EntityState));
    }

    /// <summary>Called by the generated reader instead of <c>newarr</c>. Contents are all default.</summary>
    public static ComponentChange[] RentChanges(int length)
    {
        if (!SimOptions.EntityStatePooling)
            return new ComponentChange[length];

        if (length == 0)
            return Array.Empty<ComponentChange>();

        if (length <= MaxPooledLength && _arrays?[length] is { Count: > 0 } free)
            return free.Pop();

        return new ComponentChange[length];
    }

    /// <summary>
    /// Gives <paramref name="state"/> and its component change array back to the calling thread's pools. Returns
    /// false for a state that is already pooled (double return, ignored) or that the pool does not take.
    /// </summary>
    public static bool Return(EntityState state)
    {
        if (state.Pooled)
            return false;

        if (state.ComponentChanges.Value is ComponentChange[] { Length: > 0 and <= MaxPooledLength } array)
        {
            _arrays ??= new Stack<ComponentChange[]>?[MaxPooledLength + 1];
            var free = _arrays[array.Length] ??= new Stack<ComponentChange[]>();
            if (free.Count < MaxPooledArraysPerLength)
            {
                // Drop the references to component states; the reader overwrites every element anyway.
                Array.Clear(array);
                free.Push(array);
            }
        }

        state.NetEntity = default;
        state.ComponentChanges = default;
        state.EntityLastModified = default;
        state.NetComponents = null;

        var states = _states ??= new Stack<EntityState>();
        if (states.Count >= MaxPooledStates)
            return false;

        state.Pooled = true;
        states.Push(state);
        return true;
    }

    /// <summary>Drops the calling thread's pools.</summary>
    public static void Clear()
    {
        if (_states != null)
        {
            foreach (var state in _states)
            {
                state.Pooled = false;
            }

            _states.Clear();
        }

        _arrays = null;
    }
}
