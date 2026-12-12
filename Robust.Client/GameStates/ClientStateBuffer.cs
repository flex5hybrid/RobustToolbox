using System.Collections.Generic;
using Robust.Shared.GameStates;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Client.GameStates;

/// <summary>Maintains packet order and an optional packed projection of immutable tick ranges.</summary>
internal sealed class ClientStateBuffer
{
    private readonly List<GameState> _packets = new();
    private List<StateTicks>? _ticks;

    public int Count => _packets.Count;
    public GameState this[int index] => _packets[index];

    public bool Compact
    {
        get => _ticks != null;
        set
        {
            if (value == Compact)
                return;

            if (!value)
            {
                _ticks = null;
                return;
            }

            var ticks = new List<StateTicks>(_packets.Capacity);
            foreach (var packet in _packets)
                ticks.Add(new StateTicks(packet.FromSequence, packet.ToSequence));
            _ticks = ticks;
        }
    }

    public StateTicks GetTicks(int index)
    {
        if (_ticks != null)
            return _ticks[index];

        var packet = _packets[index];
        return new StateTicks(packet.FromSequence, packet.ToSequence);
    }

    public void EnsureCapacity(int size)
    {
        _packets.EnsureCapacity(size);
        _ticks?.EnsureCapacity(size);
    }

    public void Add(GameState packet)
    {
        if (_ticks != null)
        {
            EnsureCapacity(_packets.Count + 1);
            _ticks.Add(new StateTicks(packet.FromSequence, packet.ToSequence));
        }

        _packets.Add(packet);
    }

    public void RemoveSwap(int index)
    {
        _packets.RemoveSwap(index);
        _ticks?.RemoveSwap(index);
    }

    public void Clear()
    {
        _packets.Clear();
        _ticks?.Clear();
    }

    internal readonly record struct StateTicks(GameTick From, GameTick To);
}
