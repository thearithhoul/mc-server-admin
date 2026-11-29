using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MinecraftAdmin.Models;

namespace MinecraftAdmin.Services;

/// <summary>
/// Implements the Minecraft Server List Ping (SLP) protocol over TCP.
/// </summary>
public sealed class MinecraftPingService
{
    public async Task<PingResult> PingAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default)
    {
        using var client = new TcpClient();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            var sw = Stopwatch.StartNew();
            await client.ConnectAsync(host, port, timeoutCts.Token);
            using var stream = client.GetStream();

            // 1. Handshake packet (Packet ID 0x00, Next State = 1 for Status)
            using (var handshakeBody = new MemoryStream())
            {
                WriteVarInt(handshakeBody, 0x00); // Packet ID
                WriteVarInt(handshakeBody, 767);  // Protocol version (status works across versions)
                WriteString(handshakeBody, host);
                WriteUShortBigEndian(handshakeBody, (ushort)port);
                WriteVarInt(handshakeBody, 1);    // Next state: status
                await WritePacketAsync(stream, handshakeBody.ToArray(), timeoutCts.Token);
            }

            // 2. Status Request packet (Packet ID 0x00, empty payload)
            await WritePacketAsync(stream, new byte[] { 0x00 }, timeoutCts.Token);

            // 3. Status Response packet
            var packetLength = await ReadVarIntAsync(stream, timeoutCts.Token);
            if (packetLength <= 0 || packetLength > 2_097_152)
                throw new InvalidDataException($"Unexpected SLP packet length: {packetLength}");

            var packetData = await ReadExactAsync(stream, packetLength, timeoutCts.Token);
            sw.Stop();

            using var readerStream = new MemoryStream(packetData);
            var packetId = ReadVarInt(readerStream);
            if (packetId != 0x00)
                throw new InvalidDataException($"Unexpected SLP packet ID: 0x{packetId:X2}");

            var jsonLength = ReadVarInt(readerStream);
            var jsonBytes = new byte[jsonLength];
            var read = readerStream.Read(jsonBytes, 0, jsonLength);
            if (read != jsonLength)
                throw new EndOfStreamException("Truncated SLP JSON payload.");

            var json = Encoding.UTF8.GetString(jsonBytes);
            return ParseStatusJson(json, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new PingResult(false, null, null, null, 0, 0, null, new List<OnlinePlayerInfo>(), ex.Message);
        }
    }

    private static PingResult ParseStatusJson(string json, long latencyMs)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string? versionName = null;
        int? protocolVersion = null;
        if (root.TryGetProperty("version", out var versionEl) && versionEl.ValueKind == JsonValueKind.Object)
        {
            if (versionEl.TryGetProperty("name", out var vn)) versionName = vn.GetString();
            if (versionEl.TryGetProperty("protocol", out var vp) && vp.TryGetInt32(out var pv)) protocolVersion = pv;
        }

        int online = 0, max = 0;
        var samplePlayers = new List<OnlinePlayerInfo>();
        if (root.TryGetProperty("players", out var playersEl) && playersEl.ValueKind == JsonValueKind.Object)
        {
            if (playersEl.TryGetProperty("online", out var onEl) && onEl.TryGetInt32(out var o)) online = o;
            if (playersEl.TryGetProperty("max", out var maxEl) && maxEl.TryGetInt32(out var m)) max = m;
            if (playersEl.TryGetProperty("sample", out var sampleEl) && sampleEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in sampleEl.EnumerateArray())
                {
                    var name = p.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var id = p.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        samplePlayers.Add(new OnlinePlayerInfo(name, id));
                    }
                }
            }
        }

        string? motd = null;
        if (root.TryGetProperty("description", out var descEl))
        {
            motd = ExtractTextComponent(descEl).Trim();
        }

        return new PingResult(true, latencyMs, versionName, protocolVersion, online, max, motd, samplePlayers, null);
    }

    private static string ExtractTextComponent(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? "",
            JsonValueKind.Object => ExtractObjectText(element),
            JsonValueKind.Array => string.Concat(element.EnumerateArray().Select(ExtractTextComponent)),
            _ => ""
        };
    }

    private static string ExtractObjectText(JsonElement obj)
    {
        var sb = new StringBuilder();
        if (obj.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
        {
            sb.Append(textEl.GetString());
        }
        if (obj.TryGetProperty("extra", out var extraEl) && extraEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in extraEl.EnumerateArray())
            {
                sb.Append(ExtractTextComponent(child));
            }
        }
        return sb.ToString();
    }

    private static async Task WritePacketAsync(NetworkStream stream, byte[] payload, CancellationToken ct)
    {
        using var frame = new MemoryStream();
        WriteVarInt(frame, payload.Length);
        frame.Write(payload, 0, payload.Length);
        var bytes = frame.ToArray();
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    private static void WriteVarInt(Stream stream, int value)
    {
        var unsigned = (uint)value;
        while (true)
        {
            if ((unsigned & ~0x7Fu) == 0)
            {
                stream.WriteByte((byte)unsigned);
                return;
            }
            stream.WriteByte((byte)((unsigned & 0x7Fu) | 0x80u));
            unsigned >>= 7;
        }
    }

    private static void WriteString(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarInt(stream, bytes.Length);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteUShortBigEndian(Stream stream, ushort value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)(value & 0xFF));
    }

    private static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken ct)
    {
        int value = 0;
        int position = 0;
        var buf = new byte[1];

        while (true)
        {
            var read = await stream.ReadAsync(buf, ct);
            if (read == 0) throw new EndOfStreamException("Connection closed while reading VarInt.");

            byte current = buf[0];
            value |= (current & 0x7F) << position;
            if ((current & 0x80) == 0) break;

            position += 7;
            if (position >= 32) throw new InvalidDataException("VarInt too big.");
        }

        return value;
    }

    private static int ReadVarInt(Stream stream)
    {
        int value = 0;
        int position = 0;

        while (true)
        {
            var b = stream.ReadByte();
            if (b < 0) throw new EndOfStreamException("Unexpected end of stream while reading VarInt.");

            value |= (b & 0x7F) << position;
            if ((b & 0x80) == 0) break;

            position += 7;
            if (position >= 32) throw new InvalidDataException("VarInt too big.");
        }

        return value;
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int length, CancellationToken ct)
    {
        var buffer = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), ct);
            if (read == 0) throw new EndOfStreamException("Connection closed before full packet received.");
            offset += read;
        }
        return buffer;
    }
}

public sealed record PingResult(
    bool Online,
    long? LatencyMs,
    string? VersionName,
    int? ProtocolVersion,
    int OnlinePlayers,
    int MaxPlayers,
    string? Motd,
    List<OnlinePlayerInfo> SamplePlayers,
    string? Error);
