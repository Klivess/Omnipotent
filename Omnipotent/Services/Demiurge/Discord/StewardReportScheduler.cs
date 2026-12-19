using System.Globalization;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.Demiurge.Discord
{
    /// <summary>
    /// Twice-daily brief reports (§10.3): morning intentions (veto-able) and an evening results
    /// wrap, per active Steward. A simple background loop checks the clock each minute and fires
    /// each report once per day. Report content is generated from the standing digest + recent
    /// events via the utility model — cheap, and it never wakes the Commander.
    /// </summary>
    public class StewardReportScheduler
    {
        private readonly Demiurge parent;
        private readonly StewardDiscordManager discord;
        private readonly Action<string> log;
        private CancellationTokenSource? cts;

        private const int MorningHourUtc = 8;
        private const int EveningHourUtc = 20;

        // stewardID → date already reported, per slot, so each fires once/day. Kept on disk: held only
        // in memory, a restart inside a report hour posted every channel's report a second time.
        private readonly string statePath;
        private readonly object stateLock = new();
        private readonly ReportMarks marks;

        private sealed class ReportMarks
        {
            public Dictionary<string, string> Morning { get; set; } = new(StringComparer.Ordinal);
            public Dictionary<string, string> Evening { get; set; } = new(StringComparer.Ordinal);
        }

        public StewardReportScheduler(Demiurge parent, StewardDiscordManager discord, Action<string> log, string? statePath = null)
        {
            this.parent = parent;
            this.discord = discord;
            this.log = log ?? (_ => { });
            this.statePath = statePath ?? Path.Combine(
                OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "Discord", "report-schedule.json");
            marks = LoadMarks();
        }

        public void Start()
        {
            cts = new CancellationTokenSource();
            _ = Task.Run(() => LoopAsync(cts.Token));
        }

        public void Stop() => cts?.Cancel();

        private async Task LoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await TickAsync(); }
                catch (Exception ex) { log($"Report scheduler tick failed: {ex.Message}"); }
                try { await Task.Delay(TimeSpan.FromMinutes(1), ct); } catch { break; }
            }
        }

        private async Task TickAsync()
        {
            var now = DateTime.UtcNow;
            var today = DateOnly.FromDateTime(now);

            foreach (var steward in parent.Store.ListStewards())
            {
                if (steward.Status is not (StewardStatus.Active or StewardStatus.Planning) || steward.DiscordChannelID == 0) continue;

                if (now.Hour == MorningHourUtc && TryClaimSlot(steward.StewardID, morning: true, today))
                    await FireReportAsync(steward, morning: true);
                else if (now.Hour == EveningHourUtc && TryClaimSlot(steward.StewardID, morning: false, today))
                    await FireReportAsync(steward, morning: false);
            }
        }

        private async Task FireReportAsync(Steward steward, bool morning)
        {
            var digest = parent.Digests.GetDigest(steward.StewardID);
            string budget = parent.Budget.DescribeState(steward.StewardID);
            var pending = parent.Gates.ListPending(steward.StewardID);

            string kind = morning ? "Morning intentions" : "Evening wrap";
            string body =
                $"**Plan:** {Short(digest.CurrentPlan)}\n" +
                $"**Spend:** {budget}\n" +
                $"**Open threads:** {Short(digest.OpenThreads)}\n" +
                $"**Pending approvals:** {(pending.Count == 0 ? "none" : pending.Count.ToString())}" +
                (morning ? "\n\n_Reply to veto or steer before the day's budget is spent._" : "");

            await discord.PostReportAsync(steward, $"{kind}: {steward.Name}", body);
        }

        /// <summary>
        /// Claims today's morning or evening slot for a Steward: true the first time on a given day,
        /// false after, including after a restart. The claim is saved before the report is posted.
        /// </summary>
        internal bool TryClaimSlot(string stewardID, bool morning, DateOnly today)
        {
            string day = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            lock (stateLock)
            {
                var slot = morning ? marks.Morning : marks.Evening;
                if (slot.TryGetValue(stewardID, out var last) && last == day) return false;
                slot[stewardID] = day;
                SaveMarks();
                return true;
            }
        }

        private ReportMarks LoadMarks()
        {
            if (!File.Exists(statePath)) return new ReportMarks();
            try
            {
                var loaded = JsonConvert.DeserializeObject<ReportMarks>(File.ReadAllText(statePath))
                    ?? throw new InvalidDataException("empty report schedule");
                return new ReportMarks
                {
                    Morning = new Dictionary<string, string>(loaded.Morning ?? new(), StringComparer.Ordinal),
                    Evening = new Dictionary<string, string>(loaded.Evening ?? new(), StringComparer.Ordinal),
                };
            }
            catch (Exception ex)
            {
                // Set the unreadable file aside rather than writing over it, and start afresh: the worst
                // case is one repeated report today.
                string aside = statePath + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                try { File.Move(statePath, aside); } catch { }
                log($"Report schedule could not be read ({ex.Message}); kept it as {Path.GetFileName(aside)}.");
                return new ReportMarks();
            }
        }

        private void SaveMarks()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
                string tmp = statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(marks, Formatting.Indented));
                File.Move(tmp, statePath, overwrite: true);
            }
            catch (Exception ex) { log($"Report schedule save failed: {ex.Message}"); }
        }

        private static string Short(string? s) => string.IsNullOrWhiteSpace(s) ? "(none)" : (s.Length > 500 ? s[..500] + "…" : s);
    }
}
