using System;
using System.IO;
using Lidgren.Network;
using Robust.Shared.Serialization;

namespace Robust.Shared.Network.Messages;

/// <summary>One MTU-sized part of an independently applicable, compressed pose snapshot.</summary>
internal sealed class MsgMovementShard : NetMessage
{
    internal const int MaxParts = 32;
    internal const int MaxPartSize = 1160;
    internal const int MinPartSize = 256;
    internal const int MaxExpandedSize = 1024 * 1024;
    internal const int HeaderSize = 14; // includes message ID
    public override MsgGroups MsgGroup => MsgGroups.Entity;
    public uint Tick;
    public int ExpandedSize;
    public ushort PackedSize;
    public ushort PartSize;
    public byte Index;
    public ArraySegment<byte> Payload;
    public int Count => (PackedSize + PartSize - 1) / PartSize;
    public int Length(int index) => index == Count ? PartSize : Math.Min(PartSize, PackedSize - index * PartSize);

    public override int EstimateBufferSize() => HeaderSize + Payload.Count;

    public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer)
    {
        Tick = buffer.ReadUInt32();
        ExpandedSize = buffer.ReadInt32();
        PackedSize = buffer.ReadUInt16();
        PartSize = buffer.ReadUInt16();
        Index = buffer.ReadByte();
        if (Tick == 0 || ExpandedSize is <= 0 or > MaxExpandedSize ||
            PartSize is < MinPartSize or > MaxPartSize || Count is < 2 or > MaxParts ||
            Index > Count || buffer.LengthBits - buffer.Position != Length(Index) * 8)
            throw new InvalidDataException("Invalid movement shard header or payload size.");
        Payload = buffer.ReadBytes(Length(Index));
    }

    public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer)
    {
        buffer.Write(Tick);
        buffer.Write(ExpandedSize);
        buffer.Write(PackedSize);
        buffer.Write(PartSize);
        buffer.Write(Index);
        buffer.Write(Payload.AsSpan());
    }
}
