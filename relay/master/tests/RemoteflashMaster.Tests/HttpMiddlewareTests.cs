using System.Collections;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Remoteflash.Master.Http;
using Xunit;

namespace Remoteflash.Master.Tests;

/// <summary>
/// The cross-cutting HTTP contract: security headers, the public write
/// throttle and the account error mapping. The pipeline is built through the
/// same registration extension the listeners use, so these tests also pin the
/// middleware order. tests/admin_e2e.py contributes the real-listener
/// assertions for headers, status precedence and JSON/text bodies;
/// tests/enterprise_admission_e2e.py covers the two-listener separation.
/// </summary>
public sealed class HttpMiddlewareTests
{
    private const string ContentSecurityPolicy =
        "default-src 'self'; style-src 'self'; script-src 'self'; img-src 'self' data:; " +
        "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";

    private static DefaultHttpContext Context(string method, string path, string remote = "198.51.100.7")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        context.Response.Body = new MemoryStream();
        return context;
    }

    /// <summary>
    /// Builds the production pipeline through its shared registration so the
    /// tests exercise the real middleware order and DI activation.
    /// </summary>
    private static RequestDelegate Pipeline(RequestLimiter limiter, PublicWriteLimits limits,
        Func<bool> accountConfigured, RequestDelegate terminal)
    {
        var services = new ServiceCollection();
        services.AddSingleton(limiter);
        services.AddSingleton(limits);
        services.AddSingleton(new HttpErrorState(accountConfigured));
        var app = new ApplicationBuilder(services.BuildServiceProvider());
        app.UseMasterHttpContract();
        app.Run(terminal);
        return app.Build();
    }

    private static PublicWriteLimits Limits(params (string Path, int Max)[] entries) =>
        new([], entries.ToDictionary(entry => entry.Path,
            entry => new PublicWriteLimit(entry.Max, TimeSpan.FromMinutes(1)), StringComparer.Ordinal));

    private static void AssertSecurityHeaders(HttpContext context)
    {
        Assert.Equal("nosniff", context.Response.Headers["X-Content-Type-Options"]);
        Assert.Equal("DENY", context.Response.Headers["X-Frame-Options"]);
        Assert.Equal("no-referrer", context.Response.Headers["Referrer-Policy"]);
        Assert.Equal(ContentSecurityPolicy, context.Response.Headers["Content-Security-Policy"]);
    }

    private static async Task<JsonElement> ReadJson(DefaultHttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        using JsonDocument document = JsonDocument.Parse(await reader.ReadToEndAsync());
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task EveryReplyCarriesTheSecurityHeaders()
    {
        DefaultHttpContext context = Context("GET", "/admin.css");
        await Pipeline(new RequestLimiter(), Limits(), () => false, _ => Task.CompletedTask)(context);

        AssertSecurityHeaders(context);
    }

    [Fact]
    public async Task NotFoundCarriesTheSecurityHeaders()
    {
        DefaultHttpContext context = Context("GET", "/unknown");
        await Pipeline(new RequestLimiter(), Limits(), () => true, c =>
        {
            c.Response.StatusCode = 404;
            return Task.CompletedTask;
        })(context);

        Assert.Equal(404, context.Response.StatusCode);
        AssertSecurityHeaders(context);
    }

    [Fact]
    public async Task AccountExceptionUsesTheJsonErrorContract()
    {
        DefaultHttpContext context = Context("POST", "/v1/join/claim");
        await Pipeline(new RequestLimiter(), Limits(), () => true,
            _ => throw new AccountException(403, "forbidden", "管理员密钥无效"))(context);

        Assert.Equal(403, context.Response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", context.Response.ContentType);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
        AssertSecurityHeaders(context);
        JsonElement body = await ReadJson(context);
        Assert.Equal("forbidden", body.GetProperty("error").GetString());
        Assert.Equal("管理员密钥无效", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ThrottledPublicWriteDoesNotReachTheHandler()
    {
        int calls = 0;
        RequestDelegate handler = _ =>
        {
            calls++;
            return Task.CompletedTask;
        };
        RequestDelegate pipeline = Pipeline(new RequestLimiter(), Limits(("/v1/join/claim", 1)), () => true, handler);

        await pipeline(Context("POST", "/v1/join/claim"));
        Assert.Equal(1, calls);

        DefaultHttpContext blocked = Context("POST", "/v1/join/claim");
        await pipeline(blocked);
        Assert.Equal(1, calls);
        Assert.Equal(429, blocked.Response.StatusCode);
        Assert.Equal("no-store", blocked.Response.Headers.CacheControl);
        AssertSecurityHeaders(blocked);
        Assert.True(int.TryParse(blocked.Response.Headers.RetryAfter.ToString(), out int retryAfter));
        Assert.True(retryAfter >= 1, retryAfter.ToString());
        JsonElement body = await ReadJson(blocked);
        Assert.Equal("rate_limited", body.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("GET", "/v1/join")]
    [InlineData("HEAD", "/v1/join")]
    [InlineData("POST", "/v1/meta")]
    public async Task ReadsAndUnconfiguredPathsAreNotThrottled(string method, string path)
    {
        int calls = 0;
        RequestDelegate pipeline = Pipeline(new RequestLimiter(), Limits(("/v1/join", 1)), () => true, _ =>
        {
            calls++;
            return Task.CompletedTask;
        });
        for (int i = 0; i < 5; i++)
        {
            await pipeline(Context(method, path));
        }
        Assert.Equal(5, calls);
    }

    [Fact]
    public async Task BothListenersShareThePublicWriteBucket()
    {
        // Two pipelines stand in for the public and private listeners: both
        // resolve the same RequestLimiter instance, like Master.Requests.
        var limiter = new RequestLimiter();
        PublicWriteLimits limits = Limits(("/v1/join", 1));
        RequestDelegate customer = Pipeline(limiter, limits, () => true, _ => Task.CompletedTask);
        RequestDelegate console = Pipeline(limiter, limits, () => true, _ => Task.CompletedTask);

        await customer(Context("POST", "/v1/join"));
        DefaultHttpContext second = Context("POST", "/v1/join");
        await console(second);

        Assert.Equal(429, second.Response.StatusCode);
    }

    [Fact]
    public async Task ThrottleFailureIsMappedByTheOuterErrorMiddleware()
    {
        // The error middleware must be outside the throttle: an account error
        // raised while deciding the limit becomes the same JSON reply.
        DefaultHttpContext context = Context("POST", "/v1/join/claim");
        var limits = new PublicWriteLimits([], new ThrowingLimits(new AccountException(403, "forbidden",
            "管理员密钥无效")));
        await Pipeline(new RequestLimiter(), limits, () => true, _ => Task.CompletedTask)(context);

        Assert.Equal(403, context.Response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", context.Response.ContentType);
        AssertSecurityHeaders(context);
        JsonElement body = await ReadJson(context);
        Assert.Equal("forbidden", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ThrottleFailureOutsideAccountPathsReachesTheHost()
    {
        DefaultHttpContext context = Context("POST", "/admin.css");
        var limits = new PublicWriteLimits([], new ThrowingLimits(new InvalidOperationException("boom")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Pipeline(new RequestLimiter(), limits, () => true, _ => Task.CompletedTask)(context));

        AssertSecurityHeaders(context);
    }

    [Theory]
    [InlineData("/healthz")]
    [InlineData("/v1/devices")]
    [InlineData("/admin/v1/orgs")]
    public async Task UnhandledExceptionBecomesTheInternalJsonReplyOnAccountPaths(string path)
    {
        DefaultHttpContext context = Context("GET", path);
        await Pipeline(new RequestLimiter(), Limits(), () => true,
            _ => throw new InvalidOperationException("boom"))(context);

        Assert.Equal(500, context.Response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", context.Response.ContentType);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
        AssertSecurityHeaders(context);
        JsonElement body = await ReadJson(context);
        Assert.Equal("internal", body.GetProperty("error").GetString());
        Assert.Equal("服务器内部错误", body.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/join")]
    [InlineData("/v1/meta")]
    [InlineData("/admin.css")]
    public async Task UnhandledExceptionReachesTheHostOutsideTheAccountPaths(string path)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Pipeline(new RequestLimiter(), Limits(), () => true,
                _ => throw new InvalidOperationException("boom"))(Context("GET", path)));
    }

    [Fact]
    public async Task UnhandledExceptionReachesTheHostWithoutTheAccountPlane()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Pipeline(new RequestLimiter(), Limits(), () => false,
                _ => throw new InvalidOperationException("boom"))(Context("GET", "/v1/devices")));
    }

    [Fact]
    public async Task OperationCanceledIsNotTurnedIntoAnInternalError()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Pipeline(new RequestLimiter(), Limits(), () => true,
                _ => throw new OperationCanceledException())(Context("GET", "/v1/devices")));
    }

    [Fact]
    public async Task StartedResponseIsNotRewrittenAsAnInternalError()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/v1/devices";
        context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.7");
        context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        context.Response.Body = new MemoryStream();
        Assert.True(context.Response.HasStarted);

        await Pipeline(new RequestLimiter(), Limits(), () => true,
            _ => throw new InvalidOperationException("boom"))(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(0, ((MemoryStream)context.Response.Body).Length);
        AssertSecurityHeaders(context);
    }

    [Fact]
    public void DefaultLimitsCoverTheDocumentedPublicWrites()
    {
        var limits = new PublicWriteLimits([]);

        PublicWriteLimit Get(string path)
        {
            Assert.True(limits.TryGet(path, out PublicWriteLimit limit), path);
            return limit;
        }

        Assert.Equal(new PublicWriteLimit(120, TimeSpan.FromMinutes(1)), Get("/v1/signin"));
        Assert.Equal(new PublicWriteLimit(120, TimeSpan.FromMinutes(1)), Get("/v1/signin/start"));
        Assert.Equal(new PublicWriteLimit(120, TimeSpan.FromMinutes(1)), Get("/v1/signin/poll"));
        Assert.Equal(new PublicWriteLimit(120, TimeSpan.FromMinutes(1)), Get("/v1/join"));
        Assert.Equal(new PublicWriteLimit(60, TimeSpan.FromMinutes(1)), Get("/v1/join/claim"));
        Assert.Equal(new PublicWriteLimit(600, TimeSpan.FromMinutes(1)), Get("/v1/devices/refresh"));
        Assert.Equal(new PublicWriteLimit(600, TimeSpan.FromMinutes(1)), Get("/v1/device/policy"));
        Assert.False(limits.TryGet("/v1/devices", out _));
        Assert.False(limits.TryGet("/v1/meta", out _));
    }

    /// <summary>A limit table whose lookup throws, standing in for a throttling failure.</summary>
    private sealed class ThrowingLimits(Exception error) : IReadOnlyDictionary<string, PublicWriteLimit>
    {
        public int Count => 0;
        public IEnumerable<string> Keys => [];
        public IEnumerable<PublicWriteLimit> Values => [];
        public PublicWriteLimit this[string key] => throw error;
        public bool ContainsKey(string key) => false;
        public bool TryGetValue(string key, out PublicWriteLimit value) => throw error;

        public IEnumerator<KeyValuePair<string, PublicWriteLimit>> GetEnumerator() =>
            Enumerable.Empty<KeyValuePair<string, PublicWriteLimit>>().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    /// Reports that the response already started. DefaultHttpContext has no
    /// server, so the feature is the only way to exercise the guard.
    /// </summary>
    private sealed class StartedResponseFeature : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }
}
