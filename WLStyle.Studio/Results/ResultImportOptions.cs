using Microsoft.Extensions.Configuration;

namespace QuantConnect.WLStyle.Studio.ResultImport;

/// <summary>
/// Bounds for read-only result import, bound from the <c>Studio:Results</c> configuration section.
/// Defaults are deliberately small enough to protect a shared Studio host from hostile folders.
/// </summary>
public sealed class ResultImportOptions
{
    public const string SectionName = "Studio:Results";
    public const long DefaultMaxResultJsonBytes = 64L * 1024 * 1024;
    public const long DefaultMaxArtifactBytes = 64L * 1024 * 1024;
    public const long DefaultMaxCandidateProbeBytes = 1024 * 1024;
    public const long DefaultMaxChartListBytes = 64L * 1024 * 1024;
    public const int DefaultMaxJsonDepth = 64;
    public const int DefaultMaxRows = 1_000_000;

    public long MaxResultJsonBytes { get; set; } = DefaultMaxResultJsonBytes;
    public long MaxArtifactBytes { get; set; } = DefaultMaxArtifactBytes;
    public long MaxCandidateProbeBytes { get; set; } = DefaultMaxCandidateProbeBytes;

    /// <summary>
    /// Cumulative bytes one chart list request may read before it stops and reports where it stopped.
    /// The default equals <see cref="DefaultMaxArtifactBytes"/> (64 MiB), the same as the per-artifact
    /// cap, so one list may read as much as one artifact. It still stops the walk once that budget is
    /// reached instead of opening every file in the folder.
    /// </summary>
    public long MaxChartListBytes { get; set; } = DefaultMaxChartListBytes;
    public int MaxJsonDepth { get; set; } = DefaultMaxJsonDepth;
    public int MaxRows { get; set; } = DefaultMaxRows;

    public static ResultImportOptions From(IConfiguration configuration)
    {
        var options = new ResultImportOptions();
        configuration?.GetSection(SectionName).Bind(options);
        return options;
    }
}

/// <summary>A result or section was rejected only because a configured limit was exceeded.</summary>
public sealed class ResultLimitException : ResultImportException
{
    public ResultLimitException(string message, Exception inner = null) : base(message, inner)
    {
    }
}

/// <summary>The requested run folder does not exist. Maps to a named 404 in the API.</summary>
public sealed class ResultNotFoundException : ResultImportException
{
    public ResultNotFoundException(string message, Exception inner = null) : base(message, inner)
    {
    }
}
