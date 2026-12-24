using System.Collections.Concurrent;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>What a computer's screen showed, and when.</summary>
    public sealed record ScreenPicture(byte[] Jpeg, DateTime TakenAt);

    /// <summary>
    /// The last picture of every computer, so whoever opens one sees its screen at once and not after the
    /// first live picture has been fetched. They are also kept on disk: a computer that sleeps, or a restart
    /// of Omnipotent, still leaves something to show.
    /// </summary>
    internal sealed class LastPictures(string? directory, Action<string> log)
    {
        private readonly ConcurrentDictionary<string, ScreenPicture> pictures = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, DateTime> saved = new(StringComparer.Ordinal);

        public void Keep(string containerID, byte[] jpeg)
        {
            if (jpeg is { Length: > 0 }) pictures[containerID] = new ScreenPicture(jpeg, DateTime.UtcNow);
        }

        public ScreenPicture? Of(string containerID)
        {
            if (pictures.TryGetValue(containerID, out var picture)) return picture;
            if (PathOf(containerID) is not { } path) return null;
            try
            {
                if (!File.Exists(path)) return null;
                var stored = new ScreenPicture(File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path));
                if (stored.Jpeg.Length == 0) return null;
                saved[containerID] = stored.TakenAt;
                return pictures.GetOrAdd(containerID, stored); // a newer one taken meanwhile wins
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"The last picture of computer {Short(containerID)} could not be read: {ex.Message}");
                return null;
            }
        }

        /// <summary>Writes what changed, and drops the pictures of computers that no longer exist.</summary>
        public void Save(IReadOnlyCollection<string> existing)
        {
            foreach (string gone in pictures.Keys.Where(id => !existing.Contains(id)).ToList())
            {
                pictures.TryRemove(gone, out _);
                saved.TryRemove(gone, out _);
            }
            if (directory == null) return;
            try
            {
                Directory.CreateDirectory(directory);
                foreach (string file in Directory.EnumerateFiles(directory, "*.jpg"))
                    if (!existing.Contains(Path.GetFileNameWithoutExtension(file))) File.Delete(file);
                foreach (var (id, picture) in pictures)
                {
                    if (saved.TryGetValue(id, out var at) && at == picture.TakenAt || PathOf(id) is not { } path) continue;
                    File.WriteAllBytes(path + ".tmp", picture.Jpeg);
                    File.SetLastWriteTimeUtc(path + ".tmp", picture.TakenAt);
                    File.Move(path + ".tmp", path, overwrite: true);
                    saved[id] = picture.TakenAt;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"The last pictures of the computers could not be saved: {ex.Message}");
            }
        }

        /// <summary>Null for anything that is not a Docker ID: the name becomes a file name.</summary>
        private string? PathOf(string containerID) =>
            directory != null && containerID.Length is > 0 and <= 128 && containerID.All(char.IsAsciiLetterOrDigit)
                ? Path.Combine(directory, containerID + ".jpg") : null;

        private static string Short(string id) => id.Length > 12 ? id[..12] : id;
    }

    /// <summary>Where a viewer of one computer gets its pictures.</summary>
    internal interface IScreenSource
    {
        /// <summary>What the screen showed last, or null when no picture was ever taken.</summary>
        ScreenPicture? Last { get; }
        ScreenState State { get; }
        /// <summary>A VNC connection is open already, so a picture over it is a moment away.</summary>
        bool VncConnected { get; }
        /// <summary>The next picture over VNC. Viewers share one attempt, which goes on when one of them leaves.</summary>
        Task<(byte[] Bgra, int Width, int Height, long Version)> OverVncAsync();
        /// <summary>A picture taken by the control program inside the computer, or null when it cannot.</summary>
        Task<byte[]?> FromInsideAsync(int quality, int maxWidth, CancellationToken ct);
        void Keep(byte[] jpeg);
    }

    internal enum ScreenState { Awake, Asleep, Gone }

    /// <summary>One computer's screen as the desktop manager knows it. Looks the computer up each time:
    /// Docker may give it other ports when it wakes.</summary>
    internal sealed class ComputerScreen(string containerID, ContainerRegistry registry, LastPictures pictures,
        Func<DesktopContainerRecord, VncTransport> transportOf, Func<string, VncTransport?> openTransportOf,
        Func<string, ComputerDaemonClient> daemonOf) : IScreenSource
    {
        /// <summary>Covers waiting for the agent's own capture, the handshake and the first full picture.</summary>
        private static readonly TimeSpan VncLimit = TimeSpan.FromSeconds(30);
        private readonly object gate = new();
        private Task<(byte[] Bgra, int Width, int Height, long Version)>? looking;

        private DesktopContainerRecord? Record => registry.All().LastOrDefault(r => r.ContainerID == containerID && !r.Lost);

        public ScreenPicture? Last => pictures.Of(containerID);
        public ScreenState State => Record is not { } record ? ScreenState.Gone : record.Suspended ? ScreenState.Asleep : ScreenState.Awake;
        public bool VncConnected => openTransportOf(containerID) is { Connected: true };
        public void Keep(byte[] jpeg) => pictures.Keep(containerID, jpeg);

        public Task<(byte[] Bgra, int Width, int Height, long Version)> OverVncAsync()
        {
            lock (gate)
            {
                if (looking is { IsCompleted: false }) return looking;
                looking = LookAsync();
                _ = looking.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // every viewer may have left
                return looking;
            }
        }

        private async Task<(byte[] Bgra, int Width, int Height, long Version)> LookAsync()
        {
            var record = Record is { Suspended: false } awake ? awake : throw new InvalidOperationException("The computer is not running.");
            using var limit = new CancellationTokenSource(VncLimit);
            return await transportOf(record).CaptureFrameWithVersionAsync(limit.Token).ConfigureAwait(false);
        }

        public async Task<byte[]?> FromInsideAsync(int quality, int maxWidth, CancellationToken ct)
        {
            var daemon = daemonOf(containerID);
            // Asked anew, which takes a few milliseconds: while a computer wakes, its first missed answer
            // would otherwise keep everyone away from its control program for 20 seconds.
            if (await daemon.HealthAsync(ct, fresh: true) == null) return null;
            return await daemon.CaptureJpegAsync(quality, maxWidth, ct) is { Jpeg.Length: > 0 } shot ? shot.Jpeg : null;
        }
    }
}
