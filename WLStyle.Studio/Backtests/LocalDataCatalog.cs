using System.Globalization;
using System.IO.Compression;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Checks real Lean local-data layout, not just directory existence. Daily/hour data is a single
/// zip at equity/usa/&lt;resolution&gt;/&lt;symbol&gt;.zip; minute/tick/second data lives in dated
/// archives under equity/usa/&lt;resolution&gt;/&lt;symbol&gt;/. No network source is consulted.
/// </summary>
public sealed record LocalDataCheck(bool Verified, string? Reason);

public static class LocalDataCatalog
{
    public const int MaxCoverageDays = 31;

    public static LocalDataCheck Check(RootedPathResolver resolver, string symbol, string resolution,
        string startDate, string endDate)
    {
        var ticker = symbol.ToLowerInvariant();
        var folder = resolution.ToLowerInvariant();
        if (folder is "daily" or "hour")
        {
            var archive = $"equity/usa/{folder}/{ticker}.zip";
            string path;
            try
            {
                path = resolver.Resolve(StudioRootPaths.NameOfData, archive);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException)
            {
                return new LocalDataCheck(false, "Data path rejected.");
            }
            if (!File.Exists(path))
            {
                return new LocalDataCheck(false, $"No local Lean data for '{symbol}' at {resolution} resolution.");
            }
            try
            {
                using var zip = ZipFile.OpenRead(path);
                return zip.Entries.Any(entry => entry.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                    ? new LocalDataCheck(true, null)
                    : new LocalDataCheck(false, "Local archive has no data file.");
            }
            catch (InvalidDataException)
            {
                return new LocalDataCheck(false, "Local data archive is unreadable.");
            }
        }

        if (folder is "minute" or "tick" or "second")
        {
            if (!DateOnly.TryParseExact(startDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var start)
                || !DateOnly.TryParseExact(endDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var end))
            {
                return new LocalDataCheck(false, "Valid dates are required to verify data coverage.");
            }
            var days = end.ToDateTime(TimeOnly.MinValue) - start.ToDateTime(TimeOnly.MinValue);
            if (days.Days > MaxCoverageDays)
            {
                return new LocalDataCheck(false,
                    $"Coverage for more than {MaxCoverageDays} days is not verified by Studio; narrow the range.");
            }
            for (var date = start; date <= end; date = date.AddDays(1))
            {
                var stamp = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                foreach (var kind in new[] { "trade", "quote" })
                {
                    var relative = $"equity/usa/{folder}/{ticker}/{stamp}_{kind}.zip";
                    try
                    {
                        if (File.Exists(resolver.Resolve(StudioRootPaths.NameOfData, relative)))
                        {
                            return new LocalDataCheck(true, null);
                        }
                    }
                    catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException)
                    {
                        return new LocalDataCheck(false, "Data path rejected.");
                    }
                }
            }
            return new LocalDataCheck(false,
                $"No local {resolution} archives for '{symbol}' between {startDate} and {endDate}.");
        }

        return new LocalDataCheck(false, $"Unsupported resolution '{resolution}'.");
    }
}
