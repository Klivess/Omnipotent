using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Omnipotent.Services.OmniscienceV3.Kernel.Events;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Ml;
using Omnipotent.Services.OmniscienceV3.Ml.Classification;
using Omnipotent.Services.OmniscienceV3.Ml.Vectors;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;

namespace Omnipotent.Services.OmniscienceV3.Modules.Classification
{
    public sealed partial class ClassificationModule
    {
        internal const double DefaultLlmReliability = 0.85;
        private const int MinGoldForReliability = 20;

        /// <summary>Tasks whose disagreements are worth an LLM adjudication (high impact: they drive alerts and facts).</summary>
        internal static readonly IReadOnlySet<string> HighImpactTasks = new HashSet<string>(StringComparer.Ordinal)
        {
            "toxicity", "conflict", "about_klives", "distress", "modality",
        };

        /// <summary>Features of one labelled message, computed once per training run.</summary>
        private sealed record TrainingRow(string MessageId, string TextHash, float[] Single, float[] Context, bool HasPrevious);

        /// <summary>
        /// Trains every task's heads from teacher + gold labels, gates them against the active heads, learns the LLM's
        /// reliability and the fusion weights on gold, and publishes a new label set when anything changed. The new label
        /// set is filled by the relabel job while the current one keeps serving.
        /// </summary>
        private async Task<string?> TrainAsync(JobContext job)
        {
            var ct = job.Cancellation;
            var sw = Stopwatch.StartNew();
            var encoder = Encoder;
            var gold = ClassificationReader.LoadGold(Context.Stores);

            // 1. The labelled messages (teacher, adjudication, gold) at their current version. The features of all of them are held
            // in memory, and adjudications never stop coming, so their number is capped: the teacher's stratified sample first
            // (it is never cut below its own target), then the newest adjudicated messages. Gold is always read.
            List<(string Item, string Task, string Label, string Version, int ItemVersion)> llmLabels;
            long llmMessages;
            using (var intel = Context.Stores.Intel.OpenRead())
            {
                llmMessages = intel.Scalar<long>(null, "SELECT COUNT(DISTINCT item_id) FROM labels WHERE item_kind='message' AND model_version IN ($a,$b) AND label IS NOT NULL",
                    ("$a", TeacherVersion), ("$b", AdjudicationVersion));
                var chosen = intel.Query(null, """
                    SELECT item_id FROM labels WHERE item_kind='message' AND model_version IN ($a,$b) AND label IS NOT NULL
                    GROUP BY item_id ORDER BY MAX(model_version=$a) DESC, MAX(as_of_ms) DESC, item_id LIMIT $n
                    """, r => r.GetString(0), ("$a", TeacherVersion), ("$b", AdjudicationVersion), ("$n", Math.Max(Setting(TrainMessagesSetting, 20_000), Setting(TeacherTargetSetting, 6000))));
                llmLabels = intel.QueryInWith("SELECT item_id, task, label, model_version, item_version FROM labels WHERE item_kind='message' AND item_id IN ({keys}) AND model_version IN ($a,$b) AND label IS NOT NULL",
                    chosen.Concat(gold.Keys.Select(k => k.Message)).Distinct(StringComparer.Ordinal).ToList(),
                    r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4)), ("$a", TeacherVersion), ("$b", AdjudicationVersion));
            }
            var ids = llmLabels.Select(l => l.Item).Concat(gold.Keys.Select(k => k.Message)).Distinct(StringComparer.Ordinal).ToList();
            if (ids.Count == 0) return JsonSerializer.Serialize(new { trained = 0, reason = "no labelled messages yet" });

            List<MessageRow> rows;
            DrainContext dc;
            var previous = new Dictionary<string, (string Id, string Author)>(StringComparer.Ordinal);
            var flagsById = new Dictionary<string, ContextFlags>(StringComparer.Ordinal);
            using (var corpus = Context.Stores.Corpus.OpenRead())
            {
                rows = LoadMessages(corpus, ids);
                dc = NewDrainContext(corpus);
                var mentions = dc.Self.Count == 0 ? new HashSet<string>() : corpus.QueryIn(null,
                        "SELECT message_id, target_id FROM message_mentions WHERE target_kind='user' AND message_id IN ({keys})", ids, r => (r.GetString(0), r.GetString(1)))
                    .Where(x => dc.Self.Contains(x.Item2)).Select(x => x.Item1).ToHashSet(StringComparer.Ordinal);
                var replyAuthors = corpus.QueryIn(null, "SELECT message_id, author_identity_id FROM messages WHERE message_id IN ({keys})",
                    rows.Where(r => r.ReplyTo != null).Select(r => r.ReplyTo!).Distinct().ToList(), r => (r.GetString(0), r.GetString(1))).ToDictionary(x => x.Item1, x => x.Item2);
                foreach (var m in rows)
                {
                    var prev = corpus.Query(null, """
                        SELECT message_id, author_identity_id, sent_at_ms FROM messages
                        WHERE conversation_id=$c AND (sent_at_ms, order_key) < ($t, $o) ORDER BY sent_at_ms DESC, order_key DESC LIMIT 1
                        """, r => (r.GetString(0), r.GetString(1), r.GetInt64(2)), ("$c", m.ConversationId), ("$t", m.SentAtMs), ("$o", m.OrderKey)).FirstOrDefault();
                    if (prev != default && m.SentAtMs - prev.Item3 <= dc.GapMs) previous[m.MessageId] = (prev.Item1, prev.Item2);
                    flagsById[m.MessageId] = new ContextFlags(
                        PreviousByKlives: previous.TryGetValue(m.MessageId, out var p) && dc.Self.Contains(p.Author),
                        DirectWithKlives: DirectWithKlives(corpus, dc, m),
                        RepliesToKlives: m.ReplyTo != null && replyAuthors.TryGetValue(m.ReplyTo, out var ra) && dc.Self.Contains(ra),
                        MentionsKlives: mentions.Contains(m.MessageId),
                        SameAuthorAsPrevious: previous.TryGetValue(m.MessageId, out var p2) && p2.Author == m.AuthorIdentityId);
                }
            }
            var vectors = Vectors.Get(VectorSpaces.Message, encoder.ModelVersion, ids.Concat(previous.Values.Select(p => p.Id)).Distinct(StringComparer.Ordinal).ToList());
            var versions = rows.ToDictionary(r => r.MessageId, r => r.Version, StringComparer.Ordinal);
            var features = new Dictionary<string, TrainingRow>(StringComparer.Ordinal);
            foreach (var m in rows)
            {
                if (!vectors.TryGetValue(m.MessageId, out var v) || v.SourceVersion != m.Version) continue;
                float[]? prevVec = previous.TryGetValue(m.MessageId, out var p) && vectors.TryGetValue(p.Id, out var pv) ? pv.Vector : null;
                features[m.MessageId] = new TrainingRow(m.MessageId, ContentGate.NormalizedHash(m.Content), v.Vector,
                    ContextFeatures.Build(v.Vector, prevVec ?? ReadOnlySpan<float>.Empty, flagsById[m.MessageId]), prevVec != null);
            }

            // Adjudication outranks the teacher; both only at the message's current version.
            var llmByItem = new Dictionary<(string, string), string>();
            foreach (var l in llmLabels.OrderBy(l => l.Version == AdjudicationVersion ? 1 : 0))
                if (versions.TryGetValue(l.Item, out int v) && v == l.ItemVersion) llmByItem[(l.Item, l.Task)] = l.Label;

            // 2. Heads per task.
            int nextVersion;
            Dictionary<(string Task, string Kind), (int Version, ClassifierMetrics Metrics, ClassifierMetrics? Gold)> active;
            using (var intel = Context.Stores.Intel.OpenRead())
            {
                nextVersion = (int)(intel.Scalar<long?>(null, "SELECT MAX(version) FROM classify_heads") ?? 0) + 1;
                active = intel.Query(null, "SELECT task, kind, version, metrics_json, gold_metrics_json FROM classify_heads WHERE state='active' AND kind<>'concept'",
                        r => (r.GetString(0), r.GetString(1), r.GetInt32(2), JsonSerializer.Deserialize<ClassifierMetrics>(r.GetString(3), Kernel.Jobs.KernelJson.Options)!,
                            r.GetStringOrNull(4) is { } g ? JsonSerializer.Deserialize<ClassifierMetrics>(g, Kernel.Jobs.KernelJson.Options) : null))
                    .ToDictionary(x => (x.Item1, x.Item2), x => (x.Item3, x.Item4, x.Item5));
            }
            var trained = new List<(LinearHead Head, HeadTrainingReport Report, bool Promote)>();
            var summary = new List<object>();
            foreach (var task in ClassificationTasks.All)
            {
                ct.ThrowIfCancellationRequested();
                var items = features.Values.Select(f =>
                {
                    bool isGold = gold.TryGetValue((f.MessageId, task.Id), out var g);
                    string? label = isGold ? g : llmByItem.GetValueOrDefault((f.MessageId, task.Id));
                    return (Row: f, Label: label, Gold: isGold);
                }).Where(x => x.Label != null && task.IndexOf(x.Label) >= 0).ToList();
                foreach (var kind in task.ContextMatters ? new[] { HeadKind.Single, HeadKind.Context } : new[] { HeadKind.Single })
                {
                    var data = items.Select(x => new LabelledItem(x.Row.MessageId, kind == HeadKind.Single ? x.Row.Single : x.Row.Context, x.Label!, x.Row.TextHash, x.Gold)).ToList();
                    var report = await Task.Run(() => HeadTrainer.Train(task, kind, nextVersion, encoder.ModelVersion, data, ct: ct), ct).ConfigureAwait(false);
                    if (report == null) { summary.Add(new { task = task.Id, kind = kind.ToString(), skipped = $"too few examples ({data.Count})" }); continue; }
                    active.TryGetValue((task.Id, kind.ToString().ToLowerInvariant()), out var current);
                    bool promote = HeadTrainer.Promotes(report.Validation, report.GoldValidation, current == default ? null : current.Metrics, current == default ? null : current.Gold);
                    trained.Add((report.Head, report, promote));
                    summary.Add(new { task = task.Id, kind = kind.ToString(), macroF1 = Math.Round(report.Validation.MacroF1, 3), promote, train = report.TrainItems, validation = report.ValidationItems });
                }
            }

            // 3. LLM reliability (teacher vs gold) and fusion weights, both on gold only (teacher labels are the LLM itself).
            var reliability = new Dictionary<string, double>(StringComparer.Ordinal);
            var fusion = new Dictionary<string, FusionConfigDto>(StringComparer.Ordinal);
            var headsFor = trained.Where(t => t.Promote).ToDictionary(t => (t.Head.Task, t.Head.Kind), t => t.Head);
            LinearHead? HeadOf(string task, HeadKind kind)
            {
                if (headsFor.TryGetValue((task, kind), out var h)) return h;
                if (!active.TryGetValue((task, kind.ToString().ToLowerInvariant()), out var a)) return null;
                using var intel = Context.Stores.Intel.OpenRead();
                return LoadHead(intel, task, kind, a.Version);
            }
            foreach (var task in ClassificationTasks.All)
            {
                var goldItems = gold.Where(g => g.Key.Task == task.Id && features.ContainsKey(g.Key.Message) && task.IndexOf(g.Value) >= 0).ToList();
                var withLlm = goldItems.Where(g => llmByItem.ContainsKey((g.Key.Message, task.Id))).ToList();
                double r = withLlm.Count >= MinGoldForReliability
                    ? withLlm.Count(g => string.Equals(llmByItem[(g.Key.Message, task.Id)], g.Value, StringComparison.OrdinalIgnoreCase)) / (double)withLlm.Count
                    : DefaultLlmReliability;
                reliability[task.Id] = Math.Clamp(r, 0.34, 0.99);
                var single = HeadOf(task.Id, HeadKind.Single);
                var context = HeadOf(task.Id, HeadKind.Context);
                var stackRows = goldItems.Select(g =>
                {
                    var f = features[g.Key.Message];
                    var signals = new List<SignalOpinion>();
                    if (single != null) signals.Add(new SignalOpinion(Signals.Head, single.Predict(f.Single), single.ModelVersion));
                    if (context != null) signals.Add(new SignalOpinion(Signals.Context, context.Predict(f.Context), context.ModelVersion));
                    if (llmByItem.TryGetValue((g.Key.Message, task.Id), out var l))
                        signals.Add(new SignalOpinion(Signals.Llm, Ensemble.LlmDistribution(task, l, reliability[task.Id]), TeacherVersion));
                    return (Gold: task.IndexOf(g.Value), Signals: (IReadOnlyList<SignalOpinion>)signals);
                }).ToList();
                fusion[task.Id] = FusionConfigDto.From(Ensemble.FitStacker(task, stackRows, goldItems.Count));
            }

            // 4. Persist heads and, when anything changes, a new label set to build.
            long now = Context.Clock.NowMs;
            int? activeSet = ActiveLabelset();
            var activeLabelset = activeSet == null ? null : LoadLabelset(activeSet.Value);
            var newHeads = new LabelsetHeads(
                ClassificationTasks.All.Select(t => (t.Id, HeadOf(t.Id, HeadKind.Single))).Where(x => x.Item2 != null).ToDictionary(x => x.Id, x => x.Item2!.Version),
                ClassificationTasks.All.Select(t => (t.Id, HeadOf(t.Id, HeadKind.Context))).Where(x => x.Item2 != null).ToDictionary(x => x.Id, x => x.Item2!.Version));
            var newFusion = new LabelsetFusion(fusion, reliability);
            bool headsChanged = activeLabelset == null || trained.Any(t => t.Promote);
            bool fusionChanged = activeLabelset == null || fusion.Any(kv =>
                !activeLabelset.Fusion.TryGetValue(kv.Key, out var old) || old.Source != kv.Value.Source
                || kv.Value.Weights.Any(w => Math.Abs(old.Weights.GetValueOrDefault(w.Key) - w.Value) > 0.05))
                || reliability.Any(kv => Math.Abs(activeLabelset.LlmReliability.GetValueOrDefault(kv.Key, DefaultLlmReliability) - kv.Value) > 0.03);
            int? published = null;
            await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                using var put = new PreparedStatement(c, tx, """
                    INSERT INTO classify_heads(task, kind, version, task_version, encoder, labels_json, dims, weights, bias, temperature, metrics_json, gold_metrics_json, train_items, state, trained_at_ms)
                    VALUES($t,$k,$v,$tv,$e,$l,$d,$w,$b,$temp,$m,$g,$n,$s,$at)
                    """, "$t", "$k", "$v", "$tv", "$e", "$l", "$d", "$w", "$b", "$temp", "$m", "$g", "$n", "$s", "$at");
                foreach (var (head, report, promote) in trained)
                    put.Run(head.Task, head.Kind.ToString().ToLowerInvariant(), head.Version, ClassificationTasks.Get(head.Task).Version, head.EncoderVersion,
                        head.LabelsJson(), head.Dims, VectorMath.ToBytes(head.Weights), VectorMath.ToBytes(head.Bias), head.Temperature,
                        JsonSerializer.Serialize(report.Validation, Kernel.Jobs.KernelJson.Options),
                        report.GoldValidation == null ? null : JsonSerializer.Serialize(report.GoldValidation, Kernel.Jobs.KernelJson.Options),
                        report.TrainItems, promote ? "candidate" : "rejected", now);
                if ((headsChanged || fusionChanged) && newHeads.Single.Count + newHeads.Context.Count > 0)
                {
                    // A building label set that never finished is superseded: only one builds at a time.
                    c.Exec(tx, "UPDATE classify_labelsets SET state='superseded' WHERE state='building'");
                    long id = (c.Scalar<long?>(tx, "SELECT MAX(labelset) FROM classify_labelsets") ?? 0) + 1;
                    c.Exec(tx, "INSERT INTO classify_labelsets(labelset, state, encoder, heads_json, fusion_json, created_at_ms) VALUES($i,'building',$e,$h,$f,$t)",
                        ("$i", id), ("$e", encoder.ModelVersion), ("$h", JsonSerializer.Serialize(newHeads, Kernel.Jobs.KernelJson.Options)),
                        ("$f", JsonSerializer.Serialize(newFusion, Kernel.Jobs.KernelJson.Options)), ("$t", now));
                    published = (int)id;
                }
            }, ct).ConfigureAwait(false);
            await SetStateAsync("train.last", new TrainMarker(llmMessages, gold.Count, now), ct).ConfigureAwait(false);
            if (published is int ls)
                await Context.Jobs.EnqueueAsync(Job("relabel", "labelset", ls.ToString(CultureInfo.InvariantCulture), priority: 110), ct).ConfigureAwait(false);
            await RefreshHealthAsync(ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new { labelled = features.Count, published, seconds = (int)sw.Elapsed.TotalSeconds, heads = summary });
        }

        /// <summary>
        /// Fills a building label set over every embedded message (in id order, resumable from its cursor), then activates it
        /// atomically: the old set retires (still queryable), heads change state, the author language priors are rebuilt
        /// from the new labels, and a <c>classify.labelset</c> event announces it.
        /// </summary>
        private async Task<string?> RelabelAsync(JobContext job)
        {
            var ct = job.Cancellation;
            if (!int.TryParse(job.Job.SubjectId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)) throw new JobFailureException(ErrorClass.Permanent, "Bad label set id.");
            var set = LoadLabelset(id);
            // Activated, but stopped before the priors were rebuilt and the changes announced: only that is left.
            if (set?.State == "active" && State<PendingActivation>(PendingActivationKey) is { } unfinished && unfinished.Labelset == id)
            {
                await FinishActivationAsync(unfinished, job).ConfigureAwait(false);
                return JsonSerializer.Serialize(new { id, finished = true });
            }
            if (set == null || set.State != "building") return JsonSerializer.Serialize(new { id, skipped = set?.State ?? "missing" });
            if (set.EncoderVersion != Encoder.ModelVersion) throw new JobFailureException(ErrorClass.Permanent, $"Label set {id} was trained for encoder {set.EncoderVersion}, not {Encoder.ModelVersion}.");
            var sw = Stopwatch.StartNew();
            string? cursor = set.CursorItem;
            long done = 0;
            DrainContext dc;
            using (var corpus = Context.Stores.Corpus.OpenRead()) dc = NewDrainContext(corpus);
            while (sw.Elapsed < DrainBudget)
            {
                ct.ThrowIfCancellationRequested();
                var page = Vectors.Page(VectorSpaces.Message, Encoder.ModelVersion, cursor, 2_000);
                if (page.Count == 0) { await ActivateAsync(id, job).ConfigureAwait(false); return JsonSerializer.Serialize(new { id, activated = true, done }); }
                var current = LoadLabelset(id);
                if (current == null || current.State != "building") return JsonSerializer.Serialize(new { id, superseded = true, done });
                int written = await LabelAsync(page.Select(p => p.ItemId).ToList(), new[] { current }, dc, ct).ConfigureAwait(false);
                cursor = page[^1].ItemId;
                done += page.Count;
                await Context.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE classify_labelsets SET cursor_item=$c, items_done=items_done+$n WHERE labelset=$l",
                    ("$c", cursor), ("$n", page.Count), ("$l", id)), ct).ConfigureAwait(false);
                await job.ReportProgressAsync(new { labelset = id, done, written, cursor }).ConfigureAwait(false);
            }
            return JsonSerializer.Serialize(new { id, done, more = true });
        }

        private const string PendingActivationKey = "activation.pending";

        /// <summary>A label set that is active while what follows its activation is not done yet. <c>Previous</c>: the set it
        /// replaced, whose answers its own are compared with; null when there was none (or its changes were never announced).</summary>
        internal sealed record PendingActivation(int Labelset, int? Previous, long AtMs);

        private async Task ActivateAsync(int id, JobContext job)
        {
            var ct = job.Cancellation;
            long now = Context.Clock.NowMs;
            var set = LoadLabelset(id)!;
            var pending = await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                long? previous = c.Scalar<long?>(tx, "SELECT labelset FROM classify_labelsets WHERE state='active' ORDER BY labelset DESC LIMIT 1");
                // An earlier activation that never got as far as announcing: compared with it, its changes would be lost.
                if (c.Scalar<long>(tx, "SELECT COUNT(*) FROM classify_state WHERE key=$k", ("$k", PendingActivationKey)) > 0) previous = null;
                var mark = new PendingActivation(id, (int?)previous, now);
                c.Exec(tx, "INSERT OR REPLACE INTO classify_state(key, value_json, updated_at_ms) VALUES($k,$v,$t)",
                    ("$k", PendingActivationKey), ("$v", JsonSerializer.Serialize(mark, KernelJson.Options)), ("$t", now));
                c.Exec(tx, "UPDATE classify_labelsets SET state='retired' WHERE state='active'");
                c.Exec(tx, "UPDATE classify_labelsets SET state='active', completed_at_ms=$t WHERE labelset=$l", ("$t", now), ("$l", id));
                c.Exec(tx, "UPDATE classify_heads SET state='retired' WHERE state='active' AND kind<>'concept'");
                foreach (var h in set.Single.Values.Concat(set.ContextHeads.Values))
                    c.Exec(tx, "UPDATE classify_heads SET state='active' WHERE task=$t AND kind=$k AND version=$v",
                        ("$t", h.Task), ("$k", h.Kind.ToString().ToLowerInvariant()), ("$v", h.Version));
                return mark;
            }, ct).ConfigureAwait(false);
            await FinishActivationAsync(pending, job).ConfigureAwait(false);
        }

        /// <summary>What follows an activation. Repeated from the start when it was cut short; the prune waits for it, since the
        /// previous set's answers are read here.</summary>
        private async Task FinishActivationAsync(PendingActivation activation, JobContext job)
        {
            var ct = job.Cancellation;
            await AnnounceAsync(activation, job).ConfigureAwait(false);
            await Context.Events.PublishAsync("classify.labelset", new { labelset = activation.Labelset, activatedAtMs = activation.AtMs }, ct).ConfigureAwait(false);
            await Context.Jobs.EnqueueAsync(Job("prune", "stream", "labelsets", priority: 50), ct).ConfigureAwait(false);
            await RefreshHealthAsync(ct).ConfigureAwait(false);
            await Context.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM classify_state WHERE key=$k", ("$k", PendingActivationKey)), ct).ConfigureAwait(false);
        }

        /// <summary>Whether two packed label rows answer every task the same way (their probabilities always move a little).</summary>
        internal static bool SameAnswers(string? a, string? b)
        {
            if (a == b) return true;
            if (a == null || b == null) return false;
            static Dictionary<string, string> Answers(string codes) => LabelCodec.Decode(codes).Where(l => !l.Abstained).GroupBy(l => l.Task).ToDictionary(g => g.Key, g => g.First().Label, StringComparer.Ordinal);
            var x = Answers(a);
            var y = Answers(b);
            return x.Count == y.Count && x.All(kv => y.TryGetValue(kv.Key, out var other) && other == kv.Value);
        }

        /// <summary>
        /// Goes once through the newly active label set: recounts every author's answered languages under it (the N19 prior),
        /// and puts the messages it answers differently from the set it replaced in the outbox, so that the readers of labels
        /// look at those again and not at the whole archive.
        /// </summary>
        private async Task AnnounceAsync(PendingActivation activation, JobContext job)
        {
            var ct = job.Cancellation;
            int labelset = activation.Labelset;
            long seen = 0, announced = 0;
            var counts = new Dictionary<(string Author, string Lang), long>();
            string after = "";
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                List<(string Id, string Codes)> page;
                using (var intel = Context.Stores.Intel.OpenRead())
                    page = intel.Query(null, "SELECT message_id, codes FROM classify_message WHERE labelset=$l AND message_id > $a ORDER BY message_id LIMIT 5000",
                        r => (r.GetString(0), r.GetString(1)), ("$l", labelset), ("$a", after));
                if (page.Count == 0) break;
                after = page[^1].Id;
                Dictionary<string, string> authors;
                using (var corpus = Context.Stores.Corpus.OpenRead())
                    authors = corpus.QueryIn(null, "SELECT message_id, author_identity_id FROM messages WHERE message_id IN ({keys})", page.Select(p => p.Id).ToList(),
                        r => (r.GetString(0), r.GetString(1))).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
                foreach (var (mid, codes) in page)
                {
                    if (LabelCodec.Answer(codes, ClassificationTasks.Language.Id) is not { } lang || !authors.TryGetValue(mid, out var author)) continue;
                    counts[(author, lang)] = counts.GetValueOrDefault((author, lang)) + 1;
                }
                var before = new Dictionary<string, string>(StringComparer.Ordinal);
                if (activation.Previous is int previous)
                    using (var intel = Context.Stores.Intel.OpenRead())
                        before = intel.QueryInWith("SELECT message_id, codes FROM classify_message WHERE labelset=$l AND message_id IN ({keys})", page.Select(p => p.Id).ToList(),
                            r => (r.GetString(0), r.GetString(1)), ("$l", previous)).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
                var changed = page.Where(p => !SameAnswers(before.GetValueOrDefault(p.Id), p.Codes)).Select(p => p.Id).ToList();
                if (changed.Count > 0)
                    await Context.Stores.Intel.WriteAsync((c, tx) =>
                    {
                        using var outbox = new PreparedStatement(c, tx, "INSERT INTO classify_outbox(message_id, labelset, at_ms) VALUES($m,$l,$t)", "$m", "$l", "$t");
                        foreach (string mid in changed) outbox.Run(mid, labelset, Context.Clock.NowMs);
                    }, ct).ConfigureAwait(false);
                seen += page.Count;
                announced += changed.Count;
                await job.ReportProgressAsync(new { labelset, activated = true, compared = seen, changed = announced }).ConfigureAwait(false);
            }
            await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "DELETE FROM classify_author_lang");
                using var put = new PreparedStatement(c, tx, "INSERT INTO classify_author_lang(author_identity_id, lang, n) VALUES($a,$l,$n)", "$a", "$l", "$n");
                foreach (var ((author, lang), n) in counts) put.Run(author, lang, n);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Drops the rows of label sets older than the one most recently retired (A3: old labels stay queryable — the previous
        /// generation is kept for comparison; anything older is re-derivable from the stored heads and embeddings), with their
        /// detail rows in <c>labels</c>. The LLM's and Klives's own labels belong to no label set and stay.
        /// </summary>
        private async Task<string?> PruneAsync(JobContext job)
        {
            var ct = job.Cancellation;
            List<int> doomed;
            using (var intel = Context.Stores.Intel.OpenRead())
            {
                var retired = intel.Query(null, "SELECT labelset FROM classify_labelsets WHERE state IN ('retired','superseded') ORDER BY labelset DESC", r => (int)r.GetInt64(0));
                int? keep = intel.Scalar<long?>(null, "SELECT MAX(labelset) FROM classify_labelsets WHERE state='retired'") is long k ? (int)k : null;
                doomed = retired.Where(r => r != keep).ToList();
            }
            long deleted = 0;
            foreach (int ls in doomed)
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = await Context.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx,
                        "DELETE FROM classify_message WHERE labelset=$l AND message_id IN (SELECT message_id FROM classify_message WHERE labelset=$l LIMIT 5000)",
                        ("$l", ls)), ct).ConfigureAwait(false);
                    deleted += n;
                    if (n == 0) break;
                }
                await Context.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE classify_labelsets SET state='pruned' WHERE labelset=$l", ("$l", ls)), ct).ConfigureAwait(false);
            }
            long details = await PruneDetailsAsync(job).ConfigureAwait(false);
            return JsonSerializer.Serialize(new { pruned = doomed, deleted, details });
        }

        private const int PruneSlice = 50_000;

        /// <summary>
        /// Deletes the detail rows (<c>a2.ls&lt;n&gt;</c>) of every pruned label set, also of those pruned before this existed.
        /// No index names a row's label set, so the table is read once in slices of its row order, outside the writer; the
        /// rows found are then deleted by row id.
        /// </summary>
        private async Task<long> PruneDetailsAsync(JobContext job)
        {
            var ct = job.Cancellation;
            HashSet<string> doomed;
            long last;
            using (var intel = Context.Stores.Intel.OpenRead())
            {
                doomed = intel.Query(null, "SELECT labelset FROM classify_labelsets WHERE state='pruned'", r => DetailVersion((int)r.GetInt64(0))).ToHashSet(StringComparer.Ordinal);
                last = intel.Scalar<long?>(null, "SELECT MAX(rowid) FROM labels") ?? 0;
            }
            if (doomed.Count == 0) return 0;
            long deleted = 0;
            for (long after = 0; after < last; after += PruneSlice)
            {
                ct.ThrowIfCancellationRequested();
                List<(long Id, string Version)> rows;
                using (var intel = Context.Stores.Intel.OpenRead())
                    rows = intel.Query(null, "SELECT rowid, model_version FROM labels WHERE rowid > $a AND rowid <= $b AND +item_kind='message' AND substr(model_version,1,5)='a2.ls'",
                        r => (Id: r.GetInt64(0), Version: r.GetString(1)), ("$a", after), ("$b", after + PruneSlice)).Where(r => doomed.Contains(r.Version)).ToList();
                foreach (var part in rows.Chunk(5_000))
                    deleted += await Context.Stores.Intel.WriteAsync((c, tx) =>
                    {
                        int n = 0;
                        // The version is asked again: a row id freed in between may have been given to another label.
                        using var delete = new PreparedStatement(c, tx, "DELETE FROM labels WHERE rowid=$r AND model_version=$v", "$r", "$v");
                        foreach (var (id, version) in part) n += delete.Run(id, version);
                        return n;
                    }, ct).ConfigureAwait(false);
                await job.ReportProgressAsync(new { stage = "details", read = Math.Min(after + PruneSlice, last), rows = last, deleted }).ConfigureAwait(false);
            }
            return deleted;
        }

        /// <summary><c>labels.model_version</c> of the detail rows one label set wrote.</summary>
        internal static string DetailVersion(int labelset) => "a2.ls" + labelset.ToString(CultureInfo.InvariantCulture);
    }
}
