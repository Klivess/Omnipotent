namespace Omnipotent.Tests.AuditFixes.P103;

/// <summary>HTTP clients that never reach the network, so a test cannot download a model or wait on a slow host.</summary>
internal static class OfflineHttp
{
    /// <summary>Every request fails at once, as on a machine with no connection.</summary>
    internal static HttpClient Refused() => new(new Handler(stall: false));

    /// <summary>Every request hangs until it is cancelled, as a download over a stuck connection does.</summary>
    internal static HttpClient Stalled() => new(new Handler(stall: true)) { Timeout = Timeout.InfiniteTimeSpan };

    private sealed class Handler(bool stall) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (stall) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new HttpRequestException($"No network in this test ({request.RequestUri}).");
        }
    }
}
