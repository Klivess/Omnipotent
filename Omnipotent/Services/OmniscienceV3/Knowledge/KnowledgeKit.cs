using System.Runtime.CompilerServices;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Knowledge.Evidence;
using Omnipotent.Services.OmniscienceV3.Knowledge.Retrieval;
using Omnipotent.Services.OmniscienceV3.Knowledge.Store;
using Omnipotent.Services.OmniscienceV3.Ml;
using Omnipotent.Services.OmniscienceV3.Modules;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;

namespace Omnipotent.Services.OmniscienceV3.Knowledge
{
    /// <summary>A second opinion on how a message was meant (plan A2: the irony/modality and dialogue-act ensembles, WS-C).</summary>
    public sealed record ModalityOpinion(string? Label, double NonLiteralProbability, double QuestionProbability, string ModelVersion);

    /// <summary>The A2 modality/dialogue-act ensemble's per-message opinion. Null when no model has labelled the message.</summary>
    public interface IModalityOracle
    {
        ModalityOpinion? Get(string messageId, int version);

        /// <summary>Opinions for many messages; messages no model labelled are left out. Oracles that can read in bulk override this.</summary>
        IReadOnlyDictionary<string, ModalityOpinion> GetMany(IReadOnlyCollection<(string MessageId, int Version)> messages)
        {
            var result = new Dictionary<string, ModalityOpinion>(StringComparer.Ordinal);
            foreach (var (id, version) in messages)
                if (!result.ContainsKey(id) && Get(id, version) is { } opinion) result[id] = opinion;
            return result;
        }
    }

    /// <summary>NLI over (quote, claim): does the quoted text entail, contradict or say nothing about the claim?</summary>
    public enum Entailment { Entails, Contradicts, Neutral }

    public interface IClaimEntailment
    {
        Task<(Entailment Verdict, double Probability)?> CheckAsync(string premise, string hypothesis, CancellationToken ct);
    }

    /// <summary>Text that came with a message but was not typed by its author: OCR of an image, a transcript, a caption.</summary>
    public sealed record AttachmentText(string AttachmentId, string MessageId, string MediaKind, string? Filename, string? Text, string TextKind);

    /// <summary>OCR, transcripts and captions per message (WS-A writes them; the default reads alt text and file names).</summary>
    public interface IAttachmentTextSource
    {
        IReadOnlyList<AttachmentText> For(IReadOnlyCollection<string> messageIds);
    }

    /// <summary>A person's IANA zone at an instant (plan T4, inferred per period by WS-C). Null = unknown: the stamp then says so.</summary>
    public interface IPersonZoneOracle
    {
        TimeZoneInfo? ZoneAt(string canonicalPersonId, long atMs);

        /// <summary>One person's zone as a function of the instant, for a caller with many of their messages: an oracle that
        /// must look the person up overrides this to do so once.</summary>
        Func<long, TimeZoneInfo?> ZoneOf(string canonicalPersonId) => atMs => ZoneAt(canonicalPersonId, atMs);
    }

    /// <summary>Whether a conversation is fiction (roleplay channel, A2 channel classifier). 0 when unknown.</summary>
    public interface IFictionOracle
    {
        double FictionProbability(string conversationId);
    }

    /// <summary>
    /// The services every knowledge module and tactic shares within one running engine: the assertion and gold-label stores,
    /// the corpus reader, hybrid retrieval, calibration, and the plug-in points other workstreams fill at integration
    /// (WS-C's shared encoder and A2 ensembles, WS-A's OCR/transcripts, the person-zone inference). Keyed by the kernel's
    /// <see cref="ModuleContext"/>, which is one object per engine, so two engines in one process (tests) never share state.
    /// </summary>
    public sealed class KnowledgeKit
    {
        private static readonly ConditionalWeakTable<ModuleContext, KnowledgeKit> kits = new();

        public static KnowledgeKit For(ModuleContext context) => kits.GetValue(context, c => new KnowledgeKit(c));

        private KnowledgeKit(ModuleContext context)
        {
            Context = context;
            Assertions = new AssertionStore(context.Stores, context.Clock);
            Gold = new GoldLabelStore(context.Stores, context.Clock);
            Corpus = new CorpusReader(context.Stores, context.Policy);
            // WS-C's classifier labels first (classify_message), the generic labels table when it has none (integration, Phase 3).
            Modality = new ClassifierModalityOracle(context.Stores, new LabelTableModalityOracle(context.Stores.Intel));
            // The kernel's shared encoder (null in kernels started without one); a test may set another.
            Encoder = context.Encoder;
            Media = new CorpusAttachmentTextSource(context.Stores);
            Fiction = new LabelTableFictionOracle(context.Stores.Intel);
            Zones = new SelfZoneOracle(Corpus, () => context.Settings.KlivesZone);
            Retriever = new HybridRetriever(context.Stores, Corpus, () => Encoder);
            Calibration = new Deduction.CalibrationStore(context.Stores.Intel, context.Clock);
        }

        public ModuleContext Context { get; }
        public AssertionStore Assertions { get; }
        public GoldLabelStore Gold { get; }
        public CorpusReader Corpus { get; }
        public HybridRetriever Retriever { get; }
        public Deduction.CalibrationStore Calibration { get; }

        /// <summary>WS-C's shared multilingual encoder (vector half of hybrid retrieval, semantic matching). Null until wired:
        /// retrieval then runs on full-text search alone and says so in its coverage.</summary>
        public IEmbeddingEncoder? Encoder { get; set; }
        public IModalityOracle Modality { get; set; }
        public IClaimEntailment? Entailment { get; set; }
        public IAttachmentTextSource Media { get; set; }
        public IPersonZoneOracle Zones { get; set; }
        public IFictionOracle Fiction { get; set; }
        /// <summary>WS-C's Explore engine (X11 explains a chart point from its drill records). Null until wired.</summary>
        public Kernel.Explore.IExploreEngine? Explore { get; set; }
        /// <summary>WS-C's stored translations (N19): evidence shows a foreign-language message with its translation beside it,
        /// as a reading aid; quotes stay the original. Null until wired.</summary>
        public Kernel.Modules.ITranslations? Translations { get; set; }
        /// <summary>WS-C's notices (the signals module): plan reminders (X48) and standing-question flips (X50) are handed to it,
        /// so they follow Klives's delivery rules (quiet hours, digest, push). Null until wired: they are then only published live.</summary>
        public Kernel.Modules.INoticeSink? Notices { get; set; }
    }

    /// <summary>Reads WS-C's per-message labels (intel.db <c>labels</c>, contract R7 #5) for the modality and dialogue-act tasks.</summary>
    public sealed class LabelTableModalityOracle : IModalityOracle
    {
        /// <summary>Label task names the A2 ensembles write (agreed contract with WS-C; see ws-b.md).</summary>
        public const string ModalityTask = "modality";
        public const string DialogueActTask = "dialogue_act";

        private readonly SqliteStore intel;

        public LabelTableModalityOracle(SqliteStore intel) => this.intel = intel;

        public ModalityOpinion? Get(string messageId, int version) => GetMany(new[] { (messageId, version) }).GetValueOrDefault(messageId);

        public IReadOnlyDictionary<string, ModalityOpinion> GetMany(IReadOnlyCollection<(string MessageId, int Version)> messages)
        {
            var result = new Dictionary<string, ModalityOpinion>(StringComparer.Ordinal);
            if (messages.Count == 0) return result;
            using var c = intel.OpenRead();
            var rows = c.QueryInWith("""
                SELECT item_id, item_version, task, label, probability, abstained, model_version FROM labels
                WHERE item_kind='message' AND item_id IN ({keys}) AND task IN ($m,$d)
                ORDER BY as_of_ms DESC
                """, messages.Select(m => m.MessageId).ToList(),
                r => (Item: (r.GetString(0), r.GetInt32(1)), Row: new LabelRow(r.GetString(2), r.GetStringOrNull(3), r.GetDoubleOrNull(4) ?? 0, r.GetInt32(5) == 1, r.GetString(6))),
                ("$m", ModalityTask), ("$d", DialogueActTask)).ToLookup(r => r.Item, r => r.Row);
            foreach (var item in messages)
                if (!result.ContainsKey(item.MessageId) && Opinion(rows[item].ToList()) is { } opinion) result[item.MessageId] = opinion;
            return result;
        }

        private readonly record struct LabelRow(string Task, string? Label, double P, bool Abstained, string Version);

        /// <summary>The opinion of one message version's labels, newest first.</summary>
        private static ModalityOpinion? Opinion(IReadOnlyList<LabelRow> rows)
        {
            if (rows.Count == 0) return null;
            var modality = rows.FirstOrDefault(r => r.Task == ModalityTask && !r.Abstained);
            var act = rows.FirstOrDefault(r => r.Task == DialogueActTask && !r.Abstained);
            double nonLiteral = modality.Label == null ? 0 : modality.Label == Store.Modality.Literal ? 1 - modality.P : modality.P;
            double question = act.Label == null ? 0 : act.Label == "question" ? act.P : 1 - act.P;
            if (modality.Label == null && act.Label == null) return null;
            return new ModalityOpinion(modality.Label, nonLiteral, act.Label == null ? 0 : question, modality.Version ?? act.Version ?? "");
        }
    }

    /// <summary>Reads the A2 channel classifier's fiction label for a conversation (task <c>conversation_fiction</c>).</summary>
    public sealed class LabelTableFictionOracle : IFictionOracle
    {
        public const string Task = "conversation_fiction";
        private readonly SqliteStore intel;

        public LabelTableFictionOracle(SqliteStore intel) => this.intel = intel;

        public double FictionProbability(string conversationId)
        {
            using var c = intel.OpenRead();
            var row = c.Query(null, "SELECT label, probability, abstained FROM labels WHERE item_kind='conversation' AND item_id=$i AND task=$t ORDER BY as_of_ms DESC LIMIT 1",
                r => (Label: r.GetStringOrNull(0), P: r.GetDoubleOrNull(1) ?? 0, Abstained: r.GetInt32(2) == 1), ("$i", conversationId), ("$t", Task)).FirstOrDefault();
            if (row.Label == null || row.Abstained) return 0;
            return row.Label == "fiction" ? row.P : 1 - row.P;
        }
    }

    /// <summary>Until WS-C infers zones per person and period, only Klives's own zone is known (his setting).</summary>
    public sealed class SelfZoneOracle : IPersonZoneOracle
    {
        private readonly CorpusReader corpus;
        private readonly Func<TimeZoneInfo> klivesZone;

        public SelfZoneOracle(CorpusReader corpus, Func<TimeZoneInfo> klivesZone)
        {
            this.corpus = corpus;
            this.klivesZone = klivesZone;
        }

        public TimeZoneInfo? ZoneAt(string canonicalPersonId, long atMs) => corpus.IsSelf(canonicalPersonId) ? klivesZone() : null;

        public Func<long, TimeZoneInfo?> ZoneOf(string canonicalPersonId)
        {
            var zone = ZoneAt(canonicalPersonId, 0); // the same at every instant
            return _ => zone;
        }
    }
}
