using System.Reflection;
using System.Text.Json;
using Omnipotent.Services.HostControl;
using Omnipotent.Threading;

namespace Omnipotent.Tests.AuditFixes.P062_HostControl
{
    public class ApprovalAndHandoffTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DiscordFailure_LeavesTheApprovalToTheWebsiteCard(bool decision)
        {
            // No Notifications service here, so the Discord prompt fails at once.
            var broker = new ApprovalBroker(new HostControlManager());
            string? id = null;
            var request = broker.RequestAsync("Click Buy", null, CancellationToken.None, p => id ??= p.Approval?.ApprovalId);

            await Task.Delay(500);
            Assert.False(request.IsCompleted);
            Assert.True(broker.SubmitDecision(id!, decision));
            Assert.Equal(decision, await request.WaitAsync(TimeSpan.FromSeconds(15)));
        }

        [Theory]
        [InlineData("approve", true)]
        [InlineData(" Approved. ", true)]
        [InlineData("approve nothing until I am back", false)]
        [InlineData("deny", false)]
        [InlineData("", false)]
        public void OnlyAPlainYesApproves(string answer, bool approved) => Assert.Equal(approved, HostControlManager.IsApproval(answer));

        [Fact]
        public async Task RemoteInput_IsIgnoredOnceItsHandoffHasEnded()
        {
            var handoff = new PendingHandoff { Token = "t" };
            handoff.Completion.SetResult("done");
            var ev = JsonDocument.Parse("""{"t":"keydown","key":"shift"}""").RootElement;
            var keys = new HashSet<string>();

            await new HostControlManager().ApplyRemoteInputAsync(ev, handoff, new HashSet<MouseButton>(), keys);

            Assert.Equal(0, handoff.Interacted);
            Assert.Empty(keys);
        }

        [Fact]
        public async Task CancelledClip_StopsSampling()
        {
            var recorder = new ScreenCapturer().BeginClip("active", new ScreenCapturer.ClipCaptureOptions());
            var loop = (Task)typeof(ScreenCapturer.ClipRecorder).GetField("loop", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(recorder)!;
            recorder.Cancel();
            await loop.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
