using System.Text;
using QuantConnect.WLStyle.Studio.History;

namespace QuantConnect.WLStyle.Studio.Backtests;

internal static class FailureDiagnosticReader
{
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
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            if (start > 0 && previous != '\n')
            {
                var newline = text.IndexOf('\n');
                return newline < 0 ? string.Empty : text[(newline + 1)..];
            }
            return text;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
