using Omnipotent.Services.OmniTube.Video_Factory;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Xunit;

namespace Omnipotent.Tests.AuditFixes.P100OmniTube
{
    public sealed class FFmpegInstallerTests : IDisposable
    {
        private static readonly byte[] GoodExe = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7)).ToArray();
        private static readonly FFmpegInstaller.Tool Tool =
            new("ffmpeg.exe", "https://example.test/ffmpeg.zip", Convert.ToHexString(SHA256.HashData(GoodExe)).ToLowerInvariant());

        private readonly string dir = Path.Combine(Path.GetTempPath(), "omnitube-ffmpeg-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        [Fact]
        public async Task A_matching_download_is_installed_and_leaves_nothing_else_behind()
        {
            var handler = new StubHandler(Zip("ffmpeg.exe", GoodExe));

            Assert.True(await Install(handler));

            Assert.Equal(GoodExe, File.ReadAllBytes(Path.Combine(dir, "ffmpeg.exe")));
            Assert.Single(Directory.GetFileSystemEntries(dir));
        }

        [Fact]
        public async Task A_replaced_executable_is_refused_and_removed()
        {
            byte[] other = (byte[])GoodExe.Clone();
            other[100] ^= 1;

            var ex = await Assert.ThrowsAsync<InvalidDataException>(() => Install(new StubHandler(Zip("ffmpeg.exe", other))));

            Assert.Contains("SHA-256", ex.Message);
            Assert.Empty(Directory.GetFileSystemEntries(dir));
        }

        [Fact]
        public async Task A_truncated_zip_installs_nothing_and_the_next_start_can_retry()
        {
            byte[] zip = Zip("ffmpeg.exe", GoodExe);
            await Assert.ThrowsAnyAsync<Exception>(() => Install(new StubHandler(zip[..(zip.Length / 2)])));
            Assert.Empty(Directory.GetFileSystemEntries(dir));

            Assert.True(await Install(new StubHandler(zip)));
        }

        [Fact]
        public async Task A_zip_without_the_tool_at_its_root_is_refused()
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Install(new StubHandler(Zip("../ffmpeg.exe", GoodExe))));
            Assert.Empty(Directory.GetFileSystemEntries(dir));
        }

        [Fact]
        public async Task A_failed_request_installs_nothing()
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => Install(new StubHandler(Array.Empty<byte>(), HttpStatusCode.NotFound)));
            Assert.Empty(Directory.GetFileSystemEntries(dir));
        }

        [Fact]
        public async Task An_installed_tool_is_left_alone_without_a_request()
        {
            Directory.CreateDirectory(dir);
            string exe = Path.Combine(dir, "ffmpeg.exe");
            File.WriteAllText(exe, "mine");
            var handler = new StubHandler(Zip("ffmpeg.exe", GoodExe));

            Assert.False(await Install(handler));

            Assert.Equal("mine", File.ReadAllText(exe));
            Assert.Equal(0, handler.Requests);
        }

        private async Task<bool> Install(StubHandler handler)
        {
            using var http = new HttpClient(handler);
            return await FFmpegInstaller.InstallIfMissingAsync(http, dir, Tool);
        }

        private static byte[] Zip(string entryName, byte[] content)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = zip.CreateEntry(entryName).Open())
                entry.Write(content);
            return stream.ToArray();
        }

        private sealed class StubHandler(byte[] body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
        {
            public int Requests { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Requests++;
                return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
            }
        }
    }
}
