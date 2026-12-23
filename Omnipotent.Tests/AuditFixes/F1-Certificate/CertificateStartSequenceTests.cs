using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;

namespace Omnipotent.Tests.AuditFixes.F1_Certificate;

/// <summary>
/// The whole certificate sequence of the server with real PFX files: choosing, copying, binding, renewing,
/// losing the password, rolling back. Only netsh, the Windows certificate store and Let's Encrypt are fakes.
/// The real renewal loop runs alongside every test, on a short delay.
/// </summary>
public sealed class CertificateStartSequenceTests : IDisposable
{
    private const string Legacy = "klives";
    private readonly string dir = Directory.CreateTempSubdirectory("km-cert-").FullName;
    private readonly X509Certificate2Collection windowsStore = new();
    private readonly object gate = new();
    private string? bound;
    private readonly List<string> everBound = new();
    private bool netshBroken;
    private int orders;
    private int netshCalls;
    private Func<CertificateInstaller, ApiService, Task<bool>> order = (_, _) => Task.FromResult(false);

    private string LinkingLogs => Path.Combine(dir, "linking-logs");
    private string PfxPath => Path.Combine(dir, "KliveAPI.pfx");
    private string KeyPath => Path.Combine(dir, "KliveAPI.pfx.key");
    private string LocalPath => Path.Combine(dir, "KliveAPILocal.pfx");

    public CertificateStartSequenceTests()
    {
        CertificateInstaller.FirstRenewalCheckDelay = TimeSpan.FromMilliseconds(100);
        Directory.CreateDirectory(LinkingLogs);
        WritePfx(LocalPath, Legacy, SelfSigned(3650));
    }

    public void Dispose()
    {
        CertificateInstaller.currentInstaller = null;
        for (int i = 0; ; i++)
        {
            try { Directory.Delete(dir, true); return; }
            catch (IOException) when (i < 50) { Thread.Sleep(100); }
        }
    }

    [WindowsDpapiFact]
    public async Task Every_Start_After_The_Upgrade_Serves_The_Same_Valid_Certificate_And_Orders_None()
    {
        X509Certificate2 real = Issued(80);
        WritePfx(PfxPath, Legacy, real);

        for (int start = 1; start <= 3; start++)
        {
            var (api, installer) = await StartAsync();
            Assert.Equal(real.Thumbprint, bound);
            Assert.Equal(PfxPath, installer.rootAuthorityPfxPath);
            Assert.True(await installer.IsCertificateCreated());
            Assert.True(await installer.CheckCertificateAsync());
            using X509Certificate2? mail = api.GetServerCertificate();
            Assert.Equal(real.Thumbprint, mail?.Thumbprint);
        }

        await Task.Delay(400); // the loop's own check
        Assert.Equal(0, orders);
        Assert.Equal(new[] { real.Thumbprint }, everBound.Distinct());
    }

    [WindowsDpapiFact]
    public async Task A_Restart_Of_The_Service_Alone_Keeps_The_Certificate()
    {
        X509Certificate2 real = Issued(80);
        WritePfx(PfxPath, Legacy, real);
        var (api, _) = await StartAsync();

        await api.InstallCertificateAsync(CancellationToken.None);

        Assert.Equal(new[] { real.Thumbprint }, everBound.Distinct());
        Assert.Equal(0, orders);
    }

    [WindowsDpapiFact]
    public async Task A_Rollback_Finds_The_Original_File_Under_The_Old_Password()
    {
        X509Certificate2 real = Issued(80);
        WritePfx(PfxPath, Legacy, real);
        byte[] original = File.ReadAllBytes(PfxPath);
        await StartAsync();
        await StartAsync();

        // What 61031d93 does: open exactly this file with exactly this password.
        Assert.Equal(original, File.ReadAllBytes(PfxPath));
        using (var old = new X509Certificate2(PfxPath, Legacy, X509KeyStorageFlags.EphemeralKeySet))
        {
            Assert.Equal(real.Thumbprint, old.Thumbprint);
            Assert.True(old.HasPrivateKey);
        }

        // It may also save a newer certificate there; coming back to this build picks that one up.
        X509Certificate2 newer = Issued(89);
        WritePfx(PfxPath, Legacy, newer);
        await StartAsync();
        Assert.Equal(newer.Thumbprint, bound);
        await StartAsync();
        Assert.Equal(newer.Thumbprint, bound);
        Assert.Equal(0, orders);
    }

    [WindowsDpapiFact]
    public async Task A_File_Already_Reprotected_In_Place_Is_Used()
    {
        X509Certificate2 real = Issued(80);
        WritePfx(PfxPath, Store().GetPassword(), real);

        await StartAsync();

        Assert.Equal(real.Thumbprint, bound);
        Assert.Equal(0, orders);
    }

    [WindowsDpapiFact]
    public async Task A_Renewal_Is_Bound_And_Survives_Restarts()
    {
        X509Certificate2 old = Issued(20), renewed = Issued(89);
        WritePfx(PfxPath, Legacy, old);
        var answered = new TaskCompletionSource();
        order = async (_, api) =>
        {
            await answered.Task;
            api.pfxStore.Save(PfxPath, password => renewed.Export(X509ContentType.Pfx, password)!);
            return true;
        };

        var (_, first) = await StartAsync();
        Assert.True(await first.CheckCertificateAsync()); // does not wait for Klives
        await Until(() => Volatile.Read(ref orders) == 1);
        Assert.Equal(old.Thumbprint, bound);

        // A restart while the order waits neither orders again nor changes what is served.
        var (api, second) = await StartAsync();
        Assert.True(await second.CheckCertificateAsync());
        Assert.Equal(old.Thumbprint, bound);

        answered.SetResult();
        await Until(() => bound == renewed.Thumbprint);
        using (X509Certificate2? mail = api.GetServerCertificate()) Assert.Equal(renewed.Thumbprint, mail?.Thumbprint);

        var (_, third) = await StartAsync();
        Assert.Equal(renewed.Thumbprint, bound);
        Assert.True(await third.CheckCertificateAsync());
        Assert.Equal(1, orders);
        Assert.True(Opens(PfxPath, Legacy)); // still there for a rollback
    }

    [WindowsDpapiTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_New_Certificate_That_Cannot_Be_Bound_At_Once_Is_Bound_Soon_Without_A_Start(bool fileLocked)
    {
        X509Certificate2 old = Issued(20), renewed = Issued(89);
        WritePfx(PfxPath, Legacy, old);
        var answered = new TaskCompletionSource();
        FileStream? scanner = null;
        order = async (_, api) =>
        {
            await answered.Task;
            api.pfxStore.Save(PfxPath, password => renewed.Export(X509ContentType.Pfx, password)!);
            if (fileLocked) scanner = new FileStream(Path.Combine(dir, "KliveAPI.machine.pfx"), FileMode.Open, FileAccess.Read, FileShare.None);
            else lock (gate) netshBroken = true;
            return true;
        };
        await StartAsync();
        await Until(() => Volatile.Read(ref orders) == 1);
        await Task.Delay(500); // the loop is asleep until tomorrow, its last check settled
        int before = Volatile.Read(ref netshCalls);

        answered.SetResult();
        // The check after the order has run into the fault: one look at :443, or a whole failed bind.
        await Until(() => Volatile.Read(ref netshCalls) >= before + (fileLocked ? 1 : 5));
        Assert.Equal(old.Thumbprint, bound);
        scanner?.Dispose();
        lock (gate) netshBroken = false;

        await Until(() => bound == renewed.Thumbprint);
        Assert.Equal(1, orders);
    }

    [WindowsDpapiFact]
    public async Task A_Lost_Password_Falls_Back_To_The_Original_File()
    {
        X509Certificate2 real = Issued(80);
        WritePfx(PfxPath, Legacy, real);
        await StartAsync();
        File.WriteAllBytes(KeyPath, new byte[] { 1, 2, 3, 4 });
        windowsStore.Clear();

        await StartAsync();
        await StartAsync();

        Assert.Equal(new[] { real.Thumbprint }, everBound.Distinct());
        Assert.Equal(0, orders);
    }

    [WindowsDpapiTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Password_Lost_After_A_Renewal_Falls_Back_To_The_Certificate_Installed_In_Windows(bool keyDeleted)
    {
        X509Certificate2 renewed = Issued(80);
        WritePfx(PfxPath, Legacy, Issued(-1)); // the original has expired meanwhile
        Store().Save(PfxPath, password => renewed.Export(X509ContentType.Pfx, password)!);
        await StartAsync();
        Assert.Equal(renewed.Thumbprint, bound);
        if (keyDeleted) File.Delete(KeyPath);
        else File.WriteAllBytes(KeyPath, new byte[] { 1, 2, 3, 4 });

        var (api, installer) = await StartAsync();

        Assert.True(await installer.CheckCertificateAsync());
        using X509Certificate2? mail = api.GetServerCertificate();
        Assert.Equal(renewed.Thumbprint, mail?.Thumbprint);
        Assert.Equal(new[] { renewed.Thumbprint }, everBound.Distinct());
        Assert.Equal(0, orders);
    }

    [WindowsDpapiFact]
    public async Task Files_Locked_During_A_Start_Order_Nothing_And_The_Certificate_Returns_By_Itself()
    {
        X509Certificate2 real = Issued(80);
        WritePfx(PfxPath, Legacy, real);
        await StartAsync();
        windowsStore.Clear(); // nothing else to fall back on
        // As this build leaves it once the original is deleted.
        File.Delete(PfxPath);

        using (new FileStream(Path.Combine(dir, "KliveAPI.machine.pfx"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var (_, installer) = await StartAsync();
            Assert.Equal(LocalPath, installer.rootAuthorityPfxPath);
            Assert.False(await installer.CheckCertificateAsync()); // asks to be repeated soon
        }

        // The loop was already running and asleep until tomorrow; the start woke it.
        await Until(() => bound == real.Thumbprint);
        await Until(() => CertificateInstaller.currentInstaller!.rootAuthorityPfxPath == PfxPath);
        Assert.Equal(0, orders);
    }

    [WindowsDpapiFact]
    public async Task A_Corrupt_File_With_Nothing_To_Fall_Back_On_Is_Served_Locally_And_Ordered_Once()
    {
        File.WriteAllBytes(PfxPath, new byte[] { 1, 2, 3 });
        Store().GetPassword(); // the key itself is healthy

        var (_, installer) = await StartAsync();
        Assert.Equal(LocalPath, installer.rootAuthorityPfxPath);
        await installer.CheckCertificateAsync();
        await installer.CheckCertificateAsync();

        await Until(() => Volatile.Read(ref orders) == 1);
        await Task.Delay(300);
        Assert.Equal(1, orders);
    }

    [WindowsDpapiFact]
    public async Task A_Self_Signed_Certificate_In_Windows_Is_Never_Taken_For_The_Real_One()
    {
        windowsStore.Add(SelfSigned(3650, "klive.dev"));

        var (_, installer) = await StartAsync();

        Assert.Equal(LocalPath, installer.rootAuthorityPfxPath);
    }

    [WindowsDpapiFact]
    public async Task A_Linking_Log_That_Cannot_Be_Written_Does_Not_Leave_443_Without_A_Certificate()
    {
        X509Certificate2 real = Issued(80);
        WritePfx(PfxPath, Legacy, real);
        Directory.Delete(LinkingLogs);

        await StartAsync();

        Assert.Equal(real.Thumbprint, bound);
        Assert.False(Directory.Exists(LinkingLogs)); // the log really was not written
    }

    [WindowsDpapiFact]
    public async Task A_Failing_Bind_Is_Reported_And_Does_Not_Hold_Up_A_Due_Renewal()
    {
        WritePfx(PfxPath, Legacy, Issued(10));
        netshBroken = true;

        var (_, installer) = await StartAsync();

        Assert.False(await installer.CheckCertificateAsync());
        await Until(() => Volatile.Read(ref orders) == 1);
    }

    // ── the server ──

    /// <summary>One start of the process: a new KliveAPI on the same folder and the same machine.</summary>
    private async Task<(ApiService, CertificateInstaller)> StartAsync()
    {
        CertificateInstaller.currentInstaller = null; // the previous process is gone
        var api = new ApiService { pfxStore = Store(), certificateLinkingLogDirectory = LinkingLogs };
        CertificateInstaller? installer = null;
        api.createCertificateInstaller = () =>
        {
            installer = new CertificateInstaller(api, dir)
            {
                onServer = true,
                bindKeyFlags = X509KeyStorageFlags.EphemeralKeySet,
                netsh = Netsh,
                addToMachineStore = certificate => { lock (gate) windowsStore.Add(new X509Certificate2(certificate)); },
                machineStoreCertificates = () => { lock (gate) return new X509Certificate2Collection(windowsStore.Select(c => new X509Certificate2(c)).ToArray()); },
            };
            CertificateInstaller made = installer;
            made.placeOrder = () => { Interlocked.Increment(ref orders); return order(made, api); };
            return made;
        };
        await api.InstallCertificateAsync(CancellationToken.None);
        return (api, installer!);
    }

    private PfxStore Store() => new(dir, _ => { }, (_, _) => { });

    private string Netsh(string arguments)
    {
        lock (gate)
        {
            netshCalls++;
            string hash = Regex.Match(arguments, "certhash=(\\w+)").Groups[1].Value;
            if (arguments.StartsWith("http show")) return "Certificate Hash : " + bound?.ToLowerInvariant();
            if (arguments.StartsWith("http delete")) bound = null;
            else if (netshBroken) return "SSL Certificate add failed, Error: 1312";
            else if (arguments.StartsWith("http add") ? bound == null : bound != null) { bound = hash; everBound.Add(hash); }
            return "";
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    // ── certificates ──

    private static readonly X509Certificate2 Authority = MakeAuthority();

    private static X509Certificate2 MakeAuthority()
    {
        var request = new CertificateRequest("CN=Test Authority", ECDsa.Create(ECCurve.NamedCurves.nistP256), HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private static X509Certificate2 Issued(int daysLeft)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=klive.dev", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("klive.dev");
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.Create(Authority, DateTimeOffset.UtcNow.AddDays(-60),
            DateTimeOffset.UtcNow.AddDays(daysLeft), RandomNumberGenerator.GetBytes(8));
        return Exportable(certificate.CopyWithPrivateKey(key));
    }

    private static X509Certificate2 SelfSigned(int daysLeft, string name = "KliveAPI")
    {
        var request = new CertificateRequest("CN=" + name, ECDsa.Create(ECCurve.NamedCurves.nistP256), HashAlgorithmName.SHA256);
        return Exportable(request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(daysLeft)));
    }

    private static X509Certificate2 Exportable(X509Certificate2 certificate) =>
        new(certificate.Export(X509ContentType.Pfx, "x"), "x", X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);

    private static void WritePfx(string path, string password, X509Certificate2 certificate) =>
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));

    private static bool Opens(string path, string password)
    {
        try
        {
            using var certificate = new X509Certificate2(path, password, X509KeyStorageFlags.EphemeralKeySet);
            return true;
        }
        catch (CryptographicException) { return false; }
    }
}
