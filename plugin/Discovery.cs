using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.Everycast;

internal static class Discovery
{
    private static readonly SemaphoreSlim Gate = new(1);
    private static Dictionary<string, Receiver> cache = new();
    private static long refreshAt;
    private static readonly byte[] Question = Convert.FromHexString(
        "0000000000010000000000000B5F676F6F676C6563617374045F746370056C6F63616C00000C8001");

    private static int Short(byte[] packet, ref int pos)
    {
        if (pos + 2 > packet.Length) throw new InvalidDataException();
        pos += 2;
        return BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(pos - 2));
    }

    private static string Name(byte[] packet, ref int pos)
    {
        var result = new StringBuilder();
        var cursor = pos;
        var resume = -1;
        for (var hops = 0; hops < 64 && cursor < packet.Length; hops++)
        {
            int length = packet[cursor++];
            if (length == 0)
            {
                pos = resume < 0 ? cursor : resume;
                return result.ToString();
            }
            if ((length & 192) == 192 && cursor < packet.Length)
            {
                if (resume < 0) resume = cursor + 1;
                cursor = ((length & 63) << 8) | packet[cursor];
                continue;
            }
            if (length > 63 || cursor + length > packet.Length || result.Length > 255) break;
            if (result.Length > 0) result.Append('.');
            result.Append(Encoding.UTF8.GetString(packet, cursor, length));
            cursor += length;
        }
        throw new InvalidDataException();
    }

    // Only use the source address of a local response, never an advertised
    // target address or a destination supplied by the browser.
    internal static string? Parse(byte[] packet)
    {
        var pos = 2;
        if ((Short(packet, ref pos) & 0x8000) == 0) return null;
        var questions = Short(packet, ref pos);
        var count = Short(packet, ref pos) + Short(packet, ref pos) + Short(packet, ref pos);
        for (var i = 0; i < questions; i++) { Name(packet, ref pos); pos += 4; }
        string? instance = null;
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < count; i++)
        {
            var owner = Name(packet, ref pos);
            var type = Short(packet, ref pos);
            pos += 6;
            var size = Short(packet, ref pos);
            var end = pos + size;
            if (end > packet.Length) throw new InvalidDataException();
            if (owner.EndsWith("._googlecast._tcp.local", StringComparison.OrdinalIgnoreCase))
            {
                if (type == 33 && size >= 7 && BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(pos + 4)) == 8009)
                    instance = owner;
                if (type == 16)
                {
                    while (pos < end)
                    {
                        var length = packet[pos++];
                        if (pos + length > end) throw new InvalidDataException();
                        var txt = Encoding.UTF8.GetString(packet, pos, length);
                        if (txt.StartsWith("fn=", StringComparison.Ordinal) && txt.Length > 3)
                            names[owner] = txt[3..];
                        pos += length;
                    }
                }
            }
            pos = end;
        }
        if (instance == null) return null;
        var label = names.GetValueOrDefault(instance) ?? instance.Split('.')[0];
        return new string(label.Where(c => !char.IsControl(c)).Take(80).ToArray());
    }

    internal static bool Private(IPAddress ip) => ip.GetAddressBytes() is
        [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _];

    private static async Task<Dictionary<string,Receiver>> Scan(UnicastIPAddressInformation local)
    {
        var found = new Dictionary<string,Receiver>();
        using var limit = new CancellationTokenSource(1500);
        try
        {
            using var udp = new UdpClient(new IPEndPoint(local.Address, 0));
            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.Address.GetAddressBytes());
            udp.Ttl = 255;
            await udp.SendAsync(Question, Question.Length, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353));
            var network = new System.Net.IPNetwork(Masked(local), local.PrefixLength);
            while (!limit.IsCancellationRequested && found.Count < 128)
            {
                var response = await udp.ReceiveAsync(limit.Token);
                var ip = response.RemoteEndPoint.Address;
                if (response.RemoteEndPoint.Port != 5353 || !Private(ip) || !network.Contains(ip) ||
                    ip.Equals(local.Address) || response.Buffer.Length > 9000) continue;
                try
                {
                    if (Parse(response.Buffer) is string label)
                        found[$"{label} ({ip})"] = new Receiver(ip);
                }
                catch (InvalidDataException) { }
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        return found;
    }

    private static IPAddress Masked(UnicastIPAddressInformation local)
        => new(local.Address.GetAddressBytes().Zip(local.IPv4Mask.GetAddressBytes(),
            (a,b) => (byte)(a & b)).ToArray());

    internal static async Task<IReadOnlyDictionary<string,Receiver>> List(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (Environment.TickCount64 < refreshAt) return cache;
            var devices = new Dictionary<string,Receiver>();
            var manual = Environment.GetEnvironmentVariable("EVERYCAST_DEVICES");
            if (!string.IsNullOrWhiteSpace(manual))
            {
                foreach (var pair in JsonSerializer.Deserialize<Dictionary<string,string>>(manual)!)
                {
                    var fields = pair.Value.Split('#', 2);
                    devices[pair.Key] = new Receiver(IPAddress.Parse(fields[0]), fields.ElementAtOrDefault(1));
                }
            }
            if (Environment.GetEnvironmentVariable("EVERYCAST_DISCOVERY") != "false")
            {
                var scans = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(i => i.OperationalStatus == OperationalStatus.Up && i.SupportsMulticast)
                    .SelectMany(i => i.GetIPProperties().UnicastAddresses)
                    .Where(a => Private(a.Address)).Select(Scan);
                foreach (var group in await Task.WhenAll(scans))
                    foreach (var pair in group)
                        if (!devices.Values.Any(d => d.Address.Equals(pair.Value.Address)))
                            devices.TryAdd(pair.Key, pair.Value);
            }
            refreshAt = Environment.TickCount64 + 15000;
            return cache = devices;
        }
        finally { Gate.Release(); }
    }
}
