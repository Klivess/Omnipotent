using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge.Containers;
using System.Globalization;
using System.Runtime.Versioning;

namespace Omnipotent.Services.Demiurge.Stimulus
{
    /// <summary>Parsed screen-diff hook spec.</summary>
    public sealed record ScreenDiffSettings(string? AgentID, int IntervalSeconds, double Threshold, int CooldownSeconds);

    /// <summary>
    /// Screen sensing (§5.3): a free LOCAL pixel-diff gate over a container desktop's VNC frames —
    /// no model is called until pixels actually change. On trigger, the frame is saved as an
    /// artifact with a capture-time description and ingested as a SupersedingByKey stimulus with a
    /// short TTL (§5.4), so a busy screen never floods the queue or replays stale frames.
    ///
    /// The diff itself: downscale to a coarse grayscale grid, compare cell means against the
    /// previous frame, trigger when the changed-cell fraction exceeds the threshold. Deliberately
    /// cheap — it runs continuously per hooked desktop.
    ///
    /// SourceSpec: { "agentID": "..."?, "intervalSeconds": 5, "threshold": 0.05, "cooldownSeconds": 30 }
    /// (agentID picks that agent's container; omitted = the Steward's shared desktop. After a
    /// trigger the next one waits cooldownSeconds, and there are at most 60 an hour.)
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class ScreenDiffAdapter : IDisposable
    {
        private readonly StimulusHookRecord hook;
        private readonly ScreenDiffSettings settings;
        private readonly StimulusBus bus;
        private readonly ContainerDesktopManager desktops;
        private readonly StewardStore stewards;
        private readonly StewardArtifactStore artifacts;
        private readonly Action<string> log;
        private readonly Action<string> onFault;
        private readonly CancellationTokenSource cts = new();

        private const int GridW = 48, GridH = 30;
        private static readonly TimeSpan StimulusTtl = TimeSpan.FromMinutes(5);
        // A video or animation changes every frame: without a ceiling each tick would save a JPEG,
        // rewrite the artifact index and make a triage call.
        private const int MaxTriggersPerHour = 60;

        private byte[]? previousGrid;

        public ScreenDiffAdapter(StimulusHookRecord hook, ScreenDiffSettings settings, StimulusBus bus,
            ContainerDesktopManager desktops, StewardStore stewards, StewardArtifactStore artifacts,
            Action<string> log, Action<string>? onFault = null)
        {
            this.hook = hook;
            this.settings = settings;
            this.bus = bus;
            this.desktops = desktops;
            this.stewards = stewards;
            this.artifacts = artifacts;
            this.log = log ?? (_ => { });
            this.onFault = onFault ?? (_ => { });
            _ = Task.Run(async () =>
            {
                try { await LoopAsync(cts.Token); }
                catch (Exception ex)
                {
                    this.log($"Screen-diff hook {hook.HookID} stopped: {ex.Message}");
                    this.onFault(ex.Message);
                }
            });
        }

        /// <summary>
        /// Reads a screen-diff spec. Numbers may be JSON numbers or numeric strings; anything else
        /// (e.g. "5%") is an error so the hook shows as Error instead of silently never running.
        /// </summary>
        public static bool TryParseSpec(string? json, out ScreenDiffSettings settings, out string error)
        {
            settings = new ScreenDiffSettings(null, 5, 0.05, 30);
            JObject spec;
            try
            {
                var token = JToken.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
                if (token is not JObject obj) { error = "the spec must be a JSON object."; return false; }
                spec = obj;
            }
            catch (Exception ex) { error = "the spec is not valid JSON (" + ex.Message + ")."; return false; }

            string? agentID = null;
            var agentToken = spec["agentID"];
            if (agentToken != null && agentToken.Type != JTokenType.Null)
            {
                if (agentToken.Type != JTokenType.String) { error = "agentID must be a string."; return false; }
                agentID = agentToken.Value<string>();
                if (string.IsNullOrWhiteSpace(agentID)) agentID = null;
            }
            if (!TryReadNumber(spec["intervalSeconds"], out var interval)) { error = "intervalSeconds must be a number of seconds."; return false; }
            if (!TryReadNumber(spec["threshold"], out var threshold)) { error = "threshold must be a fraction such as 0.05."; return false; }
            if (!TryReadNumber(spec["cooldownSeconds"], out var cooldown)) { error = "cooldownSeconds must be a number of seconds."; return false; }

            settings = new ScreenDiffSettings(
                agentID,
                (int)Math.Round(Math.Clamp(interval ?? 5, 2, 3600)),
                Math.Clamp(threshold ?? 0.05, 0.005, 0.9),
                (int)Math.Round(Math.Clamp(cooldown ?? 30, 10, 3600)));
            error = "";
            return true;
        }

        private static bool TryReadNumber(JToken? token, out double? value)
        {
            value = null;
            if (token == null || token.Type == JTokenType.Null) return true;
            double d;
            if (token.Type is JTokenType.Integer or JTokenType.Float) d = token.Value<double>();
            else if (token.Type != JTokenType.String
                || !double.TryParse(token.Value<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                return false;
            if (!double.IsFinite(d)) return false;
            value = d;
            return true;
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            Service_Manager.WorkMeter.Enter(StimulusAdapterManager.WatchWork);
            string? agentID = settings.AgentID;
            int interval = settings.IntervalSeconds;
            double threshold = settings.Threshold;
            TimeSpan cooldown = TimeSpan.FromSeconds(settings.CooldownSeconds);
            DateTime lastTriggerUtc = DateTime.MinValue;
            var recentTriggers = new Queue<DateTime>();

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // While throttled, skip capturing altogether and keep the baseline at the last
                    // reported frame, so a change made in the meantime is still reported afterwards.
                    DateTime now = DateTime.UtcNow;
                    while (recentTriggers.Count > 0 && now - recentTriggers.Peek() >= TimeSpan.FromHours(1)) recentTriggers.Dequeue();
                    if (now - lastTriggerUtc < cooldown || recentTriggers.Count >= MaxTriggersPerHour)
                    { await Delay(interval, ct); continue; }

                    var steward = stewards.GetSteward(hook.StewardID);
                    if (steward == null || steward.Status != StewardStatus.Active) { await Delay(interval, ct); continue; }

                    var record = agentID != null
                        ? desktops.Registry.ForSteward(hook.StewardID).FirstOrDefault(r => r.AgentID == agentID)
                        : desktops.Registry.ForSteward(hook.StewardID).FirstOrDefault(r => r.AgentID == null);
                    if (record == null) { await Delay(interval, ct); continue; }

                    var transport = desktops.GetTransportByContainerID(record.ContainerID);
                    if (transport == null) { await Delay(interval, ct); continue; }

                    var (bgra, w, h) = await transport.CaptureFrameAsync(ct);
                    byte[] grid = DownscaleToGrid(bgra, w, h);

                    if (previousGrid != null)
                    {
                        double changed = ChangedFraction(previousGrid, grid);
                        if (changed >= threshold)
                        {
                            lastTriggerUtc = DateTime.UtcNow;
                            recentTriggers.Enqueue(lastTriggerUtc);
                            byte[] jpeg = VncFrameEncoder.EncodeJpeg(bgra, w, h, maxWidth: 1000, quality: 55);
                            string description = $"Screen change on {(agentID ?? "shared")} desktop: {changed:P0} of the screen changed at {DateTime.UtcNow:HH:mm:ss}.";
                            var art = artifacts.Save(hook.StewardID, jpeg, "image/jpeg", description);
                            await bus.IngestAsync(hook,
                                payload: description,
                                artifactIDs: new List<string> { art.ArtifactID },
                                supersessionKey: hook.HookID,
                                ttl: StimulusTtl);
                        }
                    }
                    previousGrid = grid;
                }
                // Only the hook's own cancellation ends the loop: the transport also cancels a pending
                // capture when its connection is dropped, and that one is retried.
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { log($"Screen-diff hook {hook.HookID}: {ex.Message}"); }
                await Delay(interval, ct);
            }
        }

        private static async Task Delay(int seconds, CancellationToken ct)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(seconds), ct); } catch { }
        }

        /// <summary>Coarse grayscale grid: mean luma per cell. Cheap and robust to noise/cursor blinks.</summary>
        public static byte[] DownscaleToGrid(byte[] bgra, int width, int height)
        {
            var grid = new byte[GridW * GridH];
            if (width <= 0 || height <= 0) return grid;
            for (int gy = 0; gy < GridH; gy++)
            {
                int y0 = gy * height / GridH, y1 = Math.Max(y0 + 1, (gy + 1) * height / GridH);
                for (int gx = 0; gx < GridW; gx++)
                {
                    int x0 = gx * width / GridW, x1 = Math.Max(x0 + 1, (gx + 1) * width / GridW);
                    long sum = 0; int count = 0;
                    for (int y = y0; y < y1; y += 2)          // sample every other row/col — plenty for a gate
                        for (int x = x0; x < x1; x += 2)
                        {
                            int i = (y * width + x) * 4;
                            if (i + 2 >= bgra.Length) continue;
                            sum += (bgra[i] + bgra[i + 1] * 2 + bgra[i + 2]) >> 2; // fast pseudo-luma
                            count++;
                        }
                    grid[gy * GridW + gx] = count > 0 ? (byte)(sum / count) : (byte)0;
                }
            }
            return grid;
        }

        /// <summary>Fraction of grid cells whose luma moved by more than a small dead-band.</summary>
        public static double ChangedFraction(byte[] a, byte[] b)
        {
            if (a.Length != b.Length || a.Length == 0) return 1.0;
            const int deadband = 8;
            int changed = 0;
            for (int i = 0; i < a.Length; i++)
                if (Math.Abs(a[i] - b[i]) > deadband) changed++;
            return (double)changed / a.Length;
        }

        public void Dispose() { try { cts.Cancel(); } catch { } }
    }
}
