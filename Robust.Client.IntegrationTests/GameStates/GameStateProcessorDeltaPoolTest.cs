using Moq;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Client.Timing;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Log;
using Robust.Shared.SimulationEnhanced;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Client.GameStates;

/// <summary>
/// RuCM Simulation Enhanced (B3): transform delta states go back to the pool only when their state has left the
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
        TransformDeltaStatePool.Clear();
    }

    [Test]
    [TestCase(true, ExpectedResult = 2)]
    [TestCase(false, ExpectedResult = 0)]
    public int AppliedStatesReturnTheirDeltas(bool pooling)
    {
        SimOptions.StateDeltaPooling = pooling;
        var (timing, processor) = Setup();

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

        // The full state 0->1 is held as LastFullState, not buffered, so it never reaches the recycle path.
        // 1->2 and 2->3 have left the buffer after being applied; 3->4 is current and stays.
        return TransformDeltaStatePool.Count;
    }

    private static GameState State(uint from, uint to, out TransformComponentDeltaState delta)
    {
        delta = new TransformComponentDeltaState { ChangedFields = 1, LocalPosition = new(to, to) };
        var change = new ComponentChange(1, delta, new GameTick(to));
        var entity = new EntityState(new NetEntity(1), new[] { change }, new GameTick(to));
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
