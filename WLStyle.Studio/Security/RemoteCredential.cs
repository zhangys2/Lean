using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace QuantConnect.WLStyle.Studio.Security;

/// <summary>
/// Single-user credential for the opt-in remote mode. The secret is generated locally, stored
/// with owner-only permissions, and never written to logs or sent to the browser.
/// </summary>
public sealed class RemoteCredentialStore
{
    private readonly object _gate = new();
    private readonly byte[] _secret;
    private readonly ConcurrentDictionary<string, DateTime> _sessions = new(StringComparer.Ordinal);

    public RemoteCredentialStore(string credentialPath)
    {
        CredentialPath = Path.GetFullPath(credentialPath);
        var directory = Path.GetDirectoryName(CredentialPath)!;
        Directory.CreateDirectory(directory);
        _secret = LoadOrCreate();
    }

    public string CredentialPath { get; }

    public string Credential => Convert.ToHexString(_secret);

    public bool Verify(string provided)
    {
        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        byte[] offered;
        try
        {
            offered = Convert.FromHexString(provided.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(offered, _secret);
    }

    public string NewSessionToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public string NewCsrfToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public string IssueSession()
    {
        var token = NewSessionToken();
        _sessions[token] = DateTime.UtcNow.AddHours(8);
        return token;
    }

    public bool ValidateSession(string token)
    {
        if (string.IsNullOrEmpty(token) || !_sessions.TryGetValue(token, out var expires))
        {
            return false;
        }

        if (expires <= DateTime.UtcNow)
        {
            _sessions.TryRemove(token, out _);
            return false;
        }

        return true;
    }

    private byte[] LoadOrCreate()
    {
        lock (_gate)
        {
            if (File.Exists(CredentialPath))
            {
                var stored = Convert.FromHexString(File.ReadAllText(CredentialPath).Trim());
                if (stored.Length == 32)
                {
                    return stored;
                }
            }

            var generated = RandomNumberGenerator.GetBytes(32);
            using (var stream = new FileStream(CredentialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.ASCII.GetBytes(Convert.ToHexString(generated));
                stream.Write(bytes, 0, bytes.Length);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(CredentialPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            return generated;
        }
    }
}
