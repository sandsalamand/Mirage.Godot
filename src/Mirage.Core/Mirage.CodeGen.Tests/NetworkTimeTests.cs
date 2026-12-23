using System.Reflection;
using Xunit;

namespace Mirage.CodeGen.Tests
{
    /// <summary>NetworkTime from the built runtime, without the Godot engine.</summary>
    public class NetworkTimeTests
    {
        /// <summary>
        /// A pong whose offset is outside the range the earlier pongs proved is thrown away. The check used || and was
        /// always true, so such an offset was averaged in.
        /// </summary>
        [Fact]
        public void OnClientPong_DiscardsAnOffsetOutsideTheKnownRange()
        {
            var time = new NetworkTime();
            var onPong = typeof(NetworkTime).GetMethod("OnClientPong", BindingFlags.Instance | BindingFlags.NonPublic);

            // rtt 1 s: offset 100, true offset within [99.5, 100.5]
            var now = time.LocalTime();
            onPong.Invoke(time, new object[] { new NetworkPongMessage { ClientTime = now - 1, ServerTime = now - 100.5 } });
            Assert.InRange(time.Offset, 99.99, 100.01);

            // rtt 40 s: offset 90, which the first pong already ruled out
            now = time.LocalTime();
            onPong.Invoke(time, new object[] { new NetworkPongMessage { ClientTime = now - 40, ServerTime = now - 110 } });
            Assert.InRange(time.Offset, 99.99, 100.01);

            // an offset inside the range is averaged in
            now = time.LocalTime();
            onPong.Invoke(time, new object[] { new NetworkPongMessage { ClientTime = now - 1, ServerTime = now - 100.8 } });
            Assert.InRange(time.Offset, 100.01, 100.3);
        }
    }
}
