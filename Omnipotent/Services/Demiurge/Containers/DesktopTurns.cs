using System.Collections.Concurrent;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// Who is using a computer: the agent whose action holds its gate, and Klives while he controls it. Klives comes
    /// first. An agent's wait ends when he starts, its typing stops shortly after, and an action that only looks does
    /// not hold him up at all.
    /// </summary>
    internal static class DesktopTurns
    {
        /// <summary>How long an agent may go on typing once Klives is waiting.</summary>
        internal static readonly TimeSpan TypingMayGoOn = TimeSpan.FromSeconds(2);

        private static readonly ConcurrentDictionary<string, AgentTurn> agents = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, int> klives = new(StringComparer.Ordinal);

        /// <summary>One agent action that holds the computer's gate.</summary>
        internal sealed class AgentTurn : IDisposable
        {
            private readonly string containerID, tool;
            private readonly CancellationTokenSource stop = new();

            internal AgentTurn(string containerID, string tool)
            {
                (this.containerID, this.tool) = (containerID, tool);
                agents[containerID] = this;
            }

            /// <summary>Ends this action early because Klives wants the computer.</summary>
            internal CancellationToken Stop => stop.Token;

            /// <summary>It sends no pointer or keyboard input, so Klives' own cannot get mixed up with it.</summary>
            internal bool OnlyLooks => tool is "computer_wait" or "computer_screenshot" or "computer_find_text" or "computer_read_screen"
                or "computer_navigate" or "computer_open_browser" or "computer_clipboard_get";

            internal void Asked(TimeSpan waited)
            {
                if (tool != "computer_wait" && (tool != "computer_type" || waited < TypingMayGoOn)) return;
                try { stop.Cancel(); } catch (ObjectDisposedException) { }
            }

            public void Dispose()
            {
                agents.TryRemove(new KeyValuePair<string, AgentTurn>(containerID, this));
                stop.Dispose();
            }
        }

        internal static AgentTurn Begin(string containerID, string tool) => new(containerID, tool);

        /// <summary>Klives has waited this long for the computer. May be called again and again.</summary>
        internal static void Ask(string containerID, TimeSpan waited)
        {
            if (agents.TryGetValue(containerID, out var turn)) turn.Asked(waited);
        }

        /// <summary>The gate is held by an agent's action that only looks. False when anything else holds it, a restart for one.</summary>
        internal static bool AgentOnlyLooks(string containerID) => agents.TryGetValue(containerID, out var turn) && turn.OnlyLooks;

        internal static void KlivesTakes(string containerID) => klives.AddOrUpdate(containerID, 1, (_, n) => n + 1);

        internal static void KlivesLeaves(string containerID)
        {
            if (klives.AddOrUpdate(containerID, 0, (_, n) => n - 1) <= 0) klives.TryRemove(new KeyValuePair<string, int>(containerID, 0));
        }

        /// <summary>Klives is moving, clicking or typing on this computer, or did a few seconds ago.</summary>
        internal static bool KlivesControls(string containerID) => klives.TryGetValue(containerID, out int sessions) && sessions > 0;
    }
}
