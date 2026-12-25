using System.Text;
using System.Text.RegularExpressions;
using Omnipotent.Services.OmniBlox;
using Omnipotent.Services.OmniBlox.Build;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Services.OmniBlox.Rbx;

namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>
    /// What a world costs to look at: one compile for the map report and every picture of the same files, models and their
    /// pictures fetched several at a time, and the same results as when each was made alone.
    /// </summary>
    public class WorldReuseTests
    {
        /// <summary>A studio with one game whose world is two trees, a rock, a block and a spawn.</summary>
        private static (StudioHarness H, string GameId) World()
        {
            var h = new StudioHarness();
            TestModels.Seed(h.Ctx.Library);
            string id = h.Orchestrator.StartGame();
            var ws = h.Ctx.Workspace(id);
            ws.EnsureCreated(new GameManifest { Title = "Two Trees" });
            var scene = new SceneDocument();
            scene.Bounds.Area = new[] { -60f, -60, 60, 60 };
            scene.Objects.Add(new SceneObject { Id = "ground", Name = "Ground", Position = new[] { 0f, -1, 0 }, Size = new[] { 120f, 2, 120 }, Color = "#50A046" });
            scene.Objects.Add(new SceneObject { Id = "spawn", Kind = SceneKinds.Spawn, Name = "Spawn", Position = new[] { 0f, 0.5f, 0 } });
            scene.Objects.Add(new SceneObject { Id = "oak1", Kind = SceneKinds.Asset, Name = "Oak", AssetId = TestModels.Oak, Position = new[] { 20f, 0, 10 } });
            scene.Objects.Add(new SceneObject { Id = "oak2", Kind = SceneKinds.Asset, Name = "Oak", AssetId = TestModels.Oak, Position = new[] { -20f, 0, 15 } });
            scene.Objects.Add(new SceneObject { Id = "rock", Kind = SceneKinds.Asset, Name = "Rock", AssetId = TestModels.Rock, Position = new[] { 5f, 0, -25 } });
            ws.SaveScene(scene);
            return (h, id);
        }

        /// <summary>A place file without the ids each writing of it makes up.</summary>
        private static string Place(byte[] xml) => Regex.Replace(Encoding.UTF8.GetString(xml), "RBX[0-9A-F]{32}", "RBX");

        // ─────────────── models fetched ahead ───────────────

        [Fact]
        public void TheCompiler_AsksForItsModelsOnce_AndBuildsTheSamePlace()
        {
            var (h, id) = World();
            using var closing = h;
            var asked = new List<List<long>>();
            CompileResult Compile(Action<IEnumerable<long>>? prefetch) => PlaceCompiler.Compile(new CompileInput
            {
                GameId = id, Workspace = h.Ctx.Workspace(id), LoadAsset = h.Ctx.Library.LoadModel, AssetInfo = h.Ctx.AssetInfo, PrefetchAssets = prefetch,
            });
            var with = Compile(ids => { var list = ids.ToList(); asked.Add(list); h.Ctx.Library.Prefetch(list); });
            var without = Compile(null);
            Assert.True(with.Ok, string.Join("; ", with.Errors));
            Assert.Equal(new[] { TestModels.Oak, TestModels.Rock }, Assert.Single(asked));
            Assert.Equal(Place(without.PlaceXml), Place(with.PlaceXml));
        }

        [Fact]
        public void APlaytestBuild_FetchesItsModelsAhead()
        {
            var (h, id) = World();
            using var closing = h;
            int before = h.Ctx.Library.Prefetches;
            var built = h.Ctx.Playtests.Build(id, "current", Playtests.Studio);
            Assert.True(built.Compile.Ok);
            Assert.Equal(before + 1, h.Ctx.Library.Prefetches);
        }

        [Fact]
        public void ACancelledPlaytest_StopsBeforeItsModelsAreFetched()
        {
            var (h, id) = World();
            using var closing = h;
            int before = h.Ctx.Library.Prefetches;
            Assert.Throws<OperationCanceledException>(() => h.Ctx.Playtests.Build(id, "current", Playtests.Studio, (_, _) => throw new OperationCanceledException()));
            Assert.Equal(before, h.Ctx.Library.Prefetches);
        }

        // ─────────────── one compile for every view ───────────────

        [Fact]
        public async Task TheReportAndThePictures_AskedForTogether_ShareOneCompile_AndLookAsBefore()
        {
            var (h, id) = World();
            using var closing = h;
            string report = OmniBloxViews.Serialize(OmniBloxViews.Map(h.Ctx, id)!);
            byte[] iso = h.Ctx.RenderCompiled(id, h.Ctx.Compile(id, placeFile: false), "iso", 320, 200, caption: false);

            var worlds = new CompiledWorlds(() => h.Now);
            var asked = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => worlds.GetAsync(h.Ctx, id)));
            Assert.Single(asked, a => !a.Reused);
            Assert.All(asked, a => Assert.Same(asked[0].World, a.World));

            // Both ways round, and twice: nothing made from the shared world changes it.
            var world = asked[0].World;
            for (int i = 0; i < 2; i++)
            {
                var drawn = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => StudioContext.RenderPicture(h.Ctx.RenderWorldFor(world), "iso", 320, 200, caption: false))));
                Assert.All(drawn, picture => Assert.Equal(iso, picture));
                Assert.Equal(report, OmniBloxViews.Serialize(OmniBloxViews.Map(h.Ctx, world)));
            }
        }

        [Fact]
        public async Task AChangedFile_IsCompiledAgain_AndSoIsAnOldWorld()
        {
            var (h, id) = World();
            using var closing = h;
            var worlds = new CompiledWorlds(() => h.Now);
            Assert.False((await worlds.GetAsync(h.Ctx, id)).Reused);
            Assert.True((await worlds.GetAsync(h.Ctx, id)).Reused);

            var ws = h.Ctx.Workspace(id);
            var scene = ws.LoadScene();
            scene.Objects.RemoveAll(o => o.Id == "rock");
            ws.SaveScene(scene);
            var (world, reused) = await worlds.GetAsync(h.Ctx, id);
            Assert.False(reused);
            Assert.DoesNotContain(world.Parts, p => p.ObjectId == "rock");
            Assert.Null(world.Scene.Find("rock"));

            h.Now += CompiledWorlds.KeepFor; // a model may have been labelled again meanwhile
            Assert.False((await worlds.GetAsync(h.Ctx, id)).Reused);
        }

        [Fact]
        public async Task AWorldThatDidNotCompile_IsNotKept()
        {
            var (h, id) = World();
            using var closing = h;
            string model = h.Ctx.Library.CleanModelPath(TestModels.Rock);
            File.Move(model, model + ".away"); // a model file that cannot be read just now
            var worlds = new CompiledWorlds(() => h.Now);
            var broken = (await worlds.GetAsync(h.Ctx, id)).World;
            Assert.False(broken.Ok);
            Assert.Contains(broken.Errors, e => e.Contains("rock"));
            File.Move(model + ".away", model);
            var (world, reused) = await worlds.GetAsync(h.Ctx, id);
            Assert.False(reused);
            Assert.True(world.Ok, string.Join("; ", world.Errors));
        }

        [Fact]
        public async Task AnUnreadableScene_IsACompileError_UntilSomebodyNeedsTheScene()
        {
            var (h, id) = World();
            using var closing = h;
            File.WriteAllText(h.Ctx.Workspace(id).ScenePath, "{ not json");
            var world = (await new CompiledWorlds().GetAsync(h.Ctx, id)).World;
            Assert.False(world.Ok);
            Assert.True(world.IsEmpty);
            Assert.Contains("scene.json", world.Errors[0]);
            Assert.ThrowsAny<Newtonsoft.Json.JsonException>(() => world.Scene);
        }

        [Fact]
        public async Task AComputationLongerThanItsLife_IsStillReused_WhenItsAgeCountsFromItsEnd()
        {
            var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
            int built = 0;
            object Slow() { built++; now += TimeSpan.FromMinutes(3); return new object(); }

            var fromEnd = new SingleFlightCache(TimeSpan.FromMinutes(2), 3, 2, () => now, ageFromCompletion: true);
            var first = await fromEnd.GetAsync("world", Slow);
            now += TimeSpan.FromSeconds(119);
            Assert.Same(first, await fromEnd.GetAsync("world", Slow));
            now += TimeSpan.FromSeconds(1);
            Assert.NotSame(first, await fromEnd.GetAsync("world", Slow));
            Assert.Equal(2, built);

            // The other caches keep their rule: from when it was asked for.
            var fromStart = new SingleFlightCache(TimeSpan.FromMinutes(2), 3, 2, () => now);
            first = await fromStart.GetAsync("world", Slow);
            Assert.NotSame(first, await fromStart.GetAsync("world", Slow));
        }

        [Fact]
        public async Task AResultNotToBeKept_GoesToThoseWaiting_AndToNobodyElse()
        {
            var cache = new SingleFlightCache(TimeSpan.FromMinutes(10), 3, 2);
            var gate = new TaskCompletionSource<object>();
            int built = 0;
            Task<object> Build() { Interlocked.Increment(ref built); return gate.Task; }
            var waiting = Enumerable.Range(0, 3).Select(_ => cache.GetAwaitedAsync("world", Build, keep: _ => false)).ToList();
            var result = new object();
            gate.SetResult(result);
            Assert.All(await Task.WhenAll(waiting), r => Assert.Same(result, r));
            Assert.Equal(1, built);
            await cache.GetAwaitedAsync("world", Build, keep: _ => false);
            Assert.Equal(2, built);
        }

        // ─────────────── the models' pictures ───────────────

        private static SpriteImage Sprite(byte shade)
        {
            var pixels = new byte[8 * 8 * 4];
            for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = shade; pixels[i + 1] = 90; pixels[i + 2] = 60; pixels[i + 3] = 255; }
            return new SpriteImage { Width = 8, Height = 8, Pixels = pixels, Opaque = (0, 0, 7, 7), Average = new System.Numerics.Vector3(0.5f) };
        }

        private static byte[] Draw(Func<long, SpriteImage?> sprite)
        {
            WorldPart Part(string obj, float x, long? asset, bool mesh) => new(obj, obj, SceneKinds.Asset, new RbxCFrame(new RbxVector3(x, 5, 0)), new RbxVector3(8, 10, 8),
                "Block", new RbxColor3uint8(120, 120, 120), 0, mesh, true, Array.Empty<string>(), asset);
            var world = new RenderWorld
            {
                Parts = new[] { Part("a", -30, 1, true), Part("b", -10, 1, true), Part("c", 10, 2, true), Part("d", 30, 3, false) },
                Scene = new SceneDocument(),
                Sprite = sprite,
            };
            return WorldRenderer.Render(world, new RenderRequest { View = "iso", Width = 200, Height = 120, Supersample = 1, Caption = false });
        }

        [Fact]
        public void EachModelsPicture_IsAskedForOnce_AndOnlyIfItIsDrawn()
        {
            var asked = new System.Collections.Concurrent.ConcurrentQueue<long>();
            Draw(id => { asked.Enqueue(id); return Sprite((byte)(id * 80)); });
            Assert.Equal(new long[] { 1, 2 }, asked.OrderBy(id => id)); // not 3: a model of plain parts is drawn from its parts
        }

        [Fact]
        public void APictureThatFails_IsTriedOnceMore_AndItsErrorIsItself()
        {
            byte[] whole = Draw(id => Sprite((byte)(id * 80)));
            int failed = 0;
            byte[] recovered = Draw(id => id == 2 && Interlocked.Increment(ref failed) == 1 ? throw new IOException("busy") : Sprite((byte)(id * 80)));
            Assert.Equal(whole, recovered);
            Assert.Throws<UnauthorizedAccessException>(() => Draw(id => id == 2 ? throw new UnauthorizedAccessException() : Sprite(80)));
        }
    }
}
