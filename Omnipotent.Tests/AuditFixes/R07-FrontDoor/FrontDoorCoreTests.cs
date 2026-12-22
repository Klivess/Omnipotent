using System.Net;
using System.Reflection;
using Omnipotent.Profiles;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KAPIReachabilityMonitor;
using Omnipotent.Services.PortForwardManager;
using static Omnipotent.Tests.Profiles.AccessEvaluatorTests;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using DefenceService = Omnipotent.Services.OmniDefence.OmniDefence;
using KMProfile = Omnipotent.Profiles.KMProfileManager.KMProfile;
using LoginThrottle = Omnipotent.Profiles.KMProfileManager.LoginThrottle;

namespace Omnipotent.Tests.AuditFixes.R07_FrontDoor;

public sealed class FrontDoorCoreTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private readonly string dir = Path.Combine(Path.GetTempPath(), "km-core-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    // ---- I0948: one line's /64 is one address to the throttle ----

    [Fact]
    public void Rotating_Through_An_IPv6_Network_Does_Not_Reset_The_Sign_In_Throttle()
    {
        var throttle = new LoginThrottle();
        int allowed = Enumerable.Range(1, 40).Count(i => throttle.TryBegin("2001:db8:1:2::" + i.ToString("x"), null, Now, out _));
        var single = new LoginThrottle();
        int allowedFromOne = Enumerable.Range(1, 40).Count(i => single.TryBegin("203.0.113.7", null, Now, out _));

        Assert.Equal(allowedFromOne, allowed);
        Assert.Equal(1, throttle.TrackedAddresses);
        Assert.True(throttle.TryBegin("2001:db8:1:3::1", null, Now.AddSeconds(5), out _)); // the neighbours are not affected
    }

    // ---- I0422: passwords as the bearer ----

    private KMProfileManager Manager(out KMProfile owner)
    {
        owner = Profile(ProfileRank.Klives);
        owner.IsOwner = true;
        owner.LegacyPassword = "owner-password-1";
        var manager = new KMProfileManager();
        manager.InitializeForTests(new[] { owner }, dir);
        return manager;
    }

    [Fact]
    public void Guessed_Bearers_Are_Refused_Unchecked_Once_The_Throttle_Is_Reached()
    {
        var manager = Manager(out var owner);
        const string ip = "203.0.113.9";
        TimeSpan? wait = null;
        for (int i = 0; i < 20 && wait == null; i++) manager.AuthenticateCaller("guess-number-" + i, ip, out wait);
        Assert.NotNull(wait);

        var right = manager.AuthenticateCaller("owner-password-1", ip, out wait);
        Assert.Null(right.Profile);
        Assert.NotNull(wait);

        // A session from the same address, and the password from another one, are not affected.
        var (token, _) = manager.Sessions.Issue(owner.UserID, ip, "test");
        Assert.NotNull(manager.AuthenticateCaller("Bearer " + token, ip, out wait).Profile);
        Assert.Null(wait);
        Assert.NotNull(manager.AuthenticateCaller("owner-password-1", "203.0.113.10", out _).Profile);
    }

    [Fact]
    public void A_Device_That_Keeps_Sending_An_Old_Password_Does_Not_Shut_Out_The_Others()
    {
        var manager = Manager(out _);
        const string home = "203.0.113.9";
        for (int i = 0; i < 500; i++)
        {
            Assert.Null(manager.AuthenticateCaller("the-old-password", home, out var wait).Profile);
            Assert.Null(wait);
        }
        Assert.NotNull(manager.AuthenticateCaller("owner-password-1", home, out _).Profile);
    }

    [Fact]
    public void A_Right_Password_Leaves_No_Delay_For_The_Next_Request()
    {
        var throttle = new LoginThrottle();
        int wrong = 0;
        while (throttle.TryAttempt("203.0.113.9", null, "guess" + wrong, Now, () => false, out _)) wrong++;
        DateTime later = Now.AddMinutes(9);
        for (int i = 0; i < 50; i++) Assert.True(throttle.TryAttempt("203.0.113.9", null, "right", later, () => true, out _));
        bool looked = false;
        Assert.True(throttle.TryAttempt("203.0.113.9", null, "another", later, () => looked = false, out _));
        Assert.False(throttle.TryAttempt("203.0.113.9", null, "one-more", later, () => looked = true, out _));
        Assert.False(looked);
    }

    [Fact]
    public void Strangers_Cannot_Shut_Out_An_Address_That_Sent_A_Right_Password()
    {
        var manager = Manager(out var owner);
        const string script = "192.168.1.20", v6 = "2001:db8:1:2::5";
        Assert.NotNull(manager.AuthenticateCaller("owner-password-1", script, out _).Profile);
        Assert.NotNull(manager.AuthenticateCaller("owner-password-1", v6, out _).Profile);
        for (int i = 0; i < 2 * LoginThrottle.GlobalFreeFailures; i++) manager.AuthenticateCaller("guess-number-" + i, "203.0.113." + i, out _);

        manager.AuthenticateCaller("owner-password-1", "192.168.1.21", out var wait); // the budget is used up
        Assert.NotNull(wait);
        for (int i = 0; i < 20; i++) Assert.NotNull(manager.AuthenticateCaller("owner-password-1", script, out _).Profile);
        Assert.NotNull(manager.AuthenticateCaller("owner-password-1", "2001:db8:1:2::9", out _).Profile);

        // Its own guesses still meet the limit, and a profile that may not sign in vouches for nobody.
        for (int i = 0; i < 20 && (i == 0 || wait == null); i++) manager.AuthenticateCaller("own-guess-" + i, script, out wait);
        Assert.NotNull(wait);
        manager.GetProfileByIDFast(owner.UserID)!.CanLogin = false;
        manager.AuthenticateCaller("another-guess", v6, out wait);
        Assert.NotNull(wait);
    }

    // ---- I0898: port 5000 ----

    [Fact]
    public void Plain_Http_Is_For_This_Machine_And_The_Lan()
    {
        Assert.True(ApiService.IsPlainHttpAllowed(IPAddress.Loopback, "/KMProfiles/Login", allowFromInternet: false));
        Assert.True(ApiService.IsPlainHttpAllowed(IPAddress.Parse("192.168.1.20"), "/KMProfiles/Login", allowFromInternet: false));
        Assert.False(ApiService.IsPlainHttpAllowed(IPAddress.Parse("203.0.113.9"), "/KMProfiles/Login", allowFromInternet: false));
    }

    [Fact]
    public void Port_5000_Is_Forwarded_Only_While_Plain_Http_From_The_Internet_Is_On()
    {
        Assert.Equal(new[] { ApiService.apiPORT }, KAPIReachabilityMonitor.ForwardsWanted(false).Select(f => f.Port));
        Assert.Equal(new[] { ApiService.apiHTTPPORT, ApiService.apiPORT }, KAPIReachabilityMonitor.ForwardsWanted(true).Select(f => f.Port));
    }

    [Fact]
    public void Only_The_Forward_This_Service_Made_Is_Taken_Down()
    {
        static PortMappingModel Map(int port, string description, string protocol = "TCP") => new() { PublicPort = port, PrivatePort = port, Protocol = protocol, Description = description };

        Assert.True(KAPIReachabilityMonitor.HasOwnHttpForward(new[] { Map(443, "KliveAPIHTTPS"), Map(5000, "KliveAPIHTTP") }));
        Assert.False(KAPIReachabilityMonitor.HasOwnHttpForward(new[] { Map(443, "KliveAPIHTTPS"), Map(5000, "my own"), Map(5000, "KliveAPIHTTP", "UDP"), Map(5001, "KliveAPIHTTP") }));
        Assert.False(KAPIReachabilityMonitor.HasOwnHttpForward(Array.Empty<PortMappingModel>()));
    }

    // ---- I0476: quit and restart save every service's state ----

    private sealed class QuitRecorder : OmniService
    {
        private readonly List<string> quits;
        private readonly int quitMs;
        private readonly ManualResetEventSlim ready = new();

        public QuitRecorder(string name, List<string> quits, int quitMs = 200)
        {
            this.name = name;
            this.quits = quits;
            this.quitMs = quitMs;
        }

        protected override void ServiceMain()
        {
            ServiceQuitRequest += () => { Thread.Sleep(quitMs); lock (quits) quits.Add(name); };
            ready.Set();
        }

        public QuitRecorder Started()
        {
            ServiceStart();
            Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));
            return this;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stopping_Runs_Every_Quit_Handler_Before_It_Returns(bool inOrder)
    {
        var quits = new List<string>();
        var services = new OmniService[] { new QuitRecorder("a", quits).Started(), new QuitRecorder("b", quits).Started() };

        ExistentialBotUtilities.StopServices(services, TimeSpan.FromSeconds(20), stopGameServers: false, inOrder);

        Assert.Equal(new[] { "a", "b" }, quits.Order());
    }

    [Fact]
    public void A_Service_That_Outlasts_The_Deadline_Leaves_The_Request_Log_Its_Time_To_Save()
    {
        var quits = new List<string>();
        // Stands in for a game server that saves for longer than the whole wait.
        var services = Enumerable.Range(0, 40).Select(i => (OmniService)new QuitRecorder("stuck", quits, quitMs: 15_000).Started()).ToList();
        var defence = new DefenceService();
        void Set(string field, object value) => typeof(OmniService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(defence, value);
        Set("ServiceActive", true);
        // Its saves wait for work on the thread pool, as the real ones do.
        Set("ServiceQuitRequest", (Action)(() => { Task.Run(() => Task.Delay(400)).GetAwaiter().GetResult(); lock (quits) quits.Add("defence"); }));
        services.Insert(0, defence);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        ExistentialBotUtilities.StopServices(services, TimeSpan.FromSeconds(6), stopGameServers: true);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
        lock (quits) Assert.Equal(new[] { "defence" }, quits);
    }

    [Fact]
    public void Stopping_Without_A_Service_Manager_Is_Harmless() =>
        ExistentialBotUtilities.StopServices(null, TimeSpan.FromSeconds(1), stopGameServers: true);
}
