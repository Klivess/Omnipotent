using Omnipotent.Services.KliveRAG;

namespace Omnipotent.Tests.KliveRAG
{
    /// <summary>What is set aside when a batch fails, for how long, and when the loop is woken.</summary>
    public class KliveRAGEmbedSetAsideTests : RagEmbedTestBase
    {
        private long now = 1_000;

        public KliveRAGEmbedSetAsideTests() => Queue.NowMs = () => now;

        [Fact]
        public async Task MoreBadTextsThanABatch_DoNotStopTheOthers()
        {
            for (int i = 0; i < 130; i++) Add("bad:" + i, RagSource.AgentMemories, "poison");
            for (int i = 0; i < 10; i++) Add("good:" + i, RagSource.AgentMemories, "good");

            Assert.Equal(128, await Queue.EmbedNextBatchAsync(CancellationToken.None));
            Assert.Equal(12, await Queue.EmbedNextBatchAsync(CancellationToken.None));
            Assert.Equal(10, Embedded("good:"));
            Assert.Equal(0, await Queue.EmbedNextBatchAsync(CancellationToken.None)); // caught up, so the loop idles
        }

        [Fact]
        public async Task WhatIsSetAside_IsTriedAgainLater()
        {
            Add("bad", RagSource.AgentMemories, "poison");
            Assert.Equal(1, await Queue.EmbedNextBatchAsync(CancellationToken.None));
            PoisonIsCured();

            now += (long)RagEmbedQueue.SetAsideFor.TotalMilliseconds - 1;
            Assert.Equal(0, await Queue.EmbedNextBatchAsync(CancellationToken.None));
            now += 1;
            Assert.Equal(1, await Queue.EmbedNextBatchAsync(CancellationToken.None));
            Assert.Equal(1, Embedded("bad"));
        }

        [Fact]
        public async Task ARewrittenText_IsTriedAtOnce()
        {
            var writer = new RagIndexWriter(Db);
            await writer.UpsertAsync(Doc("doc", "poison"));
            await Queue.EmbedNextBatchAsync(CancellationToken.None);
            Assert.Equal(0, await Queue.EmbedNextBatchAsync(CancellationToken.None));

            await writer.UpsertAsync(Doc("doc", "good"));
            Assert.Equal(1, await Queue.EmbedNextBatchAsync(CancellationToken.None));
            Assert.Equal(1, Embedded("doc"));
        }

        [Fact]
        public async Task AModelThatIsDown_SetsNothingAside()
        {
            for (int i = 0; i < 20; i++) Add("good:" + i, RagSource.AgentMemories, "good");
            ModelIsDown();
            for (int i = 0; i < 3; i++)
                await Assert.ThrowsAnyAsync<Exception>(() => Queue.EmbedNextBatchAsync(CancellationToken.None));

            ModelIsBack();
            Assert.Equal(20, await Queue.EmbedNextBatchAsync(CancellationToken.None));
            Assert.Equal(20, Embedded("good:"));
        }

        [Fact]
        public async Task AnArrivingChunk_WakesTheLoop_AndAnUnchangedDocumentDoesNot()
        {
            var writer = new RagIndexWriter(Db);
            writer.ChunksAdded += Queue.Wake;
            Assert.False(await Queue.WaitForChunksAsync(TimeSpan.Zero, CancellationToken.None));

            var waiting = Queue.WaitForChunksAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
            await writer.UpsertAsync(Doc("a", "good"));
            Assert.True(await waiting);

            await writer.UpsertAsync(Doc("a", "good"));
            Assert.False(await Queue.WaitForChunksAsync(TimeSpan.Zero, CancellationToken.None));

            // Many arrivals are one wake: the batch that follows reads them all.
            for (int i = 0; i < 5; i++) await writer.UpsertAsync(Doc("b" + i, "good"));
            Assert.True(await Queue.WaitForChunksAsync(TimeSpan.Zero, CancellationToken.None));
            Assert.False(await Queue.WaitForChunksAsync(TimeSpan.Zero, CancellationToken.None));
            Assert.Equal(6, await Queue.EmbedNextBatchAsync(CancellationToken.None));
        }

        private static RagDocument Doc(string id, string text) => new()
        {
            DocId = id, Source = RagSource.AgentMemories, Title = "t", Content = text,
            ContentHash = RagChunker.Hash(text), CreatedAtUnixMs = 1, SingleChunk = true,
        };
    }
}
