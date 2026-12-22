using System.Net;
using Open.Nat;
using Manager = Omnipotent.Services.PortForwardManager.PortForwardManager;

namespace Omnipotent.Tests.AuditFixes.PortForwarding
{
    public class PortForwardRepairTests
    {
        private static readonly IPAddress OldLan = IPAddress.Parse("192.168.1.20");
        private static readonly IPAddress Lan = IPAddress.Parse("192.168.1.35");
        private static readonly IPAddress Vpn = IPAddress.Parse("10.8.0.2");
        private static readonly List<(IPAddress, IPAddress)> Own = new()
        {
            (IPAddress.Loopback, IPAddress.Parse("255.0.0.0")),
            (Vpn, IPAddress.Parse("255.255.255.0")),
            (Lan, IPAddress.Parse("255.255.255.0")),
        };

        private readonly FakeRouter router = new();
        private readonly List<string> log = new();

        private static Mapping Map(int publicPort, IPAddress ip, int? privatePort = null, string description = "x", Protocol protocol = Protocol.Tcp)
            => new(protocol, ip, privatePort ?? publicPort, publicPort, 0, description);

        private Task<bool> Ensure(Manager manager, int port, IPAddress? localIp = null)
            => manager.EnsureOnDeviceAsync(router, Protocol.Tcp, port, Own, localIp ?? Lan,
                (message, error) => { log.Add(error == null ? message : $"{message} {error.Message}"); return Task.CompletedTask; });

        private static Manager Wanting(params int[] ports)
        {
            var manager = new Manager();
            foreach (int port in ports) manager.WantForward(Protocol.Tcp, port, port, $"svc{port}");
            return manager;
        }

        [Fact]
        public async Task MappingToThisMachinesOldAddress_IsMovedAndReported()
        {
            router.Table.Add(Map(443, OldLan));

            Assert.True(await Ensure(Wanting(443), 443));

            var mapping = Assert.Single(router.Table);
            Assert.Equal(Lan, mapping.PrivateIP);
            Assert.Equal(443, mapping.PrivatePort);
            Assert.Contains("192.168.1.20:443 to 192.168.1.35:443", Assert.Single(log));
        }

        [Fact]
        public async Task ACheckOfOnePort_AlsoMovesTheOtherWantedForwards_AndLeavesTheRestAlone()
        {
            router.Table.AddRange(new[] { Map(443, OldLan), Map(25, OldLan), Map(9999, OldLan) });

            Assert.True(await Ensure(Wanting(443, 25), 443));

            Assert.Equal(Lan, router.Get(443)!.PrivateIP);
            Assert.Equal(Lan, router.Get(25)!.PrivateIP);
            Assert.Equal(OldLan, router.Get(9999)!.PrivateIP);
        }

        [Fact]
        public async Task CorrectMapping_IsNotTouched_EvenWhenAVpnHoldsTheDefaultRoute()
        {
            router.Table.Add(Map(443, Lan));

            Assert.False(await Ensure(Wanting(443), 443, localIp: Vpn));

            Assert.Equal(0, router.Changes);
        }

        [Fact]
        public async Task StaleMapping_MovesToTheRoutersNetwork_NotToTheVpnAddress()
        {
            router.Table.Add(Map(443, OldLan));

            Assert.True(await Ensure(Wanting(443), 443, localIp: Vpn));

            Assert.Equal(Lan, router.Get(443)!.PrivateIP);
        }

        [Fact]
        public async Task WrongPrivatePort_IsRepaired()
        {
            router.Table.Add(Map(443, Lan, privatePort: 8443));

            Assert.True(await Ensure(Wanting(443), 443));

            Assert.Equal(443, router.Get(443)!.PrivatePort);
        }

        [Fact]
        public async Task RefusedRepair_KeepsTheOldMapping_IsLogged_AndIsNotReportedAsDone()
        {
            router.Table.Add(Map(443, OldLan));
            router.RefuseCreate = m => m.PrivateIP.Equals(Lan);

            Assert.False(await Ensure(Wanting(443), 443));

            Assert.Equal(OldLan, router.Get(443)!.PrivateIP);
            Assert.Contains("refused", Assert.Single(log));
        }

        [Fact]
        public async Task MissingMapping_IsAdded()
        {
            Assert.True(await Ensure(Wanting(443), 443));
            Assert.Equal(Lan, router.Get(443)!.PrivateIP);
        }

        [Fact]
        public void NoUsableAddress_MeansNoRepair()
        {
            var none = new List<(IPAddress, IPAddress)>();
            Assert.Null(Manager.FindRepairTarget(Map(443, OldLan), 443, none, IPAddress.Loopback));
            Assert.Null(Manager.FindRepairTarget(Map(443, OldLan), 443, none, IPAddress.Parse("169.254.7.7")));
        }

        [Theory]
        [InlineData(443)]
        [InlineData(8443)]
        public async Task RefusedEdit_PutsBackWhatTheRouterHeld(int newPublicPort)
        {
            router.Table.Add(Map(443, Lan, 5000, "as on the router"));
            router.RefuseCreate = m => m.Description == "new";

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Manager.EditMappingAsync(router, Map(443, Lan, 443, "as in the request"), Map(newPublicPort, Lan, 443, "new")));

            Assert.Contains("still in place", error.Message);
            var mapping = Assert.Single(router.Table);
            Assert.Equal((443, 5000, "as on the router"), (mapping.PublicPort, mapping.PrivatePort, mapping.Description));
        }

        [Fact]
        public async Task RefusedEdit_WithAnUnreadableTable_PutsBackTheMappingFromTheRequest()
        {
            router.Table.Add(Map(443, Lan, 5000, "old"));
            router.TableUnreadable = true;
            router.RefuseCreate = m => m.Description == "new";

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Manager.EditMappingAsync(router, Map(443, Lan, 5000, "old"), Map(443, Lan, 443, "new")));

            Assert.Equal(5000, Assert.Single(router.Table).PrivatePort);
        }

        [Fact]
        public async Task RefusedEdit_OfAMappingTheRouterNoLongerHas_DoesNotOpenIt()
        {
            router.RefuseCreate = m => m.Description == "new";

            await Assert.ThrowsAnyAsync<Exception>(() => Manager.EditMappingAsync(router, Map(443, Lan), Map(8443, Lan, 443, "new")));

            Assert.Empty(router.Table);
        }

        [Fact]
        public async Task Edit_ReplacesTheMapping()
        {
            router.Table.Add(Map(443, Lan));

            Assert.Null(await Manager.EditMappingAsync(router, Map(443, Lan), Map(8443, Lan, 443, "new")));

            Assert.Equal(8443, Assert.Single(router.Table).PublicPort);
        }

        [Fact]
        public async Task Edit_WhoseOldMappingCannotBeDeleted_SaysSo()
        {
            router.Table.Add(Map(443, Lan));
            router.RefuseDelete = true;

            Assert.Equal("delete refused", await Manager.EditMappingAsync(router, Map(443, Lan), Map(8443, Lan, 443, "new")));
        }

        private sealed class FakeRouter : NatDevice
        {
            public readonly List<Mapping> Table = new();
            public Func<Mapping, bool> RefuseCreate = _ => false;
            public bool RefuseDelete, TableUnreadable;
            public int Changes;

            public Mapping? Get(int publicPort) => Table.SingleOrDefault(m => m.PublicPort == publicPort);

            public override Task CreatePortMapAsync(Mapping mapping)
            {
                Changes++;
                var held = Table.FirstOrDefault(m => m.Protocol == mapping.Protocol && m.PublicPort == mapping.PublicPort);
                // As routers do: another machine's mapping is a conflict, this one's is overwritten.
                if (RefuseCreate(mapping) || (held != null && !held.PrivateIP.Equals(mapping.PrivateIP)))
                    return Task.FromException(new InvalidOperationException("create refused"));
                if (held != null) Table.Remove(held);
                Table.Add(mapping);
                return Task.CompletedTask;
            }

            public override Task DeletePortMapAsync(Mapping mapping)
            {
                Changes++;
                if (RefuseDelete) return Task.FromException(new InvalidOperationException("delete refused"));
                Table.RemoveAll(m => m.Protocol == mapping.Protocol && m.PublicPort == mapping.PublicPort);
                return Task.CompletedTask;
            }

            public override Task<IEnumerable<Mapping>> GetAllMappingsAsync()
                => TableUnreadable ? Task.FromException<IEnumerable<Mapping>>(new InvalidOperationException("no table")) : Task.FromResult<IEnumerable<Mapping>>(Table.ToList());

            public override Task<IPAddress> GetExternalIPAsync() => Task.FromResult(IPAddress.Parse("203.0.113.1"));
            public override Task<Mapping> GetSpecificMappingAsync(Protocol protocol, int port) => throw new NotSupportedException();
        }
    }
}
