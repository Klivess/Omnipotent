using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>Bounded reads of the usage journal go through a time index; they must return what a full read returned.</summary>
[Collection("DemiurgeSerial")]
public sealed class TokenUsageRangeTests
{
    private static readonly DateTime Start = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly string stewardID = "test_" + Guid.NewGuid().ToString("N");
    private readonly StewardTokenUsageStore indexed = new(_ => { });
    private readonly StewardTokenUsageStore direct = new(_ => { }) { TimeIndexEnabled = false };

    private string Journal => Path.Combine(
        OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "AnalyticsUsage", stewardID + ".usage.jsonl");

    private void AssertSame(DateTime? from, DateTime? to)
        => Assert.Equal(
            JsonConvert.SerializeObject(direct.EnumerateRange(stewardID, from, to)),
            JsonConvert.SerializeObject(indexed.EnumerateRange(stewardID, from, to)));

    private static string Line(long sequence, DateTime at, string label = "")
        => JsonConvert.SerializeObject(new StewardTokenUsageRecord
        {
            Sequence = sequence, UsageID = "u" + sequence, OccurredAt = at, RecordedAt = at,
            PromptTokens = 100, CompletionTokens = 5, Label = label,
        });

    /// <summary>About 3 MB in time order, except that every 50th entry adjusts a charge up to a week older.</summary>
    private void WriteJournal(int records)
    {
        var rng = new Random(11);
        Directory.CreateDirectory(Path.GetDirectoryName(Journal)!);
        File.WriteAllLines(Journal, Enumerable.Range(0, records).Select(i =>
            Line(i + 1, Start.AddMinutes(i * 10 - (i % 50 == 49 ? rng.Next(0, 10_080) : 0)), new string('x', rng.Next(0, 200)))));
    }

    [Fact]
    public void AnyRange_MatchesAFullRead()
    {
        WriteJournal(3_000);
        var rng = new Random(3);
        AssertSame(null, null);
        for (int i = 0; i < 25; i++)
        {
            DateTime a = Start.AddMinutes(rng.Next(-2_000, 32_000)), b = a.AddMinutes(rng.Next(0, 6_000));
            AssertSame(a, b);
            AssertSame(a, null);
            AssertSame(null, b);
        }
        AssertSame(Start.AddMinutes(100), Start.AddMinutes(100)); // both ends are inclusive
        AssertSame(Start.AddMinutes(200), Start.AddMinutes(100));
    }

    [Fact]
    public void RecentRange_ReadsOnlyTheEndOfTheJournal()
    {
        WriteJournal(3_000);
        Assert.NotEmpty(indexed.EnumerateRange(stewardID, Start.AddMinutes(29_900), null));
        Assert.InRange(indexed.RangeBytesRead, 1, 2 * JsonlTimeIndex.BlockBytes + 4096);
        Assert.True(new FileInfo(Journal).Length > 6 * JsonlTimeIndex.BlockBytes);
    }

    [Fact]
    public void AnAppendIsSeenByTheNextRead_WhateverItsTime()
    {
        WriteJournal(1_500);
        AssertSame(Start.AddDays(2), Start.AddDays(3));
        foreach (DateTime at in new[] { Start.AddDays(400), Start.AddDays(2.5), Start.AddDays(-30) })
        {
            var added = indexed.TryAppend(new StewardTokenUsageRecord { StewardID = stewardID, OccurredAt = at, PromptTokens = 7 })!;
            Assert.Contains(indexed.EnumerateRange(stewardID, at, at), r => r.UsageID == added.UsageID);
            AssertSame(at.AddDays(-1), at.AddDays(1));
        }
    }

    [Fact]
    public void DamagedAndUnfinishedLines_AreTreatedAsByAFullRead()
    {
        WriteJournal(1_200);
        DateTime late = Start.AddDays(90);
        File.AppendAllText(Journal, "{\"Sequence\":\n\n   \nnull\n[1]\n" + Line(5_000, late) + "\r\n");
        AssertSame(late.AddDays(-1), null);
        // The last append lost its line break: the record is whole, so a full read returns it.
        File.AppendAllText(Journal, Line(5_001, late));
        AssertSame(late.AddDays(-1), null);
        Assert.Equal(2, indexed.EnumerateRange(stewardID, late, late).Count());
        // Half a record, finished later.
        string rest = Line(5_002, late.AddDays(1));
        File.AppendAllText(Journal, "\n" + rest[..40]);
        AssertSame(late, null);
        File.AppendAllText(Journal, rest[40..] + "\n");
        AssertSame(late, null);
        Assert.Equal(3, indexed.EnumerateRange(stewardID, late, null).Count());
    }

    [Fact]
    public void ABrokenEscape_DoesNotFailTheRange()
    {
        DateTime at = Start.AddDays(1);
        Directory.CreateDirectory(Path.GetDirectoryName(Journal)!);
        File.WriteAllLines(Journal, [Line(1, at), "{\"\\ud800AAAAAAAAAA\":1,\"OccurredAt\":\"2026-03-02T00:00:00Z\"}",
            "{\"OccurredAt\":\"2026-03-02T00:00:00Z\\ud800\"}", Line(2, at)]);
        AssertSame(at, at);
        Assert.Contains(indexed.EnumerateRange(stewardID, at, at), r => r.Sequence == 2);
    }

    [Fact]
    public void StrayCarriageReturnsAndByteOrderMarks_AreTreatedAsByAFullRead()
    {
        DateTime at = Start.AddDays(1);
        Directory.CreateDirectory(Path.GetDirectoryName(Journal)!);
        File.WriteAllText(Journal, "\uFEFF" + Line(1, at) + "\r\n" + Line(2, at) + "\r" + Line(3, at.AddDays(9)) + "\r\n"
            + "\uFEFF" + Line(4, at) + "\r\n\r\r\n" + Line(5, at) + "\r");
        AssertSame(at, at);
        AssertSame(at.AddDays(9), null);
        AssertSame(null, at.AddDays(20));
        Assert.Equal(new long[] { 1, 2, 5 }, indexed.EnumerateRange(stewardID, at, at).Select(r => r.Sequence));
    }

    [Theory]
    [InlineData(0)]        // the first read of the journal
    [InlineData(1)]        // a read that takes in what was appended
    public void AReadErrorPartWay_LeavesNothingWrongBehind(int readsBefore)
    {
        WriteJournal(3_000);
        if (readsBefore > 0)
        {
            AssertSame(Start.AddMinutes(1), null);
            File.AppendAllLines(Journal, Enumerable.Range(0, 2_000).Select(i => Line(9_000 + i, Start.AddDays(30).AddMinutes(i), new string('z', 300))));
        }
        long length = new FileInfo(Journal).Length;
        using (var other = new FileStream(Journal, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            other.Lock(length - 200_000, 1_000);
            Assert.ThrowsAny<IOException>(() => indexed.EnumerateRange(stewardID, Start.AddMinutes(1), null).Count());
            other.Unlock(length - 200_000, 1_000);
        }
        AssertSame(Start.AddMinutes(1), null);
        AssertSame(Start.AddDays(3), Start.AddDays(31));
    }

    [Fact]
    public void ARangeOfTheWholeJournal_IsReadOnce_WithoutTheIndex()
    {
        WriteJournal(3_000);
        AssertSame(Start.AddDays(-9), null);
        AssertSame(null, DateTime.UtcNow.AddYears(5));
        Assert.Equal(0, indexed.RangeBytesRead);
        AssertSame(Start.AddMinutes(1), null); // the first record is outside
        Assert.True(indexed.RangeBytesRead > 0);
    }

    [Fact]
    public void AReplacedJournal_IsIndexedAfresh()
    {
        WriteJournal(1_500);
        AssertSame(Start, Start.AddDays(1));
        long length = new FileInfo(Journal).Length;

        // Longer than before and with other times throughout, as a restored backup could be.
        File.WriteAllLines(Journal, Enumerable.Range(0, 4_000).Select(i => Line(i + 1, Start.AddYears(1).AddMinutes(-i))));
        Assert.True(new FileInfo(Journal).Length > length);
        AssertSame(Start.AddYears(1).AddDays(-1), Start.AddYears(1));
        AssertSame(Start, Start.AddDays(1));

        File.WriteAllLines(Journal, new[] { Line(1, Start) });
        AssertSame(Start.AddDays(-1), Start.AddDays(1));
        File.Delete(Journal);
        AssertSame(Start.AddDays(-1), null);
    }

    [Fact]
    public void AfterItsMaximumAge_TheIndexIsBuiltAgain()
    {
        WriteJournal(1_200);
        DateTime now = Start;
        var index = new JsonlTimeIndex(Journal, line => JsonConvert.DeserializeObject<StewardTokenUsageRecord>(
            System.Text.Encoding.UTF8.GetString(line))!.OccurredAt, () => now);
        index.Find(null, Start);
        long once = index.BytesRead;
        index.Find(null, Start);
        Assert.Equal(once, index.BytesRead);
        now += JsonlTimeIndex.MaxAge;
        index.Find(null, Start);
        Assert.Equal(2 * once, index.BytesRead);
    }

    [Fact]
    public void TheSixHourlyCheck_ReportsAndRepairsADriftedIndex_AndIsSilentOtherwise()
    {
        WriteJournal(1_500);
        DateTime now = Start;
        var reports = new List<string>();
        var index = new JsonlTimeIndex(Journal, line => JsonConvert.DeserializeObject<StewardTokenUsageRecord>(
            System.Text.Encoding.UTF8.GetString(line))!.OccurredAt, () => now, reports.Add);
        index.Find(null, null);
        for (int i = 0; i < 300; i++) // grown in small steps: must come out as one read of the whole
        {
            File.AppendAllText(Journal, Line(2_000 + i, Start.AddDays(20).AddMinutes(i), new string('y', 900)) + "\n");
            if (i % 7 == 0) index.Find(null, null);
        }
        index.Find(null, null);
        now += JsonlTimeIndex.MaxAge;
        var whole = index.Find(null, null);
        Assert.Empty(reports);

        // An edit in the middle that keeps the length: nothing short of reading it all can see this.
        string text = File.ReadAllText(Journal);
        int at = text.IndexOf("\"OccurredAt\":\"2026-03-01", StringComparison.Ordinal);
        File.WriteAllText(Journal, text[..at] + "\"OccurredAt\":\"2024-03-01" + text[(at + 24)..]);
        Assert.Empty(index.Find(null, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        now += JsonlTimeIndex.MaxAge;
        Assert.NotEmpty(index.Find(null, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Single(reports);
        Assert.Equal(whole, index.Find(null, null));
    }

    [Fact]
    public async Task ReadsDuringAppends_NeverMissAFinishedOne()
    {
        WriteJournal(1_200);
        DateTime at = Start.AddDays(60);
        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 60; i++)
                indexed.TryAppend(new StewardTokenUsageRecord { StewardID = stewardID, OccurredAt = at.AddSeconds(i), PromptTokens = 1 });
        });
        int seen = 0;
        while (!writer.IsCompleted)
        {
            int now = indexed.EnumerateRange(stewardID, at, null).Count();
            Assert.True(now >= seen, "a record that was there has gone");
            seen = now;
        }
        await writer;
        Assert.Equal(60, indexed.EnumerateRange(stewardID, at, null).Count());
        AssertSame(at, null);
    }
}
