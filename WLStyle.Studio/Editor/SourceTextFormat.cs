using System.Text;

namespace WLStyle.Studio.Editor;

/// <summary>
/// Encoding and newline style detected from the bytes currently on disk. The API
/// exposes text normalized to LF, and writes it back with the original encoding,
/// BOM and detected newline sequence.
/// </summary>
internal sealed class SourceTextFormat
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf16LeBom = [0xFF, 0xFE];
    private static readonly byte[] Utf16BeBom = [0xFE, 0xFF];

    private SourceTextFormat(Encoding encoding, byte[] bom, string newline)
    {
        Encoding = encoding;
        Bom = bom;
        Newline = newline;
    }

    public Encoding Encoding { get; }

    public byte[] Bom { get; }

    public string Newline { get; }

    public static SourceTextFormat Detect(byte[] bytes)
    {
        if (StartsWith(bytes, Utf8Bom))
        {
            var text = new UTF8Encoding(false).GetString(bytes, Utf8Bom.Length, bytes.Length - Utf8Bom.Length);
            return new SourceTextFormat(new UTF8Encoding(false), Utf8Bom, DetectNewline(text));
        }

        if (StartsWith(bytes, Utf16LeBom))
        {
            var text = new UnicodeEncoding(false, false).GetString(bytes, Utf16LeBom.Length, bytes.Length - Utf16LeBom.Length);
            return new SourceTextFormat(new UnicodeEncoding(false, false), Utf16LeBom, DetectNewline(text));
        }

        if (StartsWith(bytes, Utf16BeBom))
        {
            var text = new UnicodeEncoding(true, false).GetString(bytes, Utf16BeBom.Length, bytes.Length - Utf16BeBom.Length);
            return new SourceTextFormat(new UnicodeEncoding(true, false), Utf16BeBom, DetectNewline(text));
        }

        try
        {
            var strictUtf8 = new UTF8Encoding(false, true);
            var text = strictUtf8.GetString(bytes);
            return new SourceTextFormat(strictUtf8, [], DetectNewline(text));
        }
        catch (DecoderFallbackException)
        {
            // Latin-1 maps every byte to the same code point. Use an encoder that
            // rejects characters outside that range instead of replacing them.
            var latin1 = Encoding.GetEncoding(28591,
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            var text = latin1.GetString(bytes);
            return new SourceTextFormat(latin1, [], DetectNewline(text));
        }
    }

    public static SourceTextFormat Default() => new(new UTF8Encoding(false), [], "\n");

    public string Decode(byte[] bytes)
    {
        var offset = Bom.Length;
        var text = Encoding.GetString(bytes, offset, Math.Max(0, bytes.Length - offset));
        return NormalizeToLf(text);
    }

    public byte[] Encode(string lfText)
    {
        var text = Newline == "\n" ? lfText : lfText.Replace("\n", Newline);
        byte[] body;
        try
        {
            body = Encoding.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            throw new EditorValidationException(
                "Text contains characters that cannot be represented by the file's existing encoding.");
        }

        if (Bom.Length == 0)
        {
            return body;
        }

        var result = new byte[Bom.Length + body.Length];
        Bom.CopyTo(result, 0);
        body.CopyTo(result, Bom.Length);
        return result;
    }

    public static string NormalizeToLf(string text) =>
        text.Replace("\r\n", "\n").Replace("\r", "\n");

    private static string DetectNewline(string text)
    {
        var crlf = text.IndexOf("\r\n", StringComparison.Ordinal);
        if (crlf >= 0)
        {
            return "\r\n";
        }

        return text.IndexOf('\r') >= 0 ? "\r" : "\n";
    }

    private static bool StartsWith(byte[] bytes, byte[] prefix)
    {
        if (bytes.Length < prefix.Length)
        {
            return false;
        }

        for (var i = 0; i < prefix.Length; i++)
        {
            if (bytes[i] != prefix[i])
            {
                return false;
            }
        }

        return true;
    }
}
