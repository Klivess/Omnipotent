using Omnipotent.Services.OmniTumblr.Api;
using Omnipotent.Services.OmniTumblr.Models;
using System.Collections.Concurrent;

namespace Omnipotent.Services.OmniTumblr.Engine
{
    public sealed class PlanOutcome
    {
        public int Planned { get; set; }
        public int FreeSlots { get; set; }
        public string? Warning { get; set; }
        /// <summary>Slots were left free only because candidates are still being fingerprinted: plan again soon.</summary>
        public bool CheckingRepeats { get; set; }
    }

    /// <summary>
    /// Autopilot. <see cref="PlanBlogAsync"/> fills every free schedule slot inside the plan horizon with
    /// content (reserving it so no other slot or blog takes it); <see cref="PrepareDueAsync"/> then gets
    /// each planned post ready: probes the media, renders a preview thumbnail and writes the caption.
    /// Long work (ffprobe, LLM calls) happens outside the store lock on cloned data, and results are
    /// applied only if the post is still in the state it was read in.
    /// With <see cref="OmniTumblrFingerprints"/>, content is also compared by what it shows, not only by
    /// key: Instagram meme accounts repost each other's clips, so one video arrives as several reels, and
    /// before Oct 29 2026 three blogs posted the same clip within a day.
    /// </summary>
    internal sealed class OmniTumblrPlanner
    {
        private const int MaxPlannedPerTick = 14;
        /// <summary>New fingerprints (two ffmpeg runs each) one pick or one repeat sweep may compute.</summary>
        private const int MaxFingerprintsPerPass = 12;
        private const int MaxRepeatSwapsPerPass = 3;
        /// <summary>
        /// How often one refill goes on with a search that ran out of its probe or fingerprint budget, and for how
        /// long: publishing waits for it.
        /// </summary>
        private const int MaxRefillPasses = 20;
        private static readonly TimeSpan RefillSearchLimit = TimeSpan.FromMinutes(4);
        /// <summary>How long one caption's tags may take to check, and how many calls fit in that at the usual spacing.</summary>
        internal TimeSpan TagVettingLimit { get; set; } = TimeSpan.FromSeconds(75);
        private static readonly int MaxTagLookups = (int)(TimeSpan.FromSeconds(75) / OmniTumblr.DefaultCallSpacing);
        internal const string MayBeOnTumblr = "Its last upload may have reached Tumblr, so its content stays until the publisher has checked. Cancel it instead if you don't want it.";
        private static readonly TimeSpan[] CaptionBackoff =
        {
            TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(6),
        };
        /// <summary>How long before its time a post stops waiting for an AI caption and takes the blog's fallback.</summary>
        internal static readonly TimeSpan CaptionDeadline = TimeSpan.FromMinutes(20);
        /// <summary>The longest wait between tries once a post that holds out for its caption is due.</summary>
        private static readonly TimeSpan OverdueCaptionWait = TimeSpan.FromHours(2);

        private readonly OmniTumblrStore store;
        private readonly OmniTumblrContentSources content;
        private readonly OmniTumblrCaptioner captioner;
        private readonly OmniTumblrMediaTools media;
        private readonly Func<DateTime> clock;
        private readonly OmniTumblrFingerprints? fingerprints;
        private readonly OmniTumblrTagResearch? tagResearch;
        /// <summary>"postId|contentKey" of pending posts already checked for repeats.</summary>
        private readonly ConcurrentDictionary<string, byte> repeatChecked = new(StringComparer.Ordinal);
        private DateTime? lengthsWarnedUtc;

        public OmniTumblrPlanner(OmniTumblrStore store, OmniTumblrContentSources content, OmniTumblrCaptioner captioner,
            OmniTumblrMediaTools media, Func<DateTime> clock, OmniTumblrFingerprints? fingerprints = null, OmniTumblrTagResearch? tagResearch = null)
        {
            this.store = store;
            this.content = content;
            this.captioner = captioner;
            this.media = media;
            this.clock = clock;
            this.fingerprints = fingerprints;
            this.tagResearch = tagResearch;
        }

        // ─────────────────────────────── Tags ───────────────────────────────

        /// <summary>
        /// How many tags to ask the caption model for: about twice what the post will carry when they are going
        /// to be checked against Tumblr (so the ones nobody uses can be left out), otherwise 0 (the blog's setting).
        /// </summary>
        public int TagCandidates(OmniTumblrStrategy strategy)
        {
            if (tagResearch == null || !strategy.ResearchTags || !strategy.Ai.SuggestTags || strategy.Ai.MaxSuggestedTags <= 0 || !tagResearch.Enabled()) return 0;
            return Math.Clamp(strategy.Ai.MaxSuggestedTags * 2 + 2, 8, 18);
        }

        /// <summary>
        /// The caption model's tags a post should carry. With tag research on, each is looked up on Tumblr: the
        /// ones other people's posts get notes under come first and the ones nobody else uses are left out.
        /// Research never holds a post up: when it fails or runs long, the tags not looked up by then follow the
        /// checked ones in the model's order.
        /// </summary>
        public async Task<TagVetting> ChooseAiTagsAsync(OmniTumblrStrategy strategy, IReadOnlyList<string> aiTags, CancellationToken ct)
        {
            int keep = Math.Clamp(strategy.Ai.MaxSuggestedTags, 0, 15);
            var asGiven = new TagVetting { Kept = aiTags.Take(keep).ToList() };
            if (aiTags.Count == 0 || TagCandidates(strategy) == 0) return asGiven;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TagVettingLimit);
            try
            {
                return await tagResearch!.VetAsync(aiTags, keep, limit.Token, MaxTagLookups);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Finished lookups are remembered, so judging again without asking Tumblr keeps what was learned.
                try { return await tagResearch!.VetAsync(aiTags, keep, ct, maxLookups: 0); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { return asGiven; }
            }
        }

        /// <summary>
        /// A post's tags after a new caption: what it had, minus the tags an earlier caption added, plus the new
        /// caption's. Returns the tags and the ones this caption added (which the next caption may take off again).
        /// </summary>
        internal static (List<string> Tags, List<string> Added) MergeAiTags(OmniTumblrStrategy strategy, IEnumerable<string> current,
            IEnumerable<string> previouslyAdded, IEnumerable<string> suggested)
        {
            var keepAlways = new HashSet<string>((strategy.FixedTags ?? new()).Concat(strategy.RotatingTags ?? new()), StringComparer.OrdinalIgnoreCase);
            var stale = new HashSet<string>(previouslyAdded, StringComparer.OrdinalIgnoreCase);
            var own = current.Where(t => keepAlways.Contains(t) || !stale.Contains(t)).ToList();
            var ownSet = new HashSet<string>(own, StringComparer.OrdinalIgnoreCase);
            var tags = TumblrNpf.NormalizeTags(own.Concat(suggested), Math.Clamp(strategy.MaxTags, 1, TumblrNpf.MaxTags));
            var added = tags.Where(t => !ownSet.Contains(t)).ToList();
            return (tags, added);
        }

        // ─────────────────────────────── Planning ───────────────────────────────

        public async Task<PlanOutcome> PlanBlogAsync(string blogId, CancellationToken ct)
        {
            DateTime now = clock();
            var outcome = new PlanOutcome();
            ReconcileSlots(blogId);

            var snapshot = store.Read(s =>
            {
                var blog = s.Blog(blogId);
                if (blog == null || !blog.Autopilot || blog.Paused) return null;
                var strategy = OmniTumblrStore.Clone(blog.Strategy);
                if (strategy.Source == ContentSourceKind.None) return null;
                int horizon = Math.Clamp(strategy.PlanAheadDays, 1, 30);
                var slots = OmniTumblrScheduleMath.SlotsBetween(strategy, now, now.AddDays(horizon));
                var occupied = OccupiedSlots(s.PostsOf(blogId));
                var free = slots.Where(slot => !occupied.Contains(slot)).Take(MaxPlannedPerTick).ToList();
                return new
                {
                    Strategy = strategy,
                    Free = free,
                    Excluded = ExcludedKeys(s, blog, strategy) as IReadOnlySet<string>,
                    RequireApproval = blog.RequireApproval,
                };
            });
            if (snapshot == null || snapshot.Free.Count == 0) return outcome;
            outcome.FreeSlots = snapshot.Free.Count;

            if (snapshot.Strategy.Source == ContentSourceKind.MemeScraper && !content.CatalogReady)
            {
                outcome.Warning = "MemeScraper has not loaded its reels yet.";
                return outcome;
            }

            var (candidates, stillChecking) = await FindFreshCandidatesAsync(blogId, snapshot.Strategy, snapshot.Excluded, snapshot.Free.Count, now, ct);
            WarnIfLengthsUnreadable(snapshot.Strategy, now);

            store.Mutate(s =>
            {
                var blog = s.Blog(blogId);
                if (blog == null || !blog.Autopilot || blog.Paused) return;
                var posts = s.PostsOf(blogId);
                var occupied = OccupiedSlots(posts);
                var excludedNow = ExcludedKeys(s, blog, blog.Strategy);
                int next = 0;
                foreach (var slot in snapshot.Free)
                {
                    if (occupied.Contains(slot)) continue;
                    while (next < candidates.Count && excludedNow.Contains(candidates[next].Key)) next++;
                    if (next >= candidates.Count)
                    {
                        if (stillChecking)
                        {
                            outcome.CheckingRepeats = true; // more candidates are still being checked for repeats: next tick
                            break;
                        }
                        string warning = DescribeShortage(blog.Strategy);
                        outcome.Warning = warning;
                        if (blog.Health.ContentWarning != warning || blog.Health.ContentWarningUtc is not DateTime at || now - at > TimeSpan.FromHours(12))
                        {
                            blog.Health.ContentWarning = warning;
                            blog.Health.ContentWarningUtc = now;
                            s.MarkBlog(blogId);
                            s.AddEvent(EventLevel.Warning, "content.exhausted", $"@{blog.Name}: {warning}", blogId, utc: now);
                        }
                        break;
                    }
                    var candidate = candidates[next++];
                    var post = CreateAutopilotPost(blog, candidate, slot, now);
                    posts.Add(post);
                    blog.UsedContentKeys.Add(candidate.Key);
                    excludedNow.Add(candidate.Key);
                    occupied.Add(slot);
                    outcome.Planned++;
                    s.MarkPosts(blogId);
                    s.MarkBlog(blogId);
                }
                if (outcome.Planned > 0)
                {
                    if (outcome.Warning == null && blog.Health.ContentWarning != null)
                    {
                        blog.Health.ContentWarning = null;
                        blog.Health.ContentWarningUtc = null;
                    }
                    s.AddEvent(EventLevel.Info, "plan", $"@{blog.Name}: planned {outcome.Planned} post(s) for upcoming slots.", blogId, utc: now);
                }
            });
            return outcome;
        }

        /// <summary>Says (twice a day at most) that the length limit is not working as set, because lengths can't be read.</summary>
        private void WarnIfLengthsUnreadable(OmniTumblrStrategy strategy, DateTime now)
        {
            if (strategy.Source != ContentSourceKind.MemeScraper || strategy.MemeScraper.MaxDurationSeconds <= 0) return;
            bool missing = content.ProbeToolMissing();
            if (!missing && content.FailedProbesInARow < 5) return;
            if (lengthsWarnedUtc is DateTime warned && now - warned < TimeSpan.FromHours(12)) return;
            lengthsWarnedUtc = now;
            store.Mutate(s => s.AddEvent(EventLevel.Warning, "content.duration", missing
                ? "ffprobe is not installed, so no video's length can be read: videos are planned whatever their length until it is."
                : $"The last {content.FailedProbesInARow} videos looked at could not be read with ffprobe; ones of unknown length are passed over, so slots may stay empty.", utc: now));
        }

        private static OmniTumblrPost CreateAutopilotPost(OmniTumblrBlog blog, ContentCandidate candidate, DateTime slotUtc, DateTime now)
        {
            var strategy = blog.Strategy;
            var post = new OmniTumblrPost
            {
                BlogId = blog.BlogId,
                Origin = PostOrigin.Autopilot,
                Kind = candidate.Kind,
                Status = PostStatus.Planned,
                CreatedUtc = now,
                UpdatedUtc = now,
                SlotUtc = slotUtc,
                ScheduledUtc = OmniTumblrScheduleMath.ApplyJitter(slotUtc, Math.Clamp(strategy.JitterMinutes, 0, 120), blog.BlogId),
                Approved = !blog.RequireApproval,
                TumblrState = strategy.PostState,
                Media = new List<PostMedia>
                {
                    new()
                    {
                        Path = candidate.FilePath,
                        MimeType = OmniTumblrMediaTools.MimeFor(candidate.FilePath),
                        Bytes = candidate.Bytes,
                        DurationSeconds = candidate.DurationSeconds,
                    },
                },
                Content = new ContentRef
                {
                    Kind = candidate.Source,
                    Key = candidate.Key,
                    Origin = candidate.Origin,
                    OriginalCaption = candidate.OriginalCaption,
                    OriginalUrl = candidate.OriginalUrl,
                    Views = candidate.Views,
                    Likes = candidate.Likes,
                    CreatedUtc = candidate.CreatedUtc,
                },
                SourceUrl = strategy.CreditSource ? candidate.OriginalUrl : null,
                Tags = ComposeTags(strategy, Array.Empty<string>()),
                CaptionPending = true,
                CaptionInfo = new CaptionInfo { Mode = strategy.CaptionMode },
            };
            return post;
        }

        /// <summary>Fixed tags + a fresh sample of the rotating pool + any AI suggestions, capped at MaxTags.</summary>
        public static List<string> ComposeTags(OmniTumblrStrategy strategy, IEnumerable<string> aiTags)
        {
            var tags = new List<string>(strategy.FixedTags ?? new());
            var pool = (strategy.RotatingTags ?? new()).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
            int take = Math.Clamp(strategy.RotatingTagsPerPost, 0, pool.Count);
            tags.AddRange(pool.OrderBy(_ => Random.Shared.Next()).Take(take));
            tags.AddRange(aiTags);
            return TumblrNpf.NormalizeTags(tags, Math.Clamp(strategy.MaxTags, 1, TumblrNpf.MaxTags));
        }

        private static HashSet<DateTime> OccupiedSlots(IEnumerable<OmniTumblrPost> posts) =>
            posts.Where(p => p.SlotUtc.HasValue && (p.IsPending || p.Status is PostStatus.Published or PostStatus.Skipped))
                 .Select(p => p.SlotUtc!.Value)
                 .ToHashSet();

        /// <summary>Content this blog must not use: its own history, anything Tumblr rejected, and (unless reuse
        /// is allowed) everything other managed blogs have used.</summary>
        internal static HashSet<string> ExcludedKeys(OmniTumblrState s, OmniTumblrBlog blog, OmniTumblrStrategy strategy)
        {
            var excluded = new HashSet<string>(blog.UsedContentKeys, StringComparer.Ordinal);
            foreach (var other in s.Blogs.Values)
            {
                excluded.UnionWith(other.RejectedContentKeys);
                if (other.BlogId != blog.BlogId && !strategy.MemeScraper.AllowReuseAcrossBlogs)
                    excluded.UnionWith(other.UsedContentKeys);
            }
            return excluded;
        }

        private static string DescribeShortage(OmniTumblrStrategy strategy) => strategy.Source switch
        {
            ContentSourceKind.MemeScraper => "Ran out of unused MemeScraper reels matching this blog's filters. Loosen the filters (niches, sources, age, duration) or add MemeScraper sources.",
            ContentSourceKind.Folder when !OmniTumblrStrategyRules.IsAllowedFolder(strategy.Folder.Path) =>
                $"The folder \"{strategy.Folder.Path}\" is not in a folder blogs may post from. Add it, or a folder above it, to the OmniSetting OmniTumblr_ContentRoots.",
            ContentSourceKind.Folder => $"No unused media left in the folder \"{strategy.Folder.Path}\".",
            ContentSourceKind.Library => "The blog's content library has no unused media left. Upload more.",
            _ => "No content source is configured.",
        };

        // ─────────────────────────────── Repeats ───────────────────────────────

        /// <summary>A post holding a clip that a blog must not post again, with that clip's fingerprint.</summary>
        private sealed record TakenMedia(string PostId, string BlogName, PostStatus Status, DateTime ScheduledUtc, string? Origin, MediaFingerprint Fingerprint)
        {
            /// <summary>Already out, so it keeps the clip whatever was planned before it.</summary>
            public bool Out => Status is PostStatus.Published or PostStatus.Removed or PostStatus.Publishing;
        }

        private sealed class FingerprintBudget
        {
            public int Left = MaxFingerprintsPerPass;
            public bool RanOut;

            /// <summary>The fingerprint, computed if the budget allows. Null when unreadable, or over budget (then <see cref="RanOut"/>).</summary>
            public async Task<MediaFingerprint?> GetAsync(OmniTumblrFingerprints fingerprints, string key, string? path, CancellationToken ct)
            {
                if (fingerprints.Cached(key) is MediaFingerprint cached) return cached;
                if (fingerprints.Settled(key, path)) return null;
                if (Left <= 0)
                {
                    RanOut = true;
                    return null;
                }
                Left--;
                return await fingerprints.GetAsync(key, path, ct);
            }
        }

        /// <summary>
        /// Candidates not used before (by key) that, with fingerprints on, also don't show the same clip as
        /// anything <paramref name="blogId"/> must not repeat, nor as each other. <c>Unchecked</c> means some
        /// were passed over only because this call's fingerprint or ffprobe budget ran out, so try again next tick.
        /// </summary>
        private async Task<(List<ContentCandidate> Picked, bool Unchecked)> FindFreshCandidatesAsync(string blogId, OmniTumblrStrategy strategy,
            IReadOnlySet<string> excluded, int needed, DateTime now, CancellationToken ct)
        {
            var fingerprints = this.fingerprints;
            bool outOfProbes = false;
            if (fingerprints == null)
            {
                var byKey = await content.FindCandidatesAsync(strategy, blogId, excluded, needed, now, ct, outOfProbes: () => outOfProbes = true);
                return (byKey, outOfProbes);
            }
            var budget = new FingerprintBudget();
            var taken = await TakenMediaAsync(ReusesAcrossBlogs(blogId) ? blogId : null, budget, ct);
            if (budget.RanOut) return (new List<ContentCandidate>(), true); // not every post is fingerprinted yet
            var accepted = new List<MediaFingerprint>();
            var picked = await content.FindCandidatesAsync(strategy, blogId, excluded, needed, now, ct, async (candidate, token) =>
            {
                if (budget.RanOut) return false;
                var fingerprint = await budget.GetAsync(fingerprints, candidate.Key, candidate.FilePath, token);
                if (fingerprint == null) return !budget.RanOut; // unreadable: judged by its key alone, as before
                if (accepted.Any(a => OmniTumblrFingerprintMath.IsSameMedia(a, fingerprint)) || FindOriginal(fingerprint, taken) != null) return false;
                accepted.Add(fingerprint);
                return true;
            }, () => outOfProbes = true);
            return (picked, budget.RanOut || outOfProbes);
        }

        private bool ReusesAcrossBlogs(string blogId) => store.Read(s => s.Blog(blogId)?.Strategy.MemeScraper.AllowReuseAcrossBlogs == true);

        /// <summary>
        /// The posts whose clip must not be posted again (published, removed or still to come): one blog's own,
        /// for a blog that allows reuse across blogs, or with <paramref name="onlyBlogId"/> null every blog's.
        /// Posts whose media can't be read are left out; ones not fingerprinted yet are, within the budget.
        /// </summary>
        private async Task<List<TakenMedia>> TakenMediaAsync(string? onlyBlogId, FingerprintBudget budget, CancellationToken ct)
        {
            // Remembered fingerprints come out in the same read: thousands of posts must not take the store's lock one by one.
            var holders = store.Read(s => s.Blogs.Values.Where(b => onlyBlogId == null || b.BlogId == onlyBlogId)
                .SelectMany(b => s.PostsOf(b.BlogId)
                    .Where(p => !p.IsReblog && (p.IsPending || p.Status is PostStatus.Published or PostStatus.Removed))
                    .Select(p => (p.PostId, BlogName: b.Name, p.Status, p.ScheduledUtc, Origin: p.Content?.Origin,
                        Key: OmniTumblrFingerprints.KeyOf(p), Path: p.Media.FirstOrDefault()?.Path)))
                .Select(h => (Post: h, Known: s.Fingerprints.TryGetValue(h.Key, out var f) ? f : null))
                .ToList());
            var taken = new List<TakenMedia>(holders.Count);
            foreach (var (h, known) in holders)
            {
                var fingerprint = known ?? await budget.GetAsync(fingerprints!, h.Key, h.Path, ct);
                if (fingerprint != null) taken.Add(new TakenMedia(h.PostId, h.BlogName, h.Status, h.ScheduledUtc, h.Origin, fingerprint));
            }
            return taken;
        }

        private static TakenMedia? FindOriginal(MediaFingerprint fingerprint, IEnumerable<TakenMedia> taken) =>
            taken.FirstOrDefault(t => OmniTumblrFingerprintMath.IsSameMedia(t.Fingerprint, fingerprint));

        /// <summary>
        /// Swaps out planned autopilot posts whose clip was already posted, or is planned earlier, on a blog
        /// they must not repeat: the same video under another key (reposted by another Instagram account), or
        /// one planned before fingerprints existed. The earlier post keeps the clip. With no different content
        /// left, the repeat is cancelled and its slot refilled once content turns up. Each post is checked once
        /// per content. Returns how many posts were replaced or cancelled.
        /// </summary>
        public async Task<int> SwapRepeatsAsync(CancellationToken ct)
        {
            var fingerprints = this.fingerprints;
            if (fingerprints == null) return 0;
            var queue = store.Read(s => s.AllPosts()
                .Where(p => p.Origin == PostOrigin.Autopilot && !p.IsReblog && !p.ManualOverride && p.Status is PostStatus.Planned or PostStatus.Ready or PostStatus.AwaitingApproval)
                .Where(p => !p.NeedsReconcile) // it may already be on Tumblr: the publisher settles that first
                .OrderBy(p => p.ScheduledUtc).ThenBy(p => p.PostId, StringComparer.Ordinal)
                .Select(p => (p.PostId, p.BlogId, p.ScheduledUtc, Key: OmniTumblrFingerprints.KeyOf(p), Path: p.Media.FirstOrDefault()?.Path))
                .ToList());
            var current = queue.Select(p => p.PostId + "|" + p.Key).ToHashSet(StringComparer.Ordinal);
            foreach (string stale in repeatChecked.Keys.Where(k => !current.Contains(k)).ToList()) repeatChecked.TryRemove(stale, out _);

            var budget = new FingerprintBudget();
            // One list serves the whole sweep, plus one for each blog that only minds its own posts.
            var takenBy = new Dictionary<string, List<TakenMedia>>(StringComparer.Ordinal);
            int handled = 0;
            foreach (var post in queue)
            {
                string mark = post.PostId + "|" + post.Key;
                if (repeatChecked.ContainsKey(mark)) continue;
                if (ct.IsCancellationRequested || handled >= MaxRepeatSwapsPerPass) break;
                var fingerprint = await budget.GetAsync(fingerprints, post.Key, post.Path, ct);
                if (budget.RanOut) break;
                if (fingerprint == null)
                {
                    repeatChecked[mark] = 0; // unreadable: nothing to compare
                    continue;
                }
                string scope = ReusesAcrossBlogs(post.BlogId) ? post.BlogId : "";
                if (!takenBy.TryGetValue(scope, out var taken))
                    taken = takenBy[scope] = await TakenMediaAsync(scope.Length == 0 ? null : scope, budget, ct);
                if (budget.RanOut) break; // some posts aren't fingerprinted yet: next tick
                var original = FindOriginal(fingerprint, taken.Where(t => t.PostId != post.PostId && (t.Out || t.ScheduledUtc < post.ScheduledUtc
                    || (t.ScheduledUtc == post.ScheduledUtc && string.CompareOrdinal(t.PostId, post.PostId) < 0))));
                if (original == null)
                {
                    repeatChecked[mark] = 0;
                    continue;
                }
                if (!await ReplaceRepeatAsync(post.PostId, original, ct)) break; // candidates are still being checked: next tick
                handled++;
                takenBy.Clear(); // that post holds other content now
            }
            return handled;
        }

        /// <summary>Swaps a repeat's content, or cancels it when nothing different is left. False when it has to wait for the next tick.</summary>
        private async Task<bool> ReplaceRepeatAsync(string postId, TakenMedia original, CancellationToken ct)
        {
            var (ok, message, stillChecking) = await SwapContentCoreAsync(postId, ct);
            if (!ok && stillChecking) return false;
            DateTime now = clock();
            string where = original.Out ? $"@{original.BlogName} already posted" : $"@{original.BlogName} has planned for {original.ScheduledUtc:ddd HH:mm} UTC";
            store.Mutate(s =>
            {
                var post = s.FindPost(postId);
                var blog = post == null ? null : s.Blog(post.BlogId);
                if (post == null || blog == null) return;
                if (ok)
                {
                    s.AddEvent(EventLevel.Warning, "post.repeat", $"@{blog.Name}: a planned video was the same clip {where} (another Instagram account's repost); swapped it for different content.", blog.BlogId, postId, now);
                    return;
                }
                if (post.NeedsReconcile || !(post.Status is PostStatus.Planned or PostStatus.Ready or PostStatus.AwaitingApproval)) return;
                post.Status = PostStatus.Cancelled;
                post.LastError = $"The same clip {where}, and no different content was available.";
                post.NextAttemptUtc = null;
                s.Touch(post, now);
                s.AddEvent(EventLevel.Warning, "post.repeat", $"@{blog.Name}: cancelled a planned video that was the same clip {where}; no different content was available. {message}", blog.BlogId, postId, now);
            });
            return true;
        }

        /// <summary>
        /// After a schedule change, moves pending autopilot posts off slots that no longer exist onto free new
        /// slots (keeping their content and captions). Posts with nowhere to go are cancelled and their content
        /// released for reuse.
        /// </summary>
        public int ReconcileSlots(string blogId)
        {
            DateTime now = clock();
            return store.Mutate(s =>
            {
                var blog = s.Blog(blogId);
                if (blog == null) return 0;
                var strategy = blog.Strategy;
                int horizon = Math.Clamp(strategy.PlanAheadDays, 1, 30);
                var posts = s.PostsOf(blogId);
                var movable = posts.Where(p => p.Origin == PostOrigin.Autopilot && p.SlotUtc.HasValue
                        && p.Status is PostStatus.Planned or PostStatus.Ready or PostStatus.AwaitingApproval
                        && p.SlotUtc.Value > now)
                    .OrderBy(p => p.SlotUtc)
                    .ToList();
                if (movable.Count == 0) return 0;
                var validSlots = OmniTumblrScheduleMath.SlotsBetween(strategy, now, now.AddDays(Math.Max(horizon, 14)));
                var valid = validSlots.ToHashSet();
                var orphans = movable.Where(p => !valid.Contains(p.SlotUtc!.Value)).ToList();
                if (orphans.Count == 0) return 0;

                var occupied = OccupiedSlots(posts.Where(p => !orphans.Contains(p)));
                var freeSlots = new Queue<DateTime>(validSlots.Where(x => !occupied.Contains(x)));
                int changed = 0;
                foreach (var post in orphans)
                {
                    if (freeSlots.Count > 0)
                    {
                        var slot = freeSlots.Dequeue();
                        post.SlotUtc = slot;
                        post.ScheduledUtc = OmniTumblrScheduleMath.ApplyJitter(slot, Math.Clamp(strategy.JitterMinutes, 0, 120), blog.BlogId);
                        post.CaptionInfo.RetryAfterUtc = null; // it was set to suit the old time
                        post.NextAttemptUtc = null;
                    }
                    else
                    {
                        post.Status = PostStatus.Cancelled;
                        post.LastError = "Its schedule slot was removed.";
                        if (post.Content != null) blog.UsedContentKeys.Remove(post.Content.Key);
                        s.MarkBlog(blogId);
                    }
                    s.Touch(post, now);
                    changed++;
                }
                if (changed > 0)
                    s.AddEvent(EventLevel.Info, "plan.reslot", $"@{blog.Name}: moved {changed} planned post(s) to the new schedule.", blogId, utc: now);
                return changed;
            });
        }

        /// <summary>
        /// After an autopilot post failed because of its content (rejected or missing media), plans a
        /// replacement for the same slot with different content — as long as the slot is still within the
        /// missed-slot grace period. Returns the new post's id, or null when nothing was planned.
        /// </summary>
        public async Task<string?> RefillSlotAsync(string failedPostId, CancellationToken ct)
        {
            DateTime now = clock();
            var snap = store.Read(s =>
            {
                var failed = s.FindPost(failedPostId);
                if (failed == null || failed.Origin != PostOrigin.Autopilot || failed.SlotUtc == null) return null;
                var blog = s.Blog(failed.BlogId);
                if (blog == null || !blog.Autopilot || blog.Paused || blog.Strategy.Source == ContentSourceKind.None) return null;
                var grace = TimeSpan.FromHours(Math.Clamp(blog.Strategy.MissedSlotGraceHours, 0, 72));
                if (now - failed.SlotUtc.Value > grace) return null;
                if (SlotFilled(s, blog.BlogId, failedPostId, failed.SlotUtc.Value)) return null;
                return new
                {
                    BlogId = blog.BlogId,
                    Slot = failed.SlotUtc.Value,
                    Strategy = OmniTumblrStore.Clone(blog.Strategy),
                    Excluded = ExcludedKeys(s, blog, blog.Strategy) as IReadOnlySet<string>,
                };
            });
            if (snap == null) return null;
            // Nobody comes back to a slot that has passed, so a search that stopped short is carried on here.
            var searching = System.Diagnostics.Stopwatch.StartNew();
            List<ContentCandidate> candidates;
            bool stillChecking;
            int passes = 0;
            do
            {
                (candidates, stillChecking) = await FindFreshCandidatesAsync(snap.BlogId, snap.Strategy, snap.Excluded, 3, now, ct);
            }
            while (candidates.Count == 0 && stillChecking && ++passes < MaxRefillPasses && searching.Elapsed < RefillSearchLimit);
            now = clock();

            return store.Mutate(s =>
            {
                var blog = s.Blog(snap.BlogId);
                if (blog == null || SlotFilled(s, snap.BlogId, failedPostId, snap.Slot)) return null;
                var excludedNow = ExcludedKeys(s, blog, blog.Strategy);
                var candidate = candidates.FirstOrDefault(c => !excludedNow.Contains(c.Key));
                if (candidate == null)
                {
                    s.AddEvent(EventLevel.Warning, "plan.refill", $"@{blog.Name}: could not find replacement content for a failed post.", blog.BlogId, failedPostId, now);
                    return null;
                }
                var post = CreateAutopilotPost(blog, candidate, snap.Slot, now);
                if (post.ScheduledUtc < now.AddMinutes(2)) post.ScheduledUtc = now.AddMinutes(2);
                s.PostsOf(blog.BlogId).Add(post);
                blog.UsedContentKeys.Add(candidate.Key);
                s.MarkPosts(blog.BlogId);
                s.MarkBlog(blog.BlogId);
                s.AddEvent(EventLevel.Info, "plan.refill", $"@{blog.Name}: replaced a failed post with different content.", blog.BlogId, post.PostId, now);
                return post.PostId;
            });
        }

        private static bool SlotFilled(OmniTumblrState s, string blogId, string failedPostId, DateTime slotUtc) =>
            s.PostsOf(blogId).Any(p => p.PostId != failedPostId && p.SlotUtc == slotUtc
                && (p.IsPending || p.Status is PostStatus.Published or PostStatus.Skipped));

        /// <summary>
        /// Replaces a pending post's content with the next candidate in line (the old content stays marked
        /// as used, so it does not come back). The caption is regenerated for the new content.
        /// </summary>
        public async Task<(bool Ok, string Message)> SwapContentAsync(string postId, CancellationToken ct)
        {
            var (ok, message, _) = await SwapContentCoreAsync(postId, ct);
            return (ok, message);
        }

        /// <summary><c>Unchecked</c>: nothing was found only because candidates are still being checked for repeats.</summary>
        private async Task<(bool Ok, string Message, bool Unchecked)> SwapContentCoreAsync(string postId, CancellationToken ct)
        {
            DateTime now = clock();
            if (store.Read(s => s.FindPost(postId)?.NeedsReconcile == true)) return (false, MayBeOnTumblr, false);
            var snap = store.Read(s =>
            {
                var post = s.FindPost(postId);
                if (post == null || post.IsReblog || !(post.Status is PostStatus.Planned or PostStatus.Ready or PostStatus.AwaitingApproval)) return null;
                var blog = s.Blog(post.BlogId);
                if (blog == null || blog.Strategy.Source == ContentSourceKind.None) return null;
                return new
                {
                    BlogId = blog.BlogId,
                    Strategy = OmniTumblrStore.Clone(blog.Strategy),
                    Excluded = ExcludedKeys(s, blog, blog.Strategy) as IReadOnlySet<string>,
                };
            });
            if (snap == null) return (false, "Only a pending post on a blog with a content source can have its content swapped.", false);
            var (candidates, stillChecking) = await FindFreshCandidatesAsync(snap.BlogId, snap.Strategy, snap.Excluded, 2, now, ct);

            return store.Mutate(s =>
            {
                var post = s.FindPost(postId);
                var blog = post == null ? null : s.Blog(post.BlogId);
                if (post == null || blog == null || !(post.Status is PostStatus.Planned or PostStatus.Ready or PostStatus.AwaitingApproval))
                    return (false, "The post changed while new content was being found.", false);
                // Swapping would forget the slug the publisher finds that upload by, and post the slot twice.
                if (post.NeedsReconcile) return (false, MayBeOnTumblr, false);
                var excludedNow = ExcludedKeys(s, blog, blog.Strategy);
                var candidate = candidates.FirstOrDefault(c => !excludedNow.Contains(c.Key));
                if (candidate == null)
                    return stillChecking
                        ? (false, "Still checking the next videos in line (their length, and whether the blogs already posted them); try again in a minute.", true)
                        : (false, DescribeShortage(blog.Strategy), false);

                var fresh = CreateAutopilotPost(blog, candidate, post.SlotUtc ?? post.ScheduledUtc, now);
                post.Kind = fresh.Kind;
                post.Media = fresh.Media;
                post.Content = fresh.Content;
                post.SourceUrl = fresh.SourceUrl;
                // The old clip's tags describe the old clip (until Nov 2026 they stayed on the post).
                post.Tags = post.Origin == PostOrigin.Autopilot
                    ? fresh.Tags
                    : MergeAiTags(blog.Strategy, post.Tags, post.CaptionInfo.SuggestedTags, Array.Empty<string>()).Tags;
                post.Status = PostStatus.Planned;
                post.CaptionPending = post.CaptionInfo.Mode != CaptionMode.None || blog.Strategy.CaptionMode != CaptionMode.None;
                post.CaptionInfo = new CaptionInfo { Mode = post.Origin == PostOrigin.Autopilot ? blog.Strategy.CaptionMode : post.CaptionInfo.Mode };
                post.Caption = null;
                post.Slug = null;
                post.Attempts = 0;
                post.NeedsReconcile = false;
                post.BlockedReason = null;
                post.LastError = null;
                if (blog.RequireApproval) post.Approved = false;
                blog.UsedContentKeys.Add(candidate.Key);
                s.MarkBlog(blog.BlogId);
                s.Touch(post, now);
                s.AddEvent(EventLevel.Info, "post.swapped", $"@{blog.Name}: swapped a planned post's content.", blog.BlogId, post.PostId, now);
                return (true, "Swapped; a new caption is being written.", false);
            });
        }

        // ─────────────────────────────── Preparation ───────────────────────────────

        /// <summary>
        /// The post carries the fallback because the model failed, and there is still time to write it a caption.
        /// Until December 2026 four failures in 45 minutes settled it, on posts days away; those, and a post moved
        /// to a later time after falling back, get another go.
        /// </summary>
        private static bool FellBackTooSoon(OmniTumblrPost p, OmniTumblrBlog? blog, DateTime now) =>
            blog != null && !p.CaptionPending && !p.IsReblog && !p.NeedsReconcile
            && p.Status is PostStatus.Planned or PostStatus.Ready or PostStatus.AwaitingApproval
            && p.CaptionInfo is { Mode: CaptionMode.AI, Edited: false, Failures: > 0, Error: not null }
            && (string.IsNullOrWhiteSpace(p.Caption) || p.Caption == blog.Strategy.FixedCaption)
            && p.ScheduledUtc - now > CaptionDeadline;

        /// <summary>Puts posts that took the fallback too soon back in line for an AI caption. Returns how many.</summary>
        internal int ReopenFallbackCaptions()
        {
            DateTime now = clock();
            if (!store.Read(s => s.AllPosts().Any(p => FellBackTooSoon(p, s.Blog(p.BlogId), now)))) return 0;
            return store.Mutate(s =>
            {
                int reopened = 0;
                foreach (var group in s.AllPosts().Where(p => FellBackTooSoon(p, s.Blog(p.BlogId), now)).ToList().GroupBy(p => p.BlogId))
                {
                    foreach (var post in group)
                    {
                        post.Caption = null;
                        post.CaptionPending = true;
                        post.CaptionInfo.Failures = 0;
                        post.CaptionInfo.RetryAfterUtc = null;
                        post.Slug = null; // made from the caption
                        post.Status = PostStatus.Planned;
                        s.Touch(post, now);
                        reopened++;
                    }
                    s.AddEvent(EventLevel.Info, "caption.reopened",
                        $"@{s.Blog(group.Key)!.Name}: {group.Count()} queued post(s) had taken the fallback after the AI caption failed; writing their captions again.", group.Key, utc: now);
                }
                return reopened;
            });
        }

        /// <summary>Prepares up to <paramref name="max"/> posts that still need media info or a caption, soonest first.</summary>
        public async Task<int> PrepareDueAsync(int max, CancellationToken ct)
        {
            DateTime now = clock();
            ReopenFallbackCaptions();
            var due = store.Read(s => s.AllPosts()
                .Where(p => p.Status is PostStatus.Planned or PostStatus.Ready or PostStatus.AwaitingApproval)
                .Where(p => p.Status == PostStatus.Planned || p.CaptionPending || p.Media.Any(m => NeedsThumbnail(m, now)))
                .Where(p => p.CaptionInfo.RetryAfterUtc == null || p.CaptionInfo.RetryAfterUtc <= now || !p.CaptionPending)
                .OrderBy(p => p.ScheduledUtc)
                .Select(p => p.PostId)
                .Take(max)
                .ToList());
            int prepared = 0;
            foreach (string postId in due)
            {
                if (ct.IsCancellationRequested) break;
                if (await PreparePostAsync(postId, forceRegenerate: false, extraInstruction: null, ct)) prepared++;
            }
            return prepared;
        }

        /// <summary>A preview is missing and was not attempted in the last six hours (FFmpeg may be absent).</summary>
        private static bool NeedsThumbnail(PostMedia m, DateTime now) =>
            m.ThumbnailPath == null && (m.ThumbnailAttemptUtc == null || now - m.ThumbnailAttemptUtc > TimeSpan.FromHours(6)) && File.Exists(m.Path);

        /// <summary>
        /// Brings one post to Ready: media info + thumbnail, then the caption per its mode. Returns true when
        /// the post changed. With <paramref name="forceRegenerate"/> the caption is rewritten even if set; if that
        /// fails the caption it had stays, and the failure is thrown.
        /// </summary>
        public async Task<bool> PreparePostAsync(string postId, bool forceRegenerate, string? extraInstruction, CancellationToken ct)
        {
            DateTime now = clock();
            var snap = store.Read(s =>
            {
                var post = s.FindPost(postId);
                if (post == null || !(post.Status is PostStatus.Planned or PostStatus.Ready or PostStatus.AwaitingApproval or PostStatus.Draft)) return null;
                var blog = s.Blog(post.BlogId);
                if (blog == null) return null;
                var recent = s.PostsOf(blog.BlogId)
                    .Where(p => p.PostId != postId && !string.IsNullOrWhiteSpace(p.Caption) && p.Status is PostStatus.Published or PostStatus.Ready or PostStatus.AwaitingApproval)
                    .OrderByDescending(p => p.PublishedUtc ?? p.ScheduledUtc)
                    .Select(p => p.Caption!)
                    .Take(8)
                    .ToList();
                return new { Post = OmniTumblrStore.Clone(post), Blog = OmniTumblrStore.Clone(blog), Recent = recent, LiveCaptionInfo = post.CaptionInfo };
            });
            if (snap == null) return false;
            var post = snap.Post;
            var blog = snap.Blog;

            // ── media info + thumbnails ──
            var mediaUpdates = new List<(int Index, PostMedia Media)>();
            for (int i = 0; i < post.Media.Count; i++)
            {
                var m = post.Media[i];
                if (!File.Exists(m.Path)) continue;
                bool changed = false;
                if (m.Width == null || (m.IsVideo && m.DurationSeconds == null))
                {
                    var probe = await media.ProbeAsync(m.Path, ct);
                    if (probe != null)
                    {
                        m.Width = probe.Width ?? m.Width;
                        m.Height = probe.Height ?? m.Height;
                        m.DurationSeconds = probe.DurationSeconds ?? m.DurationSeconds;
                        changed = true;
                    }
                }
                if (m.Bytes == 0) { try { m.Bytes = new FileInfo(m.Path).Length; changed = true; } catch { } }
                if ((m.ThumbnailPath == null || !File.Exists(m.ThumbnailPath))
                    && (m.ThumbnailAttemptUtc == null || now - m.ThumbnailAttemptUtc > TimeSpan.FromHours(6)))
                {
                    m.ThumbnailAttemptUtc = now;
                    changed = true;
                    string thumb = Path.Combine(store.ThumbnailsDirectory, $"{post.PostId}-{i}.jpg");
                    if (await media.CreateThumbnailAsync(m.Path, thumb, m.DurationSeconds, ct))
                    {
                        m.ThumbnailPath = thumb;
                        changed = true;
                    }
                    else if (m.ThumbnailPath == null && OmniTumblrMediaTools.IsImage(m.Path))
                    {
                        m.ThumbnailPath = m.Path; // without ffmpeg, an image is its own preview
                        changed = true;
                    }
                }
                if (changed) mediaUpdates.Add((i, m));
            }

            // ── caption ──
            bool wantCaption = forceRegenerate || (post.CaptionPending && !post.CaptionInfo.Edited);
            string? caption = null;
            CaptionResult? ai = null;
            TagVetting? aiTags = null;
            string? error = null;
            var mode = post.CaptionInfo.Mode;
            if (wantCaption)
            {
                switch (mode)
                {
                    case CaptionMode.None:
                        caption = "";
                        break;
                    case CaptionMode.Fixed:
                        caption = blog.Strategy.FixedCaption ?? "";
                        break;
                    case CaptionMode.Original:
                        caption = OmniTumblrCaptioner.CleanSourceCaption(post.Content?.OriginalCaption);
                        break;
                    case CaptionMode.Rotate:
                        caption = null; // advanced under the lock below (the cursor is blog state)
                        break;
                    case CaptionMode.AI:
                        try
                        {
                            if (await captioner.RefusalAsync(ct) is string refused) throw new CaptionGenerationException(refused);
                            var frames = new List<byte[]>();
                            var video = post.Media.FirstOrDefault(m => m.IsVideo && File.Exists(m.Path));
                            if (blog.Strategy.Ai.UseVision)
                            {
                                if (video != null)
                                    frames = await media.ExtractFramesAsync(video.Path, 4, 512, video.DurationSeconds, ct);
                                else if (post.Media.FirstOrDefault(m => !m.IsVideo && File.Exists(m.ThumbnailPath ?? m.Path)) is PostMedia image)
                                {
                                    string preview = image.ThumbnailPath ?? image.Path;
                                    if (preview.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || preview.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                                        frames.Add(await File.ReadAllBytesAsync(preview, ct));
                                }
                            }
                            ai = await captioner.GenerateAiAsync(new CaptionRequest
                            {
                                Settings = blog.Strategy.Ai,
                                BlogName = blog.Name,
                                BlogTitle = blog.Title,
                                BlogDescription = blog.Description,
                                Kind = post.Kind,
                                OriginalCaption = post.Content?.OriginalCaption,
                                Origin = post.Content?.Origin,
                                RecentCaptions = snap.Recent,
                                Frames = frames,
                                ExtraInstruction = extraInstruction ?? post.CaptionInfo.Direction,
                                TagCandidates = TagCandidates(blog.Strategy),
                            }, ct);
                            caption = ai.Caption;
                            aiTags = await ChooseAiTagsAsync(blog.Strategy, ai.Tags, ct);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            error = ex.Message;
                        }
                        break;
                }
            }

            bool keptOldCaption = false;
            bool applied = store.Mutate(s =>
            {
                var live = s.FindPost(postId);
                if (live == null || !(live.Status is PostStatus.Planned or PostStatus.Ready or PostStatus.AwaitingApproval or PostStatus.Draft)) return false;
                var liveBlog = s.Blog(live.BlogId);
                if (liveBlog == null) return false;
                bool changed = false;

                foreach (var (index, m) in mediaUpdates)
                {
                    if (index >= live.Media.Count || live.Media[index].Path != m.Path) continue;
                    live.Media[index] = m;
                    changed = true;
                }

                // Written for a clip or a caption style the post no longer has (it was swapped, or the strategy changed,
                // meanwhile): drop it and leave the post as it is for the next pass. Both replace CaptionInfo.
                bool stale = !ReferenceEquals(live.CaptionInfo, snap.LiveCaptionInfo) || live.CaptionInfo.Mode != mode
                    || live.Content?.Key != post.Content?.Key || live.Media.FirstOrDefault()?.Path != post.Media.FirstOrDefault()?.Path;
                if (stale)
                {
                    if (changed) s.Touch(live, now);
                    return changed;
                }

                if (wantCaption && (forceRegenerate || (live.CaptionPending && !live.CaptionInfo.Edited)))
                {
                    if (mode == CaptionMode.Rotate) caption = OmniTumblrCaptioner.NextFromPool(liveBlog);
                    if (caption != null)
                    {
                        live.Caption = caption;
                        live.CaptionPending = false;
                        live.CaptionInfo.Error = null;
                        live.CaptionInfo.Failures = 0;
                        live.CaptionInfo.RetryAfterUtc = null;
                        live.CaptionInfo.GeneratedUtc = now;
                        live.CaptionInfo.Edited = false;
                        if (ai != null)
                        {
                            live.CaptionInfo.Model = ai.Model;
                            live.CaptionInfo.UsedVision = ai.UsedVision;
                            live.CaptionInfo.AltText = ai.AltText;
                            // Fixed + rotating tags were chosen at planning time; the caption's tags fill the rest,
                            // replacing the ones an earlier caption for this post added.
                            var chosen = aiTags ?? new TagVetting { Kept = ai.Tags };
                            (live.Tags, live.CaptionInfo.SuggestedTags) = MergeAiTags(liveBlog.Strategy, live.Tags, live.CaptionInfo.SuggestedTags, chosen.Kept);
                            live.CaptionInfo.DroppedTags = chosen.Dropped;
                            live.CaptionInfo.TagsResearched = chosen.Researched;
                            if (chosen.Dropped.Count > 0)
                                s.AddEvent(EventLevel.Info, "tags.dropped",
                                    $"@{liveBlog.Name}: left out {chosen.Dropped.Count} suggested tag(s) nobody else on Tumblr uses ({string.Join(", ", chosen.Dropped.Take(6).Select(t => "#" + t))}).",
                                    liveBlog.BlogId, postId, now);
                        }
                        if (mode == CaptionMode.Rotate) s.MarkBlog(liveBlog.BlogId);
                        changed = true;
                    }
                    else if (error != null && !live.CaptionPending)
                    {
                        // A rewrite someone asked for failed: the caption the post already has is better than the fallback.
                        live.CaptionInfo.Error = error;
                        keptOldCaption = true;
                        changed = true;
                    }
                    else if (error != null)
                    {
                        live.CaptionInfo.Failures++;
                        live.CaptionInfo.Error = error;
                        var wait = CaptionBackoff[Math.Min(live.CaptionInfo.Failures - 1, CaptionBackoff.Length - 1)];
                        // However often it has failed, the caption is worth waiting for until the post is nearly due. The
                        // last try is brought forward to that moment, so that the fallback is in place in time.
                        DateTime lastTry = live.ScheduledUtc - CaptionDeadline;
                        bool deadline = lastTry <= now;
                        if (deadline && wait > OverdueCaptionWait) wait = OverdueCaptionWait;
                        live.CaptionInfo.RetryAfterUtc = !deadline && now + wait > lastTry ? lastTry : now + wait;
                        if (deadline && liveBlog.Strategy.Ai.Fallback != CaptionFallback.Hold)
                        {
                            live.Caption = liveBlog.Strategy.Ai.Fallback == CaptionFallback.Fixed ? liveBlog.Strategy.FixedCaption ?? "" : "";
                            live.CaptionPending = false;
                            s.AddEvent(EventLevel.Warning, "caption.fallback",
                                $"@{liveBlog.Name}: AI caption failed {live.CaptionInfo.Failures}×; using the {liveBlog.Strategy.Ai.Fallback.ToString().ToLowerInvariant()} fallback. ({error})",
                                liveBlog.BlogId, postId, now);
                        }
                        else if (live.CaptionInfo.Failures == 1)
                        {
                            s.AddEvent(EventLevel.Warning, "caption.failed", $"@{liveBlog.Name}: AI caption failed; retrying in {wait.TotalMinutes:0} min. ({error})", liveBlog.BlogId, postId, now);
                        }
                        live.BlockedReason = live.CaptionPending ? "Waiting for an AI caption: " + error : null;
                        changed = true;
                    }
                }

                if (live.Status == PostStatus.Planned && !live.CaptionPending)
                {
                    live.Status = liveBlog.RequireApproval && !live.Approved ? PostStatus.AwaitingApproval : PostStatus.Ready;
                    if (live.BlockedReason?.StartsWith("Waiting for an AI caption") == true) live.BlockedReason = null;
                    changed = true;
                }
                if (changed) s.Touch(live, now);
                return changed;
            });
            if (keptOldCaption) throw new CaptionGenerationException($"The caption was not rewritten, and the post keeps the one it had. {error}");
            return applied;
        }
    }
}
