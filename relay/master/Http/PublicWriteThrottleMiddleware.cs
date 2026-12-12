using Microsoft.AspNetCore.Http;

namespace Remoteflash.Master.Http;

/// <summary>
/// Answers 429 when this caller used up its window for a public write
/// endpoint. The reply happens before the handler runs, so an unauthenticated
/// flood never reaches password hashing, the account tables or the audit log.
/// GET and HEAD are reads and never limited; a path without a configured limit
/// passes straight through.
/// </summary>
internal sealed class PublicWriteThrottleMiddleware(RequestDelegate next, RequestLimiter limiter,
    PublicWriteLimits limits)
{
    public async Task InvokeAsync(HttpContext context)
    {
        string path = context.Request.Path.Value ?? "/";
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method) ||
            !limits.TryGet(path, out PublicWriteLimit limit))
        {
            await next(context).ConfigureAwait(false);
            return;
        }
        string remote = HttpAudit.RequestHost(context, limits.TrustedProxies);
        TimeSpan wait = limiter.Take(path + "/" + remote, limit.Max, limit.Window, DateTimeOffset.UtcNow);
        if (wait <= TimeSpan.Zero)
        {
            await next(context).ConfigureAwait(false);
            return;
        }
        context.Response.Headers.RetryAfter = HttpAudit.RetryAfterHeader(wait);
        await HttpResponses.Json(context, new ErrorResponse("rate_limited", "尝试过于频繁，请稍后再试"), 429)
            .ConfigureAwait(false);
    }
}
