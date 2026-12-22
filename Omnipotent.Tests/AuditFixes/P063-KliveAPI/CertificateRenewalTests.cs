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

    [Fact]
    public void ReadNotAfterUtc_ReadsThePfx_AndIsNullWhenMissingOrCorrupt()
    {
        string dir = Directory.CreateTempSubdirectory("cert-renewal-").FullName;
        try
        {
            string pfx = Path.Combine(dir, "a.pfx");
            Assert.Null(CertificateInstaller.ReadNotAfterUtc(pfx, "pw"));

            File.WriteAllBytes(pfx, Array.Empty<byte>());
            Assert.Null(CertificateInstaller.ReadNotAfterUtc(pfx, "pw"));

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=renewal.test", key, HashAlgorithmName.SHA256);
            using X509Certificate2 cert = request.CreateSelfSigned(Now.AddDays(-1), Now.AddDays(89));
            File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx, "pw"));
            Assert.Equal(Now.AddDays(89), CertificateInstaller.ReadNotAfterUtc(pfx, "pw"));
            Assert.Null(CertificateInstaller.ReadNotAfterUtc(pfx, "wrong"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
