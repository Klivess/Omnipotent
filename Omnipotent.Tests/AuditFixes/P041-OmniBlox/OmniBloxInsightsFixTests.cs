using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Insights;
using Xunit;

namespace Omnipotent.Tests.AuditFixes.P041_OmniBlox
{
    public class OmniBloxInsightsFixTests
    {
        [Fact]
        public void PlaybookAdd_WhenFull_KeepsTheNewLessonItReportsSaved()
        {
            string dir = Path.Combine(Path.GetTempPath(), "p041-playbook-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new OmniBloxStore(dir);
                var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
                var playbook = new Playbook(store, () => now);
                store.Mutate(s =>
                {
                    for (int i = 0; i < Playbook.MaxLessons; i++)
                        s.Playbook.Add(new PlaybookLesson { LessonId = "l_old" + i, Utc = now.AddDays(-1), Topic = "build", Text = "old lesson " + i, Confidence = 0.9, Tags = new() });
                });

                string id = playbook.Add("build", "a brand new weak lesson about zebras", "", "neutral", 0.05, null, null);

                var ids = store.Read(s => s.Playbook.Select(l => l.LessonId).ToList());
                Assert.Contains(id, ids);
                Assert.Equal(Playbook.MaxLessons, ids.Count);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        [Fact]
        public void Describe_PercentRetentionBelowOne_IsNotScaledUp()
        {
            var game = new GameDossier { GameId = "g1" };
            var day = new DateTime(2026, 12, 1);
            game.Stats.Daily.Add(new DailyMetrics { Date = day, D1Retention = 12.5, D7Retention = 0.6 });
            game.Stats.Daily.Add(new DailyMetrics { Date = day.AddDays(1), D1Retention = 0.8, D7Retention = 0.4 });

            string text = AnalyticsSync.Describe(game);

            Assert.Contains("D1 0.8%", text);
            Assert.Contains("D7 0.6%", text);
            Assert.DoesNotContain("D7 60%", text);
        }

        [Fact]
        public void Describe_FractionRetention_ShowsAsPercent()
        {
            var game = new GameDossier { GameId = "g1" };
            game.Stats.Daily.Add(new DailyMetrics { Date = new DateTime(2026, 12, 1), D1Retention = 0.25, D7Retention = 0.05 });

            string text = AnalyticsSync.Describe(game);

            Assert.Contains("D1 25%", text);
            Assert.Contains("D7 5%", text);
        }
    }
}
