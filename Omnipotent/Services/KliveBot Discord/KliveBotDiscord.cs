using DSharpPlus;
using DSharpPlus.Entities;
using Microsoft.Extensions.Logging;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DSharpPlus.SlashCommands;
using System.Security.Policy;
using Omnipotent.Services.KliveLLM;
using System.Diagnostics;
using Humanizer;

namespace Omnipotent.Services.KliveBot_Discord
{
    public class KliveBotDiscord : OmniService
    {
        public DiscordClient Client { get; set; }
        DiscordGuild GuildContainingKlives;
        DiscordMember KlivesMember;
        public KliveBotDiscord()
        {
            name = "KliveBot Discord Bot";
            threadAnteriority = ThreadAnteriority.Standard;
        }
        protected override async void ServiceMain()
        {
            // TerminateService resets the quit handlers on the next start, so hook ours each run.
            ServiceQuitRequest += () =>
            {
                var client = Client;
                if (client != null) client.MessageCreated -= Client_MessageCreated;
            };

            TimeSpan retryWait = TimeSpan.FromSeconds(30);
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await StartClientAsync();
                    break;
                }
                catch (Exception ex)
                {
                    ServiceLogError(ex, $"KliveBot couldn't start; trying again in {retryWait.Humanize()}.");
                    try { await Task.Delay(retryWait, cancellationToken.Token); }
                    catch (OperationCanceledException) { return; }
                    retryWait = TimeSpan.FromTicks(Math.Min(retryWait.Ticks * 2, TimeSpan.FromMinutes(10).Ticks));
                }
            }

            try
            {
                await LoadVariables();
            }
            catch (Exception ex)
            {
                // The gateway is up; SendMessageToKlives looks Klives up again when it next needs him.
                ServiceLogError(ex, "KliveBot couldn't look Klives up yet; it will try again on the next message to him.");
            }
        }

        // Whether Client has connected once. DSharpPlus keeps a connected client connected
        // (ReconnectIndefinitely), so a restart reuses it rather than opening a second session.
        private bool clientConnected;

        private async Task StartClientAsync()
        {
            if (Client == null)
            {
                string tokenPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveBotDiscordTokenText);
                string token = await GetDataHandler().ReadDataFromFile(tokenPath, true);
                if (string.IsNullOrWhiteSpace(token))
                    throw new InvalidOperationException("KliveBot's Discord token file is empty or missing.");
                // Privileged intents (message content, members, presences) let Omniscience use
                // KliveBot as a full sensor. They must ALSO be enabled on the bot in the Discord
                // developer portal; if they aren't, the gateway closes with code 4014 — flip
                // this setting to false in that case.
                bool privilegedIntents = await GetBoolOmniSetting("KliveBotPrivilegedIntents", true);
                if (privilegedIntents)
                    ServiceLog("KliveBot requesting ALL intents (incl. privileged). Requires portal toggles; set KliveBotPrivilegedIntents=false if connection fails with code 4014.");
                DiscordConfiguration connectionConfig = new DiscordConfiguration()
                {
                    Token = token.Trim(),
                    ReconnectIndefinitely = true,
                    AutoReconnect = true,
                    MinimumLogLevel = LogLevel.None,
                    Intents = privilegedIntents ? DiscordIntents.All : DiscordIntents.AllUnprivileged,
                };
                var client = new DiscordClient(connectionConfig);
                var parent = this;
                var slash = client.UseSlashCommands(new SlashCommandsConfiguration
                {
                    Services = new ServiceCollection().AddSingleton(parent).BuildServiceProvider()
                });
                slash.RegisterCommands<KliveBotDiscordCommands>();
                ServiceLog("Slash commands registered!");
                Client = client;
            }
            else
            {
                // A restart keeps the one client (and the handlers other services attached to it);
                // building another left two gateway sessions answering every DM and command.
                // A new token or intents setting takes effect when Omnipotent restarts.
                ServiceLog("KliveBot restarting on its existing Discord client.");
            }

            Client.MessageCreated -= Client_MessageCreated;
            Client.MessageCreated += Client_MessageCreated;

            if (!clientConnected)
            {
                await Client.ConnectAsync(new DiscordActivity("Ran by Omnipotent!", ActivityType.ListeningTo));
                clientConnected = true;
                ServiceLog("KliveBot connected to Discord!");
            }
        }

        private async Task LoadVariables()
        {
            if (KlivesMember == null)
            {
                GuildContainingKlives = await Client.GetGuildAsync(OmniPaths.DiscordServerContainingKlives);
                KlivesMember = await GuildContainingKlives.GetMemberAsync(OmniPaths.KlivesDiscordAccountID);
            }
        }

        private static string GetLlmSessionIdForChat(DSharpPlus.EventArgs.MessageCreateEventArgs args)
        {
            // One Discord chat/channel = one LLM conversation session
            return $"discord-chat-{args.Channel.Id}";
        }

        // DMs from anyone but Klives each cost a model call, so they are capped per hour (both
        // settings; 0 answers no one) and their conversations keep only the latest messages.
        private readonly StrangerDmLimiter strangerDmLimiter = new StrangerDmLimiter();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, SemaphoreSlim> chatLocks = new();
        private DateTime lastStrangerLimitLogUtc = DateTime.MinValue;
        public const int MaxStrangerDmChars = 2000;
        public const int StrangerChatHistoryMessages = 20;

        private async Task Client_MessageCreated(DiscordClient sender, DSharpPlus.EventArgs.MessageCreateEventArgs args)
        {
            try
            {
                if (args.Channel.IsPrivate && args.Author.Id != sender.CurrentUser.Id)
                {
                    bool fromKlives = args.Author.Id == OmniPaths.KlivesDiscordAccountID;
                    if (!fromKlives)
                    {
                        int perUser = await GetIntOmniSetting("KliveBotStrangerDMsPerUserPerHour", 10);
                        int total = await GetIntOmniSetting("KliveBotStrangerDMsPerHour", 40);
                        if (!strangerDmLimiter.TryTake(args.Author.Id, DateTime.UtcNow, perUser, total))
                        {
                            if (DateTime.UtcNow - lastStrangerLimitLogUtc > TimeSpan.FromHours(1))
                            {
                                lastStrangerLimitLogUtc = DateTime.UtcNow;
                                ServiceLog($"KliveBot is ignoring DMs from people other than Klives over the hourly limit (KliveBotStrangerDMsPerUserPerHour={perUser}, KliveBotStrangerDMsPerHour={total}); latest from {args.Author.Username}.");
                            }
                            return;
                        }
                    }

                    //
                    // I KNOW THIS PARTICULAR FUNCTION IS REALLY REALLY MESSY! I REALLY DO NOT CARE IN THE SLIGHTEST!!
                    //
                    DiscordMessageBuilder embed = new DiscordMessageBuilder();
                    DiscordMessage message = null;
                    try
                    {
                        embed = MakeSimpleEmbed(
                            $"New message sent to KliveBot: {args.Author.Username}",
                            $"Content: {args.Message.Content}" + (args.Message.Attachments.Any()
                                ? $"\n\nAttachments: {string.Join("\n", args.Message.Attachments.Select(k => k.Url))}"
                                : ""),
                            DiscordColor.Orange);

                        if (!fromKlives)
                        {
                            message = await SendMessageToKlives(embed);
                        }

                        // Try KliveAgent first if it's active — but ONLY for Klives. KliveAgent can
                        // read and control every Omnipotent service via C# scripts, so it is gated to
                        // the owner. Everyone else falls through to the plain KliveLLM chatbot below.
                        string agentResponse = null;
                        Stopwatch agentStopwatch = Stopwatch.StartNew();
                        try
                        {
                            var agentServices = await GetServicesByType<Omnipotent.Services.KliveAgent.KliveAgent>();
                            if (fromKlives
                                && agentServices != null && agentServices.Length > 0 && agentServices[0].IsServiceActive())
                            {
                                var agent = (Omnipotent.Services.KliveAgent.KliveAgent)agentServices[0];
                                if (agent.DiscordDMHandler != null)
                                {
                                    agentResponse = await agent.DiscordDMHandler(args.Message.Content, args.Channel.Id.ToString(), args.Author.Id);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            ServiceLogError(ex, "KliveAgent couldn't answer Klives's DM, so KliveLLM will.");
                        }
                        agentStopwatch.Stop();

                        // Once the agent has answered, a failed send must not hand the same DM to
                        // KliveLLM as well: the outer catch logs it and tells Klives instead.
                        if (agentResponse != null)
                        {
                            await RespondInPartsAsync(args.Message, agentResponse + "\n\nProcessing Time: " + agentStopwatch.Elapsed.Humanize());
                        }
                        else
                        {
                            var llmService = (KliveLLM.KliveLLM)(await GetServicesByType<KliveLLM.KliveLLM>())[0];
                            if (llmService.IsServiceActive())
                            {
                                if (!fromKlives && (args.Message.Content?.Length ?? 0) > MaxStrangerDmChars)
                                {
                                    await args.Message.RespondAsync($"That message is too long for me; please keep it under {MaxStrangerDmChars} characters.");
                                    return;
                                }
                                string sessionId = GetLlmSessionIdForChat(args);
                                var chatLock = chatLocks.GetOrAdd(args.Channel.Id, _ => new SemaphoreSlim(1, 1));
                                await chatLock.WaitAsync();
                                try
                                {
                                    Stopwatch stopwatch = Stopwatch.StartNew();
                                    var llmResponse = await llmService.QueryLLM(args.Message.Content, sessionId);
                                    stopwatch.Stop();
                                    if (!fromKlives)
                                        TrimChatHistory(llmResponse.Conversation, StrangerChatHistoryMessages);
                                    await RespondInPartsAsync(args.Message, llmResponse.Response + "\n\nProcessing Time: " + stopwatch.Elapsed.Humanize());
                                }
                                finally
                                {
                                    chatLock.Release();
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ServiceLogError(ex, "Error responding to MessageCreated");
                        string response = "I tried to respond to this, but an exception occurred. 😢";
                        await args.Message.RespondAsync(response);

                        if (message != null && message.Embeds.Any())
                        {
                            await message.ModifyAsync(
                                MakeSimpleEmbed(
                                    message.Embeds[0].Title,
                                    message.Embeds[0].Description + $"\n\nKliveBot Response: {response}",
                                    message.Embeds[0].Color.Value));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "Error in MessageCreated event!");
            }
        }

        public const int DiscordMessageLimit = 2000;

        /// <summary>Replies with <paramref name="text"/>, split over as many messages as Discord's
        /// 2,000-character limit needs.</summary>
        private static async Task RespondInPartsAsync(DiscordMessage replyTo, string text)
        {
            var parts = SplitForDiscord(text);
            await replyTo.RespondAsync(parts[0]);
            for (int i = 1; i < parts.Count; i++)
            {
                await replyTo.Channel.SendMessageAsync(parts[i]);
            }
        }

        /// <summary>Splits text into Discord-sized messages, preferring line then word breaks.
        /// Never returns an empty list or an empty part, which Discord refuses.</summary>
        public static List<string> SplitForDiscord(string text, int maxLength = DiscordMessageLimit)
        {
            var parts = new List<string>();
            string remaining = (text ?? "").Trim();
            while (remaining.Length > maxLength)
            {
                int cut = remaining.LastIndexOf('\n', maxLength - 1);
                if (cut < maxLength / 2) cut = remaining.LastIndexOf(' ', maxLength - 1);
                if (cut < maxLength / 2) cut = maxLength;
                if (char.IsHighSurrogate(remaining[cut - 1])) cut--;
                string part = remaining.Substring(0, cut).TrimEnd();
                if (part.Length > 0) parts.Add(part);
                remaining = remaining.Substring(cut).TrimStart();
            }
            if (remaining.Length > 0) parts.Add(remaining);
            if (parts.Count == 0) parts.Add("(no reply)");
            return parts;
        }

        /// <summary>Keeps the leading system prompt and the latest <paramref name="keepRecent"/>
        /// messages, starting on a user turn, so a chat's history stops growing.</summary>
        public static void TrimChatHistory(LLama.Common.ChatHistory history, int keepRecent)
        {
            var messages = history?.Messages;
            if (messages == null) return;
            int lead = 0;
            while (lead < messages.Count && messages[lead].AuthorRole == LLama.Common.AuthorRole.System) lead++;
            int excess = messages.Count - lead - keepRecent;
            if (excess <= 0) return;
            messages.RemoveRange(lead, excess);
            while (messages.Count > lead && messages[lead].AuthorRole != LLama.Common.AuthorRole.User)
                messages.RemoveAt(lead);
        }

        /// <summary>Sliding one-hour caps on DMs from people other than Klives: per person and in total.</summary>
        public sealed class StrangerDmLimiter
        {
            private static readonly TimeSpan Window = TimeSpan.FromHours(1);
            private readonly Dictionary<ulong, Queue<DateTime>> perUser = new();
            private readonly Queue<DateTime> all = new();

            public bool TryTake(ulong userId, DateTime nowUtc, int perUserLimit, int totalLimit)
            {
                lock (all)
                {
                    Prune(all, nowUtc);
                    if (perUser.TryGetValue(userId, out var mine)) Prune(mine, nowUtc);
                    if (perUserLimit <= 0 || totalLimit <= 0) return false;
                    if (all.Count >= totalLimit || (mine?.Count ?? 0) >= perUserLimit) return false;
                    if (mine == null)
                    {
                        if (perUser.Count >= 1000)
                        {
                            foreach (var stale in perUser.Where(kv => { Prune(kv.Value, nowUtc); return kv.Value.Count == 0; }).Select(kv => kv.Key).ToList())
                                perUser.Remove(stale);
                        }
                        perUser[userId] = mine = new Queue<DateTime>();
                    }
                    mine.Enqueue(nowUtc);
                    all.Enqueue(nowUtc);
                    return true;
                }
            }

            private static void Prune(Queue<DateTime> queue, DateTime nowUtc)
            {
                while (queue.Count > 0 && nowUtc - queue.Peek() >= Window) queue.Dequeue();
            }
        }

        public async Task<DiscordMessage> SendMessageToKlives(string message)
        {
            try
            {
                // Use a TaskCompletionSource to avoid busy-waiting
                await WaitForClientInitializationAsync();

                if (KlivesMember == null)
                {
                    GuildContainingKlives = await Client.GetGuildAsync(OmniPaths.DiscordServerContainingKlives);
                    KlivesMember = await GuildContainingKlives.GetMemberAsync(OmniPaths.KlivesDiscordAccountID);
                }

                string prefix = OmniPaths.CheckIfOnServer() == false ? "(Not Production) " : "";
                return await KlivesMember.SendMessageAsync(prefix + message);
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "Sending message to Klives failed!");
                return null;
            }
        }

        private async Task WaitForClientInitializationAsync()
        {
            while (Client == null)
            {
                await Task.Delay(50); // Avoid busy-waiting by yielding control
            }
        }

        /// <summary>
        /// The client once ServiceMain has built it, or null if it isn't built within
        /// <paramref name="timeout"/> (token missing, bot crashed). This service counts as started
        /// before its client exists, because ServiceMain still has to read the token and settings,
        /// so a service that subscribes to client events at startup waits here instead of reading
        /// Client, which is null for those first seconds.
        /// </summary>
        public async Task<DiscordClient?> WaitForClientAsync(TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (Client == null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }
            return Client;
        }

        public async Task<DiscordMessage> SendMessageToKlives(DiscordMessageBuilder builder)
        {
            try
            {
                while (Client == null) { await Task.Delay(100); }
                var guildID = await Client.GetGuildAsync(OmniPaths.DiscordServerContainingKlives);
                var member = await guildID.GetMemberAsync(OmniPaths.KlivesDiscordAccountID);
                return await member.SendMessageAsync(builder);
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "Sending message to Klives failed!");
                return null;
            }
        }

        public async Task<DiscordMessage> SendMessageToChannel(ulong guildId, ulong channelId, DiscordMessageBuilder builder)
        {
            try
            {
                while (Client == null) { await Task.Delay(100); }
                var channel = await Client.GetChannelAsync(channelId);
                return await channel.SendMessageAsync(builder);
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "Sending message to channel failed!");
                return null;
            }
        }

        public static DiscordMessageBuilder MakeSimpleEmbed(string title, string description, DiscordColor color, string imagefilepath = "")
        {
            DiscordMessageBuilder builder = new DiscordMessageBuilder();
            DiscordEmbedBuilder discordEmbed = new DiscordEmbedBuilder();
            discordEmbed.Title = (OmniPaths.CheckIfOnServer() == false ? "(Not Production) " : "") + title;
            discordEmbed.Description = description;
            discordEmbed.Color = color;
            if (imagefilepath != "")
            {
                builder.AddFile(File.OpenRead(imagefilepath));
                discordEmbed.WithThumbnail("attachment://" + Path.GetFileName(imagefilepath));
            }
            builder.AddEmbed(discordEmbed);
            return builder;
        }

        public static DiscordMessageBuilder MakeSimpleEmbed(string title, string description, DiscordColor color, Uri imageLink)
        {
            DiscordMessageBuilder builder = new DiscordMessageBuilder();
            DiscordEmbedBuilder discordEmbed = new DiscordEmbedBuilder();
            discordEmbed.Title = title;
            discordEmbed.Description = description;
            discordEmbed.Color = color;
            discordEmbed.WithThumbnail(imageLink);
            builder.AddEmbed(discordEmbed);
            return builder;
        }

        public static Color DiscordColorToColor(DiscordColor discordColor)
        {
            Color color = Color.FromArgb(discordColor.R, discordColor.G, discordColor.B);
            return color;
        }
    }
}
