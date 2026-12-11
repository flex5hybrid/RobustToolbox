using System.Collections;
using System.Numerics;
using Robust.Shared.Maths;

namespace Robust.Shared3D;

/// <summary>Immutable world-space colliders with a bounding volume hierarchy shared by players and cameras.</summary>
public sealed class StaticCollisionIndex3D : IReadOnlyList<Box3>
{
    internal const int LeafSize = 8;
    private readonly Box3[] _bounds;
    private readonly int[] _order;
    private readonly Node[] _nodes;

    public int Count => _bounds.Length;
    public Box3 this[int index] => _bounds[index];

    public StaticCollisionIndex3D(IEnumerable<Box3> bounds)
    {
        _bounds = bounds.ToArray();
        _order = Enumerable.Range(0, _bounds.Length).ToArray();
        var nodes = new List<Node>();
        var comparers = Enumerable.Range(0, 3).Select(axis =>
            Comparer<int>.Create((a, b) => _bounds[a].Center[axis].CompareTo(_bounds[b].Center[axis]))).ToArray();
        if (Count > 0)
            Build(0, Count, nodes, comparers);
        _nodes = nodes.ToArray();
    }

    private readonly record struct Node(Box3 Bounds, int Start, int Count, int Left, int Right);

    private int Build(int start, int count, List<Node> nodes, Comparer<int>[] comparers)
    {
        var box = _bounds[_order[start]];
        for (var i = start + 1; i < start + count; i++)
            box = box.Union(_bounds[_order[i]]);

        var nodeIndex = nodes.Count;
        nodes.Add(new Node(box, start, count, -1, -1));
        if (count > LeafSize)
        {
            var size = box.Size;
            var axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
            Array.Sort(_order, start, count, comparers[axis]);
            var half = count / 2;
            var left = Build(start, half, nodes, comparers);
            var right = Build(start + half, count - half, nodes, comparers);
            nodes[nodeIndex] = new Node(box, start, 0, left, right);
        }

        return nodeIndex;
    }

    /// <summary>Find potentially overlapping colliders, ordered as they appeared in the world definition.</summary>
    public void Query(Box3 box, List<int> results)
    {
        results.Clear();
        if (_nodes.Length == 0)
            return;

        Query(0, box, results);
        results.Sort();
    }

    private void Query(int index, Box3 box, List<int> results)
    {
        ref readonly var node = ref _nodes[index];
        if (!node.Bounds.Intersects(box))
            return;

        if (node.Count == 0)
        {
            Query(node.Left, box, results);
            Query(node.Right, box, results);
            return;
        }

        for (var i = node.Start; i < node.Start + node.Count; i++)
        {
            var id = _order[i];
            if (_bounds[id].Intersects(box))
                results.Add(id);
        }
    }

    public bool TryRayCast(Ray3 ray, float maxDistance, out float distance)
    {
        distance = maxDistance;
        return _nodes.Length > 0 && RayCast(0, ray, ref distance);
    }

    private bool RayCast(int index, Ray3 ray, ref float nearest)
    {
        ref readonly var node = ref _nodes[index];
        if (!ray.TryIntersect(node.Bounds, out var entry) || entry > nearest)
            return false;

        if (node.Count == 0)
        {
            var hitLeft = RayCast(node.Left, ray, ref nearest);
            return RayCast(node.Right, ray, ref nearest) || hitLeft;
        }

        var hit = false;
        for (var i = node.Start; i < node.Start + node.Count; i++)
        {
            if (ray.TryIntersect(_bounds[_order[i]], out entry) && entry <= nearest)
            {
                hit = true;
                nearest = entry;
            }
        }

        return hit;
    }

    public IEnumerator<Box3> GetEnumerator() => ((IEnumerable<Box3>) _bounds).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
