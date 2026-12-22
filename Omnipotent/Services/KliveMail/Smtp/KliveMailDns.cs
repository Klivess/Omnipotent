using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Omnipotent.Services.KliveMail.Smtp
{
    /// <summary>The DNS answers sender checks need. A name or record that does not exist is an empty list;
    /// only a lookup that got no usable answer throws <see cref="MailDnsException"/>.</summary>
    internal interface IMailDns
    {
        Task<IReadOnlyList<string>> TxtAsync(string name, CancellationToken ct);
        Task<IReadOnlyList<IPAddress>> AddressesAsync(string name, bool ipv6, CancellationToken ct);
        Task<IReadOnlyList<string>> MxAsync(string name, CancellationToken ct);
    }

    internal sealed class MailDnsException : Exception
    {
        public MailDnsException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>A small DNS client (.NET itself only looks up addresses): UDP to the machine's own resolvers,
    /// then a public one, and TCP when the answer does not fit a datagram.</summary>
    internal sealed class KliveMailDns : IMailDns
    {
        internal const ushort TypeA = 1, TypeMx = 15, TypeTxt = 16, TypeAaaa = 28;
        private static readonly TimeSpan PerServer = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan ServersFor = TimeSpan.FromMinutes(5);

        private readonly IReadOnlyList<IPEndPoint>? fixedServers;
        private volatile Tuple<DateTime, IReadOnlyList<IPEndPoint>>? systemServers;

        public KliveMailDns(IReadOnlyList<IPEndPoint>? servers = null) { fixedServers = servers; }

        public async Task<IReadOnlyList<string>> TxtAsync(string name, CancellationToken ct)
            => (await QueryAsync(name, TypeTxt, ct)).Select(TxtOf).ToList();

        public async Task<IReadOnlyList<IPAddress>> AddressesAsync(string name, bool ipv6, CancellationToken ct)
            => (await QueryAsync(name, ipv6 ? TypeAaaa : TypeA, ct))
                .Where(a => a.Data.Length == (ipv6 ? 16 : 4)).Select(a => new IPAddress(a.Data)).ToList();

        public async Task<IReadOnlyList<string>> MxAsync(string name, CancellationToken ct)
            => (await QueryAsync(name, TypeMx, ct)).Where(a => a.Name.Length > 0).Select(a => a.Name).ToList();

        /// <summary>One record: its raw data, and for MX the host name it carries.</summary>
        internal readonly record struct Answer(byte[] Data, string Name);

        private static string TxtOf(Answer answer)
        {
            // A TXT record is a run of length-prefixed strings that belong together.
            var text = new StringBuilder();
            for (int i = 0; i < answer.Data.Length; i += 1 + answer.Data[i])
                text.Append(Encoding.Latin1.GetString(answer.Data, i + 1, Math.Min(answer.Data[i], answer.Data.Length - i - 1)));
            return text.ToString();
        }

        private async Task<List<Answer>> QueryAsync(string name, ushort type, CancellationToken ct)
        {
            ushort id = BinaryPrimitives.ReadUInt16BigEndian(RandomNumberGenerator.GetBytes(2));
            // Names come from the mail being checked: one that DNS cannot hold does not exist.
            if (BuildQuery(name, type, id) is not { } query) return new List<Answer>();
            Exception? last = null;
            foreach (var server in Servers())
            {
                ct.ThrowIfCancellationRequested();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(PerServer);
                try
                {
                    var (answers, truncated) = Parse(await AskUdpAsync(server, query, attempt.Token), type);
                    if (truncated) (answers, _) = Parse(await AskTcpAsync(server, query, attempt.Token), type);
                    return answers;
                }
                catch (Exception ex) when (ex is SocketException or IOException or MailDnsException
                    || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    last = ex;
                }
            }
            throw new MailDnsException($"no DNS server answered for {name}", last);
        }

        private static async Task<byte[]> AskUdpAsync(IPEndPoint server, byte[] query, CancellationToken ct)
        {
            using var udp = new UdpClient(server.AddressFamily);
            udp.Connect(server);
            await udp.SendAsync(query, ct);
            while (true)
            {
                byte[] reply = (await udp.ReceiveAsync(ct)).Buffer;
                if (Answers(reply, query)) return reply;
            }
        }

        private static async Task<byte[]> AskTcpAsync(IPEndPoint server, byte[] query, CancellationToken ct)
        {
            using var tcp = new TcpClient(server.AddressFamily);
            await tcp.ConnectAsync(server, ct);
            var stream = tcp.GetStream();
            var framed = new byte[query.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)query.Length);
            query.CopyTo(framed, 2);
            await stream.WriteAsync(framed, ct);
            var length = new byte[2];
            await stream.ReadExactlyAsync(length, ct);
            var reply = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
            await stream.ReadExactlyAsync(reply, ct);
            return Answers(reply, query) ? reply : throw new MailDnsException("the DNS reply does not match the question");
        }

        /// <summary>Whether a reply carries this query's id and question.</summary>
        private static bool Answers(byte[] reply, byte[] query)
        {
            int question = query.Length - OptRecord.Length;
            return reply.Length >= question && (reply[2] & 0x80) != 0 && reply[0] == query[0] && reply[1] == query[1]
                && Encoding.Latin1.GetString(reply, 12, question - 12)
                    .Equals(Encoding.Latin1.GetString(query, 12, question - 12), StringComparison.OrdinalIgnoreCase);
        }

        // EDNS0: datagrams up to 1,232 bytes, so most TXT answers need no TCP round.
        private static readonly byte[] OptRecord = { 0, 0, 41, 0x04, 0xD0, 0, 0, 0, 0, 0, 0 };

        internal static byte[]? BuildQuery(string name, ushort type, ushort id)
        {
            var labels = name.TrimEnd('.').Split('.');
            if (name.Length > 253 || labels.Any(l => l.Length is 0 or > 63 || l.Any(c => c is <= ' ' or > '~'))) return null;
            var query = new List<byte> { (byte)(id >> 8), (byte)id, 0x01, 0, 0, 1, 0, 0, 0, 0, 0, 1 };
            foreach (string label in labels)
            {
                query.Add((byte)label.Length);
                query.AddRange(Encoding.ASCII.GetBytes(label));
            }
            query.AddRange(new byte[] { 0, (byte)(type >> 8), (byte)type, 0, 1 });
            query.AddRange(OptRecord);
            return query.ToArray();
        }

        internal static (List<Answer> Answers, bool Truncated) Parse(byte[] reply, ushort type)
        {
            try
            {
                int code = reply[3] & 0x0F;
                // 3: the name does not exist, which is an answer.
                if (code is not (0 or 3)) throw new MailDnsException($"the DNS server answered with error {code}");
                if ((reply[2] & 0x02) != 0) return (new List<Answer>(), true);
                int questions = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(4));
                int count = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(6));
                int at = 12;
                for (int i = 0; i < questions; i++) { ReadName(reply, ref at); at += 4; }
                var answers = new List<Answer>();
                for (int i = 0; i < count; i++)
                {
                    ReadName(reply, ref at);
                    int found = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(at));
                    int length = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(at + 8));
                    at += 10;
                    byte[] data = reply.AsSpan(at, length).ToArray();
                    int inside = at + 2;
                    // Aliases are followed by the resolver, so the records asked for are in the same reply.
                    if (found == type) answers.Add(new Answer(data, type == TypeMx ? ReadName(reply, ref inside) : ""));
                    at += length;
                }
                return (answers, false);
            }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException)
            {
                throw new MailDnsException("the DNS reply is malformed", ex);
            }
        }

        private static string ReadName(byte[] reply, ref int at)
        {
            var name = new StringBuilder();
            int position = at, jumps = 0;
            bool jumped = false;
            while (true)
            {
                int length = reply[position];
                if ((length & 0xC0) == 0xC0)
                {
                    if (++jumps > 20) throw new MailDnsException("the DNS reply is malformed");
                    if (!jumped) at = position + 2;
                    jumped = true;
                    position = (length & 0x3F) << 8 | reply[position + 1];
                    continue;
                }
                position++;
                if (length == 0) break;
                if (name.Length > 0) name.Append('.');
                name.Append(Encoding.Latin1.GetString(reply, position, length));
                if (name.Length > 255) throw new MailDnsException("the DNS reply is malformed");
                position += length;
            }
            if (!jumped) at = position;
            return name.ToString();
        }

        private IReadOnlyList<IPEndPoint> Servers()
        {
            if (fixedServers != null) return fixedServers;
            if (systemServers is { } known && DateTime.UtcNow - known.Item1 < ServersFor) return known.Item2;
            var addresses = new List<IPAddress>();
            try
            {
                addresses.AddRange(NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .Select(n => n.GetIPProperties())
                    .Where(p => p.GatewayAddresses.Count > 0)
                    .SelectMany(p => p.DnsAddresses)
                    // fec0:: addresses are Windows' placeholders for "none configured".
                    .Where(a => !a.IsIPv6SiteLocal)
                    .Distinct().Take(2));
            }
            catch (NetworkInformationException) { }
            addresses.Add(IPAddress.Parse("1.1.1.1"));
            IReadOnlyList<IPEndPoint> servers = addresses.Distinct().Select(a => new IPEndPoint(a, 53)).ToList();
            systemServers = Tuple.Create(DateTime.UtcNow, servers);
            return servers;
        }
    }
}
