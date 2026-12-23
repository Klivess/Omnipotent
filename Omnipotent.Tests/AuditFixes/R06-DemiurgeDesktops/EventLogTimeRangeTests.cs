using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.AuditFixes.R06_DemiurgeDesktops
{
    /// <summary>I0067: a range read answers as a full read of the log would, without doing one.</summary>
    public sealed class EventLogTimeRangeTests
    {
        private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private readonly string steward = "r06time" + Guid.NewGuid().ToString("N");
        private readonly StewardEventLogStore store = new(_ => { });

        private string LogFile => Directory.GetFiles(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeEventLogDirectory), $"*{steward}*.jsonl", SearchOption.AllDirectories).Single();

        private void Append(DateTime at, string type, string text, int payload = 0) => store.Append(new StewardEvent
        {
            StewardID = steward, Timestamp = at, Type = type, Author = "klives", Text = text,
            PayloadJson = payload == 0 ? null : new string('x', payload),
        });

        /// <summary>What reading every record says.</summary>
        private List<string> FullRead(DateTime from, DateTime to) => File.ReadLines(LogFile).Select(line =>
            {
                try { return JsonConvert.DeserializeObject<StewardEvent>(line); } catch { return null; }
            })
            .Where(e => e != null && e.Timestamp.ToUniversalTime() is var at && at <= to
                && (at >= from || StewardLifecycleEvents.TryReadToStatus(e, out _)))
            .Select(e => e!.Text).ToList();

        [Fact]
        public void EveryRange_MatchesAFullRead_WhateverTheLogHolds()
        {
            var random = new Random(7);
            for (int batch = 0; batch < 4; batch++)
            {
                for (int i = 0; i < 120; i++)
                {
                    // Mostly in order, some written late with an older time.
                    DateTime at = Start.AddDays(batch * 30 + i / 4.0).AddDays(random.Next(10) == 0 ? -random.Next(40) : 0);
                    string text = $"{batch}/{i}";
                    if (random.Next(9) == 0) Append(at, StewardEventTypes.Status, random.Next(2) == 0 ? "Steward paused by Klives " + text : "Steward resumed by Klives " + text);
                    else Append(at, StewardEventTypes.ToolResult, text, random.Next(3) == 0 ? 20_000 : 0);
                }
                File.AppendAllText(LogFile, "{\"Sequence\":1,\"Timesta\n\n");
                File.AppendAllText(LogFile, JsonConvert.SerializeObject(new { Type = StewardEventTypes.ToolCall, Text = "odd order " + batch, Timestamp = Start.AddDays(batch * 30) }) + "\n");

                foreach (var (from, to) in new[] { (0, 400), (-5, -1), (20, 21), (45, 75), (100, 101), (119, 160), (300, 400) })
                    Assert.Equal(FullRead(Start.AddDays(from), Start.AddDays(to)),
                        store.EnumerateForAnalytics(steward, Start.AddDays(from), Start.AddDays(to)).Select(e => e.Text));
            }
            Assert.NotEmpty(store.EnumerateForAnalytics(steward, Start.AddDays(300), Start.AddDays(400)));
            Assert.Equal(new FileInfo(LogFile).Length, store.TimeIndexBytesRead);
        }

        /// <summary>The bounded range read as it was: every line read and parsed.</summary>
        private List<string> FullRange(DateTime? from, DateTime? to) => File.ReadLines(LogFile).Select(line =>
            {
                try { return JsonConvert.DeserializeObject<StewardEvent>(line); } catch { return null; }
            })
            .Where(e => e != null && !(e.Timestamp.ToUniversalTime() < from) && !(e.Timestamp.ToUniversalTime() > to))
            .Select(e => e!.Text).ToList();

        private List<string> Range(DateTime? from, DateTime? to) => store.EnumerateRange(steward, from, to).Select(e => e.Text).ToList();

        [Fact]
        public void EnumerateRange_MatchesAFullRead_WhateverTheLogHolds()
        {
            var random = new Random(11);
            for (int batch = 0; batch < 4; batch++)
            {
                for (int i = 0; i < 120; i++)
                    Append(Start.AddDays(batch * 30 + i / 4.0).AddDays(random.Next(10) == 0 ? -random.Next(40) : 0),
                        random.Next(9) == 0 ? StewardEventTypes.Status : StewardEventTypes.ToolResult, $"{batch}/{i} \u00e9\u2026", random.Next(3) == 0 ? 20_000 : 0);
                // Unreadable time, no time at all (read as now), fields in another order, cut short, blank.
                File.AppendAllText(LogFile, "{\"Sequence\":1,\"Timestamp\":\"not a time\",\"Type\":\"status\",\"Text\":\"bad time\"}\n");
                File.AppendAllText(LogFile, "{\"Type\":\"status\",\"Text\":\"no time " + batch + "\"}\r\n\r\n");
                File.AppendAllText(LogFile, JsonConvert.SerializeObject(new { Type = "status", Text = "odd order " + new string('y', 3000), Timestamp = Start.AddDays(batch * 30) }) + "\n");
                File.AppendAllText(LogFile, "{\"Sequence\":1,\"Timestamp\":\"2026-01-21T00:00:00Z\",\"Type\":\"status\",\"Te");

                foreach (var (from, to) in new (int?, int?)[] { (null, null), (0, 40_000), (-5, -1), (20, 21), (45, 75), (75, 45), (100, null), (null, 50), (300, 40_000) })
                {
                    DateTime? first = from is { } f ? Start.AddDays(f) : null, last = to is { } t ? Start.AddDays(t) : null;
                    Assert.Equal(FullRange(first, last), Range(first, last));
                }
                DateTime exact = Start.AddDays(batch * 30 + 5);
                Assert.Equal(FullRange(exact, exact), Range(exact, exact));
            }
        }

        [Fact]
        public void EnumerateRange_ReadsTheRange_AndWhatIsAppendedWhileItIsRead()
        {
            for (int i = 0; i < 400; i++) Append(Start.AddDays(i), StewardEventTypes.ToolResult, "e" + i, 20_000);
            DateTime from = Start.AddDays(395);
            var seen = new List<string>();
            foreach (var evt in store.EnumerateRange(steward, from, null))
            {
                if (seen.Count == 0)
                {
                    Append(from.AddDays(9), StewardEventTypes.ToolResult, "during");
                    Append(from.AddDays(-9), StewardEventTypes.ToolResult, "during, older");
                }
                seen.Add(evt.Text);
            }
            Assert.Equal(new[] { "e395", "e396", "e397", "e398", "e399", "during" }, seen);
            Assert.True(store.AnalyticsBytesRead < 600_000, $"read {store.AnalyticsBytesRead}");
            Assert.Equal(seen, Range(from, null));
        }

        [Fact]
        public async Task EnumerateRange_BesideAppends_LosesAndRepeatsNothing()
        {
            var writer = Task.Run(() => { for (int i = 0; i < 300; i++) Append(Start.AddMinutes(i), StewardEventTypes.ToolResult, "e" + i, 5_000); });
            while (!writer.IsCompleted)
            {
                var read = store.EnumerateRange(steward, Start, null).Select(e => e.Sequence).ToList();
                Assert.Equal(read.Distinct().Order(), read);
            }
            await writer;
            Assert.Equal(Enumerable.Range(0, 300).Select(i => "e" + i), Range(Start, null));
        }

        [Fact]
        public void ALogChangedFromOutside_IsReadAsItIsNow()
        {
            for (int i = 0; i < 60; i++) Append(Start.AddDays(i), StewardEventTypes.ToolResult, "e" + i, 10_000);
            DateTime from = Start.AddDays(10), to = Start.AddDays(20);
            Assert.Equal(11, Range(from, to).Count);

            // Same length: one record's time is changed.
            string text = File.ReadAllText(LogFile);
            File.WriteAllText(LogFile, text.Replace("2026-01-15T", "2026-03-30T"));
            Assert.Equal(10, Range(from, to).Count);

            // Longer: records put in front, so every later one has moved.
            var extra = Enumerable.Range(0, 5).Select(i => JsonConvert.SerializeObject(new StewardEvent
                { StewardID = steward, Timestamp = from.AddHours(i), Type = "status", Text = "restored " + i }) + "\n");
            File.WriteAllText(LogFile, string.Concat(extra) + text);
            Assert.Equal(FullRange(from, to), Range(from, to));
            Assert.Equal(16, Range(from, to).Count);
        }

        [Fact]
        public void ReadWakes_FindsWhatParsingEveryLineFinds()
        {
            string[] wakes = ["0123abcd", "wake \"q\" \\ \u00e9"];
            for (int i = 0; i < 40; i++)
                store.Append(new StewardEvent
                {
                    StewardID = steward, WakeID = i % 4 == 0 ? wakes[0] : i % 4 == 1 ? wakes[1] : i % 4 == 2 ? "other" : null,
                    Type = StewardEventTypes.ToolCall, Text = "names \"0123abcd\" " + i, PayloadJson = "\"0123abcd\"",
                });
            File.AppendAllText(LogFile, "{\"WakeID\":\"0123abcd\",\"Te");
            var wanted = wakes.ToHashSet(StringComparer.Ordinal);
            var expected = store.EnumerateRange(steward, null, null).Where(e => e.WakeID != null && wanted.Contains(e.WakeID)).Select(e => e.Sequence).ToList();
            Assert.Equal(20, expected.Count);
            Assert.Equal(expected, store.ReadWakes(steward, wanted).Select(e => e.Sequence));
            Assert.Empty(store.ReadWakes("missing" + steward, wanted));
        }

        [Fact]
        public void ALaterRead_CostsTheRangeAndWhatWasAppended_NotTheHistory()
        {
            for (int i = 0; i < 400; i++) Append(Start.AddDays(i), StewardEventTypes.ToolResult, "e" + i, 20_000);
            DateTime from = Start.AddDays(395);
            Assert.Equal(5, store.EnumerateForAnalytics(steward, from, from.AddDays(30)).Count());

            long indexed = store.TimeIndexBytesRead, read = store.AnalyticsBytesRead, length = new FileInfo(LogFile).Length;
            Assert.True(length > 7_000_000);
            Assert.True(read < 600_000, $"read {read}");

            Append(from.AddDays(6), StewardEventTypes.ToolResult, "new");
            Assert.Equal(6, store.EnumerateForAnalytics(steward, from, from.AddDays(30)).Count());
            Assert.Equal(new FileInfo(LogFile).Length - length, store.TimeIndexBytesRead - indexed);
            Assert.True(store.AnalyticsBytesRead - read < 600_000);
        }

        [Fact]
        public void AnEditNothingElseNotices_IsSeenOnceTheIndexIsSixHoursOld()
        {
            DateTime now = DateTime.UtcNow;
            store.UtcNow = () => now;
            for (int i = 0; i < 20; i++) Append(Start.AddDays(i), StewardEventTypes.ToolResult, "e" + i);
            DateTime moved = Start.AddYears(1);
            Assert.Empty(Range(moved.AddDays(-1), moved.AddDays(30)));

            // A record's time changed at the same length, and an append before anyone reads again.
            string text = File.ReadAllText(LogFile), day = Start.AddDays(5).ToString("yyyy-MM-dd");
            Assert.Contains(day + "T", text);
            File.WriteAllText(LogFile, text.Replace(day + "T", Start.AddDays(5).AddYears(1).ToString("yyyy-MM-dd") + "T"));
            Append(Start.AddDays(25), StewardEventTypes.ToolResult, "later");

            now += JsonlTimeIndex.MaxAge;
            Assert.Single(Range(moved.AddDays(-1), moved.AddDays(30)));
            long indexed = store.TimeIndexBytesRead;
            Range(moved.AddDays(-1), moved.AddDays(30));
            Assert.Equal(indexed, store.TimeIndexBytesRead); // once, not on every read
        }

        [Fact]
        public void ACarriageReturnOnItsOwn_EndsARecordAsInAFullRead()
        {
            string One(int i) => JsonConvert.SerializeObject(new StewardEvent
                { StewardID = steward, Sequence = i, Timestamp = Start.AddDays(i), Type = StewardEventTypes.ToolResult, Text = "e" + i, WakeID = "w" + i });
            Append(Start, StewardEventTypes.ToolResult, "first");
            File.AppendAllText(LogFile, One(1) + "\r" + One(2) + "\r\n\r" + One(3) + "\n");
            Assert.Equal(FullRange(Start, Start.AddDays(9)), Range(Start, Start.AddDays(9)));
            Assert.Equal(4, Range(Start, Start.AddDays(9)).Count);
            Assert.Equal(new[] { "e2" }, store.ReadWakes(steward, new HashSet<string> { "w2" }).Select(e => e.Text));
        }

        [Fact]
        public void AReplacedShorterLog_IsIndexedAgain()
        {
            for (int i = 0; i < 20; i++) Append(Start.AddDays(i), StewardEventTypes.ToolResult, "e" + i);
            Assert.Equal(20, store.EnumerateForAnalytics(steward, Start, Start.AddDays(30)).Count());
            string[] lines = File.ReadAllLines(LogFile);
            File.WriteAllLines(LogFile, lines.Take(3));
            Assert.Equal(new[] { "e0", "e1", "e2" }, store.EnumerateForAnalytics(steward, Start, Start.AddDays(30)).Select(e => e.Text));
        }
    }
}
