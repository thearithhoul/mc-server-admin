using System.Text.Json.Serialization;

namespace MinecraftAdmin.Models;

public sealed class AdminOptions
{
    public const string SectionName = "MinecraftAdmin";

    public string ServerDirectory { get; set; } = "/mc-server";
    public string ServerHost { get; set; } = "host.docker.internal";
    public int ServerPort { get; set; } = 25565;
    public string RconHost { get; set; } = "";
    public int RconPort { get; set; } = 0;
    public string RconPassword { get; set; } = "";
    public string AdminUsername { get; set; } = "admin";
    public string AdminPassword { get; set; } = "changeme123";
    public int SessionTimeoutHours { get; set; } = 12;
    public int MaxModUploadMb { get; set; } = 100;
    public int MaxWorldUploadMb { get; set; } = 1024;
    public string ControlMode { get; set; } = "auto";
    public string SystemdServiceName { get; set; } = "minecraft";
}

public sealed record LoginRequest(string Username, string Password);

public sealed record AuthStatusResponse(
    bool Authenticated,
    string? Username,
    bool UsingDefaultPassword);

public sealed record ServerStatusResponse(
    bool Online,
    string Host,
    int Port,
    long? LatencyMs,
    string? VersionName,
    int? ProtocolVersion,
    int OnlinePlayers,
    int MaxPlayers,
    string? Motd,
    List<OnlinePlayerInfo> SamplePlayers,
    bool RconEnabled,
    bool RconConfigured,
    bool RconConnected,
    string? PingError);

public sealed record OnlinePlayerInfo(string Name, string Id);

public sealed record OnlinePlayerDetail(
    string Name,
    string Uuid,
    bool IsOp,
    int? OpLevel,
    bool IsWhitelisted);

public sealed record OnlinePlayersResponse(
    bool ServerOnline,
    int OnlineCount,
    int MaxPlayers,
    string Source,
    bool RconConnected,
    List<OnlinePlayerDetail> Players);

public sealed record KickPlayerRequest(
    string Name,
    string? Reason = null);

public sealed record DashboardSummaryResponse(
    ServerStatusResponse Status,
    string ServerDirectory,
    bool DirectoryExists,
    string? MinRam,
    string? MaxRam,
    bool EulaAccepted,
    bool OnlineMode,
    bool WhitelistEnabled,
    string Difficulty,
    string Gamemode,
    int EnabledModsCount,
    int DisabledModsCount,
    int BackupsCount,
    long WorldSizeBytes,
    long BackupsSizeBytes,
    long? DiskFreeBytes,
    long? DiskTotalBytes,
    List<string> Warnings,
    List<ModInfo> ActiveMods);

public sealed record PropertiesDocumentResponse(
    Dictionary<string, string> Properties,
    string RawContent,
    bool FileExists,
    DateTimeOffset? LastModified);

public sealed record SavePropertiesRequest(
    Dictionary<string, string>? Properties,
    string? RawContent,
    bool UseRaw = false);

public sealed record JvmConfigResponse(
    string MinRam,
    string MaxRam,
    string RawContent,
    bool EulaAccepted,
    string EulaRawContent,
    bool JvmFileExists);

public sealed record SaveJvmConfigRequest(
    string? MinRam,
    string? MaxRam,
    string? RawContent,
    bool UseRaw = false);

public sealed record SaveEulaRequest(bool Accepted);

public sealed record EnableRconResponse(
    int Port,
    string Password,
    string Message);

public sealed class WhitelistEntry
{
    [JsonPropertyName("uuid")]
    public string Uuid { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";
}

public sealed class OpEntry
{
    [JsonPropertyName("uuid")]
    public string Uuid { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("level")]
    public int Level { get; set; } = 4;

    [JsonPropertyName("bypassesPlayerLimit")]
    public bool BypassesPlayerLimit { get; set; } = false;
}

public sealed class BannedPlayerEntry
{
    [JsonPropertyName("uuid")]
    public string Uuid { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("created")]
    public string Created { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "AdminPanel";

    [JsonPropertyName("expires")]
    public string Expires { get; set; } = "forever";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "Banned by an operator.";
}

public sealed class BannedIpEntry
{
    [JsonPropertyName("ip")]
    public string Ip { get; set; } = "";

    [JsonPropertyName("created")]
    public string Created { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "AdminPanel";

    [JsonPropertyName("expires")]
    public string Expires { get; set; } = "forever";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "Banned by an operator.";
}

public sealed record PlayersDataResponse(
    List<WhitelistEntry> Whitelist,
    List<OpEntry> Ops,
    List<BannedPlayerEntry> BannedPlayers,
    List<BannedIpEntry> BannedIps,
    bool WhitelistEnabled,
    bool OnlineMode);

public sealed record PlayerActionRequest(
    string Name,
    string? Uuid = null,
    int Level = 4,
    bool BypassesPlayerLimit = false,
    string? Reason = null,
    bool SyncRcon = true);

public sealed record BanIpRequest(
    string Ip,
    string? Reason = null,
    bool SyncRcon = true);

public sealed record ModInfo(
    string FileName,
    string DisplayName,
    bool Enabled,
    long SizeBytes,
    DateTimeOffset LastModified,
    string? ModId = null,
    string? Version = null,
    string? Loader = null);

public sealed record WorldInfo(
    string Name,
    bool IsActive,
    bool HasLevelDat,
    bool HasNether,
    bool HasEnd,
    bool HasSessionLock,
    long SizeBytes,
    DateTimeOffset LastModified);

public sealed record WorldsListResponse(
    string ActiveLevelName,
    List<WorldInfo> Worlds,
    int MaxWorldUploadMb);

public sealed record WorldUploadInitResponse(
    string UploadId,
    int ChunkSizeBytes,
    int MaxWorldUploadMb);

public sealed record WorldUploadCompleteRequest(
    string FileName,
    string? WorldName = null,
    bool Activate = true,
    bool BackupExisting = true);

public sealed record WorldUploadResponse(
    WorldInfo World,
    string? BackupFileName,
    bool Activated,
    string Message);

public sealed record ConfigFileInfo(
    string RelativePath,
    string Name,
    long SizeBytes,
    DateTimeOffset LastModified);

public sealed record ConfigFileContentResponse(
    string RelativePath,
    string Content,
    long SizeBytes,
    DateTimeOffset LastModified);

public sealed record SaveConfigFileRequest(
    string RelativePath,
    string Content);

public sealed record RconCommandRequest(string Command);

public sealed record RconCommandResponse(
    bool Success,
    string Command,
    string Output,
    string? Error = null);

public sealed record LogFileInfo(
    string Name,
    long SizeBytes,
    DateTimeOffset LastModified);

public sealed record LogsResponse(
    string FileName,
    List<string> Lines,
    int TotalLines,
    List<LogFileInfo> AvailableFiles);

public sealed record BackupInfo(
    string FileName,
    long SizeBytes,
    DateTimeOffset CreatedAt);

public sealed record CreateBackupResponse(
    BackupInfo Backup,
    bool UsedRconFlush,
    string Message);

public sealed record ServerControlStatusResponse(
    string Mode,
    string ServiceName,
    bool Ready,
    bool BridgeDetected,
    string? ServiceState,
    string Message);

public sealed record ServerPowerActionResponse(
    bool Success,
    string Action,
    string Method,
    string? ServiceState,
    string Message);
