using System;
using Robust.Shared.Timing;

namespace Robust.Client.GameStates;

/// <summary>Tracks the arrival phase of the authoritative tick stream, smoothing packet-to-packet jitter.</summary>
internal struct SnapshotPlayoutClock
{
    private GameTick _latest;
    private double _phase;

    public void Observe(GameTick tick, double now, double period)
    {
        if (period <= 0 || tick <= _latest)
            return;
        var predicted = _phase + (tick.Value - (double) _latest.Value) * period;
        var error = now - predicted;
        _phase = _latest == GameTick.Zero || Math.Abs(error) > 4 * period
            ? now
            : predicted + Math.Clamp(error, -period, period) / 8;
        _latest = tick;
    }

    public float Adjustment(GameTick applied, double lastTick, double period, int extraBuffer, bool shortRoundTrip)
    {
        if (_latest == GameTick.Zero || period <= 0)
            return 0;
        // Schedule the next simulation tick against the smoothed server phase. The accumulated
        // engine clock is the origin of the next tick, even when the previous frame ran late.
        // A sub-tick round trip has room for a deeper cushion and gentler clock corrections.
        var cushion = shortRoundTrip ? .65 : .2;
        var limit = shortRoundTrip ? .035 : .25;
        var next = _phase + (applied.Value + 1.0 - _latest.Value + extraBuffer + cushion) * period;
        return (float) Math.Clamp(1 - (next - lastTick) / period, -limit, limit);
    }
}
