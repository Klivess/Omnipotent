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

        private static readonly TimeSpan FirstRetryWait = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan LongestRetryWait = TimeSpan.FromMinutes(10);

        protected override async void ServiceMain()
        {
            // A restart replaces the cancellationToken field, so each run keeps its own token.
            CancellationToken stop = cancellationToken.Token;
            // TerminateService resets the quit handlers on the next start, so hook ours each run.
            ServiceQuitRequest += () =>
            {
                var current = gatewayClient;
                if (current != null) current.MessageCreated -= Client_MessageCreated;
            };

            try
            {
                TimeSpan retryWait = FirstRetryWait;
                while (true)
                {
                    try
                    {
                        Task<int> gaveUp = await StartClientAsync(stop);
                        var connectedFor = Stopwatch.StartNew();
                        try
                        {
                            await LoadVariables();
                        }
                        catch (Exception ex)
                        {
                            // SendMessageToKlives looks Klives up again when it next needs him.
                            ServiceLogError(ex, "KliveBot couldn't look Klives up yet; it will try again on the next message to him.");
                        }

                        int closeCode = await gaveUp.WaitAsync(stop);
                        if (NeedsNewTokenOrSettings(closeCode)) return;
                        if (connectedFor.Elapsed > LongestRetryWait) retryWait = FirstRetryWait;
                        ServiceLog($"KliveBot will reconnect to Discord in {retryWait.Humanize()}.");
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        ServiceLogError(ex, $"KliveBot couldn't start; trying again in {retryWait.Humanize()}.");
                    }
                    await Task.Delay(retryWait, stop);
                    retryWait = TimeSpan.FromTicks(Math.Min(retryWait.Ticks * 2, LongestRetryWait.Ticks));
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
        }

        // The one Discord client. A restart keeps it, with the handlers other services attached,
        // unless the token or the intents setting changed. Client publishes it to those services.
        private DiscordClient? gatewayClient;
        private string clientToken = "";
        private bool clientPrivilegedIntents;
        private bool clientHasConnected;
        private CancellationTokenSource clientAbandoned = new();
        // Its latest ConnectAsync. That loops inside DSharpPlus until Discord answers, outlives a
        // stopped run and must never run twice at once, so a later run awaits this one instead.
        private Task? connecting;
        // Completes with the close code when Discord closes the gateway in a way DSharpPlus does not
        // reconnect from; it reconnects by itself after every other close.
        private TaskCompletionSource<int> gatewayGaveUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim startLock = new SemaphoreSlim(1, 1);

        /// <summary>Whether DSharpPlus 4.5.2 leaves the gateway closed after this close code.</summary>
        internal static bool DSharpPlusGivesUpAfter(int closeCode) => closeCode >= 4001 && closeCode < 5000;

        /// <summary>Close codes Discord documents as not worth reconnecting on: authentication failed,
        /// bad shard or API version, and invalid or disallowed intents.</summary>
        internal static bool NeedsNewTokenOrSettings(int closeCode) => closeCode is 4004 or (>= 4010 and <= 4014);

        // The session can't be resumed, and only a new client starts a new one.
        private const int InvalidSequenceCloseCode = 4007;

        /// <summary>Brings the gateway up, whatever state the last run left it in. The returned task
        /// completes with the close code once the gateway is down for good.</summary>
        internal async Task<Task<int>> StartClientAsync(CancellationToken stop)
        {
            await startLock.WaitAsync(stop);
            try
            {
                string token = clientToken;
                bool privilegedIntents = clientPrivilegedIntents;
                try
                {
                    (token, privilegedIntents) = await ReadConnectionSettingsAsync();
                }
                catch (Exception ex) when (gatewayClient != null)
                {
                    ServiceLogError(ex, "KliveBot couldn't re-read its Discord token and settings, so it keeps the ones it has.");
                }
                stop.ThrowIfCancellationRequested();

                if (gatewayClient != null && (token != clientToken || privilegedIntents != clientPrivilegedIntents
                    || (gatewayGaveUp.Task.IsCompleted && gatewayGaveUp.Task.Result == InvalidSequenceCloseCode)))
                {
                    if (Client != null)
                        ServiceLog("KliveBot is replacing its Discord client. Services that were listening through the old one (such as Demiurge's approval buttons) need an Omnipotent restart to hear the new one.");
                    await DropClientAsync();
                    stop.ThrowIfCancellationRequested();
                }

                if (gatewayClient == null) BuildClient(token, privilegedIntents);
                DiscordClient client = gatewayClient!;
                client.MessageCreated -= Client_MessageCreated;
                client.MessageCreated += Client_MessageCreated;
                if (stop.IsCancellationRequested)
                {
                    // Stopped in between: the quit handler may already have run.
                    client.MessageCreated -= Client_MessageCreated;
                    stop.ThrowIfCancellationRequested();
                }

                bool newConnect = connecting == null || (connecting.IsCompleted && gatewayGaveUp.Task.IsCompleted);
                if (newConnect)
                {
                    gatewayGaveUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    connecting = ConnectClientAsync(client);
                }
                Task connect = connecting!;

                if (Client != client)
                {
                    // A refused token fails within seconds. Publish only after that, so no service
                    // attaches its handlers to a client about to be thrown away.
                    await Task.WhenAny(connect, Task.Delay(TimeSpan.FromSeconds(15), stop));
                    if (!connect.IsFaulted && !stop.IsCancellationRequested) Client = client;
                }

                try
                {
                    await connect.WaitAsync(stop);
                }
                catch (Exception) when (connect.IsFaulted)
                {
                    // The usual reason is a refused token, so the next try reads the file again.
                    if (clientHasConnected) connecting = null;
                    else await DropClientAsync();
                    throw;
                }
                clientHasConnected = true;
                ServiceLog(newConnect ? "KliveBot connected to Discord!" : "KliveBot is running on its existing Discord connection.");
                return gatewayGaveUp.Task;
            }
            finally
            {
                startLock.Release();
            }
        }

        internal virtual async Task<(string Token, bool PrivilegedIntents)> ReadConnectionSettingsAsync()
        {
            string tokenPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveBotDiscordTokenText);
            string token = await GetDataHandler().ReadDataFromFile(tokenPath, true);
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("KliveBot's Discord token file is empty or missing.");
            // Privileged intents (message content, members, presences) let Omniscience use
            // KliveBot as a full sensor. They must ALSO be enabled on the bot in the Discord
            // developer portal; if they aren't, the gateway closes with code 4014 — flip
            // this setting to false in that case.
            return (token.Trim(), await GetBoolOmniSetting("KliveBotPrivilegedIntents", true));
        }

        internal virtual Task ConnectClientAsync(DiscordClient client) =>
            client.ConnectAsync(new DiscordActivity("Ran by Omnipotent!", ActivityType.ListeningTo));

        private void BuildClient(string token, bool privilegedIntents)
        {
            if (privilegedIntents)
                ServiceLog("KliveBot requesting ALL intents (incl. privileged). Requires portal toggles; if the connection closes with code 4014, set KliveBotPrivilegedIntents=false and restart KliveBot.");
            var abandoned = new CancellationTokenSource();
            DiscordConfiguration connectionConfig = new DiscordConfiguration()
            {
                Token = token,
                ReconnectIndefinitely = true,
                AutoReconnect = true,
                MinimumLogLevel = LogLevel.None,
                Intents = privilegedIntents ? DiscordIntents.All : DiscordIntents.AllUnprivileged,
                // ConnectAsync takes no cancellation token; this exception type is one it stops on,
                // so a replaced client that is still trying never opens a second session.
                WebSocketClientFactory = proxy => abandoned.IsCancellationRequested
                    ? throw new PlatformNotSupportedException("This KliveBot client has been replaced.")
                    : DSharpPlus.Net.WebSocket.WebSocketClient.CreateNew(proxy),
            };
            var client = new DiscordClient(connectionConfig);
            var parent = this;
            var slash = client.UseSlashCommands(new SlashCommandsConfiguration
            {
                Services = new ServiceCollection().AddSingleton(parent).BuildServiceProvider()
            });
            slash.RegisterCommands<KliveBotDiscordCommands>();
            ServiceLog("Slash commands registered!");
            client.SocketClosed += Client_SocketClosed;

            gatewayClient = client;
            clientToken = token;
            clientPrivilegedIntents = privilegedIntents;
            clientHasConnected = false;
            clientAbandoned = abandoned;
            connecting = null;
        }

        private Task Client_SocketClosed(DiscordClient sender, DSharpPlus.EventArgs.SocketCloseEventArgs args)
        {
            OnGatewayClosed(sender, args.CloseCode, args.CloseMessage);
            return Task.CompletedTask;
        }

        internal void OnGatewayClosed(DiscordClient sender, int closeCode, string closeMessage)
        {
            if (sender != gatewayClient || !DSharpPlusGivesUpAfter(closeCode)) return;
            string advice = closeCode switch
            {
                4004 => " Discord refused the token: correct the token file, then restart KliveBot.",
                4014 => " The bot lacks the privileged intents: enable them in the Discord developer portal or set KliveBotPrivilegedIntents=false, then restart KliveBot.",
                _ when NeedsNewTokenOrSettings(closeCode) => " KliveBot stays offline until it is restarted.",
                _ => ""
            };
            ServiceLogError($"Discord closed KliveBot's gateway connection with code {closeCode} ({closeMessage}).{advice}");
            gatewayGaveUp.TrySetResult(closeCode);
        }

        /// <summary>Unhooks and closes the current client so the next start builds a new one.</summary>
        private async Task DropClientAsync()
        {
            var old = gatewayClient;
            if (old == null) return;
            var oldConnect = connecting;
            clientAbandoned.Cancel();
            old.MessageCreated -= Client_MessageCreated;
            old.SocketClosed -= Client_SocketClosed;
            gatewayClient = null;
            connecting = null;
            if (Client == old) Client = null;
            KlivesMember = null;
            GuildContainingKlives = null;

            var closing = CloseClientAsync(old, oldConnect);
            // A connect still waiting for Discord may take hours to notice; it closes in its own time.
            if (oldConnect == null || oldConnect.IsCompleted)
                await Task.WhenAny(closing, Task.Delay(TimeSpan.FromSeconds(10)));
        }

        private async Task CloseClientAsync(DiscordClient old, Task? oldConnect)
        {
            try { if (oldConnect != null) await oldConnect; }
            catch { } // reported by the run that awaited it, or ended by clientAbandoned
            try
            {
                // Dispose disconnects first, and blocks while it does.
                await Task.Run(old.Dispose);
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "KliveBot couldn't close its old Discord client cleanly.");
            }
        }

        internal virtual async Task LoadVariables()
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

        /// <summary>Splits text into Discord-sized messages, preferring line then word breaks. A code block that is cut goes on
        /// as one in the next message. Never returns an empty list or an empty part, which Discord refuses.</summary>
        public static List<string> SplitForDiscord(string text, int maxLength = DiscordMessageLimit)
        {
            var parts = new List<string>();
            string remaining = (text ?? "").Trim(), block = null; // the line that opened the code block we are in
            int room = remaining.Contains("```") ? maxLength - 2 * MostOfABlockLine : maxLength;
            while (remaining.Length > room)
            {
                int cut = remaining.LastIndexOf('\n', room - 1);
                bool atLine = cut >= room / 2;
                if (!atLine) cut = remaining.LastIndexOf(' ', room - 1);
                if (cut < room / 2) cut = room;
                if (char.IsHighSurrogate(remaining[cut - 1])) cut--;
                string part = remaining.Substring(0, cut).TrimEnd();
                // The next message keeps how far its first line is indented.
                remaining = atLine ? remaining.Substring(cut).TrimStart('\r', '\n') : remaining.Substring(cut).TrimStart();
                Add(part);
            }
            if (remaining.Length > 0) Add(remaining);

            void Add(string part)
            {
                if (part.Length == 0) return;
                string opened = block;
                for (int at = part.IndexOf("```", StringComparison.Ordinal); at >= 0; at = part.IndexOf("```", at + 3, StringComparison.Ordinal))
                {
                    if (block != null) { block = null; continue; }
                    string language = part.Substring(at + 3).Split('\n')[0].Trim();
                    block = language.Length <= MostOfABlockLine - 3 && language.All(c => char.IsLetterOrDigit(c) || c is '+' or '#' or '-' or '_') ? "```" + language : "```";
                }
                parts.Add((opened == null ? "" : opened + "\n") + part + (block == null ? "" : "\n```"));
            }
            if (parts.Count == 0) parts.Add("(no reply)");
            return parts;
        }

        /// <summary>What is kept free for closing a code block and for opening it again, as "```csharp" does.</summary>
        private const int MostOfABlockLine = 20;

        /// <summary>More messages than this in a row are harder to read than a file.</summary>
        internal const int MostParts = 5;
        private const string FullTextFile = "full text.txt";
        private const string FullTextNote = "\n\n(It goes on in the attached file, which has all of it.)";

        /// <summary>A text as the messages it takes: Discord refuses one that is too long, and all of it was lost then.
        /// Beyond <see cref="MostParts"/> it is the beginning, with the whole text attached.</summary>
        internal static List<DiscordMessageBuilder> InMessages(string text)
        {
            // A builder notifies nobody it mentions unless told to; a plain text does.
            static DiscordMessageBuilder Message(string content) => new DiscordMessageBuilder().WithContent(content).WithAllowedMentions(Mentions.All);
            if (text.Length <= DiscordMessageLimit) return [Message(text)];
            var parts = SplitForDiscord(text);
            if (parts.Count <= MostParts) return parts.Select(Message).ToList();
            string beginning = SplitForDiscord(text, DiscordMessageLimit - FullTextNote.Length)[0];
            return [Message(beginning + FullTextNote).AddFile(FullTextFile, new MemoryStream(Encoding.UTF8.GetBytes(text)))];
        }

        /// <summary>Sends a text of any length and returns the first message of it. Throws when not all of it was sent. A part
        /// after the first is tried twice: whoever is told that a text did not arrive sends all of it again.</summary>
        public static async Task<DiscordMessage> SendTextAsync(DiscordChannel channel, string text) =>
            await SendAllAsync(InMessages(text), channel.SendMessageAsync);

        private static async Task<DiscordMessage> SendAllAsync(List<DiscordMessageBuilder> messages, Func<DiscordMessageBuilder, Task<DiscordMessage>> send)
        {
            DiscordMessage first = null;
            foreach (var message in messages)
            {
                DiscordMessage sent;
                try { sent = await send(message); }
                catch when (first != null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3));
                    sent = await send(message);
                }
                first ??= sent;
            }
            return first;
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
                await RequireClientAsync();

                if (KlivesMember == null)
                {
                    GuildContainingKlives = await Client.GetGuildAsync(OmniPaths.DiscordServerContainingKlives);
                    KlivesMember = await GuildContainingKlives.GetMemberAsync(OmniPaths.KlivesDiscordAccountID);
                }

                string prefix = OmniPaths.CheckIfOnServer() == false ? "(Not Production) " : "";
                return await SendAllAsync(InMessages(prefix + message), KlivesMember.SendMessageAsync);
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "Sending message to Klives failed!");
                return null;
            }
        }

        /// <summary>Waits for the client at startup. Bounded, because without a usable token there is
        /// none, and callers (crash handling among them) wait on the message.</summary>
        private async Task RequireClientAsync()
        {
            if (await WaitForClientAsync(TimeSpan.FromMinutes(1)) == null)
                throw new InvalidOperationException("KliveBot has no Discord client yet; see its earlier log entries.");
        }

        /// <summary>
        /// The client once ServiceMain has built it and Discord hasn't refused its token, or null if
        /// that takes longer than <paramref name="timeout"/>. This service counts as started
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
                await RequireClientAsync();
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
                await RequireClientAsync();
                var channel = await Client.GetChannelAsync(channelId);
                return await channel.SendMessageAsync(builder);
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "Sending message to channel failed!");
                return null;
            }
        }

        private const int EmbedTitleLimit = 256, EmbedDescriptionLimit = 4096;

        /// <summary>Discord refuses an embed whose title or text is too long, and an approval card that is refused leaves
        /// an agent waiting for an answer nobody was asked for. What does not fit is attached.</summary>
        private static void FillEmbed(DiscordMessageBuilder builder, DiscordEmbedBuilder embed, string title, string description)
        {
            title ??= "";
            description ??= "";
            if (title.Length > EmbedTitleLimit)
            {
                description = title + "\n\n" + description;
                title = SplitForDiscord(title, EmbedTitleLimit - 1)[0] + "…";
            }
            if (description.Length > EmbedDescriptionLimit)
            {
                builder.AddFile(FullTextFile, new MemoryStream(Encoding.UTF8.GetBytes(description)));
                description = SplitForDiscord(description, EmbedDescriptionLimit - FullTextNote.Length)[0] + FullTextNote;
            }
            embed.Title = title;
            embed.Description = description;
        }

        public static DiscordMessageBuilder MakeSimpleEmbed(string title, string description, DiscordColor color, string imagefilepath = "")
        {
            DiscordMessageBuilder builder = new DiscordMessageBuilder();
            DiscordEmbedBuilder discordEmbed = new DiscordEmbedBuilder();
            FillEmbed(builder, discordEmbed, (OmniPaths.CheckIfOnServer() == false ? "(Not Production) " : "") + title, description);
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
            FillEmbed(builder, discordEmbed, title, description);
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
