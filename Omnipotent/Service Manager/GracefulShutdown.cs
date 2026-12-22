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
        /// are done, and waits up to <paramref name="timeout"/> in all. Returns the names of the services
        /// that had not finished stopping when the time ran out.
        /// </summary>
        public static async Task<List<string>> StopAllAsync(IEnumerable<OmniService> services, TimeSpan timeout, Func<OmniService, bool>? last = null)
        {
            var targets = services.ToArray();
            var deadline = Task.Delay(timeout);
            var stops = new List<(OmniService Service, Task Stop)>();
            foreach (var group in new[] { targets.Where(s => last?.Invoke(s) != true), targets.Where(s => last?.Invoke(s) == true) })
            {
                stops.AddRange(group.ToArray().Select(s => (s, Task.Run(async () =>
                {
                    try { await s.TerminateService(); } catch { }
                }))));
                // Out of time, the later group is still told to stop: it may finish before the process is ended.
                await Task.WhenAny(Task.WhenAll(stops.Select(t => t.Stop)), deadline);
            }
            return stops.Where(t => !t.Stop.IsCompleted).Select(t => t.Service.GetName()).ToList();
        }
    }
}
