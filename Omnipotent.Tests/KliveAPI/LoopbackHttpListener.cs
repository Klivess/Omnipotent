using System.Net;
using System.Net.Sockets;

namespace Omnipotent.Tests.KliveAPI;

/// <summary>Starts an <see cref="HttpListener"/> on a free loopback port. HttpListener cannot pick its own
/// port, so another process can take the probed one before Start; a new port is tried when that happens.</summary>
internal static class LoopbackHttpListener
{
    private const int AccessDenied = 5;

    public static HttpListener Start(out int port) => Start(FreePort, out port);

    internal static HttpListener Start(Func<int> nextPort, out int port)
    {
        for (int attempt = 1; ; attempt++)
        {
            port = nextPort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException ex)
            {
                listener.Close();
                if (ex.ErrorCode == AccessDenied)
                    throw new InvalidOperationException(
                        "http.sys refused a 127.0.0.1 prefix: run the tests elevated or reserve the URL with 'netsh http add urlacl'.", ex);
                if (attempt == 10) throw;
            }
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
