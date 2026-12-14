using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RemoteFlash.App.Services;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class AccountClientTests
{
    [Fact]
    public void DeviceCertificateRequiresV2AndTheExactSignedPayloadLength()
    {
        var cert = new byte[74 + 64];
        cert[0] = 1;
        Assert.False(AccountApi.IsDeviceCertificate(cert));
        cert[0] = 2;
        Assert.True(AccountApi.IsDeviceCertificate(cert));
        Assert.False(AccountApi.IsDeviceCertificate(cert[..^1]));
        Assert.False(AccountApi.IsDeviceCertificate([.. cert, 0, 0]));
    }

    [Fact]
    public async Task DevicePolicyCarriesEffectivePlanAndUsage()
    {
        var (response, _) = await ExchangeAsync((api, url, ct) => api.DevicePolicyAsync(url, "123456789", "token", new byte[32], ct),
            "/v1/device/policy", """
            {"allow_control":true,"resourcePolicy":{"planId":"studio","name":"Studio","revision":7,"expiresAt":null,
            "limits":{"control":false,"maxDevices":null,"lanFps":120},"sources":{"lanFps":"custom-source"}},
            "usage":{"sessions":[{}],"usage":[],"deliveries":[{"status":0,"sent":1700000000,"acknowledged":1700000001}]}}
            """);
        var details = PlanDetails.Read(response.ResourcePolicy, response.Usage);
        Assert.NotNull(details);
        Assert.Equal("Studio", details.Name);
        Assert.False(details.Control);
        Assert.Contains("120", details.Benefits);
        Assert.Contains("Custom-source", details.Benefits);
        Assert.Contains($"{Strings.PlanFieldSessions}  1", details.Usage);
        var acknowledged = DateTimeOffset.FromUnixTimeSeconds(1700000001).LocalDateTime.ToString("g", AppLocalization.Culture);
        Assert.Contains($"{Strings.PlanFieldDeliveries}  {Strings.PlanApplied} · {acknowledged}", details.Usage);
        Assert.DoesNotContain("123456789", details.Usage);
    }

    private const string IssuerKey =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task CapabilitiesCarryTheEnterpriseDeploymentIdentity()
    {
        var (capabilities, _) = await ExchangeAsync((api, url, ct) => api.MetaAsync(url, ct), "/v1/meta",
            $$"""{"mode":"enterprise","deployment_id":"deployment","account_required":true,"issuer_key":"{{IssuerKey}}","oidc":true,"relay":"relay.example:47810","account_origin":"https://accounts.example"}""");
        Assert.Equal(new MasterCapabilities("enterprise", "deployment", true, IssuerKey, true, "relay.example:47810",
            "https://accounts.example"), capabilities);
    }

    [Fact]
    public async Task TheRegistrationLinkCarriesNoPolicyOfItsOwn()
    {
        // A link that names a control policy anyway is ignored: the policy is
        // this computer's own setting, not the link's.
        var (info, _) = await ExchangeAsync((api, url, ct) => api.JoinInfoAsync(url, "token", ct), "/v1/join",
            $$"""{"mode":"enterprise","deployment_id":"deployment","issuer_key":"{{IssuerKey}}","relay":"relay.example:47810","account_origin":"https://accounts.example","organization":"Org","name":"Office PC","expires_in":600,"allow_control":true}""");

        Assert.Equal(new JoinInfo("enterprise", "deployment", IssuerKey, "relay.example:47810",
            "https://accounts.example", "Org", "Office PC", 600), info);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheJoinClaimCarriesThisComputersOwnControlPolicy(bool allowControl)
    {
        var (claim, body) = await ExchangeAsync(
            (api, url, ct) => api.JoinClaimAsync(url, "token", new byte[32], " Office PC ", allowControl, ct),
            "/v1/join/claim",
            $$"""{"device_id":"123456789","cert":"{{Convert.ToBase64String(new byte[] { 2 }.Concat(new byte[137]).ToArray())}}","refresh_token":"refresh token","plan":"custom","allow_control":{{(allowControl ? "true" : "false")}},"organization":"Org"}""");

        using var request = JsonDocument.Parse(body);
        Assert.Equal("token", request.RootElement.GetProperty("token").GetString());
        Assert.Equal("Office PC", request.RootElement.GetProperty("name").GetString());
        Assert.Equal(allowControl, request.RootElement.GetProperty("allow_control").GetBoolean());
        Assert.Equal("123456789", claim.DeviceId);
        Assert.Equal("refresh token", claim.RefreshToken);
        Assert.Equal(allowControl, claim.AllowControl);
        Assert.Equal("Org", claim.Organization);
    }

    [Fact]
    public async Task BrowserSignInResolvesRelativeUrlAgainstServerOrigin()
    {
        var ((error, seen, expected), _) = await ExchangeAsync(async (api, url, ct) =>
        {
            Uri? seen = null;
            var expected = new Uri(new Uri(url), "/v1/signin?state=test-state");
            var error = await Assert.ThrowsAsync<AccountException>(() => api.LoginBrowserAsync(url, (uri, confirmation) =>
            {
                seen = uri;
                Assert.Equal("ABCDEF012345", confirmation);
                return Task.FromResult(false);
            }, ct));
            return (error, seen, expected);
        }, "/v1/signin/start", SignInStartResponse("/v1/signin?state=test-state"));

        Assert.Equal(Strings.BrowserSignInUnavailable, error.Message);
        Assert.Equal(expected, seen);
    }

    [Fact]
    public async Task BrowserSignInAcceptsAbsoluteHttpsUrl()
    {
        const string signinUrl = "https://idp.example.test/authorize?client_id=remoteflash";
        var ((error, seen), _) = await ExchangeAsync(async (api, url, ct) =>
        {
            Uri? seen = null;
            var error = await Assert.ThrowsAsync<AccountException>(() => api.LoginBrowserAsync(url, (uri, _) =>
            {
                seen = uri;
                return Task.FromResult(false);
            }, ct));
            return (error, seen);
        }, "/v1/signin/start", SignInStartResponse(signinUrl));

        Assert.Equal(Strings.BrowserSignInUnavailable, error.Message);
        Assert.Equal(new Uri(signinUrl), seen);
    }

    [Fact]
    public void BrowserSignInRejectsSchemeRelativeUrlOnSecureOrigin()
    {
        var error = Assert.Throws<AccountException>(() => AccountApi.ResolveBrowserSignInUri(
            "https://accounts.example.test", "//evil.example.test/signin"));
        Assert.Equal(Strings.MissingLoginCredentials, error.Message);
    }

    [Theory]
    [InlineData("http://evil.example.test/signin")]
    [InlineData("//evil.example.test/signin")]
    public async Task BrowserSignInRejectsUnsafeUrls(string signinUrl)
    {
        var ((error, launched), _) = await ExchangeAsync(async (api, url, ct) =>
        {
            var launched = false;
            var error = await Assert.ThrowsAsync<AccountException>(() => api.LoginBrowserAsync(url, (_, _) =>
            {
                launched = true;
                return Task.FromResult(false);
            }, ct));
            return (error, launched);
        }, "/v1/signin/start", SignInStartResponse(signinUrl));

        Assert.False(launched);
        Assert.Equal(Strings.MissingLoginCredentials, error.Message);
    }

    private static string SignInStartResponse(string url) => JsonSerializer.Serialize(new
    {
        url,
        poll = new string('a', 43),
        confirmation = "ABCDEF012345",
    });

    [Fact]
    public async Task DevicesSkipInvalidEntriesWithoutDroppingValidOnes()
    {
        var (devices, _) = await ExchangeAsync((api, url, ct) => api.DevicesAsync(url, "test token", ct), "/v1/devices",
            """{"devices":[[],null,{"device_id":42},{"device_id":"123456789","owner":true,"name":false}]}""");
        Assert.Equal(new AccountDevice("123456789", "", true, "", null), Assert.Single(devices));
    }

    [Theory]
    [InlineData("not JSON", "", "")]
    [InlineData("[]", "", "")]
    [InlineData("""{"error":"custom","message":"server message"}""", "custom", "server message")]
    public async Task InvalidHttpResponsesKeepStatusAndFallbackMessage(string json, string code, string message)
    {
        var error = await Assert.ThrowsAsync<AccountException>(() =>
            ExchangeAsync((api, url, ct) => api.MetaAsync(url, ct), "/v1/meta", json, 503));
        Assert.Equal(503, error.Status);
        Assert.Equal(code, error.Code);
        Assert.Equal(AccountApi.ErrorMessage(code, message, 503), error.Message);
    }

    [Theory]
    [InlineData(401, """{"error":"unauthorized","message":"请先登录"}""", "", "sign-in")]
    [InlineData(403, """{"error":"forbidden","message":"No organization access"}""", "", "permission")]
    [InlineData(403, """{"error":"forbidden","message":"No organization access"}""", "existing session", "lease")]
    [InlineData(503, "Service Unavailable", "", "server")]
    public async Task EnterpriseGrantsClassifyMasterResponses(int status, string body, string renewal, string expected)
    {
        var error = await Assert.ThrowsAsync<AccountException>(() =>
            ExchangeAsync((api, url, _) => api.SessionGrantAsync(url, "test token", "123456789", new byte[32], renewal),
                "/v2/devices/123456789/session-grants", body, status));
        var failure = EnterpriseErrors.Classify(error, renewing: renewal.Length > 0);
        Assert.Equal(expected switch
        {
            "sign-in" => Strings.EnterpriseSignInExpired,
            "permission" => Strings.EnterprisePermissionDenied,
            "lease" => Strings.EnterpriseLeaseEnded,
            _ => Strings.EnterpriseServerUnavailable,
        }, EnterpriseErrors.Describe(failure));
    }

    [Fact]
    public void EnterpriseTransportFailureDoesNotLookLikeAnExpiredSignInOrLease()
    {
        var error = new AccountException(Strings.AccountServerTimedOut, code: "server_unreachable");
        Assert.Equal(EnterpriseFailure.ServerUnavailable, EnterpriseErrors.Classify(error, renewing: true));
    }

    [Fact]
    public async Task EnterpriseGrantLifetimeDoesNotDependOnClientWallClock()
    {
        var issuedAt = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var grantBytes = new byte[271];
        "RFSG\u0006"u8.CopyTo(grantBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(grantBytes.AsSpan(143), issuedAt);
        BinaryPrimitives.WriteUInt64LittleEndian(grantBytes.AsSpan(151), issuedAt + 30);
        var (grant, _) = await ExchangeAsync(
            (api, url, _) => api.SessionGrantAsync(url, "test token", "123456789", new byte[32], ""),
            "/v2/devices/123456789/session-grants", $$"""{"grant":"{{Convert.ToBase64String(grantBytes)}}"}""", 201);

        Assert.True(grant.ExpiresAt <= (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.InRange(grant.Remaining, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task EnterpriseGrantWithUnknownResponseCharsetReportsAnInvalidResponse()
    {
        var error = await Assert.ThrowsAsync<AccountException>(() =>
            ExchangeAsync((api, url, _) => api.SessionGrantAsync(url, "test token", "123456789", new byte[32], ""),
                "/v2/devices/123456789/session-grants", """{"grant":"invalid"}""", 201,
                "application/json; charset=not-an-encoding"));
        Assert.Equal(EnterpriseFailure.ServerUnavailable, EnterpriseErrors.Classify(error));
    }

    private static async Task<(T Result, string Body)> ExchangeAsync<T>(
        Func<AccountApi, string, CancellationToken, Task<T>> send, string path, string response, int status = 200,
        string contentType = "application/json")
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var result = send(new AccountApi(() => new HttpProxyOptions(false, "")), $"http://{listener.LocalEndpoint}", ct);

        using var client = await listener.AcceptTcpClientAsync(ct);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        Assert.Equal(path, (await reader.ReadLineAsync(ct))!.Split(' ')[1]);
        var length = 0;
        while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
            if (line.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(line.AsSpan("Content-Length: ".Length));
        var body = new char[length];
        if (length > 0)
            Assert.Equal(length, await reader.ReadBlockAsync(body, ct));

        await stream.WriteAsync(Encoding.UTF8.GetBytes(
            $"HTTP/1.1 {status} Result\r\nContent-Type: {contentType}\r\nContent-Length: {Encoding.UTF8.GetByteCount(response)}\r\n\r\n{response}"), ct);
        return (await result, new string(body));
    }
}
