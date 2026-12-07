using System.Text;
using QuantConnect.WLStyle.Studio.History;

namespace QuantConnect.WLStyle.Studio.Backtests;

internal static class FailureDiagnosticReader
{
    // Written by ChildProcess immediately before the newline of a record clipped by the per-line
    // bound. It is not valid UTF-8, and the capture normalizes source text through UTF-8, so it is
    // never produced from captured output.
    internal const byte IncompleteRecord = 0xFF;

    internal static string ReadTail(string path, int maxBytes)
    {
        try
        {
            var runDirectory = Path.GetDirectoryName(path)!;
            using Fd results = NativeRunFs.OpenDirectory(Path.GetDirectoryName(runDirectory)!),
                run = NativeRunFs.OpenDirectoryAt(results, Path.GetFileName(runDirectory)),
                file = NativeRunFs.OpenFileAt(run, Path.GetFileName(path));
            var stat = NativeRunFs.Stat(file);
            if (!stat.IsRegular || stat.Size > (ulong)long.MaxValue)
            {
                return null;
            }
            using var stream = NativeRunFs.ReadStream(file);
            var byteCount = (int)Math.Min(stat.Size, (ulong)maxBytes);
            if (byteCount == 0)
            {
                return string.Empty;
            }
            var start = (long)stat.Size - byteCount;
            var previous = -1;
            if (start > 0)
            {
                stream.Seek(start - 1, SeekOrigin.Begin);
                previous = stream.ReadByte();
                stream.Seek(start, SeekOrigin.Begin);
            }
            var buffer = new byte[byteCount];
            var read = 0;
            while (read < buffer.Length)
            {
                var count = stream.Read(buffer, read, buffer.Length - read);
                if (count == 0)
                {
                    break;
                }
                read += count;
            }
            // A short read can stop mid-record; the final fragment is never classified.
            return CompleteRecords(buffer, read, start > 0 && previous != '\n');
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Only wholly captured, newline-terminated records are returned. A record clipped by the
    /// capture writer ends with <see cref="IncompleteRecord"/>, and a final fragment with no
    /// newline is an incomplete source read; both are dropped. When the bounded tail begins
    /// mid-record, the leading fragment is dropped up to its first newline.
    /// </summary>
    private static string CompleteRecords(byte[] buffer, int count, bool discardLeading)
    {
        var text = new StringBuilder();
        var index = 0;
        if (discardLeading)
        {
            while (index < count && buffer[index] != (byte)'\n')
            {
                index++;
            }
            if (index < count)
            {
                index++;
            }
        }
        while (index < count)
        {
            var newline = Array.IndexOf(buffer, (byte)'\n', index, count - index);
            if (newline < 0)
            {
                break;
            }
            var length = newline - index;
            if (length > 0 && buffer[newline - 1] == IncompleteRecord)
            {
                index = newline + 1;
                continue;
            }
            text.Append(Encoding.UTF8.GetString(buffer, index, length));
            text.Append('\n');
            index = newline + 1;
        }
        return text.ToString();
    }
}
