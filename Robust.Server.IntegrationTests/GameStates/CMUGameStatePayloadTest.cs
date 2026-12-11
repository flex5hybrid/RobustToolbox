using System;
using System.IO;
using Lidgren.Network;
using Moq;
using NUnit.Framework;
using Robust.Shared.GameStates;
using Robust.Shared.Network.Messages;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class CMUGameStatePayloadTest
{
    private delegate void ReadGameState(Stream stream, out GameState value);

    [TestCase(true, 5)]
    [TestCase(false, 4)]
    public void AckExtensionPreservesTheOriginalTick(bool applied, int expectedBytes)
    {
        var peer = new NetClient(new NetPeerConfiguration("rucm-state-ack-test"));
        var outgoing = peer.CreateMessage();
        new MsgStateAck { Sequence = new(0x10203040), Applied = applied }.WriteToBuffer(outgoing, null!);
        Assert.That(outgoing.LengthBytes, Is.EqualTo(expectedBytes));
        var incoming = (NetIncomingMessage) Activator.CreateInstance(typeof(NetIncomingMessage), nonPublic: true)!;
        incoming.Data = outgoing.Data;
        incoming.LengthBits = outgoing.LengthBits;
        Assert.That(incoming.ReadUInt32(), Is.EqualTo(0x10203040u)); // Original wire reader.
        incoming.Position = 0;
        var decoded = new MsgStateAck();
        decoded.ReadFromBuffer(incoming, null!);
        Assert.That(decoded.Sequence.Value, Is.EqualTo(0x10203040u));
        Assert.That(decoded.Applied, Is.EqualTo(applied));
    }

    [TestCase(128)]
    [TestCase(32768)]
    public void ReadsAStateStartingAfterTheMessageType(int size)
    {
        var payload = new byte[size];
        new System.Random(12).NextBytes(payload);
        using var compressor = new ZStdCompressionContext();
        using var stateStream = new MemoryStream();
        stateStream.Write(payload);
        var state = new GameState(new GameTick(19), new GameTick(20), 0, default, default, default);
        var serializer = new Mock<IRobustSerializer>(MockBehavior.Strict);
        serializer.Setup(s => s.DeserializeDirect(It.IsAny<Stream>(), out state))
            .Callback(new ReadGameState((Stream stream, out GameState decoded) =>
            {
                Assert.That(stream.Position, Is.Zero);
                var actual = new byte[stream.Length];
                stream.ReadExactly(actual);
                Assert.That(actual, Is.EqualTo(payload));
                decoded = state;
            }));

        var peer = new NetClient(new NetPeerConfiguration("rucm-state-payload-test"));
        var outgoing = peer.CreateMessage();
        outgoing.Write((byte) 42);
        new MsgState { StateStream = stateStream, CompressionContext = compressor }
            .WriteToBuffer(outgoing, serializer.Object);

        var incoming = (NetIncomingMessage) Activator.CreateInstance(typeof(NetIncomingMessage), nonPublic: true)!;
        incoming.Data = outgoing.Data;
        incoming.LengthBits = outgoing.LengthBits;
        incoming.Position = 8;
        var received = new MsgState();
        received.ReadFromBuffer(incoming, serializer.Object);

        Assert.That(incoming.Position, Is.EqualTo(outgoing.LengthBits));
        Assert.That(received.State, Is.SameAs(state));
        Assert.That(received.State.PayloadSize, Is.EqualTo(size));
    }
}
