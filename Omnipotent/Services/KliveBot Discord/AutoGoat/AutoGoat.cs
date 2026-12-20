using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using SteamKit2.Internal;

namespace Omnipotent.Services.KliveBot_Discord.AutoGoat
{
    public class AutoGoat : OmniService
    {
        public static string josueID = "1438288341886832875";
        public static string oliverID = "489871029100085248";
        public static string nourdinID = "976648966944989204";
        public static string bartuID = "720531645152755804";
        public static string alexID = "316456930316910593";
        public static string victorID = "437602988291391490";

        public AutoGoat()
        {
            name = "AutoGoat";
            threadAnteriority = ThreadAnteriority.Low;
        }

        protected override async void ServiceMain()
        {
            try
            {
                // KliveBot counts as started before its Discord client exists, so wait for the
                // client itself rather than a fixed delay a slow start can outlast.
                var bot = (KliveBotDiscord)(await GetServicesByType<KliveBotDiscord>())[0];
                DiscordClient? client = await bot.WaitForClientAsync(TimeSpan.FromMinutes(2));
                if (client == null)
                {
                    await ServiceLog("KliveBot's Discord client wasn't up within 2 minutes, so AutoGoat isn't watching.");
                    await TerminateService();
                    return;
                }
                // A restart of AutoGoat finds the same client, so drop the earlier subscription first.
                client.MessageCreated -= AutoGoat_MessageCreated;
                client.MessageCreated += AutoGoat_MessageCreated;
                ServiceLog(GetName() + " is now watching.");
            }
            catch (Exception e)
            {
                ServiceLogError(e, "Failed to subscribe to message created event in AutoGoat.");
                TerminateService();
            }
        }

        private async Task AutoGoat_MessageCreated(DiscordClient sender, MessageCreateEventArgs args)
        {
            Random rnd = new Random();
            try
            {
                //if in a guild
                if (args.Guild == null)
                {
                    return;
                }

                //if in hypixel
                if (args.Guild.Id.ToString() == "802103827100467240")
                {
                    // Task.Run has already started the task; the reactions run off the event thread.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            //if its josue
                            if (args.Author.Id.ToString() == josueID && rnd.Next(0, 100) < 2)
                            {
                                await args.Message.CreateReactionAsync(DiscordEmoji.FromName(sender, ":wacky:"));
                                ServiceLog(GetName() + " reacted to Josue's message in Hypixel with a goat emoji.");
                            }
                            if (args.Author.Id.ToString() == nourdinID && rnd.Next(0, 100) < 1)
                            {
                                await args.Message.CreateReactionAsync(DiscordEmoji.FromName(sender, ":goat:"));
                                ServiceLog(GetName() + " reacted to Nourdin's message in Hypixel with a goat emoji.");
                            }
                            if (args.Author.Id.ToString() == alexID && rnd.Next(0, 100) < 2)
                            {
                                await args.Message.CreateReactionAsync(DiscordEmoji.FromName(sender, ":EyeofQuok:"));
                                ServiceLog(GetName() + " reacted to Alex's message in Hypixel with an eye of quok emoji.");
                            }
                            if (args.Author.Id.ToString() == victorID && rnd.Next(0, 100) < 2)
                            {
                                await args.Message.CreateReactionAsync(DiscordEmoji.FromName(sender, ":nerd:"));
                                ServiceLog(GetName() + " reacted to Victor's message in Hypixel with a nerd emoji.");
                            }
                        }
                        catch (Exception e)
                        {
                            ServiceLogError(e, "AutoGoat failed to react to a message in Hypixel.");
                        }
                    });
                }
            }
            catch (Exception e)
            {
                ServiceLogError(e, "AutoGoat failed handling a message.");
            }
        }

        private async Task TypeWithRegionalIndicators(DiscordClient sender, MessageCreateEventArgs args, string text)
        {
            foreach (char c in text.ToLower())
            {
                try
                {
                    string emoji = $":regional_indicator_{c.ToString()}:";
                    await args.Message.CreateReactionAsync(DiscordEmoji.FromName(sender, emoji));
                }
                catch (Exception e)
                {
                    ServiceLogError(e, "Failed to react with letter " + c.ToString() + " with ");

                }
            }
        }
    }
}
