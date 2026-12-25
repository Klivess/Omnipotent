using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveLLM.Telemetry;
using System.Net.Http.Headers;

namespace Omnipotent.Services.KliveLLM;

/// <summary>
/// Start-up of the routing store, the price book and the ledger, and the background loop that keeps
/// router health current: a light probe per router every minute, gauges every ten seconds, and
/// OpenRouter's catalogue prices every six hours.
/// </summary>
public partial class KliveLLM
{
    private static readonly HttpClient probeHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private CancellationTokenSource? monitorStop;
    private readonly object ledgerStart = new();
    private DateTime lastCataloguePricesUtc = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> lastProbeUtc = new(StringComparer.OrdinalIgnoreCase);

    internal bool LedgerStarted => Ledger?.Running == true;
    internal string? LedgerError { get; private set; }

    /// <summary>
    /// Loads routing, prices and the ledger, then registers the /klivellm routes. Runs beside the rest
    /// of start-up (it does not wait for the local model or llama binaries), and a failure in any part
    /// leaves model calls routing exactly as RemoteLLMProvider says.
    /// </summary>
    private async Task StartKliveLlmConsoleAsync()
    {
        string dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveLLMDirectory);
        // Ahead of the routing document, so there is never a budget with nothing to answer it.
        try { Standby = new LlmLedgerStandby(Path.Combine(dir, "Telemetry"), message => { try { _ = ServiceLog(message); } catch { } }); }
        catch (Exception ex) { try { await ServiceLogError(ex, "KliveLLM: calls made before the ledger is up cannot be kept."); } catch { } }
        try
        {
            var routing = LlmRoutingStore.Load(dir, message => { try { _ = ServiceLog(message); } catch { } });
            routing.Changed += OnRoutingChanged;
            Routing = routing;
            Prices = LlmPriceBook.Open(dir, message => { try { _ = ServiceLog(message); } catch { } });
        }
        catch (Exception ex)
        {
            try { await ServiceLogError(ex, "KliveLLM: routing could not be loaded; every call follows RemoteLLMProvider."); } catch { }
        }

        await StartLedgerAsync(dir);
        await StartPageAndMonitorAsync();
    }

    /// <summary>Opens the ledger. Tried again every minute by the monitor loop while it cannot be opened (a
    /// locked file, most often); until then <see cref="Standby"/> counts and keeps the calls.</summary>
    private async Task StartLedgerAsync(string dir)
    {
        try
        {
            string telemetryDir = Path.Combine(dir, "Telemetry");
            int callDays = Math.Clamp(await GetIntOmniSetting("KliveLLM_LedgerCallRetentionDays", 90), 7, 730);
            int contentDays = Math.Clamp(await GetIntOmniSetting("KliveLLM_KeptTextRetentionDays", 3), 1, 14);
            var assumedPrice = await ReadAssumedPriceAsync();
            // Before the ledger is opened: when that fails, the standby is what counts the budgets.
            if (Standby is { } standby) standby.AssumedPrice = assumedPrice;
            bool recentInMemory = await SwitchedOnAsync(RecentAggregatesSwitch);
            var ledger = StartLedger(telemetryDir, callDays, contentDays, assumedPrice, recentInMemory);
            await ServiceLog($"KliveLLM ledger started ({ledger.Db.FileBytes / 1_048_576.0:0.0} MB, routing revision {Routing.Revision}).");
        }
        catch (Exception ex)
        {
            bool known = LedgerError == ex.Message;
            LedgerError = ex.Message;
            if (!known) try { await ServiceLogError(ex, "KliveLLM: the call ledger could not start; calls are kept in a file and counted until it does, and it is tried again every minute."); } catch { }
        }
    }

    private async Task StartPageAndMonitorAsync()
    {
        try { await KliveLLMRoutes.RegisterAsync(this); }
        catch (Exception ex) { try { await ServiceLogError(ex, "KliveLLM: page routes could not be registered."); } catch { } }

        // A restarted service: a second import beside the first would count its turns twice.
        monitorStop?.Cancel();
        monitorStop = new CancellationTokenSource();
        var stopping = monitorStop.Token;
        _ = Task.Run(() => MonitorLoopAsync(stopping));
        if (Ledger != null)
            _ = Task.Run(async () =>
            {
                // After start-up has settled: the import reads every Demiurge journal once.
                try { await Task.Delay(TimeSpan.FromMinutes(2), stopping); } catch { return; }
                try
                {
                    string journals = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "AnalyticsUsage");
                    int imported = await LlmDemiurgeImport.RunAsync(Ledger, journals, message => { try { _ = ServiceLog(message); } catch { } }, stopping);
                    if (imported > 0) await ServiceLog($"KliveLLM ledger: imported {imported:N0} Demiurge turns from before it started.");
                }
                catch (Exception ex) { try { await ServiceLogError(ex, "KliveLLM: Demiurge history import failed (it will be retried at the next start)."); } catch { } }
            });
    }

    private static bool RoutesToLocal(LlmRoutingDocument doc)
        => doc.Services.Values.Concat(doc.Lanes.Values).Append(doc.Default)
            .Any(p => string.Equals(p.Router, LlmRouterIds.Local, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether anything still uses the local model: the global provider, or a lane, service or
    /// default routed to it while the global provider is remote.</summary>
    internal bool LocalModelWanted()
        => (LLMProvider)cachedActiveProvider == LLMProvider.Local || RoutesToLocal(Routing.Peek);

    /// <summary>
    /// Starts the ledger, or takes on new settings in the one that is running. Restarting only this service
    /// keeps its ledger: calls other services have in flight carry on and must end in the ledger they began
    /// in, once and with their real usage, and two ledgers must not write to one file.
    /// </summary>
    internal LlmTelemetry StartLedger(string telemetryDir, int callDays, int contentDays, LlmPriceEntry assumedPrice, bool recentInMemory = false)
    {
        lock (ledgerStart)
        {
            if (Ledger is { Running: true } running)
            {
                running.Options.CallRetentionDays = callDays;
                if (running.Content != null) running.Content.RetentionDays = contentDays;
                running.AssumedPrice = assumedPrice;
                running.Db.Recent.Enabled = recentInMemory;
                running.AddMark("restart", "KliveLLM restarted", null);
                return running;
            }
            var content = new LlmContentStore(Path.Combine(telemetryDir, "klivellm-content.db")) { RetentionDays = contentDays };
            var ledger = new LlmTelemetry(new LlmTelemetryDb(Path.Combine(telemetryDir, "klivellm.db")),
                new LlmTelemetryOptions { CallRetentionDays = callDays }, () => Prices, content,
                message => { try { _ = ServiceLog(message); } catch { } })
            {
                BillingOf = id => RouterById(id)?.Billing,
                AssumedPrice = assumedPrice,
                IndexBuildDelay = TimeSpan.FromMinutes(30),
            };
            ledger.Db.Recent.Enabled = recentInMemory;
            ledger.Start();
            Queries = new LlmQueryEngine(ledger.Db, () => Prices, BillingOf, RouterNameOf);
            Ledger = ledger;
            LedgerError = null;
            _ = Task.Run(() =>
            {
                try { SeedPrefixSurvival(ledger.Db); }
                catch (Exception ex) { try { _ = ServiceLog($"KliveLLM: the cache lifetimes of the routers could not be read back from the ledger; they are learned again from new calls: {ex.Message}"); } catch { } }
            });
            // One last write, and a row for each call still running, when the process stops.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { ledger.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(12)); } catch { } };
            return ledger;
        }
    }

    /// <summary>For the end of the process only, once the other services have stopped: books the calls still running
    /// and writes everything outstanding. A restart of this service alone keeps its ledger (see
    /// <see cref="StartLedger"/>), so this is not a quit handler. ProcessExit may close it again: nothing is booked twice.</summary>
    internal async Task CloseLedgerAsync()
    {
        // The probes and the history import would go on feeding a closed ledger.
        try { monitorStop?.Cancel(); } catch { }
        if (Ledger is { } ledger) await ledger.DisposeAsync();
    }

    /// <summary>Reads the last days' calls back into <see cref="PrefixSurvival"/>, so a restart does not forget how long
    /// each router keeps a prefix. Off the request path, and bounded: at most 12,000 calls of two weeks.</summary>
    internal void SeedPrefixSurvival(LlmTelemetryDb db)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var filter = new LlmCallFilter { FromMs = now - (long)TimeSpan.FromDays(14).TotalMilliseconds, ToMs = now, Kinds = new[] { "tool" }, Outcomes = new[] { LlmOutcome.Ok }, Limit = 1_000 };
        var calls = new List<LlmCallRecord>();
        while (calls.Count < 12_000)
        {
            var page = db.QueryCalls(filter, out _);
            calls.AddRange(page);
            if (page.Count < filter.Limit) break;
            filter.BeforeMs = page[^1].EndedMs;
            filter.BeforeId = page[^1].Id;
        }
        calls.Reverse();
        foreach (var call in calls) PrefixSurvival.Observe(call);
    }

    /// <summary>What budgets count a token at when no router or price book says what it costs (USD per
    /// million tokens). Zero leaves such tokens out of USD budgets.</summary>
    private async Task<LlmPriceEntry> ReadAssumedPriceAsync()
    {
        int input = Math.Clamp(await GetIntOmniSetting("KliveLLM_UnpricedInputUsdPerMillion", 3), 0, 1_000);
        int output = Math.Clamp(await GetIntOmniSetting("KliveLLM_UnpricedOutputUsdPerMillion", 15), 0, 1_000);
        return new LlmPriceEntry { InputPerMTok = input, OutputPerMTok = output };
    }

    private void OnRoutingChanged(LlmRoutingDocument doc, LlmRoutingHistoryEntry entry)
    {
        routerCache = null;
        Ledger?.AddMark("routing", $"Routing revision {entry.Revision}{(entry.By != null ? " by " + entry.By : "")}",
            entry.Note ?? string.Join("; ", entry.Changes.Take(6)));
        // A changed route deserves a fresh try of every router it names.
        Circuits.Reset();
        Gates.ClearProviders();
        // A lane routed to the local model needs it loaded.
        if (RoutesToLocal(doc) && !localModelReady)
            _ = Task.Run(async () =>
            {
                try { await SetupLocalLLM(); }
                catch (Exception ex) { try { await ServiceLogError(ex, "KliveLLM: the local model could not be loaded for the lanes routed to it."); } catch { } }
            });
    }

    // ── router health ──

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        int tick = 0;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch { return; }
            tick++;
            try { SampleGauges(); } catch { }
            if (tick % 6 == 1)
            {
                if (Ledger == null) await StartLedgerAsync(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveLLMDirectory));
                try { SyncStandby(); }
                catch (Exception ex) { try { _ = ServiceLog($"KliveLLM: calls made without the ledger could not be handed to it yet: {ex.Message}"); } catch { } }
            }
            if (tick % 6 == 0)
            {
                if (Ledger is { } ledger)
                {
                    try { ledger.AssumedPrice = await ReadAssumedPriceAsync(); } catch { }
                    ledger.Db.Recent.Enabled = await SwitchedOnAsync(RecentAggregatesSwitch);
                }
                try { await ProbeRoutersAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { try { _ = ServiceLog($"KliveLLM router probes failed: {ex.Message}"); } catch { } }
            }
            if (DateTime.UtcNow - lastCataloguePricesUtc > TimeSpan.FromHours(6))
            {
                lastCataloguePricesUtc = DateTime.UtcNow;
                _ = Task.Run(() => RefreshCataloguePricesAsync(ct));
            }
        }
    }

    /// <summary>Hands the ledger what was called without it, and saves the totals behind every budget.</summary>
    internal void SyncStandby()
    {
        if (Ledger is not { } ledger || Standby is not { } standby) return;
        // Totals saved with a hand-over half done would count its calls twice after a restart.
        if (!standby.HandOver(ledger)) return;
        var doc = Routing.Peek;
        standby.SaveTotals(doc.Services.Concat(doc.Lanes).Where(p => p.Value.Budget is { IsEmpty: false }).Select(p => p.Key), ledger.Usage);
    }

    /// <summary>What each router is doing right now, written as minute maxima into router health.</summary>
    private void SampleGauges()
    {
        var ledger = Ledger;
        if (ledger == null) return;
        var health = ledger.Health;
        var flights = ledger.InFlight();
        foreach (var group in flights.Where(t => !string.IsNullOrEmpty(t.Router)).GroupBy(t => t.Router, StringComparer.OrdinalIgnoreCase))
        {
            health.NoteGauge(group.Key, "inFlight", group.Count());
            health.NoteGauge(group.Key, "queued", group.Count(t => t.State == LlmCallState.Queued));
        }
        var air = FairUse.Describe();
        health.NoteGauge(LlmRouterIds.AIRouter, "slotsBusy", air.InFlight);
        health.NoteGauge(LlmRouterIds.AIRouter, "waiting", air.Waiting);
        health.NoteGauge(LlmRouterIds.AIRouter, "requestsInWindow", air.RequestsInWindow);
        health.NoteGauge(LlmRouterIds.AIRouter, "tokensInWindow", air.TokensInWindow);
        health.NoteGauge(LlmRouterIds.AIRouter, "coolOffSeconds", air.PenaltyRemaining.TotalSeconds);
        health.NoteGauge(LlmRouterIds.AIRouter, "warmCohort", air.WarmCohortSize);
        health.NoteGauge(LlmRouterIds.AIRouter, "residents", air.Residents);
        if (AIRouterMeasuredPrefixLifetime() is { } lifetime) health.NoteGauge(LlmRouterIds.AIRouter, "prefixLifetimeSeconds", lifetime.TotalSeconds);
        var meter = PrefixCacheMeter.Shared.Describe();
        if (meter.Requests > 0) health.NoteGauge(LlmRouterIds.AIRouter, "cacheHitPct1h", Math.Round(meter.HitRate * 100, 2));
    }

    /// <summary>
    /// One cheap request per keyed router: OpenRouter's key endpoint (which also reports credit),
    /// AIRouter's and added routers' model list. HuggingFace every five minutes (its list is large).
    /// Costs no tokens anywhere.
    /// </summary>
    private async Task ProbeRoutersAsync(CancellationToken ct)
    {
        var ledger = Ledger;
        if (ledger == null) return;
        if (!await GetBoolOmniSetting("KliveLLM_RouterProbes", true)) return;
        foreach (var router in Routers().Values)
        {
            if (!router.Enabled || router.IsLocal || router.Id == LlmRouterIds.OpenRouterFree) continue;
            if (router.Id == LlmRouterIds.HuggingFace && lastProbeUtc.TryGetValue(router.Id, out var last) && DateTime.UtcNow - last < TimeSpan.FromMinutes(5)) continue;
            lastProbeUtc[router.Id] = DateTime.UtcNow;
            RemoteLLMProviderConfiguration? config;
            try { config = await BuildRouterConfigurationAsync(router); }
            catch { continue; } // no key: nothing to probe
            if (config == null) continue;

            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var request = BuildProbeRequest(router, config);
                using var response = await probeHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                // Never read an unbounded body: the model lists of some routers are large.
                string body = await ReadCappedAsync(response, 2 * 1024 * 1024, ct);
                timer.Stop();
                if (!response.IsSuccessStatusCode)
                {
                    ledger.Health.NoteProbe(router.Id, false, timer.Elapsed.TotalMilliseconds, $"HTTP {(int)response.StatusCode}");
                    continue;
                }
                List<string>? models = null;
                try
                {
                    var json = JObject.Parse(body);
                    if (router.Kind == "openrouter")
                    {
                        var data = json["data"] as JObject;
                        if (data?["limit_remaining"] is JValue remaining && remaining.Type is JTokenType.Float or JTokenType.Integer)
                            ledger.Health.NoteGauge(router.Id, "creditRemainingUsd", remaining.Value<double>());
                        if (data?["usage"] is JValue used && used.Type is JTokenType.Float or JTokenType.Integer)
                            ledger.Health.NoteGauge(router.Id, "creditUsedUsd", used.Value<double>());
                        if (data?["limit"] is JValue limit && limit.Type is JTokenType.Float or JTokenType.Integer)
                            ledger.Health.NoteGauge(router.Id, "creditLimitUsd", limit.Value<double>());
                    }
                    else
                    {
                        models = ((json["data"] as JArray) ?? new JArray()).Select(m => (string?)m["id"])
                            .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).ToList();
                    }
                }
                catch { /* a probe that answered is up even if its body is not the shape we know */ }
                ledger.Health.NoteProbe(router.Id, true, timer.Elapsed.TotalMilliseconds, null, models);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                ledger.Health.NoteProbe(router.Id, false, timer.Elapsed.TotalMilliseconds, ex.Message);
            }
        }
    }

    /// <summary>Anthropic's API version header, required on its own endpoints (the model list among them).</summary>
    internal const string AnthropicApiVersion = "2023-06-01";

    /// <summary>
    /// The light request that shows a router is reachable with its key, shared by the minute probe and
    /// the page's Test button: OpenRouter's key endpoint, otherwise the model list beside the chat
    /// endpoint. Anthropic's chat endpoint is OpenAI-compatible and takes a Bearer key, but its model
    /// list is Anthropic's own API, which refuses a request without x-api-key and anthropic-version
    /// (HTTP 400). Before this, every quiet minute counted Anthropic as down. It also returns 20 models
    /// unless asked for more.
    /// </summary>
    internal static HttpRequestMessage BuildProbeRequest(LlmRouterDefinition router, RemoteLLMProviderConfiguration config)
    {
        if (router.Kind == "openrouter")
        {
            var keyRequest = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/key");
            keyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);
            return keyRequest;
        }
        string endpoint = config.ChatCompletionsEndpoint;
        string url = endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? endpoint[..^"/chat/completions".Length] + "/models"
            : endpoint.TrimEnd('/') + "/models";
        if (IsAnthropicEndpoint(endpoint))
        {
            var anthropic = new HttpRequestMessage(HttpMethod.Get, url + "?limit=1000");
            anthropic.Headers.Add("x-api-key", config.ApiKey);
            anthropic.Headers.Add("anthropic-version", AnthropicApiVersion);
            return anthropic;
        }
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);
        return request;
    }

    /// <summary>Whether <paramref name="endpoint"/> is Anthropic's own API (api.anthropic.com).</summary>
    internal static bool IsAnthropicEndpoint(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
        && uri.Host.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase);

    private static async Task<string> ReadCappedAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length > maxBytes) break;
        }
        return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    /// <summary>OpenRouter's catalogue prices into the price book (manual prices always win).</summary>
    internal async Task<int> RefreshCataloguePricesAsync(CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/models");
            string token = await GetOmniSetting("OpenRouterLLMToken", OmniSettingType.String, true, false);
            if (!string.IsNullOrWhiteSpace(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await capabilitiesHttp.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return 0;
            var json = JObject.Parse(await response.Content.ReadAsStringAsync(ct));
            return Prices.ImportOpenRouterCatalogue(json["data"] as JArray);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { _ = ServiceLog($"KliveLLM: OpenRouter catalogue prices could not be read ({ex.Message})."); } catch { }
            return 0;
        }
    }
}
