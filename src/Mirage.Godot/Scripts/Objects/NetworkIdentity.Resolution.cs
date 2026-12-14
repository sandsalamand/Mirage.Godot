using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Godot;

namespace Mirage
{
    /// <summary>
    /// How network nodes, identities and the scene tree relate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <see cref="NetworkIdentity"/> <b>registers its <see cref="Root"/></b>. The root can be any node (a RigidBody2D,
    /// a Node3D, a Control, or the identity itself), and it can be a network node itself.
    /// </para>
    /// <list type="bullet">
    ///   <item><description><b>Node to identity:</b> walk from the node up through its ancestors, the node itself included.
    ///   The first node that is the registered Root of an identity decides. There is no sibling search.</description></item>
    ///   <item><description><b>Identity to network nodes:</b> depth-first, pre-order, from Root (Root included), children in
    ///   scene order, skipping the subtree of any node that is another identity's Root. That order is the ComponentIndex.</description></item>
    ///   <item><description><b>Nested objects</b> follow from both rules, because the nearest registered root always wins.</description></item>
    /// </list>
    /// <para>
    /// The identity registers when it gets a parent (NOTIFICATION_PARENTED), not when it enters the tree. So lookups also
    /// work on a prefab that was instantiated but not added yet, and in the root's own _EnterTree, which Godot runs before
    /// its child identity's. In the editor the registry is not used (a C# assembly reload recreates the managed objects
    /// without sending the notifications again), so editor lookups scan the edited scene instead. Both give the same answer.
    /// </para>
    /// </remarks>
    public sealed partial class NetworkIdentity
    {
        /// <summary>Root instance id to the identity that networks it.</summary>
        /// <remarks>Locked because Godot allows instantiating scenes on worker threads, and nodes get parented there.</remarks>
        private static readonly Dictionary<ulong, NetworkIdentity> s_identityByRoot = new Dictionary<ulong, NetworkIdentity>();
        private static readonly object s_registryLock = new object();

        /// <summary>
        /// Identities whose root was already taken when they registered. Scene instantiation parents a node before it
        /// assigns node-path exports such as _root, so a container identity briefly claims its parent. When it moves to
        /// its real root, the identity that was waiting for that slot takes it.
        /// </summary>
        private static readonly List<NetworkIdentity> s_pending = new List<NetworkIdentity>();

        /// <summary>The root this identity registered, so it unregisters the same one even if <see cref="Root"/> changed since.</summary>
        private ulong _registeredRootId;

        #region Root

        /// <summary>
        /// Optional override for <see cref="Root"/>. Unset means the parent (leaf layout), except when this identity is the
        /// top node of its own scene file, where it means the identity itself. Set it to the identity itself
        /// (NodePath ".") for the container layout, where the network nodes are children of the identity.
        /// </summary>
        [Export]
        private Node _root
        {
            get => _rootOverride;
            set
            {
                _rootOverride = value;
                // instantiate assigns node-path exports after parenting, so register again with the real root
                if (GetParent() != null)
                    RegisterRoot();
#if TOOLS
                if (Engine.IsEditorHint() && IsInsideTree())
                    UpdateConfigurationWarnings();
#endif
            }
        }
        private Node _rootOverride;

        /// <summary>
        /// The node this identity networks. Spawn values, destroy, scene-object hiding and the network node search all use it.
        /// <para>Defaults to the parent. See <see cref="_root"/>.</para>
        /// </summary>
        public Node Root
        {
            get
            {
                if (_rootOverride != null && IsInstanceValid(_rootOverride))
                    return _rootOverride;

                // An identity that is the top node of a scene file can only mean "this scene",
                // never "whatever node it gets spawned under"
                if (IsSceneFileRoot)
                    return this;

                return GetParent() ?? this;
            }
        }

        private bool IsSceneFileRoot => !string.IsNullOrEmpty(SceneFilePath);

        private void RegisterRoot()
        {
            // the editor scans the edited scene instead (see the class remarks)
            if (Engine.IsEditorHint())
                return;

            var root = Root;
            var id = root.GetInstanceId();
            lock (s_registryLock)
            {
                if (_registeredRootId == id)
                    return;
                UnregisterRootLocked();

                if (s_identityByRoot.TryGetValue(id, out var existing) && existing != this && IsInstanceValid(existing))
                {
                    // possibly transient (see s_pending): report only if it still conflicts after instantiation
                    if (!s_pending.Contains(this))
                        s_pending.Add(this);
                    Callable.From(ReportRootConflictIfStillPresent).CallDeferred();
                    return;
                }

                s_pending.Remove(this);
                s_identityByRoot[id] = this;
                _registeredRootId = id;
            }
        }

        private void ReportRootConflictIfStillPresent()
        {
            if (!IsInstanceValid(this) || _registeredRootId != 0 || GetParent() == null)
                return;
            // stays in s_pending: if the other identity leaves, this one takes over

            var root = Root;
            var existing = GetRegistered(root);
            if (existing != null && existing != this)
            {
                logger.LogError($"Two NetworkIdentities have the same Root '{DescribeNode(root)}': '{DescribeNode(existing)}' and '{DescribeNode(this)}'. " +
                    "Only the first one is used. Give each network object its own root node, or set _root to \".\" on a container identity.");
            }
            else
            {
                RegisterRoot();
            }
        }

        private void UnregisterRoot()
        {
            lock (s_registryLock)
                UnregisterRootLocked();
        }

        private void UnregisterRootLocked()
        {
            s_pending.Remove(this);
            if (_registeredRootId == 0)
                return;

            var freed = _registeredRootId;
            _registeredRootId = 0;
            if (!s_identityByRoot.TryGetValue(freed, out var existing) || existing != this)
                return;
            s_identityByRoot.Remove(freed);

            // an identity that was waiting for this root takes it now
            for (var i = 0; i < s_pending.Count; i++)
            {
                var waiting = s_pending[i];
                if (!IsInstanceValid(waiting) || waiting.GetParent() == null)
                {
                    s_pending.RemoveAt(i--);
                    continue;
                }
                if (waiting.Root.GetInstanceId() == freed)
                {
                    s_pending.RemoveAt(i);
                    s_identityByRoot[freed] = waiting;
                    waiting._registeredRootId = freed;
                    return;
                }
            }
        }

        private static NetworkIdentity GetRegistered(Node node)
        {
            lock (s_registryLock)
            {
                if (s_identityByRoot.TryGetValue(node.GetInstanceId(), out var found) && IsInstanceValid(found))
                    return found;
            }
            return null;
        }

        #endregion

        #region Node to identity

        /// <summary>
        /// Finds the network object that <paramref name="node"/> is part of: the nearest identity whose <see cref="Root"/>
        /// is <paramref name="node"/> or one of its ancestors. Works for any node, for example a collider that got hit,
        /// and for a prefab instance that is not in the tree yet.
        /// </summary>
        /// <returns>The identity, or null if the node is not part of any network object.</returns>
        public static NetworkIdentity FindFor(Node node)
        {
            TryFindFor(node, out var identity);
            return identity;
        }

        /// <inheritdoc cref="FindFor(Node)"/>
        public static bool TryFindFor(Node node, out NetworkIdentity identity)
        {
            identity = null;
            // IsInstanceValid only reads the managed side, so this is safe on freed nodes and on objects made without the engine
            if (node == null || !IsInstanceValid(node))
                return false;

            if (!Engine.IsEditorHint())
            {
                for (var n = node; n != null; n = n.GetParent())
                {
                    identity = GetRegistered(n) ?? AsSelfRootedIdentity(n);
                    if (identity != null)
                        return true;
                }
                return false;
            }

            // editor: scan the edited scene (or the detached subtree). Same rule, no registry.
            var map = BuildRootMap(EditorScanRootFor(node));
            for (var n = node; n != null; n = n.GetParent())
            {
                if (map.TryGetValue(n, out identity))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The identity whose <see cref="Root"/> is exactly <paramref name="root"/>, or null.
        /// </summary>
        public static NetworkIdentity FindOnRoot(Node root)
        {
            if (root == null || !IsInstanceValid(root))
                return null;

            if (!Engine.IsEditorHint())
                return GetRegistered(root) ?? AsSelfRootedIdentity(root);

            foreach (var identity in EnumerateIdentities(root))
            {
                if (identity.Root == root)
                    return identity;
            }
            return null;
        }

        /// <summary>
        /// The one rule for "which identity networks this prefab instance": the identity whose Root is the instance's
        /// top node. Every spawn path uses it (ClientObjectManager, CharacterSpawner, and spawn helpers in game code).
        /// Call it before adding the instance to the tree, so a bad prefab never enters the scene.
        /// </summary>
        /// <param name="instance">The top node of the instantiated prefab.</param>
        /// <param name="prefabDescription">Used in the error message, for example the prefab's resource path.</param>
        /// <exception cref="SpawnObjectException">The top node is not the Root of any NetworkIdentity.</exception>
        public static NetworkIdentity GetFromPrefabInstance(Node instance, string prefabDescription = null)
        {
            var identity = FindOnRoot(instance);
            if (identity != null)
                return identity;

            var others = EnumerateIdentities(instance).Select(x => $"'{DescribeNode(x)}' (Root '{DescribeNode(x.Root)}')").ToArray();
            var what = prefabDescription ?? (string.IsNullOrEmpty(instance?.SceneFilePath) ? instance?.Name.ToString() : instance.SceneFilePath);
            throw new SpawnObjectException(
                $"Prefab '{what}' is not a network object: its top node '{instance?.Name}' is not the Root of any NetworkIdentity. " +
                "Add a NetworkIdentity as a direct child of the top node (Root unset), or make the NetworkIdentity the scene's top node. " +
                (others.Length > 0 ? $"Identities found deeper in the prefab: {string.Join(", ", others)}." : "No NetworkIdentity was found in it."));
        }

        /// <summary>
        /// A self-rooted identity (container layout, or the top node of a scene file) that is the top node of a detached
        /// instance never got NOTIFICATION_PARENTED, so it is not registered. A type check covers it.
        /// </summary>
        private static NetworkIdentity AsSelfRootedIdentity(Node node)
        {
            return node is NetworkIdentity self && self.Root == node ? self : null;
        }

        private static Node EditorScanRootFor(Node node)
        {
            if (node.IsInsideTree())
            {
                var edited = node.GetTree().EditedSceneRoot;
                if (edited != null && (edited == node || edited.IsAncestorOf(node)))
                    return edited;
            }

            return TopOf(node);
        }

        private static Node TopOf(Node node)
        {
            var top = node;
            while (top.GetParent() != null)
                top = top.GetParent();
            return top;
        }

        private static Dictionary<Node, NetworkIdentity> BuildRootMap(Node scanRoot)
        {
            var map = new Dictionary<Node, NetworkIdentity>();
            foreach (var identity in EnumerateIdentities(scanRoot))
                map.TryAdd(identity.Root, identity);
            return map;
        }

        /// <summary>Every NetworkIdentity in the subtree, <paramref name="node"/> included, depth-first in scene order.</summary>
        private static IEnumerable<NetworkIdentity> EnumerateIdentities(Node node)
        {
            if (node == null)
                yield break;

            foreach (var n in EnumerateSubtree(node))
            {
                if (n is NetworkIdentity identity)
                    yield return identity;
            }
        }

        /// <summary><paramref name="node"/> and all its descendants, depth-first, pre-order, in scene order.</summary>
        private static IEnumerable<Node> EnumerateSubtree(Node node)
        {
            var stack = new Stack<Node>();
            stack.Push(node);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                yield return n;
                for (var i = n.GetChildCount() - 1; i >= 0; i--)
                    stack.Push(n.GetChild(i));
            }
        }

        #endregion

        #region Identity to network nodes

        /// <summary>
        /// Collects this identity's network nodes from the tree as it is now. Deterministic: depth-first, pre-order from
        /// <see cref="Root"/> (Root included), children in scene order, skipping the subtrees of other identities' roots.
        /// <para>Structural on purpose (no registry), so it gives the same answer in the editor, out of the tree, and at runtime.</para>
        /// </summary>
        /// <param name="nested">Optional: receives network nodes under Root that belong to nested identities, for diagnostics.</param>
        public List<Node> CollectNetworkNodes(List<(Node node, NetworkIdentity owner)> nested = null)
            => CollectNetworkNodes(nested, null);

        /// <param name="sharingRoot">Optional: receives the other identities in Root's subtree whose Root is the same node.</param>
        private List<Node> CollectNetworkNodes(List<(Node node, NetworkIdentity owner)> nested, List<NetworkIdentity> sharingRoot)
        {
            var root = Root;

            // pass 1: the roots of the other identities inside our subtree (any layout, including custom Root paths)
            var otherRoots = new Dictionary<Node, NetworkIdentity>();
            foreach (var identity in EnumerateIdentities(root))
            {
                if (identity == this)
                    continue;

                var otherRoot = identity.Root;
                if (otherRoot != root)
                    otherRoots.TryAdd(otherRoot, identity);
                // same root: ambiguous. Spawn refuses it (PrepareBehavioursForSpawn); RegisterRoot and the configuration
                // warnings report it too
                else
                    sharingRoot?.Add(identity);
            }

            // pass 2: pre-order walk, pruning at other roots before checking for a network node
            var result = new List<Node>();
            var stack = new Stack<Node>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n != root && otherRoots.TryGetValue(n, out var owner))
                {
                    if (nested != null && IsNetworkNode(n))
                        nested.Add((n, owner));
                    continue;
                }

                if (IsNetworkNode(n))
                    result.Add(n);

                for (var i = n.GetChildCount() - 1; i >= 0; i--)
                    stack.Push(n.GetChild(i));
            }

            return result;
        }

        /// <summary>
        /// True if <paramref name="node"/> is a network node (<see cref="INetworkNode"/>).
        /// <para>
        /// In the editor, C# scripts that are not [Tool] are not instantiated, so <c>node is INetworkNode</c> is false
        /// there. The editor path looks the script's C# type up by its resource path instead, without creating an instance.
        /// </para>
        /// </summary>
        public static bool IsNetworkNode(Node node)
        {
            if (node is INetworkNode)
                return true;

            if (!Engine.IsEditorHint())
                return false;

            return GetScriptType(node) is Type type && typeof(INetworkNode).IsAssignableFrom(type);
        }

        /// <summary>
        /// The C# type of a node's script, found from the script's resource path. Never instantiates the script.
        /// </summary>
        public static Type GetScriptType(Node node)
        {
            if (node?.GetScript().As<Script>() is not Script script)
                return null;

            return ScriptTypeLookup.Get(script.ResourcePath);
        }

        /// <summary>
        /// Maps script resource paths to C# types, using the list Godot's source generator emits into each assembly
        /// (<see cref="AssemblyHasScriptsAttribute"/>). No GetTypes(), no instances.
        /// </summary>
        private static class ScriptTypeLookup
        {
            private static Dictionary<string, Type> s_map;

            public static Type Get(string path)
            {
                if (string.IsNullOrEmpty(path))
                    return null;

                s_map ??= Build();
                return s_map.TryGetValue(path, out var type) ? type : null;
            }

            private static Dictionary<string, Type> Build()
            {
                var map = new Dictionary<string, Type>();
                // Mirage compiled into the game assembly, or Mirage in its own assembly next to the game's:
                // either way the game's scripts are in the same load context as Mirage.
                var mirage = typeof(NetworkIdentity).Assembly;
                var context = AssemblyLoadContext.GetLoadContext(mirage);
                var assemblies = context?.Assemblies ?? new[] { mirage };
                foreach (var assembly in assemblies)
                {
                    AssemblyHasScriptsAttribute attr;
                    try
                    {
                        attr = assembly.GetCustomAttribute<AssemblyHasScriptsAttribute>();
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    if (attr?.ScriptTypes == null)
                        continue;

                    foreach (var type in attr.ScriptTypes)
                    {
                        // ScriptPathAttribute is inherited: inherit:false gives only the type's own script file
                        foreach (ScriptPathAttribute sp in type.GetCustomAttributes(typeof(ScriptPathAttribute), inherit: false))
                            map[sp.Path] = type;
                    }
                }
                return map;
            }
        }

        #endregion

        internal static string DescribeNode(Node node)
        {
            if (node == null)
                return "<null>";
            if (!IsInstanceValid(node))
                return "<freed>";
            if (node.IsInsideTree())
                return node.GetPath();

            // detached: path relative to the top node
            var sb = new StringBuilder(node.Name);
            for (var p = node.GetParent(); p != null; p = p.GetParent())
                sb.Insert(0, p.Name + "/");
            return sb.ToString();
        }

#if TOOLS
        private const string ResolvedNodesProperty = "network_nodes";

        /// <summary>
        /// Problems with this identity's setup, shown as the warning icon in the Scene dock.
        /// <para>
        /// Uses the same rules as the runtime (<see cref="Root"/>, <see cref="CollectNetworkNodes"/>, <see cref="FindFor"/>).
        /// The list of resolved network nodes is not a warning; it is the read-only "Network Nodes" property in the inspector.
        /// </para>
        /// </summary>
        public override string[] _GetConfigurationWarnings()
        {
            var warnings = new List<string>();
            try
            {
                CollectConfigurationWarnings(warnings);
            }
            catch (Exception e)
            {
                warnings.Add($"Could not check this NetworkIdentity: {e.Message}");
            }
            return warnings.ToArray();
        }

        /// <summary>Same output as the Scene dock warning. Public for tests and tools.</summary>
        public void CollectConfigurationWarnings(List<string> warnings)
        {
            var root = Root;

            if (root != this && !root.IsAncestorOf(this))
                warnings.Add($"Root '{root.Name}' is not this node or one of its ancestors. Network nodes are found under Root, and nodes find their identity by walking up from themselves, so Root must contain this identity.");

            // another identity claims the same root (resolved with the same structural scan the editor uses)
            var scanRoot = Engine.IsEditorHint() && IsInsideTree() ? EditorScanRootFor(this) : TopOf(this);
            foreach (var other in EnumerateIdentities(scanRoot))
            {
                if (other != this && other.Root == root)
                    warnings.Add($"'{other.Name}' also uses '{root.Name}' as its Root. Each network object needs its own root node; only one of them will be used. Set _root to \".\" on a container identity.");
            }

            // Transform breaks: a CanvasItem (or Node3D) whose parent has no transform does not follow Root.
            // Native classes are checked because a C# script that extends Node can sit on a Node2D, and then `is CanvasItem` is false.
            foreach (var (node, parent) in FindTransformBreaks(root))
                warnings.Add($"'{root.GetPathTo(node)}' ({node.GetClass()}) does not follow '{root.Name}': its parent '{parent.Name}' is a {parent.GetClass()}, which has no transform. Move it under a {(root.IsClass("Node3D") ? "Node3D" : "CanvasItem")} (network nodes can be anywhere under Root), or set top_level if that is intended.");

            var nodes = CollectNetworkNodes();
            if (nodes.Count > byte.MaxValue)
                warnings.Add($"{nodes.Count} network nodes found; at most {byte.MaxValue} are allowed per NetworkIdentity.");

            // nodes that need an identity but get none, inside this identity's own subtree (container layout)
            foreach (var n in EnumerateSubtree(this))
            {
                if (n != this && IsNetworkNode(n) && !nodes.Contains(n) && FindFor(n) == null)
                    warnings.Add($"'{n.Name}' is a network node but no NetworkIdentity owns it.");
            }

            if (warnings.Count > 0 && nodes.Count > 0)
                warnings.Add("Resolved network nodes (ComponentIndex order):\n" + DescribeResolvedNodes(nodes, null));
        }

        public override Godot.Collections.Array<Godot.Collections.Dictionary> _GetPropertyList()
        {
            var properties = new Godot.Collections.Array<Godot.Collections.Dictionary>();
            if (!Engine.IsEditorHint())
                return properties;

            // a read-only, editor-only (not saved) property that shows what the runtime will use
            properties.Add(new Godot.Collections.Dictionary
            {
                { "name", ResolvedNodesProperty },
                { "type", (int)Variant.Type.String },
                { "hint", (int)PropertyHint.MultilineText },
                { "usage", (int)(PropertyUsageFlags.Editor | PropertyUsageFlags.ReadOnly) },
            });
            return properties;
        }

        public override Variant _Get(StringName property)
        {
            if (property == ResolvedNodesProperty)
                return DescribeResolvedNodes();
            return default;
        }

        /// <summary>Human-readable list of resolved network nodes, plus the nodes of nested identities for context.</summary>
        public string DescribeResolvedNodes()
        {
            try
            {
                var nested = new List<(Node, NetworkIdentity)>();
                var nodes = CollectNetworkNodes(nested);
                return $"Root: {Root.Name} ({Root.GetClass()})\n" + DescribeResolvedNodes(nodes, nested);
            }
            catch (Exception e)
            {
                return $"error: {e.Message}";
            }
        }

        private string DescribeResolvedNodes(List<Node> nodes, List<(Node node, NetworkIdentity owner)> nested)
        {
            var sb = new StringBuilder();
            var root = Root;
            if (nodes.Count == 0)
                sb.Append("(no network nodes)\n");
            for (var i = 0; i < nodes.Count; i++)
            {
                var type = GetScriptType(nodes[i])?.Name ?? nodes[i].GetType().Name;
                var path = nodes[i] == root ? "." : root.GetPathTo(nodes[i]).ToString();
                sb.Append($"{i}: {path} ({type})\n");
            }
            if (nested != null)
            {
                foreach (var (node, owner) in nested)
                    sb.Append($"-: {root.GetPathTo(node)} belongs to nested '{owner.Name}'\n");
            }
            return sb.ToString().TrimEnd('\n');
        }

        /// <summary>
        /// Nodes under <paramref name="root"/> (nested objects skipped) that have a transform but whose parent does not,
        /// so they don't follow Root. CanvasLayer and Viewport parents are intentional and skipped.
        /// </summary>
        private List<(Node node, Node parent)> FindTransformBreaks(Node root)
        {
            var result = new List<(Node, Node)>();
            var space = root.IsClass("CanvasItem") ? "CanvasItem" : root.IsClass("Node3D") ? "Node3D" : null;
            if (space == null)
                return result;

            var stack = new Stack<Node>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                for (var i = n.GetChildCount() - 1; i >= 0; i--)
                {
                    var child = n.GetChild(i);
                    if (FindOnRootForWarnings(child) is NetworkIdentity other && other != this)
                        continue; // nested object: its own identity reports it

                    if (child.IsClass(space) && !n.IsClass(space)
                        && !n.IsClass("CanvasLayer") && !n.IsClass("Viewport")
                        && !(bool)child.Get("top_level"))
                        result.Add((child, n));

                    stack.Push(child);
                }
            }
            return result;
        }

        private static NetworkIdentity FindOnRootForWarnings(Node node)
        {
            // cheap structural check: self-rooted, or a direct child identity whose Root is the node
            if (node is NetworkIdentity self && self.Root == node)
                return self;
            var count = node.GetChildCount();
            for (var i = 0; i < count; i++)
            {
                if (node.GetChild(i) is NetworkIdentity child && child.Root == node)
                    return child;
            }
            return null;
        }
#endif
    }
}
