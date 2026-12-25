using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Insights;
using Omnipotent.Services.OmniBlox.Marketing;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Services.OmniBlox.Pipeline.Tools;
using Omnipotent.Services.OmniBlox.Rbx;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>
    /// Plays the language model: each agent cycle of a role consumes the next scripted list of tool calls
    /// (then calls finish_cycle), and the one-shot sessions (labels, compliance, post-mortems) get canned JSON.
    /// Every tool result is logged so tests can assert on what the agents saw.
    /// </summary>
    internal sealed class ScriptedLlm : IOmniBloxLlm
    {
        private sealed class Session
        {
            public string Role = "";
            public List<(string Tool, object Args)> Steps = new();
            public int Next;
            public int Turns;
            public JObject? Finish;
            /// <summary>Every message in order, pictures as content hashes: what the provider would be sent.</summary>
            public List<string> Messages = new();
            public int LastPictureCount;
        }

        private readonly ConcurrentDictionary<string, Session> sessions = new();
        private readonly Dictionary<string, Queue<(List<(string, object)> Steps, JObject? Finish)>> scripts = new();

        public List<string> ToolResults { get; } = new();
        public List<string> Briefings { get; } = new();
        /// <summary>The message list of every label call, at the moment it was sent.</summary>
        public List<List<string>> LabelPrompts { get; } = new();
        public int ImageMessages { get; private set; }
        public bool Available { get; set; } = true;
        public TimeSpan PrefixLifetime { get; set; } = TimeSpan.FromMinutes(5);
        public string LabelJson { get; set; } = JsonConvert.SerializeObject(new
        {
            what = "low-poly pine tree",
            category = "nature",
            subcategory = "tree",
            style = "low-poly",
            themes = new[] { "forest" },
            description = "A tall pine tree with a brown trunk and a round green crown.",
            goodFor = new[] { "forest decoration" },
            pairsWith = new[] { "rocks", "bushes" },
            front = "front",
            walkable = false,
            quality = 7,
            issues = Array.Empty<string>(),
        });
        public string ComplianceJson { get; set; } = "{\"ok\": true, \"problems\": [], \"suggestions\": [\"add an update log\"]}";

        /// <summary>Answers to the compliance review given before <see cref="ComplianceJson"/>, and the output cap of each review call.</summary>
        public Queue<LlmTurn> ComplianceReplies { get; } = new();
        public List<int?> ComplianceCaps { get; } = new();

        /// <summary>Answers to <see cref="FakeRoblox"/>'s questionnaires: honest for an all-ages obby.</summary>
        public const string HonestQuestionnaireReply = "{\"answers\": [" +
            "{\"question\": \"q-violence\", \"choose\": [\"o-violence-no\"], \"fact\": \"Violence: none\"}," +
            "{\"question\": \"q-chat\", \"choose\": [\"o-chat-roblox\"], \"fact\": \"only Roblox's standard text chat\"}," +
            "{\"question\": \"q-summary\", \"text\": \"A colourful obby: jump across lava and reach the end.\", \"fact\": \"the pitch\"}," +
            "{\"question\": \"q-random\", \"choose\": [\"o-random-no\"], \"fact\": \"nothing paid is random\"}]}";

        /// <summary>The questionnaire answerer's replies, one per call (the last one repeats).</summary>
        public List<string> QuestionnaireReplies { get; } = new() { HonestQuestionnaireReply };
        public int QuestionnaireCalls { get; private set; }
        /// <summary>The message list of every questionnaire call, at the moment it was sent.</summary>
        public List<List<string>> QuestionnairePrompts { get; } = new();
        public string PostMortemJson { get; set; } = JsonConvert.SerializeObject(new
        {
            workedWell = "Short stages kept players moving; 40% reached stage 3.",
            didNotWork = "Few players bought the VIP pass.",
            lessons = new[]
            {
                new { topic = "mechanic", text = "Short obby stages with a checkpoint every few jumps keep new players going.", outcome = "worked", confidence = 0.6, tags = new[] { "obby" } },
                new { topic = "pricing", text = "A 149 Robux VIP pass sold poorly in a three-stage obby; offer cheaper boosts first.", outcome = "failed", confidence = 0.5, tags = new[] { "obby" } },
            },
        });

        public void Script(string role, params (string Tool, object Args)[] steps) => Script(role, null, steps);

        public void Script(string role, object? finish, params (string Tool, object Args)[] steps)
        {
            if (!scripts.TryGetValue(role, out var q)) scripts[role] = q = new();
            q.Enqueue((steps.ToList(), finish == null ? null : JObject.FromObject(finish)));
        }

        public int Pending(string role) => scripts.TryGetValue(role, out var q) ? q.Count : 0;

        public Task<(bool Ok, string? Reason)> CheckAvailableAsync(CancellationToken ct, Omnipotent.Services.KliveLLM.LlmCaller? lane = null) =>
            Task.FromResult(Available ? (true, (string?)null) : (false, "AIRouter is not the active provider (test)"));

        public bool HasSpareCapacity() => true;

        private static string RoleOf(string sessionId)
        {
            var parts = sessionId.Split('-');
            return parts.Length > 1 ? parts[1] : sessionId;
        }

        public void StartSession(string sessionId, string systemPrompt)
        {
            var s = new Session { Role = RoleOf(sessionId) };
            if (scripts.TryGetValue(s.Role, out var q) && q.Count > 0)
            {
                var (steps, finish) = q.Dequeue();
                s.Steps = steps;
                s.Finish = finish;
            }
            s.Messages.Add("system: " + systemPrompt);
            sessions[sessionId] = s;
        }

        public void AppendUser(string sessionId, string text, IReadOnlyList<byte[]>? pngImages = null) => Append(sessionId, "user (stamped)", text, pngImages);

        public void AppendStableUser(string sessionId, string text, IReadOnlyList<byte[]>? pngImages = null) => Append(sessionId, "user", text, pngImages);

        public void AppendAssistant(string sessionId, string text)
        {
            if (sessions.TryGetValue(sessionId, out var s)) s.Messages.Add("assistant: " + text);
        }

        private void Append(string sessionId, string role, string text, IReadOnlyList<byte[]>? pngImages)
        {
            if (pngImages is { Count: > 0 }) ImageMessages++;
            if (!sessions.TryGetValue(sessionId, out var s)) return;
            if (s.Turns == 0 && s.Role is not ("label" or "calibrate" or "compliance" or "postmortem" or "questionnaire")) Briefings.Add(text);
            var pictures = (pngImages ?? Array.Empty<byte[]>()).Select(p => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(p))[..12]);
            s.Messages.Add($"{role}: {text} [{string.Join(",", pictures)}]");
            s.LastPictureCount = pngImages?.Count ?? 0;
        }

        /// <summary>How many calibrations ran.</summary>
        public int Calibrations { get; private set; }

        /// <summary>Scores side-by-side models evenly from 9 (the first picture) down to 2 (the last).</summary>
        private static string CalibrationJson(int models) => JsonConvert.SerializeObject(new
        {
            scores = Enumerable.Range(1, models).Select(i => new
            {
                model = i,
                quality = Math.Round(9 - 7.0 * (i - 1) / Math.Max(1, models - 1), 1),
                issues = i * 2 > models ? new[] { "plain shapes and flat colours" } : Array.Empty<string>(),
            }),
        });

        public void AppendToolResult(string sessionId, string toolCallId, string toolName, string content)
        {
            lock (ToolResults) ToolResults.Add($"{RoleOf(sessionId)}.{toolName}: {content}");
        }

        public Task<LlmTurn> QueryAsync(string sessionId, IReadOnlyList<ToolDefinition> tools, LlmCallOptions options, CancellationToken ct)
        {
            var s = sessions[sessionId];
            s.Turns++;
            switch (s.Role)
            {
                case "label":
                    lock (LabelPrompts) LabelPrompts.Add(s.Messages.ToList());
                    return Text(LabelJson);
                case "calibrate":
                    Calibrations++;
                    return Text(CalibrationJson(s.LastPictureCount));
                case "compliance":
                    ComplianceCaps.Add(options.MaxTokens);
                    return ComplianceReplies.TryDequeue(out var reply) ? Task.FromResult(reply) : Text(ComplianceJson);
                case "postmortem": return Text(PostMortemJson);
                case "questionnaire":
                    lock (QuestionnairePrompts) QuestionnairePrompts.Add(s.Messages.ToList());
                    return Text(QuestionnaireReplies[Math.Min(QuestionnaireCalls++, QuestionnaireReplies.Count - 1)]);
            }
            if (s.Next < s.Steps.Count && tools.Any(t => t.Name == s.Steps[s.Next].Tool))
            {
                var (tool, args) = s.Steps[s.Next++];
                return Call(s, tool, args);
            }
            var finish = s.Finish ?? JObject.FromObject(new { summary = $"Scripted {s.Role} cycle done.", next_steps = new[] { "carry on" }, key_facts = new[] { $"{s.Role} ran" }, stage_complete = true });
            return Call(s, AgentCycleRunner.FinishToolName, finish);
        }

        public int DropPictures(string sessionId, int keepNewest) => 0;

        public void EndSession(string sessionId) => sessions.TryRemove(sessionId, out _);

        private static Task<LlmTurn> Text(string text) => Task.FromResult(new LlmTurn { Success = true, Text = text, PromptTokens = 900, CachedTokens = 600, CompletionTokens = 120, Model = "fake" });

        private int calls;

        /// <summary>
        /// Usage shaped like a warm append-only session: the first turn reuses only the role's cached head,
        /// each later turn re-sends the previous prompt (all of it served from cache) plus ~1.5K new tokens.
        /// </summary>
        private Task<LlmTurn> Call(Session session, string tool, object args)
        {
            long prompt = 6000 + 1500L * (session.Turns - 1);
            return Task.FromResult(new LlmTurn
            {
                Success = true,
                ToolCalls = new List<LlmToolCall> { new() { Id = "call_" + Interlocked.Increment(ref calls), Name = tool, ArgumentsJson = args is string s ? s : JsonConvert.SerializeObject(args) } },
                PromptTokens = prompt,
                CachedTokens = session.Turns == 1 ? 4500 : prompt - 1500,
                CompletionTokens = 200,
                Model = "fake",
            });
        }
    }

    /// <summary>A stand-in for every Roblox endpoint OmniBlox calls, recording what it was asked.</summary>
    internal sealed class FakeRoblox : HttpMessageHandler
    {
        public const long AssetId = 900001;
        public List<(string Method, string Url, string Body)> Requests { get; } = new();
        public byte[] ModelFile { get; set; } = Array.Empty<byte>();
        public byte[] Png { get; set; } = Array.Empty<byte>();
        /// <summary>What the game's engine test run answers: a green run of the kit's phases unless a test says otherwise.</summary>
        public string EngineOutput { get; set; } = "{\"results\":[{\"passed\":3,\"failed\":0,\"results\":[" +
            "{\"name\":\"Kit · profiles start fresh\",\"ok\":true,\"phase\":\"kit\",\"owner\":\"kit\"}," +
            "{\"name\":\"Load · every module loads\",\"ok\":true,\"phase\":\"load\",\"owner\":\"kit\"}," +
            "{\"name\":\"Boot · the server starts cleanly\",\"ok\":true,\"phase\":\"boot\",\"owner\":\"kit\"}],\"errors\":[],\"warnings\":[]}]}";
        /// <summary>Answer restartServers with 403, as a key without universe:write would get.</summary>
        public bool RestartRefused { get; set; }
        /// <summary>Roblox's edge firewall as it behaves live: a multipart body with a quoted boundary never reaches developer products (403 9009).</summary>
        public bool Firewall { get; set; } = true;
        /// <summary>Refuse every pass/product update with a 500, to exercise retries.</summary>
        public bool RefuseProductUpdates { get; set; }
        /// <summary>The next game-pass or developer-product create is made, but its answer is lost (a 502).</summary>
        public bool LoseNextCreateAnswer { get; set; }
        /// <summary>Answers the next game-pass or developer-product create, made all the same, instead of its id.</summary>
        public Func<HttpResponseMessage>? NextCreateAnswer { get; set; }
        /// <summary>Runs as a request (method, url, body) arrives, before it is answered.</summary>
        public Func<string, string, string, Task>? OnRequest { get; set; }
        /// <summary>Every game pass and developer product made, in order.</summary>
        public List<(bool GamePass, long Id, string Name)> Created { get; } = new();
        private long nextVersion = 1, nextId = 7000;

        // ── The owner's session (users, publish and the questionnaire service) ──
        /// <summary>The session cookie Roblox accepts; anything else is answered 401.</summary>
        public string AcceptedCookie { get; set; } = "cookie-1";
        /// <summary>When set, the next session call hands back this cookie (Roblox rotating the session) and accepts only it afterwards.</summary>
        public string? RotateTo { get; set; }
        public const string Csrf = "csrf-token-1";
        public int? PreviewMinimumAge { get; set; } = 0;
        public string PreviewRating { get; set; } = "Minimal";
        public bool HasAdditionalQuestionnaire { get; set; } = true;
        public List<(string QuestionnaireId, JArray Answers)> Submissions { get; } = new();
        public List<JArray> Published { get; } = new();
        /// <summary>What Roblox says of answers published from now on: assigned rates the experience at once, pending leaves it unrated until <see cref="Rate"/>, rejected never rates it, null loses them.</summary>
        public string? PublishState { get; set; } = "assigned";
        public string? PublishError { get; set; }
        /// <summary>The rating requests on record (id, state, error, last change), newest first.</summary>
        public List<(long Id, string State, string? Error, DateTime Updated)> PublishStatuses { get; } = new();
        /// <summary>A refused request sent again takes over its old row instead of adding one.</summary>
        public bool ReusesPublishRow { get; set; }
        /// <summary>Whether Roblox tells signed-out visitors the rating it assigned (it need not for a private experience).</summary>
        public bool ShowsRatingPublicly { get; set; } = true;
        /// <summary>Set once when the second part opens a few looks after the first is in.</summary>
        public int SecondPartLate { get; set; }
        /// <summary>The experience's genre on Roblox (null: none set, so its details are incomplete).</summary>
        public string? Genre { get; set; } = "classic_obby";
        /// <summary>Countries Roblox's preview lists the experience as unavailable in (code, name).</summary>
        public List<(string Code, string Name)> RestrictedCountries { get; } = new();
        /// <summary>The preview after the first look (the model corrected its answers); null keeps the same one.</summary>
        public (int Age, string Rating)? PreviewAfterRecheck { get; set; }
        public int Previews { get; private set; }

        /// <summary>Roblox finishes the newest rating request.</summary>
        public void Rate(string state = "assigned", string? error = null)
        {
            var row = PublishStatuses[0];
            PublishStatuses[0] = (row.Id, state, error, row.Updated.AddMinutes(1));
            if (state == "assigned" && ShowsRatingPublicly) Maturity = PreviewRating.ToLowerInvariant();
        }
        /// <summary>Create Experience calls that got past the session and CSRF checks (made or refused).</summary>
        public int CreateCalls { get; private set; }
        /// <summary>Answer Create Experience with a 500.</summary>
        public bool CreateRefused { get; set; }
        /// <summary>When set, accept only this many more store-thumbnail uploads and refuse the rest (400).</summary>
        public int? ThumbnailsAccepted { get; set; }
        /// <summary>Whether the API key reaches experiences created from now on (false: a key restricted to the ones it was given).</summary>
        public bool KeyReachesNew { get; set; } = true;
        /// <summary>Experiences the API key cannot change (Open Cloud answers 403).</summary>
        public HashSet<long> KeyUnreachable { get; } = new();
        public const long FirstCreatedUniverse = 8001;
        private long nextUniverse = FirstCreatedUniverse;

        // ── What Roblox tells a signed-out visitor about joining ──
        /// <summary>Every experience's playability status: GuestProhibited is a joinable game seen signed out; ContextualPlayabilityUnrated an unrated one.</summary>
        public string Playability { get; set; } = "GuestProhibited";
        /// <summary>Every experience's content maturity ("unrated" until its questionnaire is answered); publishing the questionnaire sets it from the preview.</summary>
        public string Maturity { get; set; } = "minimal";
        // ── Quick Log In (a new device signing in with a code the owner confirms) ──
        /// <summary>The code's status: Created until entered, UserLinked, Validated once confirmed, Cancelled; "Invalid" answers 400 CodeInvalid.</summary>
        public string QuickLoginStatus { get; set; } = "Created";
        /// <summary>Make the sign-in ask for a check of this type (e.g. captcha) instead of handing over a session.</summary>
        public string? QuickLoginChallenge { get; set; }
        /// <summary>The session a confirmed code signs in as (Roblox accepts it from then on).</summary>
        public string QuickLoginCookie { get; set; } = "cookie-quick";
        public const string QuickLoginExpiry = "2026-10-20T12:05:00Z";
        public int QuickLoginCodes { get; private set; }
        /// <summary>Sessions signed out through auth/v2/logout.</summary>
        public List<string> LoggedOut { get; } = new();
        /// <summary>Who users/authenticated says the session belongs to.</summary>
        public long SignedInUserId { get; set; } = 42;
        /// <summary>Experiences archived through the owner's session (develop configuration isArchived).</summary>
        public List<long> Archived { get; } = new();
        /// <summary>What API-key introspection says: the key "unknown-key" is not known; every other belongs to KeyOwner.</summary>
        public long KeyOwner { get; set; } = 42;
        public bool KeyEnabled { get; set; } = true;
        /// <summary>Refuse every place upload as Roblox refuses another account's key (what a key pasted from a new account met on Nov 2 2026).</summary>
        public bool RefusePlaceUploads { get; set; }

        private HttpResponseMessage? QuickLogin(HttpRequestMessage request, string path)
        {
            if (path == "/auth-token-service/v1/login/create")
            {
                QuickLoginCodes++;
                QuickLoginStatus = "Created";
                return Json(new { code = "QK7Z2P", status = "Created", privateKey = "pk-" + QuickLoginCodes, expirationTime = QuickLoginExpiry, imagePath = "/auth-token-service/v1/login/qr" });
            }
            if (path == "/auth-token-service/v1/login/status")
            {
                if (QuickLoginStatus == "Invalid") return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("\"CodeInvalid\"", Encoding.UTF8, "application/json") };
                bool linked = QuickLoginStatus is "UserLinked" or "Validated";
                return Json(new { status = QuickLoginStatus, accountName = linked ? "Ow***" : null, accountPictureUrl = (string?)null, expirationTime = QuickLoginExpiry });
            }
            if (path == "/auth-token-service/v1/login/cancel") { QuickLoginStatus = "Cancelled"; return Json(new { }); }
            if (request.RequestUri!.Host != "auth.roblox.com") return null;
            if (!(request.Headers.TryGetValues("X-CSRF-TOKEN", out var t) && t.Contains(Csrf)))
            {
                var refused = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"errors\":[{\"code\":0,\"message\":\"Token Validation Failed\"}]}", Encoding.UTF8, "application/json") };
                refused.Headers.Add("x-csrf-token", Csrf);
                return refused;
            }
            if (path == "/v2/logout")
            {
                string cookie = request.Headers.TryGetValues("Cookie", out var c) ? string.Join("; ", c) : "";
                lock (LoggedOut) LoggedOut.Add(cookie.Replace(".ROBLOSECURITY=", ""));
                return Json(new { });
            }
            if (path != "/v2/login") return null;
            if (QuickLoginChallenge != null)
            {
                var challenged = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"errors\":[{\"code\":0,\"message\":\"Challenge is required to authorize the request\"}]}", Encoding.UTF8, "application/json") };
                challenged.Headers.Add("rblx-challenge-id", "ch-1");
                challenged.Headers.Add("rblx-challenge-type", QuickLoginChallenge);
                return challenged;
            }
            if (QuickLoginStatus != "Validated") return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"errors\":[{\"code\":1,\"message\":\"Incorrect username or password.\"}]}", Encoding.UTF8, "application/json") };
            AcceptedCookie = QuickLoginCookie;
            var signedIn = Json(new { user = new { id = SignedInUserId, name = "Owner", displayName = "Owner" }, isBanned = false });
            signedIn.Headers.Add("Set-Cookie", $".ROBLOSECURITY={QuickLoginCookie}; domain=.roblox.com; expires=Thu, 28 Oct 2027 00:00:00 GMT; path=/; secure; HttpOnly");
            return signedIn;
        }

        /// <summary>Answer both of those with 503, as an outage would.</summary>
        public bool ReachDown { get; set; }
        /// <summary>Analytics metrics answered as Roblox answers a metric it does not serve for the experience (400, code 2001).</summary>
        public HashSet<string> UnavailableMetrics { get; } = new(StringComparer.Ordinal);

        public IEnumerable<string> Urls(string method) => Requests.Where(r => r.Method == method).Select(r => r.Url);

        /// <summary>The main questionnaire: violence (with a follow-up under "Yes"), chat, and a text question.</summary>
        public static JObject MainQuestionnaire() => JObject.Parse(@"{""id"":""main-1"",""name"":""Maturity & Compliance"",""description"":""About your experience"",""sections"":[
            {""id"":""s-violence"",""name"":""Violence"",""description"":""Combat and harm"",""questions"":[
              {""id"":""q-violence"",""text"":""Does your experience contain <b>violence</b>?"",""type"":""RadioButtonQuestion"",""helpInfo"":{""title"":""Violence"",""text"":""Any combat, weapons or harm."",""examples"":[{""title"":""Example"",""text"":""Sword fights""}]},""options"":[
                {""id"":""o-violence-no"",""text"":""No""},
                {""id"":""o-violence-yes"",""text"":""Yes"",""childQuestions"":[{""id"":""q-violence-kind"",""text"":""What kind?"",""type"":""CheckBoxQuestion"",""options"":[{""id"":""o-kind-mild"",""text"":""Mild, unrealistic""},{""id"":""o-kind-real"",""text"":""Realistic""}]}]}]}]},
            {""id"":""s-social"",""name"":""Social"",""description"":"""",""questions"":[
              {""id"":""q-chat"",""text"":""How can players communicate?"",""type"":""RadioButtonQuestion"",""options"":[{""id"":""o-chat-roblox"",""text"":""Only Roblox's chat""},{""id"":""o-chat-custom"",""text"":""Custom chat or voice""}]}]},
            {""id"":""s-about"",""name"":""About"",""description"":"""",""questions"":[
              {""id"":""q-summary"",""text"":""Describe your experience in a sentence."",""type"":""TextBoxQuestion"",""maxInputLength"":200}]}]}");

        public static JObject AdditionalQuestionnaire() => JObject.Parse(@"{""id"":""add-1"",""name"":""Additional questions"",""description"":""Purchases"",""sections"":[
            {""id"":""s-pay"",""name"":""Purchases"",""description"":"""",""questions"":[
              {""id"":""q-random"",""text"":""Can players pay for random items?"",""type"":""RadioButtonQuestion"",""options"":[{""id"":""o-random-no"",""text"":""No""},{""id"":""o-random-yes"",""text"":""Yes""}]}]}]}");

        /// <summary>What Roblox's check says about a set of answers: every question shown must be answered, with JSON values.</summary>
        private static List<object> Failures(string questionnaireId, JArray answers)
        {
            var given = answers.ToDictionary(a => (string)a["questionId"]!, a => (string)a["value"]!);
            var required = questionnaireId == "add-1" ? new List<string> { "q-random" } : new List<string> { "q-violence", "q-chat", "q-summary" };
            if (given.TryGetValue("q-violence", out var v) && JToken.Parse(v).ToString() == "o-violence-yes") required.Add("q-violence-kind");
            var failures = new List<object>();
            foreach (var q in required.Where(q => !given.ContainsKey(q))) failures.Add(new { questionId = q, reasons = new[] { "Required" } });
            foreach (var (q, value) in given)
                try { JToken.Parse(value); } catch (JsonReaderException) { failures.Add(new { questionId = q, reasons = new[] { "Invalid value" } }); }
            return failures;
        }

        private HttpResponseMessage? Session(HttpRequestMessage request, string path, string body)
        {
            string cookie = request.Headers.TryGetValues("Cookie", out var c) ? string.Join("; ", c) : "";
            if (!cookie.Contains(".ROBLOSECURITY=" + AcceptedCookie, StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"errors\":[{\"code\":0,\"message\":\"Authorization has been denied for this request.\"}]}", Encoding.UTF8, "application/json") };
            if (request.Method != HttpMethod.Get && !(request.Headers.TryGetValues("X-CSRF-TOKEN", out var t) && t.Contains(Csrf)))
            {
                var refused = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"errors\":[{\"code\":0,\"message\":\"XSRF token invalid\"}]}", Encoding.UTF8, "application/json") };
                refused.Headers.Add("x-csrf-token", Csrf);
                return refused;
            }
            HttpResponseMessage Rotating(HttpResponseMessage r)
            {
                if (RotateTo is { } next)
                {
                    r.Headers.Add("Set-Cookie", $".ROBLOSECURITY={next}; domain=.roblox.com; path=/; secure; HttpOnly");
                    AcceptedCookie = next;
                    RotateTo = null;
                }
                return r;
            }
            var uri = request.RequestUri!;
            if (uri.Host == "users.roblox.com" && path == "/v1/users/authenticated") return Rotating(Json(new { id = SignedInUserId, name = "Owner", displayName = "Owner" }));
            if (uri.Host == "develop.roblox.com" && path.StartsWith("/v2/universes/") && path.EndsWith("/configuration") && request.Method == HttpMethod.Patch)
            {
                if (JObject.Parse(body)["isArchived"]?.Value<bool>() == true) lock (Archived) Archived.Add(long.Parse(path.Split('/')[3]));
                return Rotating(Json(new { }));
            }
            if (uri.Host == "publish.roblox.com" && path.EndsWith("/icon")) return Rotating(Json(new { targetId = 1 }));
            if (uri.Host == "publish.roblox.com" && path.EndsWith("/thumbnail/image"))
            {
                if (ThumbnailsAccepted is <= 0) return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"errors\":[{\"code\":1,\"message\":\"The file does not match a known image format.\"}]}", Encoding.UTF8, "application/json") };
                ThumbnailsAccepted--;
                return Rotating(Json(new { targetId = nextId++ }));
            }
            if (path == "/universes/v1/universes/create")
            {
                CreateCalls++;
                if (CreateRefused) return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{\"errors\":[{\"code\":0,\"message\":\"InternalServerError\"}]}", Encoding.UTF8, "application/json") };
                long universe = nextUniverse;
                nextUniverse += 10;
                if (!KeyReachesNew) KeyUnreachable.Add(universe);
                return Rotating(Json(new { universeId = universe, rootPlaceId = universe + 1 }));
            }
            const string Q = "/experience-questionnaire";
            if (path.StartsWith(Q + "/v1/questionnaires/") && path.EndsWith("/latest")) return Rotating(Json(new { questionnaireId = "main-1", isOverEighteenQuestionnaire = false }));
            if (path == Q + "/v1/questionnaires/main-1") return Rotating(Json(new JObject { ["questionnaire"] = MainQuestionnaire(), ["localeCode"] = "en_us" }));
            if (path == Q + "/v1/questionnaires/add-1") return Rotating(Json(new JObject { ["questionnaire"] = AdditionalQuestionnaire(), ["localeCode"] = "en_us" }));
            if (path.StartsWith(Q + "/v2/questionnaires/additional/universes/"))
            {
                if (!HasAdditionalQuestionnaire) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                // Opens only once the first part's answers are in, and then names the questionnaire without its questions.
                bool mainIn;
                lock (Submissions) mainIn = Submissions.Any(x => x.QuestionnaireId == "main-1");
                if (!mainIn || SecondPartLate-- > 0) return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"errors\":[{\"code\":9,\"message\":\"No submission for the main questionnaire\"}]}", Encoding.UTF8, "application/json") };
                return Rotating(Json(new { questionnaire = new { id = "add-1" } }));
            }
            if (path.StartsWith(Q + "/v1/metadata/")) return Json(new { status = Genre == null ? "Incomplete" : "Complete" });
            if (path.StartsWith("/experience-genre-api/"))
            {
                if (request.Method == HttpMethod.Post) Genre = (string?)JObject.Parse(body)["genre"];
                return Json(new { genre = Genre });
            }
            if (path.StartsWith(Q + "/v1/responses/") && path.EndsWith("/submissions/statuses"))
                return PublishStatuses.Count == 0 ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
                    : Json(new { statuses = PublishStatuses.Select(x => new { id = x.Id, externalState = char.ToUpperInvariant(x.State[0]) + x.State[1..], error = x.Error, createdUtc = x.Updated, updatedUtc = x.Updated }), hasMore = false });
            var j = body.Length > 0 && body.TrimStart().StartsWith("{") ? JObject.Parse(body) : new JObject();
            var answers = j["response"]?["answers"] as JArray ?? new JArray();
            string qid = (string?)j["questionnaireId"] ?? "";
            if (path == Q + "/v1/responses/validate")
            {
                var failures = Failures(qid, answers);
                return Json(new { isValid = failures.Count == 0, failures });
            }
            if (path == Q + "/v1/responses/preview" || path == Q + "/v2/responses/preview")
            {
                if (Previews++ > 0 && PreviewAfterRecheck is { } corrected) (PreviewMinimumAge, PreviewRating) = corrected;
                return Json(new
                {
                    ageRecommendationDetails = new { summary = new { ageRecommendation = new { displayName = PreviewRating, minimumAge = PreviewMinimumAge } }, descriptorUsages = PreviewMinimumAge > 8 ? new object[] { new { descriptor = new { displayName = "Violence" } } } : Array.Empty<object>() },
                    restrictedCountries = RestrictedCountries.Select(c => new { countryCode = c.Code, displayCountryName = c.Name }),
                    contentDescriptorUsages = Array.Empty<object>(),
                });
            }
            if (path.StartsWith(Q + "/v2/responses/") && path.EndsWith("/submissions") || path.StartsWith(Q + "/v1/responses/") && path.EndsWith("/submissions"))
            {
                var failures = Failures(qid, answers);
                if (failures.Count == 0) lock (Submissions) Submissions.Add((qid, answers));
                return Json(new { submissionId = "sub-" + Submissions.Count, isValid = failures.Count == 0, failures });
            }
            if (path == Q + "/v2/responses/publish")
            {
                lock (Published) Published.Add((JArray)j["questionnaireIds"]!);
                if (PublishState is not { } state) return Json(new { });
                var now = PublishStatuses.Count == 0 ? new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) : PublishStatuses.Max(x => x.Updated).AddHours(1);
                if (ReusesPublishRow && PublishStatuses.Count > 0) PublishStatuses[0] = (PublishStatuses[0].Id, state, PublishError, now);
                else PublishStatuses.Insert(0, (PublishStatuses.Count + 1, state, PublishError, now));
                if (state == "assigned" && ShowsRatingPublicly) Maturity = PreviewRating.ToLowerInvariant();
                return Json(new { });
            }
            return null;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string url = request.RequestUri!.ToString();
            string body = "";
            if (request.Content?.Headers.ContentType?.MediaType == "application/xml")
            {
                await request.Content.CopyToAsync(Stream.Null, ct); // taken, as a connection would, so its progress is heard
                body = "<place>";
            }
            else if (request.Content != null) body = await request.Content.ReadAsStringAsync(ct);
            lock (Requests) Requests.Add((request.Method.Method, url, body.Length > 4000 ? body[..4000] : body));
            if (OnRequest is { } onRequest) await onRequest(request.Method.Method, url, body);
            var uri = request.RequestUri;
            string path = uri.AbsolutePath;

            if ((path.StartsWith("/auth-token-service/") || uri.Host == "auth.roblox.com") && QuickLogin(request, path) is { } quick) return quick;
            if (path == "/api-keys/v1/introspect")
            {
                string key = (string?)JObject.Parse(body)["apiKey"] ?? "";
                if (key == "unknown-key") return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"errors\":[{\"code\":0,\"message\":\"Invalid API Key\"}]}", Encoding.UTF8, "application/json") };
                return Json(new { name = "OmniBlox key", authorizedUserId = KeyOwner, scopes = new[] { new { name = "universe-places", operations = new[] { "write" } }, new { name = "game-pass", operations = new[] { "read", "write" } } }, enabled = KeyEnabled, expired = false, expirationTimeUtc = "2027-10-20T00:00:00Z" });
            }
            if (uri.Host is "users.roblox.com" or "publish.roblox.com" or "develop.roblox.com" || path.StartsWith("/experience-questionnaire/") || path.StartsWith("/experience-genre-api/") || path == "/universes/v1/universes/create")
                return Session(request, path, body) ?? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"error\":\"fake: no session route for " + path + "\"}", Encoding.UTF8, "application/json") };
            if (path.StartsWith("/cloud/v2/universes/") && path.Split('/', ':') is { Length: > 4 } segments && long.TryParse(segments[4], out long target) && KeyUnreachable.Contains(target))
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"code\":\"PERMISSION_DENIED\",\"message\":\"Insufficient scope.\"}", Encoding.UTF8, "application/json") };
            if (Firewall && path.Contains("/developer-products/") && request.Content?.Headers.ContentType?.Parameters.Any(p => p.Name == "boundary" && (p.Value ?? "").StartsWith("\"")) == true)
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{'errors':[{'code':9009,'message':'WAF Blocked Request'}]}", Encoding.UTF8, "application/json") };
            if (RefuseProductUpdates && request.Method == HttpMethod.Patch && (path.Contains("/game-passes/v1/") || path.Contains("/developer-products/v2/")))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{\"errors\":[{\"code\":0,\"message\":\"InternalServerError\"}]}", Encoding.UTF8, "application/json") };

            if (uri.Host == "fake.rbxcdn.com")
                return path.EndsWith(".rbxm") ? Bytes(ModelFile, "application/octet-stream") : Bytes(Png, "image/png");
            if (path.EndsWith("/toolbox-service/v2/assets:search"))
                return Json(new
                {
                    nextPageToken = (string?)null,
                    totalResults = 1,
                    creatorStoreAssets = new[]
                    {
                        new
                        {
                            voting = new { upVotes = 120, downVotes = 4, upVotePercent = 97 },
                            creator = new { userId = 42, name = "TreeMaker", verified = true },
                            creatorStoreProduct = new { purchasePrice = new { currencyCode = "USD", quantity = new { significand = 0, exponent = 0 } }, purchasable = true },
                            asset = new { id = AssetId, name = "Pine Tree", description = "A nice pine", assetTypeId = 10, hasScripts = true, scriptCount = 2, objectMeshSummary = new { triangles = 800, vertices = 900 }, instanceCounts = new { meshPart = 0 }, categoryPath = "3d__nature", createTime = "2024-01-01T00:00:00Z", updateTime = "2024-02-01T00:00:00Z" },
                        },
                    },
                });
            if (uri.Host == "thumbnails.roblox.com")
                return Json(new { data = new[] { new { targetId = AssetId, state = "Completed", imageUrl = "https://fake.rbxcdn.com/thumb.png" } } });
            if (path.StartsWith("/asset-delivery-api/v1/assetId/"))
                return Json(new { location = "https://fake.rbxcdn.com/model.rbxm" });
            if (path.EndsWith("/explore-api/v1/get-sorts"))
                return Json(new
                {
                    sorts = new object[]
                    {
                        new { contentType = "Games", sortId = "top-trending", sortDisplayName = "Top Trending", games = new[] { new { universeId = 111L, rootPlaceId = 222L, name = "Lava Rush Obby", playerCount = 5400, totalUpVotes = 9000, totalDownVotes = 1000, isSponsored = false, genreL1 = "Obby & Platformer", contentMaturity = "minimal" } } },
                    },
                    nextSortsPageToken = "",
                });
            if (uri.Host == "games.roblox.com" && path == "/v1/games")
                return Json(new { data = new[] { new { id = 111L, rootPlaceId = 222L, name = "Lava Rush Obby", description = "Escape the lava!", creator = new { name = "Studio", type = "Group" }, playing = 5400, visits = 12_000_000, favoritedCount = 80_000, maxPlayers = 30, genre_l1 = "Obby & Platformer", genre_l2 = "Tower Obby", created = "2025-09-01T00:00:00Z", updated = "2026-10-01T00:00:00Z" } } });
            if (ReachDown && (path.EndsWith("/multiget-playability-status") || path.EndsWith("/get-age-recommendation")))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"errors\":[{\"code\":0,\"message\":\"Service unavailable\"}]}", Encoding.UTF8, "application/json") };
            if (uri.Host == "games.roblox.com" && path == "/v1/games/multiget-playability-status")
            {
                var ids = System.Web.HttpUtility.ParseQueryString(uri.Query)["universeIds"]?.Split(',') ?? Array.Empty<string>();
                return Json(ids.Select(id => new { playabilityStatus = Playability, isPlayable = Playability == "Playable", universeId = long.Parse(id), unplayableDisplayText = (string?)null }).ToArray());
            }
            if (uri.Host == "apis.roblox.com" && path == "/experience-guidelines-api/experience-guidelines/get-age-recommendation")
            {
                string display = Maturity == "unrated" ? "Unknown" : char.ToUpperInvariant(Maturity[0]) + Maturity[1..];
                return Json(new { ageRecommendationDetails = new { summary = new { ageRecommendation = new { displayName = display, minimumAge = Maturity == "unrated" ? 13 : 0, contentMaturity = Maturity } }, descriptorUsages = Array.Empty<object>() }, contentLanguage = "en_us" });
            }
            if (uri.Host == "games.roblox.com" && path == "/v1/games/votes")
                return Json(new { data = new[] { new { id = 111L, upVotes = 9000, downVotes = 1000 } } });
            if (path.StartsWith("/universes/v1/") && path.EndsWith("/versions"))
                return RefusePlaceUploads
                    ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"code\":\"Unauthorized\",\"message\":\"User unauthorized to update place. reason: [Unauthorized].\"}", Encoding.UTF8, "application/json") }
                    : Json(new { versionNumber = nextVersion++ });
            if (path.Contains("/luau-execution-session-tasks"))
                return Json(JObject.Parse($"{{\"path\":\"universes/1/places/2/versions/1/luau-execution-sessions/s1/tasks/t1\",\"state\":\"COMPLETE\",\"output\":{EngineOutput}}}"));
            if (path.EndsWith("/logs"))
                return Json(new { luauExecutionSessionTaskLogs = new[] { new { messages = new[] { "ok" } } } });
            if (path.EndsWith("/game-passes/creator") && request.Method == HttpMethod.Get)
                return Json(new { gamePasses = Created.Where(c => c.GamePass).Select(c => new { gamePassId = c.Id, name = c.Name }), nextPageToken = "" });
            if (path.EndsWith("/developer-products/creator") && request.Method == HttpMethod.Get)
                return Json(new { developerProducts = Created.Where(c => !c.GamePass).Select(c => new { productId = c.Id, name = c.Name }), nextPageToken = "" });
            if ((path.Contains("/game-passes/v1/") || path.Contains("/developer-products/v2/")) && request.Method == HttpMethod.Post)
            {
                bool pass = path.Contains("/game-passes/v1/");
                long id = nextId++;
                var named = System.Text.RegularExpressions.Regex.Match(body, "name=\"?name\"?\r\n(?:[^\r\n]+\r\n)*\r\n([^\r\n]*)");
                lock (Created) Created.Add((pass, id, named.Success ? named.Groups[1].Value : ""));
                if (NextCreateAnswer is { } answer)
                {
                    NextCreateAnswer = null;
                    return answer();
                }
                if (LoseNextCreateAnswer)
                {
                    LoseNextCreateAnswer = false;
                    return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{\"errors\":[{\"code\":0,\"message\":\"Bad gateway\"}]}", Encoding.UTF8, "application/json") };
                }
                return pass ? Json(new { gamePassId = id, name = "pass" }) : Json(new { productId = id, name = "product" });
            }
            if (path.Contains("/game-passes/v1/") || path.Contains("/developer-products/v2/"))
                return new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StringContent("") };
            if (path.StartsWith("/cloud/v2/universes/") && request.Method == HttpMethod.Patch)
                return Json(new { path = path.TrimStart('/') });
            if (path.StartsWith("/cloud/v2/universes/") && path.EndsWith(":restartServers") && request.Method == HttpMethod.Post)
                return RestartRefused
                    ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"insufficient scope\"}", Encoding.UTF8, "application/json") }
                    : Json(new { });
            if (path.Contains("/analytics-query-api/"))
            {
                string metric = (string?)JObject.Parse(body)["metric"] ?? "";
                if (UnavailableMetrics.Contains(metric))
                    return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"done\":true,\"error\":{\"code\":2001,\"message\":\"Query is not available for Universe with id 1001\"}}", Encoding.UTF8, "application/json") };
                double value = metric switch { "DailyActiveUsers" => 120, "DailyRevenue" => 340, "ForwardD1Retention" => 0.22, "Visits" => 300, _ => 5 };
                return Json(new { done = true, response = new { values = new[] { new { breakdowns = Array.Empty<object>(), dataPoints = new[] { new { time = "2026-10-21T00:00:00Z", value } } } } } });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"error\":\"fake: no route for " + path + "\"}", Encoding.UTF8, "application/json") };
        }

        private static HttpResponseMessage Json(object o) => new(HttpStatusCode.OK) { Content = new StringContent(o is JToken t ? t.ToString(Formatting.None) : JsonConvert.SerializeObject(o), Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Bytes(byte[] b, string type)
        {
            var c = new ByteArrayContent(b);
            c.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = c };
        }
    }

    internal sealed class FakeWeb : IWebResearch
    {
        public Task<string> SearchAsync(string query, int maxResults, string? timeRange, CancellationToken ct) =>
            Task.FromResult($"1. \"Lava obbies are trending on Roblox\" — players love short, colourful stages (result for '{query}').");

        public Task<string> FetchAsync(string url, CancellationToken ct) => Task.FromResult("Page text: tower and lava obbies keep trending in 2026.");
    }

    /// <summary>A whole studio wired to fakes, with a clock tests can move.</summary>
    internal sealed class StudioHarness : IDisposable
    {
        private readonly TempDir dir = new();
        public DateTime Now = new(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);
        public ScriptedLlm Llm { get; } = new();
        public FakeRoblox Roblox { get; } = new();
        public StudioContext Ctx { get; }
        public Orchestrator Orchestrator { get; }
        public AssetHarvester Harvester { get; }
        /// <summary>Every cookie the session client handed over to be saved after Roblox rotated it.</summary>
        public List<string> SavedCookies { get; } = new();
        /// <summary>Every Discord message the studio sent the owner.</summary>
        public List<string> Alerts { get; } = new();
        /// <summary>Connecting the owner's Roblox account (its saves go straight to the settings).</summary>
        public RobloxConnection Connection { get; }
        /// <summary>The owner's actions on games (relaunching through this harness's orchestrator).</summary>
        public GameActions Actions { get; }

        /// <param name="localEngine">The studio's local engine (none unless given, as in a studio that cannot run one).</param>
        /// <param name="session">Whether the owner's Roblox session is set (the icon, thumbnails and questionnaire need it).</param>
        public StudioHarness(bool apiKey = true, bool requireApproval = false, ILocalEngine? localEngine = null, bool session = false)
        {
            ResearchTools.ClearChartCache();
            var analysis = AssetAnalysisTests.SampleTree();
            Roblox.ModelFile = RbxXmlWriter.WriteBytes(analysis);
            Roblox.Png = SchematicRenderer.RenderPng(new List<RenderPrimitive> { new(RbxCFrame.Identity, new RbxVector3(2, 2, 2), "Block", new RbxColor3uint8(30, 140, 60), 0, false) },
                new RenderCamera { Eye = new RbxVector3(6, 6, -6), Target = RbxVector3.Zero }, new RenderOptions { Width = 64, Height = 64, Grid = false });

            Func<DateTime> clock = () => Now;
            Task Advance(TimeSpan t, CancellationToken _) { Now += t; return Task.CompletedTask; }
            var http = new RobloxHttp(new HttpClient(Roblox), clock, Advance);
            var settings = new StudioSettings
            {
                Enabled = true,
                ApiKey = apiKey ? "test-key" : null,
                SessionCookie = session ? "cookie-1" : null,
                CreatorUserId = 42,
                Slots = { new ExperienceSlot { UniverseId = 1001, PlaceId = 2002 } },
                RequireLaunchApproval = requireApproval,
                RequireBuildSignoff = requireApproval,
                HarvesterEnabled = true,
            };
            var store = new OmniBloxStore(Path.Combine(dir.Path, "studio"));
            store.Load();
            // Tests write and then read the counts: no gap between counts, and time to wait for one on a busy machine.
            var library = new AssetLibrary(Path.Combine(dir.Path, "studio", "assets"))
            {
                ColdWait = TimeSpan.FromSeconds(30), CachedWait = TimeSpan.FromSeconds(30), MinCountGap = TimeSpan.Zero,
            };
            library.Open();
            var telemetry = new TelemetryStore(Path.Combine(dir.Path, "studio", "telemetry.db"));
            telemetry.Open();
            var publicApi = new RobloxPublicClient(http);
            var cloud = new RobloxCloudClient(http, () => settings.ApiKey, Advance);
            Harvester = new AssetHarvester(library, publicApi, cloud, new AssetLabeler(Llm), Llm, store, clock, _ => { });
            Ctx = new StudioContext
            {
                Store = store,
                Library = library,
                Public = publicApi,
                Cloud = cloud,
                Session = new RobloxSessionClient(http, () => settings.SessionCookie, rotated => { SavedCookies.Add(rotated); settings.SessionCookie = rotated; }),
                Llm = Llm,
                Runner = new AgentCycleRunner(Llm, clock, Advance),
                Playbook = new Playbook(store, clock),
                Telemetry = telemetry,
                Analytics = new AnalyticsSync(cloud, store, clock),
                Marketing = new MarketingStudio(null),
                Harvester = Harvester,
                Web = new FakeWeb(),
                Clock = clock,
                Log = _ => { },
                Alert = message => { lock (Alerts) Alerts.Add(message); return Task.CompletedTask; },
                Settings = settings,
                LocalEngine = localEngine,
                // Scripted runs label and place in the same minute of fake time: always the newest catalog.
                CatalogRefreshAfter = TimeSpan.Zero,
            };
            Orchestrator = new Orchestrator(Ctx);
            Connection = new RobloxConnection(Ctx, new RobloxQuickLogin(http, clock), cookie => { settings.SessionCookie = cookie; return Task.CompletedTask; });
            Actions = new GameActions(Ctx, Orchestrator.LaunchStepAsync);
        }

        /// <summary>Runs one owner action to its end and returns how it ended.</summary>
        public async Task<OwnerActionRecord> ActAsync(string gameId, string kind, bool archive = false, string? target = null)
        {
            Actions.Start(gameId, kind, archive, target);
            await (Actions.Running(gameId) ?? Task.CompletedTask);
            return Game(gameId).OwnerAction!;
        }

        public GameDossier Game(string id) => Ctx.Game(id)!;

        public GameDossier OnlyGame() => Ctx.Store.Read(s => OmniBloxStore.Clone(s.Games.Values.Single()));

        /// <summary>Steps the orchestrator until the predicate holds (or fails after maxSteps).</summary>
        public async Task<int> StepUntilAsync(Func<bool> done, int maxSteps = 30)
        {
            for (int i = 0; i < maxSteps; i++)
            {
                if (done()) return i;
                await Orchestrator.StepAsync(CancellationToken.None);
            }
            if (!done()) throw new Xunit.Sdk.XunitException("Gave up waiting. Status: " + Orchestrator.Status + "\nLast results:\n" + string.Join("\n", Llm.ToolResults.TakeLast(12)));
            return maxSteps;
        }

        public void Dispose()
        {
            Ctx.Library.Dispose();
            Ctx.Telemetry.Dispose();
            dir.Dispose();
        }
    }
}
