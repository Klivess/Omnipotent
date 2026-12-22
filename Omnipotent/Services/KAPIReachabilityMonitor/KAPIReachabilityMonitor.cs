using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAPI;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Services.PortForwardManager;

namespace Omnipotent.Services.KAPIReachabilityMonitor
{
    // Continuously watches two things that silently break public reachability of the KliveAPI:
    //  1. The server's public (WAN) IP changing -> DNS needs updating (only Klives can fix this).
    //  2. The UPnP port mapping for 443 (HTTPS) dropping -> auto re-forwarded + Klives notified.
    // Port 5000 (plain HTTP) is for this machine and the LAN: KliveAPI refuses it from the internet, so it is
    // only forwarded while KliveAPIAllowPlainHttpFromInternet is on, and an older forward is taken down.
    public class KAPIReachabilityMonitor : OmniService
    {
        internal const string ResolvedButtonId = "KAPIReachabilityResolved";
        private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan ReminderInterval = TimeSpan.FromHours(6);

        private KliveBotDiscord kliveBotDiscord;
        private PortForwardManager.PortForwardManager portForwardManager;
        private ReachabilityState state;

        public KAPIReachabilityMonitor()
        {
            name = "KAPI Reachability Monitor";
            threadAnteriority = ThreadAnteriority.Standard;
        }

        protected override async void ServiceMain()
        {
            // A restart sets the service active again within half a second, so only this start's own
            // token tells an old run that it has been stopped.
            CancellationToken stopping = cancellationToken.Token;
            try
            {
                // Acquire dependencies (retry until available, as NotificationsService does).
                kliveBotDiscord = (KliveBotDiscord)(await GetServicesByType<KliveBotDiscord>())[0];
                portForwardManager = (PortForwardManager.PortForwardManager)(await GetServicesByType<PortForwardManager.PortForwardManager>())[0];

                await GetDataHandler().CreateDirectory(OmniPaths.GetPath(OmniPaths.GlobalPaths.KAPIReachabilityMonitorDirectory));
                ReachabilityState loaded = await LoadState();
                if (stopping.IsCancellationRequested)
                {
                    return;
                }
                state = loaded;

                // "Every startup till resolved": an unresolved change is due again, so the first
                // check re-sends it.
                if (state.PendingChange != null)
                {
                    state.PendingChange.LastNotifiedAt = DateTime.MinValue;
                }

                // KliveBot counts as started before its Discord client exists, so the Resolved
                // button is wired once the client is there; the checks below don't wait for Discord.
                _ = WireResolvedButtonAsync(stopping);

                await ServiceLog("KAPI Reachability Monitor started.");

                await RunChecksAsync(async () =>
                {
                    await CheckPublicIp(stopping);
                    if (!stopping.IsCancellationRequested)
                    {
                        await CheckPortForwards();
                    }
                }, CheckInterval, stopping);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error starting KAPI Reachability Monitor.");
            }
        }

        internal async Task RunChecksAsync(Func<Task> check, TimeSpan interval, CancellationToken stopping)
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    await check();
                }
                catch (Exception ex)
                {
                    await ServiceLogError(ex, "KAPI reachability check failed", false);
                }

                try
                {
                    await Task.Delay(interval, stopping);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private async Task WireResolvedButtonAsync(CancellationToken stopping)
        {
            try
            {
                DiscordClient? client = null;
                while (client == null && !stopping.IsCancellationRequested)
                {
                    client = await kliveBotDiscord.WaitForClientAsync(TimeSpan.FromMinutes(1));
                }
                if (client == null || stopping.IsCancellationRequested)
                {
                    return;
                }

                // One persistent handler; matching by a stable prefix keeps buttons on messages sent
                // before a restart working. A restart runs ServiceMain again on this same instance,
                // so the handler is dropped first to stay attached once.
                client.ComponentInteractionCreated -= OnResolvedButtonPressed;
                client.ComponentInteractionCreated += OnResolvedButtonPressed;
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to wire the KAPI reachability Resolved button.", false);
            }
        }

        private async Task OnResolvedButtonPressed(DiscordClient sender, ComponentInteractionCreateEventArgs e)
        {
            try
            {
                if (e.Id != null && e.Id.StartsWith(ResolvedButtonId))
                {
                    bool resolved = state.TryResolve(e.Id, out PendingIpChange stillPending);
                    try
                    {
                        DiscordInteractionResponseBuilder builder = new();
                        builder.WithContent(resolved
                            ? "Resolved — thanks! KAPI reachability reminders for this IP change have been cleared."
                            : stillPending != null
                                ? $"This button is out of date: it was sent for an earlier IP change, so nothing was cleared. The IP is now `{stillPending.NewIP}`; once DNS points there, click Resolved on the newest message."
                                : "This button is out of date: no IP change is waiting to be resolved.");
                        await e.Interaction.CreateResponseAsync(InteractionResponseType.ChannelMessageWithSource, builder);
                    }
                    finally
                    {
                        if (resolved)
                        {
                            await SaveState();
                            await ServiceLog("Public IP change marked resolved by Klives.");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to handle KAPI reachability Resolved button.", false);
            }
        }

        private async Task CheckPublicIp(CancellationToken stopping)
        {
            string current = await CertificateInstaller.GetPublicIpAddress();
            if (stopping.IsCancellationRequested)
            {
                // The run that replaced this one owns the state now.
                return;
            }
            if (string.IsNullOrWhiteSpace(current))
            {
                // Network blip / lookup failed — don't treat as a change.
                return;
            }

            if (string.IsNullOrWhiteSpace(state.LastKnownPublicIP))
            {
                // First run: record baseline, no notification.
                state.LastKnownPublicIP = current;
                await SaveState();
                await ServiceLog($"Recorded baseline public IP: {current}");
                return;
            }

            if (current != state.LastKnownPublicIP)
            {
                PendingIpChange change = state.RecordChange(current, DateTime.Now);
                // Saved still due, so a stop while the notice goes out neither loses the change nor
                // gives it a second identity.
                await SaveState();
                bool notified = await NotifyIpChange(change);
                if (stopping.IsCancellationRequested)
                {
                    return;
                }
                // Unsent, the change stays due, so the next check sends it.
                if (notified)
                {
                    change.LastNotifiedAt = DateTime.Now;
                    await SaveState();
                }
                await ServiceLog(notified
                    ? $"Public IP changed to {current}. Notified Klives that DNS needs updating."
                    : $"Public IP changed to {current}. KliveBot's Discord client isn't up yet, so Klives will be told on a later check.");
            }
            else if (state.PendingChange is PendingIpChange pending && (DateTime.Now - pending.LastNotifiedAt) >= ReminderInterval)
            {
                // "Every 6 hours till resolved" reminder, and the re-send due at startup.
                if (await NotifyIpChange(pending) && !stopping.IsCancellationRequested)
                {
                    pending.LastNotifiedAt = DateTime.Now;
                    await SaveState();
                }
            }
        }

        // False, without sending, while KliveBot has no Discord client: SendMessageToKlives would
        // wait for one with no limit and hold up the checks.
        private async Task<bool> NotifyIpChange(PendingIpChange change)
        {
            if (kliveBotDiscord.Client == null)
            {
                return false;
            }

            var embed = KliveBotDiscord.MakeSimpleEmbed("KAPI Reachability: Public IP changed!",
                $"The server's public IP has changed. **DNS needs updating** so the API stays reachable.\n\n" +
                $"Old IP: `{change.OldIP}`\nNew IP: `{change.NewIP}`\n\n" +
                $"Update the A record for {KliveAPI.KliveAPI.domainName} to the new IP, then click Resolved.",
                DiscordColor.Orange);
            embed.AddComponents(new DiscordButtonComponent(ButtonStyle.Success, change.GetButtonId(), "Resolved"));
            await kliveBotDiscord.SendMessageToKlives(embed);
            return true;
        }

        private async Task CheckPortForwards()
        {
            // Only act if UPnP is enabled on the router.
            if (!await portForwardManager.IsUpnpAvailable())
            {
                return;
            }

            // Null when it could not be read: 5000 is then neither added nor removed.
            bool? plainHttp = await PlainHttpFromInternetAsync();

            var added = new List<string>();
            foreach (var (port, description) in ForwardsWanted(plainHttp == true))
            {
                if (await portForwardManager.EnsurePortForwarded(port, port, "TCP", description))
                {
                    added.Add($"{port} ({description})");
                }
            }
            if (plainHttp == true)
            {
                httpForwardGone = false;
            }
            else if (plainHttp == false)
            {
                await RemoveHttpForwardAsync();
            }

            if (added.Any())
            {
                // The repair is already done; without a Discord client the notice is only logged.
                if (kliveBotDiscord.Client != null)
                {
                    var embed = KliveBotDiscord.MakeSimpleEmbed("KAPI Reachability: Re-added port forwards",
                        "UPnP mappings were missing and have been automatically re-forwarded:\n- " + string.Join("\n- ", added),
                        DiscordColor.Green);
                    await kliveBotDiscord.SendMessageToKlives(embed);
                }
                await ServiceLog("Re-added missing UPnP port forwards: " + string.Join(", ", added));
            }
        }

        private const string HttpForwardDescription = "KliveAPIHTTP";
        private bool httpForwardGone;

        internal static IReadOnlyList<(int Port, string Description)> ForwardsWanted(bool plainHttpFromInternet)
        {
            var https = (KliveAPI.KliveAPI.apiPORT, "KliveAPIHTTPS");
            return plainHttpFromInternet ? new[] { (KliveAPI.KliveAPI.apiHTTPPORT, HttpForwardDescription), https } : new[] { https };
        }

        /// <summary>The forward this service used to make for port 5000. One Klives made himself has another description and stays.</summary>
        internal static bool HasOwnHttpForward(IEnumerable<PortMappingModel> mappings) => mappings.Any(m =>
            m.PublicPort == KliveAPI.KliveAPI.apiHTTPPORT && string.Equals(m.Protocol, "TCP", StringComparison.OrdinalIgnoreCase)
            && m.Description == HttpForwardDescription);

        private async Task<bool?> PlainHttpFromInternetAsync()
        {
            try
            {
                var api = GetActiveServices().OfType<KliveAPI.KliveAPI>().FirstOrDefault();
                return api == null ? null : await api.ReadAllowPlainHttpFromInternetAsync();
            }
            catch
            {
                return null;
            }
        }

        // Mappings are permanent, so the one made by earlier versions stays on the router until it is deleted.
        // Only on the server: another machine on the network sees the same router.
        private async Task RemoveHttpForwardAsync()
        {
            if (httpForwardGone || !OmniPaths.CheckIfOnServer())
            {
                return;
            }
            var mappings = await portForwardManager.GetActiveMappings();
            if (mappings == null)
            {
                return;
            }
            if (HasOwnHttpForward(mappings))
            {
                if (!await portForwardManager.RemovePortForward(KliveAPI.KliveAPI.apiHTTPPORT, "TCP"))
                {
                    return; // tried again on the next check
                }
                await ServiceLog($"Removed the port forward for {KliveAPI.KliveAPI.apiHTTPPORT} ({HttpForwardDescription}): plain HTTP is not served to the internet.");
            }
            httpForwardGone = true;
        }

        private async Task<ReachabilityState> LoadState()
        {
            string path = OmniPaths.GetPath(OmniPaths.GlobalPaths.KAPIReachabilityMonitorStateFile);
            try
            {
                if (File.Exists(path))
                {
                    return await GetDataHandler().ReadAndDeserialiseDataFromFile<ReachabilityState>(path) ?? new ReachabilityState();
                }
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to load KAPI reachability state, starting fresh.", false);
            }
            return new ReachabilityState();
        }

        private async Task SaveState()
        {
            string path = OmniPaths.GetPath(OmniPaths.GlobalPaths.KAPIReachabilityMonitorStateFile);
            await GetDataHandler().SerialiseObjectToFile(path, state);
        }
    }

    public class ReachabilityState
    {
        public string LastKnownPublicIP { get; set; }
        public PendingIpChange PendingChange { get; set; }

        // The Resolved button is pressed on Discord's thread while a check may be running.
        private readonly object changeLock = new();

        internal PendingIpChange RecordChange(string newIp, DateTime now)
        {
            lock (changeLock)
            {
                // Changed again while still unresolved: keep the original OldIP, track the newest.
                PendingChange = new PendingIpChange
                {
                    OldIP = PendingChange?.OldIP ?? LastKnownPublicIP,
                    NewIP = newIp,
                    DetectedAt = now,
                    LastNotifiedAt = DateTime.MinValue
                };
                LastKnownPublicIP = newIp;
                return PendingChange;
            }
        }

        // Clears the pending change only if the pressed button was sent for it.
        internal bool TryResolve(string buttonId, out PendingIpChange stillPending)
        {
            lock (changeLock)
            {
                bool matches = PendingChange != null && buttonId == PendingChange.GetButtonId();
                if (matches)
                {
                    PendingChange = null;
                }
                stillPending = PendingChange;
                return matches;
            }
        }
    }

    public class PendingIpChange
    {
        public string OldIP { get; set; }
        public string NewIP { get; set; }
        public DateTime DetectedAt { get; set; }
        public DateTime LastNotifiedAt { get; set; }

        // Reminders of one change share an ID; a later change, even back to the same IP, gets another.
        internal string GetButtonId() => $"{KAPIReachabilityMonitor.ResolvedButtonId}:{DetectedAt.ToUniversalTime().Ticks}:{NewIP}";
    }
}
