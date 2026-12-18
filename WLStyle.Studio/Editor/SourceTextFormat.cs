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
    private readonly bool _canEncode;

    private SourceTextFormat(Encoding encoding, byte[] bom, string newline, bool canEncode = true)
    {
        Encoding = encoding;
        Bom = bom;
        Newline = newline;
        _canEncode = canEncode;
    }

    public Encoding Encoding { get; }

    public byte[] Bom { get; }

    public string Newline { get; }

    public static SourceTextFormat Detect(byte[] bytes)
    {
        if (StartsWith(bytes, Utf8Bom))
        {
            return DetectBomEncoding(bytes, Utf8Bom, new UTF8Encoding(false, true), new UTF8Encoding(false));
        }

        if (StartsWith(bytes, Utf16LeBom))
        {
            return DetectBomEncoding(bytes, Utf16LeBom,
                new UnicodeEncoding(false, false, true), new UnicodeEncoding(false, false));
        }

        if (StartsWith(bytes, Utf16BeBom))
        {
            return DetectBomEncoding(bytes, Utf16BeBom,
                new UnicodeEncoding(true, false, true), new UnicodeEncoding(true, false));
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

    private static SourceTextFormat DetectBomEncoding(
        byte[] bytes, byte[] bom, Encoding strictEncoding, Encoding displayEncoding)
    {
        var textOffset = bom.Length;
        var textLength = bytes.Length - textOffset;
        try
        {
            var text = strictEncoding.GetString(bytes, textOffset, textLength);
            return new SourceTextFormat(strictEncoding, bom, DetectNewline(text));
        }
        catch (DecoderFallbackException)
        {
            // Keep displaying the bytes for diagnosis, but never allow a save to
            // replace malformed input with replacement characters.
            var displayText = displayEncoding.GetString(bytes, textOffset, textLength);
            return new SourceTextFormat(displayEncoding, bom, DetectNewline(displayText), canEncode: false);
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
        if (!_canEncode)
        {
            throw UnrepresentableText();
        }

        var text = Newline == "\n" ? lfText : lfText.Replace("\n", Newline);
        byte[] body;
        try
        {
            body = Encoding.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            throw UnrepresentableText();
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

    private static EditorValidationException UnrepresentableText() => new(
        "Text contains characters that cannot be represented by the file's existing encoding.");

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

/// <summary>Decodes stored source bytes to the text the editor API presents (LF-normalized).</summary>
public static class SourceText
{
    public static string Decode(byte[] bytes) => SourceTextFormat.Detect(bytes).Decode(bytes);
}
