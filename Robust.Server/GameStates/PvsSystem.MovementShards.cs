using System;
using System.Buffers;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    private ServerSendResult SendSnapshot(MsgState state, INetChannel channel, uint tick, bool movement, out int bytes)
    {
        var packed = state.PreparedPayload;
        var partSize = Math.Min(channel.CurrentMtu - 48, MsgMovementShard.MaxPartSize);
        if (!movement || partSize < MsgMovementShard.MinPartSize || packed.Count <= partSize ||
            packed.Count > partSize * MsgMovementShard.MaxParts || state.StateStream.Length > MsgMovementShard.MaxExpandedSize)
        {
            var result = _netMan.TryServerSendMessage(state, channel);
            bytes = state.MsgSize;
            return result;
        }

        var shard = new MsgMovementShard
        {
            Tick = tick,
            PartSize = (ushort) partSize,
            PackedSize = (ushort) packed.Count,
            ExpandedSize = (int) state.StateStream.Length
        };
        var parity = ArrayPool<byte>.Shared.Rent(partSize);
        bytes = 0;
        try
        {
            Array.Clear(parity, 0, partSize);
            for (var i = 0; i <= shard.Count; i++)
            {
                shard.Index = (byte) i;
                if (i == shard.Count)
                    shard.Payload = new ArraySegment<byte>(parity, 0, partSize);
                else
                {
                    shard.Payload = packed.Slice(i * partSize, shard.Length(i));
                    var part = shard.Payload.AsSpan();
                    for (var b = 0; b < part.Length; b++)
                        parity[b] ^= part[b];
                }
                var result = _netMan.TryServerSendMessage(shard, channel);
                if (result != ServerSendResult.Accepted)
                    return result;
                bytes += shard.EstimateBufferSize();
            }
            return ServerSendResult.Accepted;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(parity);
        }
    }
}
