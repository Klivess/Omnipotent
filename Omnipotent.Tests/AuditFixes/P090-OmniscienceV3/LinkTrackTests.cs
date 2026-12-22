using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P090OmniscienceV3
{
    /// <summary>I0254: a link shared more often than one read holds.</summary>
    public class LinkTrackTests
    {
        [Fact]
        public async Task TheTrackerOfASiteSharedTensOfThousandsOfTimes_CountsEveryMonth_AndListsTheLatest()
        {
            await using var h = await SignalsHarness.StartAsync(links: true);
            const string url = "https://example.com/page";
            string first = await h.PostAsync(SignalsHarness.General, SignalsHarness.Ana, url, sentAt: Ms(2023, 1, 1));
            await h.Driver.RunUntilIdleAsync();
            h.Driver.AssertNoFailures();
            Assert.Equal(1, h.Links!.Track(url, null).Shares);

            // 21,000 shares in February 2023, then a few either side of the first midnight of July 2023 in London (23:00 UTC).
            long july = Ms(2023, 6, 30, 23);
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, """
                    WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i < 20999)
                    INSERT INTO link_shares(message_id, url_id, person_id, conversation_id, guild_id, at_ms, idx)
                    SELECT 'bulk:' || i, (SELECT url_id FROM link_urls), 'p-ben', $c, 'discord:g1', $t + i * 60000, 0 FROM n
                    """, ("$c", SignalsHarness.General), ("$t", Ms(2023, 2, 1)));
                foreach (var (id, at) in new[] { ("june", july - 1), ("july1", july), ("july2", july + 1) })
                    c.Exec(tx, "INSERT INTO link_shares(message_id, url_id, person_id, conversation_id, guild_id, at_ms, idx) SELECT $m, url_id, 'p-ben', $c, 'discord:g1', $t, 0 FROM link_urls",
                        ("$m", id), ("$c", SignalsHarness.General), ("$t", at));
            });
            // Reactions to a message that is not among the ones listed count too.
            await h.Runtime.Stores.Corpus.WriteAsync((c, tx) =>
                c.Exec(tx, "INSERT INTO reactions(message_id, emoji_key, identity_id, added_at_ms, time_quality, source_kind) VALUES('june','+1',$i,$t,0,'live')", ("$i", SignalsHarness.Cyd), ("$t", july)));

            var track = h.Links.Track(null, "example.com", limit: 2);
            Assert.Equal(21_004, track.Shares);
            Assert.Equal(new[] { ("2023-01", 1), ("2023-02", 21_000), ("2023-06", 1), ("2023-07", 2) }, track.Months.Select(m => (m.Key, m.Shares)));
            Assert.Equal(new[] { "july1", "july2" }, track.Items.Select(i => i.MessageId));
            Assert.True(track.Truncated);
            Assert.Equal((first, 1), (track.First!.MessageId, track.Reactions));
        }

        private static long Ms(int year, int month, int day, int hour = 0) => new DateTimeOffset(year, month, day, hour, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    }
}
