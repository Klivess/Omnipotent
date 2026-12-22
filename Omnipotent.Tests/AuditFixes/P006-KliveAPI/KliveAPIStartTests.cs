using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;

namespace Omnipotent.Tests.AuditFixes.P006_KliveAPI;

/// <summary>I0891 and I0906: a stopped start leaves the next one alone, and the PFX password never keeps the API down.</summary>
public sealed class KliveAPIStartTests : IDisposable
{
    private const string Legacy = "klives";
    private readonly string dir = Directory.CreateTempSubdirectory("km-pfx-").FullName;
    private string PfxPath => Path.Combine(dir, "KliveAPI.pfx");
    private string KeyPath => Path.Combine(dir, "KliveAPI.pfx.key");

    public void Dispose()
    {
        foreach (string file in Directory.GetFiles(dir)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(dir, true);
    }

    // ── I0891 ──

    [Fact]
    public async Task A_Stopped_Start_Quits_Retrying_And_Leaves_The_Live_Listener_Alone()
    {
        var api = new ApiService();
        HttpListener live = api.listener;
        string prefix = $"http://127.0.0.1:{FreePort()}/";
        using var holder = Listener(prefix);
        holder.Start();
        using var stop = new CancellationTokenSource();
        int created = 0;

        Task<HttpListener> start = api.StartListenerWithRetry(() => { created++; return Listener(prefix); }, stop.Token);
        Assert.False(start.IsCompleted); // the prefix is taken, so it is waiting to try again
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, created);
        Assert.Same(live, api.listener);
    }

    [Fact]
    public async Task A_Taken_Prefix_Is_Retried_Until_It_Is_Free()
    {
        var api = new ApiService();
        string prefix = $"http://127.0.0.1:{FreePort()}/";
        var holder = Listener(prefix);
        holder.Start();

        Task<HttpListener> start = api.StartListenerWithRetry(() => Listener(prefix), CancellationToken.None);
        holder.Close();

        using HttpListener started = await start.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(started.IsListening);
    }

    [Fact]
    public void A_Listener_That_Came_Up_After_The_Stop_Is_Closed_And_Never_Goes_Live()
    {
        var api = new ApiService();
        var listenLoop = typeof(ApiService).GetField("ContinueListenLoop", BindingFlags.Instance | BindingFlags.NonPublic)!;
        listenLoop.SetValue(api, false);
        HttpListener live = api.listener;
        string prefix = $"http://127.0.0.1:{FreePort()}/";
        var late = Listener(prefix);
        late.Start();

        Assert.False(api.TryPublishListener(late, new CancellationToken(canceled: true)));
        Assert.False(late.IsListening);
        Assert.Same(live, api.listener);
        Assert.False((bool)listenLoop.GetValue(api)!);

        using var next = Listener(prefix); // the prefix is free again
        next.Start();
        Assert.True(api.TryPublishListener(next, CancellationToken.None));
        Assert.Same(next, api.listener);
        Assert.True((bool)listenLoop.GetValue(api)!);
    }

    // ── I0906 ──

    [Fact]
    public void A_Legacy_Pfx_Is_Reprotected_And_Opens_Again()
    {
        string thumbprint = WritePfx(Legacy);
        using (var opened = Api().OpenPfx(PfxPath, X509KeyStorageFlags.EphemeralKeySet)) Assert.Equal(thumbprint, opened.Thumbprint);
        Assert.False(Opens(Legacy));

        // A later process reads the stored password back.
        using var again = Api().OpenPfx(PfxPath, X509KeyStorageFlags.EphemeralKeySet);
        Assert.Equal(thumbprint, again.Thumbprint);
        Assert.True(again.HasPrivateKey);
    }

    [Fact]
    public void A_Pfx_That_Cannot_Be_Rewritten_Still_Opens()
    {
        string thumbprint = WritePfx(Legacy);
        File.SetAttributes(PfxPath, FileAttributes.ReadOnly);

        using var opened = Api().OpenPfx(PfxPath, X509KeyStorageFlags.EphemeralKeySet);
        Assert.Equal(thumbprint, opened.Thumbprint);
        Assert.True(Opens(Legacy));
    }

    [Fact]
    public void An_Unreadable_Key_File_Does_Not_Stop_A_Legacy_Pfx_From_Opening()
    {
        string thumbprint = WritePfx(Legacy);
        File.WriteAllBytes(KeyPath, new byte[] { 1, 2, 3, 4 });

        using var opened = Api().OpenPfx(PfxPath, X509KeyStorageFlags.EphemeralKeySet);
        Assert.Equal(thumbprint, opened.Thumbprint);
    }

    [Fact]
    public async Task An_Unreadable_Key_File_Is_Set_Aside_And_A_Legacy_Pfx_Kept()
    {
        string thumbprint = WritePfx(Legacy);
        File.WriteAllBytes(KeyPath, new byte[] { 1, 2, 3, 4 });
        var api = Api();

        await api.SetAsideUnusablePfxFilesAsync(PfxPath, TimeSpan.Zero);

        Assert.True(File.Exists(PfxPath));
        Assert.False(File.Exists(KeyPath));
        Assert.Single(Directory.GetFiles(dir, "KliveAPI.pfx.key.unusable-*"));
        using var opened = api.OpenPfx(PfxPath, X509KeyStorageFlags.EphemeralKeySet);
        Assert.Equal(thumbprint, opened.Thumbprint);
        Assert.False(Opens(Legacy));
    }

    [Fact]
    public async Task A_Pfx_Whose_Password_Is_Lost_Is_Set_Aside_With_Its_Key()
    {
        WritePfx("lost");
        byte[] pfx = File.ReadAllBytes(PfxPath);
        File.WriteAllBytes(KeyPath, new byte[] { 1, 2, 3, 4 });

        await Api().SetAsideUnusablePfxFilesAsync(PfxPath, TimeSpan.Zero);

        Assert.False(File.Exists(PfxPath));
        Assert.False(File.Exists(KeyPath));
        Assert.Equal(2, Directory.GetFiles(dir, "*.unusable-*").Length);
        Assert.Contains(Directory.GetFiles(dir, "*.unusable-*"), f => File.ReadAllBytes(f).SequenceEqual(pfx));
    }

    [Fact]
    public async Task Working_Files_Are_Left_Alone()
    {
        WritePfx(Legacy);
        Api().OpenPfx(PfxPath, X509KeyStorageFlags.EphemeralKeySet).Dispose();

        await Api().SetAsideUnusablePfxFilesAsync(PfxPath, TimeSpan.Zero);

        Assert.True(File.Exists(PfxPath));
        Assert.True(File.Exists(KeyPath));
        Assert.Empty(Directory.GetFiles(dir, "*.unusable-*"));
    }

    private ApiService Api() => new() { pfxPasswordPath = KeyPath };

    private string WritePfx(string password)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=klive.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        File.WriteAllBytes(PfxPath, certificate.Export(X509ContentType.Pfx, password));
        return certificate.Thumbprint;
    }

    private bool Opens(string password)
    {
        try
        {
            using var certificate = new X509Certificate2(PfxPath, password, X509KeyStorageFlags.EphemeralKeySet);
            return true;
        }
        catch (CryptographicException) { return false; }
    }

    private static HttpListener Listener(string prefix)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        return listener;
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
