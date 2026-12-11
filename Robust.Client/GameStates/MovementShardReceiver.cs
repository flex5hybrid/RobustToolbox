using System;
using Robust.Shared.Network.Messages;

namespace Robust.Client.GameStates;

/// <summary>Holds at most sixteen recent snapshots. One XOR part can recover one missing data part.</summary>
internal sealed class MovementShardReceiver
{
    private readonly Group?[] _groups = new Group?[16];
    public void Clear() => Array.Clear(_groups);

    public byte[]? Receive(MsgMovementShard shard)
    {
        ref var slot = ref _groups[shard.Tick % _groups.Length];
        if (slot == null || shard.Tick > slot.Tick)
            slot = new Group(shard);
        if (slot.Tick != shard.Tick || slot.Delivered || slot.Expanded != shard.ExpandedSize ||
            slot.Data.Length != shard.PackedSize || slot.PartSize != shard.PartSize ||
            (slot.Present & (1UL << shard.Index)) != 0)
            return null;

        slot.Present |= 1UL << shard.Index;
        if (shard.Index == shard.Count)
            slot.Parity = shard.Payload.ToArray();
        else
        {
            shard.Payload.AsSpan().CopyTo(slot.Data.AsSpan(shard.Index * shard.PartSize));
            slot.Received++;
        }

        if (slot.Received < shard.Count)
        {
            if (slot.Received != shard.Count - 1 || slot.Parity == null)
                return null;
            var missing = 0;
            while ((slot.Present & (1UL << missing)) != 0)
                missing++;
            for (var i = 0; i < shard.Count; i++)
            {
                if (i == missing)
                    continue;
                var part = slot.Data.AsSpan(i * shard.PartSize, shard.Length(i));
                for (var b = 0; b < part.Length; b++)
                    slot.Parity[b] ^= part[b];
            }
            slot.Parity.AsSpan(0, shard.Length(missing)).CopyTo(slot.Data.AsSpan(missing * shard.PartSize));
        }

        slot.Delivered = true;
        return slot.Data;
    }

    private sealed class Group(MsgMovementShard shard)
    {
        public readonly uint Tick = shard.Tick;
        public readonly ushort PartSize = shard.PartSize;
        public readonly int Expanded = shard.ExpandedSize;
        public readonly byte[] Data = new byte[shard.PackedSize];
        public byte[]? Parity;
        public ulong Present;
        public int Received;
        public bool Delivered;
    }
}
