using Omnipotent.Services.KliveTechHub;
using System.IO.Compression;
using System.Net;
using System.Text;
using HubService = Omnipotent.Services.KliveTechHub.KliveTechHub;

namespace Omnipotent.Tests.KliveTechHub
{
    public sealed class KliveTechToolchainTests : IDisposable
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(), "klivetech-toolchain-test-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        private sealed class Downloads(Func<string, byte[]?> answer) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                byte[]? content = answer(request.RequestUri!.ToString());
                return Task.FromResult(content == null
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
            }
        }

        private static byte[] LibraryZip(string version, string commit)
        {
            using MemoryStream memory = new();
            using (ZipArchive archive = new(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                archive.Comment = commit;
                using StreamWriter writer = new(archive.CreateEntry("KliveTech-Ecosystem-master/library.properties").Open());
                writer.Write($"name=KliveTech Ecosystem\nversion={version}\n");
            }
            return memory.ToArray();
        }

        private KliveTechToolchain Create(
            Func<string, byte[]?>? downloads = null,
            KliveTechToolchain.CommandRunner? runner = null) =>
            new(root, null, CancellationToken.None, new Downloads(downloads ?? (_ => null)), runner);

        private void PretendCliIsPresent(KliveTechToolchain toolchain)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(toolchain.ExecutablePath)!);
            File.WriteAllText(toolchain.ExecutablePath, "stand-in");
        }

        [Fact]
        public async Task Install_RunsOnceForEveryoneAndRemembersItIsDone()
        {
            List<string> commands = new();
            TaskCompletionSource hold = new();
            KliveTechToolchain toolchain = Create(runner: async (_, arguments, _, _) =>
            {
                lock (commands) commands.Add(string.Join(' ', arguments.Skip(3)));
                await hold.Task;
                return new(0, "");
            });
            PretendCliIsPresent(toolchain);

            Task first = toolchain.EnsureInstalledAsync(CancellationToken.None);
            using CancellationTokenSource cancelledBuild = new();
            Task second = toolchain.EnsureInstalledAsync(cancelledBuild.Token);
            cancelledBuild.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
            Assert.True(toolchain.Installing);
            HubService.ToolchainStatus during = HubService.DescribeManagedToolchain(toolchain);
            Assert.True(during.installing);
            Assert.False(during.found);

            hold.SetResult();
            await first;
            Assert.True(toolchain.Installed);
            Assert.True(HubService.DescribeManagedToolchain(toolchain).found);
            Assert.Single(commands, command => command == $"core install esp32:esp32@{KliveTechToolchain.Esp32CoreVersion}");
            int ran = commands.Count;
            await toolchain.EnsureInstalledAsync(CancellationToken.None);
            Assert.Equal(ran, commands.Count);
        }

        [Fact]
        public async Task FailedInstall_SaysWhichPartAndCanBeTriedAgain()
        {
            bool fail = true;
            KliveTechToolchain toolchain = Create(runner: (_, arguments, _, _) => Task.FromResult(
                fail && arguments.Contains("esp32:esp32@" + KliveTechToolchain.Esp32CoreVersion)
                    ? new KliveTechToolchain.CommandResult(1, "Error: no space left on device")
                    : new KliveTechToolchain.CommandResult(0, "")));
            PretendCliIsPresent(toolchain);

            await Assert.ThrowsAsync<InvalidOperationException>(() => toolchain.EnsureInstalledAsync(CancellationToken.None));
            HubService.ToolchainStatus status = HubService.DescribeManagedToolchain(toolchain);
            Assert.False(status.found);
            Assert.Contains("ESP32 board package", status.error);
            Assert.Contains("no space left", status.error);
            // A page that is only looking does not start it again straight away; a build does.
            toolchain.InstallInBackground();
            Assert.False(toolchain.Installing);
            fail = false;
            await toolchain.EnsureInstalledAsync(CancellationToken.None);
            Assert.True(toolchain.Installed);
        }

        [Fact]
        public async Task Compiler_IsRefusedWhenItIsNotTheExpectedFile()
        {
            KliveTechToolchain toolchain = Create(_ => new byte[] { 1, 2, 3 }, (_, _, _, _) =>
                throw new InvalidOperationException("nothing may run"));
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => toolchain.EnsureInstalledAsync(CancellationToken.None));
            Assert.Contains("SHA-256", error.Message);
            Assert.False(File.Exists(toolchain.ExecutablePath));
        }

        [Fact]
        public async Task Library_FollowsGitHubAndFallsBackToTheLastCopy()
        {
            byte[]? answer = LibraryZip("2.3.0", new string('a', 40));
            KliveTechToolchain toolchain = Create(_ => answer);
            KliveTechToolchain.LibraryCopy first = await toolchain.GetLibraryAsync(CancellationToken.None);
            Assert.True(File.Exists(Path.Combine(first.Path, "library.properties")));
            Assert.Contains("2.3.0", first.Description);

            answer = LibraryZip("2.4.0", new string('b', 40));
            KliveTechToolchain.LibraryCopy second = await toolchain.GetLibraryAsync(CancellationToken.None);
            Assert.NotEqual(first.Path, second.Path);
            Assert.True(Directory.Exists(first.Path));

            answer = null;
            KliveTechToolchain.LibraryCopy offline = await toolchain.GetLibraryAsync(CancellationToken.None);
            Assert.Equal(second.Path, offline.Path);
            Assert.Contains("out of date", offline.Description);
        }

        /// <summary>
        /// Downloads several GB, so it only runs when KLIVETECH_TOOLCHAIN_TEST_ROOT names a folder to
        /// install into. KLIVETECH_TOOLCHAIN_TEST_SKETCH is then compiled with the result.
        /// </summary>
        [Fact]
        public async Task RealInstall_WhenAskedFor()
        {
            string? folder = Environment.GetEnvironmentVariable("KLIVETECH_TOOLCHAIN_TEST_ROOT");
            if (string.IsNullOrWhiteSpace(folder)) return;
            string logFile = Path.Combine(folder, "test.log");
            Directory.CreateDirectory(folder);
            void Log(string message) => File.AppendAllText(logFile, $"{DateTime.Now:HH:mm:ss} {message}\n");
            KliveTechToolchain toolchain = new(folder, Log, CancellationToken.None);
            await toolchain.EnsureInstalledAsync(CancellationToken.None);
            Assert.True(toolchain.Installed);
            KliveTechToolchain.LibraryCopy library = await toolchain.GetLibraryAsync(CancellationToken.None);
            Log(library.Description);
        }
    }

    public sealed class KliveTechFirmwareUploadTests : IDisposable
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(), "klivetech-upload-test-" + Guid.NewGuid().ToString("N"));
        private string Inbox => Path.Combine(root, "inbox");

        public void Dispose()
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        private static HubService.FirmwareUpload Upload(string project, bool replace, params (string Path, string Text)[] files) => new()
        {
            project = project,
            replace = replace,
            files = files.Select(file => new HubService.FirmwareUploadFile
            {
                path = file.Path,
                data = Convert.ToBase64String(Encoding.UTF8.GetBytes(file.Text))
            }).ToList()
        };

        private void Store(HubService.FirmwareUpload upload, bool building = false) =>
            HubService.StoreFirmwareUpload(upload, Inbox, Path.Combine(root, "uploads"), _ => building);

        [Fact]
        public void Upload_StoresTheFolderAndLeavesNothingBehind()
        {
            Store(Upload("Lamp", false, ("Lamp.ino", "one"), ("src/a.h", "two")));
            Assert.Equal("one", File.ReadAllText(Path.Combine(Inbox, "Lamp", "Lamp.ino")));
            Assert.Equal("two", File.ReadAllText(Path.Combine(Inbox, "Lamp", "src", "a.h")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root, "uploads")));
        }

        [Fact]
        public void Upload_ReplacesOnlyWhenAsked()
        {
            Store(Upload("Lamp", false, ("Lamp.ino", "one"), ("old.h", "old")));
            HubService.FirmwareUploadConflictException conflict = Assert.Throws<HubService.FirmwareUploadConflictException>(
                () => Store(Upload("Lamp", false, ("Lamp.ino", "two"))));
            Assert.True(conflict.Exists);
            Assert.Equal("one", File.ReadAllText(Path.Combine(Inbox, "Lamp", "Lamp.ino")));

            Store(Upload("Lamp", true, ("Lamp.ino", "two")));
            Assert.Equal("two", File.ReadAllText(Path.Combine(Inbox, "Lamp", "Lamp.ino")));
            Assert.False(File.Exists(Path.Combine(Inbox, "Lamp", "old.h")));
        }

        [Fact]
        public void Upload_LeavesTheOldProjectAloneWhenTheNewOneIsUnusableOrInUse()
        {
            Store(Upload("Lamp", false, ("Lamp.ino", "one")));
            Assert.Throws<InvalidDataException>(() => Store(Upload("Lamp", true, ("Other.ino", "two"))));
            Assert.False(Assert.Throws<HubService.FirmwareUploadConflictException>(
                () => Store(Upload("Lamp", true, ("Lamp.ino", "two")), building: true)).Exists);
            Assert.Equal("one", File.ReadAllText(Path.Combine(Inbox, "Lamp", "Lamp.ino")));
        }

        [Theory]
        [InlineData("../outside.h")]
        [InlineData("src/../../outside.h")]
        [InlineData("/outside.h")]
        [InlineData("C:/outside.h")]
        [InlineData("src\\outside.h")]
        [InlineData("Lamp.ino:stream")]
        [InlineData("NUL")]
        [InlineData("src/com1.h")]
        [InlineData("trailing.")]
        [InlineData("src//a.h")]
        [InlineData("")]
        public void Upload_RefusesPathsThatAreNotPlainFiles(string path)
        {
            Assert.Throws<InvalidDataException>(() => Store(Upload("Lamp", false, ("Lamp.ino", "one"), (path, "bad"))));
            Assert.False(Directory.Exists(Path.Combine(Inbox, "Lamp")));
        }

        [Fact]
        public void Upload_IsReadFromTheRequestAsSent()
        {
            using MemoryStream body = new(Encoding.UTF8.GetBytes(
                "{\"project\":\"Lamp\",\"replace\":true,\"files\":[{\"path\":\"Lamp.ino\",\"data\":\"b25l\"}]}"));
            HubService.FirmwareUpload upload = HubService.ReadFirmwareUpload(body);
            Assert.True(upload.replace);
            Store(upload);
            Assert.Equal("one", File.ReadAllText(Path.Combine(Inbox, "Lamp", "Lamp.ino")));
        }
    }
}
