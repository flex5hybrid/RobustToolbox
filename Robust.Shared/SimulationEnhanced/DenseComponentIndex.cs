using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Utility;

namespace Robust.Shared.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced (ECS storage prototype): a lookup mirror of one per-type component dictionary, indexed
/// directly by <see cref="EntityUid.Id"/>.
/// </summary>
/// <remarks>
/// <para>
/// The dictionary stays the owner of the data and the only thing anybody enumerates, so enumeration order is the
/// stock one. This index only answers "which component object is stored for this uid", and it holds exactly the
/// same entries as the dictionary: <see cref="EntityManager"/> updates both at the same three places (add, remove,
/// clear). Debug builds assert that both give the same answer on every lookup.
/// </para>
/// <para>
/// Entity ids are handed out sequentially and never reused within a process, so the array grows up to the highest
/// id that ever held the component: 8 bytes per id, rounded up to a power of two. It is never shrunk.
/// </para>
/// </remarks>
internal sealed class DenseComponentIndex
{
    private const int InitialCapacity = 1024;

    private IComponent?[] _items = new IComponent?[InitialCapacity];

    /// <summary>Number of non-null slots, kept for tests and diagnostics.</summary>
    public int Count { get; private set; }

    /// <summary>Length of the backing array, for memory accounting.</summary>
    public int Capacity => _items.Length;

    /// <summary>
    /// The lookup used by <see cref="EntityManager"/> and <see cref="EntityQuery{TComp1}"/>: the index when the type
    /// has one, otherwise the stock dictionary lookup.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGet(
        Dictionary<EntityUid, IComponent> dict,
        DenseComponentIndex? dense,
        EntityUid uid,
        [NotNullWhen(true)] out IComponent? component)
    {
        if (dense == null)
            return dict.TryGetValue(uid, out component);

        var found = dense.TryGetValue(uid, out component);
#if DEBUG
        var expectedFound = dict.TryGetValue(uid, out var expected);
        DebugTools.Assert(found == expectedFound && ReferenceEquals(component, expected),
            $"Dense component index out of sync with the component dictionary for {uid}.");
#endif
        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(EntityUid uid, [NotNullWhen(true)] out IComponent? component)
    {
        var items = _items;
        var id = uid.Id;
        // The unsigned compare also rejects negative ids.
        if ((uint) id < (uint) items.Length)
        {
            var stored = items[id];
            if (stored != null)
            {
                component = stored;
                return true;
            }
        }

        component = null;
        return false;
    }

    /// <summary>Mirrors <c>dict[uid] = component</c>.</summary>
    public void Set(EntityUid uid, IComponent component)
    {
        var id = uid.Id;
        if (id < 0)
            throw new ArgumentOutOfRangeException(nameof(uid), uid, "Entity ids are non-negative.");

        if (id >= _items.Length)
            Array.Resize(ref _items, MathHelper.NextPowerOfTwo(id));

        ref var slot = ref _items[id];
        if (slot == null)
            Count++;
        slot = component;
    }

    /// <summary>Mirrors <c>dict.Remove(uid)</c>.</summary>
    public void Remove(EntityUid uid)
    {
        var id = uid.Id;
        if ((uint) id >= (uint) _items.Length)
            return;

        ref var slot = ref _items[id];
        if (slot != null)
            Count--;
        slot = null;
    }

    /// <summary>Mirrors <c>dict.Clear()</c>. Keeps the array.</summary>
    public void Clear()
    {
        Array.Clear(_items);
        Count = 0;
    }

    /// <summary>Rebuilds the index from the dictionary it mirrors.</summary>
    public void Fill(Dictionary<EntityUid, IComponent> source)
    {
        Clear();
        foreach (var (uid, comp) in source)
        {
            Set(uid, comp);
        }
    }

    /// <summary>
    /// True if this index holds exactly the entries of <paramref name="source"/>. Linear in the array length;
    /// for tests only.
    /// </summary>
    public bool Mirrors(Dictionary<EntityUid, IComponent> source)
    {
        if (Count != source.Count)
            return false;

        foreach (var (uid, comp) in source)
        {
            if (!TryGetValue(uid, out var mine) || !ReferenceEquals(mine, comp))
                return false;
        }

        return true;
    }
}
