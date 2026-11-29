using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using MinecraftAdmin.Models;

namespace MinecraftAdmin.Services;

public sealed partial class ServerControlService
{
    private const string ControlFolderName = ".admin-control";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly MinecraftPathService _paths;
    private readonly RconClientService _rcon;
    private readonly IOptions<AdminOptions> _options;
    private readonly IWebHostEnvironment _env;
    private readonly SemaphoreSlim _actionLock = new(1, 1);

    public ServerControlService(
        MinecraftPathService paths,
        RconClientService rcon,
        IOptions<AdminOptions> options,
        IWebHostEnvironment env)
    {
        _paths = paths;
        _rcon = rcon;
        _options = options;
        _env = env;
    }

    public string GetInstallScriptContent()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "scripts", "install-ubuntu-control.sh"),
            Path.Combine(_env.ContentRootPath, "scripts", "install-ubuntu-control.sh")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                var content = File.ReadAllText(path, Encoding.UTF8);
                return content.Replace("\r\n", "\n").Replace("\r", "\n");
            }
        }

        throw new FileNotFoundException("Ubuntu control bridge installer script was not found in the application bundle.");
    }

    public async Task<ServerControlStatusResponse> GetStatusAsync(CancellationToken ct = default)
    {
        var serviceName = GetServiceName();
        var mode = ResolveEffectiveMode();

        if (mode == "control-file")
        {
            var bridgeFile = GetControlFilePath("bridge.json");
            var bridgeExists = File.Exists(bridgeFile);
            if (!bridgeExists)
            {
                return new ServerControlStatusResponse(
                    mode,
                    serviceName,
                    Ready: false,
                    BridgeDetected: false,
                    ServiceState: null,
                    Message: "Host systemd control bridge not installed yet. Run the Ubuntu setup script once to enable Start/Stop/Restart from Docker.");
            }

            string? lastState = null;
            try
            {
                var resultFile = GetControlFilePath("result.json");
                if (File.Exists(resultFile))
                {
                    var doc = JsonSerializer.Deserialize<ControlResultFile>(await File.ReadAllTextAsync(resultFile, ct), JsonOptions);
                    lastState = doc?.ServiceState;
                }
            }
            catch
            {
                // Ignore transient read errors
            }

            return new ServerControlStatusResponse(
                mode,
                serviceName,
                Ready: true,
                BridgeDetected: true,
                ServiceState: lastState,
                Message: $"Ubuntu systemd control bridge ready for '{serviceName}.service'.");
        }

        if (mode == "systemd")
        {
            var state = await QuerySystemdStateAsync(serviceName, ct);
            return new ServerControlStatusResponse(
                mode,
                serviceName,
                Ready: true,
                BridgeDetected: false,
                ServiceState: state,
                Message: $"Direct systemd control active for '{serviceName}.service'.");
        }

        return new ServerControlStatusResponse(
            mode,
            serviceName,
            Ready: false,
            BridgeDetected: false,
            ServiceState: null,
            Message: "Local systemd not available on this OS. Start/Restart requires the Ubuntu systemd control bridge.");
    }

    public async Task<ServerPowerActionResponse> ExecutePowerActionAsync(string action, CancellationToken ct = default)
    {
        var normalized = (action ?? "").Trim().ToLowerInvariant();
        if (normalized is not ("start" or "stop" or "restart"))
            throw new ArgumentException("Action must be 'start', 'stop', or 'restart'.");

        var serviceName = GetServiceName();
        var mode = ResolveEffectiveMode();

        await _actionLock.WaitAsync(ct);
        try
        {
            if (mode == "control-file")
            {
                var bridgeExists = File.Exists(GetControlFilePath("bridge.json"));
                if (bridgeExists)
                {
                    return await ExecuteViaControlBridgeAsync(normalized, serviceName, ct);
                }

                // Fallback: if stopping without the host bridge installed, try graceful RCON stop
                if (normalized == "stop")
                {
                    return await TryFallbackRconStopAsync(ct);
                }

                return new ServerPowerActionResponse(
                    Success: false,
                    Action: normalized,
                    Method: "unconfigured",
                    ServiceState: null,
                    Message: $"Cannot {normalized} '{serviceName}.service' from inside Docker until the Ubuntu systemd control bridge is installed. Run the 1-command installer on Ubuntu (see Power Control Setup).");
            }

            if (mode == "systemd")
            {
                return await ExecuteDirectSystemdAsync(normalized, serviceName, ct);
            }

            if (normalized == "stop")
            {
                return await TryFallbackRconStopAsync(ct);
            }

            return new ServerPowerActionResponse(
                Success: false,
                Action: normalized,
                Method: "unsupported",
                ServiceState: null,
                Message: $"Power action '{normalized}' is only supported on Ubuntu with systemd or the systemd control bridge.");
        }
        finally
        {
            _actionLock.Release();
        }
    }

    private async Task<ServerPowerActionResponse> ExecuteViaControlBridgeAsync(string action, string serviceName, CancellationToken ct)
    {
        var controlDir = _paths.ResolveSafePath(ControlFolderName);
        var requestId = Guid.NewGuid().ToString("N");
        var cmdPath = Path.Combine(controlDir, "command.json");
        var tmpPath = Path.Combine(controlDir, $"command.{requestId}.tmp");
        var resultPath = Path.Combine(controlDir, "result.json");

        try
        {
            Directory.CreateDirectory(controlDir);
            var payload = new ControlCommandFile(
                requestId,
                action,
                serviceName,
                DateTimeOffset.UtcNow);

            var json = JsonSerializer.Serialize(payload, JsonOptions) + "\n";
            await File.WriteAllTextAsync(tmpPath, json, new UTF8Encoding(false), ct);
            File.Move(tmpPath, cmdPath, overwrite: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new ServerPowerActionResponse(
                Success: false,
                Action: action,
                Method: "systemd-bridge",
                ServiceState: null,
                Message: $"Cannot write power command to '{controlDir}': {ex.Message}. Re-run the Ubuntu control bridge installer or check folder permissions.");
        }

        // Wait up to 10 seconds for the systemd path unit to process command.json
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(resultPath))
            {
                try
                {
                    var text = await File.ReadAllTextAsync(resultPath, ct);
                    var res = JsonSerializer.Deserialize<ControlResultFile>(text, JsonOptions);
                    if (res is not null && string.Equals(res.Id, requestId, StringComparison.Ordinal))
                    {
                        return new ServerPowerActionResponse(
                            res.Ok,
                            action,
                            "systemd-bridge",
                            res.ServiceState,
                            string.IsNullOrWhiteSpace(res.Message)
                                ? $"Triggered '{action}' for {serviceName}.service."
                                : res.Message);
                    }
                }
                catch
                {
                    // File might still be mid-write; retry next tick
                }
            }

            await Task.Delay(150, ct);
        }

        // Clean up unprocessed command if bridge wasn't watching
        try { if (File.Exists(cmdPath)) File.Delete(cmdPath); } catch { /* ignore */ }

        return new ServerPowerActionResponse(
            Success: false,
            Action: action,
            Method: "systemd-bridge",
            ServiceState: null,
            Message: "Timed out waiting for Ubuntu systemd control bridge. Check 'sudo systemctl status minecraft-admin-control.path' on the host.");
    }

    private async Task<ServerPowerActionResponse> ExecuteDirectSystemdAsync(string action, string serviceName, CancellationToken ct)
    {
        var isRoot = OperatingSystem.IsLinux() && Environment.UserName.Equals("root", StringComparison.OrdinalIgnoreCase);
        var fileName = isRoot ? "systemctl" : "sudo";
        var args = isRoot
            ? $"--no-block {action} {serviceName}"
            : $"-n systemctl --no-block {action} {serviceName}";

        var (exitCode, stdout, stderr) = await RunProcessAsync(fileName, args, timeoutMs: 10000, ct);
        var state = await QuerySystemdStateAsync(serviceName, ct);

        if (exitCode == 0)
        {
            var verb = action switch
            {
                "start" => "Starting",
                "stop" => "Stopping",
                "restart" => "Restarting",
                _ => "Updating"
            };
            return new ServerPowerActionResponse(true, action, "systemd", state, $"{verb} {serviceName}.service...");
        }

        var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        return new ServerPowerActionResponse(false, action, "systemd", state, $"systemctl {action} failed: {detail.Trim()}");
    }

    private async Task<ServerPowerActionResponse> TryFallbackRconStopAsync(CancellationToken ct)
    {
        var rconSettings = _rcon.ResolveSettings();
        if (!rconSettings.IsConfigured)
        {
            return new ServerPowerActionResponse(
                Success: false,
                Action: "stop",
                Method: "unconfigured",
                ServiceState: null,
                Message: "Neither the Ubuntu systemd control bridge nor RCON is configured. Install the Ubuntu control bridge or enable RCON to stop the server.");
        }

        await _rcon.ExecuteCommandAsync("say [Admin] Server is shutting down via Admin Panel...", timeoutMs: 3000, ct: ct);
        var resp = await _rcon.ExecuteCommandAsync("stop", timeoutMs: 5000, ct: ct);
        return new ServerPowerActionResponse(
            resp.Success,
            "stop",
            "rcon",
            null,
            resp.Success
                ? "Graceful 'stop' command sent via RCON."
                : (resp.Error ?? "Failed to send stop command via RCON."));
    }

    private async Task<string?> QuerySystemdStateAsync(string serviceName, CancellationToken ct)
    {
        try
        {
            var (_, stdout, _) = await RunProcessAsync("systemctl", $"is-active {serviceName}", timeoutMs: 3000, ct);
            var trimmed = stdout.Trim();
            return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
        }
        catch
        {
            return null;
        }
    }

    private string ResolveEffectiveMode()
    {
        var configured = (_options.Value.ControlMode ?? "auto").Trim().ToLowerInvariant();
        if (configured is "control-file" or "bridge")
            return "control-file";
        if (configured == "systemd")
            return "systemd";

        // Auto-detect
        if (File.Exists(GetControlFilePath("bridge.json")) || File.Exists("/.dockerenv"))
            return "control-file";

        if (OperatingSystem.IsLinux() && (File.Exists("/bin/systemctl") || File.Exists("/usr/bin/systemctl")))
            return "systemd";

        return "control-file";
    }

    private string GetServiceName()
    {
        var raw = (_options.Value.SystemdServiceName ?? "minecraft").Trim();
        if (raw.EndsWith(".service", StringComparison.OrdinalIgnoreCase))
            raw = raw[..^".service".Length];

        if (string.IsNullOrWhiteSpace(raw) || !ServiceNameRegex().IsMatch(raw))
            return "minecraft";

        return raw;
    }

    private string GetControlFilePath(string fileName)
    {
        return _paths.ResolveSafePath(ControlFolderName, fileName);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName,
        string arguments,
        int timeoutMs,
        CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.Start();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        var outTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var errTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
        await process.WaitForExitAsync(timeoutCts.Token);

        return (process.ExitCode, await outTask, await errTask);
    }

    private sealed record ControlCommandFile(
        string Id,
        string Action,
        string Service,
        DateTimeOffset RequestedAt);

    private sealed record ControlResultFile(
        string Id,
        bool Ok,
        string Action,
        string? ServiceState,
        string? Message,
        DateTimeOffset CompletedAt);

    [GeneratedRegex(@"^[a-zA-Z0-9._@-]+$")]
    private static partial Regex ServiceNameRegex();
}
