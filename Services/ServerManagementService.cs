using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    private readonly MinecraftPathService _paths;
    private readonly ServerConfigService _config;
    private readonly RconClientService _rcon;
    private readonly object _playersLock = new();

    public ServerManagementService(
        MinecraftPathService paths,
        ServerConfigService config,
        RconClientService rcon)
    {
        _paths = paths;
        _config = config;
        _rcon = rcon;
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

    public List<ModInfo> ListMods()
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

            var info = new FileInfo(file);
            var displayName = isDisabled ? name[..^".jar.disabled".Length] : name[..^".jar".Length];
            result.Add(new ModInfo(
                name,
                displayName,
                isEnabled,
                info.Length,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
        }

        return result.OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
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

        var info = new FileInfo(targetPath);
        var enabled = targetName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
        var displayName = enabled ? targetName[..^".jar".Length] : targetName[..^".jar.disabled".Length];
        return new ModInfo(targetName, displayName, enabled, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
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

        // Verify ZIP/JAR magic bytes (PK\x03\x04)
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

        var info = new FileInfo(targetPath);
        return new ModInfo(
            fileName,
            fileName[..^".jar".Length],
            true,
            info.Length,
            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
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

    private void WriteJsonList<T>(string fileName, List<T> items)
    {
        var path = _paths.ResolveSafePath(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(items, JsonOptions) + "\n";
        File.WriteAllText(path, json, new UTF8Encoding(false));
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
}
