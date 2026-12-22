using Omnipotent.Services.OmniBlox.Build;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline.Tools;
using Omnipotent.Services.OmniBlox.Rbx;
using Omnipotent.Tests.OmniBlox;

namespace Omnipotent.Tests.AuditFixes.P076OmniBlox;

public class BuildFixTests
{
    private static GameWorkspace Workspace(TempDir dir)
    {
        var ws = new GameWorkspace(Path.Combine(dir.Path, "workspace"), Path.Combine(dir.Path, "snapshots"));
        ws.EnsureCreated(new GameManifest { Title = "Fixes" });
        return ws;
    }

    // ─────────────── I0771 ───────────────

    [Fact]
    public void FilesBesideAnInitScript_BecomeItsChildren_WhateverTheirNames()
    {
        using var dir = new TempDir();
        var ws = Workspace(dir);
        ws.WriteFile("src/shared/Inventory/init.luau", "return { types = require(script.types), a = require(script.a) }\n");
        ws.WriteFile("src/shared/Inventory/a.luau", "return {}\n");
        ws.WriteFile("src/shared/Inventory/types.luau", "return {}\n");
        ws.WriteFile("src/shared/Inventory/ui/view.luau", "return {}\n");
        var result = PlaceCompiler.Compile(new CompileInput { GameId = "g", Workspace = ws });
        Assert.True(result.Ok, string.Join("; ", result.Errors));

        var shared = result.Document.Roots.Single(r => r.Name == "ReplicatedStorage").FindFirstChild("Shared")!;
        var inventory = Assert.Single(shared.Children, c => c.Name == "Inventory");
        Assert.Equal("ModuleScript", inventory.ClassName);
        Assert.NotNull(inventory.FindFirstChild("a"));
        Assert.NotNull(inventory.FindFirstChild("types"));
        Assert.NotNull(inventory.FindFirstChild("ui")?.FindFirstChild("view"));
        Assert.Equal("src/shared/Inventory/types.luau", result.FileFor("ReplicatedStorage.Shared.Inventory.types"));
    }

    // ─────────────── I0774 ───────────────

    [Fact]
    public void AModelPlacedManyTimes_IsReadOnce_AndEveryCopyIsItsOwn()
    {
        using var dir = new TempDir();
        var ws = Workspace(dir);
        var (load, info) = BuildTests.TreeAsset();
        var scene = new SceneDocument();
        for (int i = 0; i < 5; i++)
            scene.Objects.Add(new SceneObject { Id = "t" + i, Name = "Tree" + i, Kind = SceneKinds.Asset, AssetId = 42, Position = new[] { i * 40f, 0, 0 }, Scale = i == 0 ? 2 : 1, Tint = i == 1 ? "#FF0000" : null });
        ws.SaveScene(scene);
        int loads = 0, lookups = 0;
        var input = new CompileInput { GameId = "g", Workspace = ws, LoadAsset = id => { loads++; return load(id); }, AssetInfo = id => { lookups++; return info(id); } };
        var result = PlaceCompiler.Compile(input);

        Assert.True(result.Ok, string.Join("; ", result.Errors));
        Assert.Equal((1, 1), (loads, lookups));
        Assert.Equal(5, result.AssetsUsed[42]);
        var perTree = result.Parts.Where(p => p.AssetId == 42).GroupBy(p => p.ObjectId).ToDictionary(g => g.Key, g => g.ToList());
        Assert.Equal(5, perTree.Count);
        // Trees 2 and 3 are the same model 40 studs apart; the scaled and the tinted copy left them alone.
        for (int p = 0; p < perTree["t2"].Count; p++)
        {
            Assert.Equal(perTree["t2"][p].CFrame.Position.X + 40, perTree["t3"][p].CFrame.Position.X, 2);
            Assert.Equal(perTree["t2"][p].Size, perTree["t3"][p].Size);
            Assert.Equal(perTree["t2"][p].Size.Y * 2, perTree["t0"][p].Size.Y, 2);
            Assert.Equal(new RbxColor3uint8(255, 0, 0), perTree["t1"][p].Color);
            Assert.NotEqual(new RbxColor3uint8(255, 0, 0), perTree["t2"][p].Color);
        }
        Assert.Equal(5, RbxFile.Read(result.PlaceXml).AllInstances().Count(i => i.ClassName == "Model" && i.Name.StartsWith("Tree")));
        Assert.Same(result.PlaceXml, result.PlaceXml);
    }

    [Fact]
    public async Task ABuild_HasThePlaceFileWritten_BeforeItTakesTheStoreLock()
    {
        using var h = new StudioHarness();
        const string id = "g_place";
        h.Ctx.Store.Mutate(s =>
        {
            s.Games[id] = new GameDossier { GameId = id, WorkingTitle = "Place", Stage = GameStage.Build };
            s.MarkGame(id);
        });
        h.Ctx.Workspace(id).EnsureCreated(new GameManifest { Title = "Place" });

        // RunBuildAsync reads PlaceXml inside a store change: the compile it starts from must have written it already.
        Assert.True(h.Ctx.Compile(id).PlaceWritten);
        var run = await BuildTools.RunBuildAsync(h.Ctx, id, CancellationToken.None);
        Assert.Equal(run.Compile.PlaceXml.LongLength, h.Ctx.Game(id)!.Build.PlaceBytes);

        var parts = h.Ctx.Compile(id, placeFile: false);
        Assert.False(parts.PlaceWritten);
        Assert.NotEmpty(parts.PlaceXml);
    }

    [Fact]
    public void ACopiedModel_KeepsItsReferencesInsideItself()
    {
        var model = new RbxInstance("Model", "Door");
        var hinge = model.AddChild(new RbxInstance("Part", "Hinge"));
        var weld = hinge.AddChild(new RbxInstance("Weld", "Weld"));
        var outside = new RbxInstance("Part", "Outside");
        weld.Set("Part0", RbxValue.Reference(hinge));
        weld.Set("Part1", RbxValue.Reference(outside));

        var copy = model.Clone();
        var copiedHinge = copy.FindFirstChild("Hinge")!;
        var copiedWeld = copiedHinge.FindFirstChild("Weld")!;
        Assert.NotSame(hinge, copiedHinge);
        Assert.Same(copiedHinge, copiedWeld.Get("Part0")!.Value);
        Assert.Same(outside, copiedWeld.Get("Part1")!.Value);
        copiedHinge.Name = "Changed";
        Assert.Equal("Hinge", hinge.Name);
    }

    [Fact]
    public void AFailedBuild_HasNoPlaceFile()
    {
        using var dir = new TempDir();
        var ws = Workspace(dir);
        ws.WriteFile("src/server/Bad.server.luau", "local = 4\n");
        var result = PlaceCompiler.Compile(new CompileInput { GameId = "g", Workspace = ws });
        Assert.False(result.Ok);
        Assert.Empty(result.PlaceXml);
    }

    // ─────────────── I0772, I0769, I0773 ───────────────

    [Fact]
    public void Scatter_KeepsOffRamps()
    {
        var scene = new SceneDocument { Land = new TerrainRecipe() };
        scene.Land.Ops.Add(new TerrainOp { Kind = "ramp", Points = new() { new[] { -60f, 0f }, new[] { 60f, 0f } }, Width = 14, EndHeight = 6 });
        var spots = WorldOps.Scatter(scene, null, new() { new[] { -60f, -30f }, new[] { 60f, 30f } }, 150, 3, 1, Array.Empty<Footprint>(), WorldOps.DefaultKeepout(scene), 4);
        Assert.NotEmpty(spots);
        Assert.All(spots, s => Assert.True(MathF.Abs(s.Z) >= 8, $"{s} is on the ramp"));
    }

    [Theory]
    [InlineData(20_000f)]
    [InlineData(1e30f)]
    public void Scatter_OverAHugeArea_SearchesOnlyThePlayArea(float reach)
    {
        var scene = new SceneDocument();
        scene.Bounds.Area = new[] { -100f, -80f, 100f, 80f };
        long before = GC.GetAllocatedBytesForCurrentThread();
        var spots = WorldOps.Scatter(scene, null, new() { new[] { -reach, -reach }, new[] { reach, reach } }, 100, 1.5f, 2, Array.Empty<Footprint>(), new WorldOps.Keepout(), 1);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4 * 1024 * 1024);
        Assert.Equal(100, spots.Count);
        Assert.All(spots, s => Assert.True(scene.Bounds.Contains(s.X, s.Z, -2)));
        for (int i = 0; i < spots.Count; i++)
            for (int j = i + 1; j < spots.Count; j++)
                Assert.True(MathF.Sqrt((spots[i].X - spots[j].X) * (spots[i].X - spots[j].X) + (spots[i].Z - spots[j].Z) * (spots[i].Z - spots[j].Z)) >= 1.499f);

        Assert.Empty(WorldOps.Scatter(scene, null, new() { new[] { 500f, 500f }, new[] { 900f, 900f } }, 10, 4, 2, Array.Empty<Footprint>(), new WorldOps.Keepout(), 1));
    }

    [Fact]
    public void Scatter_StaysClearOfWhatStands()
    {
        var standing = new List<Footprint> { new(0, 0, 50, "hall"), new(70, 40, 3, "post") };
        var spots = WorldOps.Scatter(new SceneDocument(), null, new() { new[] { -90f, -90f }, new[] { 90f, 90f } }, 150, 3, 2, standing, new WorldOps.Keepout(), 9);
        Assert.NotEmpty(spots);
        Assert.All(spots, s => Assert.All(standing, f => Assert.True(MathF.Sqrt((s.X - f.X) * (s.X - f.X) + (s.Z - f.Z) * (s.Z - f.Z)) >= f.Radius + 1.99f)));
    }

    private static List<(float X, float Z)> Along(float spacing, params float[][] points) =>
        WorldOps.Along(new SceneDocument(), null, points.ToList(), spacing, 0, false, false).Select(s => (MathF.Round(s.X, 2), MathF.Round(s.Z, 2))).ToList();

    [Fact]
    public void Along_PlacesOneSpotOnACorner()
    {
        var spots = Along(10, new[] { 0f, 0f }, new[] { 0f, 40f }, new[] { 40f, 40f });
        Assert.Equal(9, spots.Count);
        Assert.Equal(9, spots.Distinct().Count());
        Assert.Contains((0f, 40f), spots);
    }

    [Fact]
    public void Along_KeepsTheSpacingOverShortSegments()
    {
        // Straight line in pieces of 12, 3, 3 and 12 studs: spots every 10 studs all the same.
        var spots = Along(10, new[] { 0f, 0f }, new[] { 12f, 0f }, new[] { 15f, 0f }, new[] { 18f, 0f }, new[] { 30f, 0f });
        Assert.Equal(new[] { (0f, 0f), (10f, 0f), (20f, 0f), (30f, 0f) }, spots);
    }

    [Fact]
    public void Along_AClosedLine_DoesNotDoubleItsFirstCorner()
    {
        var spots = Along(10, new[] { 0f, 0f }, new[] { 20f, 0f }, new[] { 20f, 20f }, new[] { 0f, 20f }, new[] { 0f, 0f });
        Assert.Equal(8, spots.Count);
        Assert.Equal(8, spots.Distinct().Count());
    }

    // ─────────────── I0791 ───────────────

    [Fact]
    public void FoldersAndPalette_IgnoreCaseAfterAReload_AndAFileWithBothSpellingsIsMerged()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "scene.json");
        File.WriteAllText(path, """
            { "Folders": { "Plots/Plot1": { "Class": "Model", "Tags": ["TycoonPlot"], "Config": { "Price": 1, "Owner": "a" } },
                           "plots/plot1": { "Class": "Model", "Tags": ["Glow"], "Config": { "Price": 5 } } },
              "Palette": { "tree": [1, 2] } }
            """);
        var scene = SceneDocument.Load(path);
        var (_, spec) = Assert.Single(scene.Folders);
        Assert.Equal(new[] { "TycoonPlot", "Glow" }, spec.Tags);
        Assert.Equal(5L, spec.Config["Price"]);
        Assert.Equal("a", spec.Config["Owner"]);
        Assert.True(scene.Folders.ContainsKey("PLOTS/PLOT1"));
        Assert.True(scene.Palette.ContainsKey("Tree"));
        Assert.True(SceneDocument.Clone(scene).Folders.ContainsKey("plots/PLOT1"));
    }

    // ─────────────── I0792 ───────────────

    [Theory]
    [InlineData("ridge", 10)]
    [InlineData("canyon", 10)]
    [InlineData("ramp", 10)]
    [InlineData("path", 10)]
    [InlineData("river", 10)]
    [InlineData("paint", 10)]
    public void AStepAlongALine_ReachesAllTheGroundBesideIt(string kind, float half)
    {
        TerrainRecipe Recipe() => new() { Size = new[] { 400f, 400f }, Hills = 0, BorderHeight = 0, WaterLevel = -1, FlatRadius = 400 };
        var line = new List<float[]> { new[] { -110f, -60f }, new[] { 20f, 35f }, new[] { 90f, -20f } };
        if (kind == "paint") line.RemoveAt(2); // three points are an area to paint
        var plain = TerrainBuilder.Build(Recipe());
        var recipe = Recipe();
        recipe.Ops.Add(new TerrainOp { Kind = kind, Points = line, Width = half * 2, Height = 20, EndHeight = 30, Material = "Basalt" });
        var map = TerrainBuilder.Build(recipe);
        for (int row = 0; row < map.Depth; row++)
            for (int col = 0; col < map.Width; col++)
            {
                float x = map.OriginX + (col + 0.5f) * map.Cell, z = map.OriginZ + (row + 0.5f) * map.Cell;
                float d = TerrainBuilder.DistanceToPolyline(x, z, line, out _);
                int i = row * map.Width + col;
                bool changed = map.Heights[i] != plain.Heights[i] || map.MaterialNames[map.Materials[i]] == "Basalt";
                if (d < half - 0.1f) Assert.True(changed, $"{kind}: ({x}, {z}) is {d} studs from the line and was left out");
                if (d > 60) Assert.False(changed, $"{kind}: ({x}, {z}) is {d} studs from the line and changed");
            }
    }

    [Fact]
    public void TheSameRecipe_IsBakedOnce_AndAnEditedOneAgain()
    {
        var recipe = new TerrainRecipe { Size = new[] { 128f, 128f }, Seed = 7601 };
        var first = TerrainBuilder.BuildCached(recipe);
        Assert.Same(first, TerrainBuilder.BuildCached(new TerrainRecipe { Size = new[] { 128f, 128f }, Seed = 7601 }));
        recipe.Ops.Add(new TerrainOp { Kind = "raise", Center = new[] { 0f, 0f }, Height = 20 });
        var edited = TerrainBuilder.BuildCached(recipe);
        Assert.NotSame(first, edited);
        Assert.True(edited.HeightAt(0, 0) > first.HeightAt(0, 0) + 10);
    }

    // ─────────────── I0793 ───────────────

    [Fact]
    public void SignPictures_StayUnderTheirSize_AndTheLongestUnusedGoesFirst()
    {
        var cache = new WorldRenderer.TextureCache(10 * 400);
        int drawn = 0;
        SpriteImage Draw(string text, int w, int h) { drawn++; return new SpriteImage { Width = w, Height = h, Pixels = new byte[w * h * 4], Opaque = (0, 0, w - 1, h - 1), Average = default }; }
        var keep = cache.Get("keep", 10, 10, Draw);
        for (int i = 0; i < 50; i++)
        {
            cache.Get("sign " + i, 10, 10, Draw);
            Assert.Same(keep, cache.Get("keep", 10, 10, Draw));
            Assert.InRange(cache.Bytes, 400, 4000);
        }
        Assert.Equal(51, drawn);
        cache.Get("sign 0", 10, 10, Draw);
        Assert.Equal(52, drawn);
    }
}
