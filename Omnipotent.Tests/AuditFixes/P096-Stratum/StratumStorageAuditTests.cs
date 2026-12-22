using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;
using Omnipotent.Services.Stratum;

namespace Omnipotent.Tests.AuditFixes.P096Stratum
{
    public sealed class StratumStorageAuditTests : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "stratum-audit-" + Guid.NewGuid().ToString("N"));
        private readonly List<string> logged = new();
        private string IndexPath => Path.Combine(root, "stratum_index.json");

        private StratumStorage Open()
        {
            var storage = new StratumStorage(m => { lock (logged) logged.Add(m); }, root);
            storage.Load();
            return storage;
        }

        public void Dispose() { try { Directory.Delete(root, true); } catch { } }

        private static StratumArtifact AddPart(StratumStorage storage, StratumProject p, string content, string? subtask = "Bracket", string fileName = "bracket.step")
            => storage.AddArtifact(p.ProjectID, p.Revisions[0].RevisionID, StratumArtifactKind.StepCad, fileName, "model/step",
                Encoding.UTF8.GetBytes(content), null, StratumArtifactRoles.Part, subtask);

        private string[] Blobs(string kind, string owner) =>
            Directory.Exists(Path.Combine(root, kind, owner)) ? Directory.GetFiles(Path.Combine(root, kind, owner)) : Array.Empty<string>();

        // ── index safety ──

        [Fact]
        public void EverythingSurvivesAReopen()
        {
            var storage = Open();
            var p = storage.CreateProject("alice", "Drone", "desc");
            var art = AddPart(storage, p, "v1");
            storage.AddAttachment(p.ProjectID, "a.png", "image/png", new byte[] { 1 }, "alice");
            storage.RenameProject(p.ProjectID, "Drone 2", null!);

            var again = Open().GetProject(p.ProjectID)!;
            Assert.Equal("Drone 2", again.Name);
            Assert.Equal(art.ArtifactID, again.Revisions[0].Artifacts.Single().ArtifactID);
            Assert.Single(again.Attachments);
            Assert.Equal(DateTimeKind.Utc, again.CreatedAt.Kind);
        }

        [Fact]
        public void MissingIndex_IsRestoredFromTheTmpAnOldSaveLeft()
        {
            var p = Open().CreateProject("alice", "Drone", "");
            File.Move(IndexPath, IndexPath + ".tmp", true);
            File.Delete(IndexPath + ".bak");

            var storage = Open();
            Assert.NotNull(storage.GetProject(p.ProjectID));
            storage.CreateProject("bob", "Other", "");
            Assert.NotNull(Open().GetProject(p.ProjectID));
        }

        [Theory]
        [InlineData("[{\"ProjectID\":\"abc\",\"Na")]
        [InlineData("\0\0\0\0\0\0")]
        public void DamagedIndex_IsRestoredFromTheBackupAndSetAside(string damage)
        {
            var storage = Open();
            var p = storage.CreateProject("alice", "Drone", "");
            storage.CreateProject("alice", "Second", ""); // the backup now holds the first project
            File.WriteAllText(IndexPath, damage);

            Assert.NotNull(Open().GetProject(p.ProjectID));
            Assert.Single(Directory.GetFiles(root, "stratum_index.json.damaged-*"));
        }

        [Fact]
        public void EmptyIndexFile_IsAFreshStart_UnlessACopyHoldsProjects()
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(IndexPath, ""); // what OmniStartupManager leaves when there is no index
            var p = Open().CreateProject("alice", "Drone", "");
            Assert.NotNull(Open().GetProject(p.ProjectID));

            File.Copy(IndexPath, IndexPath + ".tmp", true);
            File.WriteAllText(IndexPath, "");
            Assert.NotNull(Open().GetProject(p.ProjectID));
        }

        [Fact]
        public void DamagedIndexWithNoCopy_ServesNothingAndIsNeverSavedOver()
        {
            Open();
            File.WriteAllText(IndexPath, "[{\"ProjectID\":\"abc\",\"Na");
            var storage = Open();

            Assert.Throws<IOException>(() => storage.ListProjectsForUser("alice"));
            Assert.Throws<IOException>(() => storage.CreateProject("alice", "New", ""));
            Assert.Equal("[{\"ProjectID\":\"abc\",\"Na", File.ReadAllText(IndexPath));
        }

        [Fact]
        public void LockedIndex_RefusesUntilItCanBeRead_ThenServesTheRealProjects()
        {
            var p = Open().CreateProject("alice", "Drone", "");
            StratumStorage storage;
            using (new FileStream(IndexPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                storage = Open();
                Assert.Throws<IOException>(() => storage.CreateProject("alice", "New", ""));
            }
            Assert.Equal("Drone", storage.GetProject(p.ProjectID)!.Name);
            Assert.Single(storage.ListProjectsForUser("alice"));
        }

        // ── snapshots and save cost ──

        [Fact]
        public void GetProject_IsNotChangedByLaterWrites()
        {
            var storage = Open();
            var p = storage.CreateProject("alice", "Drone", "");
            var before = storage.GetProject(p.ProjectID)!;
            AddPart(storage, p, "v1");
            Assert.Empty(before.Revisions[0].Artifacts);
            Assert.Single(storage.GetProject(p.ProjectID)!.Revisions[0].Artifacts);
        }

        [Fact]
        public async Task ReadingWhileArtifactsLand_NeverThrows_AndEveryArtifactIsSaved()
        {
            var storage = Open();
            var p = storage.CreateProject("alice", "Drone", "");
            using var stop = new CancellationTokenSource();
            var reader = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    JsonConvert.SerializeObject(storage.GetProject(p.ProjectID));
                    storage.BuildProjectBundleZip(p.ProjectID, StratumStorage.BundleScope.All);
                }
            });
            await Task.WhenAll(Enumerable.Range(0, 4).Select(w => Task.Run(() =>
            {
                for (int i = 0; i < 15; i++) AddPart(storage, p, $"{w}-{i}", $"part {w}", $"p{w}_{i}.step");
            })));
            stop.Cancel();
            await reader;

            var saved = Open().GetProject(p.ProjectID)!.Revisions[0].Artifacts;
            Assert.Equal(60, saved.Count);
            Assert.Equal(4, saved.Count(a => a.SupersededByArtifactID == null));
        }

        [Fact]
        public void Reads_DoNotWaitForASaveInProgress()
        {
            var storage = Open();
            var p = storage.CreateProject("alice", "Drone", "");
            Task save;
            using (new FileStream(IndexPath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var gate = typeof(StratumStorage).GetField("saveLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(storage)!;
                lock (gate)
                {
                    save = Task.Run(() => storage.RenameProject(p.ProjectID, "Renamed", ""));
                    Assert.True(SpinWait.SpinUntil(() => storage.GetProject(p.ProjectID)!.Name == "Renamed", 5000));
                    Assert.False(save.IsCompleted);
                }
                try { save.Wait(5000); } catch (AggregateException) { } // the .tmp is held open here, so this save fails
            }
            // A later save writes what the failed one could not.
            storage.CreateProject("alice", "Second", "");
            Assert.Equal("Renamed", Open().GetProject(p.ProjectID)!.Name);
        }

        // ── deletion ──

        [Fact]
        public void DeletingAProject_RemovesItsFiles_ButKeepsBlobsAnotherProjectUses()
        {
            var storage = Open();
            var gone = storage.CreateProject("alice", "Gone", "");
            var kept = storage.CreateProject("alice", "Kept", "");
            AddPart(storage, gone, "only here");
            AddPart(storage, gone, "shared");
            var keptArt = AddPart(storage, kept, "shared");
            storage.AddAttachment(gone.ProjectID, "photo.jpg", "image/jpeg", new byte[] { 9, 9 }, "alice");
            storage.AppendChatMessage(gone.ProjectID, StratumAgentRoles.MechanicalEngineer, "user", "hi", "");
            string? notified = null;
            storage.ProjectDeleted = id => notified = id;

            Assert.False(storage.DeleteProject(gone.ProjectID, "mallory"));
            Assert.Equal(2, Blobs("Artifacts", "alice").Length);

            Assert.True(storage.DeleteProject(gone.ProjectID, "alice"));
            Assert.Equal(storage.ResolveArtifact(kept.ProjectID, keptArt.ArtifactID)!.Value.blobPath, Assert.Single(Blobs("Artifacts", "alice")));
            Assert.Empty(Blobs("Attachments", "alice"));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "Conversations")));
            Assert.Equal(gone.ProjectID, notified);
            Assert.Null(Open().GetProject(gone.ProjectID));
        }

        [Fact]
        public void DeletingAnAttachment_RemovesItsBlobOnceNothingUsesIt()
        {
            var storage = Open();
            var p = storage.CreateProject("alice", "Drone", "");
            var a = storage.AddAttachment(p.ProjectID, "a.jpg", "image/jpeg", new byte[] { 5 }, "alice");
            var b = storage.AddAttachment(p.ProjectID, "b.jpg", "image/jpeg", new byte[] { 5 }, "alice");
            Assert.True(storage.DeleteAttachment(p.ProjectID, a.AttachmentID, "alice"));
            Assert.Single(Blobs("Attachments", "alice"));
            Assert.True(storage.DeleteAttachment(p.ProjectID, b.AttachmentID, "alice"));
            Assert.Empty(Blobs("Attachments", "alice"));
        }

        // ── legacy chat ──

        [Fact]
        public void UnknownAgentRoles_LeaveNothingInMemoryOrOnDisk()
        {
            var storage = Open();
            var p = storage.CreateProject("alice", "Drone", "");
            string first = storage.GetOrCreateConversation(p.ProjectID, "role").ConversationID;
            Assert.Equal(first, storage.GetOrCreateConversation(p.ProjectID, "role").ConversationID);
            Assert.NotSame(storage.GetOrCreateConversation(p.ProjectID, "role"), storage.GetOrCreateConversation(p.ProjectID, "role"));
            Assert.Empty(storage.ListChatMessagesSince(p.ProjectID, "../../" + new string('x', 5000), 0));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "Conversations")));
        }

        [Fact]
        public void LegacyChat_AppendsReadBack_AndADamagedThreadIsNotReplaced()
        {
            var storage = Open();
            var p = storage.CreateProject("alice", "Drone", "");
            storage.AppendChatMessage(p.ProjectID, "MechanicalEngineer", "user", "one", "");
            storage.AppendChatMessage(p.ProjectID, "MechanicalEngineer", "agent", "two", "");
            Assert.Equal(new[] { "two" }, storage.ListChatMessagesSince(p.ProjectID, "MechanicalEngineer", 1).Select(m => m.Text));

            string file = Assert.Single(Directory.GetFiles(Path.Combine(root, "Conversations")));
            File.WriteAllText(file, "{broken");
            Assert.ThrowsAny<JsonException>(() => storage.AppendChatMessage(p.ProjectID, "MechanicalEngineer", "user", "three", ""));
            Assert.Equal("{broken", File.ReadAllText(file));
        }

        // ── migration ──

        private void WriteIndex(params StratumArtifact[] artifacts)
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(IndexPath, JsonConvert.SerializeObject(new[] { new StratumProject
            {
                ProjectID = "p", OwnerUserID = "alice", Name = "x",
                Revisions = { new StratumRevision { RevisionID = "r", Artifacts = artifacts.ToList() } },
            } }));
        }

        private static StratumArtifact Artifact(string id, int minute, string? role, string? supersededBy = null) => new()
        {
            ArtifactID = id, Kind = StratumArtifactKind.StepCad, FileName = "Chassis.step", CreatedAt = new DateTime(2026, 1, 1, 0, minute, 0, DateTimeKind.Utc),
            Role = role, SubtaskTitle = role == null ? null : "Chassis", SupersededByArtifactID = supersededBy,
        };

        private Dictionary<string, string?> Pointers() =>
            Open().GetProject("p")!.Revisions[0].Artifacts.ToDictionary(a => a.ArtifactID, a => a.SupersededByArtifactID);

        [Fact]
        public void Migration_ChainsLegacyVersions()
        {
            WriteIndex(Artifact("a", 1, null), Artifact("b", 2, null), Artifact("c", 3, null));
            var pointers = Pointers();
            Assert.Equal("b", pointers["a"]);
            Assert.Equal("c", pointers["b"]);
            Assert.Null(pointers["c"]);
            Assert.Equal(pointers, Pointers());
        }

        [Fact]
        public void Migration_LeavesExistingPointersAndDeliberateSiblingsAlone()
        {
            // Two parts landed out of CreatedAt order, so the older one is the current one.
            WriteIndex(Artifact("late", 5, "part", supersededBy: "early"), Artifact("early", 4, "part"));
            var pointers = Pointers();
            Assert.Equal("early", pointers["late"]);
            Assert.Null(pointers["early"]);

            WriteIndex(Artifact("one", 1, "part"), Artifact("two", 2, "part"));
            Assert.All(Pointers().Values, Assert.Null);
        }

        // ── bundle README ──

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("Main Bracket")]
        public void BundleReadme_NamesThePathTheFileIsAt(string? subtask)
        {
            var storage = Open();
            var p = storage.CreateProject("alice", "Drone", "");
            AddPart(storage, p, "v1", subtask);
            using var zip = new ZipArchive(new MemoryStream(storage.BuildProjectBundleZip(p.ProjectID, StratumStorage.BundleScope.Current)));
            string readme = new StreamReader(zip.GetEntry("README.txt")!.Open()).ReadToEnd();
            string path = zip.Entries.Single(e => e.FullName != "README.txt").FullName;
            Assert.Contains($"→  {path}", readme);
        }
    }
}
