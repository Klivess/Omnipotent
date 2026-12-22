using DSharpPlus;
using DSharpPlus.AsyncEvents;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using Humanizer;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveBot_Discord;
using System.Diagnostics;
using System.Drawing;
using System.Collections.Concurrent;

namespace Omnipotent.Services.Notifications
{
    public class NotificationsService : OmniService
    {
        KliveBotDiscord KliveBotDiscord;
        private readonly ConcurrentDictionary<string, PendingTextPrompt> _pendingTextPrompts = new(StringComparer.OrdinalIgnoreCase);

        private sealed class PendingTextPrompt
        {
            public DiscordMessage PromptMessage { get; set; }
            public TaskCompletionSource<string> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public enum PromptType
        {
            TextInput,
            Button,
            Selection
        }

        public NotificationsService()
        {
            name = "Notifications";
            threadAnteriority = ThreadAnteriority.High;
        }

        protected override async void ServiceMain()
        {
            //Acquire KliveBot Discord Service
            var search = ((await GetServicesByType<KliveBotDiscord>()));
            if (search == null)
            {
                await Task.Delay(2000);
                ServiceMain();
            }
            else
            {
                KliveBotDiscord = (KliveBot_Discord.KliveBotDiscord)(search[0]);
            }
        }
        public async Task<string> SendButtonsPromptToKlivesDiscord(string title, string description, Dictionary<string, ButtonStyle> buttonsInfo, TimeSpan timeToAnswer)
        {
            var embedBuilder = KliveBotDiscord.MakeSimpleEmbed($"Notification: {title}",
                description,
                DSharpPlus.Entities.DiscordColor.DarkBlue);

            List<DiscordComponent> components = new();

            // Ids are unique per prompt so a press can only ever reach the prompt that drew the button.
            string promptID = Guid.NewGuid().ToString("N");
            List<string> buttonIDs = new();
            int index = 0;
            foreach (var button in buttonsInfo)
            {
                string id = $"{promptID}-{index++}";
                buttonIDs.Add(id);
                components.Add(new DSharpPlus.Entities.DiscordButtonComponent(button.Value, id, button.Key));
            }
            embedBuilder.AddComponents(components.ToArray());

            var message = await KliveBotDiscord.SendMessageToKlives(embedBuilder);

            TaskCompletionSource<string> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            AsyncEventHandler<DiscordClient, ComponentInteractionCreateEventArgs> onPressed = async (s, e) =>
            {
                int i = buttonIDs.IndexOf(e.Id);
                if (i < 0) return;
                // Record the answer before acknowledging, so a failed acknowledgement cannot lose the press.
                completion.TrySetResult(buttonsInfo.ElementAt(i).Key);
                try
                {
                    DiscordInteractionResponseBuilder builder = new();
                    builder.WithContent($"Submitted! ||option: {buttonsInfo.ElementAt(i).Key}||");
                    await e.Interaction.CreateResponseAsync(InteractionResponseType.ChannelMessageWithSource, builder);
                }
                catch (Exception ex)
                {
                    await ServiceLogError(ex, "Failed to acknowledge a Discord button prompt press", false);
                }
            };

            var client = KliveBotDiscord.Client;
            client.ComponentInteractionCreated += onPressed;
            try
            {
                return await completion.Task.WaitAsync(timeToAnswer);
            }
            catch (TimeoutException)
            {
                await message.RespondAsync("Prompt timed out. KliveBot will make do on its own.");
                throw new TimeoutException("No response to prompt.");
            }
            finally
            {
                client.ComponentInteractionCreated -= onPressed;
            }
        }
        public async Task<string> SendTextPromptToKlivesDiscord(string title, string description, TimeSpan timeToAnswer, string modalTitle = "", string modalPlaceholder = "")
        {
            return await SendTextPromptCore(title, description, timeToAnswer, modalTitle, modalPlaceholder, null);
        }

        public async Task<string> SendTextPromptToKlivesDiscordTracked(string trackingId, string title, string description, TimeSpan timeToAnswer, string modalTitle = "", string modalPlaceholder = "")
        {
            return await SendTextPromptCore(title, description, timeToAnswer, modalTitle, modalPlaceholder, trackingId);
        }

        /// <summary>A tracked text prompt with a JPEG shown in it. If Discord does not take the picture, the prompt
        /// goes out without it and says so; if it takes neither, this throws rather than wait on a prompt nobody sees.</summary>
        public async Task<string> SendTextPromptWithImageToKlivesDiscordTracked(string trackingId, string title, string description, byte[]? imageJpeg, TimeSpan timeToAnswer, string modalTitle = "", string modalPlaceholder = "")
        {
            return await SendTextPromptCore(title, description, timeToAnswer, modalTitle, modalPlaceholder, trackingId, imageJpeg, throwIfNotSent: true);
        }

        public async Task<bool> CancelTrackedTextPrompt(string trackingId, string cancellationMessage)
        {
            if (string.IsNullOrWhiteSpace(trackingId)) return false;

            if (!_pendingTextPrompts.TryRemove(trackingId.Trim(), out var pending)) return false;

            try
            {
                if (pending.PromptMessage != null)
                {
                    await pending.PromptMessage.RespondAsync(string.IsNullOrWhiteSpace(cancellationMessage) ? "Notification cancelled." : cancellationMessage);
                }
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to send tracked prompt cancellation reply");
            }

            pending.Completion.TrySetCanceled();
            return true;
        }

        internal static DiscordMessageBuilder BuildTextPrompt(string title, string description, string buttonID, byte[]? imageJpeg)
        {
            var builder = KliveBotDiscord.MakeSimpleEmbed($"Notification: {title}", description, DSharpPlus.Entities.DiscordColor.DarkBlue);
            if (imageJpeg is { Length: > 0 }) builder.AddFile("screenshot.jpg", new MemoryStream(imageJpeg));
            builder.AddComponents(new DiscordButtonComponent(ButtonStyle.Primary, buttonID, "Input Text"));
            return builder;
        }

        private async Task<string> SendTextPromptCore(string title, string description, TimeSpan timeToAnswer, string modalTitle, string modalPlaceholder, string trackingId, byte[]? imageJpeg = null, bool throwIfNotSent = false)
        {
            string promptID = Guid.NewGuid().ToString("N");
            string buttonID = $"{promptID}-open";
            string modalID = $"{promptID}-input";

            var message = await KliveBotDiscord.SendMessageToKlives(BuildTextPrompt(title, description, buttonID, imageJpeg));
            if (message == null && imageJpeg is { Length: > 0 })
                message = await KliveBotDiscord.SendMessageToKlives(BuildTextPrompt(title, description + "\n\n(The screenshot could not be attached here.)", buttonID, null));
            if (message == null && throwIfNotSent)
                throw new InvalidOperationException("The Discord prompt could not be sent.");

            PendingTextPrompt pending = new PendingTextPrompt { PromptMessage = message };
            string normalizedTrackingId = string.IsNullOrWhiteSpace(trackingId) ? null : trackingId.Trim();

            if (!string.IsNullOrEmpty(normalizedTrackingId))
            {
                _pendingTextPrompts[normalizedTrackingId] = pending;
            }

            AsyncEventHandler<DiscordClient, ComponentInteractionCreateEventArgs> onOpen = async (s, e) =>
            {
                if (e.Id == buttonID)
                {
                    DiscordInteractionResponseBuilder modal = new DiscordInteractionResponseBuilder();
                    modal.CustomId = modalID;
                    modal.AddComponents(new TextInputComponent("Your input", modalID, modalPlaceholder));
                    modal.Title = modalTitle;
                    await e.Interaction.CreateResponseAsync(InteractionResponseType.Modal, modal);
                }
            };

            AsyncEventHandler<DiscordClient, ModalSubmitEventArgs> onSubmitted = async (s, e) =>
            {
                if (e.Values.TryGetValue(modalID, out string submitted))
                {
                    // Record the answer before acknowledging, so a failed acknowledgement cannot lose the reply.
                    pending.Completion.TrySetResult(submitted);
                    try
                    {
                        DiscordInteractionResponseBuilder builder = new();
                        builder.WithContent($"Submitted!");
                        await e.Interaction.CreateResponseAsync(InteractionResponseType.ChannelMessageWithSource, builder);
                    }
                    catch (Exception ex)
                    {
                        await ServiceLogError(ex, "Failed to acknowledge a Discord text prompt reply", false);
                    }
                }
            };

            var client = KliveBotDiscord.Client;
            client.ComponentInteractionCreated += onOpen;
            client.ModalSubmitted += onSubmitted;

            try
            {
                return await pending.Completion.Task.WaitAsync(timeToAnswer);
            }
            catch (TimeoutException)
            {
                await message.RespondAsync("Prompt timed out. KliveBot will make do on its own.");
                throw;
            }
            finally
            {
                client.ComponentInteractionCreated -= onOpen;
                client.ModalSubmitted -= onSubmitted;
                if (!string.IsNullOrEmpty(normalizedTrackingId))
                {
                    _pendingTextPrompts.TryRemove(normalizedTrackingId, out _);
                }
            }
        }

    }
}
