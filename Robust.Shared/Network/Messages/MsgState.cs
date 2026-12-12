using System;
using System.Buffers;
using System.IO;
using Lidgren.Network;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;

#nullable disable

namespace Robust.Shared.Network.Messages
{
    public sealed class MsgState : NetMessage
    {
        // Lidgren does not currently support unreliable messages above MTU.
        // Ideally we would peg this to the actual configured MTU instead of the default constant, but oh well...
        public const int ReliableThreshold = NetPeerConfiguration.kDefaultMTU - 20;

        // If a state is larger than this, we will compress it
        // TODO PVS make this a cvar
        // TODO PVS figure out optimal value
        public const int CompressionThreshold = 256;
        private const int CompressedSizeEstimateDivisor = 4;

        public override MsgGroups MsgGroup => MsgGroups.Entity;

        public GameState State;
        public MemoryStream StateStream;

        public ZStdCompressionContext CompressionContext;

        internal bool HasWritten;

        internal bool ForceSendReliably;
        internal ArraySegment<byte> PreparedPayload => _cmuCompressedData == null ? default : new(_cmuCompressedData, 0, _cmuCompressedLength);

        // CMU14: server-prepared bytes let the packet allocate its exact capacity. These are not wire fields.
        private byte[] _cmuCompressedData;
        private int _cmuCompressedLength;

        internal void CMUPrepare(byte[] scratch)
        {
            if (scratch == null || StateStream.Length <= CompressionThreshold)
                return;
            using var networkPerf = Profiling.NetworkPerf.Measure("gamestate_compress");
            _cmuCompressedLength = CompressionContext.Compress2(scratch, StateStream.AsSpan());
            _cmuCompressedData = scratch;
        }

        internal void CMUReleasePrepared() => _cmuCompressedData = null;

        public override int EstimateBufferSize()
        {
            var uncompressedLength = (int) StateStream.Length;
            // CMU14: the normal reader and compression thresholds are unchanged.
            if (_cmuCompressedData != null)
                return 1 + VariableInt32Size(uncompressedLength) + VariableInt32Size(_cmuCompressedLength) + _cmuCompressedLength;
            // We have no idea what the compressed size will be but we'll try and guess slightly over
            // mostly want to avoid a small initial size and then immediately copying.
            var payloadLength = uncompressedLength > CompressionThreshold
                ? Math.Max(CompressionThreshold, uncompressedLength / CompressedSizeEstimateDivisor)
                : uncompressedLength;
            var compressedLength = uncompressedLength > CompressionThreshold ? payloadLength : 0;

            // Message ID + two variable-length size prefixes + payload.
            return 1
                + VariableInt32Size(uncompressedLength)
                + VariableInt32Size(compressedLength)
                + payloadLength;
        }

        private static int VariableInt32Size(int value)
        {
            // Look at NetSerializer if you want to understand the zigzag.
            var zigzag = (uint) ((value << 1) ^ (value >> 31));
            var size = 1;

            while (zigzag >= 0x80)
            {
                zigzag >>= 7;
                size++;
            }

            return size;
        }

        public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer)
        {
            MsgSize = buffer.LengthBytes;
            var uncompressedLength = buffer.ReadVariableInt32();
            var compressedLength = buffer.ReadVariableInt32();
            if (compressedLength < 0 || uncompressedLength < 0)
                throw new InvalidDataException("Invalid game state length.");

            if (compressedLength == 0)
            {
                var payload = ReadPayload(buffer, uncompressedLength);
                using var stream = new MemoryStream(payload.Array, payload.Offset, payload.Count, writable: false);
                using var networkPerf = Profiling.NetworkPerf.Measure("gamestate_deserialize");
                serializer.DeserializeDirect(stream, out State);
            }
            else
            {
                var payload = ReadPayload(buffer, compressedLength);
                State = DecodeCompressed(payload, uncompressedLength, serializer);
            }
            State.PayloadSize = uncompressedLength;
        }

        internal static GameState DecodeCompressed(ArraySegment<byte> payload, int uncompressedLength, IRobustSerializer serializer)
        {
            var scratch = ArrayPool<byte>.Shared.Rent(uncompressedLength);
            try
            {
                using (Profiling.NetworkPerf.Measure("gamestate_decompress"))
                if (ZStd.Decompress(scratch.AsSpan(0, uncompressedLength), payload.AsSpan()) != uncompressedLength)
                    throw new InvalidDataException("Decompressed game state length does not match the header.");

                using var stream = new MemoryStream(scratch, 0, uncompressedLength, writable: false);
                using var networkPerf = Profiling.NetworkPerf.Measure("gamestate_deserialize");
                serializer.DeserializeDirect<GameState>(stream, out var state);
                state.PayloadSize = uncompressedLength;
                return state;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        private static ArraySegment<byte> ReadPayload(NetIncomingMessage buffer, int length)
        {
            if ((buffer.Position & 7) != 0)
                throw new ArgumentException("Game state payload must be byte-aligned.", nameof(buffer));

            buffer.AssertAtLeastSize(length);
            var payload = new ArraySegment<byte>(buffer.Data, buffer.PositionInBytes, length);
            buffer.Position += length * 8;
            return payload;
        }

        public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer)
        {
            buffer.WriteVariableInt32((int)StateStream.Length);

            // We compress the state.
            // CMU14: reuse the bytes already compressed for exact packet sizing.
            if (_cmuCompressedData != null)
            {
                buffer.WriteVariableInt32(_cmuCompressedLength);
                buffer.Write(_cmuCompressedData.AsSpan(0, _cmuCompressedLength));
            }
            else if (StateStream.Length > CompressionThreshold)
            {
                // var sw = Stopwatch.StartNew();
                StateStream.Position = 0;
                var buf = ArrayPool<byte>.Shared.Rent(ZStd.CompressBound((int)StateStream.Length));
                // CMU14: failed compression must not strand a rented large buffer.
                try
                {
                    int length;
                    using (Profiling.NetworkPerf.Measure("gamestate_compress"))
                        length = CompressionContext.Compress2(buf, StateStream.AsSpan());
                    buffer.WriteVariableInt32(length);
                    buffer.Write(buf.AsSpan(0, length));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }
            // The state is sent as is.
            else
            {
                // 0 means that the state isn't compressed.
                buffer.WriteVariableInt32(0);
                buffer.Write(StateStream.AsSpan());
            }

            HasWritten = true;
            MsgSize = buffer.LengthBytes;
        }

        /// <summary>
        ///     Whether this state message is large enough to warrant being sent reliably.
        ///     This is only valid after
        /// </summary>
        /// <returns></returns>
        public bool ShouldSendReliably()
        {
            DebugTools.Assert(HasWritten, "Attempted to determine sending method before determining packet size.");
            return ForceSendReliably || MsgSize > ReliableThreshold;
        }

        public override NetDeliveryMethod DeliveryMethod => ShouldSendReliably()
                ? NetDeliveryMethod.ReliableUnordered
                : base.DeliveryMethod;
    }
}
