using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Mirage.Logging;

namespace Mirage
{
    public static class NodeHelper
    {
        private static readonly ILogger logger = LogFactory.GetLogger(typeof(NodeHelper));

        public static T GetSibling<T>(Node node) where T : class
        {
            return TryGetChild<T>(node.GetParent(), out var t) ? t : null;
        }
        public static bool TryGetSibling<T>(Node node, out T result) where T : class
        {
            return TryGetChild(node.GetParent(), out result);
        }

        /// <summary>
        /// Returns the direct child
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="node"></param>
        /// <returns></returns>
        public static T GetChild<T>(Node node) where T : class
        {
            return TryGetChild<T>(node, out var t) ? t : null;
        }
        /// <summary>
        /// Returns the direct child
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="node"></param>
        /// <returns></returns>
        public static bool TryGetChild<T>(Node node, out T result) where T : class
        {
            var children = node.GetChildren();
            foreach (var child in children)
            {
                if (child is T t)
                {
                    result = t;
                    return true;
                }
            }
            result = default;
            return false;
        }

        /// <summary>returns a depth-first list of nodes that are of type T</summary>
        public static List<T> GetAllChild<T>(Node node) where T : class
        {
            var results = new List<T>();
            GetAllChildInternal(node, results);
            return results;
        }
        /// <summary>returns a depth-first list of nodes that are of type T. List will be cleared before adding new items</summary>
        public static void GetAllChild<T>(Node node, List<T> results) where T : class
        {
            results.Clear();
            GetAllChildInternal(node, results);
        }
        private static void GetAllChildInternal<T>(Node node, List<T> results) where T : class
        {
            var children = node.GetChildren();
            foreach (var child in children)
            {
                if (child is T t)
                    results.Add(t);

                // check grandchildren 
                GetAllChildInternal(child, results);
            }
        }

        public static T GetParent<T>(Node node, bool includeSiblings) where T : class
        {
            return TryGetParent(node, includeSiblings, out T result) ? result : null;
        }

        /// <summary>
        /// tries to get a node of type T in the parent, if <paramref name="includeSiblings"/> is true it will include siblings on each parent as well
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="node"></param>
        /// <param name="includeSiblings"></param>
        /// <returns></returns>
        public static bool TryGetParent<T>(Node node, bool includeSiblings, out T result) where T : class
        {
            var parent = node.GetParent();
            // not more parents, failed to find matching node
            if (parent == null)
            {
                result = null;
                return false;
            }

            // if the parent is T, then return it
            if (parent is T t)
            {
                result = t;
                return true;
            }

            // if the node had any Sibling of type T, then return it
            // note: TryGetChild(node.GetParent()) and TryGetSibling(node) are the same
            if (includeSiblings)
            {
                if (TryGetChild<T>(parent, out var t1))
                {
                    result = t1;
                    return true;
                }
            }

            // didn't find out, check next parent
            return TryGetParent(parent, includeSiblings, out result);
        }

        /// <summary>
        /// Return all <see cref="NetworkIdentity"/>  in the current level 
        /// </summary>
        /// <param name="node"></param>
        /// <returns></returns>
        internal static IEnumerable<NetworkIdentity> GetAllNetworkIdentities(this Node node)
        {
            return node.GetTree().GetNodesInGroup(nameof(NetworkIdentity)).OfType<NetworkIdentity>();
        }

        /// <summary>
        /// Old lookup. It now uses the one rule every lookup uses: the nearest identity whose Root is the node or one of its
        /// ancestors (<see cref="NetworkIdentity.FindFor"/>). <paramref name="includeChild"/> is ignored: an identity that is
        /// a direct child of <paramref name="node"/> with Root unset already has <paramref name="node"/> as its Root.
        /// </summary>
        [Obsolete("Use NetworkIdentity.FindFor(node), or NetworkIdentity.FindOnRoot(root) for an exact root.")]
        public static NetworkIdentity GetNetworkIdentity(Node node, bool includeChild) => NetworkIdentity.FindFor(node);

        /// <inheritdoc cref="GetNetworkIdentity(Node, bool)"/>
        [Obsolete("Use INetworkNode.Identity, or NetworkIdentity.FindFor(node).")]
        public static NetworkIdentity GetNetworkIdentity<T>(this T node)
            // extension method will show up if the class is INetworkNode
            where T : Node, INetworkNode
            => NetworkIdentity.FindFor(node);

        /// <summary>
        /// The network nodes of <paramref name="identity"/>, collected with the same rule the runtime uses.
        /// </summary>
        public static INetworkNode[] FindNetworkBehaviours(NetworkIdentity identity) => identity.NetworkBehaviours;
    }
}

