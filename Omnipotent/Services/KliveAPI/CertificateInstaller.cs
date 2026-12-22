using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using DSharpPlus;
using DSharpPlus.Entities;
using Microsoft.AspNetCore.Components.Web;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using System.Globalization;
using System.Management;
using System.Management.Automation;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using static System.Net.WebRequestMethods;

namespace Omnipotent.Services.KliveAPI
{
    public class CertificateInstaller
    {
        KliveAPI parent;
        public static string saveDir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KlivesAPICertificateDirectory);
        public static string pemSaveDir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KlivesACMEAPICertificateDirectory);
        public string rootAuthorityCrtPath;
        // Which certificate serves, by the name PfxStore knows it under (it may open a copy beside it).
        public string rootAuthorityPfxPath;
        public string myGatewayCrtPath = Path.Combine(saveDir, "KliveAPIGateway.crt");
        public string myGatewayPfxPath = Path.Combine(saveDir, "KliveAPIGateway.pfx");
        public string myPemPath = Path.Combine(pemSaveDir, "klivedev.gmail.com(klive.dev).txt");


        public string pretendPearX1path = Path.Combine(pemSaveDir, "isrg_root_x1.pem");
        public string pretendPearX1URL = "https://letsencrypt.org/certs/isrgrootx1.pem";

        private readonly string directory;
        private readonly string productionPfxPath;
        private readonly string localPfxPath;
        // When the last Let's Encrypt order started. Survives restarts, so a restart does not
        // send Klives the DNS prompts again while an earlier attempt is unanswered or just failed.
        private readonly string lastAcmeAttemptPath;

        private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);
        private static readonly TimeSpan AcmeRetryInterval = TimeSpan.FromHours(24);
        private static readonly TimeSpan RenewalCheckInterval = TimeSpan.FromHours(24);
        // The order asks Klives on Discord, so give the bot and notifications a moment to start.
        internal static TimeSpan FirstRenewalCheckDelay = TimeSpan.FromMinutes(2);
        private const string HttpSysAppId = "{86476d42-f4f3-48f5-9367-ff60f2ed2cdc}";

        // KliveAPI makes a new installer on every start; one renewal loop serves the process
        // and always acts on the newest installer, whose path KliveAPI reads.
        private static int renewalLoopStarted;
        private static int acmeOrderRunning;
        internal static volatile CertificateInstaller? currentInstaller;
        // Released by a start that finds the loop already running, and by an order whose certificate could not
        // be put on :443 at once, so neither is left waiting for the daily check.
        private static readonly SemaphoreSlim renewalWake = new(0, 1);

        // What this class does to Windows and Let's Encrypt, replaceable in tests.
        internal bool onServer = OmniPaths.CheckIfOnServer();
        internal X509KeyStorageFlags bindKeyFlags = X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet; // MachineKeySet: http.sys must reach the key
        internal Func<string, string> netsh = arguments => ExistentialBotUtilities.SendTerminalCommand("netsh", arguments);
        internal Action<X509Certificate2> addToMachineStore = AddToMachineStore;
        internal Func<X509Certificate2Collection> machineStoreCertificates = ReadMachineStore;
        internal Func<Task<bool>> placeOrder;

        public CertificateInstaller(KliveAPI service) : this(service, saveDir) { }

        internal CertificateInstaller(KliveAPI service, string directory)
        {
            parent = service;
            this.directory = directory;
            productionPfxPath = Path.Combine(directory, "KliveAPI.pfx");
            localPfxPath = Path.Combine(directory, "KliveAPILocal.pfx");
            lastAcmeAttemptPath = Path.Combine(directory, "KliveAPIAcmeLastAttempt.txt");
            rootAuthorityCrtPath = Path.Combine(directory, "KliveAPI.crt");
            rootAuthorityPfxPath = productionPfxPath;
            placeOrder = InstallProductionCert;
        }

        private bool UsesAcme => onServer && OmniPaths.useACMECert;

        public async Task<bool> IsCertbotInstalled()
        {
            var powershell = PowerShell.Create();
            powershell.AddScript("certbot --help");
            var result = (await powershell.InvokeAsync()).ToList();
            return result.Any();
        }
        public async Task InstallCertBot()
        {
            const string url = "https://github.com/certbot/certbot/releases/tag/v2.11.0";

        }
        public async Task<bool> IsCertificateCreated()
        {
            if (!UsesAcme) return PfxStore.Exists(rootAuthorityPfxPath);

            // A Let's Encrypt certificate that loads is used even near or past expiry: the
            // listener opens on it at once and the renewal runs in the background.
            using X509Certificate2? production = OpenProductionCertificate(X509KeyStorageFlags.EphemeralKeySet, out Exception? fault);
            if (production == null)
            {
                if (PfxStore.Exists(productionPfxPath))
                    _ = parent.ServiceLogError(fault ?? new CryptographicException("It opens with neither the generated password nor the old one."),
                        "KliveAPI.pfx exists but could not be opened; serving on the local certificate for now.");
                return false;
            }
            StartRenewalLoop();
            return true;
        }
        public async Task CreateInstallCert(int expDateYears, string issuedBy)
        {
            if (UsesAcme)
            {
                // No usable Let's Encrypt certificate: serve on the local one now and order the
                // real one in the background, so the API never waits on a Discord answer to open.
                DateTime? localNotAfter = parent.pfxStore.NotAfterUtc(localPfxPath, out _);
                if (localNotAfter != null && localNotAfter.Value > DateTime.UtcNow)
                {
                    rootAuthorityCrtPath = Path.Combine(directory, "KliveAPILocal.crt");
                    rootAuthorityPfxPath = localPfxPath;
                    parent.ServiceLog("Serving on the local certificate until a Let's Encrypt certificate is issued.");
                }
                else
                {
                    await InstallLocalCert(expDateYears, parent.pfxStore.GetPassword(), issuedBy);
                }
                StartRenewalLoop();
            }
            else
            {
                await InstallLocalCert(expDateYears, parent.pfxStore.GetPassword(), issuedBy);
            }
        }

        /// <summary>The certificate :443 and the mail server should present, or null when there is none yet.</summary>
        internal X509Certificate2? OpenServingCertificate(X509KeyStorageFlags flags)
        {
            if (UsesAcme && rootAuthorityPfxPath == productionPfxPath)
            {
                X509Certificate2? production = OpenProductionCertificate(flags, out _);
                if (production != null) return production;
            }
            return PfxStore.Exists(rootAuthorityPfxPath) ? parent.pfxStore.Open(rootAuthorityPfxPath, flags) : null;
        }

        /// <summary>
        /// The Let's Encrypt certificate, or null. Normally the saved PFX. When that does not open, or is due
        /// for renewal, a certificate for the domain that Windows still has installed and that expires later is
        /// used instead: every certificate :443 ever served is there, so a lost PFX password does not put the
        /// site on a self-signed certificate. <paramref name="fault"/> is as for <see cref="PfxStore.NotAfterUtc"/>.
        /// </summary>
        private X509Certificate2? OpenProductionCertificate(X509KeyStorageFlags flags, out Exception? fault)
        {
            X509Certificate2? saved = parent.pfxStore.TryOpen(productionPfxPath, flags, out fault);
            if (!NeedsRenewal(saved?.NotAfter.ToUniversalTime(), DateTime.UtcNow)) return saved;
            X509Certificate2? installed = FindInstalledCertificate(ref fault);
            if (installed == null || installed.NotAfter <= saved?.NotAfter)
            {
                installed?.Dispose();
                return saved;
            }
            saved?.Dispose();
            return installed;
        }

        private X509Certificate2? FindInstalledCertificate(ref Exception? fault)
        {
            try
            {
                return machineStoreCertificates()
                    .Where(c => c.HasPrivateKey && c.NotBefore <= DateTime.Now && c.NotAfter > DateTime.Now
                        && !c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData) // not self-signed
                        && c.MatchesHostname(KliveAPI.domainName))
                    .OrderByDescending(c => c.NotAfter)
                    .FirstOrDefault(HasWorkingKey);
            }
            catch (Exception ex)
            {
                fault ??= ex;
                parent.ServiceLogError(ex, "The certificates installed in Windows could not be read.");
                return null;
            }
        }

        private static bool HasWorkingKey(X509Certificate2 certificate)
        {
            try
            {
                using ECDsa? ecdsa = certificate.GetECDsaPrivateKey();
                if (ecdsa != null) return ecdsa.SignHash(new byte[32]).Length > 0;
                using RSA? rsa = certificate.GetRSAPrivateKey();
                return rsa != null && rsa.SignHash(new byte[32], HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).Length > 0;
            }
            catch (CryptographicException) { return false; }
        }

        private static X509Certificate2Collection ReadMachineStore()
        {
            using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates;
        }

        private static void AddToMachineStore(X509Certificate2 certificate)
        {
            using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            store.Add(certificate);
        }

        private void StartRenewalLoop()
        {
            currentInstaller = this;
            if (Interlocked.Exchange(ref renewalLoopStarted, 1) == 1)
            {
                WakeRenewalLoop();
                return;
            }
            _ = Task.Run(async () =>
            {
                await Task.Delay(FirstRenewalCheckDelay);
                TimeSpan retry = FirstRenewalCheckDelay;
                while (true)
                {
                    CertificateInstaller? installer = currentInstaller;
                    bool settled = false;
                    try
                    {
                        settled = installer == null || await installer.CheckCertificateAsync();
                    }
                    catch (Exception ex)
                    {
                        _ = installer!.parent.ServiceLogError(ex, "Let's Encrypt renewal check failed.");
                    }
                    // A check that could not finish is repeated soon, then less and less often.
                    TimeSpan wait = settled || retry > RenewalCheckInterval ? RenewalCheckInterval : retry;
                    retry = settled ? FirstRenewalCheckDelay : wait * 2;
                    if (await renewalWake.WaitAsync(wait))
                    {
                        retry = FirstRenewalCheckDelay;
                        await Task.Delay(FirstRenewalCheckDelay); // a start that asked is still binding
                    }
                }
            });
        }

        private static void WakeRenewalLoop()
        {
            try { renewalWake.Release(); } catch (SemaphoreFullException) { }
        }

        /// <summary>
        /// Makes sure :443 serves the Let's Encrypt certificate when there is one, and starts an order in the
        /// background when there is none or it expires within <see cref="RenewBefore"/>. Never waits for the
        /// order, which can take days to be answered. Returns false when it should be repeated soon.
        /// </summary>
        internal async Task<bool> CheckCertificateAsync()
        {
            DateTime? notAfter = null;
            Exception? fault;
            bool bound = true;
            using (X509Certificate2? production = OpenProductionCertificate(X509KeyStorageFlags.EphemeralKeySet, out fault))
            {
                if (production != null)
                {
                    notAfter = production.NotAfter.ToUniversalTime();
                    try { ServeProductionCertificate(production.Thumbprint); }
                    catch (Exception ex)
                    {
                        // Must not stand in the way of a renewal that is due.
                        _ = parent.ServiceLogError(ex, "The Let's Encrypt certificate could not be bound; trying again shortly.");
                        bound = false;
                    }
                }
            }
            if (!NeedsRenewal(notAfter, DateTime.UtcNow)) return bound;

            if (fault != null)
            {
                _ = parent.ServiceLogError(fault, "KliveAPI.pfx or its password cannot be read right now; no certificate is ordered because of that. Trying again shortly.");
                return false;
            }
            if (!OrderAllowed(ReadLastAcmeAttemptUtc(), DateTime.UtcNow)) return bound;

            if (Interlocked.Exchange(ref acmeOrderRunning, 1) == 1) return bound;
            try
            {
                // Now rather than when saving, so a password fault cannot waste an answered order.
                parent.pfxStore.GetPassword();
                WriteLastAcmeAttemptUtc(DateTime.UtcNow);
            }
            catch
            {
                Volatile.Write(ref acmeOrderRunning, 0);
                throw;
            }
            parent.ServiceLog(notAfter == null
                ? "No Let's Encrypt certificate: ordering one in the background."
                : $"Let's Encrypt certificate expires {notAfter.Value:u}: renewing in the background.");
            _ = Task.Run(OrderAsync);
            return bound;
        }

        private async Task OrderAsync()
        {
            try
            {
                if (await placeOrder())
                {
                    await ServeNewCertificateAsync();
                }
                else
                {
                    parent.ServiceLog($"No Let's Encrypt certificate this time; trying again in {AcmeRetryInterval.TotalHours:0} hours.");
                }
            }
            catch (Exception ex)
            {
                _ = parent.ServiceLogError(ex, "Let's Encrypt order failed; the current certificate keeps serving.");
            }
            finally
            {
                Volatile.Write(ref acmeOrderRunning, 0);
            }
        }

        private async Task ServeNewCertificateAsync()
        {
            bool settled = false;
            try
            {
                // KliveAPI may have restarted, with a new installer, while the order was waiting.
                settled = await (currentInstaller ?? this).CheckCertificateAsync();
            }
            catch (Exception ex)
            {
                _ = parent.ServiceLogError(ex, "The new Let's Encrypt certificate is saved but could not be put on :443 yet; trying again shortly.");
            }
            if (!settled) WakeRenewalLoop();
        }

        internal static bool NeedsRenewal(DateTime? notAfterUtc, DateTime utcNow)
            => notAfterUtc == null || notAfterUtc.Value - utcNow <= RenewBefore;

        internal static bool OrderAllowed(DateTime? lastAttemptUtc, DateTime utcNow)
            => lastAttemptUtc == null || utcNow - lastAttemptUtc.Value >= AcmeRetryInterval;

        /// <summary>Binds the Let's Encrypt certificate unless :443 has it already, and hands it to GetServerCertificate.</summary>
        private void ServeProductionCertificate(string thumbprint)
        {
            if (!IsBound(thumbprint)) BindProductionCertificate();
            rootAuthorityCrtPath = Path.Combine(directory, "KliveAPI.crt");
            rootAuthorityPfxPath = productionPfxPath;
        }

        private DateTime? ReadLastAcmeAttemptUtc()
        {
            try
            {
                if (!System.IO.File.Exists(lastAcmeAttemptPath)) return null;
                string text = System.IO.File.ReadAllText(lastAcmeAttemptPath).Trim();
                return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime t)
                    ? t.ToUniversalTime() : null;
            }
            catch
            {
                return null;
            }
        }

        private void WriteLastAcmeAttemptUtc(DateTime utc)
        {
            string tmp = lastAcmeAttemptPath + ".tmp";
            System.IO.File.WriteAllText(tmp, utc.ToString("o", CultureInfo.InvariantCulture));
            System.IO.File.Move(tmp, lastAcmeAttemptPath, overwrite: true);
        }

        private static string Binding => $"hostnameport={KliveAPI.domainName}:{KliveAPI.apiPORT}";

        private bool IsBound(string thumbprint) => netsh($"http show sslcert {Binding}").Contains(thumbprint, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Points the klive.dev:443 http.sys binding at the Let's Encrypt certificate. Updated in place, so
        /// a failure leaves the current certificate bound; throws when the new one did not take.
        /// </summary>
        private void BindProductionCertificate()
        {
            using X509Certificate2 certificate = OpenProductionCertificate(bindKeyFlags, out Exception? fault)
                ?? throw new InvalidOperationException("The Let's Encrypt certificate could not be opened to bind it.", fault);
            addToMachineStore(certificate);
            string arguments = $"{Binding} certhash={certificate.Thumbprint} appid={HttpSysAppId} certstorename=MY";

            string output = netsh($"http update sslcert {arguments}");
            // Update needs an existing binding; add covers there being none.
            if (!IsBound(certificate.Thumbprint))
            {
                output += netsh($"http add sslcert {arguments}");
                if (!IsBound(certificate.Thumbprint)) throw new InvalidOperationException($"Could not bind the Let's Encrypt certificate to {Binding}: {output.Trim()}");
            }
            parent.ServiceLog($"Bound the Let's Encrypt certificate (expires {certificate.NotAfter.ToUniversalTime():u}) to {Binding}.");
        }

        public async Task InstallLocalCert(int expDateYears, string password, string issuedBy)
        {
            // Create/install certificate
            using (var powerShell = System.Management.Automation.PowerShell.Create())
            {
                var notAfter = DateTime.Now.AddYears(expDateYears).ToLongDateString();
                var assemPath = Assembly.GetCallingAssembly().Location;
                var fileInfo = new FileInfo(assemPath);
                // This adds certificate to Personal and Intermediate Certification Authority
                var rootAuthorityName = "KliveAPI";
                string rootFriendlyName = "Klive API";
                rootAuthorityCrtPath = Path.Combine(directory, "KliveAPILocal.crt");
                rootAuthorityPfxPath = localPfxPath;

                System.IO.File.Create(rootAuthorityCrtPath).Close();
                System.IO.File.Create(rootAuthorityPfxPath).Close();
                System.IO.File.Create(myGatewayCrtPath).Close();
                System.IO.File.Create(myGatewayPfxPath).Close();

                // Create the root certificate
                var rootAuthorityScript =
                    $"$rootAuthority = New-SelfSignedCertificate" +
                    $" -DnsName '{rootAuthorityName}'" +
                    $" -NotAfter '{notAfter}'" +
                    $" -CertStoreLocation cert:\\LocalMachine\\My" +
                    $" -FriendlyName '{rootFriendlyName}'" +
                    $" -KeyUsage DigitalSignature,CertSign";
                powerShell.AddScript(rootAuthorityScript);

                // Export CRT file
                var exportAuthorityCrtScript =
                    $"$rootAuthorityPath = 'cert:\\localMachine\\my\\' + $rootAuthority.thumbprint;" +
                    $"Export-Certificate" +
                    $" -Cert $rootAuthorityPath" +
                    $" -FilePath {rootAuthorityCrtPath}";
                powerShell.AddScript(exportAuthorityCrtScript);

                // Export PFX file
                var exportAuthorityPfxScript =
                    $"$pwd = ConvertTo-SecureString -String '{password}' -Force -AsPlainText;" +
                    $"Export-PfxCertificate" +
                    $" -Cert $rootAuthorityPath" +
                    $" -FilePath '{rootAuthorityPfxPath}'" +
                    $" -Password $pwd";
                powerShell.AddScript(exportAuthorityPfxScript);

                // Create the self-signed certificate, signed using the above certificate
                var gatewayAuthorityName = "KliveAPIService";
                var gatewayFriendlyName = "Klive API Service";
                var gatewayAuthorityScript =
                    $"$rootcert = ( Get-ChildItem -Path $rootAuthorityPath );" +
                    $"$gatewayCert = New-SelfSignedCertificate" +
                    $" -DnsName '{gatewayAuthorityName}'" +
                    $" -NotAfter '{notAfter}'" +
                    $" -certstorelocation cert:\\localmachine\\my" +
                    $" -Signer $rootcert" +
                    $" -FriendlyName '{gatewayFriendlyName}'" +
                    $" -KeyUsage KeyEncipherment,DigitalSignature";
                powerShell.AddScript(gatewayAuthorityScript);

                // Export new certificate public key as a CRT file
                var exportCrtScript =
                    $"$gatewayCertPath = 'cert:\\localMachine\\my\\' + $gatewayCert.thumbprint;" +
                    $"Export-Certificate" +
                    $" -Cert $gatewayCertPath" +
                    $" -FilePath {myGatewayCrtPath}";
                powerShell.AddScript(exportCrtScript);

                // Export the new certificate as a PFX file
                var exportPfxScript =
                    $"Export-PfxCertificate" +
                    $" -Cert $gatewayCertPath" +
                    $" -FilePath {myGatewayPfxPath}" +
                    $" -Password $pwd"; // Use the previous password
                powerShell.AddScript(exportPfxScript);



                var output = await powerShell.InvokeAsync();

                parent.ServiceLog("Created and installed certificate.");
            }
        }
        /// <summary>
        /// Runs the Let's Encrypt DNS-01 order (asking Klives on Discord to add the TXT record)
        /// and saves KliveAPI.pfx. Returns false when no certificate was issued; the caller keeps
        /// serving on whatever certificate is bound.
        /// </summary>
        private async Task<bool> InstallProductionCert()
        {
            try { await CheckPretendPearExists(); }
            catch (Exception ex) { await parent.ServiceLogError(ex, "Could not download the ISRG root certificate."); }

            IAccountContext account = null;
            AcmeContext acme = null;

            if (!System.IO.File.Exists(myPemPath))
            {
                parent.ServiceLog("Creating ACME account and context.");
                acme = new AcmeContext(WellKnownServers.LetsEncryptV2);
                account = await acme.NewAccount("klivesdev@gmail.com", true);

                // Save the account key for later use
                var pemKey = acme.AccountKey.ToPem();

                await parent.GetDataHandler().WriteToFile(myPemPath, pemKey);
                parent.ServiceLog("Done making ACME account and context.");
            }
            else
            {
                try
                {
                    parent.ServiceLog("Loading ACME account and context from file.");
                    string pem = await parent.GetDataHandler().ReadDataFromFile(myPemPath);

                    // Load the saved account key
                    var accountKey = KeyFactory.FromPem(pem);
                    acme = new AcmeContext(WellKnownServers.LetsEncryptV2, accountKey);
                    account = await acme.Account();
                    parent.ServiceLog("Done loading ACME account and context.");
                }
                catch (Exception ex)
                {
                    await parent.ServiceLogError(ex, "Asking Klives on what to do next.");
                    Dictionary<string, ButtonStyle> dict = new Dictionary<string, ButtonStyle>
                        {
                            {"Yes", ButtonStyle.Primary },
                            {"No", ButtonStyle.Danger },
                        };
                    string resp = (string)await parent.ExecuteServiceMethod<Omnipotent.Services.Notifications.NotificationsService>("SendButtonsPromptToKlivesDiscord", "Error loading PEM key for Let's Encrypt.",
                        "Should I delete the existing PEM key and create another?", dict, TimeSpan.FromDays(7));
                    if (resp == "Yes")
                    {
                        System.IO.File.Delete(myPemPath);
                        return await InstallProductionCert();
                    }
                    else
                    {
                        return false;
                    }
                }
            }

            //Order
            parent.ServiceLog("Creating ACME order.");
            //string pathOfOrder = Path.Combine(OmniPaths.GlobalPaths.KlivesACMEAPICertificateDirectory, "currentActiveChallenge.txt");

            IChallengeContext dnsChallenge = null;
            IOrderContext order = await acme.NewOrder(new[] { "klive.dev" });
            parent.ServiceLog("Creating new ACME challenge.");
            var authz = (await order.Authorizations()).First();
            dnsChallenge = await authz.Dns();
            var dnsTxt = acme.AccountKey.DnsTxt(dnsChallenge.Token);
            parent.ServiceLog("Getting Klives to fulfill DNS record.");

            //Get Klives to confirm
            try
            {
                Dictionary<string, ButtonStyle> dict = new Dictionary<string, ButtonStyle>
                        {
                            {"Done", ButtonStyle.Primary },
                        };
                string addedDNSText = (string)await parent.ExecuteServiceMethod<Omnipotent.Services.Notifications.NotificationsService>("SendButtonsPromptToKlivesDiscord", $"Add a DNS record to {KliveAPI.domainName}.",
                    "Please add a new DNS record so that Omnipotent can solve this challenge and acquire the certificate needed for HTTPS.\n" +
                    $"Ensure that there is an A record with IP {await GetPublicIpAddress()} (public IP address)."+
                    ""+
                    "Type: TXT\n" +
                    $"Name: _acme-challenge.{KliveAPI.domainName}\n" +
                    $"Value: {dnsTxt}", dict, TimeSpan.FromDays(7));
                parent.ServiceLog("Klives has done creating the DNS record.");
            }
            catch (TimeoutException ex)
            {
                return false;
            }

            //Wait for DNS to propagate
            await parent.ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", "Waiting 1 hour for DNS to propagate...");

            //Ask Klives if to wait for DNS to propagate
            try
            {
                Dictionary<string, ButtonStyle> dict = new Dictionary<string, ButtonStyle>
                        {
                            {"Yes, wait 1 hour.", ButtonStyle.Primary },
                            {"No, don't wait.", ButtonStyle.Primary }
                        };
                string addedDNSText = (string)await parent.ExecuteServiceMethod<Omnipotent.Services.Notifications.NotificationsService>("SendButtonsPromptToKlivesDiscord", $"Should I wait 1 hour for DNS to propagate?",
                    $"Click No if the dns TXT value '{dnsTxt}' is already propagated.", dict, TimeSpan.FromDays(7));
                if (addedDNSText == "Yes, wait 1 hour.")
                {
                    parent.ServiceLog("Klives has chosen to wait 1 hour for the DNS to propagate.");
                    await Task.Delay(TimeSpan.FromHours(1));
                }
            }
            catch (TimeoutException ex)
            {
                return false;
            }

            //Validate
            parent.ServiceLog("Validating that challenge is solved.");
            await parent.ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", "Validating Challenge for KliveAPI...");
            var challengeResult = await dnsChallenge.Validate();

            //challengeResult.Status.Value always returns "pending" for some reason, so we have to wait for it to change
            await Task.Delay(TimeSpan.FromSeconds(30));

            challengeResult = await dnsChallenge.Resource();

            var attempts = 30;

            while (attempts > 0 && (challengeResult.Status == ChallengeStatus.Pending || challengeResult.Status == ChallengeStatus.Processing))
            {
                challengeResult = await dnsChallenge.Resource();
                await Task.Delay(5000);
                attempts--;
            }

            if (challengeResult.Status == Certes.Acme.Resource.ChallengeStatus.Invalid)
            {
                await parent.ServiceLogError(new Exception("DNS challenge failed to validate."));
                await parent.ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", "DNS challenge failed to validate...");
                return false;
            }
            else if (challengeResult.Status == Certes.Acme.Resource.ChallengeStatus.Valid)
            {
                try
                {
                    parent.ServiceLog("Challenge is solved, creating certificate.");
                    await parent.ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", "Challenge is solved, creating certificate.");

                    //Generate certificate
                    var privateKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
                    var cert = await order.Generate(new CsrInfo
                    {
                        CountryName = "UK",
                        State = "NoState",
                        Locality = "London",
                        Organization = "KlivesManagement",
                        OrganizationUnit = "Klives",
                        CommonName = "klive.dev",
                    }, privateKey);

                    var pfxBuilder = cert.ToPfx(privateKey);

                    // Add the issuer certificate to the PFX builder
                    //var issuerCertBytes = await System.IO.File.ReadAllBytesAsync(pretendPearX1path);
                    //pfxBuilder.AddIssuer(issuerCertBytes);

                    parent.pfxStore.Save(productionPfxPath, password => pfxBuilder.Build("klive.devKliveAPI", password));
                    parent.ServiceLog("ACME Certificate created for " + KliveAPI.domainName);
                    try { await parent.ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", "ACME Certificate created for !" + KliveAPI.domainName); }
                    catch { /* the certificate is saved; a missed message must not stop it being bound */ }
                    return true;
                }
                catch (Exception ex)
                {
                    await parent.ServiceLogError(ex);
                    return false;
                }
            }
            else
            {
                await parent.ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", $"ACME challenge validation was neither valid or invalid?? Challenge Info:\n{JsonConvert.SerializeObject(challengeResult)}");
                parent.ServiceLog($"ACME challenge validation was neither valid or invalid?? Challenge Info:\n{JsonConvert.SerializeObject(challengeResult)}");
                return false;
            }
        }

        public async Task CheckPretendPearExists()
        {
            if (System.IO.File.Exists(pretendPearX1path))
            {
                return;
            }
            else
            {
                parent.ServiceLog("Downloading Pretend Pear X1 certificate.");
                WebClient hc = new();
                await hc.DownloadFileTaskAsync(new Uri(pretendPearX1URL), pretendPearX1path);
                parent.ServiceLog("Downloaded Pretend Pear X1 certificate.");
            }
        }

        public static async Task<string> GetPublicIpAddress()
        {
            using (HttpClient client = new HttpClient())
            {
                try
                {
                    // Request API to get public IP
                    HttpResponseMessage response = await client.GetAsync("https://api.ipify.org?format=json");
                    response.EnsureSuccessStatusCode();

                    // Parse the returned JSON response
                    string jsonResponse = await response.Content.ReadAsStringAsync();
                    JObject jsonObject = JObject.Parse(jsonResponse);

                    // Extract IP address
                    return jsonObject["ip"].ToString();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error: " + ex.Message);
                    return null;
                }
            }
        }
    }
}