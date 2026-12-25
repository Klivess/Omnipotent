using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Omnipotent.Services.OmniBlox.Build;
using Omnipotent.Services.OmniBlox.Core;

namespace Omnipotent.Services.OmniBlox.Pipeline
{
    /// <summary>
    /// What a picture or a map report needs of a compiled world, without the place document, which is many times larger.
    /// Shared between requests that run at the same time: nothing that reads it may change it.
    /// </summary>
    public sealed class CompiledWorld
    {
        private readonly SceneDocument? scene;
        private readonly GameManifest? manifest;
        private readonly ExceptionDispatchInfo? unreadable;

        public CompiledWorld(CompileResult result, GameWorkspace workspace)
        {
            Parts = result.Parts;
            Terrain = result.Terrain;
            Ok = result.Ok;
            Errors = result.Errors.ToList();
            // A scene.json that cannot be read is a compile error too. Whoever only reports that must not trip over it here.
            try
            {
                scene = workspace.LoadScene();
                manifest = workspace.LoadManifest();
            }
            catch (Exception ex) { unreadable = ExceptionDispatchInfo.Capture(ex); }
        }

        public IReadOnlyList<WorldPart> Parts { get; }
        public TerrainMap? Terrain { get; }
        public bool Ok { get; }
        public IReadOnlyList<string> Errors { get; }
        public bool IsEmpty => Parts.Count == 0 && Terrain == null;

        /// <summary>The scene as it was read with the compile (throws what reading it threw).</summary>
        public SceneDocument Scene { get { unreadable?.Throw(); return scene!; } }
        public GameManifest Manifest { get { unreadable?.Throw(); return manifest!; } }
    }

    /// <summary>
    /// The dashboard's compiled worlds, for a few minutes: the World tab asks for the map report and several pictures of
    /// one unchanged world, and each used to compile it again (four compiles in 17 s, 25 Dec 2026; minutes each after a start).
    ///
    /// Source of truth: the workspace's files and the library's models. Every write of a workspace file changes the key
    /// (<see cref="Stamp"/>). A model that is measured or labelled again does not, so a world is kept at most
    /// <see cref="KeepFor"/> after it was compiled, on top of the time the pictures themselves are kept. A world that did not
    /// compile, or whose files changed meanwhile, is not kept at all: a model file that could not be read once is tried again
    /// for the next picture. At most <see cref="MaxWorlds"/> stay in memory. Agents' tools, launches and playtests do not use
    /// this: <see cref="StudioContext.Compile"/> is the way straight to the files.
    /// </summary>
    internal sealed class CompiledWorlds
    {
        internal static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(2);
        internal const int MaxWorlds = 3;

        private readonly SingleFlightCache cache;

        public CompiledWorlds(Func<DateTime>? clock = null) =>
            cache = new SingleFlightCache(KeepFor, MaxWorlds, maxConcurrent: 2, clock, ageFromCompletion: true);

        /// <summary>The game's world as its files are now, and whether another request had compiled it already.</summary>
        public async Task<(CompiledWorld World, bool Reused)> GetAsync(StudioContext ctx, string gameId)
        {
            var workspace = ctx.Workspace(gameId);
            string stamp = Stamp(workspace);
            bool compiled = false;
            var world = await cache.GetAsync($"world|{gameId}|{stamp}",
                () => { compiled = true; return ctx.CompileWorld(gameId); },
                keep: w => w.Ok && StillIs(workspace, stamp));
            return (world, !compiled);
        }

        private static bool StillIs(GameWorkspace workspace, string stamp)
        {
            try { return Stamp(workspace) == stamp; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>The workspace's state without reading any file: paths, sizes and write times.</summary>
        internal static string Stamp(GameWorkspace workspace)
        {
            var sb = new StringBuilder();
            foreach (var file in workspace.ListFiles())
                sb.Append(file.Path).Append('|').Append(file.Bytes).Append('|').Append(file.ModifiedUtc.Ticks).Append('\n');
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())), 0, 12);
        }
    }
}
