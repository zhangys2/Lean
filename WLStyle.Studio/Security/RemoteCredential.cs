using System.Security.Cryptography;
using System.Text;

namespace QuantConnect.WLStyle.Studio.Security;

/// <summary>
/// Single-user credential for opt-in remote mode. Stored outside all content roots, created
/// only in remote mode, with owner-only directory/file modes and no symlink tolerance.
/// </summary>
public sealed class RemoteCredentialStore
{
    private const int SecretLength = 32;
    private const int MaxSessions = 8;
    private readonly object _gate = new();
    private readonly byte[] _secret;
    private readonly Dictionary<string, DateTime> _sessions = new(StringComparer.Ordinal);
    private readonly Queue<string> _sessionOrder = new();

    public RemoteCredentialStore(string credentialPath)
    {
        ValidateConfiguredPathLinks(credentialPath);
        CredentialPath = Path.GetFullPath(credentialPath);
        _secret = LoadOrCreate();
    }

    /// <summary>
    /// Checks the configured leaf and every parent for link identity before any canonicalization
    /// follows a link. A link is rejected, never traversed to its target.
    /// </summary>
    internal static void ValidateConfiguredPathLinks(string configuredPath)
    {
        var full = Path.GetFullPath(configuredPath);
        var root = Path.GetPathRoot(full) ?? string.Empty;
        var current = root;
        foreach (var segment in full[root.Length..].Split(
                     Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(current, segment);
            var link = new FileInfo(candidate).LinkTarget ?? new DirectoryInfo(candidate).LinkTarget;
            if (link != null)
            {
                throw new UnauthorizedAccessException(
                    "The Studio credential path and its parent directories must not be symlinks.");
            }
            current = candidate;
        }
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

    public string NewCsrfToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public string IssueSession()
    {
        lock (_gate)
        {
            PruneSessions();
            while (_sessions.Count >= MaxSessions && _sessionOrder.Count > 0)
            {
                _sessions.Remove(_sessionOrder.Dequeue());
            }

            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            _sessions[token] = DateTime.UtcNow.AddHours(8);
            _sessionOrder.Enqueue(token);
            return token;
        }
    }

    public bool ValidateSession(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        lock (_gate)
        {
            PruneSessions();
            if (!_sessions.TryGetValue(token, out var expires))
            {
                return false;
            }
            if (expires <= DateTime.UtcNow)
            {
                _sessions.Remove(token);
                return false;
            }
            return true;
        }
    }

    /// <summary>Test-only helper; not reachable from configuration.</summary>
    internal int SessionOrderCountForTest()
    {
        lock (_gate)
        {
            return _sessionOrder.Count;
        }
    }

    /// <summary>Test-only helper; not reachable from configuration.</summary>
    internal void ExpireAllSessionsForTest()
    {
        lock (_gate)
        {
            foreach (var token in _sessions.Keys.ToArray())
            {
                _sessions[token] = DateTime.UtcNow.AddSeconds(-1);
            }
        }
    }

    private void PruneSessions()
    {
        var now = DateTime.UtcNow;
        foreach (var expired in _sessions.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
        {
            _sessions.Remove(expired);
        }
        while (_sessionOrder.Count > 0 && !_sessions.ContainsKey(_sessionOrder.Peek()))
        {
            _sessionOrder.Dequeue();
        }
    }

    private byte[] LoadOrCreate()
    {
        var info = new FileInfo(CredentialPath);
        if (info.LinkTarget != null)
        {
            throw new UnauthorizedAccessException("The Studio credential path must not be a symlink.");
        }

        // On reload too, the existing parent is validated before the credential is opened.
        ValidateCredentialDirectory(Path.GetDirectoryName(CredentialPath)!, tightenMode: !info.Exists);

        if (info.Exists)
        {
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(CredentialPath);
                var allowed = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                if ((mode & ~allowed) != 0 || (mode & UnixFileMode.UserRead) == 0)
                {
                    throw new UnauthorizedAccessException("The Studio credential file must be mode 0400 or 0600.");
                }
            }

            byte[] stored;
            try
            {
                stored = Convert.FromHexString(File.ReadAllText(CredentialPath).Trim());
            }
            catch (FormatException error)
            {
                throw new InvalidDataException("The Studio credential file is corrupt.", error);
            }
            if (stored.Length != SecretLength)
            {
                throw new InvalidDataException("The Studio credential file is corrupt.");
            }
            return stored;
        }

        var directory = Path.GetDirectoryName(CredentialPath)!;
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            Directory.CreateDirectory(directory);
        }

        var generated = RandomNumberGenerator.GetBytes(SecretLength);
        var streamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };
        using (var stream = new FileStream(CredentialPath, streamOptions))
        {
            var bytes = Encoding.ASCII.GetBytes(Convert.ToHexString(generated));
            stream.Write(bytes, 0, bytes.Length);
        }
        return generated;
    }

    private static void ValidateCredentialDirectory(string directory, bool tightenMode)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }
        if (new DirectoryInfo(directory).LinkTarget != null)
        {
            throw new UnauthorizedAccessException("The Studio credential directory must not be a symlink.");
        }
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var existingMode = File.GetUnixFileMode(directory);
        var writableByOthers = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        if ((existingMode & writableByOthers) != 0)
        {
            throw new UnauthorizedAccessException(
                "The Studio credential directory must not be group- or world-writable.");
        }
        if (tightenMode)
        {
            File.SetUnixFileMode(directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
