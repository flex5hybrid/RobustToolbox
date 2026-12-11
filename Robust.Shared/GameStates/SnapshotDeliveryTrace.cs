using System;
using System.Diagnostics.Tracing;

namespace Robust.Shared.GameStates;

[EventSource(Name = "Robust.SnapshotDelivery")]
internal sealed class SnapshotDeliveryTrace : EventSource
{
    public static readonly SnapshotDeliveryTrace Log = new();

    [Event(1)]
    public void Captured(Guid session, uint fromTick, uint toTick, int entityCount)
        => WriteEvent(1, session, fromTick, toTick, entityCount);

    [Event(2)]
    public void Submitted(Guid session, uint toTick, int payloadBytes, int transportResult)
        => WriteEvent(2, session, toTick, payloadBytes, transportResult);

    [Event(3)]
    public void Buffered(Guid session, uint fromTick, uint toTick, bool accepted)
        => WriteEvent(3, session, fromTick, toTick, accepted);

    [Event(4)]
    public void Applied(Guid session, uint toTick) => WriteEvent(4, session, toTick);

    [Event(5)]
    public void Deferred(Guid session, uint toTick, long outstandingBytes)
        => WriteEvent(5, session, toTick, outstandingBytes);

    [Event(6)]
    public void InputIssued(Guid session, uint sequence) => WriteEvent(6, session, sequence);

    [Event(7)]
    public void InputConfirmed(Guid session, uint sequence) => WriteEvent(7, session, sequence);
}
