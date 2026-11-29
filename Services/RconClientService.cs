using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using MinecraftAdmin.Models;

namespace MinecraftAdmin.Services;

/// <summary>
/// Implements the Source RCON TCP protocol used by Minecraft dedicated servers.
/// Automatically falls back to rcon.port and rcon.password from server.properties.
/// </summary>
public sealed partial class RconClientService
{
    private const int TypeAuth = 3;
    private const int TypeAuthResponse = 2;
    private const int TypeExecCommand = 2;

    private readonly IOptions<AdminOptions> _options;
    private readonly ServerConfigService _configService;

    public RconClientService(IOptions<AdminOptions> options, ServerConfigService configService)
    {
        _options = options;
        _configService = configService;
    }

    public RconConnectionSettings ResolveSettings()
    {
        var opts = _options.Value;
        var props = _configService.ReadPropertiesDictionary();

        var enabledInProps = props.TryGetValue("enable-rcon", out var enabledVal) &&
                             enabledVal.Equals("true", StringComparison.OrdinalIgnoreCase);

        var host = !string.IsNullOrWhiteSpace(opts.RconHost) ? opts.RconHost : opts.ServerHost;
        if (string.IsNullOrWhiteSpace(host)) host = "127.0.0.1";

        int port = opts.RconPort;
        if (port <= 0 && props.TryGetValue("rcon.port", out var propPort) && int.TryParse(propPort, out var parsedPort))
        {
            port = parsedPort;
        }
        if (port <= 0) port = 25575;

        var password = !string.IsNullOrWhiteSpace(opts.RconPassword)
            ? opts.RconPassword
            : (props.TryGetValue("rcon.password", out var propPwd) ? propPwd : "");

        var isConfigured = !string.IsNullOrWhiteSpace(password);
        return new RconConnectionSettings(host, port, password, enabledInProps, isConfigured);
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct = default)
    {
        var list = await GetOnlinePlayersViaRconAsync(ct);
        return list.Connected;
    }

    public async Task<RconPlayerListResult> GetOnlinePlayersViaRconAsync(CancellationToken ct = default)
    {
        var settings = ResolveSettings();
        if (!settings.IsConfigured)
            return new RconPlayerListResult(false, 0, 0, new List<OnlinePlayerInfo>(), null);

        var result = await ExecuteCommandAsync("list uuids", timeoutMs: 2500, ct: ct);
        if (!result.Success)
            return new RconPlayerListResult(false, 0, 0, new List<OnlinePlayerInfo>(), result.Error);

        return ParseListOutput(result.Output);
    }

    public static RconPlayerListResult ParseListOutput(string rawOutput)
    {
        var clean = McFormatRegex().Replace(rawOutput ?? "", "").Trim();
        int onlineCount = 0;
        int maxPlayers = 0;

        var countMatch = ListHeaderCountRegex().Match(clean);
        if (countMatch.Success)
        {
            int.TryParse(countMatch.Groups[1].Value, out onlineCount);
            int.TryParse(countMatch.Groups[2].Value, out maxPlayers);
        }

        var players = new List<OnlinePlayerInfo>();
        var colonIdx = clean.IndexOf(':');
        if (colonIdx >= 0 && colonIdx + 1 < clean.Length)
        {
            var namesPart = clean[(colonIdx + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(namesPart))
            {
                foreach (var rawToken in namesPart.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var token = rawToken.Trim();
                    if (string.IsNullOrWhiteSpace(token))
                        continue;

                    var uuidMatch = PlayerWithUuidRegex().Match(token);
                    if (uuidMatch.Success)
                    {
                        var name = uuidMatch.Groups[1].Value.Trim();
                        var uuid = uuidMatch.Groups[2].Value.Trim();
                        if (!string.IsNullOrWhiteSpace(name))
                            players.Add(new OnlinePlayerInfo(name, uuid));
                    }
                    else
                    {
                        players.Add(new OnlinePlayerInfo(token, ""));
                    }
                }
            }
        }

        if (onlineCount == 0 && players.Count > 0)
            onlineCount = players.Count;

        return new RconPlayerListResult(true, onlineCount, maxPlayers, players, null);
    }

    public async Task<RconCommandResponse> ExecuteCommandAsync(string command, int timeoutMs = 5000, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            return new RconCommandResponse(false, command, "", "Command cannot be empty.");

        var settings = ResolveSettings();
        if (!settings.IsConfigured)
        {
            return new RconCommandResponse(
                false,
                command,
                "",
                "RCON password is not configured. Enable RCON in Server Properties (enable-rcon=true and rcon.password) and restart the Minecraft server.");
        }

        using var client = new TcpClient();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, timeoutCts.Token);
            using var stream = client.GetStream();

            // 1. Authenticate
            const int authId = 1001;
            await SendPacketAsync(stream, authId, TypeAuth, settings.Password, timeoutCts.Token);

            // Some servers send an empty response packet before the auth response
            RconPacket authResp = await ReadPacketAsync(stream, timeoutCts.Token);
            if (authResp.Type != TypeAuthResponse && authResp.Id != -1)
            {
                authResp = await ReadPacketAsync(stream, timeoutCts.Token);
            }

            if (authResp.Id == -1)
            {
                return new RconCommandResponse(false, command, "", "RCON authentication failed. Verify rcon.password matches server.properties.");
            }

            // 2. Execute command + send a sentinel packet so multi-packet responses terminate reliably
            const int cmdId = 1002;
            const int sentinelId = 1003;
            await SendPacketAsync(stream, cmdId, TypeExecCommand, command.Trim(), timeoutCts.Token);
            await SendPacketAsync(stream, sentinelId, TypeExecCommand, "", timeoutCts.Token);

            var output = new StringBuilder();
            while (true)
            {
                RconPacket packet;
                try
                {
                    packet = await ReadPacketAsync(stream, timeoutCts.Token);
                }
                catch (EndOfStreamException)
                {
                    // Server closed connection (e.g., after 'stop' command)
                    break;
                }

                if (packet.Id == sentinelId)
                {
                    break;
                }

                if (packet.Id == cmdId)
                {
                    output.Append(packet.Body);
                }
            }

            return new RconCommandResponse(true, command, output.ToString());
        }
        catch (OperationCanceledException)
        {
            return new RconCommandResponse(false, command, "", $"RCON connection to {settings.Host}:{settings.Port} timed out.");
        }
        catch (Exception ex)
        {
            return new RconCommandResponse(false, command, "", $"RCON error ({settings.Host}:{settings.Port}): {ex.Message}");
        }
    }

    private static async Task SendPacketAsync(NetworkStream stream, int requestId, int type, string body, CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var packetLength = 4 + 4 + bodyBytes.Length + 2; // id + type + body + 2 null bytes
        var buffer = new byte[4 + packetLength];

        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), packetLength);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), requestId);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8, 4), type);
        Buffer.BlockCopy(bodyBytes, 0, buffer, 12, bodyBytes.Length);
        buffer[12 + bodyBytes.Length] = 0;
        buffer[13 + bodyBytes.Length] = 0;

        await stream.WriteAsync(buffer, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<RconPacket> ReadPacketAsync(NetworkStream stream, CancellationToken ct)
    {
        var lenBytes = await ReadExactAsync(stream, 4, ct);
        var length = BinaryPrimitives.ReadInt32LittleEndian(lenBytes);
        if (length < 10 || length > 1_048_576)
            throw new InvalidDataException($"Invalid RCON packet length: {length}");

        var payload = await ReadExactAsync(stream, length, ct);
        var id = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4));
        var type = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4, 4));
        var bodyLen = Math.Max(0, length - 10);
        var body = Encoding.UTF8.GetString(payload, 8, bodyLen);

        return new RconPacket(id, type, body);
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (read == 0) throw new EndOfStreamException("RCON stream closed.");
            offset += read;
        }
        return buffer;
    }

    private sealed record RconPacket(int Id, int Type, string Body);

    [GeneratedRegex(@"\u00A7[0-9a-fk-orA-FK-OR]")]
    private static partial Regex McFormatRegex();

    [GeneratedRegex(@"(\d+)\s+(?:of a max of|out of maximum|/)\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ListHeaderCountRegex();

    [GeneratedRegex(@"^(.+?)\s*\(([0-9a-fA-F-]{32,36})\)$")]
    private static partial Regex PlayerWithUuidRegex();
}

public sealed record RconPlayerListResult(
    bool Connected,
    int OnlineCount,
    int MaxPlayers,
    List<OnlinePlayerInfo> Players,
    string? Error);

public sealed record RconConnectionSettings(
    string Host,
    int Port,
    string Password,
    bool EnabledInProperties,
    bool IsConfigured);
