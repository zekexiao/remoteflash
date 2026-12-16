using Microsoft.AspNetCore.Http;

namespace Remoteflash.Master.Http;

/// <summary>
/// Live, read-only view of the state the error middleware consults. Reading
/// the account plane per request (instead of snapshotting
/// <see cref="Master.Account"/> at startup) keeps the observable behaviour of
/// the old request-time check even though the property is writable.
/// </summary>
internal sealed class HttpErrorState(Func<bool> accountConfigured)
{
    public bool AccountConfigured => accountConfigured();
}

/// <summary>
/// Maps <see cref="AccountException"/> to the JSON error contract and, on the
/// account endpoints only, an unhandled exception to the existing 500 reply.
/// The path filter keeps static pages, the join page and /v1/meta from turning
/// a framework failure into JSON nobody asked for. Cancellation is never
/// swallowed: an aborted request is not a server error.
/// </summary>
internal sealed class HttpErrorMiddleware(RequestDelegate next, HttpErrorState state)
{
    public async Task InvokeAsync(HttpContext context)
    {
        string path = context.Request.Path.Value ?? "/";
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (AccountException error)
        {
            await HttpResponses.Json(context, new ErrorResponse(error.Code, error.Message), error.Status)
                .ConfigureAwait(false);
        }
        catch (LeaderLostException error)
        {
            // Every write transaction checks rf_leader_lease. Once a standby
            // has taken the deployment lock the former leader must fail closed
            // with a retryable service-unavailable reply, not a generic 500.
            Log.Warn("request rejected by leader fence", ("path", path), ("error", error.Message));
            if (!context.Response.HasStarted)
            {
                await HttpResponses.Json(context, new ErrorResponse("not_leader", "master leadership lost"), 503)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException &&
                                      state.AccountConfigured && AnswersInternalError(path))
        {
            Log.Error("account request failed", ("path", path), ("error", error.Message));
            if (!context.Response.HasStarted)
            {
                await HttpResponses.Json(context, new ErrorResponse("internal", "服务器内部错误"), 500)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The endpoints backed by the account service, plus the health probe. The
    /// list is part of the documented contract; anything else lets the
    /// exception reach the host.
    /// </summary>
    private static bool AnswersInternalError(string path) =>
        path == "/healthz" ||
        (path != "/v1/meta" && path.StartsWith("/v1/", StringComparison.Ordinal)) ||
        path.StartsWith("/admin/v1/", StringComparison.Ordinal);
}
