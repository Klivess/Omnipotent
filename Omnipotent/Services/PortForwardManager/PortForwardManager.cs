using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Profiles;
using Omnipotent.Services.KliveAPI;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Service_Manager;
using Open.Nat;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Services.PortForwardManager
{
    public class PortForwardManager : OmniService
    {
        // UPnP is slow: discovery is an SSDP search with a 4 s budget, and listing the mappings walks
        // the router's table one SOAP call per entry. The admin page polls the list every 10 s, so each
        // poll cost ~2 s of router round trips. The gateway and its table rarely change, so the device
        // is reused and one list snapshot is shared, refreshed in the background once it is older than
        // ListFreshFor, and dropped whenever this service changes a mapping.
        private static readonly TimeSpan ListFreshFor = TimeSpan.FromSeconds(30);
        // Past this age a request waits for a fresh read instead of being shown an old table.
        private static readonly TimeSpan ListMaxStale = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan DeviceReuseFor = TimeSpan.FromMinutes(10);
        private sealed record ListSnapshot(DateTime AsOfUtc, string Json);
        private volatile ListSnapshot? listSnapshot;
        private Task<ListSnapshot>? listRefresh;
        private int listRefreshGeneration;
        // Bumped by every change made here, so a read that started before the change is never
        // published (or shared) as the current table.
        private int listGeneration;
        private readonly object listRefreshLock = new();
        private NatDevice? cachedDevice;
        private DateTime cachedDeviceUtc;
        // One change to the router's table at a time, so nobody acts on the gap while a mapping is replaced.
        private readonly SemaphoreSlim changeLock = new(1, 1);
        // Every forward services have asked for since the start. Most ask once; KAPIReachabilityMonitor asks
        // every minute, and that check also repairs the others when this machine's LAN address has changed.
        private sealed record WantedForward(int PrivatePort, string Description);
        private readonly ConcurrentDictionary<(Open.Nat.Protocol Protocol, int PublicPort), WantedForward> wantedForwards = new();
        // Moves the router refused. They are tried again on every check, but logged and sent to Klives only
        // when the target changes or RefusalRepeatAfter has passed.
        private static readonly TimeSpan RefusalRepeatAfter = TimeSpan.FromHours(6);
        private static readonly TimeSpan NoticeRetryAfter = TimeSpan.FromMinutes(5);
        private sealed class RefusedMove
        {
            public required string Target;
            public DateTime NextLogUtc, NextNoticeUtc;
        }
        private readonly ConcurrentDictionary<(Open.Nat.Protocol Protocol, int PublicPort), RefusedMove> refusedMoves = new();
        internal Func<DateTime> UtcNow = () => DateTime.UtcNow;

        public PortForwardManager()
        {
            name = "PortForwardManager";
            threadAnteriority = ThreadAnteriority.Standard;
        }

        protected override async void ServiceMain()
        {
            try
            {
                await SetupRoutes();
                await ServiceLog("PortForwardManager routes successfully registered.");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error starting PortForwardManager.");
            }
        }

        private async Task SetupRoutes()
        {
            await CreateAPIRoute("/admin/portforwarding/list", HandleListRequest, HttpMethod.Get, SystemPerms.PortForwardingRead);
            await CreateAPIRoute("/admin/portforwarding/add", HandleAddRequest, HttpMethod.Post, SystemPerms.PortForwardingManage);
            await CreateAPIRoute("/admin/portforwarding/delete", HandleDeleteRequest, HttpMethod.Post, SystemPerms.PortForwardingManage);
            await CreateAPIRoute("/admin/portforwarding/edit", HandleEditRequest, HttpMethod.Post, SystemPerms.PortForwardingManage);
        }

        // Returns true if a UPnP-enabled gateway device is present on the network.
        public async Task<bool> IsUpnpAvailable()
        {
            return (await DiscoverDeviceAsync()) != null;
        }

        // Returns the current port mappings on the UPnP device, or null if no device is available.
        public async Task<List<PortMappingModel>?> GetActiveMappings()
        {
            var device = await DiscoverDeviceAsync();
            if (device == null)
            {
                return null;
            }

            var openNatMappings = await device.GetAllMappingsAsync();
            var mappingsList = new List<PortMappingModel>();
            foreach (var mapping in openNatMappings)
            {
                var expirationStr = mapping.Expiration == DateTime.MaxValue || mapping.Lifetime == 0
                    ? "Permanent"
                    : mapping.Expiration.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss UTC");

                mappingsList.Add(new PortMappingModel
                {
                    Protocol = mapping.Protocol == Open.Nat.Protocol.Tcp ? "TCP" : "UDP",
                    PublicPort = mapping.PublicPort,
                    PrivatePort = mapping.PrivatePort,
                    PrivateIp = mapping.PrivateIP?.ToString() ?? string.Empty,
                    Description = mapping.Description ?? string.Empty,
                    LifetimeSeconds = mapping.Lifetime,
                    ExpirationDate = expirationStr
                });
            }
            return mappingsList;
        }

        // Ensures the given public port/protocol is forwarded to the local machine. A mapping that points at
        // another address (this machine's old one after a DHCP change) or another private port is replaced;
        // off the server another address is left alone, since it is probably the live server's.
        // Returns true if the mapping had to be added or repaired, false if it was already right or left
        // alone, no UPnP device is available, or the router refused the repair (logged, and Klives is told).
        // Uses a permanent lifetime (0).
        public async Task<bool> EnsurePortForwarded(int publicPort, int privatePort, string protocol, string description)
        {
            var protocolEnum = protocol.ToUpper() == "UDP" ? Open.Nat.Protocol.Udp : Open.Nat.Protocol.Tcp;
            WantForward(protocolEnum, publicPort, privatePort, description);

            var device = await DiscoverDeviceAsync(reuse: false);
            if (device == null)
            {
                return false;
            }

            return await EnsureOnDeviceAsync(device, protocolEnum, publicPort, GetOwnAddresses(), IPAddress.Parse(GetLocalIPAddress()),
                OmniPaths.CheckIfOnServer(), (message, error) => error == null ? ServiceLog(message) : ServiceLogError(error, message, false), TellKlivesAsync);
        }

        // False when there is no Discord client yet or the message did not go out.
        private async Task<bool> TellKlivesAsync(string message)
        {
            var bot = (await GetServicesByType<KliveBotDiscord>()).FirstOrDefault() as KliveBotDiscord;
            return bot?.Client != null && await bot.SendMessageToKlives(message) != null;
        }

        internal void WantForward(Open.Nat.Protocol protocol, int publicPort, int privatePort, string description)
            => wantedForwards[(protocol, publicPort)] = new WantedForward(privatePort, description);

        private void StopWanting(Open.Nat.Protocol protocol, int publicPort)
        {
            wantedForwards.TryRemove((protocol, publicPort), out _);
            refusedMoves.TryRemove((protocol, publicPort), out _);
        }

        internal async Task<bool> EnsureOnDeviceAsync(NatDevice device, Open.Nat.Protocol protocol, int publicPort,
            IReadOnlyList<(IPAddress Address, IPAddress Mask)> ownAddresses, IPAddress localIp,
            bool moveFromOtherAddresses, Func<string, Exception?, Task> log, Func<string, Task<bool>> tellKlives)
        {
            var notices = new List<(string Text, RefusedMove Refused)>();
            await changeLock.WaitAsync();
            try
            {
                var existingMappings = (await device.GetAllMappingsAsync()).ToList();
                bool isMissing((Open.Nat.Protocol Protocol, int PublicPort) key) => !existingMappings.Any(m => m.PublicPort == key.PublicPort && m.Protocol == key.Protocol);

                // A refused move can end with the forward gone, or Klives removed it on the router to let it be added again.
                foreach (var key in refusedMoves.Keys.Where(k => k != (protocol, publicPort) && isMissing(k)))
                {
                    if (!wantedForwards.TryGetValue(key, out var lost)) continue;
                    try
                    {
                        await device.CreatePortMapAsync(new Open.Nat.Mapping(key.Protocol, localIp, lost.PrivatePort, key.PublicPort, 0, lost.Description));
                        InvalidateList();
                        refusedMoves.TryRemove(key, out _);
                        await log($"Added back port forward {key.Protocol.ToString().ToUpper()} {key.PublicPort} ({lost.Description}).", null);
                    }
                    catch { } // already reported as refused; tried again on the next check
                }

                if (isMissing((protocol, publicPort)))
                {
                    // Removed again while this call waited its turn.
                    if (!wantedForwards.TryGetValue((protocol, publicPort), out var missing)) return false;
                    await device.CreatePortMapAsync(new Open.Nat.Mapping(protocol, localIp, missing.PrivatePort, publicPort, 0, missing.Description));
                    refusedMoves.TryRemove((protocol, publicPort), out _);
                    InvalidateList();
                    return true;
                }

                bool repaired = false;
                foreach (var mapping in existingMappings)
                {
                    var key = (mapping.Protocol, mapping.PublicPort);
                    if (!wantedForwards.TryGetValue(key, out var wanted)) continue;
                    var target = FindRepairTarget(mapping, wanted.PrivatePort, ownAddresses, localIp, moveFromOtherAddresses, out bool isRight);
                    if (isRight) refusedMoves.TryRemove(key, out _);
                    if (target == null) continue;

                    string what = $"{mapping.Protocol.ToString().ToUpper()} {mapping.PublicPort} ({wanted.Description}) from {mapping.PrivateIP}:{mapping.PrivatePort} to {target}:{wanted.PrivatePort}";
                    try
                    {
                        await ReplaceMappingAsync(device, mapping, new Open.Nat.Mapping(mapping.Protocol, target, wanted.PrivatePort, mapping.PublicPort, 0, wanted.Description));
                        refusedMoves.TryRemove(key, out _);
                        await log($"Repaired a port forward that did not reach this machine: moved {what}.", null);
                        if (mapping.Protocol == protocol && mapping.PublicPort == publicPort) repaired = true;
                    }
                    catch (Exception ex)
                    {
                        // Not thrown: one forward the router will not change must not keep the caller from checking the next.
                        string goal = $"{target}:{wanted.PrivatePort}";
                        if (!refusedMoves.TryGetValue(key, out var refused) || refused.Target != goal)
                            refusedMoves[key] = refused = new RefusedMove { Target = goal };
                        var now = UtcNow();
                        if (now >= refused.NextLogUtc)
                        {
                            refused.NextLogUtc = now + RefusalRepeatAfter;
                            await log($"Could not move port forward {what}.", ex);
                        }
                        if (now >= refused.NextNoticeUtc)
                        {
                            refused.NextNoticeUtc = now + NoticeRetryAfter; // until the message is known to have gone out
                            notices.Add(($"- {mapping.Protocol.ToString().ToUpper()} {mapping.PublicPort} ({wanted.Description}) was set to {mapping.PrivateIP}:{mapping.PrivatePort} but should go to {goal}. {ex.Message}", refused));
                        }
                    }
                    finally
                    {
                        InvalidateList();
                    }
                }
                return repaired;
            }
            finally
            {
                changeLock.Release();
                if (notices.Count > 0) _ = SendRefusalNoticeAsync(notices, log, tellKlives);
            }
        }

        private async Task SendRefusalNoticeAsync(List<(string Text, RefusedMove Refused)> notices, Func<string, Exception?, Task> log, Func<string, Task<bool>> tellKlives)
        {
            try
            {
                string message = "The router refused to correct port forwards that do not reach this machine, so these ports may be unreachable from outside. "
                    + "Delete the wrong entries on the router's own page and they are added again within a few minutes:\n" + string.Join("\n", notices.Select(n => n.Text));
                if (message.Length > 1900) message = message[..1900] + "..."; // Discord's limit is 2000
                if (!await tellKlives(message)) return;
                foreach (var (_, refused) in notices) refused.NextNoticeUtc = UtcNow() + RefusalRepeatAfter;
            }
            catch (Exception ex)
            {
                await log("Could not tell Klives about refused port forward repairs.", ex);
            }
        }

        /// <summary>The address a wanted forward has to be moved to, or null when it already reaches this machine
        /// on the right port (isRight) or must be left alone. Any address of this machine counts, so a VPN or
        /// virtual adapter taking the default route never moves a forward that works.</summary>
        internal static IPAddress? FindRepairTarget(Open.Nat.Mapping mapping, int privatePort, IReadOnlyList<(IPAddress Address, IPAddress Mask)> ownAddresses, IPAddress localIp,
            bool moveFromOtherAddresses, out bool isRight)
        {
            isRight = false;
            IPAddress target;
            if (mapping.PrivateIP.Equals(localIp) || ownAddresses.Any(own => own.Address.Equals(mapping.PrivateIP)))
            {
                isRight = mapping.PrivatePort == privatePort;
                if (isRight) return null;
                target = mapping.PrivateIP;
            }
            else
            {
                if (!moveFromOtherAddresses) return null;
                // The address next to the old one is the one on the router's network.
                target = ownAddresses.FirstOrDefault(own => SameSubnet(own.Address, mapping.PrivateIP, own.Mask)).Address ?? localIp;
            }

            // Loopback or 169.254.x.x: this machine has no usable LAN address right now.
            var bytes = target.GetAddressBytes();
            return IPAddress.IsLoopback(target) || (bytes[0] == 169 && bytes[1] == 254) ? null : target;
        }

        private static bool SameSubnet(IPAddress a, IPAddress b, IPAddress mask)
        {
            byte[] left = a.GetAddressBytes(), right = b.GetAddressBytes(), bits = mask.GetAddressBytes();
            if (left.Length != right.Length || left.Length != bits.Length || bits.All(x => x == 0)) return false;
            return !left.Where((_, i) => (left[i] & bits[i]) != (right[i] & bits[i])).Any();
        }

        private static List<(IPAddress Address, IPAddress Mask)> GetOwnAddresses()
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                .Where(addr => addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(addr => (addr.Address, addr.IPv4Mask))
                .ToList();
        }

        /// <summary>Swaps one mapping for another. UPnP cannot change a mapping, so the old one is deleted first;
        /// when the router then refuses the new one, the old one is put back and this throws saying so. Returns
        /// null, or why the old mapping could not be deleted although the new one was created.</summary>
        internal static async Task<string?> ReplaceMappingAsync(NatDevice device, Open.Nat.Mapping oldMapping, Open.Nat.Mapping newMapping)
        {
            string? deleteError = null;
            try
            {
                await device.DeletePortMapAsync(oldMapping);
            }
            catch (Exception ex)
            {
                deleteError = ex.Message;
            }

            try
            {
                await device.CreatePortMapAsync(newMapping);
            }
            catch (Exception createError)
            {
                try
                {
                    await device.CreatePortMapAsync(oldMapping);
                }
                catch (Exception restoreError)
                {
                    if (deleteError != null)
                        throw new InvalidOperationException($"The router refused to remove the old mapping ({deleteError}) and to create the new one ({createError.Message}), so public port {oldMapping.PublicPort} most likely still goes to {oldMapping.PrivateIP}:{oldMapping.PrivatePort}.", createError);
                    throw new InvalidOperationException($"The router refused the new mapping ({createError.Message}) and putting the old one back failed ({restoreError.Message}), so public port {oldMapping.PublicPort} may no longer be forwarded.", createError);
                }
                throw new InvalidOperationException($"The router refused the new mapping ({createError.Message}). The old one is still in place.", createError);
            }
            return deleteError;
        }

        // Returns the gateway's external (public) IP as a string, or null if no UPnP device is available.
        public async Task<string?> GetExternalIPAddress()
        {
            var device = await DiscoverDeviceAsync();
            if (device == null) return null;
            try { return (await device.GetExternalIPAsync())?.ToString(); }
            catch { return null; }
        }

        // Removes a port mapping. Returns true if a device was present and the delete was attempted.
        public async Task<bool> RemovePortForward(int publicPort, string protocol)
        {
            var protocolEnum = protocol.ToUpper() == "UDP" ? Open.Nat.Protocol.Udp : Open.Nat.Protocol.Tcp;
            StopWanting(protocolEnum, publicPort);
            var device = await DiscoverDeviceAsync(reuse: false);
            if (device == null) return false;
            try
            {
                await DeleteForwardAsync(device, new Open.Nat.Mapping(protocolEnum, publicPort, publicPort));
                return true;
            }
            catch { return false; }
        }

        /// <summary>Deletes a mapping and stops wanting it, so no later check adds or moves it. Waits for a
        /// repair in progress, which could otherwise create it again.</summary>
        internal async Task DeleteForwardAsync(NatDevice device, Open.Nat.Mapping mapping)
        {
            await changeLock.WaitAsync();
            try
            {
                StopWanting(mapping.Protocol, mapping.PublicPort);
                await device.DeletePortMapAsync(mapping);
                InvalidateList();
            }
            finally { changeLock.Release(); }
        }

        private async Task<NatDevice?> DiscoverDeviceAsync(bool reuse = true)
        {
            var known = cachedDevice;
            if (reuse && known != null && DateTime.UtcNow - cachedDeviceUtc < DeviceReuseFor) return known;
            try
            {
                var discoverer = new NatDiscoverer();
                using var cts = new CancellationTokenSource(4000); // 4 seconds timeout
                var device = await discoverer.DiscoverDeviceAsync(PortMapper.Upnp, cts);
                cachedDevice = device;
                cachedDeviceUtc = DateTime.UtcNow;
                return device;
            }
            catch (NatDeviceNotFoundException)
            {
                return null;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "UPnP device discovery encountered an error.", false);
                return null;
            }
        }

        private string GetLocalIPAddress()
        {
            try
            {
                using (var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, 0))
                {
                    socket.Connect("8.8.8.8", 65530);
                    if (socket.LocalEndPoint is IPEndPoint endPoint)
                    {
                        return endPoint.Address.ToString();
                    }
                }
            }
            catch
            {
                try
                {
                    foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                            ni.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                        {
                            var ipProps = ni.GetIPProperties();
                            foreach (var addr in ipProps.UnicastAddresses)
                            {
                                if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                                {
                                    return addr.Address.ToString();
                                }
                            }
                        }
                    }
                }
                catch { }
            }
            return "127.0.0.1";
        }

        /// <summary>The router's mapping table as the list route serves it (JSON: success, localIp, externalIp,
        /// mappings[], asOfUtc), from the same snapshot: walked at most every 30 s, refreshed in the background
        /// while younger than 5 min. For services that need to know whether their own forwards exist.</summary>
        public async Task<string> GetMappingSnapshotJson()
        {
            var snapshot = listSnapshot;
            if (snapshot == null || DateTime.UtcNow - snapshot.AsOfUtc > ListMaxStale)
                snapshot = await RefreshListAsync();
            else if (DateTime.UtcNow - snapshot.AsOfUtc > ListFreshFor)
                _ = RefreshInBackgroundAsync();
            return snapshot.Json;
        }

        private async Task HandleListRequest(UserRequest req)
        {
            try
            {
                await req.ReturnResponse(await GetMappingSnapshotJson(), "application/json");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error in HandleListRequest");
                await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = ex.Message }), "application/json", code: HttpStatusCode.InternalServerError);
            }
        }

        private async Task RefreshInBackgroundAsync()
        {
            try { await RefreshListAsync(); }
            catch (Exception ex) { await ServiceLogError(ex, "Refreshing the port mapping list failed; serving the previous list.", false); }
        }

        /// <summary>Single-flight: concurrent callers share one walk of the router's table.</summary>
        private Task<ListSnapshot> RefreshListAsync()
        {
            lock (listRefreshLock)
            {
                int generation = Volatile.Read(ref listGeneration);
                if (listRefresh is { IsCompleted: false } running && listRefreshGeneration == generation) return running;
                var refresh = BuildListSnapshotAsync(generation);
                listRefresh = refresh;
                listRefreshGeneration = generation;
                return refresh;
            }
        }

        private async Task<ListSnapshot> BuildListSnapshotAsync(int generation)
        {
            DateTime asOf = DateTime.UtcNow;
            var localIp = GetLocalIPAddress();
            var device = await DiscoverDeviceAsync();
            object result;
            if (device == null)
            {
                result = new
                {
                    success = false,
                    error = "No UPnP-enabled gateway device was discovered on the network.",
                    localIp,
                    externalIp = "Unknown",
                    mappings = new List<PortMappingModel>(),
                    asOfUtc = asOf,
                };
            }
            else
            {
                IPAddress? externalAddress;
                IEnumerable<Open.Nat.Mapping> openNatMappings;
                try
                {
                    var externalIpTask = device.GetExternalIPAsync();
                    var mappingsTask = device.GetAllMappingsAsync();
                    await Task.WhenAll(externalIpTask, mappingsTask);
                    externalAddress = externalIpTask.Result;
                    openNatMappings = mappingsTask.Result;
                }
                catch
                {
                    // A reused device can go stale (gateway rebooted, new address): find it again once.
                    device = await DiscoverDeviceAsync(reuse: false) ?? throw new InvalidOperationException("The UPnP gateway stopped answering.");
                    externalAddress = await device.GetExternalIPAsync();
                    openNatMappings = await device.GetAllMappingsAsync();
                }

                var mappingsList = new List<PortMappingModel>();
                foreach (var mapping in openNatMappings)
                {
                    var expirationStr = mapping.Expiration == DateTime.MaxValue || mapping.Lifetime == 0
                        ? "Permanent"
                        : mapping.Expiration.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss UTC");

                    mappingsList.Add(new PortMappingModel
                    {
                        Protocol = mapping.Protocol == Open.Nat.Protocol.Tcp ? "TCP" : "UDP",
                        PublicPort = mapping.PublicPort,
                        PrivatePort = mapping.PrivatePort,
                        PrivateIp = mapping.PrivateIP?.ToString() ?? string.Empty,
                        Description = mapping.Description ?? string.Empty,
                        LifetimeSeconds = mapping.Lifetime,
                        ExpirationDate = expirationStr
                    });
                }

                result = new
                {
                    success = true,
                    localIp,
                    externalIp = externalAddress?.ToString() ?? "Unknown",
                    mappings = mappingsList,
                    asOfUtc = asOf,
                };
            }

            var snapshot = new ListSnapshot(asOf, JsonConvert.SerializeObject(result));
            if (generation == Volatile.Read(ref listGeneration)) listSnapshot = snapshot;
            return snapshot;
        }

        /// <summary>A mapping changed through this service: the next list reads the router again.</summary>
        private void InvalidateList()
        {
            Interlocked.Increment(ref listGeneration);
            listSnapshot = null;
        }

        private async Task HandleAddRequest(UserRequest req)
        {
            try
            {
                var body = req.userMessageContent;
                var model = JsonConvert.DeserializeObject<PortMappingModel>(body);
                if (model == null)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = "Invalid request payload." }), "application/json", code: HttpStatusCode.BadRequest);
                    return;
                }

                var device = await DiscoverDeviceAsync(reuse: false);
                if (device == null)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = "No UPnP device found." }), "application/json", code: HttpStatusCode.ServiceUnavailable);
                    return;
                }

                var protocol = model.Protocol.ToUpper() == "UDP" ? Open.Nat.Protocol.Udp : Open.Nat.Protocol.Tcp;
                
                IPAddress privateIpAddr;
                if (!IPAddress.TryParse(model.PrivateIp, out privateIpAddr))
                {
                    privateIpAddr = IPAddress.Parse(GetLocalIPAddress());
                }

                var mapping = new Open.Nat.Mapping(protocol, privateIpAddr, model.PrivatePort, model.PublicPort, model.LifetimeSeconds, model.Description);
                await changeLock.WaitAsync();
                try
                {
                    await device.CreatePortMapAsync(mapping);
                    StopWanting(protocol, model.PublicPort); // set by hand from here on
                    InvalidateList();
                }
                finally { changeLock.Release(); }

                await req.ReturnResponse(JsonConvert.SerializeObject(new { success = true, message = $"Port {model.PublicPort} successfully forwarded to {privateIpAddr}:{model.PrivatePort} ({model.Protocol})." }), "application/json");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error in HandleAddRequest");
                await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = ex.Message }), "application/json", code: HttpStatusCode.InternalServerError);
            }
        }

        private async Task HandleDeleteRequest(UserRequest req)
        {
            try
            {
                var body = req.userMessageContent;
                var model = JsonConvert.DeserializeObject<PortMappingModel>(body);
                if (model == null)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = "Invalid request payload." }), "application/json", code: HttpStatusCode.BadRequest);
                    return;
                }

                var device = await DiscoverDeviceAsync(reuse: false);
                if (device == null)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = "No UPnP device found." }), "application/json", code: HttpStatusCode.ServiceUnavailable);
                    return;
                }

                var protocol = model.Protocol.ToUpper() == "UDP" ? Open.Nat.Protocol.Udp : Open.Nat.Protocol.Tcp;
                var mapping = new Open.Nat.Mapping(protocol, model.PrivatePort, model.PublicPort);
                await DeleteForwardAsync(device, mapping);

                await req.ReturnResponse(JsonConvert.SerializeObject(new { success = true, message = $"Port forward mapping for {model.PublicPort} ({model.Protocol}) successfully deleted." }), "application/json");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error in HandleDeleteRequest");
                await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = ex.Message }), "application/json", code: HttpStatusCode.InternalServerError);
            }
        }

        private async Task HandleEditRequest(UserRequest req)
        {
            try
            {
                var body = req.userMessageContent;
                var editModel = JsonConvert.DeserializeObject<PortEditModel>(body);
                if (editModel == null || editModel.OldMapping == null || editModel.NewMapping == null)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = "Invalid request payload." }), "application/json", code: HttpStatusCode.BadRequest);
                    return;
                }

                var device = await DiscoverDeviceAsync(reuse: false);
                if (device == null)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = "No UPnP device found." }), "application/json", code: HttpStatusCode.ServiceUnavailable);
                    return;
                }

                // Both are built first: a value Open.Nat rejects must fail before anything is deleted.
                var oldMapping = ToMapping(editModel.OldMapping);
                var newMapping = ToMapping(editModel.NewMapping);
                bool sameKey = oldMapping.Protocol == newMapping.Protocol && oldMapping.PublicPort == newMapping.PublicPort;

                string? deleteError;
                await changeLock.WaitAsync();
                try
                {
                    deleteError = await EditMappingAsync(device, oldMapping, newMapping);
                    // Set by hand from here on.
                    StopWanting(oldMapping.Protocol, oldMapping.PublicPort);
                    StopWanting(newMapping.Protocol, newMapping.PublicPort);
                }
                finally
                {
                    InvalidateList(); // even a refused edit may have changed the table
                    changeLock.Release();
                }

                if (deleteError != null)
                {
                    await ServiceLog($"Warning: failed to delete old mapping during edit: {deleteError}");
                    // On the same public port the new mapping took the old one's place; otherwise the old port is still open.
                    if (!sameKey)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = $"Public port {newMapping.PublicPort} is now forwarded, but the old forward on public port {oldMapping.PublicPort} could not be removed: {deleteError}" }), "application/json", code: HttpStatusCode.InternalServerError);
                        return;
                    }
                }

                await req.ReturnResponse(JsonConvert.SerializeObject(new { success = true, message = "Port forward mapping successfully updated." }), "application/json");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error in HandleEditRequest");
                await req.ReturnResponse(JsonConvert.SerializeObject(new { success = false, error = ex.Message }), "application/json", code: HttpStatusCode.InternalServerError);
            }
        }

        /// <summary>Replaces what the router holds for the old mapping's port, which may differ from the list the
        /// admin edited; that is also what is put back if the new one is refused.</summary>
        internal static async Task<string?> EditMappingAsync(NatDevice device, Open.Nat.Mapping oldMapping, Open.Nat.Mapping newMapping)
        {
            List<Open.Nat.Mapping>? table = null;
            try { table = (await device.GetAllMappingsAsync()).ToList(); }
            catch { } // unreadable table: go by the mapping the admin edited

            if (table != null)
            {
                var current = table.FirstOrDefault(m => m.Protocol == oldMapping.Protocol && m.PublicPort == oldMapping.PublicPort);
                if (current == null)
                {
                    await device.CreatePortMapAsync(newMapping);
                    return null;
                }
                oldMapping = current;
            }
            return await ReplaceMappingAsync(device, oldMapping, newMapping);
        }

        private Open.Nat.Mapping ToMapping(PortMappingModel model)
        {
            var protocol = model.Protocol.ToUpper() == "UDP" ? Open.Nat.Protocol.Udp : Open.Nat.Protocol.Tcp;
            if (!IPAddress.TryParse(model.PrivateIp, out var privateIp)) privateIp = IPAddress.Parse(GetLocalIPAddress());
            return new Open.Nat.Mapping(protocol, privateIp, model.PrivatePort, model.PublicPort, model.LifetimeSeconds, model.Description);
        }
    }

    public class PortMappingModel
    {
        public string Protocol { get; set; } = "TCP";
        public int PublicPort { get; set; }
        public int PrivatePort { get; set; }
        public string PrivateIp { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public int LifetimeSeconds { get; set; }
        public string ExpirationDate { get; set; } = string.Empty;
    }

    public class PortEditModel
    {
        public PortMappingModel OldMapping { get; set; } = null!;
        public PortMappingModel NewMapping { get; set; } = null!;
    }
}
