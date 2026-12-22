using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;

namespace Omnipotent.Services.OmniscienceV3.Storage.Legacy
{
    /// <summary>One validity interval of a name (or avatar hash) of an identity.</summary>
    public sealed record NameInterval(string Kind, string Value, long ValidFromMs, long? ValidToMs);

    /// <summary>
    /// Turns v2's identity history (old → new pairs with a change time, plus the current value) into validity
    /// intervals, so "what was their name in March" has an answer (plan T5).
    /// </summary>
    public static class NameTimeline
    {
        public static IReadOnlyList<NameInterval> Build(string kind, long firstSeenMs, string? current, IEnumerable<(long AtMs, string? Old, string? New)> changes)
        {
            var ordered = changes.OrderBy(c => c.AtMs).ToList();
            var result = new List<NameInterval>();
            long start = ordered.Count > 0 ? Math.Min(firstSeenMs, ordered[0].AtMs) : firstSeenMs;
            string? value = ordered.Count > 0 ? ordered[0].Old : current;
            foreach (var ch in ordered)
            {
                // Zero-length intervals (a change at the very instant the identity was first seen) are dropped.
                if (!string.IsNullOrEmpty(value) && ch.AtMs > start) result.Add(new NameInterval(kind, value, start, ch.AtMs));
                start = ch.AtMs;
                value = ch.New;
            }
            string? last = !string.IsNullOrEmpty(current) ? current : value;
            if (!string.IsNullOrEmpty(last)) result.Add(new NameInterval(kind, last, start, null));
            // Two changes in the same millisecond: the later one wins that instant.
            return result.GroupBy(i => i.ValidFromMs).Select(g => g.Last()).OrderBy(i => i.ValidFromMs).ToList();
        }
    }

    public sealed partial class LegacyImporter
    {
        private static readonly Dictionary<string, string> HistoryFieldToKind = new(StringComparer.Ordinal)
        {
            ["username"] = "username",
            ["display_name"] = "display",
            ["bio"] = "bio",
            ["custom_status"] = "custom_status",
        };

        // ── sources ──────────────────────────────────────────────────────────────

        private sealed record LegacySource(string Id, string Platform, string? Label, byte[]? Token, string? SelfUserId, string? Status,
            string? StatusMessage, object? AddedAt, object? LastEventAt);

        private async Task ImportSourcesAsync(LegacyDatabase legacy, Context ctx, LegacyImportReport report, CancellationToken ct)
        {
            const string table = "harvest_sources";
            var rows = ReadAll(legacy, table,
                $"source_id, platform, {legacy.ColumnOrNull(table, "label")}, {legacy.ColumnOrNull(table, "token_encrypted")}, " +
                $"{legacy.ColumnOrNull(table, "self_platform_user_id")}, {legacy.ColumnOrNull(table, "status")}, " +
                $"{legacy.ColumnOrNull(table, "last_status_message")}, {legacy.ColumnOrNull(table, "added_at")}, {legacy.ColumnOrNull(table, "last_event_at")}",
                // Ordinal 0 is the rowid ReadAll prepends.
                r => new LegacySource(r.Text(1) ?? "", r.Text(2) ?? "", r.Text(3), r.IsDBNull(4) ? null : r.GetValue(4) as byte[],
                    r.Text(5), r.Text(6), r.Text(7), r.Raw(8), r.Raw(9)));

            // Secrets are probed outside the writer; only the verdict is kept.
            var probes = rows.ToDictionary(x => x.Row.Id, x => LegacySecrets.Probe(x.Row.Token), StringComparer.Ordinal);
            foreach (var (_, s) in rows)
            {
                if (!string.IsNullOrWhiteSpace(s.SelfUserId) && !string.IsNullOrWhiteSpace(s.Platform))
                    ctx.SelfIdentities.Add(CorpusIds.Identity(s.Platform, s.SelfUserId));
                string verdict = probes[s.Id];
                if (verdict is LegacySecrets.NotDecryptable or LegacySecrets.Unavailable)
                    report.Notes.Add($"Source {s.Id} ({s.Platform}): its stored token is {verdict} on this machine; re-add it before v3 uses this source.");
            }

            var tr = report.Table(table);
            long now = clock.NowMs;
            var counts = await stores.Corpus.WriteAsync((c, tx) =>
            {
                var bc = new BatchCounts();
                // The synthetic source every migrated row is attributed to (v2 did not record which account captured what).
                int added = c.Exec(tx, """
                    INSERT OR IGNORE INTO sources(source_id, platform, kind, label, status, rank, created_at_ms, updated_at_ms)
                    VALUES($id,'omniscience','legacy','Omniscience v2 migration','active',0,$now,$now)
                    """, ("$id", CorpusIds.LegacySourceId), ("$now", now));
                if (added == 1) bc += new BatchCounts(1, 0, 0, 0);
                foreach (var (rowid, s) in rows)
                {
                    if (string.IsNullOrWhiteSpace(s.Id) || string.IsNullOrWhiteSpace(s.Platform))
                    {
                        if (Quarantine(c, tx, table, rowid.ToString(), "missing source id or platform", new { s.Id, s.Platform, s.Label }, now)) bc += new BatchCounts(0, 0, 0, 1);
                        continue;
                    }
                    long created = Ms(s.AddedAt, now);
                    long updated = Ms(s.LastEventAt, created);
                    var existing = c.Query(tx, "SELECT label, self_platform_user_id, status, status_detail, secret_blob FROM sources WHERE source_id=$id",
                        r => (Label: r.GetStringOrNull(0), Self: r.GetStringOrNull(1), Status: r.GetStringOrNull(2), Detail: r.GetStringOrNull(3),
                              Blob: r.IsDBNull(4) ? null : (byte[])r.GetValue(4)), ("$id", s.Id)).FirstOrDefault();
                    string status = s.Status ?? "unknown";
                    if (existing == default)
                    {
                        c.Exec(tx, """
                            INSERT INTO sources(source_id, platform, kind, label, self_platform_user_id, secret_blob, status, status_detail, rank, created_at_ms, updated_at_ms)
                            VALUES($id,$p,$k,$l,$self,$blob,$st,$sd,10,$c,$u)
                            """, ("$id", s.Id), ("$p", s.Platform.ToLowerInvariant()), ("$k", s.Platform.ToLowerInvariant() + "-account"), ("$l", s.Label),
                            ("$self", s.SelfUserId), ("$blob", s.Token), ("$st", status), ("$sd", s.StatusMessage), ("$c", created), ("$u", updated));
                        bc += new BatchCounts(1, 0, 0, 0);
                    }
                    else if (existing.Label != s.Label || existing.Self != s.SelfUserId || existing.Status != status || existing.Detail != s.StatusMessage
                             || !(existing.Blob ?? Array.Empty<byte>()).AsSpan().SequenceEqual(s.Token ?? Array.Empty<byte>()))
                    {
                        c.Exec(tx, """
                            UPDATE sources SET label=$l, self_platform_user_id=$self, secret_blob=$blob, status=$st, status_detail=$sd, updated_at_ms=$u
                            WHERE source_id=$id
                            """, ("$id", s.Id), ("$l", s.Label), ("$self", s.SelfUserId), ("$blob", s.Token), ("$st", status), ("$sd", s.StatusMessage), ("$u", Math.Max(updated, now)));
                        bc += new BatchCounts(0, 1, 0, 0);
                    }
                    else bc += new BatchCounts(0, 0, 1, 0);
                }
                return bc;
            }, ct).ConfigureAwait(false);
            tr.Add(counts, rows.Count);
        }

        // ── persons, merges, canonical map ───────────────────────────────────────

        private sealed record LegacyPerson(string Id, string? DisplayName, string? Notes, object? CreatedAt, object? UpdatedAt, string? MergedInto, string? Tier);

        /// <summary>The reason a v2 merge row is given when the importer closes it because v2 unmerged (or re-pointed) the person.</summary>
        public const string UnmergedInV2Reason = "merged in Omniscience v2; unmerged there";

        private async Task ImportPersonsAsync(LegacyDatabase legacy, Context ctx, LegacyImportReport report, CancellationToken ct)
        {
            const string table = "persons";
            var rows = ReadAll(legacy, table,
                $"person_id, {legacy.ColumnOrNull(table, "display_name")}, {legacy.ColumnOrNull(table, "notes")}, {legacy.ColumnOrNull(table, "created_at")}, " +
                $"{legacy.ColumnOrNull(table, "updated_at")}, {legacy.ColumnOrNull(table, "merged_into_person_id")}, {legacy.ColumnOrNull(table, "tier")}",
                r => new LegacyPerson(r.Text(1) ?? "", r.Text(2), r.Text(3), r.Raw(4), r.Raw(5), NullIfBlank(r.Text(6)), r.Text(7)));

            var valid = rows.Where(x => !string.IsNullOrWhiteSpace(x.Row.Id)).ToList();
            var chains = MergeChains.Resolve(valid.ToDictionary(x => x.Row.Id, x => x.Row.MergedInto == x.Row.Id ? null : x.Row.MergedInto, StringComparer.Ordinal));
            foreach (var (id, root) in chains.Canonical) ctx.Canonical[id] = root;
            foreach (var cycle in chains.Cycles) report.Notes.Add($"Merge cycle among persons {string.Join(" → ", cycle)}; resolved to {cycle.Min(StringComparer.Ordinal)}.");
            foreach (var d in chains.DanglingLinks) report.Notes.Add($"Person {d} was merged into a person that does not exist; kept as its own person.");
            ctx.Persons.Clear();
            foreach (var (_, p) in valid)
                if (!ctx.PersonForgotten(p.Id)) ctx.Persons[p.Id] = p;
            // v2's own direct links, as they are written into person_merges.
            var v2Links = valid.ToDictionary(x => x.Row.Id,
                x => x.Row.MergedInto == x.Row.Id || chains.DanglingLinks.Contains(x.Row.Id) ? null : x.Row.MergedInto, StringComparer.Ordinal);

            var tr = report.Table(table);
            // Compared outside the writer first: nearly every tail finds nobody new or changed and leaves the writer alone.
            PeopleInV3 seen;
            using (var corpus = stores.Corpus.OpenRead()) seen = PeopleInV3.Load(corpus, null);
            if (valid.Count == rows.Count && valid.All(x => ctx.PersonForgotten(x.Row.Id) || !seen.Due(x.Row.Id, NullIfBlank(x.Row.DisplayName), v2Links[x.Row.Id])))
            {
                KeepCanonical(ctx, seen.Canonical);
                tr.Add(new BatchCounts(0, 0, rows.Count, 0), rows.Count);
                return;
            }

            long now = clock.NowMs;
            var counts = await stores.Corpus.WriteAsync((c, tx) =>
            {
                var bc = new BatchCounts();
                var v3 = PeopleInV3.Load(c, tx);
                var canonicalNow = v3.Canonical;
                // People whose canonical id must be worked out again: new to v3, or v2 changed their merge.
                var recompute = new HashSet<string>(StringComparer.Ordinal);

                using var insertPerson = new PreparedStatement(c, tx,
                    "INSERT INTO persons(person_id, created_at_ms, display_name, is_self) VALUES($id,$c,$n,0)", "$id", "$c", "$n");
                foreach (var (rowid, p) in rows)
                {
                    if (string.IsNullOrWhiteSpace(p.Id))
                    {
                        if (Quarantine(c, tx, table, rowid.ToString(), "person without an id", p, now)) bc += new BatchCounts(0, 0, 0, 1);
                        continue;
                    }
                    if (ctx.PersonForgotten(p.Id)) { bc += new BatchCounts(0, 0, 1, 0); continue; } // forgotten: never brought back
                    string? name = NullIfBlank(p.DisplayName);
                    if (!v3.Names.TryGetValue(p.Id, out var oldName))
                    {
                        insertPerson.Run(p.Id, Ms(p.CreatedAt, now), name);
                        Change(c, tx, now, ChangeKinds.PersonCreate, p.Id, p.Id, null);
                        bc += new BatchCounts(1, 0, 0, 0);
                    }
                    else if (oldName != name)
                    {
                        c.Exec(tx, "UPDATE persons SET display_name=$n WHERE person_id=$id", ("$n", name), ("$id", p.Id));
                        Change(c, tx, now, ChangeKinds.PersonCreate, p.Id, p.Id, null);
                        bc += new BatchCounts(0, 1, 0, 0);
                    }
                    else bc += new BatchCounts(0, 0, 1, 0);

                    // Merge record: v2's direct link (not the resolved root) is what Klives decided there. It is applied only
                    // when v2 changed it since the last read; merges and unmerges made in v3 are never undone or redone here.
                    string? target = v2Links[p.Id];
                    if (v3.MergeDue(p.Id, target))
                    {
                        if (c.Exec(tx, "UPDATE person_merges SET undone_at_ms=$n, reason=$r WHERE from_person_id=$f AND actor=$a AND undone_at_ms IS NULL",
                                ("$n", now), ("$r", UnmergedInV2Reason), ("$f", p.Id), ("$a", LegacyActor)) > 0)
                            recompute.Add(p.Id);
                        // A person merged elsewhere in v3 keeps that merge: v3's decision is the newer one.
                        if (target != null && !v3.MergedInV3.Contains(p.Id))
                        {
                            c.Exec(tx, "INSERT INTO person_merges(from_person_id, into_person_id, merged_at_ms, actor, reason) VALUES($f,$i,$t,$a,'merged in Omniscience v2')",
                                ("$f", p.Id), ("$i", target), ("$t", Ms(p.UpdatedAt, now)), ("$a", LegacyActor));
                            recompute.Add(p.Id);
                        }
                    }
                    if (!canonicalNow.ContainsKey(p.Id)) recompute.Add(p.Id);
                }

                if (recompute.Count > 0) WriteCanonical(c, tx, ctx, v2Links, recompute, canonicalNow, now);
                KeepCanonical(ctx, canonicalNow);
                return bc;
            }, ct).ConfigureAwait(false);
            tr.Add(counts, rows.Count);
        }

        private static void KeepCanonical(Context ctx, Dictionary<string, string> canonicalNow)
        {
            ctx.CanonicalInV3.Clear();
            foreach (var (person, canonical) in canonicalNow) ctx.CanonicalInV3[person] = canonical;
        }

        /// <summary>v3's people, their merges and canonical ids, as v2's persons are compared with them.</summary>
        private sealed class PeopleInV3
        {
            /// <summary>Person id → display name.</summary>
            public Dictionary<string, string?> Names { get; private init; } = null!;
            public Dictionary<string, string> Canonical { get; private init; } = null!;
            /// <summary>People with an open merge that was made in v3.</summary>
            public HashSet<string> MergedInV3 { get; private init; } = null!;
            /// <summary>People with an open merge that came from v2.</summary>
            private HashSet<string> MergedByV2 { get; init; } = null!;
            /// <summary>What v2 said about a person the last time it was read: its own newest merge row (by actor). One this importer
            /// closed because v2 unmerged (<see cref="UnmergedInV2Reason"/>) says "not merged"; any other closed one was undone in v3.</summary>
            private Dictionary<string, string?> SaidByV2 { get; init; } = null!;

            public static PeopleInV3 Load(SqliteConnection c, SqliteTransaction? tx)
            {
                var merges = c.Query(tx, "SELECT from_person_id, into_person_id, actor, reason, undone_at_ms FROM person_merges ORDER BY merge_id",
                    r => (From: r.GetString(0), Into: r.GetString(1), ByV2: r.GetString(2) == LegacyActor, Reason: r.GetStringOrNull(3), Open: r.IsDBNull(4)));
                return new PeopleInV3
                {
                    Names = c.Query(tx, "SELECT person_id, display_name FROM persons", r => (r.GetString(0), r.GetStringOrNull(1)))
                        .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal),
                    Canonical = c.Query(tx, "SELECT person_id, canonical_id FROM person_canonical", r => (r.GetString(0), r.GetString(1)))
                        .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal),
                    MergedInV3 = merges.Where(m => !m.ByV2 && m.Open).Select(m => m.From).ToHashSet(StringComparer.Ordinal),
                    MergedByV2 = merges.Where(m => m.ByV2 && m.Open).Select(m => m.From).ToHashSet(StringComparer.Ordinal),
                    SaidByV2 = merges.Where(m => m.ByV2).GroupBy(m => m.From, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Last() is var m && !m.Open && m.Reason == UnmergedInV2Reason ? null : g.Last().Into, StringComparer.Ordinal),
                };
            }

            /// <summary>v2 changed whom it merged this person into since the last read, and v3 has something to change for it.</summary>
            public bool MergeDue(string id, string? target) =>
                target != SaidByV2.GetValueOrDefault(id) && (MergedByV2.Contains(id) || (target != null && !MergedInV3.Contains(id)));

            public bool Due(string id, string? name, string? target) =>
                !Names.TryGetValue(id, out var known) || known != name || !Canonical.ContainsKey(id) || MergeDue(id, target);
        }

        /// <summary>
        /// Works out the canonical id of everyone connected to <paramref name="seeds"/> (by an open merge or a shared canonical
        /// id) and writes the ones that changed. Where the open merges among them are exactly v2's own links, v2's resolution
        /// stands (its cycles included); once v3 has merged or unmerged any of them, the open merges are replayed in order, as
        /// an unmerge does, so what Klives decided in v3 is kept.
        /// </summary>
        private static void WriteCanonical(SqliteConnection c, SqliteTransaction tx, Context ctx, IReadOnlyDictionary<string, string?> v2Links, HashSet<string> seeds,
            Dictionary<string, string> canonicalNow, long now)
        {
            var open = c.Query(tx, "SELECT from_person_id, into_person_id, actor FROM person_merges WHERE undone_at_ms IS NULL ORDER BY merged_at_ms, merge_id",
                r => (From: r.GetString(0), Into: r.GetString(1), Actor: r.GetString(2)));
            var links = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var mergesFrom = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            void Link(string a, string b)
            {
                if (a == b) return;
                if (!links.TryGetValue(a, out var la)) links[a] = la = new List<string>();
                la.Add(b);
                if (!links.TryGetValue(b, out var lb)) links[b] = lb = new List<string>();
                lb.Add(a);
            }
            for (int i = 0; i < open.Count; i++)
            {
                Link(open[i].From, open[i].Into);
                if (!mergesFrom.TryGetValue(open[i].From, out var list)) mergesFrom[open[i].From] = list = new List<int>();
                list.Add(i);
            }
            foreach (var (person, canonical) in canonicalNow) Link(person, canonical);

            var done = new HashSet<string>(StringComparer.Ordinal);
            foreach (var seed in seeds)
            {
                if (!done.Add(seed)) continue;
                var component = new List<string> { seed };
                for (int k = 0; k < component.Count; k++)
                    if (links.TryGetValue(component[k], out var next))
                        foreach (var n in next)
                            if (done.Add(n)) component.Add(n);
                var members = component.ToHashSet(StringComparer.Ordinal);
                var merges = component.SelectMany(p => mergesFrom.GetValueOrDefault(p) ?? new List<int>()).Where(i => members.Contains(open[i].Into)).Order().Select(i => open[i]).ToList();

                var openTarget = merges.GroupBy(m => m.From, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count() == 1 ? g.First().Into : null, StringComparer.Ordinal);
                bool asV2Says = merges.All(m => m.Actor == LegacyActor)
                                && component.All(p => openTarget.TryGetValue(p, out var into) ? into != null && v2Links.GetValueOrDefault(p) == into : v2Links.GetValueOrDefault(p) == null);
                Func<string, string> rootOf;
                if (asV2Says) rootOf = p => ctx.Canonical.GetValueOrDefault(p, p);
                else
                {
                    var parent = component.ToDictionary(p => p, p => p, StringComparer.Ordinal);
                    string Find(string p)
                    {
                        while (parent[p] != p) p = parent[p];
                        return p;
                    }
                    foreach (var m in merges)
                    {
                        string from = Find(m.From), into = Find(m.Into);
                        if (from != into) parent[from] = into;
                    }
                    rootOf = Find;
                }

                foreach (var person in component)
                {
                    if (ctx.PersonForgotten(person)) continue;
                    string root = rootOf(person);
                    canonicalNow.TryGetValue(person, out var current);
                    if (current == root) continue;
                    c.Exec(tx, "INSERT INTO person_canonical(person_id, canonical_id) VALUES($p,$c) ON CONFLICT(person_id) DO UPDATE SET canonical_id=excluded.canonical_id",
                        ("$p", person), ("$c", root));
                    canonicalNow[person] = root;
                    if (current != null || root != person) Change(c, tx, now, ChangeKinds.PersonMerge, person, root, null);
                }
            }
        }

        // ── identities and their names ───────────────────────────────────────────

        private sealed record LegacyIdentity(string Id, string? PersonId, string? Platform, string? PlatformUserId, string? Username, string? DisplayName,
            string? Bio, object? FirstSeen, object? LastSeen);

        private sealed record LegacyHistory(long Rowid, string IdentityId, string Field, string? Old, string? New, long AtMs);

        private async Task ImportIdentitiesAsync(LegacyDatabase legacy, Context ctx, LegacyImportReport report, Func<LegacyProgress, Task>? progress, CancellationToken ct)
        {
            const string table = "platform_identities";
            // Alternative names after the cursor: v2 only ever adds rows (its upsert keeps the row and its first sighting).
            // Read before the identities, so every name read belongs to an identity that is read too.
            const string altTable = "identity_alt_names";
            long altCursor = Cursor(altTable);
            var altNames = legacy.HasTable(altTable)
                ? legacy.Connection.Query(null, $"SELECT rowid, identity_id, alt_name, {legacy.ColumnOrNull(altTable, "source")}, {legacy.ColumnOrNull(altTable, "first_seen")} FROM {altTable} WHERE rowid > $c ORDER BY rowid",
                    r => (Rowid: r.GetInt64(0), Identity: r.Text(1) ?? "", Name: r.Text(2), Source: r.Text(3), FirstSeen: r.Raw(4)), ("$c", altCursor))
                : new List<(long Rowid, string Identity, string? Name, string? Source, object? FirstSeen)>();
            long altLast = altNames.Count == 0 ? altCursor : altNames[^1].Rowid;
            ctx.ParticipantsUpTo = legacy.MaxRowid("conversation_participants");
            var rows = ReadAll(legacy, table,
                $"identity_id, person_id, platform, platform_user_id, {legacy.ColumnOrNull(table, "platform_username")}, {legacy.ColumnOrNull(table, "display_name")}, " +
                $"{legacy.ColumnOrNull(table, "bio")}, {legacy.ColumnOrNull(table, "first_seen")}, {legacy.ColumnOrNull(table, "last_seen")}",
                r => new LegacyIdentity(r.Text(1) ?? "", r.Text(2), r.Text(3), r.Text(4), r.Text(5), r.Text(6), r.Text(7), r.Raw(8), r.Raw(9)));

            foreach (var (_, i) in rows)
            {
                if (string.IsNullOrWhiteSpace(i.Id)) continue;
                // A forgotten identity is recognised by its platform id, or by belonging to a forgotten person.
                bool known = !string.IsNullOrWhiteSpace(i.Platform) && !string.IsNullOrWhiteSpace(i.PlatformUserId);
                if ((known && ctx.Gone.Identities.Contains(CorpusIds.Identity(i.Platform!, i.PlatformUserId!))) || ctx.PersonForgotten(NullIfBlank(i.PersonId)))
                {
                    ctx.ForgottenIdentities.Add(i.Id);
                    continue;
                }
                if (!known || string.IsNullOrWhiteSpace(i.PersonId)) continue;
                string v3Id = CorpusIds.Identity(i.Platform!, i.PlatformUserId!);
                ctx.Identities[i.Id] = (v3Id, i.PersonId, i.Platform.Trim().ToLowerInvariant());
                ctx.PersonByIdentity[v3Id] = i.PersonId;
            }

            // Identity history after the cursor (all of it on the first run), read outside the writer.
            const string historyTable = "identity_history";
            long historyCursor = Cursor(historyTable);
            var history = legacy.HasTable(historyTable)
                ? legacy.Connection.Query(null, "SELECT rowid, identity_id, field, old_value, new_value, changed_at FROM identity_history WHERE rowid > $c ORDER BY rowid",
                        r => new LegacyHistory(r.GetInt64(0), r.Text(1) ?? "", r.Text(2) ?? "", r.Text(3), r.Text(4), Ms(r.Raw(5), 0)), ("$c", historyCursor))
                : new List<LegacyHistory>();
            var historyByIdentity = history.GroupBy(h => h.IdentityId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            long historyLast = history.Count == 0 ? historyCursor : history[^1].Rowid;

            // Which names v3 has open, read outside the writer: the tail runs every two minutes and must not probe every
            // identity's names while it holds the one corpus writer.
            // For the same reason the rows are compared here, and only new and changed ones go to the writer.
            const string identitySql = "SELECT identity_id, person_id, first_seen_ms, last_seen_ms FROM identities";
            static (string Id, string Person, long First, long Last) ReadIdentity(SqliteDataReader r) => (r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3));
            long now = clock.NowMs;
            HashSet<(string Identity, string Kind)> openNames;
            List<(long Rowid, LegacyIdentity Row)> pending;
            bool selfDue;
            using (var corpus = stores.Corpus.OpenRead())
            {
                openNames = corpus.Query(null, "SELECT identity_id, name_kind FROM identity_names WHERE valid_to_ms IS NULL AND name_kind IN ('username','display','bio')",
                    r => (r.GetString(0), r.GetString(1))).ToHashSet();
                var seen = corpus.Query(null, identitySql, ReadIdentity).ToDictionary(x => x.Id, StringComparer.Ordinal);
                bool Due(LegacyIdentity i)
                {
                    if (ctx.ForgottenIdentities.Contains(i.Id)) return false; // forgotten: no row, no quarantine
                    if (!ctx.Identities.TryGetValue(i.Id, out var mapped) || !seen.TryGetValue(mapped.IdentityId, out var cur)) return true;
                    long first = Ms(i.FirstSeen, now);
                    return cur.Person != i.PersonId || first < cur.First || Math.Max(first, Ms(i.LastSeen, first)) > cur.Last || historyByIdentity.ContainsKey(i.Id)
                           || new[] { ("username", i.Username), ("display", i.DisplayName), ("bio", i.Bio) }.Any(n => NullIfBlank(n.Item2) != null && !openNames.Contains((mapped.IdentityId, n.Item1)));
                }
                pending = rows.Where(x => Due(x.Row)).ToList();
                selfDue = ctx.SelfIdentities.Any(self => seen.TryGetValue(self, out var i)
                    && corpus.Scalar<long>(null, "SELECT COUNT(*) FROM persons WHERE person_id IN ($p,$r) AND is_self=0", ("$p", i.Person), ("$r", ctx.CanonicalOf(i.Person))) > 0);
            }

            var tr = report.Table(table);
            var htr = report.Table(historyTable);
            var unchanged = new BatchCounts(0, 0, rows.Count - pending.Count, 0);
            if (pending.Count == 0 && history.Count == 0 && altNames.Count == 0 && !selfDue)
            {
                tr.Add(unchanged, rows.Count);
                return;
            }
            var counts = await stores.Corpus.WriteAsync((c, tx) =>
            {
                var bc = unchanged;
                using var insertIdentity = new PreparedStatement(c, tx,
                    "INSERT INTO identities(identity_id, platform, platform_user_id, person_id, kind, first_seen_ms, last_seen_ms) VALUES($id,$p,$u,$person,'user',$f,$l)",
                    "$id", "$p", "$u", "$person", "$f", "$l");
                using var insertName = new PreparedStatement(c, tx,
                    "INSERT OR IGNORE INTO identity_names(identity_id, name_kind, value, valid_from_ms, valid_to_ms, source_kind) VALUES($id,$k,$v,$f,$t,'legacy')",
                    "$id", "$k", "$v", "$f", "$t");
                using var insertAvatar = new PreparedStatement(c, tx,
                    "INSERT OR IGNORE INTO identity_avatars(identity_id, avatar_hash, valid_from_ms, valid_to_ms) VALUES($id,$h,$f,$t)",
                    "$id", "$h", "$f", "$t");

                foreach (var (rowid, i) in pending)
                {
                    if (string.IsNullOrWhiteSpace(i.Id) || string.IsNullOrWhiteSpace(i.Platform) || string.IsNullOrWhiteSpace(i.PlatformUserId) || string.IsNullOrWhiteSpace(i.PersonId))
                    {
                        if (Quarantine(c, tx, table, rowid.ToString(), "identity without platform, user id or person", i, now)) bc += new BatchCounts(0, 0, 0, 1);
                        continue;
                    }
                    var (v3Id, personId, platform) = ctx.Identities[i.Id];
                    long first = Ms(i.FirstSeen, now);
                    long last = Math.Max(first, Ms(i.LastSeen, first));
                    string? canonical = ctx.CanonicalOf(personId);
                    historyByIdentity.TryGetValue(i.Id, out var changes);
                    changes ??= new List<LegacyHistory>();

                    var cur = c.Query(tx, identitySql + " WHERE identity_id=$id", ReadIdentity, ("$id", v3Id)).FirstOrDefault();
                    if (cur.Id == null)
                    {
                        insertIdentity.Run(v3Id, platform, i.PlatformUserId!.Trim(), personId, first, last);
                        foreach (var (kind, current) in new[] { ("username", i.Username), ("display", i.DisplayName), ("bio", i.Bio) })
                        {
                            string field = HistoryFieldToKind.First(kv => kv.Value == kind).Key;
                            foreach (var n in NameTimeline.Build(kind, first, NullIfBlank(current),
                                         changes.Where(h => h.Field == field).Select(h => (h.AtMs, NullIfBlank(h.Old), NullIfBlank(h.New)))))
                                insertName.Run(v3Id, n.Kind, n.Value, n.ValidFromMs, n.ValidToMs);
                        }
                        foreach (var n in NameTimeline.Build("custom_status", first, null,
                                     changes.Where(h => h.Field == "custom_status").Select(h => (h.AtMs, NullIfBlank(h.Old), NullIfBlank(h.New)))))
                            insertName.Run(v3Id, n.Kind, n.Value, n.ValidFromMs, n.ValidToMs);
                        foreach (var a in NameTimeline.Build("avatar", first, null,
                                     changes.Where(h => h.Field == "avatar").Select(h => (h.AtMs, NullIfBlank(h.Old), NullIfBlank(h.New)))))
                            insertAvatar.Run(v3Id, a.Value, a.ValidFromMs, a.ValidToMs);
                        Change(c, tx, now, ChangeKinds.IdentityUpsert, v3Id, canonical, null);
                        bc += new BatchCounts(1, 0, 0, 0);
                        continue;
                    }

                    bool changed = false;
                    if (cur.Person != personId || last > cur.Last || first < cur.First)
                    {
                        c.Exec(tx, "UPDATE identities SET person_id=$p, first_seen_ms=MIN(first_seen_ms,$f), last_seen_ms=MAX(last_seen_ms,$l) WHERE identity_id=$id",
                            ("$p", personId), ("$f", first), ("$l", last), ("$id", v3Id));
                        changed = cur.Person != personId;
                    }
                    // New history rows for a known identity: close the open interval and open the new value.
                    foreach (var h in changes.OrderBy(h => h.AtMs).ThenBy(h => h.Rowid))
                    {
                        if (h.Field == "avatar")
                        {
                            c.Exec(tx, "UPDATE identity_avatars SET valid_to_ms=$t WHERE identity_id=$id AND valid_to_ms IS NULL AND valid_from_ms < $t", ("$t", h.AtMs), ("$id", v3Id));
                            if (NullIfBlank(h.New) is { } hash) insertAvatar.Run(v3Id, hash, h.AtMs, null);
                            changed = true;
                            continue;
                        }
                        if (!HistoryFieldToKind.TryGetValue(h.Field, out var kind)) continue;
                        c.Exec(tx, "UPDATE identity_names SET valid_to_ms=$t WHERE identity_id=$id AND name_kind=$k AND valid_to_ms IS NULL AND valid_from_ms < $t",
                            ("$t", h.AtMs), ("$id", v3Id), ("$k", kind));
                        if (NullIfBlank(h.New) is { } value) insertName.Run(v3Id, kind, value, h.AtMs, null);
                        changed = true;
                    }
                    // A value v2 learned without logging a change (it only logs changes from a non-empty value).
                    foreach (var (kind, current) in new[] { ("username", i.Username), ("display", i.DisplayName), ("bio", i.Bio) })
                    {
                        if (NullIfBlank(current) is not { } value) continue;
                        // Only a change just applied above can have closed an open name.
                        if (changes.Count == 0 && openNames.Contains((v3Id, kind))) continue;
                        bool hasOpen = c.Scalar<long>(tx, "SELECT COUNT(*) FROM identity_names WHERE identity_id=$id AND name_kind=$k AND valid_to_ms IS NULL",
                            ("$id", v3Id), ("$k", kind)) > 0;
                        if (!hasOpen) { insertName.Run(v3Id, kind, value, first, null); changed = true; }
                    }
                    if (changed)
                    {
                        Change(c, tx, now, ChangeKinds.IdentityName, v3Id, canonical, null);
                        bc += new BatchCounts(0, 1, 0, 0);
                    }
                    else bc += new BatchCounts(0, 0, 1, 0);
                }

                // Alternative names (per-guild nicknames, global names): kept as open intervals from when first seen.
                foreach (var a in altNames)
                {
                    if (!ctx.Identities.TryGetValue(a.Identity, out var ident) || NullIfBlank(a.Name) is not { } alt) continue;
                    string kind = "alt:" + (NullIfBlank(a.Source) ?? "unknown");
                    long from = MsOrNull(a.FirstSeen) ?? c.Scalar<long?>(tx, "SELECT first_seen_ms FROM identities WHERE identity_id=$id", ("$id", ident.IdentityId)) ?? now;
                    insertName.Run(ident.IdentityId, kind, alt, from, null);
                }

                // The accounts v2's sources logged in as are Klives himself.
                foreach (var self in ctx.SelfIdentities)
                {
                    var person = c.Scalar<string>(tx, "SELECT person_id FROM identities WHERE identity_id=$id", ("$id", self));
                    if (person == null) continue;
                    string root = ctx.CanonicalOf(person)!;
                    c.Exec(tx, "UPDATE persons SET is_self=1 WHERE person_id IN ($p,$r) AND is_self=0", ("$p", person), ("$r", root));
                }

                SaveCursor(c, tx, historyTable, historyLast, history.Count, 0, now);
                SaveCursor(c, tx, altTable, altLast, altNames.Count, 0, now);
                return bc;
            }, ct).ConfigureAwait(false);
            tr.Add(counts, rows.Count);
            htr.Read += history.Count;
            htr.Imported += history.Count;
            if (progress != null) await progress(new LegacyProgress(table, rows.Count, rows.Count)).ConfigureAwait(false);
        }
    }
}
