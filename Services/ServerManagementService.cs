using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using MinecraftAdmin.Models;

namespace MinecraftAdmin.Services;

public sealed partial class ServerManagementService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] BackupTargets =
    [
        "world",
        "mods",
        "config",
        "server.properties",
        "user_jvm_args.txt",
        "ops.json",
        "whitelist.json",
        "banned-players.json",
        "banned-ips.json"
    ];

    private static readonly HashSet<string> ReservedServerDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "mods",
        "config",
        "libraries",
        "logs",
        "backups",
        "scripts",
        "systemd",
        "crash-reports",
        "defaultconfigs",
        "versions",
        "cache",
        "plugins",
        "datapacks",
        "resourcepacks",
        "shaderpacks",
        ".fabric",
        ".mixin.out"
    };

    private const int DefaultWorldChunkSizeBytes = 32 * 1024 * 1024; // 32 MB (safe under Cloudflare 100 MB limit)
    private static readonly StringComparison PathNameComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private readonly MinecraftPathService _paths;
    private readonly ServerConfigService _config;
    private readonly RconClientService _rcon;
    private readonly MinecraftPingService _ping;
    private readonly IOptions<AdminOptions> _options;
    private readonly object _playersLock = new();
    private readonly ConcurrentDictionary<string, ModMetadataCacheEntry> _modMetaCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _worldUploadTempDir = Path.Combine(Path.GetTempPath(), "mc-admin-world-uploads");

    private sealed record ModMetadataCacheEntry(long Length, DateTime LastWriteUtc, string? DisplayName, string? ModId, string? Version, string? Loader);

    public ServerManagementService(
        MinecraftPathService paths,
        ServerConfigService config,
        RconClientService rcon,
        MinecraftPingService ping,
        IOptions<AdminOptions> options)
    {
        _paths = paths;
        _config = config;
        _rcon = rcon;
        _ping = ping;
        _options = options;
    }

    // ==================== PLAYERS ====================

    public PlayersDataResponse GetPlayersData()
    {
        var props = _config.ReadPropertiesDictionary();
        var whitelistEnabled = props.TryGetValue("white-list", out var wl) && wl.Equals("true", StringComparison.OrdinalIgnoreCase);
        var onlineMode = !props.TryGetValue("online-mode", out var om) || om.Equals("true", StringComparison.OrdinalIgnoreCase);

        return new PlayersDataResponse(
            ReadJsonList<WhitelistEntry>("whitelist.json"),
            ReadJsonList<OpEntry>("ops.json"),
            ReadJsonList<BannedPlayerEntry>("banned-players.json"),
            ReadJsonList<BannedIpEntry>("banned-ips.json"),
            whitelistEnabled,
            onlineMode);
    }

    public async Task<(PlayersDataResponse Data, string? RconNote)> AddWhitelistAsync(PlayerActionRequest req, CancellationToken ct)
    {
        var name = ValidatePlayerName(req.Name);
        var uuid = string.IsNullOrWhiteSpace(req.Uuid) ? ComputeOfflineUuid(name) : req.Uuid.Trim();

        lock (_playersLock)
        {
            var list = ReadJsonList<WhitelistEntry>("whitelist.json");
            if (!list.Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(new WhitelistEntry { Name = name, Uuid = uuid });
                WriteJsonList("whitelist.json", list);
            }
        }

        string? rconNote = null;
        if (req.SyncRcon)
        {
            var resp = await _rcon.ExecuteCommandAsync($"whitelist reload", ct: ct);
            rconNote = resp.Success ? resp.Output : null;
        }

        return (GetPlayersData(), rconNote);
    }

    public async Task<(PlayersDataResponse Data, string? RconNote)> RemoveWhitelistAsync(string name, bool syncRcon, CancellationToken ct)
    {
        name = ValidatePlayerName(name);
        lock (_playersLock)
        {
            var list = ReadJsonList<WhitelistEntry>("whitelist.json");
            list.RemoveAll(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            WriteJsonList("whitelist.json", list);
        }

        string? rconNote = null;
        if (syncRcon)
        {
            var resp = await _rcon.ExecuteCommandAsync("whitelist reload", ct: ct);
            rconNote = resp.Success ? resp.Output : null;
        }

        return (GetPlayersData(), rconNote);
    }

    public async Task<(PlayersDataResponse Data, string? RconNote)> AddOpAsync(PlayerActionRequest req, CancellationToken ct)
    {
        var name = ValidatePlayerName(req.Name);
        var uuid = string.IsNullOrWhiteSpace(req.Uuid) ? ComputeOfflineUuid(name) : req.Uuid.Trim();
        var level = Math.Clamp(req.Level, 1, 4);

        lock (_playersLock)
        {
            var list = ReadJsonList<OpEntry>("ops.json");
            var existing = list.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Level = level;
                existing.BypassesPlayerLimit = req.BypassesPlayerLimit;
            }
            else
            {
                list.Add(new OpEntry
                {
                    Name = name,
                    Uuid = uuid,
                    Level = level,
                    BypassesPlayerLimit = req.BypassesPlayerLimit
                });
            }
            WriteJsonList("ops.json", list);
        }

        string? rconNote = null;
        if (req.SyncRcon)
        {
            var resp = await _rcon.ExecuteCommandAsync($"op {name}", ct: ct);
            rconNote = resp.Success ? resp.Output : null;
        }

        return (GetPlayersData(), rconNote);
    }

    public async Task<(PlayersDataResponse Data, string? RconNote)> RemoveOpAsync(string name, bool syncRcon, CancellationToken ct)
    {
        name = ValidatePlayerName(name);
        lock (_playersLock)
        {
            var list = ReadJsonList<OpEntry>("ops.json");
            list.RemoveAll(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            WriteJsonList("ops.json", list);
        }

        string? rconNote = null;
        if (syncRcon)
        {
            var resp = await _rcon.ExecuteCommandAsync($"deop {name}", ct: ct);
            rconNote = resp.Success ? resp.Output : null;
        }

        return (GetPlayersData(), rconNote);
    }

    public async Task<(PlayersDataResponse Data, string? RconNote)> BanPlayerAsync(PlayerActionRequest req, CancellationToken ct)
    {
        var name = ValidatePlayerName(req.Name);
        var uuid = string.IsNullOrWhiteSpace(req.Uuid) ? ComputeOfflineUuid(name) : req.Uuid.Trim();
        var reason = string.IsNullOrWhiteSpace(req.Reason) ? "Banned by an operator." : req.Reason.Trim();

        lock (_playersLock)
        {
            var list = ReadJsonList<BannedPlayerEntry>("banned-players.json");
            list.RemoveAll(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            list.Add(new BannedPlayerEntry
            {
                Name = name,
                Uuid = uuid,
                Created = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss +0000"),
                Source = "AdminPanel",
                Expires = "forever",
                Reason = reason
            });
            WriteJsonList("banned-players.json", list);
        }

        string? rconNote = null;
        if (req.SyncRcon)
        {
            var resp = await _rcon.ExecuteCommandAsync($"ban {name} {reason}", ct: ct);
            rconNote = resp.Success ? resp.Output : null;
        }

        return (GetPlayersData(), rconNote);
    }

    public async Task<(PlayersDataResponse Data, string? RconNote)> UnbanPlayerAsync(string name, bool syncRcon, CancellationToken ct)
    {
        name = ValidatePlayerName(name);
        lock (_playersLock)
        {
            var list = ReadJsonList<BannedPlayerEntry>("banned-players.json");
            list.RemoveAll(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            WriteJsonList("banned-players.json", list);
        }

        string? rconNote = null;
        if (syncRcon)
        {
            var resp = await _rcon.ExecuteCommandAsync($"pardon {name}", ct: ct);
            rconNote = resp.Success ? resp.Output : null;
        }

        return (GetPlayersData(), rconNote);
    }

    public async Task<(PlayersDataResponse Data, string? RconNote)> BanIpAsync(BanIpRequest req, CancellationToken ct)
    {
        var ip = (req.Ip ?? "").Trim();
        if (string.IsNullOrWhiteSpace(ip) || !System.Net.IPAddress.TryParse(ip, out _))
            throw new ArgumentException("Please enter a valid IPv4 or IPv6 address.");

        var reason = string.IsNullOrWhiteSpace(req.Reason) ? "Banned by an operator." : req.Reason.Trim();

        lock (_playersLock)
        {
            var list = ReadJsonList<BannedIpEntry>("banned-ips.json");
            list.RemoveAll(e => e.Ip.Equals(ip, StringComparison.OrdinalIgnoreCase));
            list.Add(new BannedIpEntry
            {
                Ip = ip,
                Created = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss +0000"),
                Source = "AdminPanel",
                Expires = "forever",
                Reason = reason
            });
            WriteJsonList("banned-ips.json", list);
        }

        string? rconNote = null;
        if (req.SyncRcon)
        {
            var resp = await _rcon.ExecuteCommandAsync($"ban-ip {ip} {reason}", ct: ct);
            rconNote = resp.Success ? resp.Output : null;
        }

        return (GetPlayersData(), rconNote);
    }

    public async Task<(PlayersDataResponse Data, string? RconNote)> UnbanIpAsync(string ip, bool syncRcon, CancellationToken ct)
    {
        ip = (ip ?? "").Trim();
        lock (_playersLock)
        {
            var list = ReadJsonList<BannedIpEntry>("banned-ips.json");
            list.RemoveAll(e => e.Ip.Equals(ip, StringComparison.OrdinalIgnoreCase));
            WriteJsonList("banned-ips.json", list);
        }

        string? rconNote = null;
        if (syncRcon)
        {
            var resp = await _rcon.ExecuteCommandAsync($"pardon-ip {ip}", ct: ct);
            rconNote = resp.Success ? resp.Output : null;
        }

        return (GetPlayersData(), rconNote);
    }

    public OnlinePlayersResponse BuildOnlinePlayersResponse(ServerStatusResponse status, string source)
    {
        var ops = ReadJsonList<OpEntry>("ops.json");
        var whitelist = ReadJsonList<WhitelistEntry>("whitelist.json");

        var opsByName = ops
            .Where(o => !string.IsNullOrWhiteSpace(o.Name))
            .GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var wlNames = new HashSet<string>(
            whitelist.Where(w => !string.IsNullOrWhiteSpace(w.Name)).Select(w => w.Name),
            StringComparer.OrdinalIgnoreCase);

        var players = status.SamplePlayers
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p =>
            {
                var isOp = opsByName.TryGetValue(p.Name, out var opEntry);
                var uuid = !string.IsNullOrWhiteSpace(p.Id)
                    ? p.Id
                    : (opEntry?.Uuid ?? "");

                return new OnlinePlayerDetail(
                    p.Name,
                    uuid,
                    isOp,
                    isOp ? opEntry!.Level : null,
                    wlNames.Contains(p.Name));
            })
            .ToList();

        return new OnlinePlayersResponse(
            status.Online || status.RconConnected,
            status.OnlinePlayers,
            status.MaxPlayers,
            source,
            status.RconConnected,
            players);
    }

    public async Task<RconCommandResponse> KickPlayerAsync(KickPlayerRequest req, CancellationToken ct)
    {
        var name = ValidatePlayerName(req.Name);
        var reason = (req.Reason ?? "").Replace("\r", "").Replace("\n", "").Trim();
        var cmd = string.IsNullOrWhiteSpace(reason) ? $"kick {name}" : $"kick {name} {reason}";
        return await _rcon.ExecuteCommandAsync(cmd, timeoutMs: 5000, ct: ct);
    }

    /// <summary>
    /// Computes Minecraft's exact offline-mode UUID v3: MD5("OfflinePlayer:" + username).
    /// </summary>
    public static string ComputeOfflineUuid(string playerName)
    {
        var input = Encoding.UTF8.GetBytes("OfflinePlayer:" + playerName);
        var hash = MD5.HashData(input);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30); // version 3
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // IETF variant

        return $"{Convert.ToHexString(hash, 0, 4)}-{Convert.ToHexString(hash, 4, 2)}-{Convert.ToHexString(hash, 6, 2)}-{Convert.ToHexString(hash, 8, 2)}-{Convert.ToHexString(hash, 10, 6)}"
            .ToLowerInvariant();
    }

    // ==================== MODS ====================

    public List<ModInfo> ListMods(string? statusFilter = null)
    {
        var modsDir = _paths.ResolveSafePath("mods");
        if (!Directory.Exists(modsDir))
            return new List<ModInfo>();

        var result = new List<ModInfo>();
        foreach (var file in Directory.EnumerateFiles(modsDir))
        {
            var name = Path.GetFileName(file);
            bool isEnabled = name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
            bool isDisabled = name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase);
            if (!isEnabled && !isDisabled)
                continue;

            if (string.Equals(statusFilter, "enabled", StringComparison.OrdinalIgnoreCase) && !isEnabled)
                continue;
            if (string.Equals(statusFilter, "disabled", StringComparison.OrdinalIgnoreCase) && !isDisabled)
                continue;

            result.Add(BuildModInfo(file, name, isEnabled));
        }

        return result
            .OrderByDescending(m => m.Enabled)
            .ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public ModInfo ToggleMod(string fileName)
    {
        var currentPath = _paths.ResolveSafeChild("mods", fileName);
        if (!File.Exists(currentPath))
            throw new FileNotFoundException("Mod file not found.", fileName);

        string targetName;
        if (fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
        {
            targetName = fileName + ".disabled";
        }
        else if (fileName.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
        {
            targetName = fileName[..^".disabled".Length];
        }
        else
        {
            throw new InvalidOperationException("Only .jar and .jar.disabled files can be toggled.");
        }

        var targetPath = _paths.ResolveSafeChild("mods", targetName);
        File.Move(currentPath, targetPath, overwrite: true);
        _modMetaCache.TryRemove(currentPath, out _);

        var enabled = targetName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
        return BuildModInfo(targetPath, targetName, enabled);
    }

    public async Task<ModInfo> UploadModAsync(IFormFile file, int maxSizeMb, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            throw new ArgumentException("Uploaded file is empty.");

        if (file.Length > (long)maxSizeMb * 1024 * 1024)
            throw new ArgumentException($"Mod file exceeds maximum allowed size of {maxSizeMb} MB.");

        var fileName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only .jar mod files are allowed.");

        // Verify ZIP/JAR magic bytes (PK)
        var header = new byte[4];
        await using (var checkStream = file.OpenReadStream())
        {
            var read = await checkStream.ReadAsync(header, ct);
            if (read < 4 || header[0] != 0x50 || header[1] != 0x4B)
                throw new ArgumentException("Invalid .jar file (missing ZIP archive header).");
        }

        var modsDir = _paths.ResolveSafePath("mods");
        Directory.CreateDirectory(modsDir);
        var targetPath = _paths.ResolveSafeChild("mods", fileName);

        await using (var outStream = File.Create(targetPath))
        {
            await file.CopyToAsync(outStream, ct);
        }

        _paths.MatchRootOwnership(targetPath);
        _modMetaCache.TryRemove(targetPath, out _);
        return BuildModInfo(targetPath, fileName, true);
    }

    public async Task<List<ModInfo>> UploadModPackZipAsync(IFormFile file, int maxSizeMb, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            throw new ArgumentException("Uploaded archive is empty.");

        if (file.Length > (long)maxSizeMb * 1024 * 1024)
            throw new ArgumentException($"Mod pack archive exceeds maximum allowed size of {maxSizeMb} MB.");

        var archiveName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(archiveName) || !archiveName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only .zip mod pack archives are allowed.");

        var tempZip = Path.Combine(Path.GetTempPath(), $"mc-modpack-{Guid.NewGuid():N}.zip");
        try
        {
            await using (var fs = File.Create(tempZip))
            {
                await file.CopyToAsync(fs, ct);
            }

            if (!HasZipMagicBytes(tempZip))
                throw new ArgumentException("Invalid .zip file (missing ZIP archive header).");

            var modsDir = _paths.ResolveSafePath("mods");
            Directory.CreateDirectory(modsDir);

            var installed = new List<ModInfo>();
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(tempZip);
                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.Name))
                        continue;

                    var normalized = entry.FullName.Replace('\\', '/');
                    if (normalized.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!entry.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var safeFileName = Path.GetFileName(entry.Name);
                    var targetPath = _paths.ResolveSafeChild("mods", safeFileName);
                    using (var src = entry.Open())
                    using (var dst = File.Create(targetPath))
                    {
                        src.CopyTo(dst);
                    }

                    _paths.MatchRootOwnership(targetPath);
                    _modMetaCache.TryRemove(targetPath, out _);
                    installed.Add(BuildModInfo(targetPath, safeFileName, true));
                }
            }, ct);

            if (installed.Count == 0)
                throw new ArgumentException("No .jar mod files were found inside the uploaded .zip archive.");

            return installed.OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { /* ignore */ }
        }
    }

    public void DeleteMod(string fileName)
    {
        if (!fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
            !fileName.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only .jar or .jar.disabled files can be deleted.");
        }

        var path = _paths.ResolveSafeChild("mods", fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException("Mod file not found.", fileName);

        File.Delete(path);
        _modMetaCache.TryRemove(path, out _);
    }

    private ModInfo BuildModInfo(string filePath, string fileName, bool enabled)
    {
        var info = new FileInfo(filePath);
        var fallbackName = enabled
            ? fileName[..^".jar".Length]
            : fileName[..^".jar.disabled".Length];

        var meta = ReadModJarMetadataCached(filePath, info.Length, info.LastWriteTimeUtc);
        var displayName = !string.IsNullOrWhiteSpace(meta.DisplayName) ? meta.DisplayName : fallbackName;

        return new ModInfo(
            fileName,
            displayName,
            enabled,
            info.Length,
            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
            meta.ModId,
            meta.Version,
            meta.Loader);
    }

    private ModMetadataCacheEntry ReadModJarMetadataCached(string filePath, long length, DateTime lastWriteUtc)
    {
        if (_modMetaCache.TryGetValue(filePath, out var cached) &&
            cached.Length == length &&
            cached.LastWriteUtc == lastWriteUtc)
        {
            return cached;
        }

        var parsed = ParseModJarMetadata(filePath, length, lastWriteUtc);
        _modMetaCache[filePath] = parsed;
        return parsed;
    }

    private static ModMetadataCacheEntry ParseModJarMetadata(string filePath, long length, DateTime lastWriteUtc)
    {
        string? displayName = null;
        string? modId = null;
        string? version = null;
        string? loader = null;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

            var neoToml = archive.GetEntry("META-INF/neoforge.mods.toml");
            var forgeToml = neoToml ?? archive.GetEntry("META-INF/mods.toml");
            if (forgeToml is not null)
            {
                loader = neoToml is not null ? "NeoForge" : "Forge";
                using var reader = new StreamReader(forgeToml.Open(), Encoding.UTF8);
                var toml = reader.ReadToEnd();
                (displayName, modId, version) = ParseModsToml(toml);

                if (string.Equals(version, "${file.jarVersion}", StringComparison.OrdinalIgnoreCase))
                {
                    version = ReadManifestImplementationVersion(archive);
                }
            }
            else
            {
                var fabricJson = archive.GetEntry("fabric.mod.json");
                if (fabricJson is not null)
                {
                    loader = "Fabric";
                    using var reader = new StreamReader(fabricJson.Open(), Encoding.UTF8);
                    using var doc = JsonDocument.Parse(reader.ReadToEnd());
                    var root = doc.RootElement;
                    if (root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                        displayName = n.GetString();
                    if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                        modId = id.GetString();
                    if (root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                        version = v.GetString();
                }
            }
        }
        catch
        {
            // Ignore malformed or non-standard jars; fall back to filename
        }

        return new ModMetadataCacheEntry(length, lastWriteUtc, displayName, modId, version, loader);
    }

    private static (string? DisplayName, string? ModId, string? Version) ParseModsToml(string toml)
    {
        string? displayName = null;
        string? modId = null;
        string? version = null;
        bool inModsSection = false;

        using var reader = new StringReader(toml);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            if (line.StartsWith("[[mods]]", StringComparison.OrdinalIgnoreCase))
            {
                if (inModsSection && (modId is not null || displayName is not null))
                    break;
                inModsSection = true;
                continue;
            }

            if (inModsSection && line.StartsWith('['))
            {
                // Left the first [[mods]] block (e.g., [[dependencies...]])
                break;
            }

            if (!inModsSection)
                continue;

            var match = TomlStringPropRegex().Match(line);
            if (!match.Success)
                continue;

            var key = match.Groups[1].Value;
            var val = match.Groups[2].Value.Trim();
            if (key.Equals("displayName", StringComparison.OrdinalIgnoreCase) && displayName is null)
                displayName = val;
            else if (key.Equals("modId", StringComparison.OrdinalIgnoreCase) && modId is null)
                modId = val;
            else if (key.Equals("version", StringComparison.OrdinalIgnoreCase) && version is null)
                version = val;
        }

        return (displayName, modId, version);
    }

    private static string? ReadManifestImplementationVersion(ZipArchive archive)
    {
        var manifest = archive.GetEntry("META-INF/MANIFEST.MF");
        if (manifest is null) return null;

        using var reader = new StreamReader(manifest.Open(), Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.StartsWith("Implementation-Version:", StringComparison.OrdinalIgnoreCase))
            {
                var val = line["Implementation-Version:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(val))
                    return val;
            }
        }
        return null;
    }

    // ==================== WORLDS ====================

    public WorldsListResponse ListWorlds(int maxWorldUploadMb)
    {
        var props = _config.ReadPropertiesDictionary();
        var activeLevelName = props.TryGetValue("level-name", out var lvl) && !string.IsNullOrWhiteSpace(lvl)
            ? lvl.Trim()
            : "world";

        var worlds = new List<WorldInfo>();
        if (Directory.Exists(_paths.RootDirectory))
        {
            foreach (var dir in Directory.EnumerateDirectories(_paths.RootDirectory))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.'))
                    continue;

                if (ReservedServerDirectories.Contains(name))
                    continue;

                var hasLevelDat = File.Exists(Path.Combine(dir, "level.dat"));
                var isActive = name.Equals(activeLevelName, PathNameComparison);

                if (!hasLevelDat && !isActive)
                    continue;

                worlds.Add(BuildWorldInfo(dir, name, isActive));
            }
        }

        worlds = worlds
            .OrderByDescending(w => w.IsActive)
            .ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new WorldsListResponse(activeLevelName, worlds, maxWorldUploadMb);
    }

    public WorldUploadInitResponse InitWorldUpload(int maxWorldUploadMb)
    {
        Directory.CreateDirectory(_worldUploadTempDir);
        CleanupStaleWorldUploads();

        var uploadId = Guid.NewGuid().ToString("N");
        var tempPath = GetWorldUploadTempFile(uploadId);
        using (File.Create(tempPath)) { }

        return new WorldUploadInitResponse(uploadId, DefaultWorldChunkSizeBytes, maxWorldUploadMb);
    }

    public async Task<long> AppendWorldUploadChunkAsync(string uploadId, Stream chunkStream, int maxWorldUploadMb, CancellationToken ct)
    {
        var tempPath = GetWorldUploadTempFile(uploadId);
        if (!File.Exists(tempPath))
            throw new FileNotFoundException("Upload session not found or expired. Please restart the upload.", uploadId);

        long maxBytes = (long)maxWorldUploadMb * 1024 * 1024;
        await using var fs = new FileStream(tempPath, FileMode.Append, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        int read;
        while ((read = await chunkStream.ReadAsync(buffer, ct)) > 0)
        {
            if (fs.Length + read > maxBytes)
            {
                fs.Close();
                TryDeleteFile(tempPath);
                throw new ArgumentException($"World archive exceeds maximum allowed size of {maxWorldUploadMb} MB.");
            }
            await fs.WriteAsync(buffer.AsMemory(0, read), ct);
        }

        return fs.Length;
    }

    public void CancelWorldUpload(string uploadId)
    {
        var tempPath = GetWorldUploadTempFile(uploadId);
        TryDeleteFile(tempPath);
    }

    public async Task<WorldUploadResponse> CompleteWorldUploadAsync(
        string uploadId,
        WorldUploadCompleteRequest req,
        int maxWorldUploadMb,
        CancellationToken ct)
    {
        var tempPath = GetWorldUploadTempFile(uploadId);
        if (!File.Exists(tempPath))
            throw new FileNotFoundException("Upload session not found or expired.", uploadId);

        try
        {
            var info = new FileInfo(tempPath);
            if (info.Length == 0)
                throw new ArgumentException("Uploaded world archive is empty.");
            if (info.Length > (long)maxWorldUploadMb * 1024 * 1024)
                throw new ArgumentException($"World archive exceeds maximum allowed size of {maxWorldUploadMb} MB.");

            return await InstallWorldFromZipAsync(
                tempPath,
                req.FileName,
                req.WorldName,
                req.Activate,
                req.BackupExisting,
                ct);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    public async Task<WorldUploadResponse> UploadWorldDirectAsync(
        IFormFile file,
        string? worldName,
        bool activate,
        bool backupExisting,
        int maxWorldUploadMb,
        CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            throw new ArgumentException("Uploaded world archive is empty.");

        if (file.Length > (long)maxWorldUploadMb * 1024 * 1024)
            throw new ArgumentException($"World archive exceeds maximum allowed size of {maxWorldUploadMb} MB.");

        var fileName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("World upload must be a .zip archive containing level.dat.");

        Directory.CreateDirectory(_worldUploadTempDir);
        var tempPath = Path.Combine(_worldUploadTempDir, $"direct-{Guid.NewGuid():N}.zip");
        try
        {
            await using (var fs = File.Create(tempPath))
            {
                await file.CopyToAsync(fs, ct);
            }

            return await InstallWorldFromZipAsync(tempPath, fileName, worldName, activate, backupExisting, ct);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    public WorldInfo ActivateWorld(string worldName)
    {
        var cleanName = ValidateWorldName(worldName);
        var worldDir = _paths.ResolveSafePath(cleanName);
        if (!Directory.Exists(worldDir))
            throw new FileNotFoundException($"World folder '{cleanName}' does not exist.", cleanName);

        var props = _config.ReadPropertiesDictionary();
        props["level-name"] = cleanName;
        _config.SaveServerProperties(new SavePropertiesRequest(props, null, UseRaw: false));

        return BuildWorldInfo(worldDir, cleanName, isActive: true);
    }

    public async Task<(string TempZipPath, string DownloadFileName)> CreateWorldDownloadZipAsync(string worldName, CancellationToken ct)
    {
        var cleanName = ValidateWorldName(worldName);
        var worldDir = _paths.ResolveSafePath(cleanName);
        if (!Directory.Exists(worldDir))
            throw new FileNotFoundException($"World folder '{cleanName}' does not exist.", cleanName);

        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd_HH-mm-ss");
        var downloadName = $"{cleanName}_{timestamp}.zip";
        var tempZip = Path.Combine(Path.GetTempPath(), $"mc-world-dl-{Guid.NewGuid():N}.zip");

        try
        {
            await Task.Run(() =>
            {
                using var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create);
                foreach (var file in Directory.EnumerateFiles(worldDir, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var rel = Path.GetRelativePath(worldDir, file).Replace('\\', '/');
                    AddFileToZip(archive, file, $"{cleanName}/{rel}");
                }
            }, ct);

            return (tempZip, downloadName);
        }
        catch
        {
            TryDeleteFile(tempZip);
            throw;
        }
    }

    public void DeleteWorld(string worldName)
    {
        var cleanName = ValidateWorldName(worldName);
        var props = _config.ReadPropertiesDictionary();
        var activeLevelName = props.TryGetValue("level-name", out var lvl) && !string.IsNullOrWhiteSpace(lvl)
            ? lvl.Trim()
            : "world";

        if (cleanName.Equals(activeLevelName, PathNameComparison))
            throw new InvalidOperationException($"Cannot delete the currently active world '{cleanName}'. Activate another world first.");

        var worldDir = _paths.ResolveSafePath(cleanName);
        if (!Directory.Exists(worldDir))
            throw new FileNotFoundException($"World folder '{cleanName}' does not exist.", cleanName);

        Directory.Delete(worldDir, recursive: true);
    }

    private async Task<WorldUploadResponse> InstallWorldFromZipAsync(
        string zipPath,
        string originalFileName,
        string? requestedWorldName,
        bool activate,
        bool backupExisting,
        CancellationToken ct)
    {
        if (!HasZipMagicBytes(zipPath))
            throw new ArgumentException("Invalid .zip file (missing ZIP archive header).");

        // 1. Inspect archive to find level.dat (at root or inside a single top-level directory)
        string stripPrefix = "";
        string? detectedFolderName = null;

        using (var archive = ZipFile.OpenRead(zipPath))
        {
            var levelDatEntries = archive.Entries
                .Select(e => e.FullName.Replace('\\', '/'))
                .Where(p => !p.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                .Where(p => p.Equals("level.dat", StringComparison.OrdinalIgnoreCase) ||
                            p.EndsWith("/level.dat", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Count(c => c == '/'))
                .ToList();

            if (levelDatEntries.Count == 0)
                throw new ArgumentException("Invalid Minecraft world archive: no level.dat found inside the ZIP.");

            var firstLevelDat = levelDatEntries[0];
            var slashIdx = firstLevelDat.LastIndexOf('/');
            if (slashIdx > 0)
            {
                stripPrefix = firstLevelDat[..(slashIdx + 1)];
                var segments = stripPrefix.Split('/', StringSplitOptions.RemoveEmptyEntries);
                detectedFolderName = segments[^1];
            }
        }

        // 2. Determine and validate target world folder name
        var fallbackFromZip = Path.GetFileNameWithoutExtension(originalFileName ?? "");
        var candidateName = !string.IsNullOrWhiteSpace(requestedWorldName)
            ? requestedWorldName.Trim()
            : !string.IsNullOrWhiteSpace(detectedFolderName)
                ? detectedFolderName.Trim()
                : !string.IsNullOrWhiteSpace(fallbackFromZip)
                    ? fallbackFromZip.Trim()
                    : "world";

        var worldName = ValidateWorldName(SanitizeWorldNameCandidate(candidateName));
        var targetDir = _paths.ResolveSafePath(worldName);

        var propsBeforeInstall = _config.ReadPropertiesDictionary();
        var currentActiveBeforeInstall = propsBeforeInstall.TryGetValue("level-name", out var curLvl) && !string.IsNullOrWhiteSpace(curLvl)
            ? curLvl.Trim()
            : "world";

        // Prevent overwriting the active world while Minecraft is still running!
        // On Linux, Directory.Delete succeeds on open files, which leaves Minecraft running the old world in RAM
        // and overwriting the newly uploaded world when it auto-saves or shuts down.
        if (Directory.Exists(targetDir) && worldName.Equals(currentActiveBeforeInstall, PathNameComparison))
        {
            if (await IsMinecraftServerRunningAsync(propsBeforeInstall, ct))
            {
                throw new InvalidOperationException(
                    $"Cannot replace the currently active world '{worldName}' while the Minecraft server is running. Stop the Minecraft server first, then upload again (or enter a new world folder name and restart afterward).");
            }
        }

        // 3. Extract archive cleanly into a staging directory inside the server root
        Directory.CreateDirectory(_paths.RootDirectory);
        var stagingDir = _paths.ResolveSafePath($".world-staging-{Guid.NewGuid():N}");
        var stagingRootWithSep = stagingDir.EndsWith(Path.DirectorySeparatorChar)
            ? stagingDir
            : stagingDir + Path.DirectorySeparatorChar;

        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(stagingDir);
                using var archive = ZipFile.OpenRead(zipPath);
                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var fullName = entry.FullName.Replace('\\', '/');

                    if (string.IsNullOrWhiteSpace(fullName) ||
                        fullName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) ||
                        fullName.EndsWith("/.DS_Store", StringComparison.OrdinalIgnoreCase) ||
                        fullName.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string relPath;
                    if (!string.IsNullOrEmpty(stripPrefix))
                    {
                        if (!fullName.StartsWith(stripPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;
                        relPath = fullName[stripPrefix.Length..];
                    }
                    else
                    {
                        relPath = fullName;
                    }

                    relPath = relPath.TrimStart('/');
                    if (string.IsNullOrEmpty(relPath))
                        continue;

                    // Skip stale session.lock from uploaded archives
                    if (Path.GetFileName(relPath).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var destPath = Path.GetFullPath(Path.Combine(stagingDir, relPath));
                    if (!destPath.StartsWith(stagingRootWithSep, StringComparison.OrdinalIgnoreCase))
                        throw new UnauthorizedAccessException("ZIP archive contains an unsafe path traversal entry.");

                    if (fullName.EndsWith('/'))
                    {
                        Directory.CreateDirectory(destPath);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    using var src = entry.Open();
                    using var dst = File.Create(destPath);
                    src.CopyTo(dst);
                }
            }, ct);

            if (!File.Exists(Path.Combine(stagingDir, "level.dat")))
                throw new ArgumentException("Extracted world is missing level.dat.");

            // 4. Back up existing world if replacing
            string? backupFileName = null;
            if (Directory.Exists(targetDir))
            {
                if (backupExisting)
                {
                    backupFileName = await ArchiveSingleWorldToBackupsAsync(targetDir, worldName, ct);
                }

                try
                {
                    Directory.Delete(targetDir, recursive: true);
                }
                catch (IOException ex)
                {
                    throw new InvalidOperationException(
                        $"Could not replace existing world '{worldName}' because files are in use. Stop the Minecraft server first and try again. ({ex.Message})");
                }
            }

            // 5. Move staging directory into place and match host directory ownership (e.g. minecraft:minecraft on Ubuntu)
            Directory.Move(stagingDir, targetDir);
            _paths.MatchRootOwnership(targetDir, recursive: true);

            // 6. Activate in server.properties if requested
            var props = _config.ReadPropertiesDictionary();
            var currentActive = props.TryGetValue("level-name", out var lvl) && !string.IsNullOrWhiteSpace(lvl)
                ? lvl.Trim()
                : "world";

            bool isActive = worldName.Equals(currentActive, PathNameComparison);
            if (activate && !isActive)
            {
                props["level-name"] = worldName;
                _config.SaveServerProperties(new SavePropertiesRequest(props, null, UseRaw: false));
                isActive = true;
            }

            var worldInfo = BuildWorldInfo(targetDir, worldName, isActive);
            var msg = $"World '{worldName}' uploaded successfully."
                + (backupFileName is not null ? $" Previous world backed up to backups/{backupFileName}." : "")
                + (isActive ? " Active level-name is set — restart the Minecraft server to load this world!" : "");

            return new WorldUploadResponse(worldInfo, backupFileName, isActive, msg);
        }
        catch
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { /* ignore */ }
            throw;
        }
    }

    private async Task<string> ArchiveSingleWorldToBackupsAsync(string worldDir, string worldName, CancellationToken ct)
    {
        var backupsDir = _paths.ResolveSafePath("backups");
        Directory.CreateDirectory(backupsDir);

        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd_HH-mm-ss");
        var fileName = $"world-pre-upload_{worldName}_{timestamp}.zip";
        var archivePath = _paths.ResolveSafeChild("backups", fileName);

        await Task.Run(() =>
        {
            using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
            foreach (var file in Directory.EnumerateFiles(worldDir, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                    continue;

                var rel = Path.GetRelativePath(worldDir, file).Replace('\\', '/');
                AddFileToZip(archive, file, $"{worldName}/{rel}");
            }
        }, ct);

        return fileName;
    }

    private static WorldInfo BuildWorldInfo(string dirPath, string name, bool isActive)
    {
        var dirInfo = new DirectoryInfo(dirPath);
        var hasLevelDat = File.Exists(Path.Combine(dirPath, "level.dat"));
        var hasNether = Directory.Exists(Path.Combine(dirPath, "DIM-1"));
        var hasEnd = Directory.Exists(Path.Combine(dirPath, "DIM1"));
        var hasSessionLock = File.Exists(Path.Combine(dirPath, "session.lock"));
        var size = MinecraftPathService.GetDirectorySize(dirPath);

        var lastWrite = hasLevelDat
            ? File.GetLastWriteTimeUtc(Path.Combine(dirPath, "level.dat"))
            : dirInfo.LastWriteTimeUtc;

        return new WorldInfo(
            name,
            isActive,
            hasLevelDat,
            hasNether,
            hasEnd,
            hasSessionLock,
            size,
            new DateTimeOffset(lastWrite, TimeSpan.Zero));
    }

    private string GetWorldUploadTempFile(string uploadId)
    {
        if (string.IsNullOrWhiteSpace(uploadId) || !UploadIdRegex().IsMatch(uploadId))
            throw new ArgumentException("Invalid upload session ID.");
        return Path.Combine(_worldUploadTempDir, $"{uploadId}.zip");
    }

    private void CleanupStaleWorldUploads()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-6);
            foreach (var f in Directory.EnumerateFiles(_worldUploadTempDir, "*.zip"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(f) < cutoff)
                        File.Delete(f);
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    private static bool HasZipMagicBytes(string filePath)
    {
        var header = new byte[4];
        using var fs = File.OpenRead(filePath);
        var read = fs.Read(header, 0, header.Length);
        return read >= 4 && header[0] == 0x50 && header[1] == 0x4B;
    }

    private static string SanitizeWorldNameCandidate(string name)
    {
        var cleaned = Regex.Replace(name.Trim(), @"[^a-zA-Z0-9._-]+", "_").Trim('.', '-', '_');
        return string.IsNullOrWhiteSpace(cleaned) ? "world" : cleaned;
    }

    private static string ValidateWorldName(string name)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length is < 1 or > 64 || !WorldNameRegex().IsMatch(clean) || clean.Contains(".."))
            throw new ArgumentException("World name must be 1–64 characters using only letters, numbers, dots, underscores, or hyphens.");

        if (ReservedServerDirectories.Contains(clean))
            throw new ArgumentException($"'{clean}' is a reserved Minecraft server folder name and cannot be used as a world name.");

        return clean;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }

    // ==================== LOGS ====================

    public LogsResponse ReadLogs(string? fileName, int tailLines = 250)
    {
        var logsDir = _paths.ResolveSafePath("logs");
        tailLines = Math.Clamp(tailLines, 10, 2000);

        var available = new List<LogFileInfo>();
        if (Directory.Exists(logsDir))
        {
            foreach (var file in Directory.EnumerateFiles(logsDir))
            {
                var name = Path.GetFileName(file);
                if (!name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".log.gz", StringComparison.OrdinalIgnoreCase))
                    continue;

                var info = new FileInfo(file);
                available.Add(new LogFileInfo(name, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
            }
        }

        available = available
            .OrderByDescending(f => f.Name.Equals("latest.log", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => f.LastModified)
            .ToList();

        var requested = string.IsNullOrWhiteSpace(fileName) ? "latest.log" : fileName;
        var targetPath = _paths.ResolveSafeChild("logs", requested);

        if (!File.Exists(targetPath))
        {
            return new LogsResponse(requested, new List<string>(), 0, available);
        }

        var allLines = new List<string>();
        using (var fs = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Stream stream = requested.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                ? new GZipStream(fs, CompressionMode.Decompress)
                : fs;

            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                allLines.Add(line);
            }
        }

        var total = allLines.Count;
        var slice = total > tailLines ? allLines.Skip(total - tailLines).ToList() : allLines;
        return new LogsResponse(requested, slice, total, available);
    }

    // ==================== BACKUPS ====================

    public List<BackupInfo> ListBackups()
    {
        var backupsDir = _paths.ResolveSafePath("backups");
        if (!Directory.Exists(backupsDir))
            return new List<BackupInfo>();

        var result = new List<BackupInfo>();
        foreach (var file in Directory.EnumerateFiles(backupsDir))
        {
            var name = Path.GetFileName(file);
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
                continue;

            var info = new FileInfo(file);
            result.Add(new BackupInfo(
                name,
                info.Length,
                new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero)));
        }

        return result.OrderByDescending(b => b.CreatedAt).ToList();
    }

    public async Task<CreateBackupResponse> CreateBackupAsync(CancellationToken ct)
    {
        var backupsDir = _paths.ResolveSafePath("backups");
        Directory.CreateDirectory(backupsDir);

        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd_HH-mm-ss");
        var fileName = $"mc-backup_{timestamp}.zip";
        var archivePath = _paths.ResolveSafeChild("backups", fileName);

        bool usedRconFlush = false;
        var rconSettings = _rcon.ResolveSettings();
        if (rconSettings.IsConfigured)
        {
            var saveOff = await _rcon.ExecuteCommandAsync("save-off", timeoutMs: 3000, ct: ct);
            if (saveOff.Success)
            {
                usedRconFlush = true;
                await _rcon.ExecuteCommandAsync("say [Admin] Starting live server backup...", timeoutMs: 3000, ct: ct);
                await _rcon.ExecuteCommandAsync("save-all flush", timeoutMs: 5000, ct: ct);
                await Task.Delay(1500, ct);
            }
        }

        try
        {
            var props = _config.ReadPropertiesDictionary();
            var levelName = props.TryGetValue("level-name", out var lvl) && !string.IsNullOrWhiteSpace(lvl)
                ? lvl.Trim()
                : "world";

            var targets = new HashSet<string>(BackupTargets, StringComparer.OrdinalIgnoreCase) { levelName };

            await Task.Run(() =>
            {
                using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
                foreach (var target in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    string fullTarget;
                    try
                    {
                        fullTarget = _paths.ResolveSafePath(target);
                    }
                    catch
                    {
                        continue;
                    }

                    if (File.Exists(fullTarget))
                    {
                        AddFileToZip(archive, fullTarget, target);
                    }
                    else if (Directory.Exists(fullTarget))
                    {
                        foreach (var file in Directory.EnumerateFiles(fullTarget, "*", SearchOption.AllDirectories))
                        {
                            ct.ThrowIfCancellationRequested();
                            // Skip Minecraft session.lock which is locked while running
                            if (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var rel = Path.GetRelativePath(_paths.RootDirectory, file).Replace('\\', '/');
                            AddFileToZip(archive, file, rel);
                        }
                    }
                }
            }, ct);
        }
        catch
        {
            if (File.Exists(archivePath)) File.Delete(archivePath);
            throw;
        }
        finally
        {
            if (usedRconFlush)
            {
                await _rcon.ExecuteCommandAsync("save-on", timeoutMs: 3000, ct: CancellationToken.None);
                await _rcon.ExecuteCommandAsync("say [Admin] Backup complete.", timeoutMs: 3000, ct: CancellationToken.None);
            }
        }

        var info = new FileInfo(archivePath);
        var backupInfo = new BackupInfo(fileName, info.Length, new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero));
        var msg = usedRconFlush
            ? "Backup created with RCON world flush (save-off / save-all flush / save-on)."
            : "Backup created from server files.";

        return new CreateBackupResponse(backupInfo, usedRconFlush, msg);
    }

    public string GetBackupFilePath(string fileName)
    {
        if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
            !fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Unsupported backup archive type.");
        }

        var path = _paths.ResolveSafeChild("backups", fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException("Backup file not found.", fileName);

        return path;
    }

    public void DeleteBackup(string fileName)
    {
        var path = GetBackupFilePath(fileName);
        File.Delete(path);
    }

    private static void AddFileToZip(ZipArchive archive, string sourcePath, string entryName)
    {
        try
        {
            var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var dst = entry.Open();
            src.CopyTo(dst);
        }
        catch (IOException)
        {
            // Skip files locked exclusively by the running JVM
        }
    }

    private List<T> ReadJsonList<T>(string fileName)
    {
        var path = _paths.ResolveSafePath(fileName);
        if (!File.Exists(path))
            return new List<T>();

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text))
                return new List<T>();

            return JsonSerializer.Deserialize<List<T>>(text, JsonOptions) ?? new List<T>();
        }
        catch
        {
            return new List<T>();
        }
    }

    private async Task<bool> IsMinecraftServerRunningAsync(Dictionary<string, string> props, CancellationToken ct)
    {
        try
        {
            var host = string.IsNullOrWhiteSpace(_options.Value.ServerHost) ? "127.0.0.1" : _options.Value.ServerHost;
            var port = _options.Value.ServerPort;
            if (port <= 0 && props.TryGetValue("server-port", out var sp) && int.TryParse(sp, out var parsedSp))
                port = parsedSp;
            if (port <= 0) port = 25565;

            var pingRes = await _ping.PingAsync(host, port, timeoutMs: 1200, ct: ct);
            if (pingRes.Online)
                return true;

            var rconSettings = _rcon.ResolveSettings();
            if (rconSettings.IsConfigured)
            {
                var rconRes = await _rcon.ExecuteCommandAsync("list", timeoutMs: 1500, ct: ct);
                if (rconRes.Success)
                    return true;
            }
        }
        catch
        {
            // Ignore probe failures
        }

        return false;
    }

    private void WriteJsonList<T>(string fileName, List<T> items)
    {
        var path = _paths.ResolveSafePath(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(items, JsonOptions) + "\n";
        File.WriteAllText(path, json, new UTF8Encoding(false));
        _paths.MatchRootOwnership(path);
    }

    private static string ValidatePlayerName(string name)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length is < 1 or > 32 || !PlayerNameRegex().IsMatch(clean))
            throw new ArgumentException("Player name must be 1-32 characters (letters, numbers, underscore, or dot).");
        return clean;
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_.]+$")]
    private static partial Regex PlayerNameRegex();

    [GeneratedRegex(@"^([a-zA-Z0-9_]+)\s*=\s*""([^""]*)""")]
    private static partial Regex TomlStringPropRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9._-]+$")]
    private static partial Regex WorldNameRegex();

    [GeneratedRegex(@"^[a-f0-9]{32}$")]
    private static partial Regex UploadIdRegex();
}
