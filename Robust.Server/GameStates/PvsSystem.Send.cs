using System;
using Robust.Shared.GameStates;
using Robust.Shared.Network;
using Prometheus;
using Robust.Shared.Log;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Profiling;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    /// <summary>
    /// Compress and send game states to connected clients.
    /// </summary>
    private void SendStates()
    {
        DebugTools.AssertNull(_sendTask);
        _sendTick = _gameTiming.CurTick;

        if (_async)
        {
            _sendTask = _parallelManager.Process(_sendJob, _sendJob.Count);
            return;
        }

        using var _ = Histogram.WithLabels("Send States").NewTimer();
        _parallelManager.ProcessNow(_sendJob, _sendJob.Count);
    }

    private void SendSessionState(PvsSession data, ZStdCompressionContext ctx, GameTick sendTick, byte[]? compressionBuffer = null) // CMU14
    {
        // Never send a partially serialized state.
        if (data.StateSerializationFailed || data.DeferredMovement)
            return;

        // Ensure it gets disposed if any exceptions happen.
        using var stateStream = data.StateStream;
        data.StateStream = null;

        // PVS benchmarks use dummy sessions.
        var channel = data.Session.Channel;
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (channel is not DummyChannel)
        {
            if (!channel.IsConnected)
                return;

            DebugTools.AssertNotEqual(stateStream, null);
            var msg = new MsgState
            {
                StateStream = stateStream,
                ForceSendReliably = data.ForceSendReliably,
                CompressionContext = ctx
            };

            // CMU14: compress once before packet allocation, then release the borrowed buffer reference.
            try
            {
                msg.CMUPrepare(compressionBuffer!);
                using var networkPerf = NetworkPerf.Measure("gamestate_send");
            var result = SendSnapshot(msg, channel, sendTick.Value, data.FragmentMovement, out var bytes);
                if (SnapshotDeliveryTrace.Log.IsEnabled())
                    SnapshotDeliveryTrace.Log.Submitted(data.Session.UserId.UserId, sendTick.Value, bytes, (int) result);
                if (result == ServerSendResult.Accepted)
                {
                    data.Submissions.Record(sendTick, data.LastReceivedAck);
                    if (data.FromTick == GameTick.Zero)
                        data.LastSubmittedFullTick = sendTick;
                    data.LastSubmittedInput = Math.Max(data.LastInput, data.LastMessage);
                    if (_unackedByteBudget > 0 && data.SupportsAppliedAcks)
                        data.SendWindow.Record(sendTick, bytes);
                }
            }
            finally
            {
                msg.CMUReleasePrepared();
            }
        }
        else
        {
            // The benchmark has no remote peer.
            data.Submissions.Record(sendTick, data.LastReceivedAck);
            if (data.FromTick == GameTick.Zero)
                data.LastSubmittedFullTick = sendTick;
            lock (PendingAcks)
            {
                data.PendingAck = sendTick;
                PendingAcks.Add(data.Session);
            }
        }
    }

    private sealed class PvsSendJob(PvsSystem _pvs) : IParallelRobustJob // CMU14: retain the job instead of boxing a struct at each dispatch.
    {
        public int BatchSize => 1;
        private PvsSystem _pvs = _pvs;
        public int Count => _pvs._sessions.Length;

        public void Execute(int index)
        {
            var data = _pvs._sessions[index];
            var resource = _pvs._threadResourcesPool.Get();

            try
            {
                _pvs.SendSessionState(data, resource.CompressionContext, _pvs._sendTick,
                    resource.GetCompressionBuffer((int) (data.StateStream?.Length ?? 0))); // CMU14
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while sending mail for {data.Session}.");
#if !EXCEPTION_TOLERANCE
                throw;
#endif
            }
            finally
            {
                _pvs._threadResourcesPool.Return(resource);
            }
        }
    }
}
