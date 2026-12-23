using System.Collections;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniBlox;
using Omnipotent.Services.OmniBlox.Core;

namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>The overview and the games list copy only what they show, and must show exactly what full copies did.</summary>
    public class OmniBloxSummaryCopyTests
    {
        private static readonly DateTime At = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        private int next;

        /// <summary>A value with every settable property set and two entries in every list, so nothing left out goes unnoticed.</summary>
        private object Fill(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            int n = ++next;
            if (type == typeof(string)) return "text\n\"" + n + "\"";
            if (type == typeof(bool)) return true;
            if (type == typeof(DateTime)) return At.AddMinutes(n);
            if (type.IsEnum) return Enum.GetValues(type).GetValue(0)!;
            if (type.IsPrimitive) return Convert.ChangeType(n, type);
            object made = Activator.CreateInstance(type)!;
            if (made is IDictionary map) map.Add(Fill(type.GetGenericArguments()[0]), Fill(type.GetGenericArguments()[1]));
            else if (made is IList list)
                for (int i = 0; i < 2; i++) list.Add(Fill(type.GetGenericArguments()[0]));
            else
                foreach (var property in type.GetProperties().Where(p => p.CanWrite)) property.SetValue(made, Fill(property.PropertyType));
            return made;
        }

        private void AddGames(StudioHarness h) => h.Ctx.Store.Mutate(s =>
        {
            s.Studio = (StudioState)Fill(typeof(StudioState));
            foreach (var stage in Enum.GetValues<GameStage>())
            {
                var game = (GameDossier)Fill(typeof(GameDossier));
                game.GameId = "g-" + stage;
                game.Stage = stage;
                game.Publish.Reach!.Playable = stage != GameStage.Live;
                s.Games[game.GameId] = game;
            }
            var empty = new GameDossier { GameId = "g-empty" };
            s.Games[empty.GameId] = empty;
        });

        private static string State(StudioHarness h) => h.Ctx.Store.Read(s => JsonConvert.SerializeObject(new { s.Studio, s.Games }));

        private static JObject Json(object view) => JObject.Parse(OmniBloxViews.Serialize(view));

        private static JObject Overview(StudioHarness h) => Json(OmniBloxViews.Overview(h.Ctx, new StudioStatus("idle", null, true, null, null, null)));

        [Fact]
        public void GamesAndOverview_ShowWhatFullCopiesShow_AndLeaveTheStateAlone()
        {
            using var h = new StudioHarness();
            AddGames(h);
            string before = State(h);
            var full = h.Ctx.Store.Read(s => s.Games.Values.OrderByDescending(g => g.CreatedUtc).Select(OmniBloxStore.Clone).ToList());
            string expected = Json(new { Games = full.Select(g => OmniBloxViews.GameSummary(h.Ctx, g)).ToList() })["Games"]!.ToString();

            Assert.Equal(expected, Json(OmniBloxViews.Games(h.Ctx))["Games"]!.ToString());
            var o = Overview(h);
            Assert.Equal(expected, o["Games"]!.ToString());
            Assert.Contains((JArray)o["Attention"]!, a => ((string)a["Title"]!).StartsWith("Nobody can play", StringComparison.Ordinal));
            Assert.Equal(before, State(h));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Overview_IsTheOneWholeCopiesGive(bool requireApproval)
        {
            using var h = new StudioHarness(requireApproval: requireApproval);
            AddGames(h);
            var status = new StudioStatus("idle", null, true, null, null, null);
            Assert.Equal(Json(OmniBloxViews.Overview(h.Ctx, status, wholeCopies: true)).ToString(), Json(OmniBloxViews.Overview(h.Ctx, status)).ToString());
        }

        [Fact]
        public void Overview_KeepsEveryStudioNumber()
        {
            using var h = new StudioHarness();
            AddGames(h);
            var studio = h.Ctx.Store.Read(s => OmniBloxStore.Clone(s.Studio));
            var o = Overview(h);
            void Same(object expected, JToken? shown) => Assert.Equal(JToken.Parse(OmniBloxViews.Serialize(expected)).ToString(), shown!.ToString());

            Same(studio.OwnerTasks.OrderByDescending(t => t.CreatedUtc), o["OwnerTasks"]);
            Same(studio.CreatedExperiences.Count, o["Slots"]!["Created"]);
            Same(studio.GamesLaunched, o["GamesLaunched"]);
            Same(studio.Harvester.Discovered, o["Harvester"]!["Discovered"]);
            Same(studio.Harvester.PriorityQueries, o["Harvester"]!["PriorityQueries"]);
            Same(studio.LabelerUsage, o["Usage"]!["Labeler"]);
            Same(studio.DailyUsage.Values.Single().PromptTokens, o["Usage"]!["Week"]!["PromptTokens"]);
            Same(studio.DailyAgentUsage.Values.Single().PromptTokens, o["Usage"]!["WeekAgents"]!["PromptTokens"]);
            Same(studio.DailyLabelerUsage.Values.Single().PromptTokens, o["Usage"]!["WeekLabeler"]!["PromptTokens"]);
            Same(studio.LabelerReference!.Examples.Count, o["Usage"]!["LabelerReference"]!["Examples"]);
        }

        [Fact]
        public void AChange_ShowsInTheNextList()
        {
            using var h = new StudioHarness();
            AddGames(h);
            OmniBloxViews.Games(h.Ctx);
            h.Ctx.Update("g-Build", g => g.Cycles.Add(new CycleReport { Done = "built the pier", Utc = At.AddDays(1) }));
            var game = Json(OmniBloxViews.Games(h.Ctx))["Games"]!.Single(g => (string)g["GameId"]! == "g-Build");
            Assert.Equal("built the pier", (string)game["LastActivity"]!);
            Assert.Equal(3, h.Game("g-Build").Cycles.Count);
        }

        [Fact]
        public void Clone_IsDetachedAndEqual()
        {
            var game = (GameDossier)Fill(typeof(GameDossier));
            var copy = OmniBloxStore.Clone(game);
            Assert.Equal(JsonConvert.SerializeObject(game), JsonConvert.SerializeObject(copy));
            copy.Cycles[0].Decisions.Clear();
            Assert.Equal(2, game.Cycles[0].Decisions.Count);
        }
    }
}
