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
        public string rootAuthorityCrtPath = Path.Combine(saveDir, "KliveAPI.crt");
        public string rootAuthorityPfxPath = Path.Combine(saveDir, "KliveAPI.pfx");
        public string myGatewayCrtPath = Path.Combine(saveDir, "KliveAPIGateway.crt");
        public string myGatewayPfxPath = Path.Combine(saveDir, "KliveAPIGateway.pfx");
        public string myPemPath = Path.Combine(pemSaveDir, "klivedev.gmail.com(klive.dev).txt");


        public string pretendPearX1path = Path.Combine(pemSaveDir, "isrg_root_x1.pem");
        public string pretendPearX1URL = "https://letsencrypt.org/certs/isrgrootx1.pem";

        private static readonly string productionPfxPath = Path.Combine(saveDir, "KliveAPI.pfx");
        private static readonly string localPfxPath = Path.Combine(saveDir, "KliveAPILocal.pfx");
        // When the last Let's Encrypt order started. Survives restarts, so a restart does not
        // send Klives the DNS prompts again while an earlier attempt is unanswered or just failed.
        private static readonly string lastAcmeAttemptPath = Path.Combine(saveDir, "KliveAPIAcmeLastAttempt.txt");

        private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);
        private static readonly TimeSpan AcmeRetryInterval = TimeSpan.FromHours(24);
        private static readonly TimeSpan RenewalCheckInterval = TimeSpan.FromHours(24);
        // The order asks Klives on Discord, so give the bot and notifications a moment to start.
        private static readonly TimeSpan FirstRenewalCheckDelay = TimeSpan.FromMinutes(2);
        private const string HttpSysAppId = "{86476d42-f4f3-48f5-9367-ff60f2ed2cdc}";

        // KliveAPI makes a new installer on every start; one renewal loop serves the process
        // and always acts on the newest installer, whose path KliveAPI reads.
        private static int renewalLoopStarted;
        private static int acmeOrderRunning;
        private static volatile CertificateInstaller? currentInstaller;
        // A saved Let's Encrypt certificate that :443 is not serving yet; retried daily.
        private static volatile bool productionBindPending;

        private string pfxPassword = "klives";

        public CertificateInstaller(KliveAPI service)
        {
            parent = service;
        }

        private static bool UsesAcme => OmniPaths.CheckIfOnServer() && OmniPaths.useACMECert;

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
            if (!UsesAcme) return System.IO.File.Exists(rootAuthorityPfxPath);

            // A Let's Encrypt certificate that loads is used even near or past expiry: the
            // listener opens on it at once and the renewal runs in the background.
            if (ReadNotAfterUtc(productionPfxPath, pfxPassword) == null) return false;
            StartRenewalLoop();
            return true;
        }
        public async Task CreateInstallCert(int expDateYears, string password, string issuedBy)
        {
            pfxPassword = password;
            if (UsesAcme)
            {
                // No usable Let's Encrypt certificate: serve on the local one now and order the
                // real one in the background, so the API never waits on a Discord answer to open.
                DateTime? localNotAfter = ReadNotAfterUtc(localPfxPath, password);
                if (localNotAfter != null && localNotAfter.Value > DateTime.UtcNow)
                {
                    rootAuthorityCrtPath = Path.Combine(saveDir, "KliveAPILocal.crt");
                    rootAuthorityPfxPath = localPfxPath;
                    parent.ServiceLog("Serving on the local certificate until a Let's Encrypt certificate is issued.");
                }
                else
                {
                    await InstallLocalCert(expDateYears, password, issuedBy);
                }
                StartRenewalLoop();
            }
            else
            {
                await InstallLocalCert(expDateYears, password, issuedBy);
            }
        }

        /// <summary>The certificate's expiry in UTC, or null when the PFX is missing or does not load.</summary>
        internal static DateTime? ReadNotAfterUtc(string pfxPath, string password)
        {
            try
            {
                if (!System.IO.File.Exists(pfxPath)) return null;
                using var cert = new X509Certificate2(pfxPath, password, X509KeyStorageFlags.EphemeralKeySet);
                return cert.NotAfter.ToUniversalTime();
            }
            catch
            {
                return null;
            }
        }

        private void StartRenewalLoop()
        {
            currentInstaller = this;
            if (Interlocked.Exchange(ref renewalLoopStarted, 1) == 1) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(FirstRenewalCheckDelay);
                while (true)
                {
                    CertificateInstaller? installer = currentInstaller;
                    try
                    {
                        if (installer != null) await installer.RenewIfDueAsync();
                    }
                    catch (Exception ex)
                    {
                        try { await installer!.parent.ServiceLogError(ex, "Let's Encrypt renewal check failed."); } catch { }
                    }
                    await Task.Delay(RenewalCheckInterval);
                }
            });
        }

        /// <summary>
        /// Orders a Let's Encrypt certificate when there is none or it expires within
        /// <see cref="RenewBefore"/>, then binds it on :443 while the current one keeps serving.
        /// </summary>
        private async Task RenewIfDueAsync()
        {
            DateTime? notAfter = ReadNotAfterUtc(productionPfxPath, pfxPassword);
            if (!NeedsRenewal(notAfter, DateTime.UtcNow))
            {
                if (productionBindPending || rootAuthorityPfxPath != productionPfxPath) ServeProductionCertificate();
                return;
            }
            if (!OrderAllowed(ReadLastAcmeAttemptUtc(), DateTime.UtcNow)) return;

            if (Interlocked.Exchange(ref acmeOrderRunning, 1) == 1) return;
            try
            {
                WriteLastAcmeAttemptUtc(DateTime.UtcNow);
                parent.ServiceLog(notAfter == null
                    ? "No Let's Encrypt certificate: ordering one in the background."
                    : $"Let's Encrypt certificate expires {notAfter.Value:u}: renewing in the background.");

                bool issued;
                try
                {
                    issued = await InstallProductionCert(pfxPassword);
                }
                catch (Exception ex)
                {
                    await parent.ServiceLogError(ex, "Let's Encrypt order failed; the current certificate keeps serving.");
                    issued = false;
                }

                if (issued)
                {
                    productionBindPending = true;
                    ServeProductionCertificate();
                }
                else
                {
                    parent.ServiceLog($"No Let's Encrypt certificate this time; trying again in {AcmeRetryInterval.TotalHours:0} hours.");
                }
            }
            finally
            {
                Volatile.Write(ref acmeOrderRunning, 0);
            }
        }

        internal static bool NeedsRenewal(DateTime? notAfterUtc, DateTime utcNow)
            => notAfterUtc == null || notAfterUtc.Value - utcNow <= RenewBefore;

        internal static bool OrderAllowed(DateTime? lastAttemptUtc, DateTime utcNow)
            => lastAttemptUtc == null || utcNow - lastAttemptUtc.Value >= AcmeRetryInterval;

        /// <summary>Binds the saved Let's Encrypt certificate and hands it to GetServerCertificate.</summary>
        private void ServeProductionCertificate()
        {
            BindCertificate(productionPfxPath);
            productionBindPending = false;
            // KliveAPI may have restarted, with a new installer, while the order was waiting.
            CertificateInstaller target = currentInstaller ?? this;
            target.rootAuthorityCrtPath = Path.Combine(saveDir, "KliveAPI.crt");
            target.rootAuthorityPfxPath = productionPfxPath;
        }

        private static DateTime? ReadLastAcmeAttemptUtc()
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

        private static void WriteLastAcmeAttemptUtc(DateTime utc)
        {
            string tmp = lastAcmeAttemptPath + ".tmp";
            System.IO.File.WriteAllText(tmp, utc.ToString("o", CultureInfo.InvariantCulture));
            System.IO.File.Move(tmp, lastAcmeAttemptPath, overwrite: true);
        }

        /// <summary>
        /// Points the klive.dev:443 http.sys binding at the PFX. Updated in place, so a failure
        /// leaves the current certificate bound; throws when the new one did not take.
        /// </summary>
        private void BindCertificate(string pfxPath)
        {
            using var certificate = new X509Certificate2(pfxPath, pfxPassword,
                X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet);
            using (var store = new X509Store(StoreName.My, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadWrite);
                store.Add(certificate);
            }
            string binding = $"hostnameport={KliveAPI.domainName}:{KliveAPI.apiPORT}";
            string arguments = $"{binding} certhash={certificate.Thumbprint} appid={HttpSysAppId} certstorename=MY";
            bool IsBound() => ExistentialBotUtilities.SendTerminalCommand("netsh", $"http show sslcert {binding}")
                .Contains(certificate.Thumbprint, StringComparison.OrdinalIgnoreCase);

            string output = ExistentialBotUtilities.SendTerminalCommand("netsh", $"http update sslcert {arguments}");
            // Update needs an existing binding; add covers there being none.
            if (!IsBound())
            {
                output += ExistentialBotUtilities.SendTerminalCommand("netsh", $"http add sslcert {arguments}");
                if (!IsBound()) throw new InvalidOperationException($"Could not bind the Let's Encrypt certificate to {binding}: {output.Trim()}");
            }
            parent.ServiceLog($"Bound the Let's Encrypt certificate (expires {certificate.NotAfter.ToUniversalTime():u}) to {binding}.");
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
                rootAuthorityCrtPath = Path.Combine(saveDir, "KliveAPILocal.crt");
                rootAuthorityPfxPath = Path.Combine(saveDir, "KliveAPILocal.pfx");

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
        private async Task<bool> InstallProductionCert(string password)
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
                        return await InstallProductionCert(password);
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

                    var pfx = pfxBuilder.Build("klive.devKliveAPI", password);
                    // Save .pfx via a temp file, keeping the previous certificate as .bak.
                    string tmpPfx = productionPfxPath + ".tmp";
                    await System.IO.File.WriteAllBytesAsync(tmpPfx, pfx);
                    if (System.IO.File.Exists(productionPfxPath)) System.IO.File.Replace(tmpPfx, productionPfxPath, productionPfxPath + ".bak");
                    else System.IO.File.Move(tmpPfx, productionPfxPath);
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