using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Ingest;
using Omnipotent.Services.OmniscienceV3.Ingest.Media;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Ml.Vectors;
using Omnipotent.Services.OmniscienceV3.Ml.Vision;
using Omnipotent.Services.OmniscienceV3.ReadModels;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Legacy;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using SkiaSharp;

namespace Omnipotent.Tests.AuditFixes.P088
{
    /// <summary>Damaged and oversize images, what the media sweeps offer again, and the marks visual search filters on. Synthetic images only.</summary>
    public class MediaFixTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_p088_media_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)));
        private static readonly IngestSource Source = new("bot:test", "testnet", "bot", "Test bot", IngestSource.PlatformRank);
        private static readonly byte[] BrokenPng = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        private V3Runtime rt = null!;
        private MediaVisualModule visual = null!;
        private readonly Reader reader = new();
        private Speech? speech;

        private sealed class Embedder : IImageTextEmbedder
        {
            public string ModelVersion => "test.1";
            public Task<float[][]> EmbedImagesAsync(IReadOnlyList<SKBitmap> images, CancellationToken ct) => Task.FromResult(images.Select(_ => new float[] { 1, 0 }).ToArray());
            public Task<float[][]> EmbedTextsAsync(IReadOnlyList<string> texts, CancellationToken ct) => Task.FromResult(texts.Select(_ => new float[] { 1, 0 }).ToArray());
        }

        private sealed class Reader : IOcrEngine
        {
            public string Model => "fake";
            public string Version { get; set; } = "fake/1";
            public Task<MediaTextResult> ReadAsync(IReadOnlyList<SKBitmap> frames, CancellationToken ct) => Task.FromResult(new MediaTextResult("SALE", 0.9, "eng"));
        }

        private sealed class Speech : ITranscriber
        {
            public string Model { get; set; } = "speech-1";
            public Task<SpeechResult> TranscribeAsync(AudioSegment segment, string? language, CancellationToken ct) => throw new NotSupportedException();
        }

        private sealed class Vision : ILlmClient
        {
            public Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct) =>
                Task.FromResult(new LlmResult(true, "{}", "{}", LlmErrorKind.None, null, "stop", "fake-vision", "fake", 900, 0, 40, 50_000, 5));
            public Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) => Task.FromResult(new ModelContextInfo("fake", "fake-vision", 64_000, 4_096, "test", null, 0, null));
            public void EndSession(string sessionKey) { }
        }

        public async Task InitializeAsync()
        {
            visual = new MediaVisualModule(new Embedder());
            rt = await V3Runtime.StartAsync(new V3RuntimeOptions
            {
                Paths = new StorePaths(Path.Combine(root, "v3")), Clock = clock, LlmClient = new Vision(), Log = _ => { }, LogError = (_, _) => { },
                Kernel = new KernelOptions { StartWorkers = false, StartLoop = false },
                Modules = new IIntelModule[] { new MediaModule(), new MediaTextModule(() => Task.FromResult<ITranscriber?>(speech), reader), new MediaCaptionModule(), visual }, LockWait = TimeSpan.FromSeconds(5),
            });
        }

        public async Task DisposeAsync()
        {
            await rt.DisposeAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { /* a reader handle may linger on Windows; the temp dir is unique per test */ }
        }

        private static byte[] Picture(int seed, int width = 32, int height = 24, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
        {
            using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor((byte)(seed * 9), (byte)(255 - seed * 7), 200));
            using var data = bitmap.Encode(format, 100);
            return data.ToArray();
        }

        private async Task<string> AttachAsync(string messageId, string author, byte[] bytes, string kind = MediaKinds.Image)
        {
            var stored = await new MediaStore(rt.Stores.Paths).PutAsync(new MemoryStream(bytes), null, 1 << 24);
            await rt.Stores.Corpus.WriteAsync((c, tx) =>
            {
                using var w = new CorpusWriter(c, tx, Source, SourceKinds.Live, clock.NowMs);
                w.Message(new IngestMessage
                {
                    PlatformMessageId = messageId, Conversation = new IngestConversation("testnet", "room", ConversationKinds.GroupDm), Author = new IngestIdentity("testnet", author),
                    SentAtMs = clock.NowMs - 60_000, OrderKey = clock.NowMs - 60_000, Attachments = new[] { new IngestAttachment("file", kind == MediaKinds.Image ? "image/png" : "audio/ogg", kind) { Stored = stored } },
                });
                return w.Complete();
            });
            return $"testnet:{messageId}#0";
        }

        private async Task<string?> RunAsync(string moduleId, string kind, string? subject)
        {
            var job = new JobRecord(1, moduleId, kind, "attachment", subject, null, 200, Lane.Io, JobStates.Leased, 1, 2, 0, "test", null, null, null, null, null, null, clock.NowMs, clock.NowMs, null, null, null);
            return await rt.Host.Resolve(moduleId, kind)!(new JobContext(job, clock, CancellationToken.None, _ => Task.FromResult(true)));
        }

        private List<string> Queued(string moduleId)
        {
            using var c = rt.Stores.Intel.OpenRead();
            return c.Query(null, "SELECT subject_id FROM jobs WHERE module_id=$m AND state='queued' ORDER BY subject_id", r => r.GetString(0), ("$m", moduleId));
        }

        private string PersonOf(string author)
        {
            using var c = rt.Stores.Corpus.OpenRead();
            return c.Scalar<string>(null, "SELECT person_id FROM identities WHERE identity_id=$i", ("$i", "testnet:" + author))!;
        }

        private async Task SwitchOffAsync(string author)
        {
            await rt.Stores.Operator.WriteAsync((c, tx) => AnalysisOff.Set(c, tx, new[] { PersonOf(author) }, clock.NowMs));
            ReadModelStore.PolicyChanged();
        }

        // ── damaged and oversize images ──────────────────────────────────────────

        /// <summary>A JPEG whose EXIF block is the given TIFF bytes.</summary>
        private static byte[] WithTiff(byte[] tiff)
        {
            byte[] jpeg = Picture(1, format: SKEncodedImageFormat.Jpeg), body = Encoding.ASCII.GetBytes("Exif\0\0").Concat(tiff).ToArray();
            int length = body.Length + 2;
            return jpeg.Take(2).Concat(new byte[] { 0xFF, 0xE1, (byte)(length >> 8), (byte)length }).Concat(body).Concat(jpeg.Skip(2)).ToArray();
        }

        private static byte[] Tiff(uint ifd0, uint exifIfd, uint takenAt)
        {
            var b = new byte[64];
            b[0] = b[1] = (byte)'I';
            b[2] = 42;
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), ifd0);
            void Entry(int at, ushort tag, ushort type, uint count, uint value)
            {
                b[at] = 1; // one entry in this directory
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at + 2), tag);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at + 4), type);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at + 6), count);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at + 10), value);
            }
            Entry(8, 0x8769, 4, 1, exifIfd);
            Entry(26, 0x9003, 2, 20, takenAt);
            return b;
        }

        [Theory]
        [InlineData(0xFFFFFFFFu, 26u, 44u)]
        [InlineData(0xFFFFFFFEu, 26u, 44u)]
        [InlineData(8u, 0xFFFFFFFFu, 44u)]
        [InlineData(8u, 26u, 0xFFFFFFF0u)]
        [InlineData(8u, 26u, 0x80000000u)]
        public void ExifThatPointsOutsideItself_SaysNothing_AndThePictureIsStillRead(uint ifd0, uint exifIfd, uint takenAt)
        {
            byte[] jpeg = WithTiff(Tiff(ifd0, exifIfd, takenAt));
            Assert.Equal(((string?)null, (int?)null), ExifReader.TakenAt(jpeg));
            string path = Path.Combine(root, "crafted.jpg");
            File.WriteAllBytes(path, jpeg);
            Assert.Equal((32, 24), (ImageProbe.Probe(path).Width, ImageProbe.Probe(path).Height));
        }

        [Fact]
        public void FramesCanBeCappedByArea_KeepingTheirShape()
        {
            string path = Path.Combine(root, "tall.png");
            File.WriteAllBytes(path, Picture(1, 200, 800));
            using (var whole = ImageProbe.LoadFrames(path, maxPixels: 160_000)[0]) Assert.Equal((200, 800), (whole.Width, whole.Height));
            using var small = ImageProbe.LoadFrames(path, maxPixels: 40_000)[0];
            Assert.Equal((100, 400), (small.Width, small.Height));
            // A long phone screenshot, the kind whose text matters, is not touched.
            Assert.True(1_080L * 14_000 < MediaTextProcessor.OcrMaxPixels);
        }

        // ── what the sweeps offer again ──────────────────────────────────────────

        [Fact]
        public async Task TheTextSweep_DoesNotOfferAnUnreadableFileAgain_NorARepostOfIt()
        {
            string broken = await AttachAsync("m1", "u-ada", BrokenPng), good = await AttachAsync("m2", "u-ada", Picture(1));
            Assert.Contains("unreadable", await RunAsync(MediaTextModule.ModuleId, MediaTextModule.ExtractKind, broken));
            await AttachAsync("m3", "u-bo", BrokenPng);
            await RunAsync(MediaTextModule.ModuleId, MediaTextModule.SweepKind, null);
            Assert.Equal(new[] { good }, Queued(MediaTextModule.ModuleId));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)] // somebody Klives tracks: a new version is worth another walk of their backlog, at its priority
        public async Task TheTextSweep_OffersAnUnreadableFileAgain_WhenTheEngineThatWouldReadItIsAnotherVersion(bool tracked)
        {
            speech = new Speech();
            string image = await AttachAsync("m1", "u-ada", BrokenPng), voice = await AttachAsync("m2", "u-ada", new byte[] { 1, 2, 3 }, MediaKinds.Voice);
            if (tracked)
                await rt.Stores.Operator.WriteAsync((c, tx) => c.Exec(tx, "INSERT INTO person_settings(person_id, tier, updated_at_ms) VALUES($p,'tracked',$t)", ("$p", PersonOf("u-ada")), ("$t", clock.NowMs)));
            Assert.Contains("unreadable", await RunAsync(MediaTextModule.ModuleId, MediaTextModule.ExtractKind, image));
            string sha;
            using (var c = rt.Stores.Corpus.OpenRead()) sha = c.Scalar<string>(null, "SELECT cas_sha256 FROM attachments WHERE attachment_id=$a", ("$a", voice))!;
            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, """
                INSERT INTO media_text(sha256, task, model, model_version, text, state, error, computed_at_ms) VALUES($s,'transcript','speech-1','speech-1','','unreadable','made up',1)
                """, ("$s", sha)));

            async Task<List<string>> SweptAsync()
            {
                await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM jobs"));
                await RunAsync(MediaTextModule.ModuleId, MediaTextModule.SweepKind, null);
                return Queued(MediaTextModule.ModuleId);
            }
            Assert.Empty(await SweptAsync());
            reader.Version = "fake/2";
            Assert.Equal(new[] { image }, await SweptAsync());
            if (tracked)
                using (var c = rt.Stores.Intel.OpenRead()) Assert.Equal(MediaTextModule.TrackedPriority, c.Scalar<int>(null, "SELECT priority FROM jobs WHERE subject_id=$s", ("$s", image)));
            speech.Model = "speech-2";
            Assert.Equal(new[] { image, voice }, await SweptAsync());

            // Given up by the new version too: settled again.
            Assert.Contains("unreadable", await RunAsync(MediaTextModule.ModuleId, MediaTextModule.ExtractKind, image));
            Assert.Equal(new[] { voice }, await SweptAsync());
        }

        [Fact]
        public async Task TheTextSweep_ReadsThePeopleKlivesTracksFirst_ThoseMergedIntoThemIncluded()
        {
            await AttachAsync("m1", "u-ada", Picture(1));
            string merged = await AttachAsync("m2", "u-ada-alt", Picture(2)), other = await AttachAsync("m3", "u-bo", Picture(3));
            string ada = PersonOf("u-ada"), alt = PersonOf("u-ada-alt");
            await rt.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "UPDATE person_canonical SET canonical_id=$c WHERE person_id=$p", ("$c", ada), ("$p", alt)));
            await rt.Stores.Operator.WriteAsync((c, tx) => c.Exec(tx, "INSERT INTO person_settings(person_id, tier, updated_at_ms) VALUES($p,'tracked',$t)", ("$p", alt), ("$t", clock.NowMs)));
            var result = JsonDocument.Parse((await RunAsync(MediaTextModule.ModuleId, MediaTextModule.SweepKind, null))!).RootElement;
            Assert.Equal(2, result.GetProperty("first").GetInt32());
            using var c = rt.Stores.Intel.OpenRead();
            int Priority(string id) => c.Scalar<int>(null, "SELECT priority FROM jobs WHERE subject_id=$s AND module_id=$m", ("$s", id), ("$m", MediaTextModule.ModuleId));
            Assert.Equal((MediaTextModule.TrackedPriority, MediaTextModule.BacklogPriority), (Priority(merged), Priority(other)));
        }

        [Fact]
        public async Task TheCaptionSweep_LeavesOutWhatWasGivenUpOn_AndPeopleWithAnalysisOff_UntilItIsBackOn()
        {
            string broken = await AttachAsync("m1", "u-ada", BrokenPng), good = await AttachAsync("m2", "u-ada", Picture(1));
            string failed = await AttachAsync("m3", "u-ada", Picture(2)), off = await AttachAsync("m4", "u-cy", Picture(3));
            Assert.Contains("unreadable", await RunAsync(MediaCaptionModule.ModuleId, MediaCaptionModule.CaptionKind, broken));
            Assert.Contains("failed", await RunAsync(MediaCaptionModule.ModuleId, MediaCaptionModule.CaptionKind, failed)); // "{}" is no caption
            await SwitchOffAsync("u-cy");
            await RunAsync(MediaCaptionModule.ModuleId, MediaCaptionModule.SweepKind, null);
            Assert.Equal(new[] { good }, Queued(MediaCaptionModule.ModuleId));

            await rt.Stores.Operator.WriteAsync((c, tx) => AnalysisOff.Clear(c, tx, new[] { PersonOf("u-cy") }));
            await RunAsync(MediaCaptionModule.ModuleId, MediaCaptionModule.SweepKind, null);
            Assert.Equal(new[] { good, off }, Queued(MediaCaptionModule.ModuleId));
        }

        [Fact]
        public async Task TheVisualSweep_LeavesOutWhatCannotBeEmbedded_AndResumesWhereItsBudgetRanOut()
        {
            string broken = await AttachAsync("a0", "u-ada", BrokenPng);
            Assert.StartsWith("unreadable", await visual.EmbedAsync(broken, CancellationToken.None));
            await AttachAsync("a1", "u-cy", Picture(20));
            await SwitchOffAsync("u-cy");
            var rest = new List<string>();
            for (int i = 0; i < 14; i++) rest.Add(await AttachAsync("b" + i.ToString("00"), "u-ada", Picture(i)));
            await rt.Host.Settings.SetAsync(MediaVisualModule.SweepBatchSetting, 10, "test");

            await RunAsync(MediaVisualModule.ModuleId, MediaVisualModule.SweepKind, null);
            Assert.Equal(rest.Take(10), Queued(MediaVisualModule.ModuleId));
            // The four left on the same page come next, not the first ten again.
            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM jobs"));
            await RunAsync(MediaVisualModule.ModuleId, MediaVisualModule.SweepKind, null);
            Assert.Equal(rest.Skip(10), Queued(MediaVisualModule.ModuleId).Intersect(rest.Skip(10)));
        }

        /// <summary>A long archive, without files: 1,300 attachments in id order (three pages), every tenth no image, one image not stored.</summary>
        private async Task<List<string>> ArchiveAsync()
        {
            await rt.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, """
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 1299)
                INSERT INTO attachments(attachment_id, message_id, idx, media_kind, cas_sha256, download_state, created_at_ms)
                SELECT printf('z%04d', i), 'zm' || i, 0, CASE WHEN i % 10 = 9 THEN 'file' ELSE 'image' END, printf('%064d', i), CASE WHEN i = 700 THEN 'quarantined' ELSE 'done' END, i FROM n
                """));
            return Enumerable.Range(0, 1_300).Where(i => i % 10 != 9 && i != 700).Select(i => "z" + i.ToString("0000")).ToList();
        }

        /// <summary>What one sweep queues on an empty queue.</summary>
        private async Task<List<string>> SweptAsync(string moduleId, string sweepKind)
        {
            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM jobs"));
            await RunAsync(moduleId, sweepKind, null);
            return Queued(moduleId);
        }

        [Fact]
        public async Task TheVisualSweep_QueuesNothingOnceAllIsEmbedded_AndAnyImageThatLosesItsVector()
        {
            var images = await ArchiveAsync();
            Task<List<string>> Swept() => SweptAsync(MediaVisualModule.ModuleId, MediaVisualModule.SweepKind);
            VectorItem Item(string id) => new(id, new float[] { 1, 0 }, 1);
            var missing = new[] { images[0], images[449], images[450], images[^1] };
            await rt.Vectors!.UpsertAsync(VectorSpaces.Image, "test.1", images.Except(missing).Select(Item).ToList());
            // A vector of another model, or in another space, is not this one's.
            await rt.Vectors.UpsertAsync(VectorSpaces.Image, "test.0", missing.Select(Item).ToList());
            await rt.Vectors.UpsertAsync(VectorSpaces.Face, "test.1", missing.Select(Item).ToList());
            Assert.Equal(missing, await Swept());

            await rt.Vectors.UpsertAsync(VectorSpaces.Image, "test.1", missing.Select(Item).ToList());
            Assert.Empty(await Swept());
            await rt.Vectors.DeleteAsync(VectorSpaces.Image, "test.1", new[] { images[600] });
            Assert.Equal(new[] { images[600] }, await Swept());
        }

        [Theory]
        [InlineData(MediaTextModule.ModuleId, MediaTextModule.SweepKind, "ocr")]
        [InlineData(MediaCaptionModule.ModuleId, MediaCaptionModule.SweepKind, "caption")]
        public async Task TheTextAndCaptionSweeps_QueueNothingOnceAllIsLabelled_AndAnyImageThatLosesItsLabel(string moduleId, string sweepKind, string task)
        {
            var images = await ArchiveAsync();
            var missing = new[] { images[0], images[449], images[450], images[^1] };
            await rt.Stores.Intel.WriteAsync((c, tx) =>
            {
                foreach (string id in images.Except(missing))
                    c.Exec(tx, """
                        INSERT INTO labels(item_kind, item_id, item_version, task, label, signals_json, model, model_version, as_of_ms, source_seq) VALUES('attachment',$i,1,$t,'x','{}','test','v1',1,1)
                        """, ("$i", id), ("$t", task));
            });
            Assert.Equal(missing, await SweptAsync(moduleId, sweepKind));

            foreach (string id in missing) await LabelAsync(id, task, "{}");
            Assert.Empty(await SweptAsync(moduleId, sweepKind));
            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM labels WHERE item_id=$i", ("$i", images[600])));
            Assert.Equal(new[] { images[600] }, await SweptAsync(moduleId, sweepKind));
        }

        [Fact]
        public async Task TheStoreSweep_QueuesOneProbeForEachStoredFileNotProbedYet_AndNoneForAFileThatWasSetAside()
        {
            await ArchiveAsync();
            Task<List<string>> Swept() => SweptAsync(MediaModule.ModuleId, MediaModule.SweepKind);
            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, """
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 1299)
                INSERT INTO media_objects(sha256, media_kind, size_bytes, state, probed_at_ms, source_seq) SELECT printf('%064d', i), 'image', 1, 'ok', 1, 1 FROM n WHERE i NOT IN (499, 500, 700, 1299)
                """));
            // The file of z0500 is attached twice more: once under an earlier id that is not stored, once under a later one.
            await rt.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, """
                INSERT INTO attachments(attachment_id, message_id, idx, media_kind, cas_sha256, download_state, created_at_ms)
                VALUES('a-first', 'x1', 0, 'image', printf('%064d', 500), 'quarantined', 1), ('zz-last', 'x2', 0, 'image', printf('%064d', 500), 'done', 1)
                """));
            Assert.Equal(new[] { "z0499", "z0500", "z1299" }, await Swept());

            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx,
                "INSERT INTO media_objects(sha256, media_kind, size_bytes, state, probed_at_ms, source_seq) SELECT printf('%064d', column1), 'image', 1, 'ok', 1, 1 FROM (VALUES(499),(500),(1299))"));
            Assert.Empty(await Swept());
            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM media_objects WHERE sha256=printf('%064d', 42)"));
            Assert.Equal(new[] { "z0042" }, await Swept());
        }

        // ── the marks visual search filters on ───────────────────────────────────

        private Task LabelAsync(string id, string task, string signals, int abstained = 0) => rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, """
            INSERT INTO labels(item_kind, item_id, item_version, task, label, abstained, signals_json, model, model_version, prompt_version, as_of_ms, source_seq)
            VALUES('attachment',$i,1,$t,'x',$a,$s,'test','v1',NULL,$n,1)
            ON CONFLICT(item_kind, item_id, task, model_version) DO UPDATE SET signals_json=excluded.signals_json, abstained=excluded.abstained
            """, ("$i", id), ("$t", task), ("$a", abstained), ("$s", signals), ("$n", clock.NowMs)));

        private List<string> Marks()
        {
            using var c = rt.Stores.Intel.OpenRead();
            return c.Query(null, "SELECT task || ':' || item_id FROM media_marks ORDER BY 1", r => r.GetString(0));
        }

        [Fact]
        public async Task WhichImagesHaveTextOrAreMarked_FollowsTheirLabels_AndIsReadWithoutTheJson()
        {
            await LabelAsync("a", "ocr", """{"text":"SALE"}""");
            await LabelAsync("b", "ocr", """{"text":""}""", abstained: 1);
            await LabelAsync("c", "caption", """{"caption":"x","nsfw":true}""");
            await LabelAsync("d", "caption", """{"caption":"x","nsfw":false}""");
            await LabelAsync("e", "caption", "not json");
            await LabelAsync("f", "transcript", """{"text":"hello"}""");
            Assert.Equal(new[] { "caption:c", "ocr:a" }, Marks());

            await LabelAsync("c", "caption", """{"caption":"x","nsfw":false}""");
            await LabelAsync("d", "caption", """{"caption":"x","nsfw":true}""");
            await LabelAsync("d", "caption", """{"caption":"x","nsfw":true}""");
            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM labels WHERE item_id='a'"));
            Assert.Equal(new[] { "caption:d" }, Marks());

            using var c = rt.Stores.Intel.OpenRead();
            var plan = c.Query(null, "EXPLAIN QUERY PLAN SELECT item_id FROM media_marks WHERE task='ocr'", r => r.GetString(3));
            Assert.All(plan, p => Assert.Contains("SEARCH media_marks USING PRIMARY KEY", p));
        }

        [Fact]
        public async Task LabelsWrittenBeforeTheMarksExisted_AreMarkedByTheMigration()
        {
            var migrations = new MediaVisualModule().IntelMigrations;
            await using var old = await OmniscienceStores.OpenAsync(new StorePaths(Path.Combine(root, "old")), clock);
            await old.Intel.ApplyMigrationsAsync(migrations.Take(1).ToList());
            await old.Intel.WriteAsync((c, tx) => c.Exec(tx, """
                INSERT INTO labels(item_kind, item_id, item_version, task, label, abstained, signals_json, model, model_version, as_of_ms, source_seq) VALUES
                  ('attachment','a',1,'ocr','text',0,'{"text":"SALE"}','m','1',1,1), ('attachment','b',1,'ocr','none',1,'{"text":""}','m','1',1,1),
                  ('attachment','c',1,'caption','photo',0,'{"nsfw":true}','m','1',1,1), ('attachment','d',1,'caption','photo',0,NULL,'m','1',1,1),
                  ('message','e',1,'ocr','text',0,'{"text":"no"}','m','1',1,1)
                """));
            await old.Intel.ApplyMigrationsAsync(migrations);
            using var c = old.Intel.OpenRead();
            Assert.Equal(new[] { "caption:c", "ocr:a" }, c.Query(null, "SELECT task || ':' || item_id FROM media_marks ORDER BY 1", r => r.GetString(0)));
        }
    }
}
