using Omnipotent.Service_Manager;
using Omnipotent.Services.OmniscienceCapture.Ingest;
using Omnipotent.Services.OmniscienceCapture.Ingest.Discord;
using Omnipotent.Services.OmniscienceCapture.Ingest.KliveBot;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.OmniscienceCapture
{
    /// <summary>
    /// Reads Discord for Omniscience: live events and history through the accounts Klives added and through KliveBot,
    /// written to SavedData/Omniscience/omniscience.db. Omniscience (the v3 engine) copies that file every two minutes
    /// (its <c>ingest.legacy</c> module) and does everything else. This is all that is left of the first Omniscience.
    /// <para>
    /// A service of its own, so that capture does not wait for the engine's start or stop when the engine fails. It has
    /// no routes: the engine's <c>sources/accounts</c> routes call it.
    /// </para>
    /// </summary>
    public class OmniscienceCapture : OmniService
    {
        public OmniscienceDb Db { get; private set; } = null!;
        public IngestPipeline Pipeline { get; private set; } = null!;
        public DiscordIngester Discord { get; private set; } = null!;
        public DiscordEventRecorder EventRecorder { get; private set; } = null!;
        public KliveBotIngester KliveBotFeed { get; private set; } = null!;
        public HttpClient Http { get; private set; } = null!;

        // One per start: cancelled when the service quits, replaced when it starts again.
        private CancellationTokenSource cts = new();
        internal CancellationToken LifetimeToken => cts.Token;

        private volatile bool ready;
        /// <summary>True once accounts can be listed, added and removed.</summary>
        public bool Ready => ready;

        /// <summary>
        /// Who owns this service's settings. They were saved by the first Omniscience, and a setting belongs to a service
        /// by name: read under this service's own name they would all fall back to their defaults, and a retention Klives
        /// had raised would prune what he meant to keep.
        /// </summary>
        internal const string SettingsOwner = "Omniscience";

        internal async Task<int> IntSettingAsync(string setting, int fallback) =>
            await ExecuteServiceMethod<OmniGlobalSettingsManager>(nameof(OmniGlobalSettingsManager.GetIntOmniSetting), setting, fallback, false, false, serviceID, SettingsOwner) as int? ?? fallback;

        internal async Task<bool> BoolSettingAsync(string setting, bool fallback) =>
            await ExecuteServiceMethod<OmniGlobalSettingsManager>(nameof(OmniGlobalSettingsManager.GetBoolOmniSetting), setting, fallback, false, false, serviceID, SettingsOwner) as bool? ?? fallback;

        public OmniscienceCapture()
        {
            name = "OmniscienceCapture";
            threadAnteriority = ThreadAnteriority.Standard;
        }

        protected override async void ServiceMain()
        {
            var lifetime = new CancellationTokenSource();
            cts = lifetime;
            var ct = lifetime.Token;
            ServiceQuitRequest += () => StopRuntime(lifetime);

            // Kept across restarts: a second instance would have its own WriteLock over the same file, so work
            // still finishing from before the restart would write past the new one's lock.
            Db ??= new OmniscienceDb();
            Db.Migrate();

            Http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            Pipeline = new IngestPipeline(this, Db, Http);
            EventRecorder = new DiscordEventRecorder(this, Db);
            Discord = new DiscordIngester(this, Db, Pipeline, Http, EventRecorder);
            KliveBotFeed = new KliveBotIngester(this, Db, Pipeline, EventRecorder);

            // Starts a gateway for every saved account.
            try { await Discord.StartAsync(ct); }
            catch (Exception ex) { await ServiceLogError(ex, "[OmniscienceCapture] Discord ingester failed to start"); }
            if (ct.IsCancellationRequested) { StopRuntime(lifetime); return; }
            ready = true;

            // KliveBot sensor: live events + REST backfill through the bot token.
            var bot = KliveBotFeed;
            _ = Task.Run(() => RunLoop(() => bot.StartAsync(ct), "KliveBot feed", ct));
            var retention = new EventRetention(this, Db);
            _ = Task.Run(() => RunLoop(() => retention.RunAsync(ct), "Event retention", ct));

            await ServiceLog("[OmniscienceCapture] Online.");
        }

        private async Task RunLoop(Func<Task> run, string what, CancellationToken ct)
        {
            try { await run(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { _ = ServiceLogError(ex, $"[OmniscienceCapture] {what} stopped"); }
        }

        /// <summary>
        /// Stops everything this start brought up: gateways, backfills, KliveBot handlers, the recorder and the
        /// retention loop. Without it a restart ran a second copy of each beside the first. Safe to call more than once.
        /// </summary>
        private void StopRuntime(CancellationTokenSource lifetime)
        {
            void Try(Action stop)
            {
                try { stop(); }
                catch (Exception ex) { _ = ServiceLogError(ex, "[OmniscienceCapture] A component did not stop cleanly.", false); }
            }

            Try(lifetime.Cancel);
            // A stopped start that wakes up late must not stop the components of the one after it.
            if (!ReferenceEquals(cts, lifetime)) return;
            ready = false;
            Try(() => KliveBotFeed?.Stop());

            // Gateways first, so the recorder's last flush holds everything they delivered. Bounded: the
            // caller is a service restart, and a gateway close waits on the network.
            var discord = Discord;
            var recorder = EventRecorder;
            var drain = Task.Run(async () =>
            {
                try
                {
                    if (discord != null) await discord.StopAsync();
                    if (recorder != null) await recorder.DisposeAsync();
                }
                catch (Exception ex) { _ = ServiceLogError(ex, "[OmniscienceCapture] Discord ingest did not stop cleanly.", false); }
            });
            drain.Wait(TimeSpan.FromSeconds(10));
        }
    }
}
