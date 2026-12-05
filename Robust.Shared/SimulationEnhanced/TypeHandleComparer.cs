using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Robust.Shared.SimulationEnhanced;

/// <summary>
/// Equality comparer for runtime <see cref="Type"/> keys that hashes the type handle (method table pointer) instead
/// of calling <see cref="object.GetHashCode"/>. For <c>RuntimeType</c> the default hash goes through
/// <c>RuntimeHelpers.GetHashCode</c>, which takes a slow sync-block path for type objects. Equality is reference
/// equality, which is what the default comparer does for runtime types too.
/// </summary>
public sealed class TypeHandleComparer : IEqualityComparer<Type>
{
    public static readonly TypeHandleComparer Instance = new();

    /// <summary>The comparer to use for event-type keyed tables, or null for the default.</summary>
    public static IEqualityComparer<Type>? ForEventTables => SimOptions.EventTypeHandleKeys ? Instance : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(Type? x, Type? y) => ReferenceEquals(x, y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetHashCode(Type obj)
    {
        var h = (ulong)obj.TypeHandle.Value;
        // Method tables are pointer aligned; fold the high bits in.
        return (int)(h >> 3) ^ (int)(h >> 35);
    }
}
