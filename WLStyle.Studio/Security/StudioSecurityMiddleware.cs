using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace QuantConnect.WLStyle.Studio.Security;

/// <summary>
/// Origin restriction, CSRF and the opt-in single-user session gate. The credential is read only
/// from a small login body after the origin/CSRF checks, and is never logged or stored in a browser.
/// </summary>
public sealed class StudioSecurityMiddleware
{
    public const string CsrfCookie = "studio-csrf";
    public const string SessionCookie = "studio-session";
    public const string CsrfHeader = "X-CSRF-Token";
    private const int MaxLoginBodyBytes = 1024;
    private const int MaxFailedLogins = 5;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(1);

    private readonly RequestDelegate _next;
    private readonly Configuration.StudioOptions _options;
    private readonly RemoteCredentialStore _credentials;
    private readonly IReadOnlyList<string> _allowedOrigins;
    private readonly ILogger<StudioSecurityMiddleware> _logger;
    private readonly object _failureGate = new();
    private int _failedLogins;
    private DateTime _failureWindowStart = DateTime.UtcNow;

    public StudioSecurityMiddleware(
        RequestDelegate next,
        Configuration.StudioOptions options,
        Configuration.StudioBindInfo bind,
        ILogger<StudioSecurityMiddleware> logger,
        IServiceProvider services)
    {
        _next = next;
        _options = options;
        _credentials = services.GetService<RemoteCredentialStore>();
        _logger = logger;
        _allowedOrigins = options.AllowedOrigins.Length == 0
            ? StudioBinding.DefaultOrigins(bind.Address, bind.Port, options.RemoteAccessEnabled)
            : options.AllowedOrigins;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? string.Empty;
        if (IsRejectedRawTarget(rawTarget) || IsRejectedDecodedPath(context.Request.Path.Value))
        {
            await Results.Json(new { error = "invalid request path" }, statusCode: 400)
                .ExecuteAsync(context);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var isApi = context.Request.Path.StartsWithSegments(
            new PathString("/api"), StringComparison.OrdinalIgnoreCase);
        var isHealth = HttpMethods.IsGet(context.Request.Method)
            && string.Equals(path, "/api/health", StringComparison.OrdinalIgnoreCase);
        var isLogin = HttpMethods.IsPost(context.Request.Method)
            && string.Equals(path, "/api/auth/login", StringComparison.OrdinalIgnoreCase);

        if (HttpMethods.IsGet(context.Request.Method))
        {
            EnsureCsrfCookie(context);
        }

        if (isLogin)
        {
            await HandleLoginAsync(context);
            return;
        }

        if (_options.RemoteAccessEnabled && isApi && !isHealth)
        {
            if (_credentials == null || !_credentials.ValidateSession(context.Request.Cookies[SessionCookie]))
            {
                await Results.Json(new { error = "authentication required" }, statusCode: 401)
                    .ExecuteAsync(context);
                return;
            }
        }

        if (IsMutating(context.Request.Method) && !IsOriginAllowed(context))
        {
            await Results.Json(new { error = "origin not allowed" }, statusCode: 403).ExecuteAsync(context);
            return;
        }
        if (IsMutating(context.Request.Method) && !IsCsrfValid(context))
        {
            await Results.Json(new { error = "invalid CSRF token" }, statusCode: 403).ExecuteAsync(context);
            return;
        }

        await _next(context);
    }

    private async Task HandleLoginAsync(HttpContext context)
    {
        if (_credentials == null || !IsOriginAllowed(context) || !IsCsrfValid(context))
        {
            // No untrusted header text is logged.
            _logger.LogInformation("Studio login rejected before credential check");
            await Results.Json(new { error = "origin or CSRF check failed" }, statusCode: 403)
                .ExecuteAsync(context);
            return;
        }

        if (!TryBeginLoginAttempt())
        {
            _logger.LogInformation("Studio login throttled");
            await Results.Json(new { error = "too many failed logins" }, statusCode: 429)
                .ExecuteAsync(context);
            return;
        }

        if (context.Request.ContentLength > MaxLoginBodyBytes)
        {
            await Results.Json(new { error = "login body too large" }, statusCode: 413)
                .ExecuteAsync(context);
            return;
        }
        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit != null && !limit.IsReadOnly)
        {
            limit.MaxRequestBodySize = MaxLoginBodyBytes;
        }

        string offered;
        try
        {
            var request = await JsonSerializer.DeserializeAsync<LoginRequest>(
                context.Request.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            offered = request?.Credential ?? string.Empty;
        }
        catch (JsonException)
        {
            await Results.Json(new { error = "invalid login body" }, statusCode: 400).ExecuteAsync(context);
            return;
        }

        if (!_credentials.Verify(offered))
        {
            // Log the outcome only, never the supplied credential.
            _logger.LogInformation("Studio login rejected");
            await Results.Json(new { error = "invalid credential" }, statusCode: 401).ExecuteAsync(context);
            return;
        }

        ResetFailures();
        var session = _credentials.IssueSession();
        context.Response.Cookies.Append(SessionCookie, session, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = false,
            IsEssential = true,
            Path = "/"
        });
        RotateCsrf(context);
        _logger.LogInformation("Studio login accepted");
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>Reserves one login attempt under the lock before the body is read.</summary>
    private bool TryBeginLoginAttempt()
    {
        lock (_failureGate)
        {
            if (DateTime.UtcNow - _failureWindowStart > FailureWindow)
            {
                _failureWindowStart = DateTime.UtcNow;
                _failedLogins = 0;
            }
            if (_failedLogins >= MaxFailedLogins)
            {
                return false;
            }
            _failedLogins++;
            return true;
        }
    }

    /// <summary>
    /// The wire target still has its query delimiter; only unreserved escapes are decoded so an
    /// encoded dot segment cannot be normalized away by Kestrel before this check runs.
    /// </summary>
    private static bool IsRejectedRawTarget(string target)
    {
        return !string.IsNullOrEmpty(target)
            && IsRejectedPath(target.Split('?', 2)[0], decodeUnreserved: true);
    }

    /// <summary>A decoded question mark is path data here, not a query separator.</summary>
    private static bool IsRejectedDecodedPath(string path)
    {
        return !string.IsNullOrEmpty(path) && IsRejectedPath(path, decodeUnreserved: false);
    }

    private static bool IsRejectedPath(string path, bool decodeUnreserved)
    {
        if (path.Contains("//", StringComparison.Ordinal)
            || path.Contains('\\')
            || path.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%5c", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var candidate = decodeUnreserved ? DecodeUnreserved(path) : path;
        return candidate.Split('/').Any(segment => segment is "." or "..");
    }

    private static string DecodeUnreserved(string path)
    {
        var decoded = new StringBuilder(path.Length);
        for (var index = 0; index < path.Length; index++)
        {
            if (path[index] == '%' && index + 2 < path.Length
                && TryHexDigit(path[index + 1], out var high)
                && TryHexDigit(path[index + 2], out var low))
            {
                var value = (char)((high << 4) | low);
                if (IsUnreserved(value))
                {
                    decoded.Append(value);
                    index += 2;
                    continue;
                }
            }
            decoded.Append(path[index]);
        }
        return decoded.ToString();
    }

    private static bool TryHexDigit(char character, out int value)
    {
        if (character is >= '0' and <= '9')
        {
            value = character - '0';
            return true;
        }
        if (character is >= 'a' and <= 'f')
        {
            value = character - 'a' + 10;
            return true;
        }
        if (character is >= 'A' and <= 'F')
        {
            value = character - 'A' + 10;
            return true;
        }
        value = 0;
        return false;
    }

    private static bool IsUnreserved(char character) =>
        character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'
            or '-' or '.' or '_' or '~';

    private void ResetFailures()
    {
        lock (_failureGate)
        {
            _failedLogins = 0;
            _failureWindowStart = DateTime.UtcNow;
        }
    }

    private void EnsureCsrfCookie(HttpContext context)
    {
        if (context.Request.Cookies.ContainsKey(CsrfCookie))
        {
            return;
        }
        RotateCsrf(context);
    }

    private void RotateCsrf(HttpContext context)
    {
        var token = _credentials?.NewCsrfToken() ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        context.Response.Cookies.Append(CsrfCookie, token, new CookieOptions
        {
            HttpOnly = false,
            SameSite = SameSiteMode.Strict,
            Secure = false,
            IsEssential = true,
            Path = "/"
        });
    }

    private bool IsOriginAllowed(HttpContext context)
    {
        var origin = context.Request.Headers["Origin"].ToString().Trim().TrimEnd('/');
        return !string.IsNullOrEmpty(origin)
            && _allowedOrigins.Any(allowed => string.Equals(
                allowed.Trim().TrimEnd('/'), origin, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsCsrfValid(HttpContext context)
    {
        var cookie = context.Request.Cookies[CsrfCookie];
        var header = context.Request.Headers[CsrfHeader].ToString();
        return !string.IsNullOrEmpty(cookie) && string.Equals(cookie, header, StringComparison.Ordinal);
    }

    private static bool IsMutating(string method)
    {
        return !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method);
    }

    private sealed class LoginRequest
    {
        public string Credential { get; set; } = string.Empty;
    }
}

public static class StudioSecurityMiddlewareExtensions
{
    public static IApplicationBuilder UseStudioSecurity(this IApplicationBuilder app)
    {
        return app.UseMiddleware<StudioSecurityMiddleware>();
    }
}
