using System;
using System.Collections.Generic;
using System.Numerics;

namespace Robust.Shared.GameObjects;

/// <summary>
/// Every entity with exactly these components shares an archetype.
/// </summary>
internal sealed class Archetype
{
    // Will use Arch at some point; this is just a lightweight one so we can nuke EntityEventTable without a larger query migration.

    /// <summary>
    /// Bit per <see cref="CompIdx.Value"/>.
    /// </summary>
    public readonly ulong[] Mask;

    /// <summary>
    /// The component types in order.
    /// </summary>
    public readonly CompIdx[] Components;

    /// <summary>
    ///<see cref="CompIdx.Value"/> -> archetype index.
    /// </summary>
    public Dictionary<int, int>? AddEdges;
    public Dictionary<int, int>? RemoveEdges;

    public int DispatchIndex = -1;

    public Archetype(ulong[] mask)
    {
        Mask = mask;

        var count = 0;
        foreach (var bits in mask)
            count += BitOperations.PopCount(bits);

        Components = count == 0 ? [] : new CompIdx[count];
        var next = 0;
        for (var word = 0; word < mask.Length; word++)
        {
            var bits = mask[word];
            while (bits != 0)
            {
                Components[next++] = new CompIdx(word * 64 + BitOperations.TrailingZeroCount(bits));
                bits &= bits - 1;
            }
        }
    }

    public bool Has(CompIdx idx)
    {
        var word = idx.Value >> 6;
        return word < Mask.Length && (Mask[word] & (1UL << (idx.Value & 63))) != 0;
    }

    /// <summary>
    /// Returns a trimmed copy of <paramref name="mask"/> with <paramref name="idx"/> set or cleared.
    /// </summary>
    public static ulong[] WithBit(ulong[] mask, CompIdx idx, bool set)
    {
        var word = idx.Value >> 6;
        var bit = 1UL << (idx.Value & 63);
        // Compute the canonical length before copying. Removing a high component
        // can drop several empty words at once.
        var length = mask.Length;
        while (length > 0)
        {
            var last = mask[length - 1];
            if (!set && length - 1 == word)
                last &= ~bit;
            if (last != 0)
                break;
            length--;
        }

        if (set)
            length = Math.Max(length, word + 1);
        if (length == 0)
            return [];

        var result = new ulong[length];
        mask.AsSpan(0, Math.Min(mask.Length, length)).CopyTo(result);

        if (set)
            result[word] |= bit;
        else if (word < result.Length)
            result[word] &= ~bit;

        return result;
    }
}

internal sealed class ArchetypeMaskComparer : IEqualityComparer<ulong[]>
{
    public static readonly ArchetypeMaskComparer Instance = new();

    public bool Equals(ulong[]? x, ulong[]? y) => x.AsSpan().SequenceEqual(y);

    public int GetHashCode(ulong[] obj)
    {
        var hash = new HashCode();
        foreach (var word in obj)
        {
            hash.Add(word);
        }

        return hash.ToHashCode();
    }
}
