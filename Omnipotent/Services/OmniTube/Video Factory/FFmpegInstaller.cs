using System.IO.Compression;
using System.Security.Cryptography;

namespace Omnipotent.Services.OmniTube.Video_Factory
{
    /// <summary>
    /// Fetches ffmpeg.exe and ffprobe.exe when they are missing. Each executable's SHA-256 is pinned, because the
    /// zips come from a third-party release and the result runs inside this (administrator) process. A tool only
    /// gets its real name once it is complete and matches, so nothing ever finds a partial or replaced one.
    /// </summary>
    internal static class FFmpegInstaller
    {
        internal sealed record Tool(string ExeName, string ZipUrl, string ExeSha256);

        private const string ReleaseUrl = "https://github.com/ffbinaries/ffbinaries-prebuilt/releases/download/v6.1/";

        // To move to another version, change the URL and the hash of the executable inside the zip together.
        internal static readonly Tool FFmpeg = new("ffmpeg.exe", ReleaseUrl + "ffmpeg-6.1-win-64.zip",
            "ba242553f0ff60ad788069d5d376c1b4f7a2f3a3566416e0ed950ca7920da5fa");
        internal static readonly Tool FFprobe = new("ffprobe.exe", ReleaseUrl + "ffprobe-6.1-win-64.zip",
            "ae5db42a4b7d7fa719a325082e447adb5df674a69935117eb9dff2292a1f23ec");

        /// <summary>Returns false when the tool was already there. Throws, installing nothing, when it can't be fetched or doesn't match.</summary>
        internal static async Task<bool> InstallIfMissingAsync(HttpClient http, string directory, Tool tool, CancellationToken ct = default)
        {
            string exePath = Path.Combine(directory, tool.ExeName);
            if (File.Exists(exePath)) return false;

            Directory.CreateDirectory(directory);
            string zipPath = exePath + ".zip.download";
            string unverifiedPath = exePath + ".unverified";
            try
            {
                using (var response = await http.GetAsync(tool.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    response.EnsureSuccessStatusCode();
                    await using var file = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    await response.Content.CopyToAsync(file, ct);
                }

                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    var entry = zip.GetEntry(tool.ExeName)
                        ?? throw new InvalidDataException($"{tool.ZipUrl} does not contain {tool.ExeName}.");
                    entry.ExtractToFile(unverifiedPath, overwrite: true);
                }

                string actual;
                await using (var file = File.OpenRead(unverifiedPath))
                    actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
                if (!actual.Equals(tool.ExeSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"{tool.ExeName} from {tool.ZipUrl} has SHA-256 {actual.ToLowerInvariant()}, expected {tool.ExeSha256}. It was not installed.");

                File.Move(unverifiedPath, exePath);
                return true;
            }
            finally
            {
                try { File.Delete(zipPath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                try { File.Delete(unverifiedPath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
