using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace WLStyle.Studio.Editor;

/// <summary>Reads the bounded JSON body accepted by editor file PUTs.</summary>
public static class EditorRequestBodyReader
{
    public const int MaxRequestBytes = 6_300_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<SaveFileRequest?> ReadSaveRequestAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is > MaxRequestBytes)
        {
            throw new EditorRequestTooLargeException($"Editor PUT bodies are limited to {MaxRequestBytes} bytes.");
        }

        using var body = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (true)
            {
                var remainingPlusOne = MaxRequestBytes - (int)body.Length + 1;
                var read = await request.Body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remainingPlusOne)),
                    cancellationToken);
                if (read == 0)
                {
                    break;
                }

                if (body.Length > MaxRequestBytes - read)
                {
                    throw new EditorRequestTooLargeException(
                        $"Editor PUT bodies are limited to {MaxRequestBytes} bytes.");
                }

                body.Write(buffer, 0, read);
            }

            return JsonSerializer.Deserialize<SaveFileRequest>(body.GetBuffer().AsSpan(0, (int)body.Length), JsonOptions);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
