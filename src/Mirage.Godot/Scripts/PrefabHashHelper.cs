using System;
using Godot;

namespace Mirage
{
    public static class PrefabHashHelper
    {
        // Why res:// paths and not resource UIDs (uid://)? UIDs would survive moving a file, but in an exported build
        // ResourceLoader.GetResourceUid returns -1 and ResourceUid.PathToUid returns the plain path: text scenes are
        // converted to binary on export, and the .tscn whose header holds the UID is no longer in the pack. When running
        // from the project folder both work, so an editor-run host and an exported client would disagree on every hash.
        // ResourcePath and SceneFilePath keep the original res:// path in both, so the path is what both sides agree on.
        // Nothing should persist these hashes (saves, replays); persist a game-level id instead.

        /// <summary>
        /// Hash of a prefab, from its res:// path. Never 0, which means "no prefab". Moving or renaming the file changes it.
        /// </summary>
        public static int GetPrefabHash(PackedScene prefab)
        {
            if (prefab == null)
                throw new ArgumentNullException(nameof(prefab));

            var path = prefab.ResourcePath;
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("The PackedScene has no ResourcePath (it was built at runtime or is embedded), so it has no stable prefab hash. Register it with an explicit hash instead.", nameof(prefab));

            return GetResourceHash(path);
        }

        /// <summary>
        /// Stable, non-zero 32-bit hash of a resource path. Used for prefabs and for the level part of scene ids.
        /// </summary>
        public static int GetResourceHash(string path)
        {
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("path was empty", nameof(path));

            return NonZero(path.GetStableHashCode());
        }

        /// <summary>
        /// The object part of a scene id: FNV-1a of the identity's path relative to its level's root.
        /// <para>Stronger than <see cref="StringHash.GetStableHashCode"/>, which collides for names like "Node2a" and "Node3B".</para>
        /// </summary>
        public static int GetSceneObjectHash(string relativePath)
        {
            return NonZero((int)Fnv1a32(relativePath));
        }

        /// <summary>Scene id = level hash in the upper 32 bits, object hash in the lower 32 bits.</summary>
        public static ulong? ToSceneId(int? sceneHash, int prefabHash)
        {
            if (sceneHash.HasValue)
            {
                return (((ulong)sceneHash.Value) << 32) | (uint)prefabHash;
            }
            return null;
        }

        // 0 means "no prefab hash" in Mirage, never return it
        private static int NonZero(int hash) => hash == 0 ? 1 : hash;

        internal static uint Fnv1a32(string text)
        {
            unchecked
            {
                var hash = 2166136261u;
                foreach (var c in text)
                {
                    hash = (hash ^ (byte)c) * 16777619u;
                    hash = (hash ^ (byte)(c >> 8)) * 16777619u;
                }
                return hash;
            }
        }

        internal const ulong Fnv64Offset = 14695981039346656037ul;

        internal static ulong Fnv1a64(ulong hash, string text)
        {
            unchecked
            {
                foreach (var c in text)
                {
                    hash = (hash ^ (byte)c) * 1099511628211ul;
                    hash = (hash ^ (byte)(c >> 8)) * 1099511628211ul;
                }
                return hash;
            }
        }

        internal static ulong Fnv1a64(ulong hash, long value)
        {
            unchecked
            {
                for (var i = 0; i < 8; i++)
                    hash = (hash ^ (byte)(value >> (i * 8))) * 1099511628211ul;
                return hash;
            }
        }
    }
}
