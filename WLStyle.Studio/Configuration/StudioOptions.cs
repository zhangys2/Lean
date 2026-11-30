using System.Net;

namespace QuantConnect.WLStyle.Studio.Configuration;

/// <summary>The validated listen endpoint shared with the security middleware.</summary>
public sealed record StudioBindInfo(IPAddress Address, int Port);

/// <summary>Startup configuration for the Studio host. Remote access is opt-in.</summary>
public sealed class StudioOptions
{
    public const string SectionName = "Studio";

    /// <summary>Local bind used unless remote access is explicitly enabled.</summary>
    public string Bind { get; init; } = "127.0.0.1";

    /// <summary>Optional Tailscale IP address used only when <see cref="RemoteAccessEnabled"/> is true.</summary>
    public string RemoteBind { get; init; } = string.Empty;

    public bool RemoteAccessEnabled { get; init; }

    public int Port { get; init; } = 5080;

    /// <summary>Allowed browser origins for mutating requests.</summary>
    public string[] AllowedOrigins { get; init; } = Array.Empty<string>();

    /// <summary>Explicit credential location outside the four content roots.</summary>
    public string CredentialPath { get; init; } = string.Empty;

    public StudioRootOptions Roots { get; init; } = new();

    /// <summary>Bounded child-build settings for the strategy editor.</summary>
    public StudioEditorOptions Editor { get; init; } = new();
}

/// <summary>Compile settings for the app-managed strategy workspace.</summary>
public sealed class StudioEditorOptions
{
    /// <summary>
    /// Scratch root for generated build projects. When empty, a sibling of the
    /// strategy workspace is used so user-visible sources stay untouched.
    /// </summary>
    public string BuildRoot { get; init; } = string.Empty;

    public string DotnetPath { get; init; } = "dotnet";

    /// <summary>Lean output configuration used to reference the runner's strategy assemblies.</summary>
    public string Configuration { get; init; } = "Release";

    public int TimeoutSeconds { get; init; } = 90;

    public int MaxCpuCount { get; init; } = 2;
}

/// <summary>The four explicit roots Studio is allowed to resolve paths beneath.</summary>
public sealed class StudioRootOptions
{
    public string LeanCheckout { get; init; } = string.Empty;
    public string StrategyWorkspace { get; init; } = string.Empty;
    public string Data { get; init; } = string.Empty;
    public string Results { get; init; } = string.Empty;
}

/// <summary>Resolved, validated absolute roots shared by the host.</summary>
public sealed class StudioRootPaths
{
    public const string NameOfLeanCheckout = "LeanCheckout";
    public const string NameOfStrategyWorkspace = "StrategyWorkspace";
    public const string NameOfData = "Data";
    public const string NameOfResults = "Results";

    public StudioRootPaths(string leanCheckout, string strategyWorkspace, string data, string results)
    {
        LeanCheckout = leanCheckout;
        StrategyWorkspace = strategyWorkspace;
        Data = data;
        Results = results;
    }

    public string LeanCheckout { get; }
    public string StrategyWorkspace { get; }
    public string Data { get; }
    public string Results { get; }

    public string Get(string rootName) => rootName switch
    {
        NameOfLeanCheckout => LeanCheckout,
        NameOfStrategyWorkspace => StrategyWorkspace,
        NameOfData => Data,
        NameOfResults => Results,
        _ => throw new ArgumentException($"Unknown Studio root '{rootName}'.", nameof(rootName))
    };

    public IEnumerable<string> All => new[] { LeanCheckout, StrategyWorkspace, Data, Results };
}
