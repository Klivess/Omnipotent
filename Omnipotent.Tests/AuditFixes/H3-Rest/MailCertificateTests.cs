using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Omnipotent.Services.KliveMail.Smtp;
using SmtpServer;
using SmtpServer.Protocol;
using SmtpServer.Storage;

namespace Omnipotent.Tests.AuditFixes.H3Rest;

/// <summary>A renewed certificate reaches port 25 without a restart of the listener.</summary>
public sealed class MailCertificateTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private sealed class NoStore : MessageStore
    {
        public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken ct)
            => Task.FromResult(SmtpResponse.Ok);
    }

    private static X509Certificate2 Certificate(int daysLeft, bool selfSigned = false)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=klive.dev", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        DateTimeOffset from = DateTimeOffset.UtcNow.AddDays(-60), to = DateTimeOffset.UtcNow.AddDays(daysLeft);
        using X509Certificate2 made = selfSigned
            ? request.CreateSelfSigned(from, to)
            : request.Create(new X500DistinguishedName("CN=Test CA"), X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1), from, to, RandomNumberGenerator.GetBytes(8));
        // Through a PFX, as KliveAPI hands it over: Windows cannot serve TLS with a key that is only in memory.
        using X509Certificate2 withKey = made.HasPrivateKey ? new X509Certificate2(made) : made.CopyWithPrivateKey(key);
#pragma warning disable SYSLIB0057
        return new X509Certificate2(withKey.Export(X509ContentType.Pfx));
#pragma warning restore SYSLIB0057
    }

    [Fact]
    public async Task OnlyACertificateDueForRenewal_OrAStandIn_IsReadAgain()
    {
        int reads = 0;
        using var healthy = Certificate(40);
        var holder = new KliveMailCertificate(healthy, () => { reads++; return Task.FromResult<X509Certificate2?>(null); });
        Assert.False(await holder.RefreshAsync(Now));
        Assert.Equal(0, reads);
        Assert.False(await holder.RefreshAsync(Now.AddDays(11)));   // 29 days left, but nothing to read
        Assert.Equal(1, reads);
        Assert.Same(healthy, holder.Current);

        using var local = Certificate(3650, selfSigned: true);
        holder = new KliveMailCertificate(local, () => { reads++; return Task.FromResult<X509Certificate2?>(null); });
        await holder.RefreshAsync(Now);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task TheHeldCertificateStays_WhenItIsServedStill_OrReadingFails()
    {
        using var held = Certificate(20);
        var holder = new KliveMailCertificate(held, () => Task.FromResult<X509Certificate2?>(new X509Certificate2(held)));
        Assert.False(await holder.RefreshAsync(Now));
        Assert.Same(held, holder.Current);

        holder = new KliveMailCertificate(held, () => throw new InvalidOperationException("KliveAPI is restarting"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => holder.RefreshAsync(Now));
        Assert.Same(held, holder.Current);
        Assert.True(held.HasPrivateKey);   // not disposed
    }

    [Fact]
    public void AStandInIsLookedAtAgainSoon_ThenLessOften()
    {
        using var local = Certificate(3650, selfSigned: true);
        using var real = Certificate(80);
        Assert.Equal(TimeSpan.FromMinutes(20), KliveMailCertificate.NextCheck(local, TimeSpan.FromMinutes(10)));
        Assert.Equal(TimeSpan.FromDays(1), KliveMailCertificate.NextCheck(local, TimeSpan.FromHours(20)));
        Assert.Equal(TimeSpan.FromDays(1), KliveMailCertificate.NextCheck(real, TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task TheRunningListener_PresentsTheRenewedCertificate()
    {
        using var old = Certificate(20);
        using var renewed = Certificate(89);
        X509Certificate2 served = old;
        var holder = new KliveMailCertificate(old, () => Task.FromResult<X509Certificate2?>(served));

        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var cts = new CancellationTokenSource();
        var running = global::Omnipotent.Services.KliveMail.KliveMail.CreateSmtpServer(port, holder, new NoStore(), IPAddress.Loopback).StartAsync(cts.Token);
        try
        {
            Assert.Equal(old.Thumbprint, await PresentedAsync(port));
            served = renewed;
            Assert.True(await holder.RefreshAsync(Now));
            Assert.Equal(renewed.Thumbprint, await PresentedAsync(port));
        }
        finally
        {
            cts.Cancel();
            try { await running.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* stopping */ }
        }
    }

    private static async Task<string> PresentedAsync(int port)
    {
        using var tcp = new TcpClient();
        for (int attempt = 0; ; attempt++)
        {
            try { await tcp.ConnectAsync(IPAddress.Loopback, port); break; }
            catch (SocketException) when (attempt < 50) { await Task.Delay(100); }
        }
        var stream = tcp.GetStream();
        async Task<string> LineAsync()
        {
            var line = new StringBuilder();
            var one = new byte[1];
            while (await stream.ReadAsync(one).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) == 1 && one[0] != '\n') line.Append((char)one[0]);
            return line.ToString();
        }
        async Task SayAsync(string text, string code)
        {
            if (text.Length > 0) await stream.WriteAsync(Encoding.ASCII.GetBytes(text + "\r\n"));
            string line;
            do Assert.StartsWith(code, line = await LineAsync()); while (line.Length > 3 && line[3] == '-');
        }
        await SayAsync("", "220");
        await SayAsync("EHLO probe.example", "250");
        await SayAsync("STARTTLS", "220");
        string? thumbprint = null;
        using var tls = new SslStream(stream, false, (_, certificate, _, _) => { thumbprint = certificate?.GetCertHashString(); return true; });
        await tls.AuthenticateAsClientAsync("klive.dev").WaitAsync(TimeSpan.FromSeconds(20));
        return thumbprint!;
    }
}
