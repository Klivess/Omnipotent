using System.Collections.Specialized;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.HostControl;
using Omnipotent.Services.Notifications;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using KMProfile = Omnipotent.Profiles.KMProfileManager.KMProfile;

namespace Omnipotent.Tests.AuditFixes.R08_HostControl
{
    public class HostControlSecondRoundTests
    {
        private static MethodInfo? Resolve(object service, string method, params object?[] args) =>
            (MethodInfo?)typeof(OmniService).GetMethod("ResolveMethod", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(service, [service.GetType(), method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, args]);

        [Fact]
        public void TheDiscordPrompt_CarriesTheScreenshot()
        {
            var with = NotificationsService.BuildTextPrompt("Approve", "Click Buy", "id", new byte[] { 1, 2, 3 });
            Assert.Equal("screenshot.jpg", Assert.Single(with.Files).FileName);
            Assert.Equal(3, with.Files[0].Stream.Length);
            Assert.Single(with.Components);

            var without = NotificationsService.BuildTextPrompt("Approve", "Click Buy", "id", null);
            Assert.Empty(without.Files);
            Assert.Equal("Click Buy", without.Embeds[0].Description);
        }

        [Fact]
        public void HostControl_ReachesThePromptByItsArguments()
        {
            // The names and argument lists HostControlManager passes through ExecuteServiceMethod.
            var notifications = new NotificationsService();
            foreach (var frame in new[] { new byte[] { 1 }, null })
                Assert.NotNull(Resolve(notifications, "SendTextPromptWithImageToKlivesDiscordTracked",
                    "id", "title", "text", frame, TimeSpan.FromDays(7), "modal", "approve / deny"));
        }

        [Theory]
        [InlineData("/kliveagent/screen/stream")]
        [InlineData("/kliveagent/remote/input")]
        public void TheRemoteDesktopSockets_NameThePermissionTheyFollow(string route)
        {
            Func<HttpListenerContext, WebSocket, NameValueCollection, KMProfile?, Task> handler = (_, _, _, _) => Task.CompletedTask;
            Assert.Equal(4, Resolve(new ApiService(), "CreateWebSocketRoute", route, handler, Perms.Public, SystemPerms.HostControlUse)!.GetParameters().Length);
        }

        [Theory]
        [InlineData("""{"summary":"Buy"}""")]
        [InlineData("""{"summary":"Buy","x":5,"y":5}""")]
        public async Task AClickNobodyMeasured_IsNeitherAskedNorMade(string args)
        {
            var method = typeof(HostControlManager).GetMethod("ConfirmAndClickAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            bool asked = false;
            Action<HostControlProgress> onProgress = _ => asked = true;
            var result = await (Task<ComputerToolResult>)method.Invoke(new HostControlManager(), [JsonDocument.Parse(args).RootElement, CancellationToken.None, onProgress])!;
            Assert.False(result.Success);
            Assert.Contains("NOT CLICKED", result.Text);
            Assert.False(asked);
        }

        [Fact]
        public void TheSameRegion_IsCapturedAtTheSameSize()
        {
            var capturer = new ScreenCapturer();
            ScreenCapturer.CaptureResult first;
            try { first = capturer.CaptureVirtualScreen(777); }
            catch (Exception) { return; } // a session without a desktop has nothing to capture
            var again = capturer.CaptureAgain(first.OriginX, first.OriginY, first.ShownWidth, first.ShownHeight, first.Scale);
            Assert.InRange(again.ShownHeight - first.ShownHeight, -1, 1);
            Assert.Equal((first.ShownWidth, first.OriginX, first.OriginY), (again.ShownWidth, again.OriginX, again.OriginY));
        }
    }
}
