namespace Omnipotent.Services.KliveAPI.Telemetry
{
    /// <summary>
    /// The request count and latency of a <see cref="TelemetryBucket"/> alone, for views that print
    /// nothing else. A merged bucket also fills a histogram per stage and one for sizes.
    /// </summary>
    public sealed class LatencyTotal
    {
        public long Count;
        public readonly LogHistogram Latency = new();

        public void Merge(TelemetryBucket o) => Add(o.Count, o.Latency);
        public void Merge(LatencyTotal o) => Add(o.Count, o.Latency);

        private void Add(long count, LogHistogram latency)
        {
            Count += count;
            Latency.Merge(latency);
        }
    }
}
