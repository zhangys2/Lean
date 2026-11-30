using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace WLStyle.Studio.Editor;

/// <summary>Reads bounded JSON bodies accepted by the editor endpoints.</summary>
public static class EditorRequestBodyReader
{
    public const int MaxRequestBytes = 6_300_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<SaveFileRequest?> ReadSaveRequestAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        using var body = await ReadBoundedBodyAsync(request, "Editor PUT", cancellationToken);
        return JsonSerializer.Deserialize<SaveFileRequest>(body.GetBuffer().AsSpan(0, (int)body.Length), JsonOptions);
    }

    public static async Task<CompileRequestDto?> ReadCompileRequestAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        using var body = await ReadBoundedBodyAsync(request, "Editor compile", cancellationToken);
        if (body.Length == 0)
        {
            return null;
        }

        return JsonSerializer.Deserialize<CompileRequestDto>(body.GetBuffer().AsSpan(0, (int)body.Length), JsonOptions);
    }

    private static async Task<MemoryStream> ReadBoundedBodyAsync(
        HttpRequest request, string operation, CancellationToken cancellationToken)
    {
        if (request.ContentLength is > MaxRequestBytes)
        {
            throw new EditorRequestTooLargeException(
                $"{operation} bodies are limited to {MaxRequestBytes} bytes.");
        }

        var body = new MemoryStream();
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
                    return body;
                }

                if (body.Length > MaxRequestBytes - read)
                {
                    throw new EditorRequestTooLargeException(
                        $"{operation} bodies are limited to {MaxRequestBytes} bytes.");
                }

                body.Write(buffer, 0, read);
            }
        }
        catch
        {
            body.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
