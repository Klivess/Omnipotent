using Omnipotent.Services.KliveCloud;
using Omnipotent.Services.OmniBlox;
using Omnipotent.Services.OmniTumblr.Engine;
using Omnipotent.Services.OmniTumblr.Models;
using Omnipotent.Services.Stratum;
using Omnipotent.Tests.OmniTumblr;

namespace Omnipotent.Tests.AuditFixes.R10StudioAndFiles;

public class StudioAndFilesFixTests
{
    // ─────────────── I0777: OmniBlox pictures ───────────────

    [Theory]
    [InlineData("", "", 1280, 760)]
    [InlineData("x", "1e3", 1280, 760)]
    [InlineData("1281", "759", 1280, 760)]
    [InlineData("320", "240", 640, 380)]
    [InlineData("-2147483648", "-2147483648", 640, 380)]
    [InlineData("2147483647", "2147483647", 1920, 1080)]
    public void AWorldPicture_ComesInAFewSizes(string w, string h, int width, int height)
        => Assert.Equal((width, height), OmniBloxRoutes.RenderSize(w, h));

    // ─────────────── I1022, I1023: KliveCloud downloads ───────────────

    [Fact]
    public void AFileBeingSent_CanBeRenamedAndErased_AndIsStillSentWhole()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "a.bin"), trashed = Path.Combine(dir.Path, "trashed");
        byte[] content = Enumerable.Range(0, KliveCloudTransfer.BufferBytes * 3).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(path, content);
        using var sending = KliveCloudTransfer.OpenToSend(path);
        using var sent = new MemoryStream();
        var buffer = new byte[1000];
        sent.Write(buffer, 0, sending.Read(buffer));

        File.Move(path, trashed);
        File.Delete(trashed);
        Assert.False(File.Exists(path));
        sending.CopyTo(sent);
        Assert.Equal(content, sent.ToArray());
    }
}

[Collection(FolderRootsCollection.Name)]
public class FolderSourceTests
{
    // ─────────────── I0919 ───────────────

    [Fact]
    public async Task AFolderWhoseRootWasTakenOut_IsNeitherListedNorPosted()
    {
        using var h = new Harness(new DateTime(2026, 10, 7, 12, 0, 0, DateTimeKind.Utc));
        string conn = h.Connect();
        h.Dir.File("folder/one.mp4");
        string folder = Path.Combine(h.Dir.Path, "folder");
        string blogId = h.AddBlog(conn, b =>
        {
            b.Autopilot = true;
            b.Strategy.Source = ContentSourceKind.Folder;
            b.Strategy.Folder.Path = folder;
            b.Strategy.CaptionMode = CaptionMode.None;
        });
        int Eligible() => h.Content.Runway(h.Blog(blogId).Strategy, blogId, new HashSet<string>(), h.Clock.Func()).Eligible;

        var before = OmniTumblrStrategyRules.FolderRoots;
        try
        {
            OmniTumblrStrategyRules.FolderRoots = new[] { h.Dir.Path };
            Assert.Equal(1, Eligible());

            OmniTumblrStrategyRules.FolderRoots = new[] { Path.Combine(h.Dir.Path, "other") };
            Assert.Equal(0, Eligible());
            Assert.Null(h.Content.Resolve(h.Blog(blogId).Strategy, blogId, "file:one.mp4:2048", h.Clock.Func()));
            await h.Planner.PlanBlogAsync(blogId, CancellationToken.None);
            Assert.Empty(h.Posts(blogId));
        }
        finally { OmniTumblrStrategyRules.FolderRoots = before; }
    }
}

public sealed class StratumSupersedeTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "stratum-r10-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(root, true); } catch { } }

    private StratumStorage Open()
    {
        var storage = new StratumStorage(_ => { }, root);
        storage.Load();
        return storage;
    }

    [Fact]
    public void ANewSolve_ReplacesThePreviousSolvesFiles_InTheSavedIndex_AndLeavesThemInTheirOwnGroup()
    {
        var storage = Open();
        var p = storage.CreateProject("alice", "Bracket", "");
        string rev = p.Revisions[0].RevisionID;
        var part = storage.AddArtifact(p.ProjectID, rev, StratumArtifactKind.StepCad, "b.step", "model/step", new byte[] { 7 }, null, StratumArtifactRoles.Part, "Bracket");

        List<StratumArtifact> Solve(byte n, params string[] extensions) =>
            StratumEngineerTools.StoreSolveOutputs(storage, p.ProjectID, rev, extensions.Select(e =>
            {
                string path = Path.Combine(root, "job_v1" + e);
                File.WriteAllBytes(path, new[] { n });
                return new FileInfo(path);
            }).ToList(), () => new Dictionary<string, string>());

        var first = Solve(1, ".frd", ".cvg");
        var second = Solve(2, ".frd");

        // Nothing is stored after the solve here, so this also covers a stop before the deck is stored.
        var saved = Open().GetProject(p.ProjectID)!.Revisions[0].Artifacts.ToDictionary(a => a.ArtifactID);
        Assert.All(first, a => Assert.Equal(second[0].ArtifactID, saved[a.ArtifactID].SupersededByArtifactID));
        Assert.Equal("FEA .cvg", saved[first.Single(a => a.FileName.EndsWith(".cvg")).ArtifactID].SubtaskTitle);
        Assert.Null(saved[second[0].ArtifactID].SupersededByArtifactID);
        Assert.Null(saved[part.ArtifactID].SupersededByArtifactID);
    }
}
