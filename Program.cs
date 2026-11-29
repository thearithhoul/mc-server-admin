using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using MinecraftAdmin.Models;
using MinecraftAdmin.Services;

var builder = WebApplication.CreateBuilder(args);

// Bind MinecraftAdmin options + friendly Docker env var aliases
builder.Services.Configure<AdminOptions>(opts =>
{
    builder.Configuration.GetSection(AdminOptions.SectionName).Bind(opts);

    ApplyEnv("MC_SERVER_DIR", v => opts.ServerDirectory = v);
    ApplyEnv("MC_SERVER_HOST", v => opts.ServerHost = v);
    ApplyEnvInt("MC_SERVER_PORT", v => opts.ServerPort = v);
    ApplyEnv("MC_RCON_HOST", v => opts.RconHost = v);
    ApplyEnvInt("MC_RCON_PORT", v => opts.RconPort = v);
    ApplyEnv("MC_RCON_PASSWORD", v => opts.RconPassword = v);
    ApplyEnv("ADMIN_USERNAME", v => opts.AdminUsername = v);
    ApplyEnv("ADMIN_PASSWORD", v => opts.AdminPassword = v);
    ApplyEnvInt("SESSION_TIMEOUT_HOURS", v => opts.SessionTimeoutHours = v);
    ApplyEnvInt("MAX_MOD_UPLOAD_MB", v => opts.MaxModUploadMb = v);
    ApplyEnvInt("MAX_WORLD_UPLOAD_MB", v => opts.MaxWorldUploadMb = v);
    ApplyEnv("MC_CONTROL_MODE", v => opts.ControlMode = v);
    ApplyEnv("MC_SYSTEMD_SERVICE", v => opts.SystemdServiceName = v);
});

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 1024L * 1024 * 1024; // 1 GB ceiling
});

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 1024L * 1024 * 1024;
});

builder.Services.AddSingleton<MinecraftPathService>();
builder.Services.AddSingleton<MinecraftPingService>();
builder.Services.AddSingleton<ServerConfigService>();
builder.Services.AddSingleton<RconClientService>();
builder.Services.AddSingleton<ServerManagementService>();
builder.Services.AddSingleton<ServerControlService>();
builder.Services.AddSingleton<AdminAuthService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

// Global JSON error handler for /api/*
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api"))
    {
        await next();
        return;
    }

    try
    {
        await next();
    }
    catch (UnauthorizedAccessException ex)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (FileNotFoundException ex)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (ArgumentException ex)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Unhandled API error on {Path}", context.Request.Path);
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(new { error = "Internal server error: " + ex.Message });
    }
});

// Session auth guard for protected /api/* routes
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") &&
        !context.Request.Path.StartsWithSegments("/api/auth"))
    {
        var auth = context.RequestServices.GetRequiredService<AdminAuthService>();
        var token = context.Request.Cookies[AdminAuthService.SessionCookieName];
        var user = auth.ValidateSession(token);
        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Authentication required." });
            return;
        }
        context.Items["AdminUser"] = user;
    }

    await next();
});

// ==================== HEALTH & AUTH ====================

app.MapGet("/health", (MinecraftPathService paths) => Results.Ok(new
{
    status = "healthy",
    serverDirectory = paths.RootDirectory,
    serverDirectoryExists = paths.RootExists,
    utcTime = DateTimeOffset.UtcNow
}));

app.MapGet("/api/auth/status", (HttpContext ctx, AdminAuthService auth) =>
{
    var token = ctx.Request.Cookies[AdminAuthService.SessionCookieName];
    var user = auth.ValidateSession(token);
    return Results.Ok(new AuthStatusResponse(user is not null, user, auth.IsUsingDefaultPassword));
});

app.MapPost("/api/auth/login", (LoginRequest req, HttpContext ctx, AdminAuthService auth, IOptions<AdminOptions> opts) =>
{
    if (!auth.ValidateCredentials(req.Username, req.Password))
    {
        return Results.Json(new { error = "Invalid username or password." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    var token = auth.CreateSession(req.Username);
    ctx.Response.Cookies.Append(AdminAuthService.SessionCookieName, token, new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = ctx.Request.IsHttps,
        Expires = DateTimeOffset.UtcNow.AddHours(Math.Clamp(opts.Value.SessionTimeoutHours, 1, 168)),
        Path = "/"
    });

    return Results.Ok(new AuthStatusResponse(true, req.Username, auth.IsUsingDefaultPassword));
});

app.MapPost("/api/auth/logout", (HttpContext ctx, AdminAuthService auth) =>
{
    var token = ctx.Request.Cookies[AdminAuthService.SessionCookieName];
    auth.RevokeSession(token);
    ctx.Response.Cookies.Delete(AdminAuthService.SessionCookieName, new CookieOptions { Path = "/" });
    return Results.Ok(new { ok = true });
});

// ==================== DASHBOARD & STATUS ====================

app.MapGet("/api/status", async (
    IOptions<AdminOptions> opts,
    ServerConfigService config,
    MinecraftPingService ping,
    RconClientService rcon,
    CancellationToken ct) =>
{
    var status = await BuildServerStatusAsync(opts.Value, config, ping, rcon, ct);
    return Results.Ok(status);
});

app.MapGet("/api/dashboard", async (
    IOptions<AdminOptions> opts,
    MinecraftPathService paths,
    ServerConfigService config,
    ServerManagementService mgmt,
    MinecraftPingService ping,
    RconClientService rcon,
    CancellationToken ct) =>
{
    var status = await BuildServerStatusAsync(opts.Value, config, ping, rcon, ct);
    var props = config.ReadPropertiesDictionary();
    var jvm = config.GetJvmConfig();
    var mods = mgmt.ListMods();
    var backups = mgmt.ListBackups();

    var levelName = props.TryGetValue("level-name", out var lvl) && !string.IsNullOrWhiteSpace(lvl) ? lvl : "world";
    var worldDir = paths.ResolveSafePath(levelName);
    var backupsDir = paths.ResolveSafePath("backups");

    var worldSize = MinecraftPathService.GetDirectorySize(worldDir);
    var backupsSize = MinecraftPathService.GetDirectorySize(backupsDir);
    var (freeBytes, totalBytes) = paths.GetDiskSpace();

    var onlineMode = !props.TryGetValue("online-mode", out var om) || om.Equals("true", StringComparison.OrdinalIgnoreCase);
    var whitelistEnabled = props.TryGetValue("white-list", out var wl) && wl.Equals("true", StringComparison.OrdinalIgnoreCase);
    var difficulty = props.TryGetValue("difficulty", out var diff) ? diff : "normal";
    var gamemode = props.TryGetValue("gamemode", out var gm) ? gm : "survival";

    var warnings = new List<string>();
    if (!paths.RootExists)
    {
        warnings.Add($"Server directory '{paths.RootDirectory}' was not found. Verify your Docker volume mount.");
    }
    if (!jvm.EulaAccepted)
    {
        warnings.Add("Minecraft EULA is not accepted in eula.txt — the server will not start until eula=true.");
    }
    if (!onlineMode && !whitelistEnabled)
    {
        warnings.Add("Offline mode (online-mode=false) is active without a whitelist. Enable white-list=true if exposed to the internet.");
    }
    if (!status.RconEnabled || !status.RconConfigured)
    {
        warnings.Add("RCON is disabled or missing a password. Enable RCON in Server Properties to unlock live console commands and live world flush backups.");
    }

    var summary = new DashboardSummaryResponse(
        status,
        paths.RootDirectory,
        paths.RootExists,
        jvm.MinRam,
        jvm.MaxRam,
        jvm.EulaAccepted,
        onlineMode,
        whitelistEnabled,
        difficulty,
        gamemode,
        mods.Count(m => m.Enabled),
        mods.Count(m => !m.Enabled),
        backups.Count,
        worldSize,
        backupsSize,
        freeBytes,
        totalBytes,
        warnings,
        mods.Where(m => m.Enabled).ToList());

    return Results.Ok(summary);
});

// ==================== SERVER POWER CONTROL ====================

app.MapGet("/setup/install-ubuntu-control.sh", (ServerControlService control) =>
{
    var script = control.GetInstallScriptContent();
    return Results.Text(script, "text/plain; charset=utf-8", new System.Text.UTF8Encoding(false));
});

app.MapGet("/api/server/control", async (ServerControlService control, CancellationToken ct) =>
    Results.Ok(await control.GetStatusAsync(ct)));

app.MapGet("/api/server/control/install-script", (ServerControlService control) =>
{
    var script = control.GetInstallScriptContent();
    var bytes = new System.Text.UTF8Encoding(false).GetBytes(script);
    return Results.File(bytes, "application/x-sh", "install-ubuntu-control.sh");
});

app.MapPost("/api/server/start", async (ServerControlService control, CancellationToken ct) =>
    Results.Ok(await control.ExecutePowerActionAsync("start", ct)));

app.MapPost("/api/server/stop", async (ServerControlService control, CancellationToken ct) =>
    Results.Ok(await control.ExecutePowerActionAsync("stop", ct)));

app.MapPost("/api/server/restart", async (ServerControlService control, CancellationToken ct) =>
    Results.Ok(await control.ExecutePowerActionAsync("restart", ct)));

// ==================== SERVER PROPERTIES & JVM ====================

app.MapGet("/api/properties", (ServerConfigService config) =>
    Results.Ok(config.GetServerProperties()));

app.MapPut("/api/properties", (SavePropertiesRequest req, ServerConfigService config) =>
    Results.Ok(config.SaveServerProperties(req)));

app.MapPost("/api/properties/enable-rcon", (ServerConfigService config) =>
    Results.Ok(config.EnableRconQuickSetup()));

app.MapGet("/api/jvm", (ServerConfigService config) =>
    Results.Ok(config.GetJvmConfig()));

app.MapPut("/api/jvm", (SaveJvmConfigRequest req, ServerConfigService config) =>
    Results.Ok(config.SaveJvmConfig(req)));

app.MapPut("/api/eula", (SaveEulaRequest req, ServerConfigService config) =>
    Results.Ok(config.SaveEula(req.Accepted)));

// ==================== PLAYERS ====================

app.MapGet("/api/players", (ServerManagementService mgmt) =>
    Results.Ok(mgmt.GetPlayersData()));

app.MapGet("/api/players/online", async (
    IOptions<AdminOptions> opts,
    ServerConfigService config,
    ServerManagementService mgmt,
    MinecraftPingService ping,
    RconClientService rcon,
    CancellationToken ct) =>
{
    var (status, source) = await BuildServerStatusWithSourceAsync(opts.Value, config, ping, rcon, ct);
    return Results.Ok(mgmt.BuildOnlinePlayersResponse(status, source));
});

app.MapPost("/api/players/kick", async (KickPlayerRequest req, ServerManagementService mgmt, CancellationToken ct) =>
    Results.Ok(await mgmt.KickPlayerAsync(req, ct)));

app.MapPost("/api/players/whitelist", async (PlayerActionRequest req, ServerManagementService mgmt, CancellationToken ct) =>
{
    var (data, rconNote) = await mgmt.AddWhitelistAsync(req, ct);
    return Results.Ok(new { data, rconNote });
});

app.MapDelete("/api/players/whitelist/{name}", async (string name, bool? syncRcon, ServerManagementService mgmt, CancellationToken ct) =>
{
    var (data, rconNote) = await mgmt.RemoveWhitelistAsync(name, syncRcon ?? true, ct);
    return Results.Ok(new { data, rconNote });
});

app.MapPost("/api/players/ops", async (PlayerActionRequest req, ServerManagementService mgmt, CancellationToken ct) =>
{
    var (data, rconNote) = await mgmt.AddOpAsync(req, ct);
    return Results.Ok(new { data, rconNote });
});

app.MapDelete("/api/players/ops/{name}", async (string name, bool? syncRcon, ServerManagementService mgmt, CancellationToken ct) =>
{
    var (data, rconNote) = await mgmt.RemoveOpAsync(name, syncRcon ?? true, ct);
    return Results.Ok(new { data, rconNote });
});

app.MapPost("/api/players/bans", async (PlayerActionRequest req, ServerManagementService mgmt, CancellationToken ct) =>
{
    var (data, rconNote) = await mgmt.BanPlayerAsync(req, ct);
    return Results.Ok(new { data, rconNote });
});

app.MapDelete("/api/players/bans/{name}", async (string name, bool? syncRcon, ServerManagementService mgmt, CancellationToken ct) =>
{
    var (data, rconNote) = await mgmt.UnbanPlayerAsync(name, syncRcon ?? true, ct);
    return Results.Ok(new { data, rconNote });
});

app.MapPost("/api/players/ban-ips", async (BanIpRequest req, ServerManagementService mgmt, CancellationToken ct) =>
{
    var (data, rconNote) = await mgmt.BanIpAsync(req, ct);
    return Results.Ok(new { data, rconNote });
});

app.MapDelete("/api/players/ban-ips/{ip}", async (string ip, bool? syncRcon, ServerManagementService mgmt, CancellationToken ct) =>
{
    var (data, rconNote) = await mgmt.UnbanIpAsync(Uri.UnescapeDataString(ip), syncRcon ?? true, ct);
    return Results.Ok(new { data, rconNote });
});

// ==================== MODS ====================

app.MapGet("/api/mods", (string? status, ServerManagementService mgmt) =>
    Results.Ok(mgmt.ListMods(status)));

app.MapGet("/api/mods/active", (ServerManagementService mgmt) =>
    Results.Ok(mgmt.ListMods("enabled")));

app.MapPost("/api/mods/upload", async (HttpRequest request, ServerManagementService mgmt, IOptions<AdminOptions> opts, CancellationToken ct) =>
{
    if (!request.HasFormContentType)
        throw new ArgumentException("Expected multipart/form-data upload.");

    var form = await request.ReadFormAsync(ct);
    var file = form.Files.FirstOrDefault();
    if (file is null)
        throw new ArgumentException("No file uploaded.");

    var uploaded = await mgmt.UploadModAsync(file, opts.Value.MaxModUploadMb, ct);
    return Results.Ok(uploaded);
});

app.MapPost("/api/mods/upload-pack", async (HttpRequest request, ServerManagementService mgmt, IOptions<AdminOptions> opts, CancellationToken ct) =>
{
    if (!request.HasFormContentType)
        throw new ArgumentException("Expected multipart/form-data upload.");

    var form = await request.ReadFormAsync(ct);
    var file = form.Files.FirstOrDefault();
    if (file is null)
        throw new ArgumentException("No .zip archive uploaded.");

    var maxMb = Math.Max(opts.Value.MaxModUploadMb, 250);
    var installed = await mgmt.UploadModPackZipAsync(file, maxMb, ct);
    return Results.Ok(new { count = installed.Count, mods = installed });
});

app.MapPost("/api/mods/{fileName}/toggle", (string fileName, ServerManagementService mgmt) =>
    Results.Ok(mgmt.ToggleMod(Uri.UnescapeDataString(fileName))));

app.MapDelete("/api/mods/{fileName}", (string fileName, ServerManagementService mgmt) =>
{
    mgmt.DeleteMod(Uri.UnescapeDataString(fileName));
    return Results.Ok(new { deleted = fileName });
});

// ==================== WORLDS ====================

app.MapGet("/api/worlds", (ServerManagementService mgmt, IOptions<AdminOptions> opts) =>
    Results.Ok(mgmt.ListWorlds(opts.Value.MaxWorldUploadMb)));

app.MapPost("/api/worlds/upload/init", (ServerManagementService mgmt, IOptions<AdminOptions> opts) =>
    Results.Ok(mgmt.InitWorldUpload(opts.Value.MaxWorldUploadMb)));

app.MapPost("/api/worlds/upload/{uploadId}/chunk", async (string uploadId, HttpRequest request, ServerManagementService mgmt, IOptions<AdminOptions> opts, CancellationToken ct) =>
{
    var bytesReceived = await mgmt.AppendWorldUploadChunkAsync(uploadId, request.Body, opts.Value.MaxWorldUploadMb, ct);
    return Results.Ok(new { uploadId, bytesReceived });
});

app.MapPost("/api/worlds/upload/{uploadId}/complete", async (string uploadId, WorldUploadCompleteRequest req, ServerManagementService mgmt, IOptions<AdminOptions> opts, CancellationToken ct) =>
{
    var result = await mgmt.CompleteWorldUploadAsync(uploadId, req, opts.Value.MaxWorldUploadMb, ct);
    return Results.Ok(result);
});

app.MapDelete("/api/worlds/upload/{uploadId}", (string uploadId, ServerManagementService mgmt) =>
{
    mgmt.CancelWorldUpload(uploadId);
    return Results.Ok(new { cancelled = true });
});

app.MapPost("/api/worlds/upload", async (HttpRequest request, ServerManagementService mgmt, IOptions<AdminOptions> opts, CancellationToken ct) =>
{
    if (!request.HasFormContentType)
        throw new ArgumentException("Expected multipart/form-data upload.");

    var form = await request.ReadFormAsync(ct);
    var file = form.Files.FirstOrDefault();
    if (file is null)
        throw new ArgumentException("No world .zip file uploaded.");

    var worldName = form["worldName"].FirstOrDefault();
    var activate = !string.Equals(form["activate"].FirstOrDefault(), "false", StringComparison.OrdinalIgnoreCase);
    var backupExisting = !string.Equals(form["backupExisting"].FirstOrDefault(), "false", StringComparison.OrdinalIgnoreCase);

    var result = await mgmt.UploadWorldDirectAsync(file, worldName, activate, backupExisting, opts.Value.MaxWorldUploadMb, ct);
    return Results.Ok(result);
});

app.MapPost("/api/worlds/{name}/activate", (string name, ServerManagementService mgmt) =>
    Results.Ok(mgmt.ActivateWorld(Uri.UnescapeDataString(name))));

app.MapGet("/api/worlds/{name}/download", async (string name, HttpContext ctx, ServerManagementService mgmt, CancellationToken ct) =>
{
    var cleanName = Uri.UnescapeDataString(name);
    var (tempZip, downloadName) = await mgmt.CreateWorldDownloadZipAsync(cleanName, ct);
    ctx.Response.OnCompleted(() =>
    {
        try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { /* ignore */ }
        return Task.CompletedTask;
    });
    return Results.File(tempZip, "application/zip", downloadName);
});

app.MapDelete("/api/worlds/{name}", (string name, ServerManagementService mgmt) =>
{
    var cleanName = Uri.UnescapeDataString(name);
    mgmt.DeleteWorld(cleanName);
    return Results.Ok(new { deleted = cleanName });
});

// ==================== MOD CONFIG FILES ====================

app.MapGet("/api/configs", (ServerConfigService config) =>
    Results.Ok(config.ListModConfigFiles()));

app.MapGet("/api/configs/file", (string path, ServerConfigService config) =>
    Results.Ok(config.ReadModConfigFile(path)));

app.MapPut("/api/configs/file", (SaveConfigFileRequest req, ServerConfigService config) =>
    Results.Ok(config.SaveModConfigFile(req)));

// ==================== RCON CONSOLE & LOGS ====================

app.MapPost("/api/rcon/command", async (RconCommandRequest req, RconClientService rcon, CancellationToken ct) =>
    Results.Ok(await rcon.ExecuteCommandAsync(req.Command, timeoutMs: 6000, ct: ct)));

app.MapGet("/api/logs", (string? file, int? lines, ServerManagementService mgmt) =>
    Results.Ok(mgmt.ReadLogs(file, lines ?? 250)));

// ==================== BACKUPS ====================

app.MapGet("/api/backups", (ServerManagementService mgmt) =>
    Results.Ok(mgmt.ListBackups()));

app.MapPost("/api/backups", async (ServerManagementService mgmt, CancellationToken ct) =>
    Results.Ok(await mgmt.CreateBackupAsync(ct)));

app.MapGet("/api/backups/{fileName}/download", (string fileName, ServerManagementService mgmt) =>
{
    var cleanName = Uri.UnescapeDataString(fileName);
    var fullPath = mgmt.GetBackupFilePath(cleanName);
    var contentType = cleanName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
        ? "application/zip"
        : "application/gzip";
    return Results.File(fullPath, contentType, cleanName);
});

app.MapDelete("/api/backups/{fileName}", (string fileName, ServerManagementService mgmt) =>
{
    var cleanName = Uri.UnescapeDataString(fileName);
    mgmt.DeleteBackup(cleanName);
    return Results.Ok(new { deleted = cleanName });
});

// Fallback to SPA index.html
app.MapFallbackToFile("index.html");

app.Run();

static async Task<ServerStatusResponse> BuildServerStatusAsync(
    AdminOptions opts,
    ServerConfigService config,
    MinecraftPingService ping,
    RconClientService rcon,
    CancellationToken ct)
{
    var (status, _) = await BuildServerStatusWithSourceAsync(opts, config, ping, rcon, ct);
    return status;
}

static async Task<(ServerStatusResponse Status, string PlayerListSource)> BuildServerStatusWithSourceAsync(
    AdminOptions opts,
    ServerConfigService config,
    MinecraftPingService ping,
    RconClientService rcon,
    CancellationToken ct)
{
    var props = config.ReadPropertiesDictionary();
    var host = string.IsNullOrWhiteSpace(opts.ServerHost) ? "127.0.0.1" : opts.ServerHost;
    var port = opts.ServerPort;
    if (port <= 0 && props.TryGetValue("server-port", out var sp) && int.TryParse(sp, out var parsedSp))
    {
        port = parsedSp;
    }
    if (port <= 0) port = 25565;

    var rconSettings = rcon.ResolveSettings();
    var pingTask = ping.PingAsync(host, port, timeoutMs: 2000, ct: ct);
    var rconTask = rconSettings.IsConfigured
        ? rcon.GetOnlinePlayersViaRconAsync(ct)
        : Task.FromResult(new RconPlayerListResult(false, 0, 0, new List<OnlinePlayerInfo>(), null));

    await Task.WhenAll(pingTask, rconTask);

    var p = pingTask.Result;
    var r = rconTask.Result;

    List<OnlinePlayerInfo> players;
    int onlineCount;
    int maxPlayers;
    string source;

    if (r.Connected)
    {
        players = r.Players;
        onlineCount = r.OnlineCount;
        maxPlayers = r.MaxPlayers > 0 ? r.MaxPlayers : p.MaxPlayers;
        source = "rcon";
    }
    else if (p.Online)
    {
        players = p.SamplePlayers;
        onlineCount = p.OnlinePlayers;
        maxPlayers = p.MaxPlayers;
        source = "ping";
    }
    else
    {
        players = new List<OnlinePlayerInfo>();
        onlineCount = 0;
        maxPlayers = 0;
        source = "offline";
    }

    var status = new ServerStatusResponse(
        p.Online || r.Connected,
        host,
        port,
        p.LatencyMs,
        p.VersionName,
        p.ProtocolVersion,
        onlineCount,
        maxPlayers,
        p.Motd,
        players,
        rconSettings.EnabledInProperties,
        rconSettings.IsConfigured,
        r.Connected,
        (p.Online || r.Connected) ? null : p.Error);

    return (status, source);
}

static void ApplyEnv(string key, Action<string> setter)
{
    var value = Environment.GetEnvironmentVariable(key);
    if (!string.IsNullOrWhiteSpace(value))
    {
        setter(value.Trim());
    }
}

static void ApplyEnvInt(string key, Action<int> setter)
{
    var value = Environment.GetEnvironmentVariable(key);
    if (!string.IsNullOrWhiteSpace(value) && int.TryParse(value.Trim(), out var parsed))
    {
        setter(parsed);
    }
}
