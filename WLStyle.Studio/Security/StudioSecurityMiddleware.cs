using System.Text.Json;

namespace QuantConnect.WLStyle.Studio.Security;

/// <summary>
/// Origin restriction, CSRF and the opt-in single-user session gate. The credential is read only
/// from a login request body and is never logged or placed in browser storage.
/// </summary>
public sealed class StudioSecurityMiddleware
{
    public const string CsrfCookie = "studio-csrf";
    public const string SessionCookie = "studio-session";
    public const string CsrfHeader = "X-CSRF-Token";

    private readonly RequestDelegate _next;
    private readonly Configuration.StudioOptions _options;
    private readonly RemoteCredentialStore _credentials;
    private readonly IReadOnlyList<string> _allowedOrigins;
    private readonly ILogger<StudioSecurityMiddleware> _logger;

    public StudioSecurityMiddleware(
        RequestDelegate next,
        Configuration.StudioOptions options,
        RemoteCredentialStore credentials,
        ILogger<StudioSecurityMiddleware> logger)
    {
        _next = next;
        _options = options;
        _credentials = credentials;
        _logger = logger;
        _allowedOrigins = options.AllowedOrigins.Length == 0
            ? StudioBinding.DefaultOrigins(options.Port)
            : options.AllowedOrigins;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (HttpMethods.IsGet(context.Request.Method))
        {
            EnsureCsrfCookie(context);
        }

        if (path == "/api/auth/login" && HttpMethods.IsPost(context.Request.Method))
        {
            await HandleLoginAsync(context);
            return;
        }

        if (_options.RemoteAccessEnabled && path.StartsWith("/api/", StringComparison.Ordinal)
            && path != "/api/health")
        {
            if (!_credentials.ValidateSession(context.Request.Cookies[SessionCookie]))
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

        _logger.LogInformation("Studio request {Method} {Path}", context.Request.Method, path);
        await _next(context);
    }

    private async Task HandleLoginAsync(HttpContext context)
    {
        var origin = context.Request.Headers["Origin"].ToString();
        _logger.LogInformation("Studio login attempt from allowed origin: {Origin}", origin);

        if (!IsOriginAllowed(context) || !IsCsrfValid(context))
        {
            await Results.Json(new { error = "origin or CSRF check failed" }, statusCode: 403)
                .ExecuteAsync(context);
            return;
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
            _logger.LogWarning("Studio login rejected");
            await Results.Json(new { error = "invalid credential" }, statusCode: 401).ExecuteAsync(context);
            return;
        }

        var session = _credentials.IssueSession();
        context.Response.Cookies.Append(SessionCookie, session, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = false,
            IsEssential = true,
            Path = "/"
        });
        _logger.LogInformation("Studio login accepted");
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private void EnsureCsrfCookie(HttpContext context)
    {
        if (context.Request.Cookies.ContainsKey(CsrfCookie))
        {
            return;
        }

        context.Response.Cookies.Append(CsrfCookie, _credentials.NewCsrfToken(), new CookieOptions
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
        return !string.IsNullOrEmpty(cookie)
            && string.Equals(cookie, header, StringComparison.Ordinal);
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
