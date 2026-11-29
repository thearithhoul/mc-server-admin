using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using MinecraftAdmin.Models;

namespace MinecraftAdmin.Services;

public sealed class AdminAuthService
{
    public const string SessionCookieName = "mc_admin_session";
    private readonly IOptions<AdminOptions> _options;
    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new();

    public AdminAuthService(IOptions<AdminOptions> options)
    {
        _options = options;
    }

    public bool IsUsingDefaultPassword =>
        string.Equals(_options.Value.AdminPassword, "changeme123", StringComparison.Ordinal);

    public bool ValidateCredentials(string username, string password)
    {
        var opts = _options.Value;
        var expectedUser = opts.AdminUsername ?? "admin";
        var expectedPass = opts.AdminPassword ?? "changeme123";

        var userOk = FixedTimeEquals(username ?? "", expectedUser);
        var passOk = FixedTimeEquals(password ?? "", expectedPass);
        return userOk && passOk;
    }

    public string CreateSession(string username)
    {
        PurgeExpired();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var hours = Math.Clamp(_options.Value.SessionTimeoutHours, 1, 168);
        _sessions[token] = new SessionEntry(username, DateTimeOffset.UtcNow.AddHours(hours));
        return token;
    }

    public string? ValidateSession(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        if (!_sessions.TryGetValue(token, out var entry))
            return null;

        if (entry.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _sessions.TryRemove(token, out _);
            return null;
        }

        return entry.Username;
    }

    public void RevokeSession(string? token)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            _sessions.TryRemove(token, out _);
        }
    }

    private void PurgeExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _sessions)
        {
            if (kv.Value.ExpiresAt <= now)
            {
                _sessions.TryRemove(kv.Key, out _);
            }
        }
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var aHash = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        var bHash = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(aHash, bHash);
    }

    private sealed record SessionEntry(string Username, DateTimeOffset ExpiresAt);
}
