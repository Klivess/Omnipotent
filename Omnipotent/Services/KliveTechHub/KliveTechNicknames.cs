using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveTechHub
{
    // Nicknames: what Klives calls a gadget, in place of the name its firmware reports. They are kept
    // on this server in the gadget's remembered file, so they survive restarts, reflashing and a move
    // from Bluetooth to a relay hub, and are forgotten with the gadget.
    public sealed partial class KliveTechHub
    {
        internal const int MaximumNicknameLength = 48;

        /// <summary>A gadget's names after a change. <c>name</c> is the one to show.</summary>
        public sealed record GadgetNames(string gadgetID, string name, string deviceName, string nickname);

        private static string ShownName(string? nickname, string deviceName) =>
            string.IsNullOrEmpty(nickname) ? deviceName : nickname;

        /// <summary>What to call a relay hub: its gadget's nickname, or the name it said hello with.</summary>
        private string RelayHubName(RelayHubConnection connection) =>
            RelayHubName(connection.HubId, connection.HubName);

        private string RelayHubName(string hubId, string reportedName) =>
            gadgetsByAddress.TryGetValue(hubId, out KliveTechGadget? hub) && hub.nickname.Length > 0
                ? hub.nickname
                : reportedName;

        /// <summary>Call with <see cref="gadgetRegistrationLock"/> held, as the gadget is registered.</summary>
        private void RestoreNickname(string address, KliveTechGadget gadget)
        {
            if (rememberedDevices.TryGetValue(address, out RememberedGadget? remembered))
            {
                gadget.nickname = remembered.nickname ?? string.Empty;
            }
        }

        /// <summary>
        /// Gives a remembered or connected gadget a nickname; an empty one removes it. The gadget need
        /// not be online, and is not told.
        /// </summary>
        internal async Task<GadgetNames> SetNicknameAsync(string? gadgetId, string? nickname, string by)
        {
            string wanted = CleanNickname(nickname);
            GadgetNames names;
            string before;
            KliveTechGadget? live;
            Task saved;
            lock (gadgetRegistrationLock)
            {
                if (!TryFindKnownGadget(gadgetId, out string address, out RememberedGadget? remembered, out live))
                {
                    throw new KeyNotFoundException("No remembered gadget has that ID.");
                }
                if (remembered == null && live?.isOnline != true)
                {
                    // It is being forgotten: out of memory, its files not deleted yet. Saving it now
                    // would bring it back.
                    throw new KeyNotFoundException("That gadget has been forgotten.");
                }
                if (wanted.Length > 0 && IsNameOfAnotherGadget(wanted, address))
                {
                    // An action can be sent by name, so two gadgets must not answer to one.
                    throw new InvalidOperationException($"Another gadget is already called {wanted}.");
                }

                before = live?.name ?? remembered!.name;
                if (live != null) live.nickname = wanted;
                if (remembered != null) remembered.nickname = wanted;
                string deviceName = live?.deviceName ?? remembered!.deviceName;
                names = new GadgetNames(
                    live?.gadgetID ?? remembered!.gadgetID,
                    ShownName(wanted, deviceName),
                    deviceName,
                    wanted);
                saved = live != null
                    ? RememberKliveTechDevice(live)
                    : StoreRememberedAsync(address, remembered!);
            }

            if (before != names.name)
            {
                RecordHubEvent("renamed", "info", $"{before} is now called {names.name}.", live, by);
            }
            await saved;
            return names;
        }

        private bool IsNameOfAnotherGadget(string name, string address)
        {
            bool Matches(string candidate) => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase);
            return gadgetsByAddress.Any(pair =>
                    NormalizeAddress(pair.Key) != address &&
                    (Matches(pair.Value.name) || Matches(pair.Value.deviceName))) ||
                rememberedDevices.Any(pair =>
                    NormalizeAddress(pair.Key) != address &&
                    (Matches(pair.Value.name) || Matches(pair.Value.deviceName)));
        }

        internal static string CleanNickname(string? nickname)
        {
            // One line of plain text: it goes into log lines and Discord messages.
            string clean = Regex.Replace(nickname ?? string.Empty, @"[\s\p{Cc}]+", " ").Trim();
            if (clean.Length > MaximumNicknameLength)
            {
                throw new InvalidDataException($"A nickname can be at most {MaximumNicknameLength} characters.");
            }
            return clean;
        }
    }
}
