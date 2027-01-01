global using static Omnipotent.Logging.OmniLogging;
global using static Omnipotent.Services.KliveAPI.KliveAPI;
using DSharpPlus.Entities;
using Humanizer;
using Json.More;
using Microsoft.PowerShell.Commands;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Klives_Management.General_Analytics;
using Omnipotent.Logging;
using Omnipotent.Profiles;
using Omnipotent.Service_Manager;
using Omnipotent.Services.CS2ArbitrageBot;
using Omnipotent.Services.KliveAPI;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Services.KliveBot_Discord.AutoGoat;
using Omnipotent.Services.KliveCloud;
using Omnipotent.Services.KlivesWorkoutManager;
using Omnipotent.Services.KliveTechHub;
using Omnipotent.Services.MemeScraper;
using Omnipotent.Services.Notifications;
using Omnipotent.Services.OmniGram;
using Omnipotent.Services.OmniTumblr;
using Omnipotent.Services.OmniStartupManager;
using Omnipotent.Services.OmniTrader;
using Omnipotent.Services.OmniTube;
using Omnipotent.Services.TestService;
using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.DevTools;
using OpenQA.Selenium.Support.UI;
using System;
using System.Drawing;
using System.Text.RegularExpressions;
using static System.Net.Mime.MediaTypeNames;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveMultiTool;
using Omnipotent.Services.PortForwardManager;

namespace Omnipotent
{
    public class Program
    {
        // Written by the unhandled-exception handler and reported to Klives by the next start.
        internal const string CrashReportPrefix = "OmnipotentCrash_";
        private const string ReportedCrashPrefix = "ReportedCrash_";

        public static void Main(string[] args)
        {
            // First, so a fault in any service start is recorded too.
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            // Pre-warm the thread pool so a burst of API requests that block on synchronous
            // SQLite I/O (Omniscience routes are the worst offender) cannot starve workers
            // long enough to wedge KliveAPI's listener continuations. The default minimum is
            // ProcessorCount, and the runtime only grows the pool by ~1 thread every 500ms,
            // so on an 8-core box a 6-call burst from the Omniscience dashboard could pin
            // every worker for the duration of the slowest query while /ping queued behind
            // them. Raising the floor to 128 eliminates that window without affecting steady
            // state cost (idle threads are cheap and trim themselves over time).
            ThreadPool.SetMinThreads(128, 128);
            OmniLogging.LogStatusStatic("Main Thread", $"Omnipotent last updated {File.GetLastWriteTime(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Omnipotent.exe")).Humanize()}");
            OmniServiceManager omniServiceManager = new OmniServiceManager();
            ExistentialBotUtilities.ServiceManager = omniServiceManager;
            ExistentialBotUtilities.StopServicesWhenConsoleCloses();
            try
            {

                //Create services
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.SeleniumManager.SeleniumManager());
                var kliveApi = new KliveAPI();
                omniServiceManager.CreateAndStartNewMonitoredOmniService(kliveApi);
                // Before the rest, so that what they do from their first moment on is seen.
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.ServerHealth.ServerHealth(kliveApi));
                // Start the KliveLink planes explicitly with the typed API instance so routes register instantly.
                // KliveAPI also starts them after its listener is ready; the service manager de-duplicates by name.
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.KliveLink.KliveLinkService(kliveApi));
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.KliveLink.KliveLinkV2Service(kliveApi));
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.OmniDefence.OmniDefence());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new OmniGlobalSettingsManager());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new KliveBotDiscord());

                // Off Main: the bot may still be connecting, and the other services must not wait for it.
                Task.Run(() => ReportPreviousCrashes(omniServiceManager));

                // Omniscience: the capture service reads Discord into its database, the engine copies and works on it.
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.OmniscienceCapture.OmniscienceCapture());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.OmniscienceV3.OmniscienceV3(kliveApi));
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new NotificationsService());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new GeneralBotStatisticsService());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new KliveCloud());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new KliveLLM());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.KliveAgent.KliveAgent());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.HostControl.HostControlManager());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new MemeScraper(kliveApi));
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new KlivesWorkoutManager());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new AutoGoat());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new OmniTube());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new OmniGram(kliveApi));
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new OmniTumblr(kliveApi));
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.OmniBlox.OmniBlox(kliveApi));
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.KliveChat.KliveChatService());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new KliveTechHub());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new OmniTrader());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new KliveMultiTool());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.Tripwires.TripwireService());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.Stratum.Stratum());
                // Demiurge receives the API instance directly so route registration never depends on
                // the service manager's unbounded asynchronous type lookup during cold startup.
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.Demiurge.Demiurge(kliveApi));
                // Event Subscriptions: outbound signed event webhooks. After Demiurge, so its event log exists.
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.EventSubscriptions.EventSubscriptionService(kliveApi));
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.KliveRAG.KliveRAG());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.AccountRegistry.AccountRegistry());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new PortForwardManager());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.KliveGames.KliveGames());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.KliveMail.KliveMail());
                omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.KAPIReachabilityMonitor.KAPIReachabilityMonitor());
                //omniServiceManager.CreateAndStartNewMonitoredOmniService(new Omnipotent.Services.OmniUpdater.OmniUpdater());

                testTask();

                //Services to only execute on debug
                if (!OmniPaths.CheckIfOnServer())
                {
                    //omniServiceManager.CreateAndStartNewMonitoredOmniService(new TestService());
                    omniServiceManager.CreateAndStartNewMonitoredOmniService(new CS2ArbitrageBot(kliveApi));
                }

                if (OmniPaths.CheckIfOnServer())
                {
                    var lastUpdate = OmniPaths.LastOmnipotentUpdate;
                    omniServiceManager.CreateAndStartNewMonitoredOmniService(new CS2ArbitrageBot(kliveApi));
                    TryMessageKlives(omniServiceManager, bot => bot.SendMessageToKlives("**Omnipotent online!** Last updated: " + lastUpdate.ToString() + " (" + lastUpdate.Humanize() + ")"));
                }
                if (args.Any())
                {
                    OmniLogging.LogStatusStatic("Arguments Passed: ", string.Join(", ", args));
                    if (args[0].Trim().StartsWith("errorOccurred"))
                    {
                        string pathOfErrorFile = args[0].Replace("errorOccurred=", "");
                        //Get file created time of that file
                        DateTime fileCreatedTime = File.GetCreationTime(pathOfErrorFile);
                        string errorMessage = $"Omnipotent process crashed at {fileCreatedTime.Humanize()}. Error log file created at: {pathOfErrorFile}";
                        OmniLogging.LogStatusStatic("Main Thread", errorMessage);
                        DiscordMessageBuilder embedBuilder = KliveBotDiscord.MakeSimpleEmbed("Omnipotent Process Monitor Error",
                            errorMessage, DSharpPlus.Entities.DiscordColor.Red);
                        using FileStream fileStream = new FileStream(pathOfErrorFile, FileMode.Open, FileAccess.Read);
                        embedBuilder.AddFile("Error Log", fileStream);
                        TryMessageKlives(omniServiceManager, bot => bot.SendMessageToKlives(embedBuilder));
                    }
                }
            }
            catch (Exception ex)
            {
                OmniLogging.LogErrorStatic("Main Thread", ex, "Unhandled Error!");
                try
                {
                    var errorinfo = new ErrorInformation(ex);
                    TryMessageKlives(omniServiceManager, bot => bot.SendMessageToKlives(KliveBotDiscord.MakeSimpleEmbed("Unhandled error caught in main thread!",
                        TrimForEmbed(errorinfo.FullFormattedMessage), DSharpPlus.Entities.DiscordColor.Red)));
                }
                catch { }
                //ExistentialBotUtilities.RestartBot();
            }
        }

        // Discord refuses embed descriptions over 4096 characters.
        private static string TrimForEmbed(string text) => text.Length > 3500 ? text.Substring(0, 3500) + "..." : text;

        /// <summary>
        /// Sends a message through KliveBot if it is running, waiting a bounded time. A bot that is
        /// missing, stopped or unreachable is logged and skipped: a notification must never take Main down.
        /// </summary>
        internal static bool TryMessageKlives(OmniServiceManager manager, Func<KliveBotDiscord, Task<DiscordMessage>> send, int timeoutSeconds = 30)
        {
            try
            {
                var bot = manager.activeServices.OfType<KliveBotDiscord>().FirstOrDefault(s => s.IsServiceActive());
                if (bot == null)
                {
                    OmniLogging.LogStatusStatic("Main Thread", "KliveBot is not running, so Klives was not messaged.");
                    return false;
                }
                var sending = send(bot);
                if (!sending.Wait(TimeSpan.FromSeconds(timeoutSeconds)))
                {
                    OmniLogging.LogStatusStatic("Main Thread", "Messaging Klives timed out.");
                    return false;
                }
                // KliveBot logs a failed send itself and returns null.
                return sending.Result != null;
            }
            catch (Exception ex)
            {
                OmniLogging.LogErrorStatic("Main Thread", ex, "Couldn't message Klives.");
                return false;
            }
        }

        /// <summary>
        /// The process ends as soon as this returns, so nothing asynchronous can finish here. The crash is
        /// written to a file synchronously and the next start sends it to Klives.
        /// </summary>
        internal static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                string directory = OmniPaths.GetPath(OmniPaths.GlobalPaths.ProcessMonitorLogs);
                Directory.CreateDirectory(directory);
                string details = e.ExceptionObject is Exception exception ? new ErrorInformation(exception).FullFormattedMessage : e.ExceptionObject?.ToString() ?? "(no exception object)";
                File.WriteAllText(Path.Combine(directory, $"{CrashReportPrefix}{DateTime.UtcNow:yyyy-MM-dd_HHmmss_fff}.txt"),
                    $"Omnipotent crashed at {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC (terminating: {e.IsTerminating}).\n\n{details}");
            }
            catch { }
            try
            {
                if (e.ExceptionObject is Exception ex)
                {
                    OmniLogging.LogErrorStatic("Main Thread", ex, "Unhandled Error!");
                }
            }
            catch { }
        }

        internal static void ReportPreviousCrashes(OmniServiceManager manager)
        {
            try
            {
                string directory = OmniPaths.GetPath(OmniPaths.GlobalPaths.ProcessMonitorLogs);
                if (!Directory.Exists(directory))
                {
                    return;
                }
                foreach (var crashFile in Directory.GetFiles(directory, CrashReportPrefix + "*.txt").OrderBy(f => f))
                {
                    string text = File.ReadAllText(crashFile);
                    bool sent = TryMessageKlives(manager, async bot =>
                    {
                        // The whole report goes along as a file.
                        var embed = KliveBotDiscord.MakeSimpleEmbed("Omnipotent crashed (unhandled error)",
                            TrimForEmbed(text), DSharpPlus.Entities.DiscordColor.Red);
                        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
                        embed.AddFile(Path.GetFileName(crashFile), stream);
                        return await bot.SendMessageToKlives(embed);
                    }, timeoutSeconds: 120);
                    if (!sent)
                    {
                        // Kept for the next start.
                        return;
                    }
                    File.Move(crashFile, Path.Combine(directory, ReportedCrashPrefix + Path.GetFileName(crashFile).Substring(CrashReportPrefix.Length)), true);
                }
            }
            catch (Exception ex)
            {
                OmniLogging.LogErrorStatic("Main Thread", ex, "Couldn't report the previous crash.");
            }
        }
        public static async Task testTask()
        {

        }

        private static void CurrentDomain_UnhandledException(Exception e)
        {
            //Notify Klives
            OmniLogging.LogErrorStatic("Main Thread", (Exception)e, "Unhandled Error!");
        }
    }
}
