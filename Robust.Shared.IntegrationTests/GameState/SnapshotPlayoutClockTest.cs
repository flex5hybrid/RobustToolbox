using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class SnapshotPlayoutClockTest
{
    private const double Period = 1.0 / 30;

    [TestCase(true, .65)]
    [TestCase(false, .20)]
    public void OnTimePlaybackHasNoAdjustment(bool shortRoundTrip, double cushion)
    {
        var clock = new SnapshotPlayoutClock();
        var tick = new GameTick(100);
        clock.Observe(tick, 10, Period);
        Assert.That(clock.Adjustment(tick, 10 + Period * cushion, Period, 0, shortRoundTrip),
            Is.EqualTo(0).Within(1e-5));
        clock.Observe(new GameTick(99), 15, Period);
        Assert.That(clock.Adjustment(tick, 10 + Period * cushion, Period, 0, shortRoundTrip),
            Is.EqualTo(0).Within(1e-5));
    }

    [TestCase(true, .035)]
    [TestCase(false, .25)]
    public void ClockResetAndCorrectionAreBounded(bool shortRoundTrip, double limit)
    {
        var clock = new SnapshotPlayoutClock();
        Assert.That(clock.Adjustment(new GameTick(1), 0, Period, 0, shortRoundTrip), Is.Zero);
        clock.Observe(new GameTick(1), 5, Period);
        clock.Observe(new GameTick(2), 25, Period);
        var tick = new GameTick(2);
        Assert.That(clock.Adjustment(tick, 10, Period, 0, shortRoundTrip), Is.EqualTo(-limit).Within(1e-6));
        Assert.That(clock.Adjustment(tick, 40, Period, 0, shortRoundTrip), Is.EqualTo(limit).Within(1e-6));
        Assert.That(clock.Adjustment(tick, 25, 0, 0, shortRoundTrip), Is.Zero);
    }
}
