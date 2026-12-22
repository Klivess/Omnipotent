using System.Buffers.Binary;
using System.Text;
using Omnipotent.Services.OmniBlox.Assets;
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
        public void TheSameTestFailure_BetweenCleanBuilderCycles_IsReportedAndSlowedDown_NotPaused()
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            for (int round = 1; round <= Watchdog.RethinkAt; round++) Round(h, id, round, "engine game: Shop · buying works failed");
            var game = h.Game(id);
            Assert.Equal(1, game.Progress.Level);
            Assert.Contains("buying works", game.Progress.Directive);

            for (int round = Watchdog.RethinkAt + 1; round <= Watchdog.AskOwnerAt; round++) Round(h, id, round, "engine game: Shop · buying works failed");
            game = h.Game(id);
            Assert.Equal(2, game.Progress.Level);
            Assert.False(game.Paused);
            Assert.Null(game.WaitingReason);
            Assert.Single(h.Alerts, a => a.Contains("buying works"));
        }

        [Fact]
        public void ATestFailingADifferentWayEveryTime_GoesToADeepDive_AndTheOwnerIsToldWithoutAPause()
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            int rounds = Watchdog.AskOwnerAt * 2;
            for (int round = 1; round < rounds; round++) Round(h, id, round, "engine game: check " + (char)('a' + round) + " failed");
            Assert.DoesNotContain(h.Alerts, a => a.Contains("times in a row"));
            for (int round = rounds; round <= rounds + 4; round++) Round(h, id, round, "engine game: check " + (char)('a' + round) + " failed");

            var game = h.Game(id);
            Assert.Equal(2, game.Progress.Level);
            Assert.False(game.Paused);
            Assert.Null(game.WaitingReason);
            Assert.Equal(0, game.Escalations);
            Assert.DoesNotContain(h.Ctx.Store.Read(s => s.Studio.OwnerTasks.ToList()), t => t.Kind == OwnerTaskKind.Escalation);
            Assert.Single(h.Alerts, a => a.Contains($"failed {rounds} times in a row"));
            Assert.Single(h.Ctx.Store.Read(s => s.Events.ToList()), e => e.Kind == "watchdog.failing");
            // The agents are briefed with the failure that is there now, not with the one that raised the level.
            Assert.Contains("check " + (char)('a' + rounds + 4) + " failed", game.Progress.Directive);
        }

        [Fact]
        public void BuildsBreakingADifferentWayEveryTime_NeverPauseTheGame()
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            for (int cycle = 1; cycle <= Watchdog.AskOwnerAt * 2 + 4; cycle++)
            {
                h.Ctx.Update(id, g => { g.Stage = GameStage.Build; g.Concepts.Add(new GameConcept { ConceptId = "c" + cycle, Pitch = "x" }); });
                Watchdog.Observe(h.Ctx, id, new[] { "syntax error in " + (char)('a' + cycle) + ".luau" }, "a builder cycle");
            }
            Assert.Equal(2, h.Game(id).Progress.Level);
            Assert.False(h.Game(id).Paused);
        }

        [Fact]
        public void ABuildErrorThatIsFixed_LetsGoOfTheGame_ThoughTheTestHasNotPassedYet()
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            h.Ctx.Update(id, g => g.Stage = GameStage.Test);
            Watchdog.Observe(h.Ctx, id, new[] { "engine game: Shop · buying works failed" }, "a test run");
            h.Ctx.Update(id, g => g.Stage = GameStage.Build);
            for (int i = 0; i < Watchdog.DeepDiveAt; i++) Watchdog.Observe(h.Ctx, id, new[] { "syntax error in Shop.luau" }, "a builder cycle");
            Assert.Equal(2, h.Game(id).Progress.Level);
            Assert.Contains("syntax error", h.Game(id).Progress.Directive);

            h.Ctx.Update(id, g => g.Concepts.Add(new GameConcept { ConceptId = "fixed", Pitch = "x" }));
            Assert.Equal(0, Watchdog.Observe(h.Ctx, id, Array.Empty<string>(), "a builder cycle"));
            Assert.Null(h.Game(id).Progress.Directive);
        }

        [Fact]
        public void ABuildErrorThatIsFixed_FallsBackToTheTestThatStillFails()
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            for (int round = 1; round <= Watchdog.RethinkAt; round++) Round(h, id, round, "engine game: Shop · buying works failed");
            for (int i = 0; i < Watchdog.DeepDiveAt; i++) Watchdog.Observe(h.Ctx, id, new[] { "syntax error in Shop.luau" }, "a builder cycle");
            Assert.Equal(2, h.Game(id).Progress.Level);

            h.Ctx.Update(id, g => g.Concepts.Add(new GameConcept { ConceptId = "fixed", Pitch = "x" }));
            Assert.Equal(1, Watchdog.Observe(h.Ctx, id, Array.Empty<string>(), "a builder cycle"));
            Assert.Contains("rethink", h.Game(id).Progress.Directive);
            Assert.Contains("buying works", h.Game(id).Progress.Directive);
            Assert.DoesNotContain("syntax error", h.Game(id).Progress.Directive);
        }

        [Fact]
        public async Task ALaunch_LeavesNothingOfTheBouncesBeforeIt()
        {
            using var h = new StudioHarness();
            await h.Harvester.RunOnceAsync(CancellationToken.None);
            PipelineEndToEndTests.ScriptResearch(h.Llm);
            PipelineEndToEndTests.ScriptBuild(h);
            PipelineEndToEndTests.ScriptReview(h.Llm);
            await h.StepUntilAsync(() => h.Ctx.Store.Read(s => s.Games.Count) == 1 && h.OnlyGame().Stage == GameStage.Launch, 40);
            string id = h.OnlyGame().GameId;

            // The launch bounces back to Build, as the orchestrator records it.
            for (int i = 0; i < Watchdog.RethinkAt; i++) Watchdog.Observe(h.Ctx, id, new[] { "the final build failed" }, "a launch step");
            h.Ctx.Update(id, g => g.Build.FeatureComplete = false);
            h.Orchestrator.Enter(id, GameStage.Build, "the final build failed");
            Assert.Equal(1, h.Game(id).Progress.Level);

            h.Llm.Script("builder", ("build", new { }), ("run_tests", new { }), ("mark_feature_complete", new { notes = "rebuilt" }));
            PipelineEndToEndTests.ScriptReview(h.Llm);
            PipelineEndToEndTests.ScriptMarketing(h.Llm);
            await h.StepUntilAsync(() => h.OnlyGame().Stage == GameStage.Live, 40);
            var game = h.OnlyGame();
            Assert.Empty(game.Progress.Tracks);
            Assert.Equal(0, game.Progress.Level);
            Assert.Null(game.Progress.Directive);
            Assert.DoesNotContain("WATCHDOG", Briefing.Build(game, h.Ctx));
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
            Span<byte> be = stackalloc byte[4];
            for (int i = 0; i < n; i++)
            {
                int delta = values[i] - previous;
                previous = values[i];
                uint zigzag = (uint)((delta << 1) ^ (delta >> 31));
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
                Chunk("PRNT", Prnt(new[] { 0, 1, 2 }, new[] { -1, 2, 1 })))));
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
        public void ElementsNestedInsideAPropertyOrTheMetadata_AreRefused()
        {
            static string Times(string text, int count) => new StringBuilder().Insert(0, text, count).ToString();
            string nested = Times("<a>", 100_000) + "b" + Times("</a>", 100_000);
            foreach (string body in new[]
            {
                $"<Item class=\"Part\"><Properties><string name=\"X\">{nested}</string></Properties></Item>",
                $"<Meta name=\"X\">{nested}</Meta>",
                $"<SharedStrings><SharedString md5=\"X\">{nested}</SharedString></SharedStrings>",
            })
                Assert.Contains("levels deep", Assert.Throws<FormatException>(() =>
                    RbxFile.Read(Encoding.UTF8.GetBytes($"<roblox version=\"4\">{body}</roblox>"))).Message);
        }

        [Fact]
        public void AnXmlModelAsDeepAsAllowed_StillReadsItsDeepestProperty()
        {
            static byte[] Model(int depth) => Encoding.UTF8.GetBytes("<roblox version=\"4\">"
                + string.Concat(Enumerable.Repeat("<Item class=\"TextLabel\">", depth))
                + "<Properties><Font name=\"FontFace\"><Family><url>rbxasset://fonts/families/Arial.json</url></Family><Weight>700</Weight><Style>Normal</Style></Font></Properties>"
                + string.Concat(Enumerable.Repeat("</Item>", depth)) + "</roblox>");

            var doc = RbxFile.Read(Model(RbxDocument.MaxDepth));
            Assert.Equal(RbxDocument.MaxDepth, doc.AllInstances().Count());
            var font = Assert.IsType<RbxFont>(doc.AllInstances().Single(i => i.Properties.Count > 0).Properties["FontFace"].Value);
            Assert.Equal("rbxasset://fonts/families/Arial.json", font.Family);
            Assert.Equal(700, font.Weight);

            Assert.Throws<FormatException>(() => RbxFile.Read(Model(RbxDocument.MaxDepth + 1)));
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
        public void MoreParentLinksThanInstances_AreRefused()
        {
            var once = Chunk("PRNT", Prnt(new[] { 0, 1, 2 }, new[] { -1, 0, 0 }));
            Assert.Equal(3, RbxBinaryReader.Read(Rbxm(Chunk("INST", Inst("Folder", 3)), once)).AllInstances().Count());

            var ex = Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Rbxm(Chunk("INST", Inst("Folder", 3)), Chunk("PRNT", Prnt(new[] { 0, 1, 2, 1 }, new[] { -1, 0, 0, 2 })))));
            Assert.Contains("parent links", ex.Message);
            Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Rbxm(Chunk("INST", Inst("Folder", 3)), once, once)));
        }

        [Fact]
        public void TinyPropertyChunks_ThatWouldFillTheHeapWithValues_AreRefused()
        {
            const int count = 250_000;
            byte[] Bools(int i) => Chunk("PROP", I32(0).Concat(Utf8("P" + i)).Append((byte)0x02).Concat(new byte[count]).ToArray());
            int allowed = (int)(RbxBinaryReader.MaxPropertyValues / count);
            var chunks = new[] { Chunk("INST", Inst("Part", count)) }.Concat(Enumerable.Range(0, allowed + 1).Select(Bools)).ToArray();
            var ex = Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Rbxm(chunks)));
            Assert.Contains("property values", ex.Message);
        }

        [Fact]
        public void AHugeClassName_IsRefused_InBothFormats()
        {
            // Every unread property is recorded with its class name: a long one, repeated, fills the heap.
            string name = new('x', RbxDocument.MaxClassName + 1);
            Assert.Contains("class name", Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Rbxm(Chunk("INST", Inst(name, 1))))).Message);
            Assert.Contains("class name", Assert.Throws<FormatException>(() => RbxFile.Read(Encoding.UTF8.GetBytes($"<roblox version=\"4\"><Item class=\"{name}\"/></roblox>"))).Message);
        }

        [Fact]
        public void AHugePropertyName_IsRefused_InBothFormats()
        {
            // The file names a property once per class; the XML writer repeats the name for every instance.
            byte[] Named(int length) => Rbxm(Chunk("INST", Inst("Folder", 2)), Chunk("PROP", I32(0).Concat(Utf8(new string('p', length))).Append((byte)0x02).Concat(new byte[2]).ToArray()));
            byte[] NamedXml(int length) => Encoding.UTF8.GetBytes($"<roblox version=\"4\"><Item class=\"Folder\"><Properties><bool name=\"{new string('p', length)}\">true</bool></Properties></Item></roblox>");

            foreach (var file in new[] { Named(RbxDocument.MaxPropertyName), NamedXml(RbxDocument.MaxPropertyName) })
                Assert.All(RbxFile.Read(file).AllInstances(), i => Assert.Single(i.Properties));
            foreach (var file in new[] { Named(RbxDocument.MaxPropertyName + 1), NamedXml(RbxDocument.MaxPropertyName + 1) })
                Assert.Contains("property name", Assert.Throws<FormatException>(() => RbxFile.Read(file)).Message);
        }

        /// <summary>A chain of folders as deep as the reader allows, with every other instance under its last folder.</summary>
        private static byte[] DeepAndWide(int wide, string wideClass, int bools)
        {
            const int chain = RbxDocument.MaxDepth - 1;
            var classes = Chunk("INST", Inst("Folder", chain)).Concat(Chunk("INST", I32(1).Concat(Utf8(wideClass)).Append((byte)0).Concat(I32(wide))
                .Concat(Referents(Enumerable.Range(chain, wide).ToList())).ToArray())).ToArray();
            var props = Enumerable.Range(0, bools).SelectMany(i => Chunk("PROP", I32(1).Concat(Utf8("P" + i)).Append((byte)0x02).Concat(new byte[wide]).ToArray())).ToArray();
            var parents = Enumerable.Range(-1, chain).Concat(Enumerable.Repeat(chain - 1, wide)).ToArray();
            return Rbxm(classes, props, Chunk("PRNT", Prnt(Enumerable.Range(0, chain + wide).ToArray(), parents)));
        }

        [Fact]
        public void ASmallModelThatWouldBeWrittenAsHugeXml_IsRefused_AndNothingOfItIsSaved()
        {
            // 60,000 folders 512 levels down with 10 properties each: 600,000 lines of over 500 bytes, mostly indentation.
            byte[] file = DeepAndWide(60_000, "Folder", 10);
            var analysis = AssetAnalyzer.Analyze(RbxFile.Read(file), 7, "Deep");
            using var dir = new TempDir();
            using var library = new AssetLibrary(dir.Path);
            var ex = Assert.Throws<FormatException>(() => library.SaveAnalysis(7, file, analysis, new List<(string, byte[])>(), 0, DateTime.UtcNow));
            Assert.Contains("256 MB", ex.Message);
            Assert.False(File.Exists(library.SourcePath(7)));

            // The limit is exact, and the place compiler's call has none.
            var small = new RbxDocument();
            small.AddRoot(new RbxInstance("Model", "Top")).AddChild(new RbxInstance("Part", "A"));
            int size = RbxXmlWriter.WriteBytes(small).Length;
            Assert.Equal(size, RbxXmlWriter.WriteBytes(small, size).Length);
            Assert.Throws<FormatException>(() => RbxXmlWriter.WriteBytes(small, size - 1));
        }

        [Fact]
        public void ScriptsUnderADeepChainOrAHugeName_KeepOnlyAShortPath()
        {
            var analysis = AssetAnalyzer.Analyze(RbxFile.Read(DeepAndWide(5_000, "Script", 0)), 7, "Deep");
            Assert.Equal(5_000, analysis.RemovedScripts.Count);
            Assert.All(analysis.RemovedScripts, s => Assert.Equal(RbxInstance.MaxFullName, s.Path.Length));
            Assert.EndsWith(".Folder.Script", analysis.RemovedScripts[0].Path);

            var top = new RbxInstance("Model", new string('n', 1_000_000));
            Assert.Equal(RbxInstance.MaxFullName, top.FullName.Length);
            Assert.EndsWith("nnn.Tree.Main", top.AddChild(new RbxInstance("Folder", "Tree")).AddChild(new RbxInstance("Script", "Main")).FullName);
            Assert.Equal(RbxInstance.MaxFullName, top.Children[0].Children[0].FullName.Length);

            // A path that fits is whole.
            var folder = new RbxInstance("Folder", new string('f', RbxInstance.MaxFullName - 5));
            Assert.Equal(folder.Name + ".Main", folder.AddChild(new RbxInstance("Script", "Main")).FullName);
        }

        private static byte[] ScriptFile(string source) => Rbxm(Chunk("INST", Inst("Script", 1)),
            Chunk("PROP", I32(0).Concat(Utf8("Source")).Append((byte)0x01).Concat(Utf8(source)).ToArray()));

        private static byte[] ScriptXml(string source) =>
            Encoding.UTF8.GetBytes($"<roblox version=\"4\"><Item class=\"Script\"><Properties><ProtectedString name=\"Source\">{source}</ProtectedString></Properties></Item></roblox>");

        [Fact]
        public void AHugeScriptSource_IsRefused_InBothFormats_AndTheLargestAcceptedOneIsCheapToAnalyze()
        {
            string longest = string.Concat(Enumerable.Repeat("a\n", RbxDocument.MaxSource / 2));
            foreach (var file in new[] { ScriptFile(longest + "a"), ScriptXml(longest + "a") })
                Assert.Contains("source is 2000001", Assert.Throws<RbxLimitException>(() => RbxFile.Read(file)).Message);

            foreach (var file in new[] { ScriptFile(longest), ScriptXml(longest) })
            {
                var doc = RbxFile.Read(file);
                long before = GC.GetAllocatedBytesForCurrentThread();
                var finding = Assert.Single(AssetAnalyzer.Analyze(doc, 7, "Packed").RemovedScripts);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(RbxDocument.MaxSource, finding.Bytes);
                Assert.Empty(finding.Flags);
                Assert.True(allocated < 80_000_000, $"{allocated} bytes for one script");
            }
        }

        [Fact]
        public void AHugeNumberList_LeavesThePropertyUnread()
        {
            static RbxDocument Read(string numbers) => RbxFile.Read(Encoding.UTF8.GetBytes(
                $"<roblox version=\"4\"><Item class=\"Trail\"><Properties><NumberSequence name=\"Size\">{numbers}</NumberSequence></Properties></Item></roblox>"));
            Assert.Equal(2, Assert.IsType<List<RbxNumberKeypoint>>(Read("0 1 0 1 1 0").Roots[0].Get("Size")!.Value).Count);
            var doc = Read(string.Concat(Enumerable.Repeat("0 ", 60_000)));
            Assert.Null(doc.Roots[0].Get("Size"));
            Assert.Contains("Trail.Size:NumberSequence (malformed)", doc.UndecodedProperties);
        }

        [Fact]
        public void ALineOver2000Characters_IsFlagged_WhereverItIs()
        {
            static bool Flagged(string source) => AssetAnalyzer.Analyze(RbxFile.Read(ScriptFile(source)), 7, "Lines").RemovedScripts.Single().Suspicious;
            string at = new string('a', 2000), over = new string('a', 2001);
            Assert.False(Flagged(at + "\n" + at + "\n" + at));
            Assert.True(Flagged(over));
            Assert.True(Flagged(over + "\nend"));
            Assert.True(Flagged("start\n" + over));
        }

        [Fact]
        public void TooManyMetadataEntries_AreRefused()
        {
            var ex = Assert.Throws<FormatException>(() => RbxBinaryReader.Read(Rbxm(Chunk("META", I32(RbxBinaryReader.MaxMetadata + 1)))));
            Assert.Contains("metadata", ex.Message);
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
