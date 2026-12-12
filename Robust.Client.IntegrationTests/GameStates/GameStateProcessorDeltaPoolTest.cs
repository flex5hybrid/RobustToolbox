using Moq;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Client.Timing;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Log;
using Robust.Shared.Physics.Components;
using Robust.Shared.SimulationEnhanced;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Client.GameStates;

/// <summary>
/// RuCM Simulation Enhanced (B3): pooled delta states go back to the pool only when their state has left the
/// buffer (after being applied or superseded) and only with <see cref="SimCVars.StateDeltaPooling"/> on.
/// </summary>
[TestFixture, NonParallelizable, TestOf(typeof(GameStateProcessor))]
internal sealed class GameStateProcessorDeltaPoolTest
{
    [SetUp]
    [TearDown]
    public void Reset()
    {
        SimOptions.StateDeltaPooling = false;
        DeltaStatePools.Clear();
    }

    /// <summary>
    /// A state leaves the buffer on the call after it was applied and is held one more call before its deltas are
    /// pooled. Returns the pool size after the last applied tick and after one more processing call.
    /// </summary>
    [Test]
    [TestCase(true, ExpectedResult = new[] { 1, 2 })]
    [TestCase(false, ExpectedResult = new[] { 0, 0 })]
    public int[] AppliedStatesReturnTheirDeltasOneCallLater(bool pooling)
    {
        SimOptions.StateDeltaPooling = pooling;
        var (timing, processor) = Setup();
        ApplyFullAndDeltas(timing, processor);

        // The full state 0->1 is held as LastFullState, not buffered, so it is never retired.
        // 1->2 left the buffer while 2->3 was fetched and was released on the next call; 2->3 left the buffer on the
        // last call and is still retired; 3->4 is current.
        var afterApply = DeltaStatePool<TransformComponentDeltaState>.Count;

        timing.LastProcessedTick = timing.LastRealTick = new GameTick(4);
        processor.TryGetServerState(out _, out _);
        // Every retired state also carried a physics delta; both pools move together.
        Assert.That(DeltaStatePool<PhysicsComponentDeltaState>.Count, Is.EqualTo(DeltaStatePool<TransformComponentDeltaState>.Count));
        return new[] { afterApply, DeltaStatePool<TransformComponentDeltaState>.Count };
    }

    /// <summary>Reconnect / full state reset: retired states are dropped, never returned.</summary>
    [Test]
    public void ResetDropsRetiredStates()
    {
        SimOptions.StateDeltaPooling = true;
        var (timing, processor) = Setup();
        ApplyFullAndDeltas(timing, processor);
        Assert.That(DeltaStatePool<TransformComponentDeltaState>.Count, Is.EqualTo(1));

        processor.Reset();
        timing.LastProcessedTick = timing.LastRealTick = new GameTick(4);
        processor.TryGetServerState(out _, out _);
        Assert.That(DeltaStatePool<TransformComponentDeltaState>.Count, Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void FullRequestOrToggleDropsPendingReturns(bool resync)
    {
        SimOptions.StateDeltaPooling = true;
        var (timing, processor) = Setup();
        ApplyFullAndDeltas(timing, processor);
        DeltaStatePools.Clear();
        if (resync)
            processor.OnFullStateRequested(new GameTick(4));
        else
            processor.InvalidateRetired();
        timing.LastProcessedTick = timing.LastRealTick = new GameTick(4);
        processor.TryGetServerState(out _, out _);
        Assert.That(DeltaStatePool<TransformComponentDeltaState>.Count, Is.Zero);
        Assert.That(DeltaStatePool<PhysicsComponentDeltaState>.Count, Is.Zero);
    }

    private static void ApplyFullAndDeltas(IClientGameTiming timing, GameStateProcessor processor)
    {
        var full = State(0, 1, out _);
        processor.AddNewState(full);
        processor.AddNewState(State(1, 2, out _));
        processor.AddNewState(State(2, 3, out _));
        processor.AddNewState(State(3, 4, out _));

        // Apply the full state, then the deltas one tick at a time; every call drops the states already applied.
        timing.LastProcessedTick = new GameTick(0);
        Assert.That(processor.TryGetServerState(out var cur, out _), Is.True);
        Assert.That(cur, Is.SameAs(full));
        processor.OnFullStateReceived();

        for (uint tick = 1; tick <= 3; tick++)
        {
            timing.LastProcessedTick = timing.LastRealTick = new GameTick(tick);
            Assert.That(processor.TryGetServerState(out cur, out _), Is.True);
            Assert.That(cur!.ToSequence.Value, Is.EqualTo(tick + 1));
        }
    }

    private static GameState State(uint from, uint to, out TransformComponentDeltaState delta)
    {
        delta = new TransformComponentDeltaState { ChangedFields = 1, LocalPosition = new(to, to) };
        var change = new ComponentChange(1, delta, new GameTick(to));
        var physics = new ComponentChange(2, new PhysicsComponentDeltaState { ChangedFields = 1 }, new GameTick(to));
        var entity = new EntityState(new NetEntity(1), new[] { change, physics }, new GameTick(to));
        return new GameState(new GameTick(from), new GameTick(to), 0, new[] { entity }, default, default);
    }

    private static (IClientGameTiming timing, GameStateProcessor processor) Setup()
    {
        var timingMock = new Mock<IClientGameTiming>();
        timingMock.SetupProperty(p => p.CurTick);
        timingMock.SetupProperty(p => p.LastProcessedTick);
        timingMock.SetupProperty(p => p.LastRealTick);
        timingMock.SetupProperty(p => p.TickTimingAdjustment);
        var processor = new GameStateProcessor(new Mock<IClientGameStateManager>().Object, timingMock.Object, new Mock<ISawmill>().Object);
        return (timingMock.Object, processor);
    }
}
