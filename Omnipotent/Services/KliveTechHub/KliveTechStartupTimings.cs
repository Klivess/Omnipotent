using System.Diagnostics;
using System.Globalization;

namespace Omnipotent.Services.KliveTechHub
{
    /// <summary>
    /// How long each step of the service's start took, for its log. On 25 Dec 2026 a hub's address appeared
    /// about 7 minutes after the server did, and nothing recorded which step it had waited for.
    /// </summary>
    internal sealed class KliveTechStartupTimings
    {
        private readonly Stopwatch total = Stopwatch.StartNew();
        private readonly List<string> steps = new();

        /// <summary>Runs a step and records its time, also when it fails. Steps may run side by side.</summary>
        internal async Task TimeAsync(string step, Func<Task> work)
        {
            Stopwatch timer = Stopwatch.StartNew();
            try
            {
                await work();
            }
            finally
            {
                lock (steps)
                {
                    steps.Add($"{step} {Seconds(timer.Elapsed)}");
                }
            }
        }

        internal string Describe()
        {
            lock (steps)
            {
                return $"{Seconds(total.Elapsed)} so far ({string.Join(", ", steps)})";
            }
        }

        internal static string Seconds(TimeSpan time) =>
            time.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
    }
}
