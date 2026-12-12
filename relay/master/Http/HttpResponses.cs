// The master's HTTP response contract. The JSON and text bodies, their content
// types and the no-store cache policy are shared by the endpoints and the
// middleware so every path emits the same bytes.

using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Remoteflash.Master.Http;

internal static class HttpResponses
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static Task Json<T>(HttpContext context, T value, int status = 200)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(JsonSerializer.Serialize(value, JsonOptions));
    }

    public static Task Text(HttpContext context, int status, string text)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(text);
    }

    public static Task NotFound(HttpContext context)
    {
        context.Response.StatusCode = 404;
        return Task.CompletedTask;
    }

    public static Task Ok(HttpContext context) => Json(context, new OkResponse(true));

    private sealed record OkResponse(bool Ok);
}

internal sealed record ErrorResponse(string Error, string Message);
