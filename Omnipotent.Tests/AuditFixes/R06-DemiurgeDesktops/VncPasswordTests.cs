using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.AuditFixes.R06_DemiurgeDesktops
{
    /// <summary>I0001: a desktop's VNC asks for its password, and one that cannot is still served.</summary>
    public sealed class VncPasswordTests
    {
        [Fact]
        public void TheAnswerIsTheOneVncServersExpect()
        {
            // DES's textbook example: key 133457799BBCDFF1, here as the password whose bytes reverse to it.
            string password = Encoding.Latin1.GetString(Convert.FromHexString("C82CEA9ED93DFB8F"));
            Assert.Equal("85E813540F0AB405", Convert.ToHexString(
                VncTransport.AnswerChallenge(Convert.FromHexString("0123456789ABCDEF"), password)));
            // Only eight characters count.
            Assert.Equal(VncTransport.AnswerChallenge(new byte[16], "12345678"), VncTransport.AnswerChallenge(new byte[16], "12345678ignored"));
        }

        [Theory]
        [InlineData(new byte[] { 2 }, 2)]
        [InlineData(new byte[] { 1, 2 }, 2)]
        [InlineData(new byte[] { 1 }, 1)]
        public async Task ItUsesThePasswordWhenOffered_AndNoneFromAnOlderDesktop(byte[] offered, int expected)
        {
            var (used, answered) = await ConnectAsync(offered, () => "s3cretpw");
            Assert.Equal(expected, used);
            Assert.Equal(expected == 2, answered);
        }

        [Fact]
        public async Task AServerItCannotSatisfy_IsAClearError()
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(new byte[] { 2 }, null));
            Assert.Contains("security type", error.ToString());
        }

        private static async Task<(int Used, bool Answered)> ConnectAsync(byte[] offered, Func<string>? password)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var server = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = client.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"), timeout.Token);
                await ReadAsync(stream, 12, timeout.Token);
                await stream.WriteAsync(new[] { (byte)offered.Length }.Concat(offered).ToArray(), timeout.Token);
                int used = (await ReadAsync(stream, 1, timeout.Token))[0];
                bool answered = false;
                if (used == 2)
                {
                    byte[] challenge = Enumerable.Range(1, 16).Select(i => (byte)(i * 7)).ToArray();
                    await stream.WriteAsync(challenge, timeout.Token);
                    byte[] answer = await ReadAsync(stream, 16, timeout.Token);
                    answered = answer.SequenceEqual(VncTransport.AnswerChallenge(challenge, "s3cretpw"));
                }
                await stream.WriteAsync(new byte[4], timeout.Token);
                await ReadAsync(stream, 1, timeout.Token);
                byte[] init = new byte[24];
                BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(0), 2);
                BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), 1);
                init[4] = 32; init[5] = 24; init[7] = 1;
                await stream.WriteAsync(init, timeout.Token);
                var sink = new byte[64];
                try { while (await stream.ReadAsync(sink, timeout.Token) > 0) { } } catch { }
                return (used, answered);
            });
            using (var transport = new VncTransport("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, _ => { }, password))
                await transport.KeyDownAsync("a", timeout.Token);
            return await server;
        }

        private static async Task<byte[]> ReadAsync(NetworkStream stream, int count, CancellationToken ct)
        {
            var buffer = new byte[count];
            await stream.ReadExactlyAsync(buffer, ct);
            return buffer;
        }
    }
}
