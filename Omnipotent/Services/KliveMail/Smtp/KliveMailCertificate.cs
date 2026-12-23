using System.Security.Cryptography.X509Certificates;
using SmtpServer;

namespace Omnipotent.Services.KliveMail.Smtp
{
    /// <summary>
    /// The certificate STARTTLS presents, asked for by each session. KliveAPI renews the site's certificate
    /// without a restart, so the one read at start is replaced when a newer one is served; sessions that are
    /// already open keep the one they began with, which is why the old one is not disposed.
    /// </summary>
    internal sealed class KliveMailCertificate : ICertificateFactory
    {
        /// <summary>KliveAPI orders a renewal when this much is left, so there is nothing newer before.</summary>
        internal static readonly TimeSpan RenewalWindow = TimeSpan.FromDays(30);
        internal static readonly TimeSpan CheckEvery = TimeSpan.FromDays(1);
        /// <summary>A self-signed certificate stands in for one that may be minutes away: looked at again this soon, then
        /// half as often each time down to <see cref="CheckEvery"/>, because each read leaves a key file on disk.</summary>
        internal static readonly TimeSpan FirstCheckWhenSelfSigned = TimeSpan.FromMinutes(10);

        private readonly Func<Task<X509Certificate2?>> read;
        private volatile X509Certificate2 current;

        /// <param name="read">Reads the certificate the site is served on now; null when there is none.</param>
        internal KliveMailCertificate(X509Certificate2 current, Func<Task<X509Certificate2?>> read)
        {
            this.current = current;
            this.read = read;
        }

        internal X509Certificate2 Current => current;

        public X509Certificate GetServerCertificate(ISessionContext sessionContext) => current;

        internal bool MayBeOutdated(DateTime utcNow) => IsSelfSigned(current) || current.NotAfter.ToUniversalTime() - utcNow <= RenewalWindow;

        /// <summary>Takes the served certificate when it is another one; true when it did. Keeps the held one when
        /// there is none to read.</summary>
        internal async Task<bool> RefreshAsync(DateTime utcNow)
        {
            if (!MayBeOutdated(utcNow)) return false;
            X509Certificate2? served = await read();
            if (served == null) return false;
            if (served.Thumbprint == current.Thumbprint)
            {
                if (!ReferenceEquals(served, current)) served.Dispose();
                return false;
            }
            current = served;
            return true;
        }

        internal static TimeSpan NextCheck(X509Certificate2 held, TimeSpan previous)
            => !IsSelfSigned(held) || previous * 2 >= CheckEvery ? CheckEvery : previous * 2;

        internal async Task KeepCurrentAsync(Func<X509Certificate2, Task> replaced, Func<Exception, Task> failed, CancellationToken ct)
        {
            TimeSpan wait = IsSelfSigned(current) ? FirstCheckWhenSelfSigned : CheckEvery;
            while (true)
            {
                try { await Task.Delay(wait, ct); }
                catch (OperationCanceledException) { return; }
                try
                {
                    if (await RefreshAsync(DateTime.UtcNow)) await replaced(current);
                }
                catch (Exception ex) { await failed(ex); }
                wait = NextCheck(current, wait);
            }
        }

        private static bool IsSelfSigned(X509Certificate2 certificate)
            => certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);
    }
}
