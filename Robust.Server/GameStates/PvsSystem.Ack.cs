using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Prometheus;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains code relating to acknowledging game states received by clients.
internal sealed partial class PvsSystem
{
    /// <summary>
    ///     Invoked when a client ack message is received. Queues up for processing in parallel prior to sending game
    ///     state data.
    /// </summary>
    private void OnClientAck(ICommonSession session, GameTick ackedTick)
        => QueueClientAck(session, ackedTick, false);

    internal void QueueClientAck(ICommonSession session, GameTick ackedTick, bool applied, bool shards = false)
    {
        if (ackedTick > _gameTiming.CurTick || !PlayerData.TryGetValue(session, out var sessionData))
            return;

        lock (PendingAcks)
        {
            if (ackedTick <= sessionData.LastReceivedAck || ackedTick <= sessionData.PendingAck)
                return;

            sessionData.PendingAck = ackedTick;
            sessionData.PendingReceivedAt = _gameTiming.CurTick;
            sessionData.PendingApplied = applied;
            sessionData.PendingMovementShards = shards;
            PendingAcks.Add(session);
        }
    }

    /// <summary>
    ///     Processes queued client acks in parallel
    /// </summary>
    /// <param name="histogram"></param>
    private WaitHandle? ProcessQueuedAcks()
    {
        // ProcessDisconnections has already waited for the send job and this runs on the game thread too sooo.
        // ReSharper disable InconsistentlySynchronizedField
        if (PendingAcks.Count == 0)
            return null;

        _toAck.Clear();

        foreach (var session in PendingAcks)
        {
            if (session.Status != SessionStatus.Disconnected)
                _toAck.Add(GetOrNewPvsSession(session));
        }

        PendingAcks.Clear();
        // ReSharper restore InconsistentlySynchronizedField

        if (!_async)
        {
            using var _= Histogram.WithLabels("Process Acks").NewTimer();
            _parallelManager.ProcessNow(_ackJob, _ackJob.Count);
            return null;
        }

        return _parallelManager.Process(_ackJob, _ackJob.Count);
    }

    private sealed class PvsAckJob(PvsSystem _pvs) : IParallelRobustJob // CMU14: retain the job instead of boxing a struct at each dispatch.
    {
        public int BatchSize => 2;
        private PvsSystem _pvs = _pvs;
        public int Count => _pvs._toAck.Count;

        public void Execute(int index)
        {
            try
            {
                _pvs.ProcessQueuedAck(_pvs._toAck[index]);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while processing PVS acks.");
            }
        }
    }

    private sealed class PvsChunkJob(PvsSystem _pvs) : IParallelRobustJob // CMU14: retain the job instead of boxing a struct at each dispatch.
    {
        public int BatchSize => 2;
        private PvsSystem _pvs = _pvs;
        public int Count => _pvs._dirtyChunks.Count;

        public void Execute(int index)
        {
            try
            {
                _pvs.UpdateDirtyChunks(index);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while updating dirty PVS chunks.");
            }
        }
    }

    /// <summary>
    ///     Process a given client's queued ack.
    /// </summary>
    private void ProcessQueuedAck(PvsSession session)
    {
        var ackedTick = session.Submissions.Resolve(session.PendingAck);
        session.PendingAck = GameTick.Zero;
        if (ackedTick <= session.LastReceivedAck || ackedTick < session.MinimumAckTick || ackedTick > session.LastSubmittedTick)
            return;

        session.LastReceivedAck = ackedTick;
        session.LastAckProgressAt = session.PendingReceivedAt;
        session.SupportsAppliedAcks = session.PendingApplied;
        session.SupportsMovementShards = session.PendingApplied && session.PendingMovementShards;
        session.SendWindow.Acknowledge(ackedTick);
        session.RequestedFull = false;
        // A subsequent zero-baseline state replaces the entire client-visible set. An entity
        // known at this earlier tick may have been removed while that full state was in flight.
        // Advance the session clock so deltas can start, but resend introductions until their
        // presence in the new baseline is confirmed.
        if (ackedTick < session.LastSubmittedFullTick)
            return;

        List<PvsIndex>? ackedEnts = null;

        var returnToPool = false; // CMU14: Normal history remains owned by the session.
        if (session.Overflow != null && session.Overflow.Value.Tick <= ackedTick)
        {
            var (overflowTick, overflowEnts) = session.Overflow.Value;
            session.Overflow = null;
            if (overflowTick == ackedTick)
            {
                ackedEnts = overflowEnts;
                returnToPool = true;
            }
            else
            {
                _entDataListPool.Return(overflowEnts);
                DebugTools.Assert(!session.PreviouslySent.Values.Contains(overflowEnts));
            }
        }
        if (ackedEnts == null && !session.PreviouslySent.TryGetValue(ackedTick, out ackedEnts))
            return;

        // CMU14: ACK history only references slots already committed before this worker starts.
        var sessionData = session.DataMemory.GetSpan();
        foreach (ref var intPtr in CollectionsMarshal.AsSpan(ackedEnts))
        {
            ref var data = ref sessionData[intPtr.Index]; // CMU14
            DebugTools.AssertNotEqual(data.LastSeen, GameTick.Zero);
            DebugTools.Assert(data.LastSeen >= ackedTick);
            data.EntityLastAcked = ackedTick;
        }

        // CMU14: Normal history remains owned by the session; the retired overflow list has no remaining readers.
        if (returnToPool)
            _entDataListPool.Return(ackedEnts);
    }
}
