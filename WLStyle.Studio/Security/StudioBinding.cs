namespace QuantConnect.WLStyle.Studio.Security;

/// <summary>
/// Decides which address the host may bind. Wildcard binds are always rejected; a remote bind
/// is only used when remote access was explicitly enabled and an address was configured.
/// </summary>
public static class StudioBinding
{
    public const string LocalDefault = "127.0.0.1";

    public static bool IsWildcard(string bind)
    {
        if (string.IsNullOrWhiteSpace(bind))
        {
            return true;
        }

        var candidate = bind.Trim().Trim('[', ']');
        return candidate is "0.0.0.0" or "::" or "*" or "+" or "any"
            || candidate.StartsWith("0.0.0.0/", StringComparison.Ordinal);
    }

    public static string Resolve(Configuration.StudioOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.RemoteAccessEnabled)
        {
            if (IsWildcard(options.RemoteBind))
            {
                throw new InvalidOperationException(
                    "Remote access requires an explicit non-wildcard Tailscale bind address.");
            }

            return options.RemoteBind.Trim();
        }

        if (IsWildcard(options.Bind))
        {
            throw new InvalidOperationException("Studio local bind must be a non-wildcard address.");
        }

        return options.Bind.Trim();
    }

    public static IReadOnlyList<string> DefaultOrigins(int port)
    {
        return new[]
        {
            $"http://127.0.0.1:{port}",
            $"http://localhost:{port}"
        };
    }
}
