using System.Runtime.CompilerServices;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

/// <summary>Proves which ticks reached the transport, including gaps due to deferral or failure.</summary>
internal struct SubmittedSnapshotHistory
{
    [InlineArray(64)]
    private struct Slots { private GameTick _first; }
    private Slots _recent;
    private GameTick _checkpoint;
    public GameTick Latest { get; private set; }

    public void Record(GameTick tick, GameTick acknowledged)
    {
        ref var slot = ref _recent[(int) (tick.Value % 64)];
        if (_checkpoint <= acknowledged && slot > acknowledged)
            _checkpoint = slot;
        slot = Latest = tick;
    }

    public readonly GameTick Resolve(GameTick received)
    {
        if (received > Latest)
            return default;
        if (_recent[(int) (received.Value % 64)] == received)
            return received;
        // A very slow peer can still advance conservatively after its exact entry expires.
        return _checkpoint <= received ? _checkpoint : default;
    }
}
