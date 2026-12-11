using System;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Shared.Network.Messages;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class MovementShardTest
{
    private const int Size = 300;
    private static readonly byte[] Data = MakeData();

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void InterleavedAndDuplicatedPartsRecoverTheExactBytes(int missing)
    {
        var receiver = new MovementShardReceiver();
        byte[]? completed = null;
        foreach (var index in new[] { 2, 0, 3, 1 })
        {
            if (index == missing)
                continue;
            var shard = Part(100, index);
            completed ??= receiver.Receive(shard);
            Assert.That(receiver.Receive(shard), Is.Null);
            receiver.Receive(Part(101, 2));
        }
        Assert.That(completed, Is.EqualTo(Data));
        Assert.That(receiver.Receive(Part(100, missing)), Is.Null);
    }

    [Test]
    public void MissingTwoPartsCannotCompleteOrEvictNewerSnapshot()
    {
        var receiver = new MovementShardReceiver();
        Assert.That(receiver.Receive(Part(100, 0)), Is.Null);
        Assert.That(receiver.Receive(Part(100, 3)), Is.Null);
        Assert.That(receiver.Receive(Part(116, 0)), Is.Null);
        Assert.That(receiver.Receive(Part(100, 1)), Is.Null);
        Assert.That(receiver.Receive(Part(116, 2)), Is.Null);
        Assert.That(receiver.Receive(Part(116, 3)), Is.EqualTo(Data));
        receiver.Clear();
        Assert.That(receiver.Receive(Part(100, 0)), Is.Null);
        Assert.That(receiver.Receive(Part(100, 1)), Is.Null);
        Assert.That(receiver.Receive(Part(100, 2)), Is.EqualTo(Data));
    }

    private static MsgMovementShard Part(uint tick, int index)
    {
        var shard = new MsgMovementShard
        {
            Tick = tick, PartSize = Size, PackedSize = (ushort) Data.Length, ExpandedSize = 4096, Index = (byte) index
        };
        if (index < shard.Count)
            shard.Payload = new ArraySegment<byte>(Data, index * Size, shard.Length(index));
        else
        {
            var parity = new byte[Size];
            for (var i = 0; i < Data.Length; i++)
                parity[i % Size] ^= Data[i];
            shard.Payload = parity;
        }
        return shard;
    }

    private static byte[] MakeData()
    {
        var data = new byte[725];
        new Random(41).NextBytes(data);
        return data;
    }
}
