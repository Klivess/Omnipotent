using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Dynamic;
using System.Security.Principal;

namespace Omnipotent.Data_Handling
{
    public class OmniPaths
    {
        public static ulong DiscordServerContainingKlives = 688114655910297736;
        public static ulong KlivesDiscordAccountID = 976648966944989204;
        public static bool useACMECert = true;

        public static DateTime LastOmnipotentUpdate = File.GetLastWriteTime(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Omnipotent.exe"));
        public static string CodebaseDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..");
        //surely theres a better way of doing this
        public struct GlobalPaths
        {
            public static string SavedDataDirectory = $"SavedData"; // (hardcoded into OP monitor, do not change value)
            public static string OmniGlobalSettingsDirectory = $"{SavedDataDirectory}/OmniGlobalSettings";
            public static string KliveBotDiscordBotDirectory = $"{SavedDataDirectory}/KliveBotDiscordBot";
            public static string KliveBotDiscordTokenText = $"{KliveBotDiscordBotDirectory}/KliveBotDiscordToken.txt";
            public static string TimeManagementTasksDirectory = $"{SavedDataDirectory}/TimeManager";

            //Downloads
            public static string TempDownloadsDirectory = $"TempDownloads";

            //Omniscience
            public static string OmniscienceDirectory = $"{SavedDataDirectory}/Omniscience";
            public static string OmniscienceDbFile = $"{OmniscienceDirectory}/omniscience.db";
            public static string OmniscienceAttachmentsDirectory = $"{OmniscienceDirectory}/Attachments";
            public static string OmniscienceAvatarsDirectory = $"{OmniscienceDirectory}/Avatars";
            public static string OmniscienceReplicasDirectory = $"{OmniscienceDirectory}/Replicas";
            public static string OmniscienceReplicaModelsDirectory = $"{OmniscienceReplicasDirectory}/_models";

            //Klives Management Profiles
            public static string KlivesManagementInfoDirectory = $"{SavedDataDirectory}/KlivesManagement";
            public static string KlivesManagementProfilesDirectory = $"{KlivesManagementInfoDirectory}/Profiles";

            //KliveAPI
            public static string KlivesAPICertificateDirectory = $"{SavedDataDirectory}/KliveAPI";
            public static string KlivesACMEAPICertificateDirectory = $"{KlivesAPICertificateDirectory}/ACMECerts";
            public static string KlivesCertificateLinkingLogsDirectory = $"{KlivesAPICertificateDirectory}/CertificateLinkingLogs";
            public static string KliveAPIAnalyticsDirectory = $"{KlivesAPICertificateDirectory}/Analytics";
            public static string KliveAPIStatisticsFile = $"{KliveAPIAnalyticsDirectory}/RequestStatistics.json";
            public static string KliveAPITelemetryDbFile = $"{KliveAPIAnalyticsDirectory}/telemetry.db";

            //KliveLocalLLM
            public static string KliveLLMDirectory = $"{SavedDataDirectory}/KliveLLM";
            public static string KliveLLamaBinariesDirectory = $"{KliveLLMDirectory}/LLamaBinaries";
            public static string KliveLLMModelsDirectory = $"{KliveLLMDirectory}/LLMModels";
            public static string KliveLLMTokenText = $"{KliveLLMDirectory}/huggingfacetoken.txt";

            //KliveTechHub
            public static string KliveTechHubDirectory = $"{SavedDataDirectory}/KliveTechHub";
            public static string KliveTechHubGadgetsDirectory = $"{KliveTechHubDirectory}/KliveTechGadgets";
            public static string KliveTechFirmwareInboxDirectory = $"{KliveTechHubDirectory}/FirmwareInbox";
            public static string KliveTechFirmwareBuildsDirectory = $"{KliveTechHubDirectory}/FirmwareBuilds";

            //OmnipotentProcessMonitor
            public static string ProcessMonitorLogs = $"{SavedDataDirectory}/ProcessMonitorLogs"; // (hardcoded into OP monitor, do not change value)
            public static string ProcessMonitorLogsUptimes = $"{ProcessMonitorLogs}/Uptmes"; // (hardcoded into OP monitor, do not change value)

            //CS2ArbitrageBot
            public static string CS2ArbitrageBotDirectory = $"{SavedDataDirectory}/CS2ArbitrageBot";
            public static string CS2ArbitrageBotCSFloatAPIKey = $"{CS2ArbitrageBotDirectory}/CSFloatAPIKey.txt";
            public static string CS2ArbitrageBotSteamLoginUsername = $"{CS2ArbitrageBotDirectory}/SteamLoginUsername.txt";
            public static string CS2ArbitrageBotSteamLoginPassword = $"{CS2ArbitrageBotDirectory}/SteamLoginPassword.txt";
            public static string CS2ArbitrageBotSteamLoginCookies = $"{CS2ArbitrageBotDirectory}/SteamLoginCookies.txt";
            public static string CS2ArbitrageBotSteamRefreshToken = $"{CS2ArbitrageBotDirectory}/SteamRefreshToken.txt";
            public static string CS2ArbitrageBotSteamAuthState = $"{CS2ArbitrageBotDirectory}/SteamAuthState.json";
            //           Labs
            public static string CS2ArbitrageBotLabsDirectory = $"{CS2ArbitrageBotDirectory}/CS2ArbitrageBotLabs";
            public static string CS2ArbitrageBotScannedComparisonsDirectory = $"{CS2ArbitrageBotLabsDirectory}/ScannedComparisons";
            public static string CS2ArbitrageBotPurchasedItemsDirectory = $"{CS2ArbitrageBotLabsDirectory}/PurchasedItems";
            public static string CS2ArbitrageBotScanResultsDirectory = $"{CS2ArbitrageBotLabsDirectory}/ScanResults";
            public static string CS2ArbitrageBotLiquiditySearchesDirectory = $"{CS2ArbitrageBotLabsDirectory}/LiquiditySearches";
            public static string CS2ArbitrageBotDailyAccountInfoDirectory = $"{CS2ArbitrageBotLabsDirectory}/DailyAccountInformation";

            //OmniTrader
            public static string OmniTraderDirectory = $"{SavedDataDirectory}/OmniTrader";
            public static string OmniTraderAPIKey = $"{OmniTraderDirectory}/Trading212APIKey.txt";
            public static string OmniTraderStrategiesDirectory = $"{OmniTraderDirectory}/Strategies";

            //Meme Scraper 
            public static string MemeScraperDirectory = $"{SavedDataDirectory}/MemeScraper";
            public static string MemeScraperNichesDirectory = $"{MemeScraperDirectory}/Niches";
            public static string MemeScraperInstagramDirectory = $"{MemeScraperDirectory}/Instagram";
            public static string MemeScraperInstagramSourcesDirectory = $"{MemeScraperInstagramDirectory}/InstagramSources";
            public static string MemeScraperReelsVideoDirectory = $"{MemeScraperInstagramDirectory}/Media";
            public static string MemeScraperReelsDataDirectory = $"{MemeScraperInstagramDirectory}/Reels";
            public static string MemeScraperPostsDataDirectory = $"{MemeScraperInstagramDirectory}/Posts";
            public static string MemeScraperThumbnailsDirectory = $"{MemeScraperInstagramDirectory}/Thumbnails";
            public static string MemeScraperScrapeHistoryFile = $"{MemeScraperDirectory}/ScrapeHistory.jsonl";
            // Every reel record in one file, read at start-up instead of one file per reel (MemeScraperReelIndex).
            public static string MemeScraperReelIndexFile = $"{MemeScraperDirectory}/ReelIndex.json.gz";

            //KliveChat
            public static string KliveChatDirectory = $"{SavedDataDirectory}/KliveChat";
            public static string KliveChatRoomsFile = $"{KliveChatDirectory}/Rooms.json";

            //KliveCloud
            public static string KliveCloudDirectory = $"{SavedDataDirectory}/KliveCloud";
            public static string KliveCloudStorageDirectory = $"{KliveCloudDirectory}/Cloud";
            public static string KliveCloudMetadataDirectory = $"{KliveCloudDirectory}/Metadata";
            public static string KliveCloudThumbnailsDirectory = $"{KliveCloudDirectory}/Thumbnails";
            public static string KliveCloudVideoEmbedsDirectory = $"{KliveCloudDirectory}/VideoEmbeds";

            //KlivesWorkoutManager
            public static string KlivesWorkoutManagerDirectory = $"{SavedDataDirectory}/KlivesWorkoutManager";
            public static string KlivesWorkoutManagerHevyAPIKey = $"{KlivesWorkoutManagerDirectory}/HevyAPIKey.txt";

            //OmniTube
            public static string FFMpegDirectory = $"FFmpeg";
            public static string FFMpegWorkingDirectory = $"{FFMpegDirectory}/FFmpegWorkingDirectory";
            public static string OmniTubeDirectory = $"{SavedDataDirectory}/OmniTube";
            public static string OmniTubeBrandsDirectory = $"{OmniTubeDirectory}/OmniBrands";

            //OmniGram (the v1 folders under OmniGramDirectory are only read once, by the v2 import)
            public static string OmniGramDirectory = $"{SavedDataDirectory}/OmniGram";
            public static string OmniGramV2Directory = $"{OmniGramDirectory}/v2";

            //OmniTumblr
            public static string OmniTumblrDirectory = $"{SavedDataDirectory}/OmniTumblr";
            public static string OmniTumblrAccountsDirectory = $"{OmniTumblrDirectory}/Accounts";
            public static string OmniTumblrPostsDirectory = $"{OmniTumblrDirectory}/Posts";
            public static string OmniTumblrCampaignsDirectory = $"{OmniTumblrDirectory}/Campaigns";
            public static string OmniTumblrMediaDirectory = $"{OmniTumblrDirectory}/Media";
            public static string OmniTumblrUploadsDirectory = $"{OmniTumblrDirectory}/Uploads";
            public static string OmniTumblrAnalyticsDirectory = $"{OmniTumblrDirectory}/Analytics";
            public static string OmniTumblrLogsDirectory = $"{OmniTumblrDirectory}/Logs";
            public static string OmniTumblrEventsDirectory = $"{OmniTumblrLogsDirectory}/Events";
            /// <summary>OmniTumblr v2 data root (the v1 folders above are read once for migration).</summary>
            public static string OmniTumblrV2Directory = $"{OmniTumblrDirectory}/v2";

            //KliveMultiTool
            public static string KliveMultiToolDirectory = $"{SavedDataDirectory}/KliveMultiTool";

            //Tripwires (tracked redirect links)
            public static string TripwireDirectory = $"{SavedDataDirectory}/Tripwires";
            public static string TripwireDbFile = $"{TripwireDirectory}/tripwires.db";
            public static string TripwireVisitorKeyFile = $"{TripwireDirectory}/visitor.key";

            //KliveLink (v2 control plane, collections and purge jobs)
            public static string KliveLinkDirectory = $"{SavedDataDirectory}/KliveLink";
            public static string KliveLinkV2DbFile = $"{KliveLinkDirectory}/v2.db";
            public static string KliveLinkV2KeyFile = $"{KliveLinkDirectory}/v2.key";
            public static string KliveLinkV2TokenFile = $"{KliveLinkDirectory}/v2-tokens.json";
            public static string KliveLinkCollectionDirectory = $"{KliveLinkDirectory}/Collections";

            //KliveAgent
            public static string KliveAgentDirectory = $"{SavedDataDirectory}/KliveAgent";
            public static string KliveAgentMemoriesDirectory = $"{KliveAgentDirectory}/Memories";
            public static string KliveAgentConversationsDirectory = $"{KliveAgentDirectory}/Conversations";
            public static string KliveAgentChatRunsDirectory = $"{KliveAgentDirectory}/ChatRuns";
            public static string KliveAgentJobsDirectory = $"{KliveAgentDirectory}/Jobs";
            public static string KliveAgentNotificationsDirectory = $"{KliveAgentDirectory}/Notifications";
            public static string KliveAgentBackgroundTasksDirectory = $"{KliveAgentDirectory}/BackgroundTasks";
            public static string KliveAgentScheduledTasksDirectory = $"{KliveAgentDirectory}/ScheduledTasks";
            public static string KliveAgentScriptLogsDirectory = $"{KliveAgentDirectory}/ScriptLogs";
            public static string KliveAgentIndexDirectory = $"{KliveAgentDirectory}/Index";

            //OmniUpdater
            public static string OmniUpdaterDirectory = $"{SavedDataDirectory}/OmniUpdater";

            //OmniDefence
            public static string OmniDefenceDirectory = $"{SavedDataDirectory}/OmniDefence";
            public static string OmniDefenceDatabaseFile = $"{OmniDefenceDirectory}/omnidefence.db";

            //Stratum (agentic CAD platform)
            // Absolute, unlike its neighbours: the tools and Python runtime are started with other working directories.
            public static string StratumDirectory = GetPath($"{SavedDataDirectory}/Stratum");
            public static string StratumProjectsDirectory = $"{StratumDirectory}/Projects";
            public static string StratumArtifactsDirectory = $"{StratumDirectory}/Artifacts";
            public static string StratumAttachmentsDirectory = $"{StratumDirectory}/Attachments";
            public static string StratumMetadataFile = $"{StratumDirectory}/stratum_index.json";
            public static string StratumWorkDirectory = $"{StratumDirectory}/Work";
            public static string StratumPythonDirectory = $"{StratumDirectory}/Python";
            public static string StratumToolsDirectory = $"{StratumDirectory}/Tools";
            public static string StratumRunsDirectory = $"{StratumDirectory}/Runs";
            public static string StratumConversationsDirectory = $"{StratumDirectory}/Conversations";

            //Demiurge (autonomous 24/7 agent task force; each Steward is one goal + budget)
            // Properties, not fields: OmniStartupManager creates every *field* path at boot, and an
            // empty SavedData/Demiurge made before DemiurgeStorageMigration runs would hide the data
            // still sitting in the pre-rename SavedData/Projects folder. Demiurge lays out its own
            // folders once its data is in place.
            /// <summary>The data root. <see cref="Services.Demiurge.DemiurgeStorageMigration"/> points it at
            /// the pre-rename folder for a run in which that folder could not be moved yet.</summary>
            public static string DemiurgeDirectory { get; set; } = $"{SavedDataDirectory}/Demiurge";
            /// <summary>The data root's name before Projects became Demiurge (November 2026).</summary>
            public static string DemiurgeLegacyDirectory => $"{SavedDataDirectory}/Projects";
            public static string DemiurgeIndexFile => $"{DemiurgeDirectory}/stewards.json";
            public static string DemiurgeEventLogDirectory => $"{DemiurgeDirectory}/EventLog";
            public static string DemiurgeDigestsDirectory => $"{DemiurgeDirectory}/Digests";
            public static string DemiurgeVaultsDirectory => $"{DemiurgeDirectory}/Vaults";
            public static string DemiurgeStimulusDirectory => $"{DemiurgeDirectory}/Stimulus";
            /// <summary>Commands agents left running: one folder per command, with its record and, on the host, its output.</summary>
            public static string DemiurgeBackgroundJobsDirectory => $"{DemiurgeDirectory}/BackgroundJobs";
            public static string DemiurgeContainersFile => $"{DemiurgeDirectory}/containers.json";
            /// <summary>The last picture of every agent computer, one JPEG per container ID.</summary>
            public static string DemiurgeScreensDirectory => $"{DemiurgeDirectory}/Screens";
            public static string DemiurgeVolumesDirectory => $"{DemiurgeDirectory}/Volumes";
            public static string DemiurgeFileMetadataDirectory => $"{DemiurgeDirectory}/FileMetadata";
            public static string DemiurgeFileMetadataDatabase => $"{DemiurgeFileMetadataDirectory}/steward-files.db";
            public static string DemiurgeFileStagingDirectory => $"{DemiurgeDirectory}/FileStaging";
            public static string DemiurgeObservablesDirectory => $"{DemiurgeDirectory}/Observables";
            public static string DemiurgeCouncilsDirectory => $"{DemiurgeDirectory}/Councils";
            public static string DemiurgeGrandPlansDirectory => $"{DemiurgeDirectory}/GrandPlans";
            public static string DemiurgeStoriesDirectory => $"{DemiurgeDirectory}/Stories";
            public static string DemiurgeMemoryDirectory => $"{DemiurgeDirectory}/Memory";

            //KAPI Reachability Monitor
            public static string KAPIReachabilityMonitorDirectory = $"{SavedDataDirectory}/KAPIReachabilityMonitor";
            public static string KAPIReachabilityMonitorStateFile = $"{KAPIReachabilityMonitorDirectory}/state.json";

            //Server Health (what uses the machine, its hardware, past incidents)
            public static string ServerHealthDirectory = $"{SavedDataDirectory}/ServerHealth";
            public static string ServerHealthDbFile = $"{ServerHealthDirectory}/health.db";

            //KliveMail
            public static string KliveMailDirectory = $"{SavedDataDirectory}/KliveMail";
            public static string KliveMailDbFile = $"{KliveMailDirectory}/klivemail.db";
            public static string KliveMailAttachmentsDirectory = $"{KliveMailDirectory}/Attachments";

            //AccountRegistry (global shared account registry for AI agents)
            public static string AccountRegistryDirectory = $"{SavedDataDirectory}/AccountRegistry";
            public static string AccountRegistryIndexFile = $"{AccountRegistryDirectory}/accounts.json";
            public static string AccountRegistryRootKeyFile = $"{AccountRegistryDirectory}/root.key";

            //KliveRAG (cross-system retrieval-augmented knowledge index)
            public static string KliveRAGDirectory = $"{SavedDataDirectory}/KliveRAG";
            public static string KliveRAGDbFile = $"{KliveRAGDirectory}/kliverag.db";
            public static string KliveRAGSearxngDirectory = $"{KliveRAGDirectory}/searxng";

            //OmniBlox (autonomous Roblox game studio)
            public static string OmniBloxDirectory = $"{SavedDataDirectory}/OmniBlox";

            //KliveGames (game server deployment & management)
            public static string KliveGamesDirectory = $"{SavedDataDirectory}/KliveGames";
            public static string KliveGamesInstancesDirectory = $"{KliveGamesDirectory}/Instances";
            public static string KliveGamesJarCacheDirectory = $"{KliveGamesDirectory}/JarCache";
            public static string KliveGamesRuntimesDirectory = $"{KliveGamesDirectory}/Runtimes";
            public static string KliveGamesBackupsDirectory = $"{KliveGamesDirectory}/Backups";

        };

        public static string GetPath(string path)
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
        }

        public static bool CheckIfOnServer()
        {
            return Environment.GetEnvironmentVariable("server") == "server";
        }
        /// <summary>
        /// True when the text is a JSON object or array. KliveAPI runs this on every JSON response it
        /// sends, so well-formed text (nearly all of it) is confirmed by a forward-only reader over a
        /// pooled UTF-8 copy instead of a Newtonsoft document: a 4 MB response used to cost tens of MB
        /// of short-lived objects. Text that reader refuses still gets Newtonsoft's more lenient parse,
        /// so nothing accepted before is rejected now.
        /// </summary>
        public static bool IsValidJson(string strInput)
        {
            if (string.IsNullOrWhiteSpace(strInput)) { return false; }
            ReadOnlySpan<char> text = strInput.AsSpan().Trim();
            bool container = (text[0] == '{' && text[^1] == '}') //For object
                || (text[0] == '[' && text[^1] == ']'); //For array
            if (container)
            {
                if (IsWellFormedJson(text)) return true;
                try
                {
                    var obj = JToken.Parse(strInput.Trim());
                    return true;
                }
                catch (JsonReaderException jex)
                {
                    //Exception in parsing json
                    Console.WriteLine(jex.Message);
                    return false;
                }
                catch (Exception ex) //some other exception
                {
                    Console.WriteLine(ex.ToString());
                    return false;
                }
            }
            else
            {
                return false;
            }

        }

        private static bool IsWellFormedJson(ReadOnlySpan<char> text)
        {
            byte[] utf8 = System.Buffers.ArrayPool<byte>.Shared.Rent(System.Text.Encoding.UTF8.GetMaxByteCount(text.Length));
            try
            {
                int length = System.Text.Encoding.UTF8.GetBytes(text, utf8);
                var reader = new System.Text.Json.Utf8JsonReader(utf8.AsSpan(0, length), new System.Text.Json.JsonReaderOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                });
                while (reader.Read()) { }
                return true;
            }
            catch (System.Text.Json.JsonException)
            {
                return false;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(utf8);
            }
        }

        public static bool DoesPropertyExist(dynamic settings, string name)
        {
            if (settings is ExpandoObject)
                return ((IDictionary<string, object>)settings).ContainsKey(name);

            return settings.GetType().GetProperty(name) != null;
        }
        public static bool IsUserAdministrator()
        {
            bool isAdmin;
            try
            {
                WindowsIdentity user = WindowsIdentity.GetCurrent();
                WindowsPrincipal principal = new WindowsPrincipal(user);
                isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (UnauthorizedAccessException ex)
            {
                isAdmin = false;
            }
            catch (Exception ex)
            {
                isAdmin = false;
            }
            return isAdmin;

        }

        public static DateTime EpochMsToDateTime(string epochMs)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(epochMs)).UtcDateTime;
        }

        public static DateTime EpochSToDateTime(string epochS)
        {
            return DateTimeOffset.FromUnixTimeSeconds(long.Parse(epochS)).UtcDateTime;
        }
    }

}
