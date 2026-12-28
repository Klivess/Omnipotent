using Omnipotent.Services.KliveMail.Models;
using Omnipotent.Services.KliveMail.Persistence;

namespace Omnipotent.Tests.KliveMail
{
    /// <summary>
    /// A page past the end must answer nothing, never page 1 again.
    /// Measured in-process 2026-12-28 13:03 UTC on head 8135f269 (GET /klivemail/search?q=the&pageSize=2):
    ///   page=1          -> 200, first Id a8eb43006e86444c832ad81015450e1e
    ///   page=2          -> 200, first Id 580b083a102540b5a59003c123847b88
    ///   page=1073741824 -> 200, []            (offset 2147483646, correct)
    ///   page=1073741825 -> 200, first Id a8eb43006e86444c832ad81015450e1e  (offset wrapped to -2147483648)
    ///   page=2147483647 -> 200, same page-1 Id (offset -4)
    /// The offset was (page - 1) * pageSize in int, so a large page overflowed negative and SQLite, which reads a
    /// negative OFFSET as 0, served the first page. Offset(page, pageSize) takes the product in long and clamps
    /// it to int.MaxValue, which is past every real result set. Every page that already worked is unchanged.
    /// </summary>
    public sealed class KliveMailPageOffsetTests : IDisposable
    {
        private readonly string dbPath = Path.Combine(Path.GetTempPath(), "klivemail-offset-" + Guid.NewGuid().ToString("N") + ".db");
        private readonly KliveMailDb db;
        private readonly KliveMailRepository repo;
        private static readonly DateTime Now = new(2026, 12, 28, 11, 0, 0, DateTimeKind.Utc);

        public KliveMailPageOffsetTests()
        {
            db = new KliveMailDb(dbPath);
            db.InitialiseAsync().GetAwaiter().GetResult();
            repo = new KliveMailRepository(db);
        }

        public void Dispose()
        {
            try { db.Dispose(); } catch { }
            TestSqlitePools.ClearUnder(dbPath);
            foreach (var ext in new[] { "", "-wal", "-shm" }) { try { File.Delete(dbPath + ext); } catch { } }
        }

        [Fact]
        public void Offset_NeverWrapsNegative_AndKeepsEveryValidPageUnchanged()
        {
            // pages that worked before keep the exact same byte offset
            Assert.Equal(0L, KliveMailRepository.Offset(1, 50));
            Assert.Equal(0L, KliveMailRepository.Offset(1, 200));
            Assert.Equal(50L, KliveMailRepository.Offset(2, 50));
            Assert.Equal(2L, KliveMailRepository.Offset(2, 2));
            Assert.Equal(2147483646L, KliveMailRepository.Offset(1073741824, 2));

            // the pages that used to overflow int and wrap negative now clamp past the end instead
            Assert.Equal((long)int.MaxValue, KliveMailRepository.Offset(1073741825, 2));
            Assert.Equal((long)int.MaxValue, KliveMailRepository.Offset(int.MaxValue, 2));
            Assert.Equal((long)int.MaxValue, KliveMailRepository.Offset(int.MaxValue, 200));

            // a page below 1 is clamped to 1 (the repository clamps page itself too) and a zero/negative size gives 0
            Assert.Equal(0L, KliveMailRepository.Offset(int.MinValue, 50));
            Assert.Equal(0L, KliveMailRepository.Offset(3, 0));
        }

        private static StoredMessage Mail(string id, DateTime received) => new()
        {
            Id = id, ToAddress = "a@klive.dev", FromAddress = "sender@example.com", FromName = "Sender",
            Subject = "the message " + id, DateUtc = received, ReceivedUtc = received, ThreadId = id,
            BodyText = "the body " + id,
        };

        private async Task<List<string>> SearchIds(int page, int pageSize)
            => (await repo.SearchAsync("the", page, pageSize)).Select(m => m.Id).ToList();

        private async Task<List<string>> ListIds(int page, int pageSize)
            => (await repo.ListMessagesAsync(new MessageQuery { Page = page, PageSize = pageSize })).Select(m => m.Id).ToList();

        [Fact]
        public async Task Search_PastTheEnd_IsEmpty_NotPageOneAgain()
        {
            for (int i = 0; i < 4; i++) await repo.InsertMessageAsync(Mail("m" + i, Now.AddMinutes(-i)));

            // valid pages still walk the result set in order
            var first = await SearchIds(1, 2);
            var second = await SearchIds(2, 2);
            Assert.Equal(2, first.Count);
            Assert.Equal(2, second.Count);
            Assert.Empty(first.Intersect(second));

            // 1073741824 * 2 is still inside int: the last page whose offset fit, and it is past the 4 rows
            Assert.Empty(await SearchIds(1073741824, 2));

            // the pages whose offset used to wrap negative answer nothing now (previously: page 1 again)
            Assert.Empty(await SearchIds(1073741825, 2));
            Assert.Empty(await SearchIds(int.MaxValue, 2));
            Assert.Empty(await SearchIds(1073741825, 200));
            Assert.Empty(await SearchIds(int.MaxValue, 200));
        }

        [Fact]
        public async Task List_PastTheEnd_IsEmpty_NotPageOneAgain()
        {
            for (int i = 0; i < 4; i++) await repo.InsertMessageAsync(Mail("m" + i, Now.AddMinutes(-i)));

            var first = await ListIds(1, 2);
            var second = await ListIds(2, 2);
            Assert.Equal(2, first.Count);
            Assert.Equal(2, second.Count);
            Assert.Empty(first.Intersect(second));

            Assert.Empty(await ListIds(1073741824, 2));
            Assert.Empty(await ListIds(1073741825, 2));
            Assert.Empty(await ListIds(int.MaxValue, 2));
            Assert.Empty(await ListIds(int.MaxValue, 200));
        }
    }
}
