using Microsoft.AspNetCore.Http;

namespace Remoteflash.Master.Http;

/// <summary>
/// Applies the browser hardening headers to every reply on both listeners,
/// including 404, throttled and error responses. The values are part of the
/// HTTP contract (tests/admin_e2e.py checks them over a real listener): the
/// console is served from the same origin as its API, so inline script and
/// framing stay disallowed.
/// </summary>
internal sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        IHeaderDictionary headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Content-Security-Policy"] =
            "default-src 'self'; style-src 'self'; script-src 'self'; img-src 'self' data:; " +
            "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        return next(context);
    }
}
