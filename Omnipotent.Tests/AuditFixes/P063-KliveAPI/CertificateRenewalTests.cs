using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Omnipotent.Services.KliveAPI;

namespace Omnipotent.Tests.AuditFixes.P063_KliveAPI;

/// <summary>When the Let's Encrypt certificate is due for renewal, and how often an order may start.</summary>
public sealed class CertificateRenewalTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void RenewalIsDue_WithinThirtyDaysOfExpiry_OrWithNoUsableCertificate()
    {
        Assert.False(CertificateInstaller.NeedsRenewal(Now.AddDays(89), Now));
        Assert.False(CertificateInstaller.NeedsRenewal(Now.AddDays(31), Now));
        Assert.True(CertificateInstaller.NeedsRenewal(Now.AddDays(29), Now));
        Assert.True(CertificateInstaller.NeedsRenewal(Now.AddDays(-1), Now));
        Assert.True(CertificateInstaller.NeedsRenewal(null, Now));
    }

    [Fact]
    public void ARestartSoonAfterAnAttempt_DoesNotStartAnotherOrder()
    {
        Assert.True(CertificateInstaller.OrderAllowed(null, Now));
        Assert.False(CertificateInstaller.OrderAllowed(Now.AddMinutes(-5), Now));
        Assert.False(CertificateInstaller.OrderAllowed(Now.AddHours(-23), Now));
        Assert.True(CertificateInstaller.OrderAllowed(Now.AddHours(-24), Now));
    }

    [WindowsDpapiFact]
    public void TheExpiryIsReadFromThePfx_AndIsNullWhenMissingOrCorrupt()
    {
        string dir = Directory.CreateTempSubdirectory("cert-renewal-").FullName;
        try
        {
            var store = new PfxStore(dir, _ => { }, (_, _) => { });
            string password = store.GetPassword();
            string pfx = Path.Combine(dir, "a.pfx");
            Assert.Null(store.NotAfterUtc(pfx, out _));

            File.WriteAllBytes(pfx, Array.Empty<byte>());
            Assert.Null(store.NotAfterUtc(pfx, out _));

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=renewal.test", key, HashAlgorithmName.SHA256);
            using X509Certificate2 cert = request.CreateSelfSigned(Now.AddDays(-1), Now.AddDays(89));
            File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx, password));
            Assert.Equal(Now.AddDays(89), store.NotAfterUtc(pfx, out Exception? fault));
            Assert.Null(fault);

            File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx, "wrong"));
            Assert.Null(store.NotAfterUtc(pfx, out _));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
