using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace Mirage.CodeGen.Tests
{
    /// <summary>
    /// Unspawn and per-frame sync paths of the runtime (the built Mirage.Godot.dll, not a fixture), run without the Godot
    /// engine. Objects are made with GetUninitializedObject and their fields filled by reflection; nothing here may call a
    /// native Godot method (that crashes the test host). GodotObject.IsInstanceValid is false for these objects, which is
    /// how the runtime sees a freed node.
    /// </summary>
    public class RuntimeLifecycleTests
    {
        private const BindingFlags All = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        /// <summary>
        /// A SyncVar changes and the object is unspawned in the same frame (DestroyObject runs NetworkReset, which clears
        /// World): the next SyncVarSender.Update must drop the object. It threw NullReferenceException from
        /// ClearShouldSync every frame, which in NetworkServer.UpdateSent also skipped the peer's flush.
        /// </summary>
        [Fact]
        public void SyncVarSender_DropsAnObjectUnspawnedInTheSameFrame()
        {
            var identity = NewSpawnedIdentity(out var sender);
            sender.AddDirtyObject(identity);

            Invoke(identity, "NetworkReset");
            Assert.Null(identity.World);

            for (var frame = 0; frame < 3; frame++)
                Invoke(sender, "Update");
            Assert.Empty((HashSet<NetworkIdentity>)Get(sender, "_dirtyObjects"));
        }

        // ---- objects without the engine ----------------------------------------------------------------------------

        /// <summary>An identity in the state ServerObjectManager.Spawn leaves it in, with an empty frozen node list.</summary>
        private static NetworkIdentity NewSpawnedIdentity(out SyncVarSender sender)
        {
            var identity = Uninitialized<NetworkIdentity>();
            // field initializers don't run without a constructor
            Set(identity, "observers", new HashSet<NetworkPlayer>());
            foreach (var name in new[] { "_onStartServer", "_onStartClient", "_onStartLocalPlayer", "_onStopClient", "_onStopServer" })
                Set(identity, name, Activator.CreateInstance(EventType("Mirage.Events.AddLateEvent"), true));
            Set(identity, "_onAuthorityChanged", Activator.CreateInstance(EventType("Mirage.Events.AddLateEvent`1").MakeGenericType(typeof(bool)), true));
            Set(identity, "_onOwnerChanged", Activator.CreateInstance(EventType("Mirage.Events.AddLateEvent`1").MakeGenericType(typeof(NetworkPlayer)), true));
            Set(identity, "_networkBehavioursCache", Array.Empty<INetworkNode>());
            Set(identity, "_networkBehavioursWithSyncVarCache", Array.Empty<NetworkNodeSyncVars>());
            Set(identity, "_behavioursFrozen", true);
            Set(identity, "NetId", 5u);
            sender = new SyncVarSender();
            Set(identity, "World", new NetworkWorld());
            Set(identity, "SyncVarSender", sender);
            return identity;
        }

        private static Type EventType(string name) => typeof(NetworkIdentity).Assembly.GetType(name, throwOnError: true);

        private static T Uninitialized<T>()
        {
            var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
            // a GodotObject's finalizer would call into the engine
            GC.SuppressFinalize(obj);
            return obj;
        }

        private static object Invoke(object target, string method)
        {
            try
            {
                return target.GetType().GetMethod(method, All, Type.EmptyTypes).Invoke(target, null);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }

        private static object Get(object target, string name)
        {
            for (var type = target.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, All | BindingFlags.DeclaredOnly);
                if (field != null)
                    return field.GetValue(target);
            }
            throw new MissingFieldException(target.GetType().Name, name);
        }

        private static void Set(object target, string name, object value)
        {
            for (var type = target.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, All | BindingFlags.DeclaredOnly);
                if (field != null)
                {
                    field.SetValue(target, value);
                    return;
                }
                var property = type.GetProperty(name, All | BindingFlags.DeclaredOnly);
                if (property?.GetSetMethod(true) is MethodInfo setter)
                {
                    setter.Invoke(target, new[] { value });
                    return;
                }
            }
            throw new MissingMemberException(target.GetType().Name, name);
        }
    }
}
