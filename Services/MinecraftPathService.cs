using System.Diagnostics;
using Microsoft.Extensions.Options;
using MinecraftAdmin.Models;

namespace MinecraftAdmin.Services;

public sealed class MinecraftPathService
{
    private readonly string _rootDir;
    private string? _cachedRootOwnerSpec;
    private bool _ownerLookupAttempted;

    public MinecraftPathService(IOptions<AdminOptions> options, IWebHostEnvironment env)
    {
        var configured = options.Value.ServerDirectory;
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = "/mc-server";
        }

        _rootDir = Path.IsPathRooted(configured)
            ? Path.GetFullPath(configured)
            : Path.GetFullPath(Path.Combine(env.ContentRootPath, configured));
    }

    public string RootDirectory => _rootDir;

    public bool RootExists => Directory.Exists(_rootDir);

    public string ResolveSafePath(params string[] segments)
    {
        var combined = _rootDir;
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment))
                throw new ArgumentException("Path segment cannot be empty.");

            var normalized = segment.Replace('\\', '/').TrimStart('/');
            combined = Path.Combine(combined, normalized);
        }

        var fullPath = Path.GetFullPath(combined);
        var rootWithSep = _rootDir.EndsWith(Path.DirectorySeparatorChar)
            ? _rootDir
            : _rootDir + Path.DirectorySeparatorChar;

        if (!fullPath.Equals(_rootDir, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Access outside the Minecraft server directory is not allowed.");
        }

        return fullPath;
    }

    public string ResolveSafeChild(string subDirectory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            fileName.Contains(".."))
        {
            throw new ArgumentException("Invalid file name.");
        }

        return ResolveSafePath(subDirectory, fileName);
    }

    public static long GetDirectorySize(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
            return 0;

        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    // Ignore files locked or deleted mid-scan
                }
            }
        }
        catch
        {
            // Ignore inaccessible subdirectories
        }

        return total;
    }

    public (long? FreeBytes, long? TotalBytes) GetDiskSpace()
    {
        try
        {
            var pathToCheck = Directory.Exists(_rootDir) ? _rootDir : Path.GetPathRoot(_rootDir);
            if (string.IsNullOrWhiteSpace(pathToCheck))
                return (null, null);

            var drive = new DriveInfo(pathToCheck);
            if (drive.IsReady)
            {
                return (drive.AvailableFreeSpace, drive.TotalSize);
            }
        }
        catch
        {
            // Ignore drive info errors on virtual filesystems
        }

        return (null, null);
    }

    /// <summary>
    /// On Linux (e.g. Docker running as root against a host /opt/minecraft owned by the 'minecraft' user),
    /// matches the numeric uid:gid of the server root directory onto newly created files/folders
    /// so the host Minecraft service always has read/write permission to them.
    /// </summary>
    public void MatchRootOwnership(string targetPath, bool recursive = false)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(targetPath))
            return;

        if (!File.Exists(targetPath) && !Directory.Exists(targetPath))
            return;

        try
        {
            var ownerSpec = GetRootOwnerSpec();
            if (string.IsNullOrWhiteSpace(ownerSpec) || ownerSpec == "0:0")
                return;

            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "chown",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            if (recursive)
                proc.StartInfo.ArgumentList.Add("-R");
            proc.StartInfo.ArgumentList.Add(ownerSpec);
            proc.StartInfo.ArgumentList.Add(targetPath);

            proc.Start();
            proc.WaitForExit(recursive ? 60000 : 5000);
        }
        catch
        {
            // Best-effort; ignore if running unprivileged or chown is unavailable
        }
    }

    private string? GetRootOwnerSpec()
    {
        if (_ownerLookupAttempted)
            return _cachedRootOwnerSpec;

        _ownerLookupAttempted = true;
        if (!Directory.Exists(_rootDir))
            return null;

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "stat",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.StartInfo.ArgumentList.Add("-c");
            proc.StartInfo.ArgumentList.Add("%u:%g");
            proc.StartInfo.ArgumentList.Add(_rootDir);

            proc.Start();
            var output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(3000);

            if (proc.ExitCode == 0 && output.Contains(':'))
            {
                _cachedRootOwnerSpec = output;
            }
        }
        catch
        {
            // Ignore
        }

        return _cachedRootOwnerSpec;
    }
}
