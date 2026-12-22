using System.Text;
using Omnipotent.Services.OmniscienceV3.Ingest.Imports;
using Omnipotent.Services.OmniscienceV3.Ingest.Media;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.AuditFixes.P088
{
    /// <summary>Imports: media in a re-rooted export, a table imported again under another name, and text read without holding it. All data is made up.</summary>
    public class ImportFixTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_p088_import_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)));
        private OmniscienceStores stores = null!;
        private ImportService service = null!;

        public async Task InitializeAsync()
        {
            stores = await OmniscienceStores.OpenAsync(new StorePaths(Path.Combine(root, "v3")), clock);
            service = new ImportService(stores, clock, new MediaStore(stores.Paths), () => "Europe/London");
        }

        public async Task DisposeAsync()
        {
            await stores.DisposeAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { /* a reader handle may linger on Windows; the temp dir is unique per test */ }
        }

        private string Put(string relative, byte[] bytes)
        {
            string path = Path.Combine(root, "exports", relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private string Put(string relative, string text) => Put(relative, Encoding.UTF8.GetBytes(text));

        private long Count(string table)
        {
            using var c = stores.Corpus.OpenRead();
            return c.Scalar<long>(null, $"SELECT COUNT(*) FROM {table}");
        }

        [Fact]
        public void MediaOfAReRootedExport_IsFoundByTheEndOfItsPath_NotByItsNameAlone()
        {
            Put("meta/extra/messages/inbox/ada_1/photos/1.jpg", new byte[] { 1 });
            Put("meta/extra/messages/inbox/bo_2/photos/1.jpg", new byte[] { 1, 2 });
            using var input = ImportInput.Open(Path.Combine(root, "exports", "meta"));

            Assert.Null(input.Find("messages/inbox/bo_2/photos/1.jpg"));
            Assert.Equal(2, input.FindBySuffix("messages/inbox/bo_2/photos/1.jpg")!.Length);
            Assert.Equal(1, input.FindBySuffix("MESSAGES/inbox/ada_1/photos/1.jpg")!.Length);
            Assert.Null(input.FindBySuffix("messages/inbox/cy_3/photos/1.jpg")); // in another part of the export: not somebody else's 1.jpg
            Assert.Null(input.FindBySuffix("ssages/inbox/ada_1/photos/1.jpg"));
        }

        private const string November = "time,from,message\n2026-11-01 09:00,Ada,hello\n2026-11-01 09:01,Bo,hi there\n2026-11-01 09:01,Bo,hi there\n2026-11-02 10:00,Ada,see you\n";
        private const string December = November + "2026-12-01 08:00,Ada,it is december\n";

        [Fact]
        public async Task ATableExportedAgainUnderAnotherNameOrTitle_ContinuesItsChat()
        {
            await service.CommitAsync(Put("chat_2026-11.csv", November), null, new ImportOptions());
            Assert.Equal((4L, 1L), (Count("messages"), Count("conversations")));

            string longer = Put("chat_2026-12.csv", December);
            Assert.Equal(4, service.Preview(longer, null, new ImportOptions()).AlreadyInCorpus);
            var again = await service.CommitAsync(longer, null, new ImportOptions());
            Assert.Equal((1, 0), (again.Inserted, again.NewConversations));
            using (var c = stores.Corpus.OpenRead()) Assert.Equal("chat_2026-11", c.Scalar<string>(null, "SELECT title FROM conversations"));

            // A title given by hand, and a zone that reads the same clock differently: still the same rows.
            var titled = await service.CommitAsync(longer, null, new ImportOptions { ConversationTitle = "Ada and Bo", Zone = "America/New_York" });
            Assert.Equal((0, 0), (titled.Inserted, titled.NewConversations));
            Assert.Equal((5L, 1L), (Count("messages"), Count("conversations")));
        }

        private static string Rows(int from, int count) => string.Concat(Enumerable.Range(from, count).Select(i =>
            $"{new DateTime(2026, 1, 1).AddMinutes(i):yyyy-MM-dd HH:mm},{(i % 3 == 0 ? "Ada" : "Bo")},message {i}\n"));

        [Theory]
        [InlineData(0)] // the export begins with what was imported before
        [InlineData(7_980)] // it ends with it: the history before it was added
        public async Task ATableHundredsOfTimesLonger_StillContinuesTheChatAtItsStartOrEnd(int already)
        {
            const string header = "time,from,message\n";
            await service.CommitAsync(Put("short.csv", header + Rows(already, 20)), null, new ImportOptions());
            var longer = await service.CommitAsync(Put("everything.csv", header + Rows(0, 8_000)), null, new ImportOptions());
            Assert.Equal((7_980, 0), (longer.Inserted, longer.NewConversations));
            Assert.Equal((8_000L, 1L), (Count("messages"), Count("conversations")));
        }

        [Theory]
        [InlineData(16, 8, 4)] // the fewest rows looked for, when there are very many chats
        [InlineData(512, 64, 64)]
        public void TheSampleOfATable_HasBothEndsAndTheMiddle_WithinItsLimit(int max, int head, int tail)
        {
            using var input = ImportInput.Open(Put("sample.csv", "time,from,message\n" + Rows(0, 5_000)));
            var rows = TableImport.Sample(input, new ImportOptions(), max, CancellationToken.None).Select(r => int.Parse(r.Text!["message ".Length..])).ToList();
            Assert.InRange(rows.Count, head + tail + 2, max);
            Assert.Equal(Enumerable.Range(0, head), rows.Take(head));
            Assert.Equal(Enumerable.Range(5_000 - tail, tail), rows.TakeLast(tail));
            Assert.Contains(rows, r => r is > 1_500 and < 3_500);
        }

        [Fact]
        public void ATableShorterThanTheSample_IsSampledWhole()
        {
            using var input = ImportInput.Open(Put("small.csv", "time,from,message\n" + Rows(0, 100)));
            var rows = TableImport.Sample(input, new ImportOptions(), 512, CancellationToken.None);
            Assert.Equal(100, rows.Select(r => r.Text).Distinct().Count());
        }

        [Fact]
        public void RowsThatRepeat_KeepTheIdsTheyAlwaysHad()
        {
            using var input = ImportInput.Open(Put("twice.csv", "time,from,message\n2026-11-01T09:00:00Z,Ada,ha\n2026-11-01T09:00:00Z,Ada,ha\n2026-11-01T09:00:00Z,Ada,\n2026-11-01T09:00:00Z,Ada,ha\n"));
            string key = TableImport.DefaultKey(input, new ImportOptions());
            string Id(string text, int occurrence) => ImportIds.Message(key, "Ada", "2026-11-01T09:00:00Z", text, occurrence);
            Assert.Equal(new[] { Id("ha", 0), Id("ha", 1), Id("", 0), Id("ha", 2) },
                new TableImport().Read(input, new ImportOptions(), new ImportDiagnostics()).Select(m => m.PlatformMessageId));
        }

        [Fact]
        public async Task ADifferentChat_IsKeptApart_EvenWhenItsRowNumbersAreTheSame()
        {
            await service.CommitAsync(Put("one.csv", "id,time,from,message\n1,2026-11-01T09:00:00Z,Ada,hello\n2,2026-11-01T09:01:00Z,Bo,hi\n3,2026-11-01T09:02:00Z,Ada,ok\n"), null, new ImportOptions());
            var other = await service.CommitAsync(Put("two.csv", "id,time,from,message\n1,2026-11-01T09:07:00Z,Ada,hello\n2,2026-11-05T09:01:00Z,Bo,hi\n3,2026-11-05T09:02:00Z,Cy,ok\n"), null, new ImportOptions());
            Assert.Equal((3, 1), (other.Inserted, other.NewConversations));
            // One line two chats share does not make them one.
            var third = await service.CommitAsync(Put("three.csv", "time,from,message\n2026-11-01T09:00:00Z,Ada,hello\n2026-11-09T09:01:00Z,Dee,new\n2026-11-09T09:02:00Z,Ada,chat\n"), null, new ImportOptions());
            Assert.Equal((3, 1), (third.Inserted, third.NewConversations));
            // The first one renamed, with its row numbers, is recognised.
            var renamed = await service.CommitAsync(Put("one-renamed.csv", "id,time,from,message\n1,2026-11-01T09:00:00Z,Ada,hello\n2,2026-11-01T09:01:00Z,Bo,hi\n3,2026-11-01T09:02:00Z,Ada,ok\n4,2026-11-01T09:03:00Z,Bo,bye\n"), null, new ImportOptions());
            Assert.Equal((1, 0), (renamed.Inserted, renamed.NewConversations));
        }

        [Fact]
        public void TextReadAsAStream_IsDecodedAsTheWholeFileWouldBe()
        {
            string text = "time,from\n" + new string('x', 65_525) + "é and 😀 end\n"; // a character across the first 64 KB boundary
            var files = new Dictionary<string, byte[]>
            {
                ["utf8.csv"] = Encoding.UTF8.GetBytes(text),
                ["bom.csv"] = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray(),
                ["utf16.csv"] = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray(),
                ["utf16-bare.csv"] = Encoding.Unicode.GetBytes(text),
                ["utf16be-bare.csv"] = Encoding.BigEndianUnicode.GetBytes(text),
                ["latin1.csv"] = Encoding.Latin1.GetBytes(new string('x', 70_000) + "café"),
                ["cut.csv"] = Encoding.UTF8.GetBytes(text + "é")[..^1],
                ["empty.csv"] = Array.Empty<byte>(),
            };
            foreach (var (name, bytes) in files)
            {
                using var input = ImportInput.Open(Put("enc/" + name, bytes));
                using var reader = input.OpenText(input.Entries[0]);
                Assert.Equal(input.ReadText(input.Entries[0]), reader.ReadToEnd());
                Assert.StartsWith(input.ReadHead(input.Entries[0], 64), input.ReadText(input.Entries[0]), StringComparison.Ordinal);
            }
        }

        [Fact]
        public void ATableIsRecognised_FromTheStartOfTheFile()
        {
            // A quote that is never closed: read whole, the first row would be the rest of the file.
            string path = Put("big.csv", "time,from,message\n2026-11-01T09:00:00Z,Ada,\"" + new string('y', 3_000_000));
            using var input = ImportInput.Open(path);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0.5, new TableImport().Detect(input));
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 4_000_000);
        }

        [Fact]
        public async Task AWhatsAppChat_KeepsACarriageReturnInsideAMessage()
        {
            await service.CommitAsync(Put("WhatsApp Chat with Ada.txt", "25/12/2025, 09:16 - Ada: one\rtwo\r\nthree\r\n25/12/2025, 09:17 - Bo: four\n\n"), null, new ImportOptions());
            using var c = stores.Corpus.OpenRead();
            Assert.Equal(new[] { "one\rtwo\nthree", "four" }, c.Query(null, "SELECT content FROM messages ORDER BY sent_at_ms", r => r.GetString(0)));
        }
    }
}
