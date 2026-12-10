using System.Reflection;
using System.Security.Cryptography;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Configuration;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>Per-test scratch roots and fixture helpers. No state is shared between tests.</summary>
internal static class ResultsTestSupport
{
    public const string Populated = "p4-scorecard";
    public const string Partial = "missing-scorecard";
    public const string Malformed = "truncated-result-run";
    public const string Optimizer = "optimizer-run";
    public const string ChartComplete = "chart-complete";
    public const string ChartTruncated = "chart-truncated";
    public const string ChartMissing = "chart-missing";

    public static string TestsDirectory => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "WLStyle.Studio.Tests"));

    public static string FixturesDirectory => Path.Combine(TestsDirectory, "Fixtures");

    public static string SampleFixturePath => Path.GetFullPath(Path.Combine(
        TestsDirectory, "..", "WLStyle.Studio", "wwwroot", "fixtures", "sample-result-v1.json"));

    public static ScratchRoots NewScratch(params string[] fixtures)
    {
        var parent = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "tmp", "lean-p5", "tests", "a2-" + Guid.NewGuid().ToString("N"));
        var roots = new ScratchRoots(
            parent,
            Path.Combine(parent, "lean"),
            Path.Combine(parent, "strategies"),
            Path.Combine(parent, "data"),
            Path.Combine(parent, "results"),
            parent);
        foreach (var path in new[] { roots.Lean, roots.Strategy, roots.Data, roots.Results, roots.ContentRoot })
        {
            Directory.CreateDirectory(path);
        }
        foreach (var fixture in fixtures)
        {
            Stage(roots.Results, fixture);
        }
        return roots;
    }

    /// <summary>
    /// Sets an internal importer seam by name. Reflection is deliberate: the same test source then
    /// also compiles against the pre-fix production code, where the missing seam makes the test
    /// fail instead of hiding the proof behind a compile error.
    /// </summary>
    public static void SetImporterSeam(object importer, string name, object hook)
    {
        var property = importer.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic);
        if (property == null)
        {
            Assert.Fail($"Required seam '{name}' is absent from this importer build.");
        }
        property.SetValue(importer, hook);
    }

    public static object CallInternalStatic(Type type, string name, Type[] signature, params object[] args)
    {
        var method = type.GetMethod(name,
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, signature, null);
        if (method == null)
        {
            Assert.Fail($"Required internal method '{type.Name}.{name}' is absent from this build.");
        }
        return method.Invoke(null, args);
    }

    /// <summary>A stream that reports a small length but yields its full contents when read.</summary>
    internal sealed class ShortLengthStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _reportedLength;

        public ShortLengthStream(Stream inner, long reportedLength)
        {
            _inner = inner;
            _reportedLength = reportedLength;
        }

        public override long Length => Math.Min(_reportedLength, _inner.Length);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override void Flush()
        {
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    public static Dictionary<string, string> HashTree(string directory)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.GetFiles(directory, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            hashes[Path.GetRelativePath(directory, path).Replace('\\', '/')] =
                Convert.ToHexString(sha.ComputeHash(stream));
        }
        return hashes;
    }

    private static void Stage(string resultsRoot, string fixture)
    {
        var target = Path.Combine(resultsRoot, fixture);
        switch (fixture)
        {
            case Populated:
                CopyDirectory(Path.Combine(FixturesDirectory, "p4-scorecard"), target);
                break;
            case Partial:
                CopyDirectory(Path.Combine(FixturesDirectory, "partial", "missing-scorecard"), target);
                break;
            case Malformed:
                Directory.CreateDirectory(target);
                File.Copy(Path.Combine(FixturesDirectory, "malformed", "truncated-result.json"),
                    Path.Combine(target, "result.json"));
                break;
            case Optimizer:
                CopyDirectory(Path.Combine(FixturesDirectory, "p4-scorecard"), target);
                CopyDirectory(Path.Combine(TestsDirectory, "TestData", "optimizer-run"), target);
                break;
            case "empty-trades":
                CopyDirectory(Path.Combine(FixturesDirectory, "p4-scorecard"), target);
                File.WriteAllText(Path.Combine(target, "storage", "wl-scorecard", "closed-trades.json"), "[]");
                break;
            case "empty-curve":
                CopyDirectory(Path.Combine(FixturesDirectory, "p4-scorecard"), target);
                File.WriteAllText(Path.Combine(target, "storage", "wl-scorecard", "equity-drawdown.json"), "[]");
                break;
            case "no-direction":
                CopyDirectory(Path.Combine(FixturesDirectory, "p4-scorecard"), target);
                WriteClosedTradesWithoutDirection(target);
                break;
            case "excursions":
                // The current producer's row shape: the captured P4 artifact plus T9 excursions.
                CopyDirectory(Path.Combine(FixturesDirectory, "p4-scorecard"), target);
                WriteClosedTradesWithExcursions(target);
                break;
            case "no-trades":
                CopyDirectory(Path.Combine(FixturesDirectory, "p4-scorecard"), target);
                File.Delete(Path.Combine(target, "storage", "wl-scorecard", "closed-trades.json"));
                break;
            case ChartComplete:
                CopyDirectory(Path.Combine(FixturesDirectory, "p4-scorecard"), target);
                Directory.CreateDirectory(Path.Combine(target, "storage", "wl-studio-chart"));
                File.Copy(
                    Path.Combine(FixturesDirectory, "charts", "complete", "SPY_R735QTJ8XC9X.json"),
                    Path.Combine(target, "storage", "wl-studio-chart", "SPY_R735QTJ8XC9X.json"),
                    overwrite: true);
                break;
            case ChartTruncated:
                CopyDirectory(Path.Combine(FixturesDirectory, "p4-scorecard"), target);
                Directory.CreateDirectory(Path.Combine(target, "storage", "wl-studio-chart"));
                File.Copy(
                    Path.Combine(FixturesDirectory, "charts", "truncated", "SPY_R735QTJ8XC9X.json"),
                    Path.Combine(target, "storage", "wl-studio-chart", "SPY_R735QTJ8XC9X.json"),
                    overwrite: true);
                break;
            case ChartMissing:
                // Scorecard run with no wl-studio-chart folder.
                CopyDirectory(Path.Combine(FixturesDirectory, "p4-scorecard"), target);
                break;
            default:
                throw new ArgumentException($"Unknown fixture '{fixture}'.", nameof(fixture));
        }
    }

    private static void WriteClosedTradesWithoutDirection(string runDirectory)
    {
        var path = Path.Combine(runDirectory, "storage", "wl-scorecard", "closed-trades.json");
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var rows = document.RootElement.EnumerateArray().Select(row =>
        {
            var copy = new Dictionary<string, object>();
            foreach (var property in row.EnumerateObject())
            {
                if (!property.Name.Equals("Direction", StringComparison.OrdinalIgnoreCase))
                {
                    copy[property.Name] = property.Value.Clone();
                }
            }
            return copy;
        }).ToArray();
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(rows));
    }

    /// <summary>Rewrites the captured trade row with the T9 excursion fields the producer now emits.</summary>
    private static void WriteClosedTradesWithExcursions(string runDirectory)
    {
        var path = Path.Combine(runDirectory, "storage", "wl-scorecard", "closed-trades.json");
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var rows = document.RootElement.EnumerateArray().Select(row =>
        {
            var copy = new Dictionary<string, object>();
            foreach (var property in row.EnumerateObject())
            {
                copy[property.Name] = property.Value.Clone();
            }
            copy["Mae"] = -1.4409m;
            copy["Mfe"] = 0.7240m;
            copy["MaePercent"] = -0.9954m;
            copy["MfePercent"] = 0.5001m;
            return copy;
        }).ToArray();
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(rows));
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        }
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.TopDirectoryOnly))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}

internal sealed record ScratchRoots(
    string Parent,
    string Lean,
    string Strategy,
    string Data,
    string Results,
    string ContentRoot)
{
    public StudioRootPaths Paths => new(Lean, Strategy, Data, Results);
}
