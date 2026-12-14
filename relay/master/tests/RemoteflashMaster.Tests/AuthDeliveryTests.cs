using System.Net;
using System.Text.Json;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class AuthDeliveryTests
{
    private static readonly DeliverySettings Email = new() { SmtpHost = "smtp.example.org", SmtpFrom = "sender@example.org" };
    private static readonly DeliverySettings Sms = new() { SmsUrl = "https://sms.example.org/send", SmsToken = "secret" };

    [Fact]
    public async Task ChannelsAreOptional()
    {
        var empty = new DeliverySettings();
        AuthDelivery.Validate(empty);
        Assert.False(empty.EmailReady);
        Assert.False(empty.SmsReady);
        Assert.True(Email.EmailReady);
        Assert.True(Sms.SmsReady);
        Assert.Equal(587, Email.SmtpPort);
        var error = await Assert.ThrowsAsync<AccountException>(() =>
            AuthDelivery.SendAsync(Email, true, "+123456789", "012345", default));
        Assert.Equal(503, error.Status);
    }

    [Fact]
    public void InvalidConfigurationDoesNotExposeCredentials()
    {
        DeliverySettings[] invalid =
        [
            Email with { SmtpPort = 65536 }, Email with { SmtpPort = 0 },
            Email with { SmtpFrom = "sender@example.org\r\nBcc: other@example.org" },
            Email with { SmtpHost = "https://smtp.example.org" }, Email with { SmtpPassword = "secret" },
            Sms with { SmsUrl = "http://sms.example.org" }, Sms with { SmsUrl = "https://secret@sms.example.org" },
            Sms with { SmsUrl = "https://sms.example.org/#secret" }, Sms with { SmsToken = "secret\r\nX: 1" },
            Sms with { SmsUrl = "" }
        ];
        foreach (var settings in invalid)
        {
            var error = Assert.Throws<AccountException>(() => AuthDelivery.Validate(settings));
            Assert.Equal(400, error.Status);
            Assert.DoesNotContain("secret", error.ToString());
            Assert.DoesNotContain("secret", settings.ToString());
        }
    }

    [Theory]
    [InlineData(false, "a@example.org,b@example.org")]
    [InlineData(false, "a@example.org\r\nBcc: b@example.org")]
    [InlineData(false, "Alice <a@example.org>")]
    [InlineData(true, "+12345678\n")]
    [InlineData(true, "123456789")]
    [InlineData(true, "+0123456789")]
    [InlineData(true, "12345,12345")]
    public async Task RejectsInvalidDestination(bool sms, string destination)
    {
        var error = await Assert.ThrowsAsync<AccountException>(() =>
            AuthDelivery.SendAsync(sms ? Sms : Email, sms, destination, "012345", new CancellationToken(true)));
        Assert.Equal("invalid_destination", error.Code);
    }

    private sealed class Gateway(HttpStatusCode status) : HttpMessageHandler
    {
        public string? Body, Authorization;
        public HttpMethod? Method;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Method = request.Method;
            Authorization = request.Headers.Authorization?.ToString();
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { ReasonPhrase = "secret 012345" };
        }
    }

    [Theory]
    [InlineData("secret", "Bearer secret")]
    [InlineData("", null)]
    public async Task SendsJsonWithOptionalAuthorization(string token, string? expected)
    {
        var handler = new Gateway(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        await AuthDelivery.SendAsync(Sms with { SmsToken = token }, true, "+123456789", "012345", default, client);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal(expected, handler.Authorization);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("+123456789", body.RootElement.GetProperty("phone").GetString());
        Assert.Equal("012345", body.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task GatewayErrorsAreRedacted(HttpStatusCode status)
    {
        using var client = new HttpClient(new Gateway(status));
        var error = await Assert.ThrowsAsync<AccountException>(() =>
            AuthDelivery.SendAsync(Sms, true, "+123456789", "012345", default, client));
        Assert.Equal(502, error.Status);
        Assert.DoesNotContain("secret", error.ToString());
        Assert.DoesNotContain("012345", error.ToString());
        Assert.Null(error.InnerException);
    }
}
