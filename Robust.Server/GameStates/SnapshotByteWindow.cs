using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

/// <summary>
/// Bounded bookkeeping for a slow client's unacknowledged encoded bytes. A checkpoint and
/// everything after it form two batches. A partial ACK conservatively retains the rest of
/// its batch until an ACK covers its end, regardless of how far behind the client falls.
/// </summary>
internal struct SnapshotByteWindow
{
    private GameTick _checkpoint;
    private GameTick _latest;
    private long _checkpointBytes;
    private long _laterBytes;

    public readonly long Outstanding => _checkpointBytes + _laterBytes;

    public void Record(GameTick tick, int bytes)
    {
        if (_checkpointBytes == 0)
        {
            _checkpoint = tick;
            _checkpointBytes = bytes;
        }
        else
            _laterBytes += bytes;
        _latest = tick;
    }

    public void Acknowledge(GameTick tick)
    {
        if (tick >= _latest)
            this = default;
        else if (tick >= _checkpoint)
        {
            _checkpoint = _latest;
            _checkpointBytes = _laterBytes;
            _laterBytes = 0;
        }
    }

    internal static bool IsMovementOnly(GameState state)
    {
        const ulong poseFields = (1UL << SharedTransformSystem.TransformLocalPositionIndex)
                                  | (1UL << SharedTransformSystem.TransformLocalRotationIndex);
        if (state.FromSequence == GameTick.Zero || state.EntityDeletions.Span.Length != 0 ||
            state.PlayerStates.Span.Length != 0 || state.EntityStates.Span.Length == 0)
            return false;

        foreach (var entity in state.EntityStates.Span)
        {
            if (entity.NetComponents != null || entity.ComponentChanges.Span.Length != 1)
                return false;
            if (entity.ComponentChanges.Span[0].State is not TransformComponentDeltaState delta ||
                delta.ChangedFields == 0 || (delta.ChangedFields & ~poseFields) != 0)
                return false;
        }
        return true;
    }
}
