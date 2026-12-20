using DSharpPlus.Entities;
using DSharpPlus.SlashCommands;
using Humanizer;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using Omnipotent.Services.CS2ArbitrageBot;
using Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs;
using Omnipotent.Services.KliveTechHub;
using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Subsystem.Prediction;
using static IsStatementPositiveOrNegative.IsStatementPositiveOrNegative;

namespace Omnipotent.Services.KliveBot_Discord
{
    public class KliveBotDiscordCommands : ApplicationCommandModule
    {
        public KliveBotDiscord parent { private get; set; }

        [SlashCommand("ping", "Replies with pong!")]
        public async Task PingAsync(InteractionContext ctx)
        {
            Stopwatch sw = new Stopwatch();
            await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent($"Pong - latency is {ctx.Client.Ping} ms."));
            sw.Stop();
        }


        [SlashCommand("uptimes", "Sends uptime of all processes")]
        public async Task UptimesAsync(InteractionContext ctx)
        {
            string uptimes = $"";
            foreach (var item in parent.GetActiveServices())
            {
                uptimes += $"Service - {item.GetName()}: {(item.IsServiceActive() ? item.GetServiceUptime().Humanize() : "Inactive")}\n";
            }
            await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent(uptimes));
        }
        [SlashCommand("getConnectedKliveTechGadgets", "Gets all connected KliveTech gadgets and their actions.")]
        public async Task GetKliveTechGadgets(InteractionContext ctx)
        {
            try
            {
                var kt = (KliveTechHub.KliveTechHub)(await parent.GetServicesByType<KliveTechHub.KliveTechHub>())[0];
                // Never empty (Discord refuses an empty message) and within Discord's 2,000 characters.
                string gadgets = kt.DescribeFleetText();
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent(gadgets));
            }
            catch (Exception ex)
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent($"Kinda awkward but an error just occurred so I can't do this, sorry."));
            }
        }

        [SlashCommand("quitKliveBot", "Quits KliveBot, only Klives can do this.")]
        public async Task QuitKliveBot(InteractionContext ctx)
        {
            if (ctx.Member.Id == OmniPaths.KlivesDiscordAccountID)
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent("Quitting KliveBot..."));
                ExistentialBotUtilities.QuitBot();
            }
            else
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent("Only Klives can use this command."));
            }
        }

        /*
        [SlashCommand("activateKlivetechAction", "Activates a klivetech action.")]
        public async Task ActivateKliveTechAction(InteractionContext ctx, [Option("Gadget Name", "The name of the gadget to execute.")] string gadgetName,
    [Option("Gadget Action", "The action to execute")] string gadgetAction,
    [Option("Gadget Parameter", "The data to send.")] string gadgetParameter)
        {
            try
            {
                if (((KliveTechHub.KliveTechHub)(await parent.GetServicesByType<KliveTechHub.KliveTechHub>())[0]).GetKliveTechGadgetByName(gadgetName) != null)
                {
                    if (((KliveTechHub.KliveTechHub)(await parent.GetServicesByType<KliveTechHub.KliveTechHub>())[0]).GetKliveTechGadgetByName(gadgetName).actions.Select(k => k.name).Contains(gadgetAction))
                    {
                        var gadget = ((KliveTechHub.KliveTechHub)(await parent.GetServicesByType<KliveTechHub.KliveTechHub>())[0]).GetKliveTechGadgetByName(gadgetName);
                        var action = gadget.actions.Where(k => k.name == gadgetAction).FirstOrDefault();
                        if (action != null)
                        {
                            if (action.parameters == KliveTechHub.KliveTechActions.ActionParameterType.String)
                            {
                                await ((KliveTechHub.KliveTechHub)(await parent.GetServicesByType<KliveTechHub.KliveTechHub>())[0]).ExecuteActionByName(gadget, action.name, gadgetParameter);
                            }
                            else if (action.parameters == KliveTechHub.KliveTechActions.ActionParameterType.Bool)
                            {
                                await ((KliveTechHub.KliveTechHub)(await parent.GetServicesByType<KliveTechHub.KliveTechHub>())[0]).ExecuteActionByName(gadget, action.name, gadgetParameter);
                            }
                            else if (action.parameters == KliveTechHub.KliveTechActions.ActionParameterType.Integer)
                            {
                                await ((KliveTechHub.KliveTechHub)(await parent.GetServicesByType<KliveTechHub.KliveTechHub>())[0]).ExecuteActionByName(gadget, action.name, int.Parse(gadgetParameter).ToString());
                            }
                            else if (action.parameters == KliveTechHub.KliveTechActions.ActionParameterType.None)
                            {
                                await ((KliveTechHub.KliveTechHub)(await parent.GetServicesByType<KliveTechHub.KliveTechHub>())[0]).ExecuteActionByName(gadget, action.name, "");
                            }
                            else
                            {
                                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent($"Couldn't find gadget by the name of {gadgetName}"));
                                return;
                            }
                        }
                    }
                    else
                    {
                        await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent($"Couldn't find action by the name of {gadgetAction}"));
                        return;
                    }
                }
                else
                {
                    await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent($"Couldn't find gadget by the name of {gadgetName}"));
                    return;
                }
            }
            catch (Exception ex)
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent($"Kinda awkward but an error just occurred so I can't do this, sorry."));
            }
        }
        /*
        [SlashCommand("messageUser", "Sends a message to a user")]
        public async Task MessageUserDirectly(InteractionContext ctx, [Option("userID", "The user to message")] string id, [Option("messageContent", "The content of the message")] string message)
        {
            if (ctx.Member.Id == OmniPaths.KlivesDiscordAccountID)
            {
                //Get member by ID and send message to them
                var member = await ctx.Guild.GetMemberAsync(ulong.Parse(id));
                await member.SendMessageAsync(message);
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent("Done!"));
            }
            else
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent("Only Klives can use this command."));
            }
        }
        */

        [SlashCommand("analyze", "Analyzes a sentiment using Omnipotent's Sentiment Analysis model")]
        public async Task AnalyzeSentimentAsync(InteractionContext ctx, [Option("text", "The text to analyze")] string text)
        {
            if (!OmniPaths.CheckIfOnServer())
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.DeferredChannelMessageWithSource);
                ModelInput sampleData = new ModelInput()
                {
                    Col0 = text,
                };

                // Make a single prediction on the sample data and print results
                var predictionResult = IsStatementPositiveOrNegative.IsStatementPositiveOrNegative.Predict(sampleData);

                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Positive Statement Confidence Score: {predictionResult.Score[0] * 100}\n" +
                    $"Negative Statement Confidence Score: {predictionResult.Score[1] * 100}"));
            }
            else
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent("Feature not available on production build yet, sorry :("));
            }
        }

        [SlashCommand("serviceRestart", "Restarts a service")]
        public async Task ServiceRestartAsync(InteractionContext ctx, [Option("serviceName", "The service to restart")] string serviceName)
        {
            await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.DeferredChannelMessageWithSource);
            if (ctx.User.Id != OmniPaths.KlivesDiscordAccountID)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("You do not have permission to use this command."));
                return;
            }
            if (parent.GetServiceByName(serviceName) != null)
            {
                parent.GetServiceByName(serviceName).RestartService();
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Restarted service {parent.GetServiceByName(serviceName).GetName()}"));
            }
            else
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Couldn't find service by the name of {serviceName}"));
            }
        }

        [SlashCommand("updatebot", "Updates the bot to the latest build in the Omnipotent github repository. Only Klives can do this")]
        public async Task UpdateBotAsync(InteractionContext ctx)
        {
            if (ctx.User.Id == OmniPaths.KlivesDiscordAccountID)
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.DeferredChannelMessageWithSource);
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("Restarting bot."));
                ExistentialBotUtilities.UpdateBot();
            }
            else
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent("Only Klives can use this command."));
            }
        }

        [SlashCommand("producelogs", "Serialises and sends logs to Klives. Only Klives can do this")]
        public async Task ProduceLogsAsync(InteractionContext ctx)
        {
            if (ctx.User.Id == OmniPaths.KlivesDiscordAccountID)
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.DeferredChannelMessageWithSource);
                try
                {
                    var copy = new List<OmniLogging.LoggedMessage>(parent.GetLoggerService().overallMessages.ToList());
                    string serial = JsonConvert.SerializeObject(copy, Formatting.Indented);
                    await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("Logs produced, sending to Klives."));
                    DiscordMessageBuilder dmb = new DiscordMessageBuilder();
                    string path = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveBotDiscordBotDirectory), "logs.json");
                    await parent.GetDataHandler().GetDataHandler().WriteToFile(path, serial);
                    var str = File.OpenRead(path);
                    dmb.AddFile("logs.json", str);
                    await parent.ExecuteServiceMethod<KliveBotDiscord>("SendMessageToKlives", dmb);
                    dmb.Clear();
                    await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("Logs sent to Klives."));
                    str.Close();
                    parent.GetDataHandler().DeleteFile(path);
                }
                catch (Exception e)
                {
                    ErrorInformation errorInformation = new ErrorInformation(e);
                    await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("Error occurred:\n\n" + errorInformation.FullFormattedMessage));
                }
            }
            else
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent("Only Klives can use this command."));
            }
        }


        [SlashCommand("produceliquidityplan", "Produces a liquidity strategy for the CS2 Arbitrage Bot.")]
        public async Task ProduceAndDisplayLiquidityPlan(InteractionContext ctx)
        {
            // The plan is the arbitrage bot's live buy and sell targets.
            if (ctx.User.Id != OmniPaths.KlivesDiscordAccountID)
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent("Only Klives can use this command.").AsEphemeral());
                return;
            }
            await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.DeferredChannelMessageWithSource);

            try
            {
                var cs2Service = (CS2ArbitrageBot.CS2ArbitrageBot)(await parent.GetServicesByType<CS2ArbitrageBot.CS2ArbitrageBot>())[0];
                // Computed every 3 hours by the conversion model (Engine/ConversionModel.cs).
                var liquidityPlan = cs2Service.CurrentLiquidityPlan;

                if (liquidityPlan == null || liquidityPlan.Top10Gaps == null || liquidityPlan.Top10Gaps.Count == 0)
                {
                    await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("No gaps found in the latest liquidity plan."));
                    return;
                }

                // Build pages: each page will contain up to 3 gaps to make the output readable
                const int gapsPerPage = 3;
                var gaps = liquidityPlan.Top10Gaps;
                var pages = new List<DiscordEmbedBuilder>();

                for (int i = 0; i < gaps.Count; i += gapsPerPage)
                {
                    var pageBuilder = new DiscordEmbedBuilder()
                        .WithTitle($"Liquidity Plan - Gaps {i + 1} to {Math.Min(i + gapsPerPage, gaps.Count)}")
                        .WithColor(DiscordColor.Azure)
                        .WithFooter($"Produced: {liquidityPlan.ProductionDateOfLiquiditySearchResultUsed:yyyy-MM-dd HH:mm} | Page {pages.Count + 1}");

                    var sb = new System.Text.StringBuilder();
                    for (int j = i; j < i + gapsPerPage && j < gaps.Count; j++)
                    {
                        var gap = gaps[j];
                        sb.AppendLine($"**{j + 1}. {gap.csfloatContainer.MarketHashName}**");
                        sb.AppendLine($"• CSFloat Price: £{gap.csfloatContainer.PriceInPounds:F2} (¢{gap.csfloatContainer.PriceInCents})");
                        sb.AppendLine($"• Steam Cheapest Sell Order: £{gap.steamListing.CheapestSellOrderPriceInPounds:F2}");
                        sb.AppendLine($"• Return Coefficient (Steam → CSFloat): {gap.ReturnCoefficientFromSteamtoCSFloat:F3} ({gap.ReturnCoefficientFromSteamToCSFloatTaxIncluded:F3} tax-included)");
                        sb.AppendLine($"• Ideal CSFloat Sell Price: £{gap.IdealCSFloatSellPriceInPounds:F2}");
                        sb.AppendLine($"• Ideal Steam Purchase Price: £{gap.IdealPriceToPurchaseOnSteamInPounds:F2}");
                        sb.AppendLine($"• Ideal Return Coefficient: {gap.IdealReturnCoefficientFromSteamtoCSFloat:F3} ({gap.IdealReturnCoefficientFromSteamToCSFloatTaxIncluded:F3} tax-included)");

                        if (gap.priceHistory != null && gap.priceHistory.Count > 0)
                        {
                            var latest = gap.priceHistory.OrderByDescending(p => p.DateTimeRecorded).First();
                            sb.AppendLine($"• Latest price history point: £{latest.PriceInPounds:F2} @ {latest.DateTimeRecorded:yyyy-MM-dd} (Qty: {latest.QuantitySold})");

                            // show 3 most recent bottoms if exist
                            var bottoms = CS2LiquidityFinder.GetPriceBottoms(gap.priceHistory).OrderByDescending(p => p.DateTimeRecorded).Take(3).ToList();
                            if (bottoms.Any())
                            {
                                sb.AppendLine("• Recent bottoms:");
                                foreach (var b in bottoms)
                                {
                                    sb.AppendLine($"  - £{b.PriceInPounds:F2} @ {b.DateTimeRecorded:yyyy-MM-dd} (Qty: {b.QuantitySold})");
                                }
                            }
                        }
                        else
                        {
                            sb.AppendLine("• No price history available.");
                        }

                        sb.AppendLine($"• Image: {gap.csfloatContainer.ImageURL}");
                        sb.AppendLine($"\n");
                    }

                    pageBuilder.WithDescription(sb.ToString());
                    pages.Add(pageBuilder);
                }

                // Send first page as edit of deferred response
                var firstWebhook = new DiscordWebhookBuilder().AddEmbed(pages[0].Build());
                await ctx.EditResponseAsync(firstWebhook);

                // Send remaining pages as follow-ups so they're easy to read (acts like pagination)
                for (int p = 1; p < pages.Count; p++)
                {
                    await ctx.FollowUpAsync(new DiscordFollowupMessageBuilder().AddEmbed(pages[p].Build()));
                }
            }
            catch (Exception ex)
            {
                parent.ServiceLogError(ex);
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("An error occurred producing the liquidity plan embed."));
            }

        }


        [SlashCommand("GetCS2ArbitrageAnalytics", "Generates and returns the latest analytics for Klives's CS2 Arbitrage Strategy")]
        public async Task GetCS2ArbitrageAnalytics(InteractionContext ctx)
        {
            if (ctx.User.Id != OmniPaths.KlivesDiscordAccountID)
            {
                await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.ChannelMessageWithSource, new DSharpPlus.Entities.DiscordInteractionResponseBuilder().WithContent("Only Klives can use this command.").AsEphemeral());
                return;
            }
            await ctx.CreateResponseAsync(DSharpPlus.InteractionResponseType.DeferredChannelMessageWithSource);
            try
            {
                var cs2Service = (CS2ArbitrageBot.CS2ArbitrageBot)(await parent.GetServicesByType<CS2ArbitrageBot.CS2ArbitrageBot>())[0];
                var scanalytics = cs2Service.scanalytics;
                double currentExpectedReturnCoefficient = cs2Service.CurrentConversionCoefficient;
                CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics.ScannedComparisonAnalytics analytics = scanalytics.BuildAnalytics(currentExpectedReturnCoefficient);

                string report = $@"
        [Arbitrage Analytics Report - Generated at {analytics.AnalyticsGeneratedAt}]
        Earliest Listing Recorded: {analytics.FirstListingDateRecorded}

        **Total Listings Scanned: {analytics.TotalListingsScanned}**

        --- Gain Buckets ---
        Listings with < 0% Gain: {analytics.NumberOfListingsBelow0PercentGain} (Avg Price: £{analytics.MeanPriceOfListingsBelow0PercentGain:F2})
        Listings with 0-5% Gain: {analytics.NumberOfListingsBetween0And5PercentGain} (Avg Price: £{analytics.MeanPriceOfListingsBetween0And5PercentGain:F2})
        Listings with 5-10% Gain: {analytics.NumberOfListingsBetween5And10PercentGain} (Avg Price: £{analytics.MeanPriceOfListingsBetween5And10PercentGain:F2})
        Listings with 10-20% Gain: {analytics.NumberOfListingsBetween10And20PercentGain} (Avg Price: £{analytics.MeanPriceOfListingsBetween10And20PercentGain:F2})
        Listings with > 20% Gain: {analytics.NumberOfListingsAbove20PercentGain} (Avg Price: £{analytics.MeanPriceOfListingsAbove20PercentGain:F2})

        --- Profitability Stats ---
        Listings with Positive Gain: {analytics.CountListingsWithPositiveGain}
        Listings with Negative Gain: {analytics.CountListingsWithNegativeGain}
        **Chance of Positive Gain: {analytics.PercentageChanceOfFindingPositiveGainListing:F2}%**
        Avg Gain of Profitable Listings: {(analytics.MeanGainOfProfitableListings > 0 ? (analytics.MeanGainOfProfitableListings - 1) * 100 : 0):F2}%
        Avg Float (Profitable): {analytics.MeanFloatValueOfProfitableListings:F5}
        Avg Price (Profitable): £{analytics.MeanPriceOfProfitableListings:F2}
        Avg Float (Unprofitable): {analytics.MeanFloatValueOfUnprofitableListings:F5}
        Avg Price (Unprofitable): £{analytics.MeanPriceOfUnprofitableListings:F2}

        --- Expected Returns ---
        Qualifying Opportunities: {analytics.QualifiedOpportunities} (bought {analytics.Purchases} of {analytics.PurchaseAttempts} attempts)
        Compounded Return of All Qualifying Opportunities: {Math.Round(analytics.TotalExpectedProfitPercent, 2)}%
        Steam→CSFloat Conversion Coefficient: {currentExpectedReturnCoefficient:F3}

        --- Top Opportunity ---
        Highest Predicted Gain Found: {Math.Round((analytics.HighestPredictedGainFoundSoFar - 1) * 100, 2)}%
        Item: {analytics.NameOfItemWithHighestPredictedGain}
        ";

                var embed = KliveBotDiscord.MakeSimpleEmbed("CS2 Arbitrage Analytics Report", report, DSharpPlus.Entities.DiscordColor.Green);
                // Edit response with the Embed
                await ctx.EditResponseAsync(new DSharpPlus.Entities.DiscordWebhookBuilder(embed));
            }
            catch (Exception ex)
            {
                // The interaction is already deferred, so the apology edits that reply.
                parent.ServiceLogError(ex);
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("Kinda awkward but an error just occurred so I can't do this, sorry."));
            }
        }
    }
}
   