using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Timing;
using Snapshot = Robust.Shared.GameStates.GameState;

namespace Robust.UnitTesting.Shared.GameState;

public sealed class SnapshotByteWindowTest
{
    [Test]
    public void PartialAndOldAcksDoNotReleaseNewerBytes()
    {
        var window = new SnapshotByteWindow();
        window.Record(new(3), 100);
        window.Record(new(5), 120);
        window.Record(new(6), 140);
        window.Acknowledge(new(2));
        Assert.That(window.Outstanding, Is.EqualTo(360));
        window.Acknowledge(new(5));
        Assert.That(window.Outstanding, Is.EqualTo(260));
        window.Record(new(9), 50);
        window.Acknowledge(new(3));
        Assert.That(window.Outstanding, Is.EqualTo(310));
        window.Acknowledge(new(6));
        Assert.That(window.Outstanding, Is.EqualTo(50));
        window.Acknowledge(new(9));
        Assert.That(window.Outstanding, Is.Zero);
    }

    [Test]
    public void OnlySubmittedTicksAdvanceTheBaselineIncludingAfterHistoryEviction()
    {
        var history = new SubmittedSnapshotHistory();
        for (uint tick = 2; tick <= 202; tick += 2)
            history.Record(new(tick), default);
        Assert.That(history.Resolve(new(204)), Is.EqualTo(GameTick.Zero));
        Assert.That(history.Resolve(new(200)), Is.EqualTo(new GameTick(200)));
        Assert.That(history.Resolve(new(199)), Is.EqualTo(new GameTick(2)));
        Assert.That(history.Resolve(new(22)), Is.EqualTo(new GameTick(2)));
        history.Record(new(204), new(2));
        Assert.That(history.Resolve(new(199)), Is.EqualTo(new GameTick(140)));
    }

    [Test]
    public void OnlyAbsolutePoseUpdatesCanBeRebuiltNextTick()
    {
        var delta = new TransformComponentDeltaState { ChangedFields = 1UL << SharedTransformSystem.TransformLocalPositionIndex };
        var entity = new EntityState(new(7), new ComponentChange[] { new(1, delta, new(5)) }, new(5));
        var entities = new[] { entity };
        Snapshot State(uint from = 3, bool player = false, bool deletion = false)
            => new(new(from), new(5), 0, entities, player ? new[] { new SessionState() } : Array.Empty<SessionState>(),
                deletion ? new[] { new NetEntity(10) } : Array.Empty<NetEntity>());

        Assert.That(SnapshotByteWindow.IsMovementOnly(State()), Is.True);
        delta.ChangedFields |= 1UL << SharedTransformSystem.TransformLocalRotationIndex;
        Assert.That(SnapshotByteWindow.IsMovementOnly(State()), Is.True);
        Assert.That(SnapshotByteWindow.IsMovementOnly(State(from: 0)), Is.False);
        Assert.That(SnapshotByteWindow.IsMovementOnly(State(player: true)), Is.False);
        Assert.That(SnapshotByteWindow.IsMovementOnly(State(deletion: true)), Is.False);
        entity.NetComponents = new();
        Assert.That(SnapshotByteWindow.IsMovementOnly(State()), Is.False);
        entity.NetComponents = null;
        delta.ChangedFields |= 1UL << SharedTransformSystem.TransformParentIndex;
        Assert.That(SnapshotByteWindow.IsMovementOnly(State()), Is.False);
        delta.ChangedFields = 1UL << SharedTransformSystem.TransformAnchoredIndex;
        Assert.That(SnapshotByteWindow.IsMovementOnly(State()), Is.False);
        delta.ChangedFields = 0;
        Assert.That(SnapshotByteWindow.IsMovementOnly(State()), Is.False);
    }
}
