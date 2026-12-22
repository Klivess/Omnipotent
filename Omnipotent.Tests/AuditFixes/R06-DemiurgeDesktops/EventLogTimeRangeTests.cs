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
