using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.Everycast;

internal sealed record Receiver(IPAddress Address, string? Pin = null);

internal sealed class Cast(Stream stream, CancellationToken ct)
{
    private const string Prefix = "urn:x-cast:com.google.cast.";
    private const string App = "CC1AD845";
    private readonly string sender = "sender-" + Guid.NewGuid().ToString("N");
    private int sequence;

    // CastMessage uses length-delimited protobuf strings and a big-endian size.
    internal static byte[] Frame(string from, string to, string ns, JsonObject payload)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        writer.Write(0);
        writer.Write((byte)8); writer.Write((byte)0);
        writer.Write((byte)18); writer.Write(from);
        writer.Write((byte)26); writer.Write(to);
        writer.Write((byte)34); writer.Write(Prefix + ns);
        writer.Write((byte)40); writer.Write((byte)0);
        writer.Write((byte)50); writer.Write(payload.ToJsonString());
        var bytes = buffer.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(bytes, bytes.Length - 4);
        return bytes;
    }

    internal static (string From, string Namespace, JsonObject? Data) Decode(byte[] bytes)
    {
        using var reader = new BinaryReader(new MemoryStream(bytes));
        string from = "", ns = "";
        JsonObject? data = null;
        while (reader.BaseStream.Position < bytes.Length)
        {
            var tag = reader.Read7BitEncodedInt();
            if ((tag & 7) == 0) { reader.Read7BitEncodedInt(); continue; }
            if ((tag & 7) != 2) throw new InvalidDataException();
            var length = reader.Read7BitEncodedInt();
            if (length < 0 || length > bytes.Length - reader.BaseStream.Position)
                throw new InvalidDataException();
            var value = reader.ReadBytes(length);
            if (tag == 18) from = Encoding.UTF8.GetString(value);
            if (tag == 34) ns = Encoding.UTF8.GetString(value);
            if (tag == 50) data = JsonNode.Parse(value) as JsonObject;
        }
        return (from, ns, data);
    }

    private ValueTask Send(string to, string ns, JsonObject data)
        => stream.WriteAsync(Frame(sender, to, ns, data).AsMemory(), ct);

    private ValueTask Connect(string to) => Send(to, "tp.connection",
        new JsonObject { ["type"] = "CONNECT", ["origin"] = new JsonObject() });

    private async Task<JsonNode> Request(string to, string ns, string type, JsonObject? fields = null)
    {
        fields ??= new JsonObject();
        fields["type"] = type;
        fields["requestId"] = ++sequence;
        await Send(to, ns, fields);
        var header = new byte[4];
        while (true)
        {
            await stream.ReadExactlyAsync(header, ct);
            var length = BinaryPrimitives.ReadInt32BigEndian(header);
            if (length is <= 0 or > 1048576) throw new InvalidDataException();
            var bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, ct);
            var (from, channel, data) = Decode(bytes);
            if (data is null) continue;
            if ((string?)data["type"] == "PING")
                await Send(from, "tp.heartbeat", new JsonObject { ["type"] = "PONG" });
            if (channel == Prefix + ns && (int?)data["requestId"] == sequence)
                return data["status"] ?? throw new InvalidDataException("Command rejected");
        }
    }

    private static string? Transport(JsonNode status)
        => (string?)(status["applications"] as JsonArray)?
            .FirstOrDefault(a => (string?)a?["appId"] == App)?["transportId"];

    internal async Task<object> Command(CommandOptions options, JsonObject? media, Func<string?, bool> owns)
    {
        await Connect("receiver-0");
        var to = Transport(await Request("receiver-0", "receiver", "GET_STATUS"));
        if (to == null && options.Action == "LOAD")
            to = Transport(await Request("receiver-0", "receiver", "LAUNCH", new JsonObject { ["appId"] = App }));
        if (string.IsNullOrEmpty(to)) throw new ApiError(409, "No active Cast receiver");
        await Connect(to);
        async Task<JsonNode?> Media(string type, JsonObject? fields = null)
            => (await Request(to, "media", type, fields)).AsArray().FirstOrDefault();

        JsonNode? status;
        if (options.Action == "LOAD")
            status = await Media("LOAD", new JsonObject
            {
                ["media"] = media, ["currentTime"] = options.Position, ["autoplay"] = true
            });
        else
        {
            status = await Media("GET_STATUS");
            if (status == null || !owns((string?)status["media"]?["contentId"]))
                throw new ApiError(409, "No matching stream on this TV");
            if (options.Action != "STATUS")
            {
                var fields = new JsonObject { ["mediaSessionId"] = status["mediaSessionId"]?.DeepClone() };
                if (options.Action == "SEEK") fields["currentTime"] = options.Position;
                status = await Media(options.Action, fields);
            }
        }
        if (options.Action != "STOP" && (status == null || (string?)status["idleReason"] == "ERROR"))
            throw new ApiError(502, "The receiver could not play this stream");
        return new { state = (string?)status?["playerState"] ?? "IDLE", position = (double?)status?["currentTime"] ?? 0 };
    }

    internal static async Task<object> Run(Receiver receiver, CommandOptions options, JsonObject? media,
        Func<string?, bool> owns, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        using var socket = new TcpClient();
        await socket.ConnectAsync(receiver.Address, 8009, timeout.Token);
        // Cast certificates are self-signed. An administrator may pin their SHA-256 fingerprint.
        using var tls = new SslStream(socket.GetStream(), false, (_, cert, _, _) =>
            cert != null && (receiver.Pin == null || string.Equals(receiver.Pin.Replace(":", ""),
                cert.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase)));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            { TargetHost = receiver.Address.ToString() }, timeout.Token);
        return await new Cast(tls, timeout.Token).Command(options, media, owns);
    }
}
