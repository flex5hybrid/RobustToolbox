using System;
using System.Threading.Tasks;

namespace Robust.Shared.Network
{
    internal enum ServerSendResult : byte
    {
        Disconnected,
        Accepted,
        Dropped
    }

    /// <summary>
    /// The server version of the INetManager.
    /// </summary>
    [NotContentImplementable]
    public interface IServerNetManager : INetManager
    {
        public delegate Task<NetApproval> NetApprovalDelegate(NetApprovalEventArgs eventArgs);

        byte[]? CryptoPublicKey { get; }
        AuthMode Auth { get;  }
        Func<string, Task<NetUserId?>>? AssignUserIdCallback { get; set; }
        NetApprovalDelegate? HandleApprovalCallback { get; set; }

        /// <summary>
        /// Returns whether the transport accepted the message. Queued work can still be lost
        /// on disconnect. The result does not acknowledge receipt by the remote game.
        /// </summary>
        internal ServerSendResult TryServerSendMessage(NetMessage message, INetChannel recipient);

        /// <summary>
        ///     Disconnects this channel from the remote peer.
        /// </summary>
        /// <param name="channel">NetChannel to disconnect.</param>
        /// <param name="reason">Reason why it was disconnected.</param>
        void DisconnectChannel(INetChannel channel, string reason);
    }
}
