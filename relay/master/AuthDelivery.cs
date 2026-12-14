using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text.RegularExpressions;

namespace Remoteflash.Master;

public sealed record DeliverySettings
{
    public string SmtpHost { get; init; } = "";
    public int SmtpPort { get; init; } = 587;
    public string SmtpUser { get; init; } = "";
    public string SmtpPassword { get; init; } = "";
    public string SmtpFrom { get; init; } = "";
    public string SmsUrl { get; init; } = "";
    public string SmsToken { get; init; } = "";
    public bool EmailReady => AuthDelivery.ValidEmailSettings(this);
    public bool SmsReady => AuthDelivery.ValidSmsSettings(this);

    public override string ToString() => $"DeliverySettings {{ EmailReady = {EmailReady}, SmsReady = {SmsReady} }}";
}

public static class AuthDelivery
{
    private static readonly HttpClient Gateway = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

    private static bool Clean(string value, int max) => value is { Length: > 0 } && value.Length <= max &&
        !value.Any(char.IsControl) && value.Trim() == value;

    private static bool Mailbox(string value) => Clean(value, 254) && MailAddress.TryCreate(value, out var address) &&
        address.Address == value && address.DisplayName.Length == 0;

    internal static bool ValidEmailSettings(DeliverySettings s) => Clean(s.SmtpHost, 253) &&
        Uri.CheckHostName(s.SmtpHost) != UriHostNameType.Unknown && s.SmtpPort is >= 1 and <= 65535 &&
        Mailbox(s.SmtpFrom) && ((s.SmtpUser == "" && s.SmtpPassword == "") ||
            (Clean(s.SmtpUser, 512) && s.SmtpPassword is { Length: > 0 and <= 4096 } && !s.SmtpPassword.Any(char.IsControl)));

    internal static bool ValidSmsSettings(DeliverySettings s) => Clean(s.SmsUrl, 2048) &&
        !s.SmsUrl.Contains('\\') && Uri.TryCreate(s.SmsUrl, UriKind.Absolute, out var url) &&
        url.Scheme == Uri.UriSchemeHttps && url.Host.Length > 0 && url.Port > 0 &&
        url.UserInfo.Length == 0 && url.Fragment.Length == 0 &&
        (s.SmsToken == "" || (Clean(s.SmsToken, 4096) && Regex.IsMatch(s.SmsToken, @"\A[A-Za-z0-9._~+/-]+=*\z")));

    public static void Validate(DeliverySettings settings)
    {
        if ((settings.SmtpHost != "" || settings.SmtpFrom != "" || settings.SmtpUser != "" || settings.SmtpPassword != "") &&
            !settings.EmailReady)
            throw new AccountException(400, "invalid_smtp", "请检查 SMTP 服务器、端口、发件地址和登录凭据");
        if ((settings.SmsUrl != "" || settings.SmsToken != "") && !settings.SmsReady)
            throw new AccountException(400, "invalid_sms", "请检查短信网关 HTTPS 地址和访问令牌");
    }

    public static Task SendAsync(DeliverySettings settings, bool sms, string destination, string code, CancellationToken ct) =>
        SendAsync(settings, sms, destination, code, ct, Gateway);

    internal static async Task SendAsync(DeliverySettings settings, bool sms, string destination, string code,
        CancellationToken ct, HttpClient gateway)
    {
        Validate(settings);
        if (!(sms ? settings.SmsReady : settings.EmailReady))
            throw new AccountException(503, "delivery_unavailable", "验证码发送渠道未配置");
        if (sms ? destination == null || !AccountAuth.ValidPhone(destination) : !Mailbox(destination))
            throw new AccountException(400, "invalid_destination", "验证码接收地址无效");
        if (!Clean(code, 64))
            throw new AccountException(400, "invalid_code", "验证码格式无效");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (sms)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, settings.SmsUrl)
                {
                    Content = JsonContent.Create(new { phone = destination, code })
                };
                if (settings.SmsToken.Length > 0)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.SmsToken);
                using var response = await gateway.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                return;
            }

            using var message = new MailMessage
            {
                From = new MailAddress(settings.SmtpFrom),
                Subject = "RemoteFlash 验证码",
                Body = $"您的验证码是 {code}，请勿向他人透露。"
            };
            message.To.Add(new MailAddress(destination));
            using var client = new SmtpClient(settings.SmtpHost, settings.SmtpPort) { EnableSsl = true };
            if (settings.SmtpUser.Length > 0)
                client.Credentials = new NetworkCredential(settings.SmtpUser, settings.SmtpPassword);
            await client.SendMailAsync(message, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new AccountException(408, "delivery_cancelled", "验证码发送已取消");
        }
        catch (Exception)
        {
            // Transport errors can include credentials, request URLs or recipient addresses.
            throw new AccountException(502, "delivery_failed", "验证码发送失败，请稍后重试");
        }
    }
}
