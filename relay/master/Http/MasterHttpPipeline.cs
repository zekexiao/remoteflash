using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Remoteflash.Master.Http;

/// <summary>
/// The cross-cutting HTTP pipeline both listeners share. The order is part of
/// the contract: the security headers cover every reply, account failures are
/// mapped to their JSON bodies before the public write throttle can answer, and
/// the throttle runs before any endpoint handler.
/// </summary>
internal static class MasterHttpPipeline
{
    public static void UseMasterHttpContract(this IApplicationBuilder app)
    {
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseMiddleware<HttpErrorMiddleware>();
        app.UseMiddleware<PublicWriteThrottleMiddleware>();
    }
}
