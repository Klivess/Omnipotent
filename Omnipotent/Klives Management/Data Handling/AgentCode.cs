namespace Omnipotent.Data_Handling
{
    /// <summary>
    /// Marks the code an agent (KliveAgent or a Steward) wrote while it runs inside this process, whatever it calls and
    /// awaits, so that something an agent must never use can refuse it.
    /// <para>
    /// It stops an agent that was talked into something, not one that sets out to get past it: a script runs with the
    /// server's own rights, and there is no hard wall inside one process.
    /// </para>
    /// </summary>
    internal static class AgentCode
    {
        private static readonly AsyncLocal<bool> running = new();

        public static bool Running => running.Value;

        /// <summary>Call it inside the task a script runs in: it holds for that task and everything started from it.</summary>
        public static void Enter() => running.Value = true;

        /// <summary>For a service's own main loop, which isn't the script's work even when a script restarted the service.</summary>
        public static void Leave() => running.Value = false;
    }
}
