using System;

namespace Mirage.RemoteCalls
{
    /// <summary>
    /// The task of an RPC that returns a value (<c>Task&lt;T&gt;</c>) fails with this when the other side couldn't
    /// produce a value: its method threw, or it rejected the call (object not found, no authority).
    /// <para>The message says which RPC failed and why. The remote exception itself isn't sent, only its type and message.</para>
    /// </summary>
    public class RemoteCallException : Exception
    {
        public RemoteCallException(string message) : base(message) { }
    }

    /// <summary>
    /// The task of an RPC that returns a value (<c>Task&lt;T&gt;</c>) fails with this when no reply can arrive any more:
    /// the connection closed, the server or client stopped, or the object was despawned before the reply came.
    /// <para>It is an <see cref="OperationCanceledException"/>, so code that already handles cancellation handles it too.</para>
    /// </summary>
    public class RemoteCallCancelledException : OperationCanceledException
    {
        public RemoteCallCancelledException(string message) : base(message) { }
    }
}
