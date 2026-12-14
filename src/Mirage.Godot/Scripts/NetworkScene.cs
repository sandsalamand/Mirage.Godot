using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Godot;
using Mirage.Logging;

namespace Mirage
{
    /// <summary>
    /// Summary of the scene objects of one level, sent by a client in its scene-ready handshake so the server can refuse a
    /// client whose level differs (another build, or a changed scene) before it spawns anything.
    /// </summary>
    public struct SceneManifest
    {
        /// <summary>Hash of the level's res:// path: the upper 32 bits of its scene ids.</summary>
        public int LevelHash;
        /// <summary>The level's res:// path, for messages.</summary>
        public string LevelPath;
        /// <summary>Number of scene objects in the level.</summary>
        public int Count;
        /// <summary>Hash over the level hash and the sorted (object hash, relative path) pairs.</summary>
        public ulong Hash;
        /// <summary>
        /// The scene objects' paths relative to the level root, sorted. Only filled when asked for (for example in debug
        /// builds), so the other side can say which entries differ. Null otherwise.
        /// </summary>
        public string[] Paths;

        public override string ToString() => $"SceneManifest['{LevelPath}', {Count} scene objects, Hash:{Hash:X16}]";
    }

    /// <summary>
    /// One scene object of a level.
    /// </summary>
    public readonly struct SceneObjectEntry
    {
        public readonly NetworkIdentity Identity;
        /// <summary>The identity node's path relative to the level root, as saved in the scene files (for example "Entities/Turret/Identity").</summary>
        public readonly string RelativePath;
        public readonly int LevelHash;
        public readonly int ObjectHash;
        public ulong SceneId => PrefabHashHelper.ToSceneId(LevelHash, ObjectHash).Value;

        public SceneObjectEntry(NetworkIdentity identity, string relativePath, int levelHash, int objectHash)
        {
            Identity = identity;
            RelativePath = relativePath;
            LevelHash = levelHash;
            ObjectHash = objectHash;
        }

        public override string ToString() => $"{SceneId:X16} {RelativePath}";
    }

    /// <summary>
    /// Marks the scene file it is saved in as a network level. Every <see cref="NetworkIdentity"/> loaded as part of that
    /// scene file becomes a scene object, including identities in nested scene instances and editable children. There is
    /// no list to maintain. Identities instantiated or created at runtime are not scene objects.
    /// <para>
    /// Scene id = hash of the level's res:// path (upper 32 bits) and FNV-1a of the identity's path relative to the level
    /// root (lower 32 bits). The paths are read once, when this node enters the tree: every node of the level exists then,
    /// with its saved name, and no _Ready has run. So the ids don't depend on where the level sits at runtime (/root/...,
    /// SubViewports, autoload order, engine-generated names), only on the saved scenes. Renaming or moving a node inside a
    /// level changes its id; both peers run the same build, and the manifest handshake catches one that doesn't.
    /// </para>
    /// <para>
    /// Put exactly one NetworkScene in each level, anywhere in it. Not in a prefab that is spawned at runtime. A level must
    /// not be loaded twice at the same time (its ids would collide): the second copy logs an error and its identities stay
    /// unspawned.
    /// </para>
    /// </summary>
    [GlobalClass, Tool]
    public partial class NetworkScene : Node
    {
        private static readonly ILogger logger = LogFactory.GetLogger<NetworkScene>();

        private static readonly List<NetworkScene> s_active = new List<NetworkScene>();
        private static readonly Dictionary<ulong, SceneObjectEntry> s_bySceneId = new Dictionary<ulong, SceneObjectEntry>();

        /// <summary>The NetworkScenes in the tree that registered their scene objects, in the order they entered.</summary>
        public static IReadOnlyList<NetworkScene> Active => s_active;

        private SceneObjectEntry[] _entries;

        /// <summary>The root of the scene file this marker was loaded from.</summary>
        public Node LevelRoot { get; private set; }

        /// <summary>
        /// False once the level is going away: the marker is outside the tree, or it or one of its ancestors (the level
        /// root, typically) is queued for deletion. A queued level stays in the tree, and registered, until the end of the
        /// frame, so a scene-ready message built in the frame of an unload would still list it.
        /// </summary>
        public bool IsLeaving
        {
            get
            {
                if (!IsInsideTree())
                    return true;
                for (Node node = this; node != null; node = node.GetParent())
                {
                    if (node.IsQueuedForDeletion())
                        return true;
                }
                return false;
            }
        }
        public string LevelPath { get; private set; }
        public int LevelHash { get; private set; }
        public SceneManifest Manifest { get; private set; }
        public IReadOnlyList<SceneObjectEntry> Entries => _entries ?? Array.Empty<SceneObjectEntry>();

        public override void _EnterTree()
        {
            if (Engine.IsEditorHint())
                return;

            if (_entries == null)
                Build();

            Activate();
        }

        public override void _ExitTree()
        {
            if (Engine.IsEditorHint())
                return;

            Deactivate();
        }

#if TOOLS
        /// <summary>
        /// Problems with the level's scene objects, shown as the warning icon in the Scene dock: 32-bit id collisions,
        /// more than one marker, no identities. The ids are computed the same way as at runtime, and nothing is written
        /// into the scene.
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
                warnings.Add($"Could not check this level's scene objects: {e.Message}");
            }
            return warnings.ToArray();
        }
#endif

        /// <summary>Same output as the Scene dock warning. Public for tests and tools.</summary>
        public void CollectConfigurationWarnings(List<string> warnings)
        {
            var levelRoot = FindLevelRoot(this);

            var markers = new List<Node>();
            CollectMarkers(levelRoot, levelRoot, markers);
            if (markers.Count > 1)
                warnings.Add($"This level has {markers.Count} NetworkScene nodes. Keep exactly one per level; only the first is used.");

            var path = levelRoot.SceneFilePath;
            var levelHash = string.IsNullOrEmpty(path) ? 0 : PrefabHashHelper.GetResourceHash(path);
            var entries = CollectEntries(levelRoot, levelHash, out var errors);
            warnings.AddRange(errors);
            if (entries.Length == 0 && errors.Count == 0)
                warnings.Add("This level has no NetworkIdentity, so it needs no NetworkScene.");
        }

        private static void CollectMarkers(Node node, Node levelRoot, List<Node> markers)
        {
            if (node is NetworkScene && IsFromSceneFile(node, levelRoot))
                markers.Add(node);
            var count = node.GetChildCount();
            for (var i = 0; i < count; i++)
                CollectMarkers(node.GetChild(i), levelRoot, markers);
        }

        private void Build()
        {
            LevelRoot = FindLevelRoot(this);
            LevelPath = LevelRoot.SceneFilePath;
            if (string.IsNullOrEmpty(LevelPath))
            {
                logger.LogError($"NetworkScene '{GetPath()}': its level root '{LevelRoot.Name}' has no scene file. A NetworkScene must be saved in a level's scene file.");
                _entries = Array.Empty<SceneObjectEntry>();
                return;
            }

            LevelHash = PrefabHashHelper.GetResourceHash(LevelPath);
            _entries = CollectEntries(LevelRoot, LevelHash, out var errors);
            foreach (var error in errors)
                logger.LogError($"NetworkScene '{LevelPath}': {error}");

            Manifest = CreateManifest(LevelPath, LevelHash, _entries, includePaths: false);

            if (logger.LogEnabled()) logger.Log($"NetworkScene '{LevelPath}' found {_entries.Length} scene objects, {Manifest}");
        }

        private void Activate()
        {
            if (s_active.Contains(this) || string.IsNullOrEmpty(LevelPath))
                return;

            foreach (var other in s_active)
            {
                if (other.LevelRoot == LevelRoot)
                {
                    logger.LogError($"Level '{LevelPath}' has more than one NetworkScene ('{other.GetPath()}' and '{GetPath()}'). Only the first one is used.");
                    return;
                }
                if (other.LevelPath == LevelPath)
                {
                    // ids are (level, path), so a second copy would get the first copy's ids
                    logger.LogError($"Level '{LevelPath}' is loaded twice ('{other.LevelRoot.GetPath()}' and '{LevelRoot.GetPath()}'). A level can only be loaded once at a time: the second copy's {_entries.Length} identities are not scene objects and will never spawn.");
                    return;
                }
                if (other.LevelHash == LevelHash)
                {
                    logger.LogError($"Levels '{other.LevelPath}' and '{LevelPath}' have the same 32-bit path hash {LevelHash:X8}. Rename or move one of the scene files: the second one's identities are not scene objects.");
                    return;
                }
            }

            foreach (var entry in _entries)
            {
                if (s_bySceneId.TryGetValue(entry.SceneId, out var existing) && existing.Identity != entry.Identity && IsInstanceValid(existing.Identity))
                {
                    logger.LogError($"Scene id {entry.SceneId:X16} of '{entry.RelativePath}' in '{LevelPath}' is already used by '{existing.RelativePath}'. Rename one of the nodes.");
                    continue;
                }
                s_bySceneId[entry.SceneId] = entry;
                entry.Identity.SceneId = entry.SceneId;
            }

            s_active.Add(this);
        }

        private void Deactivate()
        {
            if (!s_active.Remove(this))
                return;

            foreach (var entry in _entries)
            {
                if (s_bySceneId.TryGetValue(entry.SceneId, out var existing) && existing.Identity == entry.Identity)
                    s_bySceneId.Remove(entry.SceneId);
            }
        }

        /// <summary>The root of the scene file <paramref name="node"/> was loaded from: the top of its Owner chain.</summary>
        public static Node FindLevelRoot(Node node)
        {
            var root = node;
            while (root.Owner != null)
                root = root.Owner;
            return root;
        }

        /// <summary>The active marker of the level whose root is <paramref name="levelRoot"/>, or null.</summary>
        public static NetworkScene FindActive(Node levelRoot)
        {
            foreach (var scene in s_active)
            {
                if (scene.LevelRoot == levelRoot)
                    return scene;
            }
            return null;
        }

        /// <summary>
        /// Every NetworkIdentity loaded as part of <paramref name="levelRoot"/>'s scene file, with its scene id. Works on a
        /// tree outside the SceneTree, so tools and tests can use it on a freshly instantiated scene. Ids that collide in 32
        /// bits are reported in <paramref name="errors"/>, and the later identity is left out.
        /// </summary>
        public static SceneObjectEntry[] CollectEntries(Node levelRoot, int levelHash, out List<string> errors)
        {
            errors = new List<string>();
            var entries = new List<SceneObjectEntry>();
            var byHash = new Dictionary<int, string>();

            var stack = new Stack<Node>();
            stack.Push(levelRoot);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                // reverse, so nodes are visited in scene order (only matters for messages)
                var count = node.GetChildCount();
                for (var i = count - 1; i >= 0; i--)
                    stack.Push(node.GetChild(i));

                if (node is not NetworkIdentity identity || !IsFromSceneFile(identity, levelRoot))
                    continue;

                var relativePath = GetRelativePath(levelRoot, identity);
                var objectHash = PrefabHashHelper.GetSceneObjectHash(relativePath);

                if (byHash.TryGetValue(objectHash, out var otherPath))
                {
                    errors.Add($"'{otherPath}' and '{relativePath}' have the same 32-bit scene id hash {objectHash:X8}. Rename one of the nodes: '{relativePath}' is not a scene object until then.");
                    continue;
                }

                byHash.Add(objectHash, relativePath);
                entries.Add(new SceneObjectEntry(identity, relativePath, levelHash, objectHash));
            }

            return entries.ToArray();
        }

        /// <summary>
        /// True if <paramref name="node"/> was created by instantiating <paramref name="levelRoot"/>'s scene, directly or
        /// through nested scene instances. Nodes added at runtime have no owner, or the root of a runtime instance as owner.
        /// </summary>
        public static bool IsFromSceneFile(Node node, Node levelRoot)
        {
            if (node == levelRoot)
                return true;

            for (var owner = node.Owner; owner != null; owner = owner.Owner)
            {
                if (owner == levelRoot)
                    return true;
            }
            return false;
        }

        /// <summary>Path from <paramref name="levelRoot"/> to <paramref name="node"/>, by walking parents. Works outside the SceneTree.</summary>
        public static string GetRelativePath(Node levelRoot, Node node)
        {
            if (node == levelRoot)
                return ".";

            var names = new List<string>();
            for (var current = node; current != levelRoot; current = current.GetParent())
            {
                if (current == null)
                    throw new InvalidOperationException($"'{node.Name}' is not under the level root '{levelRoot.Name}'");
                names.Add(current.Name);
            }
            names.Reverse();
            return string.Join("/", names);
        }

        public static SceneManifest CreateManifest(string levelPath, int levelHash, IReadOnlyList<SceneObjectEntry> entries, bool includePaths)
        {
            var sorted = entries.OrderBy(x => x.RelativePath, StringComparer.Ordinal).ToArray();
            var hash = PrefabHashHelper.Fnv64Offset;
            hash = PrefabHashHelper.Fnv1a64(hash, levelHash);
            foreach (var entry in sorted)
            {
                hash = PrefabHashHelper.Fnv1a64(hash, entry.ObjectHash);
                hash = PrefabHashHelper.Fnv1a64(hash, entry.RelativePath);
            }

            return new SceneManifest
            {
                LevelHash = levelHash,
                LevelPath = levelPath,
                Count = sorted.Length,
                Hash = hash,
                Paths = includePaths ? sorted.Select(x => x.RelativePath).ToArray() : null,
            };
        }

        /// <summary>
        /// The manifests of every active level, sorted by level hash. A client sends them in its scene-ready handshake.
        /// A level that is leaving (<see cref="IsLeaving"/>: queued for deletion, or outside the tree) is left out.
        /// </summary>
        /// <param name="includePaths">Also send the scene objects' paths, so the server can say which differ (debug builds).</param>
        public static SceneManifest[] GetActiveManifests(bool includePaths = false)
        {
            return s_active
                .Where(x => !x.IsLeaving)
                .Select(x => includePaths ? CreateManifest(x.LevelPath, x.LevelHash, x._entries, includePaths: true) : x.Manifest)
                .OrderBy(x => x.LevelHash)
                .ToArray();
        }

        /// <summary>
        /// Compares a client's manifests with the levels active here. A level that is leaving here (<see cref="IsLeaving"/>)
        /// counts as not loaded.
        /// </summary>
        /// <param name="remote">The client's manifests.</param>
        /// <param name="requireAllLocal">
        /// Also fail when a level active here is missing on the client. Leave it false only if clients can be in a subset of
        /// the server's levels (and never see the other levels' objects).
        /// </param>
        /// <param name="reason">Empty if they match; otherwise which levels differ and how (counts), readable for players.</param>
        /// <param name="details">
        /// The first <paramref name="maxPaths"/> paths that are only here or only on the client, per differing level, when
        /// the client sent its paths (<see cref="GetActiveManifests"/> with includePaths). Empty otherwise.
        /// </param>
        /// <returns>True if they match.</returns>
        public static bool CompareManifests(SceneManifest[] remote, bool requireAllLocal, out string reason, out string details, int maxPaths = 5)
        {
            remote ??= Array.Empty<SceneManifest>();
            var local = new Dictionary<int, NetworkScene>();
            foreach (var scene in s_active)
            {
                if (!scene.IsLeaving)
                    local.TryAdd(scene.LevelHash, scene);
            }

            var reasons = new StringBuilder();
            var detailText = new StringBuilder();
            var seen = new HashSet<int>();

            foreach (var manifest in remote)
            {
                seen.Add(manifest.LevelHash);
                if (!local.TryGetValue(manifest.LevelHash, out var scene))
                {
                    Append(reasons, $"the client has level '{manifest.LevelPath}' ({manifest.Count} scene objects), which isn't loaded on the server");
                    continue;
                }

                if (scene.Manifest.Hash == manifest.Hash && scene.Manifest.Count == manifest.Count)
                    continue;

                Append(reasons, $"level '{scene.LevelPath}' differs: {scene.Manifest.Count} scene objects on the server, {manifest.Count} on the client");
                if (manifest.Paths != null)
                {
                    var here = new HashSet<string>(scene._entries.Select(x => x.RelativePath), StringComparer.Ordinal);
                    var there = new HashSet<string>(manifest.Paths, StringComparer.Ordinal);
                    var onlyHere = here.Where(p => !there.Contains(p)).OrderBy(p => p, StringComparer.Ordinal).ToList();
                    var onlyThere = there.Where(p => !here.Contains(p)).OrderBy(p => p, StringComparer.Ordinal).ToList();
                    Append(detailText, $"'{scene.LevelPath}': only on the server: {DescribePaths(onlyHere, maxPaths)}; only on the client: {DescribePaths(onlyThere, maxPaths)}");
                }
            }

            if (requireAllLocal)
            {
                foreach (var scene in local.Values)
                {
                    if (!seen.Contains(scene.LevelHash))
                        Append(reasons, $"level '{scene.LevelPath}' ({scene.Manifest.Count} scene objects) is loaded on the server but not on the client");
                }
            }

            reason = reasons.ToString();
            details = detailText.ToString();
            return reason.Length == 0;
        }

        private static void Append(StringBuilder builder, string text)
        {
            if (builder.Length > 0)
                builder.Append("; ");
            builder.Append(text);
        }

        private static string DescribePaths(List<string> paths, int max)
        {
            if (paths.Count == 0)
                return "none";
            var shown = string.Join(", ", paths.Take(max).Select(p => $"'{p}'"));
            return paths.Count > max ? $"{shown} and {paths.Count - max} more" : shown;
        }

        /// <summary>All registered scene identities that still exist, level by level.</summary>
        public static IEnumerable<NetworkIdentity> GetAllSceneIdentities()
        {
            foreach (var scene in s_active)
            {
                foreach (var entry in scene._entries)
                {
                    if (IsInstanceValid(entry.Identity) && entry.Identity.SceneId == entry.SceneId)
                        yield return entry.Identity;
                }
            }
        }
    }
}
