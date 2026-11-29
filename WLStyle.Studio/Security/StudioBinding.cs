using System.Net;
using System.Net.Sockets;

namespace QuantConnect.WLStyle.Studio.Security;

/// <summary>
/// Validates the address and port the host may listen on. Hostnames and wildcard addresses are
/// never accepted; local mode is loopback-only and remote mode is Tailscale-IP-only.
/// </summary>
public static class StudioBinding
{
    public const string LocalDefault = "127.0.0.1";

    /// <summary>Test-only hook. Not bound from configuration.</summary>
    internal static bool AllowLoopbackInRemoteMode { get; set; }

    public static bool IsWildcard(string bind)
    {
        return !TryParseLiteral(bind, out var ip) || IsAny(ip);
    }

    public static (IPAddress Address, int Port) Resolve(Configuration.StudioOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Port < 0 || options.Port > 65535)
        {
            throw new InvalidOperationException("Studio port must be 0 or between 1 and 65535.");
        }

        var configured = options.RemoteAccessEnabled ? options.RemoteBind : options.Bind;
        if (!TryParseLiteral(configured, out var ip))
        {
            throw new InvalidOperationException("Studio bind must be an IP literal, not a hostname.");
        }

        if (IsAny(ip))
        {
            throw new InvalidOperationException("Wildcard bind addresses are never allowed.");
        }

        if (!options.RemoteAccessEnabled)
        {
            if (!IPAddress.IsLoopback(ip))
            {
                throw new InvalidOperationException("Local-only Studio must bind to a loopback address.");
            }
        }
        else if (!IsTailscale(ip) && !(AllowLoopbackInRemoteMode && IPAddress.IsLoopback(ip)))
        {
            throw new InvalidOperationException(
                "Remote Studio must bind to a Tailscale address (100.64.0.0/10 or fd7a:115c:a1e0::/48).");
        }

        return (ip, options.Port);
    }

    public static IReadOnlyList<string> DefaultOrigins(IPAddress bind, int port, bool remote)
    {
        var origins = new List<string>
        {
            $"http://127.0.0.1:{port}",
            $"http://localhost:{port}"
        };
        if (remote)
        {
            origins.Insert(0, $"http://{FormatHost(bind)}:{port}");
        }
        return origins;
    }

    public static string FormatHost(IPAddress address)
    {
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{address}]"
            : address.ToString();
    }

    private static bool TryParseLiteral(string value, out IPAddress address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var candidate = value.Trim();
        if (candidate.StartsWith('[') && candidate.EndsWith(']'))
        {
            candidate = candidate[1..^1];
        }
        if (!IPAddress.TryParse(candidate, out address)
            || (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0))
        {
            address = null;
            return false;
        }

        // Reject non-canonical IPv4 forms such as "127.1" or "0".
        if (address.AddressFamily == AddressFamily.InterNetwork
            && !string.Equals(address.ToString(), candidate, StringComparison.Ordinal))
        {
            address = null;
            return false;
        }
        return true;
    }

    private static bool IsAny(IPAddress ip)
    {
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return true;
        }
        return ip.IsIPv4MappedToIPv6 && ip.MapToIPv4().Equals(IPAddress.Any);
    }

    private static bool IsTailscale(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 100 && (b[1] & 0xC0) == 0x40;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11
                && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
        }
        return false;
    }
}
