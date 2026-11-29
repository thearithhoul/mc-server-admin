using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MinecraftAdmin.Models;

namespace MinecraftAdmin.Services;

public sealed partial class ServerConfigService
{
    private static readonly HashSet<string> EditableConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".toml", ".json", ".json5", ".properties", ".cfg", ".yml", ".yaml", ".txt", ".conf", ".ini"
    };

    private readonly MinecraftPathService _paths;
    private readonly object _fileLock = new();

    public ServerConfigService(MinecraftPathService paths)
    {
        _paths = paths;
    }

    public PropertiesDocumentResponse GetServerProperties()
    {
        var path = _paths.ResolveSafePath("server.properties");
        if (!File.Exists(path))
        {
            return new PropertiesDocumentResponse(new Dictionary<string, string>(), "", false, null);
        }

        var raw = File.ReadAllText(path, Encoding.UTF8);
        var dict = ParseProperties(raw);
        var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        return new PropertiesDocumentResponse(dict, raw, true, modified);
    }

    public Dictionary<string, string> ReadPropertiesDictionary()
    {
        var path = _paths.ResolveSafePath("server.properties");
        if (!File.Exists(path))
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        return ParseProperties(File.ReadAllText(path, Encoding.UTF8));
    }

    public PropertiesDocumentResponse SaveServerProperties(SavePropertiesRequest request)
    {
        var path = _paths.ResolveSafePath("server.properties");
        lock (_fileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path))
            {
                File.Copy(path, path + ".bak", overwrite: true);
            }

            string newContent;
            if (request.UseRaw)
            {
                newContent = NormalizeLineEndings(request.RawContent ?? "");
            }
            else
            {
                var updates = request.Properties ?? new Dictionary<string, string>();
                var existingRaw = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
                newContent = MergePropertiesPreservingComments(existingRaw, updates);
            }

            File.WriteAllText(path, newContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _paths.MatchRootOwnership(path);
        }

        return GetServerProperties();
    }

    public EnableRconResponse EnableRconQuickSetup()
    {
        var props = ReadPropertiesDictionary();
        int port = 25575;
        if (props.TryGetValue("rcon.port", out var existingPort) && int.TryParse(existingPort, out var parsed) && parsed > 0)
        {
            port = parsed;
        }

        var password = props.TryGetValue("rcon.password", out var existingPwd) && !string.IsNullOrWhiteSpace(existingPwd)
            ? existingPwd
            : GenerateStrongPassword(24);

        var updates = new Dictionary<string, string>(props, StringComparer.OrdinalIgnoreCase)
        {
            ["enable-rcon"] = "true",
            ["rcon.port"] = port.ToString(),
            ["rcon.password"] = password
        };

        SaveServerProperties(new SavePropertiesRequest(updates, null, UseRaw: false));

        return new EnableRconResponse(
            port,
            password,
            "RCON has been enabled in server.properties. Restart your Minecraft server for RCON to listen on port " + port + ".");
    }

    public JvmConfigResponse GetJvmConfig()
    {
        var jvmPath = _paths.ResolveSafePath("user_jvm_args.txt");
        var eulaPath = _paths.ResolveSafePath("eula.txt");

        var jvmExists = File.Exists(jvmPath);
        var jvmRaw = jvmExists ? File.ReadAllText(jvmPath, Encoding.UTF8) : "";
        var (minRam, maxRam) = ExtractRamFlags(jvmRaw);

        var eulaRaw = File.Exists(eulaPath) ? File.ReadAllText(eulaPath, Encoding.UTF8) : "eula=false\n";
        var eulaAccepted = ParseProperties(eulaRaw)
            .TryGetValue("eula", out var eulaVal) && eulaVal.Equals("true", StringComparison.OrdinalIgnoreCase);

        return new JvmConfigResponse(minRam, maxRam, jvmRaw, eulaAccepted, eulaRaw, jvmExists);
    }

    public JvmConfigResponse SaveJvmConfig(SaveJvmConfigRequest request)
    {
        var jvmPath = _paths.ResolveSafePath("user_jvm_args.txt");
        lock (_fileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(jvmPath)!);
            if (File.Exists(jvmPath))
            {
                File.Copy(jvmPath, jvmPath + ".bak", overwrite: true);
            }

            string content;
            if (request.UseRaw)
            {
                content = NormalizeLineEndings(request.RawContent ?? "");
            }
            else
            {
                var minRam = ValidateRamSpec(request.MinRam, "4G");
                var maxRam = ValidateRamSpec(request.MaxRam, "6G");
                var existing = File.Exists(jvmPath) ? File.ReadAllText(jvmPath, Encoding.UTF8) : "";
                content = UpdateRamFlags(existing, minRam, maxRam);
            }

            File.WriteAllText(jvmPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _paths.MatchRootOwnership(jvmPath);
        }

        return GetJvmConfig();
    }

    public JvmConfigResponse SaveEula(bool accepted)
    {
        var eulaPath = _paths.ResolveSafePath("eula.txt");
        lock (_fileLock)
        {
            var existing = File.Exists(eulaPath)
                ? File.ReadAllText(eulaPath, Encoding.UTF8)
                : "# By changing the setting below to TRUE you are indicating your agreement to our EULA (https://aka.ms/MinecraftEULA).\neula=false\n";

            var updated = MergePropertiesPreservingComments(existing, new Dictionary<string, string>
            {
                ["eula"] = accepted ? "true" : "false"
            });

            File.WriteAllText(eulaPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _paths.MatchRootOwnership(eulaPath);
        }

        return GetJvmConfig();
    }

    public List<ConfigFileInfo> ListModConfigFiles()
    {
        var configDir = _paths.ResolveSafePath("config");
        if (!Directory.Exists(configDir))
            return new List<ConfigFileInfo>();

        var result = new List<ConfigFileInfo>();
        foreach (var file in Directory.EnumerateFiles(configDir, "*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file);
            if (!EditableConfigExtensions.Contains(ext))
                continue;

            var info = new FileInfo(file);
            if (info.Length > 2 * 1024 * 1024) // skip huge files > 2MB
                continue;

            var rel = Path.GetRelativePath(configDir, file).Replace('\\', '/');
            result.Add(new ConfigFileInfo(
                rel,
                info.Name,
                info.Length,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
        }

        return result.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public ConfigFileContentResponse ReadModConfigFile(string relativePath)
    {
        var fullPath = ResolveSafeConfigFile(relativePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Config file not found.", relativePath);

        var info = new FileInfo(fullPath);
        if (info.Length > 2 * 1024 * 1024)
            throw new InvalidOperationException("Config file exceeds 2 MB editing limit.");

        var content = File.ReadAllText(fullPath, Encoding.UTF8);
        return new ConfigFileContentResponse(
            relativePath.Replace('\\', '/'),
            content,
            info.Length,
            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
    }

    public ConfigFileContentResponse SaveModConfigFile(SaveConfigFileRequest request)
    {
        var fullPath = ResolveSafeConfigFile(request.RelativePath);
        lock (_fileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, NormalizeLineEndings(request.Content), new UTF8Encoding(false));
            _paths.MatchRootOwnership(fullPath);
        }

        return ReadModConfigFile(request.RelativePath);
    }

    private string ResolveSafeConfigFile(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains(".."))
            throw new ArgumentException("Invalid config path.");

        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var fullPath = _paths.ResolveSafePath("config", normalized);
        var ext = Path.GetExtension(fullPath);
        if (!EditableConfigExtensions.Contains(ext))
            throw new InvalidOperationException($"Editing files with extension '{ext}' is not supported.");

        return fullPath;
    }

    public static Dictionary<string, string> ParseProperties(string raw)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(raw);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith('!'))
                continue;

            var eqIndex = line.IndexOf('=');
            if (eqIndex <= 0) continue;

            var key = line[..eqIndex].Trim();
            var value = line[(eqIndex + 1)..];
            dict[key] = value;
        }
        return dict;
    }

    private static string MergePropertiesPreservingComments(string existingRaw, Dictionary<string, string> updates)
    {
        var remaining = new Dictionary<string, string>(updates, StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>();

        if (!string.IsNullOrEmpty(existingRaw))
        {
            using var reader = new StringReader(existingRaw);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith('!'))
                {
                    lines.Add(line);
                    continue;
                }

                var eqIndex = line.IndexOf('=');
                if (eqIndex <= 0)
                {
                    lines.Add(line);
                    continue;
                }

                var key = line[..eqIndex].Trim();
                if (remaining.TryGetValue(key, out var newValue))
                {
                    lines.Add($"{key}={SanitizePropertyValue(newValue)}");
                    remaining.Remove(key);
                }
                else
                {
                    lines.Add(line);
                }
            }
        }

        foreach (var kv in remaining.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            lines.Add($"{kv.Key}={SanitizePropertyValue(kv.Value)}");
        }

        return string.Join("\n", lines) + "\n";
    }

    private static string SanitizePropertyValue(string value)
    {
        return (value ?? "").Replace("\r", "").Replace("\n", "");
    }

    private static (string MinRam, string MaxRam) ExtractRamFlags(string content)
    {
        string min = "4G";
        string max = "6G";

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('#')) continue;

            var xmsMatch = XmsRegex().Match(trimmed);
            if (xmsMatch.Success) min = xmsMatch.Groups[1].Value;

            var xmxMatch = XmxRegex().Match(trimmed);
            if (xmxMatch.Success) max = xmxMatch.Groups[1].Value;
        }

        return (min, max);
    }

    private static string UpdateRamFlags(string existing, string minRam, string maxRam)
    {
        if (string.IsNullOrWhiteSpace(existing))
        {
            return $"# JVM Arguments\n-Xms{minRam}\n-Xmx{maxRam}\n";
        }

        var lines = new List<string>();
        bool replacedXms = false;
        bool replacedXmx = false;

        using (var reader = new StringReader(existing))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith('#'))
                {
                    if (XmsRegex().IsMatch(trimmed))
                    {
                        line = XmsRegex().Replace(line, $"-Xms{minRam}");
                        replacedXms = true;
                    }
                    if (XmxRegex().IsMatch(trimmed))
                    {
                        line = XmxRegex().Replace(line, $"-Xmx{maxRam}");
                        replacedXmx = true;
                    }
                }
                lines.Add(line);
            }
        }

        if (!replacedXms) lines.Insert(0, $"-Xms{minRam}");
        if (!replacedXmx) lines.Insert(replacedXms ? 0 : 1, $"-Xmx{maxRam}");

        return string.Join("\n", lines) + "\n";
    }

    private static string ValidateRamSpec(string? spec, string fallback)
    {
        if (string.IsNullOrWhiteSpace(spec)) return fallback;
        var clean = spec.Trim().ToUpperInvariant();
        if (!RamSpecRegex().IsMatch(clean))
            throw new ArgumentException($"Invalid RAM value '{spec}'. Use formats like 4G, 6G, or 4096M.");
        return clean;
    }

    private static string NormalizeLineEndings(string content)
    {
        var normalized = content.Replace("\r\n", "\n").Replace("\r", "\n");
        return normalized.EndsWith('\n') ? normalized : normalized + "\n";
    }

    private static string GenerateStrongPassword(int length)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var bytes = RandomNumberGenerator.GetBytes(length);
        var result = new char[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = chars[bytes[i] % chars.Length];
        }
        return new string(result);
    }

    [GeneratedRegex(@"-Xms(\d+[MGmg])")]
    private static partial Regex XmsRegex();

    [GeneratedRegex(@"-Xmx(\d+[MGmg])")]
    private static partial Regex XmxRegex();

    [GeneratedRegex(@"^\d+[MG]$")]
    private static partial Regex RamSpecRegex();
}
