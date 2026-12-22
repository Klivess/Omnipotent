using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Ml;
using Omnipotent.Services.OmniscienceV3.Ml.Classification;
using Omnipotent.Services.OmniscienceV3.Ml.Vectors;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Services.OmniscienceV3.Modules.Insights
{
    /// <summary>Something that sets a person apart from most people. <c>z</c>: how far from the average, in standard deviations.</summary>
    [Api.ApiContract]
    public sealed record PersonTraitDto(string Trait, string Text, double Z);

    /// <summary>A trait two people share: both are far from the average, in the same direction.</summary>
    [Api.ApiContract]
    public sealed record SharedTraitDto(string Trait, string Text, double Mine, double Theirs);

    /// <summary>
    /// Someone similar, and why: <c>similarity</c> is the weighted sum of four cosines (what they write about, how their
    /// messages read, how they write, and when), each given separately, with the traits and the places they share.
    /// </summary>
    [Api.ApiContract]
    public sealed record SimilarPersonDto(string PersonId, string? Name, double Similarity, double Content, double Tone, double Style, double Rhythm, IReadOnlyList<SharedTraitDto> Shared,
        IReadOnlyList<string> SharedPlaces, long Messages, string? CommunityId);

    /// <summary><c>note</c> says why there is nothing to compare (too few messages), otherwise it is null.</summary>
    [Api.ApiContract]
    public sealed record SimilarPeopleDto(string PersonId, string? Name, long Messages, long? AsOfMs, IReadOnlyList<PersonTraitDto> Traits, IReadOnlyList<SimilarPersonDto> People, string? Note);

    /// <summary>
    /// One person on the map. Everything after <c>messages</c> is optional (an older server sends none of it):
    /// <c>hood</c> the neighbourhood they sit in; <c>near</c> the five people most like them, as indexes into the points;
    /// <c>traitIndex</c>/<c>traitZ</c> what sets them apart (indexes into the trait keys, and how far from most people in
    /// standard deviations, only where that is half a deviation or more); <c>places</c> their main servers as indexes into
    /// the places; <c>mood</c> their last 90 days from -1 (all negative) to 1 (all positive); <c>closeness</c> and
    /// <c>trend</c> their relationship with Klives; <c>prevX</c>/<c>prevY</c> where they were the night before;
    /// <c>laidOut</c> false for someone placed beside the people they resemble rather than laid out with the rest.
    /// </summary>
    [Api.ApiContract]
    public sealed record MapPointDto(string PersonId, string? Name, double X, double Y, string? CommunityId, long Messages,
        string? Hood = null, IReadOnlyList<int>? Near = null, IReadOnlyList<int>? TraitIndex = null, IReadOnlyList<double>? TraitZ = null, IReadOnlyList<int>? Places = null,
        IReadOnlyList<string>? Platforms = null, string? Tier = null, bool? Pinned = null, bool? IsSelf = null, long? LastSeenMs = null, long? Msgs30 = null, long? Msgs90 = null,
        double? Mood = null, double? Closeness = null, string? Trend = null, string? BridgeTo = null, double? OutsideShare = null, double? PrevX = null, double? PrevY = null,
        bool? LaidOut = null);

    /// <summary>A circle (a community found in who talks to whom) as the map names it: by its best-connected members, and
    /// by the server most of them write in when at least half of them do. <c>onMap</c>: how many of them are on the map.</summary>
    [Api.ApiContract]
    public sealed record MapCircleDto(string CommunityId, string Label, string? Place, string? PlaceId, int Size, int OnMap);

    /// <summary>A neighbourhood: a region of the map where people resemble each other, captioned by what sets them apart
    /// (<c>traits</c>, strongest first; empty when they are much like most people). <c>x</c>/<c>y</c>: its centre.</summary>
    [Api.ApiContract]
    public sealed record MapHoodDto(string HoodId, string Label, IReadOnlyList<string> Traits, int Size, double X, double Y);

    /// <summary>A trait the map can colour by. <c>group</c>: style, rhythm or tone. <c>high</c>/<c>low</c>: how someone far
    /// above or far below most people reads.</summary>
    [Api.ApiContract]
    public sealed record MapTraitKeyDto(string Trait, string Group, string High, string Low);

    [Api.ApiContract]
    public sealed record MapPlaceDto(string GuildId, string? Name);

    /// <summary>The social world on a plane: people who are alike are near each other. Positions keep their place from night
    /// to night. <c>unplaced</c>: people with some messages but fewer than <c>minMessages</c> in a year, who are not on it.
    /// <c>prevDay</c>: the night the points' <c>prevX</c>/<c>prevY</c> come from.</summary>
    [Api.ApiContract]
    public sealed record PeopleMapDto(IReadOnlyList<MapPointDto> Points, long? AsOfMs, int People, IReadOnlyList<MapCircleDto>? Circles = null, IReadOnlyList<MapHoodDto>? Hoods = null,
        IReadOnlyList<MapTraitKeyDto>? TraitKeys = null, IReadOnlyList<MapPlaceDto>? Places = null, int? Unplaced = null, int? MinMessages = null, int? HistoryDays = null,
        string? PrevDay = null);

    /// <summary>A tie between two people on the map, from the relationship tables: <c>closeness</c> as on a relationship,
    /// <c>trend</c> new, closer, steady, drifting or quiet.</summary>
    [Api.ApiContract]
    public sealed record MapTieDto(string A, string B, int Interactions, int Recent, double Closeness, string Trend, double Tension);

    /// <summary>Each person's strongest ties among the people on the map (a tie is kept when it is among the strongest of
    /// either side).</summary>
    [Api.ApiContract]
    public sealed record MapTiesDto(IReadOnlyList<MapTieDto> Ties, long? AsOfMs);

    /// <summary>How much one person on the map is like the chosen one: overall, and by what they write about, how their
    /// messages read, how they write and when (cosines, 1 = the same).</summary>
    [Api.ApiContract]
    public sealed record MapLikenessDto(string PersonId, double Overall, double Content, double Tone, double Style, double Rhythm);

    [Api.ApiContract]
    public sealed record MapResemblanceDto(string PersonId, string? Name, IReadOnlyList<MapLikenessDto> People);

    /// <summary>Where one person was on each of the nights (null where they were not on the map that night).</summary>
    [Api.ApiContract]
    public sealed record MapTrackDto(string PersonId, IReadOnlyList<double?> X, IReadOnlyList<double?> Y);

    /// <summary>The map's past nights, oldest first, in the same frame as today's map.</summary>
    [Api.ApiContract]
    public sealed record MapHistoryDto(IReadOnlyList<string> Days, IReadOnlyList<MapTrackDto> People);

    public sealed partial class InsightsModule
    {
        public const string PeopleKind = "people";
        /// <summary>The model name of the person vectors in the vector store.</summary>
        public const string PeopleModel = "people-v1";

        private const double ContentWeight = 0.35, ToneWeight = 0.25, StyleWeight = 0.2, RhythmWeight = 0.2;

        private static readonly Migration PeopleMigration = new(ModuleId, 4, "similar people and their map", """
CREATE TABLE ins_people(
  person_id TEXT PRIMARY KEY,
  messages INTEGER NOT NULL,
  traits_json TEXT NOT NULL,
  places_json TEXT NOT NULL,
  x REAL,
  y REAL,
  mapped INTEGER NOT NULL DEFAULT 0,
  computed_at_ms INTEGER NOT NULL
);
INSERT INTO ins_state(name, value) VALUES('people_content_dims', 0);
INSERT INTO ins_state(name, value) VALUES('people_tone_dims', 0);
INSERT INTO ins_state(name, value) VALUES('people_style_dims', 0);
""");

        /// <summary>The map's neighbourhoods, each person's five look-alikes, and where everyone was night by night (the
        /// track starts with the map as it is, so movement shows after the next build rather than the one after).</summary>
        private static readonly Migration MapMigration = new(ModuleId, 5, "the map's neighbourhoods, look-alikes and history", """
ALTER TABLE ins_people ADD COLUMN hood TEXT;
ALTER TABLE ins_people ADD COLUMN near_json TEXT;
CREATE TABLE ins_hoods(
  hood_id TEXT PRIMARY KEY,
  size INTEGER NOT NULL,
  cx REAL NOT NULL,
  cy REAL NOT NULL,
  traits_json TEXT NOT NULL,
  computed_at_ms INTEGER NOT NULL
);
CREATE TABLE ins_people_track(
  person_id TEXT NOT NULL,
  day TEXT NOT NULL,
  x REAL NOT NULL,
  y REAL NOT NULL,
  PRIMARY KEY(person_id, day)
) WITHOUT ROWID;
CREATE INDEX ix_ins_people_track_day ON ins_people_track(day);
INSERT INTO ins_people_track(person_id, day, x, y) SELECT person_id, strftime('%Y-%m-%d', computed_at_ms / 1000, 'unixepoch'), x, y FROM ins_people WHERE x IS NOT NULL;
INSERT INTO ins_state(name, value) VALUES('hood_seq', 0);
INSERT INTO ins_state(name, value) VALUES('people_unplaced', 0);
""");

        /// <summary>The readings that describe how someone's messages come across (not what language, not about whom).</summary>
        private static readonly IReadOnlyList<(string Task, string Label, string Title)> ToneDims = ClassificationTasks.All
            .Where(t => t.Id != ClassificationTasks.Language.Id && t.Id != ClassificationTasks.AboutKlives.Id && t.Id != ClassificationTasks.Distress.Id)
            .SelectMany(t => t.Labels.Select(l => (t.Id, l.Id, t.Title))).ToList();

        /// <summary>How someone writes, as plain ratios. Each has a name for being far above and far below most people.</summary>
        private static readonly (string Id, string High, string Low)[] StyleTraits =
        {
            ("words_per_message", "long messages", "short messages"),
            ("chars_per_word", "long words", "short words"),
            ("reply_share", "many replies", "few replies"),
            ("attachment_share", "many pictures and files", "few pictures or files"),
            ("link_share", "many links", "few links"),
            ("edit_share", "many edits", "few edits"),
            ("delete_share", "many deletions", "few deletions"),
            ("dm_share", "mostly direct chats", "hardly any direct chats"),
            ("group_share", "mostly group chats", "hardly any group chats"),
            ("reactions_per_message", "many reactions", "few reactions"),
            ("mentions_per_message", "many mentions", "few mentions"),
            ("messages_per_active_day", "long bursts", "a few messages at a time"),
            ("active_day_share", "there most days", "there now and then"),
        };

        private static readonly (string Id, string High, string Low, int FromHour, int ToHour)[] RhythmTraits =
        {
            ("night_share", "up at night", "never up at night", 0, 5),
            ("morning_share", "mornings", "rarely mornings", 5, 11),
            ("evening_share", "evenings", "rarely evenings", 18, 24),
        };

        private static string TraitText(string trait, double z)
        {
            foreach (var t in StyleTraits)
                if (t.Id == trait) return z >= 0 ? t.High : t.Low;
            foreach (var t in RhythmTraits)
                if (t.Id == trait) return z >= 0 ? t.High : t.Low;
            if (trait.StartsWith("tone:", StringComparison.Ordinal))
            {
                string[] parts = trait.Split(':');
                var dim = ToneDims.FirstOrDefault(d => d.Task == parts[1] && d.Label == parts[2]);
                string label = parts[2].Replace('_', ' '), title = (dim.Title ?? parts[1]).ToLowerInvariant();
                return (z >= 0 ? "often " : "rarely ") + label + " (" + title + ")";
            }
            return trait;
        }

        /// <summary>Every trait a person is measured on, in a fixed order (the map refers to them by position).</summary>
        internal static IReadOnlyList<MapTraitKeyDto> TraitKeys { get; } = StyleTraits.Select(t => new MapTraitKeyDto(t.Id, "style", t.High, t.Low))
            .Concat(RhythmTraits.Select(t => new MapTraitKeyDto(t.Id, "rhythm", t.High, t.Low)))
            .Concat(ToneDims.Select(d => "tone:" + d.Task + ":" + d.Label).Select(id => new MapTraitKeyDto(id, "tone", TraitText(id, 1), TraitText(id, -1))))
            .ToList();

        private static readonly Dictionary<string, int> TraitIndexOf = TraitKeys.Select((t, i) => (t.Trait, i)).ToDictionary(x => x.Trait, x => x.i, StringComparer.Ordinal);

        /// <summary>How many neighbourhoods a map of this many people may have, at least and at most (none below eight people).</summary>
        private static (int Min, int Max) HoodRange(int people) => people < 8 ? (0, 0) : people < 30 ? (2, 4) : (3, 12);

        /// <summary>A neighbourhood's caption: the two traits that set it apart most, or that it is much like most people.</summary>
        private static string HoodLabel(IReadOnlyList<string> traits) => traits.Count == 0 ? "Much like most people" : string.Join(" · ", traits.Take(2));

        private sealed class PersonFeatures
        {
            public required string Person { get; init; }
            public long Messages;
            public float[]? Content;
            public double[] Tone = Array.Empty<double>();
            public double[] Style = Array.Empty<double>();
            public double[] Hours = new double[24];
            public double[] Rhythm = Array.Empty<double>();
            public Dictionary<string, long> Guilds = new(StringComparer.Ordinal);
            public Dictionary<string, double> Traits = new(StringComparer.Ordinal);
            public float[] Vector = Array.Empty<float>();
        }

        /// <summary>Standardises each column across the rows (z-scores; a column nobody varies in becomes zero).</summary>
        private static void Standardise(IReadOnlyList<double[]> rows)
        {
            if (rows.Count == 0) return;
            int d = rows[0].Length;
            for (int j = 0; j < d; j++)
            {
                double mean = rows.Average(r => r[j]);
                double sd = Math.Sqrt(rows.Sum(r => (r[j] - mean) * (r[j] - mean)) / rows.Count);
                foreach (var r in rows) r[j] = sd < 1e-9 || rows.Count < 3 ? 0 : (r[j] - mean) / sd;
            }
        }

        private static void AppendBlock(List<float> into, IReadOnlyList<double> block, double weight)
        {
            double norm = Math.Sqrt(block.Sum(v => v * v));
            double scale = norm < 1e-12 ? 0 : Math.Sqrt(weight) / norm;
            foreach (double v in block) into.Add((float)(v * scale));
        }

        private async Task<string?> BuildPeopleAsync(JobContext job)
        {
            var ct = job.Cancellation;
            if (!HasTable("rollup_person_day")) return Json(new { skipped = "this build has no rollups" });
            long now = Context.Clock.NowMs;
            int min = Context.Settings.Get("insights.people.min_messages", 50), maxMap = Context.Settings.Get("insights.map.max_people", 2000);
            var today = Zones.LocalDate(now, Context.Settings.KlivesZone);
            string to = Day(today), from = Day(today.AddDays(-364));

            // ── who: enough messages in a year, still there, an adult, and not switched off ──
            List<(string Person, long N)> candidates;
            int? labelset;
            using (var intel = Context.Stores.Intel.OpenRead())
            {
                candidates = intel.Query(null, "SELECT person_id, SUM(authored) FROM rollup_person_day WHERE day >= $a AND day <= $b GROUP BY person_id HAVING SUM(authored) >= $m",
                    r => (r.GetString(0), r.GetInt64(1)), ("$a", from), ("$b", to), ("$m", min));
                labelset = ClassificationReader.ActiveLabelset(intel);
            }
            var off = Storage.AnalysisOff.Load(Context.Stores);
            HashSet<string> alive;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                alive = corpus.Query(null, "SELECT person_id FROM persons", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
            candidates = candidates.Where(c => alive.Contains(c.Person) && !off.Person(c.Person) && !Restricted(c.Person, now))
                .OrderByDescending(c => c.N).ThenBy(c => c.Person, StringComparer.Ordinal).Take(20_000).ToList();

            // ── what is known of each ──
            string? encoder = Context.Encoder?.ModelVersion;
            var people = new List<PersonFeatures>(candidates.Count);
            foreach (var (person, _) in candidates)
            {
                ct.ThrowIfCancellationRequested();
                List<PersonDayRow> days;
                using (var intel = Context.Stores.Intel.OpenRead()) days = RollupReader.PersonDays(intel, person, from, to);
                long msgs = days.Sum(d => (long)d.Msgs), authored = Math.Max(1, days.Sum(d => (long)d.Authored)), words = days.Sum(d => d.Words), chars = days.Sum(d => d.Chars);
                var f = new PersonFeatures { Person = person, Messages = msgs };
                double m = Math.Max(1, msgs);
                int activeDays = days.Count(d => d.Msgs > 0);
                f.Style = new[]
                {
                    words / (double)authored, chars / (double)Math.Max(1, words), days.Sum(d => d.Replies) / m, days.Sum(d => d.WithAttachments) / m, days.Sum(d => d.WithLinks) / m,
                    days.Sum(d => d.Edited) / m, days.Sum(d => d.Deleted) / m, days.Sum(d => d.DmMsgs) / m, days.Sum(d => d.GroupMsgs) / m, days.Sum(d => d.ReactionsGiven) / m,
                    days.Sum(d => d.MentionsMade) / m, Math.Log(1 + msgs / (double)Math.Max(1, activeDays)), activeDays / 365.0,
                };
                foreach (var d in days)
                {
                    for (int h = 0; h < 24; h++) f.Hours[h] += d.Hours[h];
                    foreach (var (g, n) in d.Guilds) f.Guilds[g] = f.Guilds.GetValueOrDefault(g) + n;
                }
                var labels = RollupReader.SumLabels(days.Select(d => (d.Labels, d.Labelset)), labelset);
                f.Tone = ToneDims.Select(dim => labels.TryGetValue(dim.Task, out var t) && t.Values.Sum() > 0 ? t.GetValueOrDefault(dim.Label) / (double)t.Values.Sum() : 0).ToArray();
                if (encoder != null && Context.Vectors != null)
                {
                    List<string> ids;
                    using (var corpus = Context.Stores.Corpus.OpenRead())
                        ids = RollupModule.IdentitiesOf(corpus, person).SelectMany(i => corpus.Query(null,
                            "SELECT message_id FROM messages WHERE author_identity_id=$i AND deleted_at_ms IS NULL ORDER BY sent_at_ms DESC LIMIT 200", r => r.GetString(0), ("$i", i))).ToList();
                    var vectors = Context.Vectors.Get(VectorSpaces.Message, encoder, ids).Values.Select(v => v.Vector).Where(v => v.Length > 0).ToList();
                    if (vectors.Count > 0) f.Content = VectorMath.Normalized(VectorMath.Centroid(vectors, vectors[0].Length));
                }
                people.Add(f);
            }

            // ── features, normalised across everyone, then one vector per person ──
            int contentDims = people.Select(p => p.Content?.Length ?? 0).DefaultIfEmpty(0).Max();
            Standardise(people.Select(p => p.Tone).ToList());
            Standardise(people.Select(p => p.Style).ToList());
            foreach (var p in people)
            {
                double total = p.Hours.Sum();
                p.Rhythm = RhythmTraits.Select(t => total <= 0 ? 0 : p.Hours.Skip(t.FromHour).Take(t.ToHour - t.FromHour).Sum() / total).ToArray();
            }
            Standardise(people.Select(p => p.Rhythm).ToList());
            foreach (var p in people)
            {
                for (int i = 0; i < StyleTraits.Length; i++) p.Traits[StyleTraits[i].Id] = p.Style[i];
                for (int i = 0; i < RhythmTraits.Length; i++) p.Traits[RhythmTraits[i].Id] = p.Rhythm[i];
                for (int i = 0; i < ToneDims.Count; i++) p.Traits["tone:" + ToneDims[i].Task + ":" + ToneDims[i].Label] = p.Tone[i];
                var v = new List<float>(contentDims + ToneDims.Count + StyleTraits.Length + 24);
                AppendBlock(v, p.Content is { } c && c.Length == contentDims ? c.Select(x => (double)x).ToArray() : new double[contentDims], ContentWeight);
                AppendBlock(v, p.Tone, ToneWeight);
                AppendBlock(v, p.Style, StyleWeight);
                // When they write: the square root of the hour distribution, so that two people's dot product is how much their days overlap.
                double hours = p.Hours.Sum();
                AppendBlock(v, p.Hours.Select(h => hours <= 0 ? 0 : Math.Sqrt(h / hours)).ToArray(), RhythmWeight);
                p.Vector = VectorMath.Normalized(v.ToArray());
            }

            if (Context.Vectors != null && people.Count > 0)
                await Context.Vectors.UpsertAsync(VectorSpaces.Person, PeopleModel, people.Select(p => new VectorItem(p.Person, p.Vector, 1)).ToList(), ct).ConfigureAwait(false);

            // ── the map: the most active people are laid out, turned to face the way last night's map did; the rest are put near who they resemble ──
            var mapped = people.Take(maxMap).ToList();
            var position = new Dictionary<string, (double X, double Y)>(StringComparer.Ordinal);
            var near = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            Dictionary<string, string> previousHood;
            using (var intel = Context.Stores.Intel.OpenRead())
                previousHood = intel.Query(null, "SELECT person_id, hood FROM ins_people WHERE hood IS NOT NULL", r => (r.GetString(0), r.GetString(1)))
                    .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
            if (mapped.Count > 0)
            {
                Dictionary<string, (double X, double Y)> before;
                using (var intel = Context.Stores.Intel.OpenRead())
                    before = intel.Query(null, "SELECT person_id, x, y FROM ins_people WHERE x IS NOT NULL", r => (r.GetString(0), (r.GetDouble(1), r.GetDouble(2))))
                        .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
                var common = mapped.Select((p, i) => (p.Person, Index: i)).Where(x => before.ContainsKey(x.Person)).ToList();
                // When most of tonight's people were on last night's map, tonight's starts from it (a newcomer starts beside
                // whoever they resemble most), so the map changes only as much as the people did.
                List<(double X, double Y)>? start = null;
                if (common.Count >= 3 && common.Count * 2 >= mapped.Count)
                {
                    start = new List<(double X, double Y)>(mapped.Count);
                    for (int i = 0; i < mapped.Count; i++)
                    {
                        if (before.TryGetValue(mapped[i].Person, out var known)) { start.Add(known); continue; }
                        var like = common.OrderByDescending(x => VectorMath.Dot(mapped[i].Vector, mapped[x.Index].Vector)).ThenBy(x => x.Person, StringComparer.Ordinal).First();
                        double angle = i * 2.399963;
                        start.Add((before[like.Person].X + 0.01 * Math.Cos(angle), before[like.Person].Y + 0.01 * Math.Sin(angle)));
                    }
                }
                var layout = Layout2D.Tsne(mapped.Select(p => p.Vector).ToList(), start: start);
                Func<double, double, (double X, double Y)> place;
                if (common.Count >= 3)
                    place = Layout2D.Procrustes(common.Select(x => (layout[x.Index][0], layout[x.Index][1])).ToList(), common.Select(x => before[x.Person]).ToList());
                else place = (x, y) => (x, y); // the first map: as the layout made it (it is fitted to a unit circle when served)
                for (int i = 0; i < mapped.Count; i++) position[mapped[i].Person] = place(layout[i][0], layout[i][1]);
                foreach (var p in people.Skip(maxMap))
                {
                    var nearest = mapped.Select(q => (q.Person, Score: VectorMath.Dot(p.Vector, q.Vector))).OrderByDescending(x => x.Score).ThenBy(x => x.Person, StringComparer.Ordinal).Take(5).ToList();
                    double weight = nearest.Sum(x => Math.Max(0.01, x.Score));
                    position[p.Person] = (nearest.Sum(x => position[x.Person].X * Math.Max(0.01, x.Score)) / weight, nearest.Sum(x => position[x.Person].Y * Math.Max(0.01, x.Score)) / weight);
                    near[p.Person] = nearest.Select(x => x.Person).ToList();
                }

                // The five each one is most like, by the whole vector: the plane bends distances, these do not.
                var nearOf = new List<string>[mapped.Count];
                Parallel.For(0, mapped.Count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, i =>
                {
                    var best = new List<(double Score, string Person)>(6);
                    for (int j = 0; j < mapped.Count; j++)
                    {
                        if (j == i) continue;
                        double s = VectorMath.Dot(mapped[i].Vector, mapped[j].Vector);
                        if (best.Count == 5 && (s < best[4].Score || (s == best[4].Score && string.CompareOrdinal(mapped[j].Person, best[4].Person) > 0))) continue;
                        int at = best.FindIndex(b => s > b.Score || (s == b.Score && string.CompareOrdinal(mapped[j].Person, b.Person) < 0));
                        best.Insert(at < 0 ? best.Count : at, (s, mapped[j].Person));
                        if (best.Count > 5) best.RemoveAt(5);
                    }
                    nearOf[i] = best.Select(b => b.Person).ToList();
                });
                for (int i = 0; i < mapped.Count; i++) near[mapped[i].Person] = nearOf[i];
            }

            // ── neighbourhoods: where the map crowds, found on the people it laid out; the rest join the nearest one ──
            var hoodGroups = new List<List<string>>();
            var hoodCentres = new List<(double X, double Y)>();
            var (minHoods, maxHoods) = HoodRange(mapped.Count);
            if (maxHoods > 0)
            {
                var (of, centres) = Layout2D.Regions(mapped.Select(p => position[p.Person]).ToList(), minHoods, maxHoods);
                hoodCentres.AddRange(centres);
                hoodGroups.AddRange(centres.Select(_ => new List<string>()));
                for (int i = 0; i < mapped.Count; i++) hoodGroups[of[i]].Add(mapped[i].Person);
                foreach (var p in people.Skip(maxMap))
                {
                    var at = position[p.Person];
                    int best = 0;
                    for (int c = 1; c < centres.Length; c++)
                        if (Math.Pow(at.X - centres[c].X, 2) + Math.Pow(at.Y - centres[c].Y, 2) < Math.Pow(at.X - centres[best].X, 2) + Math.Pow(at.Y - centres[best].Y, 2)) best = c;
                    hoodGroups[best].Add(p.Person);
                }
            }
            var byPerson = people.ToDictionary(p => p.Person, StringComparer.Ordinal);
            // What sets a neighbourhood apart: the traits its people lean to together, furthest from most people first.
            var hoodTraits = hoodGroups.Select(g => TraitKeys.Select(k => (k.Trait, Z: g.Average(p => byPerson[p].Traits.GetValueOrDefault(k.Trait))))
                .Where(x => Math.Abs(x.Z) >= 0.4).OrderByDescending(x => Math.Abs(x.Z)).ThenBy(x => x.Trait, StringComparer.Ordinal).Take(3)
                .Select(x => new { trait = x.Trait, z = Math.Round(x.Z, 2) }).ToList()).ToList();

            // Who has written, but too little to be compared: the map says how many are missing from it.
            long unplaced;
            using (var intel = Context.Stores.Intel.OpenRead())
                unplaced = intel.Scalar<long>(null, "SELECT COUNT(*) FROM (SELECT person_id FROM rollup_person_day WHERE day >= $a AND day <= $b GROUP BY person_id HAVING SUM(authored) > 0 AND SUM(authored) < $m)",
                    ("$a", from), ("$b", to), ("$m", min));
            int historyDays = Context.Settings.Get("insights.map.history_days", 90);
            string cut = Day(today.AddDays(-historyDays));

            var mappedIds = mapped.Select(p => p.Person).ToHashSet(StringComparer.Ordinal);
            int hoodCount = await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                var hoodIds = hoodGroups.Count == 0 ? Array.Empty<string>()
                    : StableIds(hoodGroups, previousHood, () => "h" + c.Scalar<long>(tx, "UPDATE ins_state SET value = value + 1 WHERE name='hood_seq' RETURNING value").ToString(CultureInfo.InvariantCulture));
                var hoodOf = new Dictionary<string, string>(StringComparer.Ordinal);
                c.Exec(tx, "DELETE FROM ins_hoods");
                for (int h = 0; h < hoodGroups.Count; h++)
                {
                    foreach (string p in hoodGroups[h]) hoodOf[p] = hoodIds[h];
                    c.Exec(tx, "INSERT INTO ins_hoods(hood_id, size, cx, cy, traits_json, computed_at_ms) VALUES($h,$s,$x,$y,$t,$n)", ("$h", hoodIds[h]), ("$s", hoodGroups[h].Count),
                        ("$x", Math.Round(hoodCentres[h].X, 5)), ("$y", Math.Round(hoodCentres[h].Y, 5)), ("$t", JsonSerializer.Serialize(hoodTraits[h], KernelJson.Options)), ("$n", now));
                }

                c.Exec(tx, "DELETE FROM ins_people");
                using (var put = new PreparedStatement(c, tx, "INSERT INTO ins_people(person_id, messages, traits_json, places_json, x, y, mapped, computed_at_ms, hood, near_json) VALUES($p,$m,$t,$g,$x,$y,$mp,$n,$h,$nr)",
                           "$p", "$m", "$t", "$g", "$x", "$y", "$mp", "$n", "$h", "$nr"))
                using (var track = new PreparedStatement(c, tx, "INSERT OR REPLACE INTO ins_people_track(person_id, day, x, y) VALUES($p,$d,$x,$y)", "$p", "$d", "$x", "$y"))
                {
                    foreach (var p in people)
                    {
                        var traits = p.Traits.Where(kv => Math.Abs(kv.Value) >= 0.5).ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value, 2), StringComparer.Ordinal);
                        var places = p.Guilds.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(5).Select(kv => kv.Key).ToList();
                        bool has = position.TryGetValue(p.Person, out var xy);
                        put.Run(p.Person, p.Messages, JsonSerializer.Serialize(traits, KernelJson.Options), JsonSerializer.Serialize(places, KernelJson.Options), has ? Math.Round(xy.X, 5) : null,
                            has ? Math.Round(xy.Y, 5) : null, mappedIds.Contains(p.Person) ? 1 : 0, now, hoodOf.GetValueOrDefault(p.Person),
                            near.TryGetValue(p.Person, out var like) ? JsonSerializer.Serialize(like, KernelJson.Options) : null);
                        if (has) track.Run(p.Person, to, Math.Round(xy.X, 5), Math.Round(xy.Y, 5));
                    }
                }
                c.Exec(tx, "DELETE FROM ins_people_track WHERE day < $c", ("$c", cut));
                foreach (var (name, value) in new[] { ("people_content_dims", (long)contentDims), ("people_tone_dims", (long)ToneDims.Count), ("people_style_dims", (long)StyleTraits.Length), ("people_unplaced", unplaced) })
                    c.Exec(tx, "UPDATE ins_state SET value=$v WHERE name=$n", ("$v", value), ("$n", name));
                return hoodGroups.Count;
            }, ct).ConfigureAwait(false);
            return Json(new { people = people.Count, mapped = mapped.Count, contentDims, neighbourhoods = hoodCount, unplaced });
        }

        // ── reads ────────────────────────────────────────────────────────────────

        private static double BlockCosine(float[] a, float[] b, int start, int length)
        {
            if (length <= 0 || a.Length < start + length || b.Length < start + length) return 0;
            double dot = 0, na = 0, nb = 0;
            for (int i = start; i < start + length; i++)
            {
                dot += a[i] * b[i];
                na += a[i] * a[i];
                nb += b[i] * b[i];
            }
            return na < 1e-12 || nb < 1e-12 ? 0 : Math.Round(dot / Math.Sqrt(na * nb), 4);
        }

        /// <summary>The people most like this one, each with the reasons (N16). Minors are never compared; someone whose
        /// analysis is switched off is neither compared nor offered as a match.</summary>
        public SimilarPeopleDto Similar(string personId, int limit = 12)
        {
            if (string.IsNullOrWhiteSpace(personId)) throw new ArgumentException("'personId' is required.");
            string person = Context.Policy.Canonical(personId.Trim());
            long now = Context.Clock.NowMs;
            limit = Math.Clamp(limit, 1, 50);
            string? name;
            using (var corpus = Context.Stores.Corpus.OpenRead())
            {
                if (corpus.Scalar<long>(null, "SELECT COUNT(*) FROM persons WHERE person_id=$p", ("$p", person)) == 0) throw new KeyNotFoundException($"No person '{personId}'.");
                name = corpus.Scalar<string>(null, "SELECT display_name FROM persons WHERE person_id=$p", ("$p", person));
            }
            if (Restricted(person, now)) throw new TacticRefusedException("They are, or may be, under 18: minors are not profiled or compared.");
            var off = Storage.AnalysisOff.Load(Context.Stores);
            if (off.Person(person)) throw new TacticRefusedException("Analysis is switched off for this person. It can be switched back on under Data controls.");

            // Only the person's own row and the matches' rows are parsed: the table holds everyone compared last night (up to
            // 20,000), and reading and parsing all of it on every profile view was most of the time this took.
            const string RowSql = "SELECT person_id, messages, traits_json, places_json, computed_at_ms FROM ins_people";
            static (string, (long Messages, Dictionary<string, double> Traits, List<string> Places, long At)) ReadRow(SqliteDataReader r) => (r.GetString(0), (r.GetInt64(1),
                JsonSerializer.Deserialize<Dictionary<string, double>>(r.GetString(2), KernelJson.Options) ?? new(), JsonSerializer.Deserialize<List<string>>(r.GetString(3), KernelJson.Options) ?? new(),
                r.GetInt64(4)));
            Dictionary<string, (long Messages, Dictionary<string, double> Traits, List<string> Places, long At)> rows;
            HashSet<string> compared;
            int contentDims, toneDims, styleDims;
            using (var intel = Context.Stores.Intel.OpenRead())
            {
                rows = intel.Query(null, RowSql + " WHERE person_id=$p", ReadRow, ("$p", person)).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
                compared = rows.Count == 0 ? new HashSet<string>(StringComparer.Ordinal)
                    : intel.Query(null, "SELECT person_id FROM ins_people", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
                var dims = intel.Query(null, "SELECT name, value FROM ins_state WHERE name LIKE 'people_%'", r => (r.GetString(0), (int)r.GetInt64(1))).ToDictionary(x => x.Item1, x => x.Item2);
                (contentDims, toneDims, styleDims) = (dims.GetValueOrDefault("people_content_dims"), dims.GetValueOrDefault("people_tone_dims"), dims.GetValueOrDefault("people_style_dims"));
            }
            int minMessages = Context.Settings.Get("insights.people.min_messages", 50);
            if (!rows.TryGetValue(person, out var mine) || Context.Vectors == null)
                return new SimilarPeopleDto(person, name, 0, null, Array.Empty<PersonTraitDto>(), Array.Empty<SimilarPersonDto>(),
                    $"There is not enough to compare yet: it takes at least {minMessages.ToString(CultureInfo.InvariantCulture)} messages in the last year, and the comparison is rebuilt at night.");
            var own = mine.Traits.Where(kv => Math.Abs(kv.Value) >= 1).OrderByDescending(kv => Math.Abs(kv.Value)).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(8)
                .Select(kv => new PersonTraitDto(kv.Key, TraitText(kv.Key, kv.Value), kv.Value)).ToList();
            var me = Context.Vectors.Get(VectorSpaces.Person, PeopleModel, new[] { person }).GetValueOrDefault(person);
            if (me == null) return new SimilarPeopleDto(person, name, mine.Messages, mine.At, own, Array.Empty<SimilarPersonDto>(), "The comparison is being rebuilt.");

            var hits = Context.Vectors.Search(VectorSpaces.Person, PeopleModel, me.Vector, limit + 25, new VectorFilter(Accept: id => id != person && compared.Contains(id) && !off.Person(id)));
            var kept = hits.Where(h => !Restricted(h.ItemId, now)).Take(limit).ToList();
            var keptIds = kept.Select(h => h.ItemId).ToList();
            Dictionary<string, string> community;
            using (var intel = Context.Stores.Intel.OpenRead())
            {
                foreach (var (id, row) in intel.QueryIn(null, RowSql + " WHERE person_id IN ({keys})", keptIds, ReadRow)) rows[id] = row;
                community = intel.QueryIn(null, "SELECT person_id, community_id FROM ins_members WHERE person_id IN ({keys})", keptIds, r => (r.GetString(0), r.GetString(1)))
                    .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
            }
            // A match whose row went with tonight's rebuild between the two reads is left out rather than shown without its reasons.
            kept = kept.Where(h => rows.ContainsKey(h.ItemId)).ToList();
            var theirs = Context.Vectors.Get(VectorSpaces.Person, PeopleModel, kept.Select(h => h.ItemId).ToList());
            var names = Names(kept.Select(h => h.ItemId));
            Dictionary<string, string?> places;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                places = corpus.QueryIn(null, "SELECT guild_id, name FROM guilds WHERE guild_id IN ({keys})", mine.Places, r => (r.GetString(0), r.GetStringOrNull(1))).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
            var similar = kept.Select(h =>
            {
                var other = rows[h.ItemId];
                var v = theirs.GetValueOrDefault(h.ItemId)?.Vector ?? Array.Empty<float>();
                var shared = mine.Traits.Where(kv => Math.Abs(kv.Value) >= 1 && other.Traits.TryGetValue(kv.Key, out double z) && Math.Abs(z) >= 1 && Math.Sign(z) == Math.Sign(kv.Value))
                    .OrderByDescending(kv => Math.Min(Math.Abs(kv.Value), Math.Abs(other.Traits[kv.Key]))).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(5)
                    .Select(kv => new SharedTraitDto(kv.Key, TraitText(kv.Key, kv.Value), kv.Value, other.Traits[kv.Key])).ToList();
                return new SimilarPersonDto(h.ItemId, names.GetValueOrDefault(h.ItemId), Math.Round(h.Score, 4), BlockCosine(me.Vector, v, 0, contentDims), BlockCosine(me.Vector, v, contentDims, toneDims),
                    BlockCosine(me.Vector, v, contentDims + toneDims, styleDims), BlockCosine(me.Vector, v, contentDims + toneDims + styleDims, 24), shared,
                    mine.Places.Where(other.Places.Contains).Select(g => places.GetValueOrDefault(g) ?? g).Take(3).ToList(), other.Messages, community.GetValueOrDefault(h.ItemId));
            }).ToList();
            return new SimilarPeopleDto(person, name, mine.Messages, mine.At, own, similar, null);
        }

        /// <summary>The map is stored in the layout's own scale (tonight's starts from it) and served fitted to a unit circle:
        /// everything placed on it, past nights included, is divided by this.</summary>
        private static double MapRadius(SqliteConnection intel)
        {
            double radius = Math.Sqrt(intel.Scalar<double?>(null, "SELECT MAX(x * x + y * y) FROM ins_people WHERE x IS NOT NULL") ?? 0);
            return radius < 1e-9 ? 1 : radius;
        }

        private Dictionary<string, string?> GuildNames(IEnumerable<string> guilds)
        {
            var ids = guilds.Distinct(StringComparer.Ordinal).ToList();
            if (ids.Count == 0) return new Dictionary<string, string?>(StringComparer.Ordinal);
            using var corpus = Context.Stores.Corpus.OpenRead();
            return corpus.QueryIn(null, "SELECT guild_id, name FROM guilds WHERE guild_id IN ({keys})", ids, r => (r.GetString(0), r.GetStringOrNull(1)))
                .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
        }

        /// <summary>A circle's name: its two best-connected members who have a name, and how many more there are.</summary>
        internal static string CircleLabel(IReadOnlyList<string?> topNames, int size)
        {
            var named = topNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).Distinct(StringComparer.Ordinal).Take(2).ToList();
            if (named.Count == 0) return size == 1 ? "One person" : size.ToString(CultureInfo.InvariantCulture) + " people";
            int rest = Math.Max(0, size - named.Count);
            if (rest == 0) return string.Join(" and ", named);
            return string.Join(", ", named) + " and " + rest.ToString(CultureInfo.InvariantCulture) + (rest == 1 ? " other" : " others");
        }

        /// <summary>For each circle, the server most of its members write in, when at least half of them (and three or more) do.
        /// Members are counted from the map's own record of where each person writes most.</summary>
        internal static Dictionary<string, string> CirclePlaces(SqliteConnection intel)
        {
            var size = new Dictionary<string, int>(StringComparer.Ordinal);
            var count = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            foreach (var (community, places) in intel.Query(null, "SELECT m.community_id, p.places_json FROM ins_members m JOIN ins_people p ON p.person_id = m.person_id",
                         r => (r.GetString(0), r.GetString(1))))
            {
                size[community] = size.GetValueOrDefault(community) + 1;
                if (!count.TryGetValue(community, out var byGuild)) count[community] = byGuild = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (string g in JsonSerializer.Deserialize<List<string>>(places, KernelJson.Options) ?? new List<string>()) byGuild[g] = byGuild.GetValueOrDefault(g) + 1;
            }
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (community, byGuild) in count)
            {
                if (byGuild.Count == 0) continue;
                var top = byGuild.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal).First();
                if (top.Value >= 3 && top.Value * 2 >= size[community]) result[community] = top.Key;
            }
            return result;
        }

        private sealed record MapRow(string Person, long Messages, double X, double Y, long At, string Traits, string Places, string? Hood, string? Near, bool LaidOut);

        private sealed record MapCard(string Tier, bool Pinned, bool IsSelf, IReadOnlyList<string> Platforms, long? LastSeenMs, long Msgs30, long Msgs90, double? Mood);

        private static MapCard? ReadCard(string json)
        {
            var card = JsonSerializer.Deserialize<Projections.ProjectionModule.PersonCardDto>(json, KernelJson.Options);
            if (card == null) return null;
            double? mood = null;
            if (card.Sentiment90 is { } s)
            {
                double total = s.Values.Sum();
                if (total > 0) mood = Math.Round((s.GetValueOrDefault("positive") - s.GetValueOrDefault("negative")) / total, 3);
            }
            return new MapCard(card.Tier, card.Pinned, card.IsSelf, card.Platforms, card.LastSeenMs, card.Msgs30, card.Msgs90, mood);
        }

        /// <summary>
        /// The map as of last night, without anyone switched off since. Besides where each person is, it carries what the
        /// page colours, sizes, filters and captions by: circle and neighbourhood, the five people each is most like, what
        /// sets them apart, their servers, platforms, tier, recent activity and mood, their tie with Klives, and where they
        /// were the night before; and the circles (named), the neighbourhoods (captioned), the traits and the servers.
        /// </summary>
        public PeopleMapDto PeopleMap(int limit = 5000)
        {
            List<MapRow> rows;
            Dictionary<string, (string Community, string? Bridge, double Share)> members;
            List<(string Id, int Size, string Top)> communities;
            List<(string Id, int Size, double X, double Y, string Traits)> hoods;
            var previous = new Dictionary<string, (double X, double Y)>(StringComparer.Ordinal);
            var cards = new Dictionary<string, MapCard>(StringComparer.Ordinal);
            var withSelf = new Dictionary<string, (double Closeness, string Trend)>(StringComparer.Ordinal);
            Dictionary<string, string> circlePlace;
            string? prevDay = null;
            long unplaced;
            string? self = SelfPerson();
            using (var intel = Context.Stores.Intel.OpenRead())
            {
                double radius = MapRadius(intel);
                rows = intel.Query(null, """
                    SELECT person_id, messages, x, y, computed_at_ms, traits_json, places_json, hood, near_json, mapped FROM ins_people WHERE x IS NOT NULL
                    ORDER BY messages DESC, person_id LIMIT $l
                    """, r => new MapRow(r.GetString(0), r.GetInt64(1), Math.Round(r.GetDouble(2) / radius, 5), Math.Round(r.GetDouble(3) / radius, 5), r.GetInt64(4), r.GetString(5),
                    r.GetString(6), r.GetStringOrNull(7), r.GetStringOrNull(8), r.GetInt64(9) == 1), ("$l", Math.Clamp(limit, 1, 20_000)));
                members = intel.Query(null, "SELECT person_id, community_id, bridge_to, outside_share FROM ins_members", r => (r.GetString(0), (r.GetString(1), r.GetStringOrNull(2), r.GetDouble(3))))
                    .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
                communities = intel.Query(null, "SELECT community_id, size, top_json FROM ins_communities ORDER BY size DESC, community_id", r => (r.GetString(0), r.GetInt32(1), r.GetString(2)));
                hoods = intel.Query(null, "SELECT hood_id, size, cx, cy, traits_json FROM ins_hoods ORDER BY size DESC, hood_id",
                    r => (r.GetString(0), r.GetInt32(1), Math.Round(r.GetDouble(2) / radius, 5), Math.Round(r.GetDouble(3) / radius, 5), r.GetString(4)));
                unplaced = intel.Scalar<long?>(null, "SELECT value FROM ins_state WHERE name='people_unplaced'") ?? 0;
                circlePlace = CirclePlaces(intel);
                // The night before: the newest night of the track other than the one this map was built on.
                var nights = intel.Query(null, "SELECT DISTINCT day FROM ins_people_track ORDER BY day DESC LIMIT 2", r => r.GetString(0));
                if (nights.Count == 2)
                {
                    prevDay = nights[1];
                    previous = intel.Query(null, "SELECT person_id, x, y FROM ins_people_track WHERE day=$d", r => (r.GetString(0), (Math.Round(r.GetDouble(1) / radius, 5), Math.Round(r.GetDouble(2) / radius, 5))),
                        ("$d", prevDay)).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
                }
                // The directory rows carry platforms, tier, recent activity and mood; a build without them sends none of it.
                if (rows.Count > 0 && intel.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='projection_people'") > 0)
                    foreach (var (id, json) in intel.QueryIn(null, "SELECT person_id, card_json FROM projection_people WHERE person_id IN ({keys})", rows.Select(r => r.Person).ToList(),
                                 r => (r.GetString(0), r.GetString(1))))
                        if (ReadCard(json) is { } card) cards[id] = card;
                if (self != null)
                    foreach (var (a, b, closeness, trend) in intel.Query(null, "SELECT a, b, closeness, trend FROM ins_pairs WHERE a=$s OR b=$s",
                                 r => (r.GetString(0), r.GetString(1), r.GetDouble(2), r.GetString(3)), ("$s", self)))
                        withSelf[a == self ? b : a] = (Math.Round(closeness, 4), trend);
            }
            var off = Storage.AnalysisOff.Load(Context.Stores);
            // The full check ran when the map was built; what Klives switched off since is applied here in one read.
            rows = rows.Where(r => !off.Person(r.Person)).ToList();
            var indexOf = rows.Select((r, i) => (r.Person, i)).ToDictionary(x => x.Person, x => x.i, StringComparer.Ordinal);
            var tops = communities.ToDictionary(c => c.Id, c => (JsonSerializer.Deserialize<List<JsonElement>>(c.Top, KernelJson.Options) ?? new List<JsonElement>())
                .Select(t => t.GetProperty("personId").GetString()!).Where(p => !off.Person(p)).ToList(), StringComparer.Ordinal);
            var names = Names(rows.Select(r => r.Person).Concat(tops.Values.SelectMany(t => t)));

            var placeIds = new List<string>();
            var placeIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            int Place(string guild)
            {
                if (placeIndex.TryGetValue(guild, out int i)) return i;
                placeIndex[guild] = placeIds.Count;
                placeIds.Add(guild);
                return placeIds.Count - 1;
            }
            var placesOf = rows.Select(r => (JsonSerializer.Deserialize<List<string>>(r.Places, KernelJson.Options) ?? new List<string>()).Select(Place).ToList()).ToList();
            var guildNames = GuildNames(placeIds.Concat(circlePlace.Values));

            var points = rows.Select((r, i) =>
            {
                var traits = (JsonSerializer.Deserialize<Dictionary<string, double>>(r.Traits, KernelJson.Options) ?? new Dictionary<string, double>())
                    .Where(kv => TraitIndexOf.ContainsKey(kv.Key)).OrderBy(kv => TraitIndexOf[kv.Key]).ToList();
                var like = r.Near == null ? null
                    : (JsonSerializer.Deserialize<List<string>>(r.Near, KernelJson.Options) ?? new List<string>()).Where(indexOf.ContainsKey).Select(p => indexOf[p]).ToList();
                bool member = members.TryGetValue(r.Person, out var m);
                cards.TryGetValue(r.Person, out var card);
                bool tied = withSelf.TryGetValue(r.Person, out var tie);
                bool was = previous.TryGetValue(r.Person, out var before);
                return new MapPointDto(r.Person, names.GetValueOrDefault(r.Person), r.X, r.Y, member ? m.Community : null, r.Messages,
                    r.Hood, like, traits.Select(kv => TraitIndexOf[kv.Key]).ToList(), traits.Select(kv => Math.Round(kv.Value, 1)).ToList(), placesOf[i],
                    card?.Platforms, card?.Tier, card?.Pinned, card?.IsSelf ?? (self != null && r.Person == self), card?.LastSeenMs, card?.Msgs30, card?.Msgs90, card?.Mood,
                    tied ? tie.Closeness : null, tied ? tie.Trend : null, member ? m.Bridge : null, member ? m.Share : null, was ? before.X : null, was ? before.Y : null, r.LaidOut);
            }).ToList();

            var onMap = points.Where(p => p.CommunityId != null).GroupBy(p => p.CommunityId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var circles = communities.Select(c =>
            {
                string? place = circlePlace.GetValueOrDefault(c.Id);
                return new MapCircleDto(c.Id, CircleLabel(tops[c.Id].Select(p => names.GetValueOrDefault(p)).ToList(), c.Size), place == null ? null : guildNames.GetValueOrDefault(place), place,
                    c.Size, onMap.GetValueOrDefault(c.Id));
            }).ToList();
            var hoodDtos = hoods.Select(h =>
            {
                var traits = (JsonSerializer.Deserialize<List<JsonElement>>(h.Traits, KernelJson.Options) ?? new List<JsonElement>())
                    .Select(t => TraitText(t.GetProperty("trait").GetString()!, t.GetProperty("z").GetDouble())).ToList();
                return new MapHoodDto(h.Id, HoodLabel(traits), traits, h.Size, h.X, h.Y);
            }).ToList();
            return new PeopleMapDto(points, rows.Count == 0 ? null : rows.Max(r => r.At), rows.Count, circles, hoodDtos, TraitKeys,
                placeIds.Select(g => new MapPlaceDto(g, guildNames.GetValueOrDefault(g))).ToList(), (int)Math.Min(int.MaxValue, unplaced),
                Context.Settings.Get("insights.people.min_messages", 50), Context.Settings.Get("insights.map.history_days", 90), prevDay);
        }

        /// <summary>Each person's strongest ties among the people on the map: <paramref name="per"/> each by closeness (then by
        /// how much they interact), a tie kept when it is among the strongest of either side. One read of the relationships.</summary>
        public MapTiesDto MapTies(int per = 3)
        {
            per = Math.Clamp(per, 1, 12);
            var off = Storage.AnalysisOff.Load(Context.Stores);
            List<(string A, string B, int N, int Recent, double Closeness, string Trend, double Tension, long At)> pairs;
            using (var intel = Context.Stores.Intel.OpenRead())
            {
                var placed = intel.Query(null, "SELECT person_id FROM ins_people WHERE x IS NOT NULL", r => r.GetString(0)).Where(p => !off.Person(p)).ToHashSet(StringComparer.Ordinal);
                pairs = intel.Query(null, "SELECT a, b, interactions, recent, closeness, trend, tension, updated_at_ms FROM ins_pairs",
                        r => (r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetDouble(4), r.GetString(5), r.GetDouble(6), r.GetInt64(7)))
                    .Where(p => placed.Contains(p.Item1) && placed.Contains(p.Item2)).ToList();
            }
            var keep = new HashSet<int>();
            foreach (var side in Enumerable.Range(0, pairs.Count).SelectMany(i => new[] { (Person: pairs[i].A, Index: i), (Person: pairs[i].B, Index: i) }).GroupBy(x => x.Person, StringComparer.Ordinal))
                foreach (var x in side.OrderByDescending(x => pairs[x.Index].Closeness).ThenByDescending(x => pairs[x.Index].N).ThenBy(x => x.Index).Take(per)) keep.Add(x.Index);
            var kept = keep.Select(i => pairs[i]).OrderByDescending(p => p.Closeness).ThenBy(p => p.A, StringComparer.Ordinal).ThenBy(p => p.B, StringComparer.Ordinal).ToList();
            return new MapTiesDto(kept.Select(p => new MapTieDto(p.A, p.B, p.N, p.Recent, Math.Round(p.Closeness, 4), p.Trend, Math.Round(p.Tension, 3))).ToList(),
                kept.Count == 0 ? null : kept.Max(p => p.At));
        }

        /// <summary>How much everyone on the map is like one person, overall and part by part (what they write about, how
        /// their messages read, how they write, when): the map coloured by likeness to someone. Most alike first.</summary>
        public MapResemblanceDto MapResemblance(string personId)
        {
            if (string.IsNullOrWhiteSpace(personId)) throw new ArgumentException("'personId' is required.");
            string person = Context.Policy.Canonical(personId.Trim());
            string? name;
            using (var corpus = Context.Stores.Corpus.OpenRead())
            {
                if (corpus.Scalar<long>(null, "SELECT COUNT(*) FROM persons WHERE person_id=$p", ("$p", person)) == 0) throw new KeyNotFoundException($"No person '{personId}'.");
                name = corpus.Scalar<string>(null, "SELECT display_name FROM persons WHERE person_id=$p", ("$p", person));
            }
            var off = Storage.AnalysisOff.Load(Context.Stores);
            if (off.Person(person)) throw new TacticRefusedException("Analysis is switched off for this person. It can be switched back on under Data controls.");
            List<string> placed;
            int contentDims, toneDims, styleDims;
            using (var intel = Context.Stores.Intel.OpenRead())
            {
                placed = intel.Query(null, "SELECT person_id FROM ins_people WHERE x IS NOT NULL", r => r.GetString(0)).Where(p => !off.Person(p)).ToList();
                var dims = intel.Query(null, "SELECT name, value FROM ins_state WHERE name LIKE 'people_%'", r => (r.GetString(0), (int)r.GetInt64(1))).ToDictionary(x => x.Item1, x => x.Item2);
                (contentDims, toneDims, styleDims) = (dims.GetValueOrDefault("people_content_dims"), dims.GetValueOrDefault("people_tone_dims"), dims.GetValueOrDefault("people_style_dims"));
            }
            var none = new MapResemblanceDto(person, name, Array.Empty<MapLikenessDto>());
            if (Context.Vectors == null) return none;
            var me = Context.Vectors.Get(VectorSpaces.Person, PeopleModel, new[] { person }).GetValueOrDefault(person);
            if (me == null) return none;
            var theirs = Context.Vectors.Get(VectorSpaces.Person, PeopleModel, placed);
            var people = placed.Where(p => p != person && theirs.ContainsKey(p)).Select(p =>
            {
                var v = theirs[p].Vector;
                return new MapLikenessDto(p, BlockCosine(me.Vector, v, 0, me.Vector.Length), BlockCosine(me.Vector, v, 0, contentDims), BlockCosine(me.Vector, v, contentDims, toneDims),
                    BlockCosine(me.Vector, v, contentDims + toneDims, styleDims), BlockCosine(me.Vector, v, contentDims + toneDims + styleDims, 24));
            }).OrderByDescending(x => x.Overall).ThenBy(x => x.PersonId, StringComparer.Ordinal).ToList();
            return new MapResemblanceDto(person, name, people);
        }

        /// <summary>Where everyone now on the map was over the last <paramref name="days"/> nights that were built, oldest first,
        /// in today's frame (each night's map was turned to face the night before, so the nights line up).</summary>
        public MapHistoryDto MapHistory(int days = 30)
        {
            days = Math.Clamp(days, 1, 730);
            var off = Storage.AnalysisOff.Load(Context.Stores);
            using var intel = Context.Stores.Intel.OpenRead();
            double radius = MapRadius(intel);
            var nights = intel.Query(null, "SELECT DISTINCT day FROM ins_people_track ORDER BY day DESC LIMIT $n", r => r.GetString(0), ("$n", days));
            nights.Reverse();
            if (nights.Count == 0) return new MapHistoryDto(Array.Empty<string>(), Array.Empty<MapTrackDto>());
            var night = nights.Select((d, i) => (d, i)).ToDictionary(x => x.d, x => x.i, StringComparer.Ordinal);
            var placed = intel.Query(null, "SELECT person_id FROM ins_people WHERE x IS NOT NULL ORDER BY messages DESC, person_id", r => r.GetString(0)).Where(p => !off.Person(p)).ToList();
            var tracks = placed.ToDictionary(p => p, _ => (X: new double?[nights.Count], Y: new double?[nights.Count]), StringComparer.Ordinal);
            foreach (var (p, d, x, y) in intel.Query(null, "SELECT person_id, day, x, y FROM ins_people_track WHERE day >= $f", r => (r.GetString(0), r.GetString(1), r.GetDouble(2), r.GetDouble(3)),
                         ("$f", nights[0])))
            {
                if (!tracks.TryGetValue(p, out var t) || !night.TryGetValue(d, out int i)) continue;
                t.X[i] = Math.Round(x / radius, 4);
                t.Y[i] = Math.Round(y / radius, 4);
            }
            return new MapHistoryDto(nights, placed.Select(p => new MapTrackDto(p, tracks[p].X, tracks[p].Y)).ToList());
        }
    }
}
