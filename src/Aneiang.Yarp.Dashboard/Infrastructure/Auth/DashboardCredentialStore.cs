using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Auth;

/// <summary>
/// Persists dashboard passwords that were changed from the panel, outside appsettings.json.
/// </summary>
/// <remarks>
/// <para>
/// Dashboard credentials originally lived only in configuration, which no dashboard endpoint was
/// allowed to write: rewriting appsettings.json would strip comments, reformat the file and lose
/// any values injected from environment variables. A separate file is the same pattern used for
/// the JWT secret, 2FA state and tracing credentials, and keeps the configured values as the
/// initial credentials rather than a constantly rewritten source of truth.
/// </para>
/// <para>
/// A hash stored here always wins over the configured one. Once an operator rotates a password
/// from the panel, the old value in appsettings.json must stop working — otherwise the rotation
/// would be cosmetic and the stale value would remain valid until the next config edit.
/// </para>
/// <para>
/// Single control plane only, like the token revocation list. The file holds PBKDF2 hashes, never
/// plaintext, and is restricted to the owner on Unix.
/// </para>
/// </remarks>
public sealed class DashboardCredentialStore
{
    private static readonly string CredentialsPath = Path.Combine(
        AppContext.BaseDirectory,
        "Data",
        "dashboard-credentials.json"
    );

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _sync = new();
    private readonly ILogger<DashboardCredentialStore> _logger;
    private Dictionary<string, CredentialEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public DashboardCredentialStore(ILogger<DashboardCredentialStore> logger)
    {
        _logger = logger;
        Load();
    }

    /// <summary>The active PBKDF2 hash for an account, or null when it has never been changed here.</summary>
    public string? GetPasswordHash(string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return null;

        lock (_sync)
        {
            return _entries.TryGetValue(username, out var entry) ? entry.PasswordHash : null;
        }
    }

    /// <summary>
    /// Unix seconds of the last password change. Tokens issued before this instant no longer
    /// prove that the caller still knows the password.
    /// </summary>
    public long? GetChangedAtSeconds(string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return null;

        lock (_sync)
        {
            return _entries.TryGetValue(username, out var entry) ? entry.ChangedAt : null;
        }
    }

    /// <summary>
    /// Opaque credential version embedded in newly issued tokens. Null means the account has never
    /// changed its password from the panel.
    /// </summary>
    public string? GetVersion(string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return null;

        lock (_sync)
        {
            return _entries.TryGetValue(username, out var entry) ? entry.Version : null;
        }
    }

    /// <summary>Stores a new hash and records when it took effect.</summary>
    public void SetPassword(string username, string passwordHash, long changedAtSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);

        lock (_sync)
        {
            _entries[username] = new CredentialEntry
            {
                PasswordHash = passwordHash,
                ChangedAt = changedAtSeconds,
                // A version rather than a timestamp: a token issued and a password changed in the
                // same second would otherwise be indistinguishable, and the old token would keep
                // working. Each rotation gets a fresh, unguessable value.
                Version = Guid.NewGuid().ToString("N"),
            };
            Persist();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(CredentialsPath))
                return;

            var model = JsonSerializer.Deserialize<CredentialFile>(
                File.ReadAllText(CredentialsPath)
            );
            if (model?.Entries is null)
                return;

            // Deserialization uses the default comparer; rebuild so "Admin" and "admin" stay one
            // account, matching how usernames are resolved everywhere else in the dashboard.
            _entries = new Dictionary<string, CredentialEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, entry) in model.Entries)
            {
                if (!string.IsNullOrWhiteSpace(name))
                    _entries[name] = entry;
            }

            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(
                    CredentialsPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite
                );
        }
        catch (Exception ex)
        {
            // A corrupt file must not silently fall back to configured passwords: that would undo
            // a rotation after a restart. Refuse to start instead of reopening the old door.
            throw new InvalidOperationException(
                $"Dashboard credential file '{CredentialsPath}' could not be read. "
                    + "Restore it from backup or delete it deliberately to revert to configured passwords.",
                ex
            );
        }
    }

    private void Persist()
    {
        try
        {
            var directory = Path.GetDirectoryName(CredentialsPath)!;
            Directory.CreateDirectory(directory);

            var json = JsonSerializer.Serialize(
                new CredentialFile { Entries = _entries },
                JsonOptions
            );
            var temporary = CredentialsPath + ".tmp";

            // Write-then-move so a crash mid-write cannot leave a truncated credential file that
            // would lock everybody out on the next restart.
            File.WriteAllText(temporary, json);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, CredentialsPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Dashboard credentials could not be written to {Path}.",
                CredentialsPath
            );
            throw;
        }
    }

    private sealed class CredentialFile
    {
        public Dictionary<string, CredentialEntry> Entries { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class CredentialEntry
    {
        public string? PasswordHash { get; set; }
        public long? ChangedAt { get; set; }
        public string? Version { get; set; }
    }
}
