namespace Omnipotent.Service_Manager
{
    /// <summary>
    /// Stops every service the way a single quit does (TerminateService, so each service's
    /// ServiceQuitRequest flushes run) before the process is ended from outside.
    /// </summary>
    public static class GracefulShutdown
    {
        /// <summary>
        /// Terminates the services side by side, those matching <paramref name="last"/> once the others
        /// are done, and waits up to <paramref name="timeout"/> in all. Part of that time is kept for the
        /// last group: it starts then even if another service is still stopping. Returns the names of the
        /// services that had not finished stopping when the time ran out.
        /// </summary>
        public static async Task<List<string>> StopAllAsync(IEnumerable<OmniService> services, TimeSpan timeout, Func<OmniService, bool>? last = null)
        {
            var groups = services.ToLookup(s => last?.Invoke(s) == true);
            var deadline = Task.Delay(timeout);
            var stops = groups[false].Select(StopAsync).ToList();
            if (groups[true].Any())
            {
                TimeSpan kept = timeout * 0.3 < MostKeptForLast ? timeout * 0.3 : MostKeptForLast;
                await Task.WhenAny(Task.WhenAll(stops.Select(t => t.Stop)), Task.Delay(timeout - kept));
                stops.AddRange(groups[true].Select(StopAsync));
            }
            await Task.WhenAny(Task.WhenAll(stops.Select(t => t.Stop)), deadline);
            return stops.Where(t => !t.Stop.IsCompleted).Select(t => t.Service.GetName()).ToList();
        }

        private static readonly TimeSpan MostKeptForLast = TimeSpan.FromSeconds(10);

        // On a thread of its own: quit handlers block, and thirty of them at once would leave the pool
        // none for the saves they wait for, nor for starting the last group.
        private static (OmniService Service, Task Stop) StopAsync(OmniService service) => (service, Task.Factory.StartNew(async () =>
        {
            try { await service.TerminateService(); } catch { }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap());
    }
}
