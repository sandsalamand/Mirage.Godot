using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Mirage.Logging;
using Mirage.Serialization;

namespace Mirage.RemoteCalls
{
    internal class RpcHandler
    {
        private static readonly ILogger logger = LogFactory.GetLogger<RpcHandler>();

        /// <summary>Freed network nodes an RPC arrived for, already reported. Weak keys: the managed node can be collected.</summary>
        private static readonly ConditionalWeakTable<object, object> s_reportedFreed = new ConditionalWeakTable<object, object>();

        /// <summary>
        /// A call that returns a value and is waiting for its <see cref="RpcReply"/>.
        /// </summary>
        private sealed class PendingReply
        {
            /// <summary>The only player whose reply is accepted: the one the request was sent to</summary>
            public NetworkPlayer Player;
            /// <summary>The object the call was made on, so the call fails if it is despawned</summary>
            public NetworkIdentity Identity;
            /// <summary>"ServerRpc Behaviour.Method", for messages</summary>
            public string Description;
            /// <summary><see cref="Stopwatch"/> timestamp when the call was sent</summary>
            public long SentTimestamp;
            /// <summary>Completes the task with the value read from the reply</summary>
            public Action<NetworkReader> Complete;
            /// <summary>Fails the task</summary>
            public Action<Exception> Fail;
        }

        private readonly Dictionary<int, PendingReply> _pending = new Dictionary<int, PendingReply>();
        private int _nextReplyId = 1;
        /// <summary>
        /// Object locator required for deserializing the reply
        /// </summary>
        private readonly IObjectLocator _objectLocator;
        /// <summary>
        /// Invoke type for validation
        /// </summary>
        private readonly RpcInvokeType _invokeType;

        public RpcHandler(MessageHandler messageHandler, IObjectLocator objectLocator, RpcInvokeType invokeType)
        {
            messageHandler.RegisterHandler<RpcReply>(OnReply);
            messageHandler.RegisterHandler<RpcMessage>(OnRpcMessage);
            messageHandler.RegisterHandler<RpcWithReplyMessage>(OnRpcWithReplyMessage);

            _objectLocator = objectLocator;
            _invokeType = invokeType;

            // a reply can't arrive for an object that is gone
            if (objectLocator is NetworkWorld world)
                world.onUnspawn += OnUnspawn;
        }

        /// <summary>Calls that are still waiting for a reply</summary>
        internal int PendingCount => _pending.Count;

        /// <summary>
        /// Handle an RPC that waits for a reply (a ServerRpc on the server, a ClientRpc on a client) from a specific player
        /// </summary>
        /// <param name="player"></param>
        /// <param name="msg"></param>
        private void OnRpcWithReplyMessage(NetworkPlayer player, RpcWithReplyMessage msg)
        {
            HandleRpc(player, msg.NetId, msg.FunctionIndex, msg.Payload, msg.ReplyId, true);
        }

        internal void OnRpcMessage(NetworkPlayer player, RpcMessage msg)
        {
            HandleRpc(player, msg.NetId, msg.FunctionIndex, msg.Payload, default, false);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void HandleRpc(NetworkPlayer player, uint netId, int functionIndex, ArraySegment<byte> payload, int replyId, bool expectsReply)
        {
            // a freed identity is as good as gone (its node list can't be rebuilt from a freed tree)
            if (!_objectLocator.TryGetIdentity(netId, out var identity) || !Godot.GodotObject.IsInstanceValid(identity))
            {
                if (logger.WarnEnabled()) logger.LogWarning($"Spawned object not found when handling {_invokeType} message [netId={netId}]");
                // the caller is waiting for a reply: tell it, instead of leaving its task unfinished
                if (expectsReply)
                    SendFailure(player, replyId, $"the object [netId={netId}] doesn't exist on the receiving side (despawned?)");
                return;
            }

            var remoteCall = identity.RemoteCallCollection.GetAbsolute(functionIndex);

            // The node was freed on this side while the object is spawned (a mistake on this side, not the sender's).
            // Running the RPC on it would throw ObjectDisposedException at its first Godot call, and the message handler
            // would disconnect the sender for it. Drop the call, and report it once per node.
            if (remoteCall.Behaviour is Godot.GodotObject node && !Godot.GodotObject.IsInstanceValid(node))
            {
                if (!s_reportedFreed.TryGetValue(node, out _))
                {
                    s_reportedFreed.Add(node, null);
                    logger.LogError(identity.FreedNodeMessage(remoteCall.Behaviour, $"{remoteCall.Name} calls to it are dropped"));
                }
                if (expectsReply)
                    SendFailure(player, replyId, $"the node of {remoteCall.Name} was freed on the receiving side");
                return;
            }

            if (remoteCall.InvokeType != _invokeType)
            {
                if (expectsReply)
                    SendFailure(player, replyId, $"{remoteCall.Name} is a {remoteCall.InvokeType}, but was received as a {_invokeType}");
                ThrowInvalidRpc(remoteCall);
            }

            // for ServerRpc we need to check if the player has authority
            if (_invokeType == RpcInvokeType.ServerRpc)
            {
                var ok = CheckAuthority(remoteCall, identity, player);
                if (!ok)
                {
                    if (expectsReply)
                        SendFailure(player, replyId, $"the client has no authority over {identity}, which {remoteCall.Name} requires");
                    return;
                }
            }

            if (logger.LogEnabled()) logger.Log($"Rpc for {identity} from {player}");

            using (var reader = NetworkReaderPool.GetReader(payload, _objectLocator))
            {
                remoteCall.Invoke(reader, player, replyId);
            }
        }

        private bool CheckAuthority(RemoteCall remoteCall, NetworkIdentity identity, NetworkPlayer player)
        {
            // not required, return ok
            if (!remoteCall.RequireAuthority)
                return true;

            // is owner, return ok
            if (identity.OwnerPlayer == player)
                return true;

            // not ok
            if (logger.WarnEnabled()) logger.LogWarning($"ServerRpc for object without authority {identity}");
            return false;
        }

        private void ThrowInvalidRpc(RemoteCall remoteCall)
        {
            throw new MethodInvocationException($"Invalid Rpc for index {remoteCall.Name}. Expected {_invokeType} but was {remoteCall.InvokeType}");
        }

        /// <summary>
        /// Sends the return value of a call back to the player that made it
        /// </summary>
        internal static void SendResult<T>(NetworkPlayer player, int replyId, T result)
        {
            using (var writer = NetworkWriterPool.GetWriter())
            {
                writer.Write(result);
                player.Send(new RpcReply { ReplyId = replyId, Success = true, Payload = writer.ToArraySegment() });
            }
        }

        /// <summary>
        /// Tells the player that made a call that it failed, so its task fails with <see cref="RemoteCallException"/>
        /// </summary>
        internal static void SendFailure(NetworkPlayer player, int replyId, string reason)
        {
            using (var writer = NetworkWriterPool.GetWriter())
            {
                writer.WriteString(reason);
                player.Send(new RpcReply { ReplyId = replyId, Success = false, Payload = writer.ToArraySegment() });
            }
        }

        /// <summary>
        /// Creates a task that waits for a reply from <paramref name="player"/>
        /// </summary>
        /// <param name="player">the player the request is sent to; replies from anyone else are ignored</param>
        /// <param name="identity">the object the call is made on; the task fails if it is despawned first</param>
        /// <param name="description">eg "ServerRpc Player.GetScore", used in exception messages</param>
        /// <returns>the task that will be completed when the result is in, and the id to use in the request</returns>
        public (Task<T> task, int replyId) CreateReplyTask<T>(NetworkPlayer player, NetworkIdentity identity, string description)
        {
            var replyId = _nextReplyId;
            // skip 0 and ids that are still waiting, when the counter wraps around after 2^31 calls
            do { _nextReplyId = _nextReplyId == int.MaxValue ? 1 : _nextReplyId + 1; }
            while (_pending.ContainsKey(_nextReplyId));

            var completionSource = new TaskCompletionSource<T>();
            _pending.Add(replyId, new PendingReply
            {
                Player = player,
                Identity = identity,
                Description = description,
                SentTimestamp = Stopwatch.GetTimestamp(),
                Complete = reader => completionSource.TrySetResult(reader.Read<T>()),
                Fail = exception => completionSource.TrySetException(exception),
            });
            return (completionSource.Task, replyId);
        }

        private void OnReply(NetworkPlayer player, RpcReply reply)
        {
            // find the call that was waiting for this
            if (!_pending.TryGetValue(reply.ReplyId, out var pending))
            {
                // expected after the call timed out or was cancelled
                if (logger.WarnEnabled()) logger.LogWarning($"Received a reply [id={reply.ReplyId}] that no call is waiting for (timed out or cancelled?)");
                return;
            }

            if (pending.Player != player)
            {
                if (logger.WarnEnabled()) logger.LogWarning($"Ignored a reply to {pending.Description} from {player}: the request was sent to {pending.Player}");
                return;
            }

            // remove before completing: completing can run the caller's code, which may start another call
            _pending.Remove(reply.ReplyId);

            using (var reader = NetworkReaderPool.GetReader(reply.Payload, _objectLocator))
            {
                try
                {
                    if (reply.Success)
                        pending.Complete(reader);
                    else
                        pending.Fail(new RemoteCallException($"{pending.Description} failed on the other side: {reader.ReadString()}"));
                }
                catch (Exception e)
                {
                    // eg the reply couldn't be read
                    pending.Fail(e);
                }
            }
        }

        /// <summary>
        /// Fails every waiting call, eg when the connection closes or the server/client stops
        /// </summary>
        internal void CancelAll(string reason)
        {
            CancelWhere(_ => true, reason);
        }

        /// <summary>
        /// Fails the calls waiting for a reply from <paramref name="player"/>, eg when it disconnects
        /// </summary>
        internal void CancelFor(NetworkPlayer player, string reason)
        {
            CancelWhere(pending => pending.Player == player, reason);
        }

        private void OnUnspawn(NetworkIdentity identity)
        {
            CancelWhere(pending => pending.Identity == identity, $"{identity} was despawned before the reply arrived");
        }

        /// <summary>
        /// Fails the calls that have waited longer than <paramref name="timeoutSeconds"/> with a <see cref="TimeoutException"/>.
        /// Does nothing when <paramref name="timeoutSeconds"/> is 0 or less.
        /// </summary>
        internal void ExpireTimedOut(float timeoutSeconds)
        {
            if (timeoutSeconds <= 0 || _pending.Count == 0)
                return;

            var now = Stopwatch.GetTimestamp();
            var maxTicks = (long)(timeoutSeconds * Stopwatch.Frequency);
            FailWhere(pending => now - pending.SentTimestamp > maxTicks,
                pending => new TimeoutException($"{pending.Description} got no reply within {timeoutSeconds} seconds"));
        }

        private void CancelWhere(Func<PendingReply, bool> match, string reason)
        {
            FailWhere(match, pending => new RemoteCallCancelledException($"{pending.Description} was cancelled: {reason}"));
        }

        private void FailWhere(Func<PendingReply, bool> match, Func<PendingReply, Exception> exception)
        {
            if (_pending.Count == 0)
                return;

            // collect first and remove before failing: failing can run the caller's code, which may start another call
            List<KeyValuePair<int, PendingReply>> matched = null;
            foreach (var entry in _pending)
            {
                if (match(entry.Value))
                    (matched ??= new List<KeyValuePair<int, PendingReply>>()).Add(entry);
            }
            if (matched == null)
                return;

            foreach (var entry in matched)
                _pending.Remove(entry.Key);
            foreach (var entry in matched)
                entry.Value.Fail(exception(entry.Value));
        }
    }
}
