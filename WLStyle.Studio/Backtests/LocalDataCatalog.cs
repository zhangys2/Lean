using System.Globalization;
using System.IO.Compression;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Result of checking one symbol against the real Lean local-data layout. <see cref="DataFound"/>
/// means at least one readable archive or in-range row exists for the request; it does <em>not</em>
/// mean every trading day is covered (Studio has no market calendar of its own).
/// </summary>
public sealed record LocalDataCheck(bool DataFound, string? Reason);

/// <summary>
/// Daily/hour data is one zip at equity/usa/&lt;resolution&gt;/&lt;symbol&gt;.zip whose CSV rows start
/// with yyyyMMdd; minute/second/tick data lives in dated archives
/// equity/usa/&lt;resolution&gt;/&lt;symbol&gt;/yyyyMMdd_trade.zip. No network source is consulted.
/// </summary>
public static class LocalDataCatalog
{
    public const int MaxCoverageDays = 31;
    private const long MaxScannedBytes = 64L * 1024 * 1024;

    public static LocalDataCheck Check(RootedPathResolver resolver, string symbol, string resolution,
        DateOnly start, DateOnly end)
    {
        var ticker = symbol.ToLowerInvariant();
        var folder = resolution.ToLowerInvariant();
        var label = symbol.ToUpperInvariant();
        if (folder is "daily" or "hour")
        {
            if (!TryResolve(resolver, $"equity/usa/{folder}/{ticker}.zip", out var path))
            {
                return new LocalDataCheck(false, $"Data path for '{label}' rejected.");
            }
            if (!File.Exists(path))
            {
                return new LocalDataCheck(false, $"No local Lean {resolution} data for '{label}'.");
            }
            return HasRowsInRange(path, start, end)
                ? new LocalDataCheck(true, null)
                : new LocalDataCheck(false,
                    $"Local {resolution} data for '{label}' is unreadable or has no rows between "
                    + $"{start:yyyy-MM-dd} and {end:yyyy-MM-dd}.");
        }

        if (folder is "minute" or "tick" or "second")
        {
            var days = end.ToDateTime(TimeOnly.MinValue) - start.ToDateTime(TimeOnly.MinValue);
            if (days.Days > MaxCoverageDays)
            {
                return new LocalDataCheck(false,
                    $"Date ranges longer than {MaxCoverageDays} days are not scanned by Studio; narrow the range.");
            }
            var found = false;
            for (var date = start; date <= end; date = date.AddDays(1))
            {
                var stamp = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                foreach (var kind in new[] { "trade", "quote" })
                {
                    if (!TryResolve(resolver, $"equity/usa/{folder}/{ticker}/{stamp}_{kind}.zip", out var archive))
                    {
                        return new LocalDataCheck(false, $"Data path for '{label}' rejected.");
                    }
                    if (!File.Exists(archive))
                    {
                        continue;
                    }
                    if (!HasNonEmptyCsv(archive))
                    {
                        return new LocalDataCheck(false,
                            $"Local {resolution} archive for '{label}' on {date:yyyy-MM-dd} is empty or unreadable.");
                    }
                    found |= kind == "trade";
                }
            }
            return found
                ? new LocalDataCheck(true, null)
                : new LocalDataCheck(false,
                    $"No local {resolution} trade archives for '{label}' between {start:yyyy-MM-dd} and {end:yyyy-MM-dd}.");
        }

        return new LocalDataCheck(false, "Unsupported resolution.");
    }

    private static bool TryResolve(RootedPathResolver resolver, string relative, out string path)
    {
        try
        {
            path = resolver.Resolve(StudioRootPaths.NameOfData, relative);
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException)
        {
            path = string.Empty;
            return false;
        }
    }

    private static bool HasNonEmptyCsv(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || entry.Length == 0)
                {
                    continue;
                }
                using var stream = entry.Open();
                return stream.ReadByte() >= 0;
            }
            return false;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            return false;
        }
    }

    /// <summary>True when some CSV row's leading yyyyMMdd falls inside the requested interval.</summary>
    private static bool HasRowsInRange(string path, DateOnly start, DateOnly end)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            long scanned = 0;
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                using var reader = new StreamReader(entry.Open());
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    scanned += line.Length + 1;
                    if (scanned > MaxScannedBytes)
                    {
                        return false;
                    }
                    if (line.Length >= 8
                        && DateOnly.TryParseExact(line.AsSpan(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var day)
                        && day >= start && day <= end)
                    {
                        return true;
                    }
                }
            }
            return false;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            return false;
        }
    }
}
