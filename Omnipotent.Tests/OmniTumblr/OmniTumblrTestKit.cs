using Omnipotent.Services.OmniTumblr.Api;
using Omnipotent.Services.OmniTumblr.Engine;
using Omnipotent.Services.OmniTumblr.Models;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Omnipotent.Tests.OmniTumblr
{
    /// <summary>Classes that set OmniTumblrStrategyRules.FolderRoots, which is one for the whole process, take turns.</summary>
    [CollectionDefinition(Name)]
    public sealed class FolderRootsCollection { public const string Name = "OmniTumblr folder roots"; }

    internal sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "omnitumblr-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string File(string name, int bytes = 2048)
        {
            string full = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            System.IO.File.WriteAllBytes(full, RandomNumberGenerator.GetBytes(bytes));
            return full;
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { }
        }
    }

    internal sealed class TestClock
    {
        public TestClock(DateTime startUtc) => Now = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
        public DateTime Now { get; set; }
        public void Advance(TimeSpan by) => Now = Now + by;
        public Func<DateTime> Func => () => Now;
    }

    /// <summary>A scriptable Tumblr: records every call; each endpoint's behaviour is a replaceable delegate.</summary>
    internal sealed class FakeTumblrApi : ITumblrApi
    {
        private readonly Func<DateTime> utcNow;
        /// <param name="utcNow">What time it is on this Tumblr: the clock of the engine under test, never the real one.</param>
        public FakeTumblrApi(Func<DateTime> utcNow) => this.utcNow = utcNow;

        public ConcurrentQueue<string> Calls { get; } = new();
        public List<(string Blog, NpfPostRequest Request)> Created { get; } = new();
        public List<TumblrPostSummary> PublishedPosts { get; } = new();
        public int CreateCalls;

        public Func<TumblrCredentials, TumblrUserInfo> UserInfo { get; set; } = _ => new TumblrUserInfo
        {
            Name = "klives",
            Blogs = new List<TumblrBlogRef>
            {
                new() { Name = "memeblog", Uuid = "t:meme", Title = "Meme Blog", Url = "https://memeblog.tumblr.com/", Followers = 120, Primary = true },
                new() { Name = "sideblog", Uuid = "t:side", Title = "Side Blog", Url = "https://sideblog.tumblr.com/", Followers = 7 },
            },
        };
        public Func<string, NpfPostRequest, Task<TumblrCreatedPost>>? OnCreate { get; set; }
        public Func<int, TumblrPostsPage>? OnGetPosts { get; set; }
        public Func<string, TumblrNotesSummary>? OnNotes { get; set; }
        public Func<long?, TumblrNotificationsPage>? OnNotifications { get; set; }
        /// <summary>Tag (lower case) → every public post under it, as Tumblr's listing would hold them. A tag not here has no posts.</summary>
        public Dictionary<string, List<TumblrPostSummary>> Tagged { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Func<string, long?, List<TumblrPostSummary>>? OnTagged { get; set; }
        public Dictionary<string, TumblrLimit> Limits { get; set; } = new();
        public Func<string, string, (string, string)> OnRequestToken { get; set; } = (key, secret) => ("req-token", "req-secret");
        public Func<string, (string, string)> OnAccessToken { get; set; } = verifier => ("access-token", "access-secret");
        public Func<string, TumblrOAuth2Token> OnCodeExchange { get; set; } = code => new TumblrOAuth2Token { AccessToken = "oauth2-access", RefreshToken = "oauth2-refresh-1", ExpiresIn = 2520, Scope = "basic write offline_access" };
        public Func<string, TumblrOAuth2Token> OnRefresh { get; set; } = refresh => new TumblrOAuth2Token { AccessToken = "oauth2-access-2", RefreshToken = "oauth2-refresh-2", ExpiresIn = 2520 };
        public List<TumblrCredentials> CredentialsSeen { get; } = new();

        public Task<TumblrUserInfo> GetUserInfoAsync(TumblrCredentials creds, CancellationToken ct)
        {
            Calls.Enqueue("user/info");
            CredentialsSeen.Add(creds);
            return Task.FromResult(UserInfo(creds));
        }

        public Task<Dictionary<string, TumblrLimit>> GetUserLimitsAsync(TumblrCredentials creds, CancellationToken ct)
        {
            Calls.Enqueue("user/limits");
            return Task.FromResult(Limits);
        }

        public Task<TumblrBlogInfo> GetBlogInfoAsync(TumblrCredentials creds, string blog, CancellationToken ct)
        {
            Calls.Enqueue("blog/info:" + blog);
            return Task.FromResult(new TumblrBlogInfo { Name = blog.StartsWith("t:") ? "memeblog" : blog, Uuid = "t:meme", Title = "Meme Blog", Posts = 42 });
        }

        public Task<long?> GetFollowerCountAsync(TumblrCredentials creds, string blog, CancellationToken ct)
        {
            Calls.Enqueue("blog/followers:" + blog);
            return Task.FromResult<long?>(130);
        }

        public Task<TumblrPostsPage> GetPostsAsync(TumblrCredentials creds, string blog, int offset, int limit, CancellationToken ct)
        {
            Calls.Enqueue($"blog/posts:{blog}:{offset}");
            if (OnGetPosts != null) return Task.FromResult(OnGetPosts(offset));
            lock (PublishedPosts)
                return Task.FromResult(new TumblrPostsPage
                {
                    Posts = PublishedPosts.OrderByDescending(p => p.PublishedUtc).Skip(offset).Take(limit).ToList(),
                    TotalPosts = PublishedPosts.Count,
                });
        }

        public Task<TumblrNotesSummary> GetNotesSummaryAsync(TumblrCredentials creds, string blog, string postId, CancellationToken ct)
        {
            Calls.Enqueue("blog/notes:" + postId);
            return Task.FromResult(OnNotes?.Invoke(postId) ?? new TumblrNotesSummary { TotalNotes = 10, TotalLikes = 6, TotalReblogs = 3 });
        }

        public Task<TumblrNotificationsPage> GetNotificationsAsync(TumblrCredentials creds, string blog, long? before, CancellationToken ct)
        {
            Calls.Enqueue("blog/notifications");
            return Task.FromResult(OnNotifications?.Invoke(before) ?? new TumblrNotificationsPage());
        }

        public Task<List<TumblrPostSummary>> GetTaggedAsync(TumblrCredentials creds, string tag, long? before, CancellationToken ct)
        {
            Calls.Enqueue($"tagged:{tag}{(before.HasValue ? ":before" : "")}");
            if (OnTagged != null) return Task.FromResult(OnTagged(tag, before));
            // Newest first, 20 a page, older than "before" — as the real listing pages.
            var all = Tagged.TryGetValue(tag, out var posts) ? posts : new List<TumblrPostSummary>();
            DateTime cutoff = before.HasValue ? DateTimeOffset.FromUnixTimeSeconds(before.Value).UtcDateTime : DateTime.MaxValue;
            return Task.FromResult(all.Where(p => p.PublishedUtc < cutoff).OrderByDescending(p => p.PublishedUtc).Take(20).ToList());
        }

        public async Task<TumblrCreatedPost> CreatePostAsync(TumblrCredentials creds, string blog, NpfPostRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref CreateCalls);
            Calls.Enqueue("blog/posts:create:" + blog);
            lock (Created) Created.Add((blog, request));
            if (OnCreate != null) return await OnCreate(blog, request);
            string id = (1000000000000L + CreateCalls).ToString();
            lock (PublishedPosts)
                PublishedPosts.Add(new TumblrPostSummary { Id = id, Slug = request.Slug, PublishedUtc = utcNow(), Tags = (request.Tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList() });
            return new TumblrCreatedPost { Id = id };
        }

        public Task DeletePostAsync(TumblrCredentials creds, string blog, string postId, CancellationToken ct)
        {
            Calls.Enqueue("blog/post:delete:" + postId);
            return Task.CompletedTask;
        }

        public Task<(string Token, string Secret)> GetOAuth1RequestTokenAsync(string consumerKey, string consumerSecret, string callbackUrl, CancellationToken ct)
        {
            Calls.Enqueue("oauth/request_token");
            return Task.FromResult(OnRequestToken(consumerKey, consumerSecret));
        }

        public Task<(string Token, string Secret)> GetOAuth1AccessTokenAsync(string consumerKey, string consumerSecret, string requestToken, string requestTokenSecret, string verifier, CancellationToken ct)
        {
            Calls.Enqueue($"oauth/access_token:{requestToken}:{requestTokenSecret}:{verifier}");
            return Task.FromResult(OnAccessToken(verifier));
        }

        public string BuildOAuth1AuthorizeUrl(string requestToken) => "https://www.tumblr.com/oauth/authorize?oauth_token=" + requestToken;

        public string BuildOAuth2AuthorizeUrl(string consumerKey, string state, string redirectUri) => $"https://www.tumblr.com/oauth2/authorize?state={state}";

        public Task<TumblrOAuth2Token> ExchangeOAuth2CodeAsync(string consumerKey, string consumerSecret, string code, string redirectUri, CancellationToken ct)
        {
            Calls.Enqueue("oauth2/code:" + code);
            return Task.FromResult(OnCodeExchange(code));
        }

        public Task<TumblrOAuth2Token> RefreshOAuth2TokenAsync(string consumerKey, string consumerSecret, string refreshToken, CancellationToken ct)
        {
            Calls.Enqueue("oauth2/refresh:" + refreshToken);
            return Task.FromResult(OnRefresh(refreshToken));
        }
    }

    internal sealed class FakeCaptionModel : ICaptionModel
    {
        public Queue<Func<string>> Replies { get; } = new();
        public List<(string System, string User, int Images)> Calls { get; } = new();
        /// <summary>What each call was allowed to spend, in step with <see cref="Calls"/>.</summary>
        public List<ReplyBudget> Budgets { get; } = new();
        /// <summary>Which calls (counted from 1) hit the output ceiling.</summary>
        public Func<int, bool> CutsOff { get; set; } = _ => false;
        public bool Images { get; set; } = true;
        public bool Available { get; set; } = true;
        /// <summary>Set, KliveLLM's routing refuses every call with this reason, and says so when asked beforehand.</summary>
        public string? Refusal { get; set; }
        public string Default { get; set; } = "{\"caption\": \"when the build finally passes\", \"tags\": [\"Programming\", \"#relatable\"], \"alt_text\": \"A cat at a keyboard.\"}";

        public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(Available);
        public Task<string?> RefusalAsync(CancellationToken ct) => Task.FromResult(Refusal);
        public Task<bool> SupportsImagesAsync(string? model, CancellationToken ct) => Task.FromResult(Images);

        public Task<CaptionModelReply> CompleteAsync(string systemPrompt, string userPrompt, IReadOnlyList<byte[]> jpegImages, string? model, ReplyBudget budget, CancellationToken ct)
        {
            int call;
            lock (Calls)
            {
                Calls.Add((systemPrompt, userPrompt, jpegImages.Count));
                Budgets.Add(budget);
                call = Calls.Count;
            }
            if (Refusal != null)
                throw new Omnipotent.Services.KliveLLM.RemoteLLMException(Omnipotent.Services.KliveLLM.RemoteLLMFailureKind.RouterUnavailable, Refusal, "KliveLLM", "");
            string text = Replies.Count > 0 ? Replies.Dequeue()() : Default;
            return Task.FromResult(new CaptionModelReply { Text = text, Model = "test-model", CutOff = CutsOff(call) });
        }
    }

    internal sealed class FakeReelCatalog : IReelCatalog
    {
        public List<ReelInfo> Reels { get; } = new();
        public Dictionary<string, IReadOnlyList<string>> Niches { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsReady { get; set; } = true;
        /// <summary>Post id → a preview MemeScraper already made for that reel.</summary>
        public Dictionary<string, string> Thumbnails { get; } = new(StringComparer.Ordinal);
        public IReadOnlyList<ReelInfo> GetReels() => Reels;
        public IReadOnlyDictionary<string, IReadOnlyList<string>> GetSourceNiches() => Niches;
        public string? ExistingThumbnail(string postId) => Thumbnails.TryGetValue(postId, out var path) ? path : null;
    }

    /// <summary>
    /// Every file is its own clip unless <see cref="SameClip"/> says otherwise, as when an Instagram account
    /// reposts another's video: then they share one fingerprint.
    /// </summary>
    internal sealed class FakeFingerprinter : IMediaFingerprinter
    {
        private readonly ConcurrentDictionary<string, string> clipOf = new(StringComparer.OrdinalIgnoreCase);
        public int Calls;
        /// <summary>Files ffmpeg can't read.</summary>
        public Func<string, bool> Unreadable { get; set; } = _ => false;

        public void SameClip(params string[] paths)
        {
            foreach (string path in paths) clipOf[path] = paths[0];
        }

        public Task<MediaFingerprint?> FingerprintAsync(string path, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Unreadable(path)) return Task.FromResult<MediaFingerprint?>(null);
            string clip = clipOf.TryGetValue(path, out var c) ? c : path;
            var rng = new Random((int)OmniTumblrScheduleMath.Fnv1a(clip.ToLowerInvariant()));
            var frames = Enumerable.Range(0, 30).Select(_ => new FrameHash((ulong)rng.NextInt64() | 1UL, ulong.MaxValue)).ToArray();
            return Task.FromResult<MediaFingerprint?>(OmniTumblrFingerprintMath.Create(15, frames, frames));
        }
    }

    /// <summary>The real engine components wired to fakes, on a temp directory and a controllable clock.</summary>
    internal sealed class Harness : IDisposable
    {
        public TempDir Dir { get; } = new();
        public TestClock Clock { get; }
        public FakeTumblrApi Api { get; }
        public FakeCaptionModel Model { get; } = new();
        public FakeReelCatalog Catalog { get; } = new();
        public List<string> Alerts { get; } = new();
        public OmniTumblrStore Store { get; }
        public OmniTumblrAuth Auth { get; }
        public OmniTumblrMediaTools Media { get; }
        public OmniTumblrContentSources Content { get; }
        public OmniTumblrCaptioner Captioner { get; }
        public FakeFingerprinter Fingerprinter { get; } = new();
        public OmniTumblrFingerprints Fingerprints { get; }
        public OmniTumblrPlanner Planner { get; }
        public OmniTumblrPublisher Publisher { get; }
        public OmniTumblrApiBudget Budget { get; }
        public OmniTumblrAnalyticsSync Sync { get; }
        /// <summary>
        /// Tag research over the fake listings in <see cref="FakeTumblrApi.Tagged"/>. Not wired into
        /// <see cref="Planner"/> or <see cref="Sync"/>; <see cref="ResearchPlanner"/> and <see cref="ResearchSync"/> use it.
        /// </summary>
        public OmniTumblrTagResearch TagResearch { get; }
        public OmniTumblrPlanner ResearchPlanner { get; }
        public OmniTumblrAnalyticsSync ResearchSync { get; }
        /// <summary>Curated reblogs over <see cref="FakeTumblrApi.Tagged"/>, screened by <see cref="Model"/>, with pictures from <see cref="Pictures"/>.</summary>
        public OmniTumblrCurator Curator { get; }
        /// <summary>Picture URL → bytes. A URL not here does not load.</summary>
        public Dictionary<string, byte[]> Pictures { get; } = new(StringComparer.Ordinal);
        /// <summary>Shared by the publisher and sync, as in production. The fake API does not report to it; tests do, as the real client would.</summary>
        public TumblrEdgeGate Gate { get; }
        public List<string> RefilledFor { get; } = new();

        public Harness(DateTime? startUtc = null)
        {
            Clock = new TestClock(startUtc ?? new DateTime(2026, 10, 7, 12, 0, 0, DateTimeKind.Utc));
            Api = new FakeTumblrApi(Clock.Func);
            Store = new OmniTumblrStore(Path.Combine(Dir.Path, "data"), _ => { }, new OmniTumblrVault(RandomNumberGenerator.GetBytes(32)));
            Store.Load();
            Media = new OmniTumblrMediaTools(Path.Combine(Dir.Path, "no-ffmpeg-here"));
            Content = new OmniTumblrContentSources(Catalog, Media, Store.LibraryDirectory);
            Captioner = new OmniTumblrCaptioner(Model);
            Auth = new OmniTumblrAuth(Store, Api, Clock.Func);
            Fingerprints = new OmniTumblrFingerprints(Store, Fingerprinter, Clock.Func);
            Planner = new OmniTumblrPlanner(Store, Content, Captioner, Media, Clock.Func, Fingerprints);
            Gate = new TumblrEdgeGate(Clock.Func);
            Publisher = new OmniTumblrPublisher(Store, Api, Auth, Clock.Func, message => { lock (Alerts) Alerts.Add(message); return Task.CompletedTask; }, Gate)
            {
                ReconcileDelay = TimeSpan.Zero,
                OnContentFailure = postId => { lock (RefilledFor) RefilledFor.Add(postId); return Task.CompletedTask; },
            };
            Budget = new OmniTumblrApiBudget(Clock.Func);
            Sync = new OmniTumblrAnalyticsSync(Store, Api, Auth, Budget, Clock.Func, _ => { }, Gate);
            TagResearch = new OmniTumblrTagResearch(Store, Api, Auth, Clock.Func, Budget, Gate);
            ResearchPlanner = new OmniTumblrPlanner(Store, Content, Captioner, Media, Clock.Func, Fingerprints, TagResearch);
            ResearchSync = new OmniTumblrAnalyticsSync(Store, Api, Auth, Budget, Clock.Func, _ => { }, Gate, TagResearch);
            Curator = new OmniTumblrCurator(Store, Api, Auth, Model, Media, Clock.Func, Budget, Gate)
            {
                FetchPicture = (url, _) => Task.FromResult(Pictures.TryGetValue(url, out var bytes) ? bytes : null),
            };
        }

        /// <summary>
        /// Files someone else's original post under a tag, complete with what a reblog of it needs. With
        /// <paramref name="picture"/> it has a small JPEG on Tumblr's media host that <see cref="Pictures"/> serves.
        /// </summary>
        public TumblrPostSummary AddCandidate(string tag, string id, string blog, long notes, double ageHours, string type = "photo", bool picture = true, string? text = null)
        {
            if (!Api.Tagged.TryGetValue(tag, out var list)) Api.Tagged[tag] = list = new List<TumblrPostSummary>();
            var post = new TumblrPostSummary
            {
                Id = id,
                BlogName = blog,
                BlogUuid = "t:" + blog,
                ReblogKey = "key-" + id,
                PublishedUtc = Clock.Now.AddHours(-ageHours),
                NoteCount = notes,
                Type = type,
                Tags = new List<string> { tag, "relatable" },
                Summary = text ?? "when the wifi drops mid-download",
                PostUrl = $"https://www.tumblr.com/{blog}/{id}",
            };
            if (picture && type != "text")
            {
                string url = $"https://64.media.tumblr.com/{id}/s640x960/picture.jpg";
                post.Images.Add(new TumblrImage { Url = url, Type = "image/jpeg", Width = 640 });
                Pictures[url] = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.Concat(RandomNumberGenerator.GetBytes(400)).ToArray();
            }
            list.Add(post);
            return post;
        }

        /// <summary>
        /// Files <paramref name="count"/> posts by other blogs under a tag, one every <paramref name="every"/>
        /// back from <paramref name="newestAge"/> ago, each with <paramref name="notes"/> notes.
        /// </summary>
        public void SeedTag(string tag, int count, TimeSpan every, long notes, TimeSpan? newestAge = null, string type = "photo", params string[] alsoTagged)
        {
            if (!Api.Tagged.TryGetValue(tag, out var list)) Api.Tagged[tag] = list = new List<TumblrPostSummary>();
            DateTime newest = Clock.Now - (newestAge ?? TimeSpan.FromMinutes(5));
            for (int i = 0; i < count; i++)
                list.Add(new TumblrPostSummary
                {
                    Id = $"{tag}-{list.Count}",
                    BlogName = "someone" + (i % 7),
                    PublishedUtc = newest - TimeSpan.FromTicks(every.Ticks * i),
                    NoteCount = notes,
                    Type = type,
                    Tags = new[] { tag }.Concat(alsoTagged).ToList(),
                });
        }

        /// <summary>What the real client does on a bare nginx 403: tell the gate, then throw.</summary>
        public TumblrApiException EdgeRefusal(string label = "blog/posts:create")
        {
            Gate.RecordRefused(label);
            return new TumblrApiException(TumblrErrorKind.EdgeBlocked, 403, null, $"{label} failed (403): 403 Forbidden (HTML page from Tumblr's nginx edge, not an API response)", label);
        }

        /// <summary>Configures the app and a healthy OAuth1 connection; returns the connection id.</summary>
        public string Connect(string userName = "klives")
        {
            return Store.Mutate(s =>
            {
                s.App.ConsumerKeyCipher = s.Vault.Protect("consumer-key", "app:consumer-key");
                s.App.ConsumerSecretCipher = s.Vault.Protect("consumer-secret", "app:consumer-secret");
                s.App.ConsumerKeyHint = "-key";
                var conn = new OmniTumblrConnection { UserName = userName, AuthMode = TumblrAuthMode.OAuth1, Health = ConnectionHealth.Healthy };
                conn.TokenCipher = s.Vault.Protect("token", $"conn:{conn.ConnectionId}:token");
                conn.TokenSecretCipher = s.Vault.Protect("token-secret", $"conn:{conn.ConnectionId}:token-secret");
                conn.Blogs = Api.UserInfo(new TumblrCredentials()).Blogs;
                s.Connections[conn.ConnectionId] = conn;
                s.MarkApp();
                s.MarkConnections();
                return conn.ConnectionId;
            });
        }

        public string AddBlog(string connectionId, Action<OmniTumblrBlog>? configure = null, string name = "memeblog")
        {
            return Store.Mutate(s =>
            {
                var blog = new OmniTumblrBlog { Name = name, Uuid = "t:" + name, ConnectionId = connectionId, Strategy = OmniTumblrStrategy.CreateDefault() };
                blog.Strategy.JitterMinutes = 0;
                configure?.Invoke(blog);
                s.Blogs[blog.BlogId] = blog;
                s.PostsOf(blog.BlogId);
                s.InsightsOf(blog.BlogId);
                s.MarkBlog(blog.BlogId);
                return blog.BlogId;
            });
        }

        public ReelInfo AddReel(string postId, string owner = "memesource", long views = 1000, DateTime? created = null)
        {
            var reel = new ReelInfo
            {
                PostId = postId,
                ShortCode = "sc" + postId,
                Owner = owner,
                Description = "original caption #fyp follow @memesource",
                Views = views,
                Likes = views / 10,
                CreatedUtc = created ?? Clock.Now.AddDays(-2),
                DownloadedUtc = Clock.Now.AddDays(-1),
                FilePath = Dir.File($"reels/{postId}.mp4"),
                Url = $"https://www.instagram.com/reel/sc{postId}/",
            };
            Catalog.Reels.Add(reel);
            return reel;
        }

        /// <summary>A Ready manual post due now with a real media file.</summary>
        public string AddReadyPost(string blogId, Action<OmniTumblrPost>? configure = null)
        {
            string media = Dir.File($"media/{Guid.NewGuid():N}.mp4");
            return Store.Mutate(s =>
            {
                var post = new OmniTumblrPost
                {
                    BlogId = blogId,
                    Status = PostStatus.Ready,
                    Origin = PostOrigin.Manual,
                    Kind = PostKind.Video,
                    ScheduledUtc = Clock.Now.AddMinutes(-1),
                    Approved = true,
                    Caption = "a caption",
                    Tags = new List<string> { "memes" },
                    Media = new List<PostMedia> { new() { Path = media, MimeType = "video/mp4", Bytes = 2048, Width = 720, Height = 1280, DurationSeconds = 12 } },
                };
                configure?.Invoke(post);
                s.PostsOf(blogId).Add(post);
                s.MarkPosts(blogId);
                return post.PostId;
            });
        }

        public OmniTumblrPost Post(string postId) => Store.Read(s => OmniTumblrStore.Clone(s.FindPost(postId)!));
        public OmniTumblrBlog Blog(string blogId) => Store.Read(s => OmniTumblrStore.Clone(s.Blog(blogId)!));
        public OmniTumblrConnection Connection(string id) => Store.Read(s => OmniTumblrStore.Clone(s.Connection(id)!));
        public List<OmniTumblrPost> Posts(string blogId) => Store.Read(s => s.PostsOf(blogId).Select(p => OmniTumblrStore.Clone(p)).ToList());

        public void Dispose()
        {
            try { Store.FlushAsync().GetAwaiter().GetResult(); } catch { }
            Dir.Dispose();
        }
    }
}
