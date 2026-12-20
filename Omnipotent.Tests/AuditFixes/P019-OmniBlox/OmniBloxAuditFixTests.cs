using System.Buffers.Binary;
using System.Text;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Services.OmniBlox.Rbx;
using Omnipotent.Tests.OmniBlox;

namespace Omnipotent.Tests.AuditFixes.P019OmniBlox
{
    /// <summary>A test that keeps failing the same way must climb the watchdog's ladder, whatever the builder does in between.</summary>
    public class WatchdogTestLoopTests
    {
        private static void Round(StudioHarness h, string id, int round, string failure)
        {
            h.Ctx.Update(id, g => g.Stage = GameStage.Test);
            Watchdog.Observe(h.Ctx, id, new[] { failure }, "a test run");
            // The builder changes the game and its own cycle goes cleanly: the test failure must still count.
            h.Ctx.Update(id, g => { g.Stage = GameStage.Build; g.Concepts.Add(new GameConcept { ConceptId = "c" + round, Pitch = "x" }); });
            Watchdog.Observe(h.Ctx, id, Array.Empty<string>(), "a builder cycle");
        }

        [Fact]
        public void TheSameTestFailure_BetweenCleanBuilderCycles_ReachesTheOwner()
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            for (int round = 1; round <= Watchdog.RethinkAt; round++) Round(h, id, round, "engine game: Shop · buying works failed");
            var game = h.Game(id);
            Assert.Equal(1, game.Progress.Level);
            Assert.Contains("buying works", game.Progress.Directive);

            for (int round = Watchdog.RethinkAt + 1; round <= Watchdog.AskOwnerAt; round++) Round(h, id, round, "engine game: Shop · buying works failed");
            game = h.Game(id);
            Assert.Equal(3, game.Progress.Level);
            Assert.True(game.Paused);
            Assert.Contains(h.Alerts, a => a.Contains("buying works"));
        }

        [Fact]
        public void ATestFailingADifferentWayEveryTime_StillReachesTheOwner()
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            for (int round = 1; round <= Watchdog.AskOwnerAt * 2; round++) Round(h, id, round, "engine game: check " + (char)('a' + round) + " failed");
            Assert.Equal(3, h.Game(id).Progress.Level);
            Assert.True(h.Game(id).Paused);
        }

        [Fact]
        public void APassingTest_ResetsTheLadder()
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            for (int round = 1; round <= Watchdog.RethinkAt; round++) Round(h, id, round, "the same error");
            Assert.Equal(1, h.Game(id).Progress.Level);

            h.Ctx.Update(id, g => { g.Stage = GameStage.Test; g.Concepts.Add(new GameConcept { ConceptId = "fixed", Pitch = "x" }); });
            Assert.Equal(0, Watchdog.Observe(h.Ctx, id, Array.Empty<string>(), "a test run"));
            Assert.Null(h.Game(id).Progress.Directive);
            Assert.False(h.Game(id).Paused);
        }
    }

    /// <summary>Harvested models are untrusted: their nesting and their size fields must not take the process down.</summary>
    public class RbxUntrustedModelTests
    {
        private static byte[] Referents(IReadOnlyList<int> values)
        {
            int n = values.Count;
            var output = new byte[n * 4];
            int previous = 0;
            for (int i = 0; i < n; i++)
            {
                int delta = values[i] - previous;
                previous = values[i];
                uint zigzag = (uint)((delta << 1) ^ (delta >> 31));
                Span<byte> be = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(be, zigzag);
                for (int b = 0; b < 4; b++) output[b * n + i] = be[b];
            }
            return output;
        }

        private static byte[] Utf8(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            var output = new byte[4 + bytes.Length];
            BinaryPrimitives.WriteInt32LittleEndian(output, bytes.Length);
            bytes.CopyTo(output, 4);
            return output;
        }

        private static byte[] I32(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); return b; }

        private static byte[] Chunk(string name, byte[] body, uint? claimedCompressed = null, uint? claimedUncompressed = null)
        {
            var header = new byte[16];
            Encoding.ASCII.GetBytes(name).CopyTo(header, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), claimedCompressed ?? 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), claimedUncompressed ?? (uint)body.Length);
            return header.Concat(body).ToArray();
        }

        private static byte[] Rbxm(params byte[][] chunks)
        {
            var header = new byte[32];
            Encoding.ASCII.GetBytes("<roblox!").CopyTo(header, 0);
            new byte[] { 0x89, 0xFF, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(header, 8);
            return header.Concat(chunks.SelectMany(c => c)).Concat(Chunk("END\0", Encoding.ASCII.GetBytes("</roblox>"))).ToArray();
        }

        private static byte[] Inst(string className, int count) =>
            I32(0).Concat(Utf8(className)).Append((byte)0).Concat(I32(count)).Concat(Referents(Enumerable.Range(0, count).ToList())).ToArray();

        private static byte[] Prnt(int[] children, int[] parents) =>
            new byte[] { 0 }.Concat(I32(children.Length)).Concat(Referents(children)).Concat(Referents(parents)).ToArray();

        private static byte[] Chain(int depth) => Rbxm(
            Chunk("INST", Inst("Folder", depth)),
            Chunk("PRNT", Prnt(Enumerable.Range(0, depth).ToArray(), Enumerable.Range(-1, depth).ToArray())));

        [Fact]
        public void AModelNestedTooDeep_IsRefused_AndAShallowOneReads()
        {
            var ok = RbxBinaryReader.Read(Chain(100));
            Assert.Single(ok.Roots);
            Assert.Equal(100, ok.AllInstances().Count());

            var ex = Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Chain(5_000)));
            Assert.Contains("levels deep", ex.Message);
        }

        [Fact]
        public void ParentLinksThatFormALoop_AreRefused()
        {
            var ex = Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Rbxm(
                Chunk("INST", Inst("Folder", 3)),
                Chunk("PRNT", Prnt(new[] { 0, 1, 2, 1 }, new[] { -1, 2, 1, 2 })))));
            Assert.Contains("loop", ex.Message);

            var self = Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Rbxm(
                Chunk("INST", Inst("Folder", 1)),
                Chunk("PRNT", Prnt(new[] { 0 }, new[] { 0 })))));
            Assert.Contains("loop", self.Message);
        }

        [Fact]
        public void ADeepTree_IsWrittenWithoutRecursion_AndTheXmlReaderRefusesIt()
        {
            var doc = new RbxDocument();
            var node = doc.AddRoot(new RbxInstance("Folder", "0"));
            for (int i = 1; i < 4_000; i++) node = node.AddChild(new RbxInstance("Folder", i.ToString()));

            // A small stack: one frame per level would overflow it and kill the test host.
            byte[]? xml = null;
            var thread = new Thread(() => xml = RbxXmlWriter.WriteBytes(doc), 256 * 1024);
            thread.Start();
            thread.Join();
            Assert.NotNull(xml);
            Assert.True(RbxXmlReader.LooksXml(xml));
            Assert.Throws<FormatException>(() => RbxFile.Read(xml!));

            // Within the limit the XML reader keeps the order and the shape.
            var shallow = new RbxDocument();
            var top = shallow.AddRoot(new RbxInstance("Model", "Top"));
            top.AddChild(new RbxInstance("Part", "A")).AddChild(new RbxInstance("Decal", "A1"));
            top.AddChild(new RbxInstance("Part", "B"));
            var reread = RbxFile.Read(RbxXmlWriter.WriteBytes(shallow));
            Assert.Equal(new[] { "Top", "A", "A1", "B" }, reread.AllInstances().Select(i => i.Name).ToArray());
            Assert.Equal(new[] { "A", "B" }, reread.Roots[0].Children.Select(c => c.Name).ToArray());
        }

        [Fact]
        public void AChunkClaimingGigabytes_IsRefusedBeforeAnythingIsAllocated()
        {
            byte[] zstdMagic = { 0x28, 0xB5, 0x2F, 0xFD };
            var ex = Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Rbxm(Chunk("PROP", zstdMagic, claimedCompressed: 4, claimedUncompressed: 0x7FFF_FFF0))));
            Assert.Contains("MB", ex.Message);

            // Under the per-chunk limit, but far more than a file this small can hold.
            var total = Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Rbxm(Chunk("PROP", zstdMagic, claimedCompressed: 4, claimedUncompressed: 100u * 1024 * 1024))));
            Assert.Contains("add up to", total.Message);
        }

        [Fact]
        public void TooManyInstances_AreRefused()
        {
            var body = I32(0).Concat(Utf8("Part")).Append((byte)0).Concat(I32(RbxBinaryReader.MaxInstances + 1)).ToArray();
            var ex = Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Rbxm(Chunk("INST", body))));
            Assert.Contains("instances", ex.Message);
        }

        [Fact]
        public void ASequenceCountLargerThanTheChunk_LeavesThePropertyUnread()
        {
            var prop = I32(0).Concat(Utf8("Size")).Append((byte)0x15).Concat(I32(100_000_000)).ToArray();
            var doc = RbxBinaryReader.Read(Rbxm(Chunk("INST", Inst("ParticleEmitter", 1)), Chunk("PROP", prop)));
            Assert.Contains("ParticleEmitter.Size:0x15 (malformed)", doc.UndecodedProperties);
            Assert.Single(doc.Roots);
        }
    }
}
