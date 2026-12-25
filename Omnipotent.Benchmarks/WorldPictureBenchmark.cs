using System.Numerics;
using Omnipotent.Services.OmniBlox.Build;
using Omnipotent.Services.OmniBlox.Rbx;

namespace Omnipotent.Benchmarks;

/// <summary>One picture of a game's world, as the map page, the agents' tools and the marketing draw it.</summary>
public sealed class WorldPictureBenchmark : IBenchmark
{
    private readonly string view;
    private readonly List<WorldPart> parts = new();
    private readonly SceneDocument scene = new();
    private byte[] png = Array.Empty<byte>();

    public WorldPictureBenchmark(string view) => this.view = view;

    public string Name => "media/omniblox/" + (view.StartsWith("trailer") ? view : "picture-" + view);
    public string DataSize => (view.StartsWith("trailer") ? "24 frames of 1280x720" : "1280x760") + ", 760x760 studs of terrain, 2,300 parts";
    public int WarmIterations => 5;

    public Task SetupAsync(string workDirectory)
    {
        scene.Land = new TerrainRecipe { Shape = "island", Biome = "forest", Size = new[] { 760f, 760f }, Hills = 10, Seed = 5 };
        TerrainMap terrain = TerrainBuilder.BuildCached(scene.Land);
        var random = new Random(7);
        string[] shapes = { "Block", "Ball", "Cylinder", "Wedge" };
        for (int i = 0; i < 2300; i++)
        {
            float x = random.Next(-300, 300), z = random.Next(-300, 300), size = 2 + random.Next(0, 14);
            string id = "p" + i;
            parts.Add(new WorldPart(id, id, SceneKinds.Part, new RbxCFrame(new RbxVector3(x, terrain.HeightAt(x, z) + size / 2, z)), new RbxVector3(size, size, size),
                shapes[i % 4], new RbxColor3uint8((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)), i % 25 == 0 ? 0.5f : 0, false, true, Array.Empty<string>(), null));
        }
        return Task.CompletedTask;
    }

    public Task RunAsync(int iteration)
    {
        if (view.StartsWith("trailer"))
        {
            RenderWorld World() => new() { Parts = parts, Scene = scene, Terrain = TerrainBuilder.BuildCached(scene.Land!) };
            var world = World();
            using var pixels = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            for (int i = 0; i < 24; i++)
                Keep(WorldRenderer.Render(view == "trailer-old" ? World() : world, new RenderRequest
                {
                    Width = 1280, Height = 720, Caption = false, Marketing = true, Supersample = 1, Throwaway = view == "trailer", Camera = (new Vector3(200 - i * 8, 120, 260), Vector3.Zero, 60),
                }));
            png = iteration == 0 ? pixels.GetHashAndReset() : png;
            return Task.CompletedTask;

            // The pixels are compared, not the files: they are packed differently. Once, so decoding is not timed after that.
            void Keep(byte[] frame)
            {
                if (iteration != 0) return;
                using var bitmap = SkiaSharp.SKBitmap.Decode(frame);
                pixels.AppendData(bitmap.Bytes);
            }
        }
        png = SceneRenderer.Render(parts, scene, view, 1280, 760);
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(png));
    public Task CleanupAsync() => Task.CompletedTask;
}
