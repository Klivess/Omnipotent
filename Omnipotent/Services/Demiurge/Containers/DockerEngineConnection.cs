using System.Net;
using System.Runtime.InteropServices;
using Docker.DotNet;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>What one look at the Docker engine showed. The four are not equally bad: only an engine
    /// that is gone or keeps failing needs repair, and a busy one must be left alone.</summary>
    public enum DockerEngineState
    {
        Answering,
        /// <summary>Its pipe is there, but no answer came in time. Usually a loaded host.</summary>
        Busy,
        /// <summary>Something answers in its place with errors, or drops the connection.</summary>
        Failing,
        /// <summary>Nothing is listening: Docker is not running.</summary>
        Absent,
    }

    /// <param name="Problem">Null when the engine answered, else one plain sentence.</param>
    public sealed record DockerEngineProbe(DockerEngineState State, string? Problem)
    {
        public static readonly DockerEngineProbe Up = new(DockerEngineState.Answering, null);
        public bool Ok => State == DockerEngineState.Answering;
    }

    /// <summary>The engine is not running at all, known without waiting for a connection.</summary>
    public sealed class DockerEngineAbsentException(string message) : IOException(message);

    /// <summary>
    /// The one place Docker clients are made. Docker.DotNet gives a named pipe 100 ms to accept a
    /// connection. The engine accepts one connection at a time, so on a loaded host several calls at
    /// once failed with "The operation has timed out." although the engine was fine; that reading was
    /// taken as proof the engine was dead, and recovery then killed it with every running computer.
    /// </summary>
    public static class DockerEngineConnection
    {
        /// <summary>How long a call may wait for the engine to accept it.</summary>
        public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

        public static DockerClient CreateClient(string dockerUri, TimeSpan? callTimeout = null) =>
            new DockerClientConfiguration(new Uri(dockerUri),
                defaultTimeout: callTimeout ?? TimeSpan.FromSeconds(100),
                namedPipeConnectTimeout: ConnectTimeout).CreateClient();

        /// <summary>False only when the endpoint is a pipe on this computer and nothing listens on it.</summary>
        public static bool IsListening(string dockerUri)
        {
            if (!OperatingSystem.IsWindows()) return true;
            if (!Uri.TryCreate(dockerUri, UriKind.Absolute, out var uri) || uri.Scheme != "npipe"
                || uri.Host is not ("." or "localhost") || !uri.AbsolutePath.StartsWith("/pipe/", StringComparison.Ordinal)) return true;
            // Asks about the pipe without taking a connection from it.
            if (WaitNamedPipe(@"\\.\pipe\" + uri.AbsolutePath["/pipe/".Length..].Replace('/', '\\'), 1)) return true;
            return Marshal.GetLastWin32Error() != ErrorFileNotFound;
        }

        /// <summary>Throws at once when the engine is not running, instead of letting the call wait out
        /// <see cref="ConnectTimeout"/>.</summary>
        internal static void ThrowIfAbsent(string dockerUri)
        {
            if (!IsListening(dockerUri)) throw new DockerEngineAbsentException("Docker is not running on this computer.");
        }

        /// <summary>Sorts a failed call into what it says about the engine.</summary>
        internal static DockerEngineState Classify(Exception error)
        {
            for (Exception? e = error; e != null; e = e.InnerException)
            {
                switch (e)
                {
                    case DockerEngineAbsentException or FileNotFoundException: return DockerEngineState.Absent;
                    case TimeoutException or OperationCanceledException or ContainerDaemonTimeoutException: return DockerEngineState.Busy;
                    // "Too many requests" and "try again" answers come from an engine that works.
                    case DockerApiException { StatusCode: HttpStatusCode.TooManyRequests }: return DockerEngineState.Busy;
                }
            }
            return DockerEngineState.Failing;
        }

        private const int ErrorFileNotFound = 2;

        [DllImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WaitNamedPipe(string name, uint timeoutMs);
    }
}
