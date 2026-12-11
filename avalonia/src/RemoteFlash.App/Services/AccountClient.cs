using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace RemoteFlash.App.Services;

public sealed class AccountException : Exception
{
    public AccountException(string message, int status = 0, string code = "")
        : base(message)
    {
        Status = status;
        Code = code;
    }

    public int Status { get; }
    public string Code { get; }

    // A revoked/expired account is definitive; a network failure is not.
    public bool IsAuthorizationFailure => Status is 401 or 403 or 404;
}

public sealed record AccountLogin(string Token, string Email, string Plan);

public sealed record AccountDevice(string DeviceId, string Name, bool Owner, string Permission, string? Plan);

public sealed record AccountTicket(byte[] Bytes, long ExpiresAt);

internal sealed record ManagedSessionGrant(byte[] Bytes, ulong ExpiresAt, TimeSpan Lifetime)
{
    private readonly long _receivedAt = Stopwatch.GetTimestamp();

    internal TimeSpan Remaining => Lifetime - Stopwatch.GetElapsedTime(_receivedAt);
}

internal enum EnterpriseFailure
{
    None,
    SignInRequired,
    SignInExpired,
    PermissionDenied,
    LeaseEnded,
    ServerUnavailable,
    SetupRequired,
    RequestFailed,
}

internal static class EnterpriseErrors
{
    internal static EnterpriseFailure Classify(AccountException error, bool renewing = false) => error switch
    {
        { Status: 401 } => EnterpriseFailure.SignInExpired,
        { Status: 403 } when renewing => EnterpriseFailure.LeaseEnded,
        { Status: 403 } => EnterpriseFailure.PermissionDenied,
        { Status: >= 500 and <= 599 } or { Code: "server_unreachable" or "invalid_response" } =>
            EnterpriseFailure.ServerUnavailable,
        _ => EnterpriseFailure.RequestFailed,
    };

    internal static string Describe(EnterpriseFailure failure) => failure switch
    {
        EnterpriseFailure.SignInRequired => Strings.EnterpriseSignInRequired,
        EnterpriseFailure.SignInExpired => Strings.EnterpriseSignInExpired,
        EnterpriseFailure.PermissionDenied => Strings.EnterprisePermissionDenied,
        EnterpriseFailure.LeaseEnded => Strings.EnterpriseLeaseEnded,
        EnterpriseFailure.ServerUnavailable => Strings.EnterpriseServerUnavailable,
        EnterpriseFailure.SetupRequired => Strings.EnterpriseSetupRequired,
        _ => Strings.CannotGetSessionTicket,
    };
}

public sealed record AccountEnrollment(string Code, int ExpiresIn);

public sealed record AccountClaim(string DeviceId, byte[] Cert, string RefreshToken, string Plan, long CertExpiresAt);

public sealed record AccountCertRefresh(string DeviceId, byte[] Cert, string Plan, long CertExpiresAt);

// Deployment capabilities reported by GET /v1/meta. The account listener and
// the relay listener share one master; the client must not guess from the
// presence of an address whether account login or an access key applies.
public sealed record MasterCapabilities(bool Account, bool AccessKey, int TicketTtl, int EnrollmentTtl,
                                        string? Mode = null, string? DeploymentId = null, bool AccountRequired = false,
                                        string? IssuerKey = null, bool Oidc = false, string? Relay = null,
                                        string? AccountOrigin = null);

/// <summary>Everything a registration link hands out, read from the server.</summary>
public sealed record JoinInfo(string Mode, string DeploymentId, string IssuerKey, string Relay, string AccountOrigin,
                              string Organization, string Name, bool AllowControl, long ExpiresIn);

public sealed record JoinClaim(string DeviceId, byte[] Cert, string RefreshToken, string Plan, long CertExpiresAt,
                              bool AllowControl, string Organization);

/// <summary>Whether this computer may control other computers, as the server decides.</summary>
public sealed record DevicePolicy(bool AllowControl, string Organization);

// Minimal client for the master's account control plane. The same endpoints
// are documented in relay/master/README.md; requests are intentionally plain
// JSON so the Android client stays independent of any generated SDK.
internal sealed partial class AccountApi(Func<HttpProxyOptions> getProxy)
{
    private static HttpClient CreateClient(HttpProxyOptions proxy)
    {
        if (proxy.Enabled && !HttpProxyOptions.TryParseAddress(proxy.Address, out _))
            throw new AccountException(Strings.InvalidProxyAddress);
        var handler = proxy.CreateHandler();
        handler.AllowAutoRedirect = false;
        handler.ConnectTimeout = TimeSpan.FromSeconds(10);
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }

    private static Uri Endpoint(string server, string path)
    {
        var text = server.Trim().TrimEnd('/');
        if (text.Length == 0)
            throw new AccountException(Strings.MissingMasterAddress);

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new AccountException(Strings.InvalidMasterServerAddress);

        var loopback = uri.Host is "127.0.0.1" or "::1" or "localhost";
        if (uri.Scheme == Uri.UriSchemeHttp && !loopback)
            throw new AccountException(Strings.TheAccountServerMustUseHTTPS);
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            throw new AccountException(Strings.TheAccountServerMustUseHTTPS);

        return new Uri(uri, path);
    }

    private async Task<string> RequestAsync(
        string server,
        HttpMethod method,
        string path,
        string? body = null,
        string? token = null,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(method, Endpoint(server, path));
        if (token is { Length: > 0 })
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var http = CreateClient(getProxy());
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AccountException(Strings.AccountServerTimedOut, code: "server_unreachable");
        }
        catch (HttpRequestException)
        {
            throw new AccountException(Strings.CouldNotConnectToTheAccountServer, code: "server_unreachable");
        }

        using (response)
        {
            string text;
            try
            {
                text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                throw new AccountException(Strings.AccountServerInvalidResponse, (int)response.StatusCode, "invalid_response");
            }
            if ((int)response.StatusCode is < 200 or >= 300)
            {
                var error = ReadResponse(text, AccountJson.Default.ErrorResponse, requireObject: false);
                var code = error.Error ?? "";
                throw new AccountException(
                    ErrorMessage(code, error.Message ?? "", (int)response.StatusCode),
                    (int)response.StatusCode,
                    code);
            }

            return text;
        }
    }

    private async Task<T> RequestAsync<T>(
        JsonTypeInfo<T> type, string server, HttpMethod method, string path,
        string? body = null, string? token = null, CancellationToken cancellationToken = default) =>
        ReadResponse(await RequestAsync(server, method, path, body, token, cancellationToken)
            .ConfigureAwait(false), type);

    private static T ReadResponse<T>(string text, JsonTypeInfo<T> type, bool requireObject = true)
    {
        JsonElement root = default;
        try
        {
            if (text.Length > 0)
                root = JsonSerializer.Deserialize(text, AccountJson.Default.JsonElement);
        }
        catch (JsonException)
        {
        }

        if (root.ValueKind == JsonValueKind.Object)
            return root.Deserialize(type)!;
        if (requireObject && root.ValueKind != JsonValueKind.Undefined)
            throw new InvalidOperationException($"Expected an account response object, got {root.ValueKind}.");
        return JsonSerializer.Deserialize("{}", type)!;
    }

    internal static string ErrorMessage(string code, string message, int statusCode) => code switch
    {
        "bad_code" => Strings.AccountBadCode,
        "bad_credentials" => Strings.AccountBadCredentials,
        "bad_device_credential" => Strings.AccountBadDeviceCredential,
        "bad_host_key" => Strings.AccountBadHostKey,
        "bad_json" => Strings.AccountBadJson,
        "bad_permission" => Strings.AccountBadPermission,
        "bad_request" => Strings.AccountBadRequest,
        "device_limit" => Strings.AccountDeviceLimit,
        "disabled" => Strings.AccountDisabled,
        "email_taken" => Strings.AccountEmailTaken,
        "forbidden" => Strings.AccountForbidden,
        "id_space_exhausted" => Strings.AccountIdSpaceExhausted,
        "internal" => Strings.AccountInternalError,
        "invalid_email" => Strings.AccountInvalidEmail,
        "method_not_allowed" => Strings.AccountMethodNotAllowed,
        "no_such_user" => Strings.AccountNoSuchUser,
        "not_found" => Strings.AccountNotFound,
        "rate_limited" => Strings.AccountRateLimited,
        "self_share" => Strings.AccountSelfShare,
        "unauthorized" => Strings.AccountUnauthorized,
        "weak_password" => Strings.AccountWeakPassword,
        _ => message.Length > 0 ? message : Strings.Format(Strings.AccountServerReturnedHTTP, statusCode),
    };

    /// <summary>
    /// Reads the master's deployment capabilities. /v1/meta is deliberately
    /// unauthenticated and contains no user or device data.
    /// </summary>
    internal Task<MasterCapabilities> MetaAsync(
        string server,
        CancellationToken cancellationToken = default) =>
        RequestAsync(AccountJson.Default.MasterCapabilities, server, HttpMethod.Get, "/v1/meta",
            cancellationToken: cancellationToken);

    internal Task<AccountLogin> LoginAsync(
        string server,
        string email,
        string password,
        CancellationToken cancellationToken = default) =>
        AuthenticateAsync(server, "/v1/login", email, password, cancellationToken);

    internal Task<AccountLogin> SignupAsync(
        string server,
        string email,
        string password,
        CancellationToken cancellationToken = default) =>
        AuthenticateAsync(server, "/v1/signup", email, password, cancellationToken);

    internal static Uri ResolveBrowserSignInUri(string server, string? value)
    {
        if (value is not { Length: > 0 } || !Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out var parsed))
            throw new AccountException(Strings.MissingLoginCredentials);
        Uri baseUri = Endpoint(server, "/");
        Uri browser;
        if (parsed.IsAbsoluteUri)
        {
            browser = parsed;
        }
        else
        {
            try
            {
                browser = new Uri(baseUri, parsed);
            }
            catch (UriFormatException)
            {
                throw new AccountException(Strings.MissingLoginCredentials);
            }
            if (!string.Equals(browser.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(browser.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
                browser.Port != baseUri.Port)
                throw new AccountException(Strings.MissingLoginCredentials);
        }
        if ((browser.Scheme != "https" && !(browser.Scheme == "http" && browser.IsLoopback)) ||
            browser.UserInfo.Length != 0)
            throw new AccountException(Strings.MissingLoginCredentials);
        return browser;
    }

    internal async Task<AccountLogin> LoginBrowserAsync(string server, Func<Uri, string, Task<bool>> launch,
        CancellationToken cancellationToken)
    {
        var start = await RequestAsync(AccountJson.Default.SignInStart, server, HttpMethod.Post, "/v1/signin/start",
            "{}", cancellationToken: cancellationToken).ConfigureAwait(false);
        Uri browser = ResolveBrowserSignInUri(server, start.Url);
        if (start.Poll is not { Length: 43 } || start.Confirmation is not { Length: 12 })
            throw new AccountException(Strings.MissingLoginCredentials);
        if (!await launch(browser, start.Confirmation).ConfigureAwait(false))
            throw new AccountException(Strings.BrowserSignInUnavailable);
        var body = JsonSerializer.Serialize(new SignInPoll(start.Poll), AccountJson.Default.SignInPoll);
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            string response = await RequestAsync(server, HttpMethod.Post, "/v1/signin/poll", body,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (response.Length == 0)
                continue;
            var login = ReadResponse(response, AccountJson.Default.LoginResponse);
            if (login.Token is not { Length: > 0 } token || login.User is not { } user)
                throw new AccountException(Strings.MissingLoginCredentials);
            return new AccountLogin(token, user.Email ?? "", user.Plan ?? "");
        }
    }

    private async Task<AccountLogin> AuthenticateAsync(
        string server, string path, string email, string password, CancellationToken cancellationToken)
    {
        email = email.Trim();
        var response = await RequestAsync(AccountJson.Default.LoginResponse, server, HttpMethod.Post, path,
            JsonSerializer.Serialize(new Credentials(email, password), AccountJson.Default.Credentials),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (response.Token is not { Length: > 0 } token)
            throw new AccountException(Strings.MissingLoginCredentials);
        return response.User is { } user
            ? new AccountLogin(token, user.Email ?? "", user.Plan ?? "")
            : new AccountLogin(token, email, "free");
    }

    internal async Task LogoutAsync(
        string server,
        string token,
        CancellationToken cancellationToken = default)
    {
        if (token.Length == 0)
            return;
        await RequestAsync(server, HttpMethod.Post, "/v1/logout", "{}", token, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<AccountDevice>> DevicesAsync(
        string server,
        string token,
        CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync(AccountJson.Default.DevicesResponse, server, HttpMethod.Get, "/v1/devices",
            token: token,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return response.Devices?.Select(entry => entry.Value)
            .Where(device => device?.DeviceId is { Length: > 0 })
            .Select(device => new AccountDevice(
                device!.DeviceId!, device.Name ?? "", device.Owner, device.Permission ?? "", device.Plan))
            .ToList() ?? [];
    }

    internal async Task<ManagedSessionGrant> SessionGrantAsync(string server, string token, string deviceId,
        byte[] controller, string sessionId)
    {
        var body = JsonSerializer.Serialize(new GrantRequest(Convert.ToBase64String(controller), sessionId),
            AccountJson.Default.GrantRequest);
        var text = await RequestAsync(server, HttpMethod.Post,
            $"/v2/devices/{Uri.EscapeDataString(deviceId)}/session-grants", body, token).ConfigureAwait(false);
        var response = ReadResponse(text, AccountJson.Default.GrantResponse, requireObject: false);
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(response.Grant ?? "");
        }
        catch (FormatException)
        {
            throw new AccountException(Strings.InvalidSessionTicket);
        }
        if (bytes.Length != 271 || !bytes.AsSpan(0, 5).SequenceEqual("RFSG\u0006"u8))
            throw new AccountException(Strings.MissingSessionTicket);
        var issuedAt = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(143));
        var expiresAt = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(151));
        if (expiresAt <= issuedAt || expiresAt - issuedAt > 30)
            throw new AccountException(Strings.InvalidSessionTicket);
        return new ManagedSessionGrant(bytes, expiresAt, TimeSpan.FromSeconds(expiresAt - issuedAt));
    }

    internal async Task<AccountTicket> TicketAsync(
        string server,
        string token,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync(AccountJson.Default.TicketResponse, server, HttpMethod.Post,
            $"/v1/devices/{Uri.EscapeDataString(deviceId)}/ticket",
            "{}",
            token,
            cancellationToken).ConfigureAwait(false);
        if (response.Ticket is not { Length: > 0 } encoded)
            throw new AccountException(Strings.MissingSessionTicket);
        try
        {
            return new AccountTicket(Convert.FromBase64String(encoded), response.ExpiresAt);
        }
        catch (FormatException)
        {
            throw new AccountException(Strings.InvalidSessionTicket);
        }
    }

    internal async Task<AccountEnrollment> CreateEnrollmentAsync(
        string server,
        string token,
        string name,
        CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync(AccountJson.Default.EnrollmentResponse, server, HttpMethod.Post, "/v1/enrollments",
            JsonSerializer.Serialize(new EnrollmentRequest(name.Trim()), AccountJson.Default.EnrollmentRequest),
            token,
            cancellationToken).ConfigureAwait(false);
        if (response.Code is not { Length: > 0 } code)
            throw new AccountException(Strings.MissingEnrollmentCode);
        return new AccountEnrollment(code, response.ExpiresIn);
    }

    internal async Task<AccountClaim> ClaimAsync(
        string server,
        string code,
        byte[] hostKey,
        string wantedDeviceId,
        CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync(AccountJson.Default.CertificateResponse, server, HttpMethod.Post, "/v1/claim",
            JsonSerializer.Serialize(new ClaimRequest(code.Trim(), Convert.ToBase64String(hostKey), wantedDeviceId.Trim()),
                AccountJson.Default.ClaimRequest),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!ValidDeviceId(response.DeviceId))
            throw new AccountException(Strings.InvalidAccountDeviceId);
        var cert = DecodeCert(response.Cert);
        if (response.RefreshToken is not { Length: > 0 } refreshToken)
            throw new AccountException(Strings.MissingRefreshCredential);
        return new AccountClaim(response.DeviceId!, cert, refreshToken, response.Plan ?? "", CertExpiresAt(cert));
    }

    /// <summary>
    /// Reads what a registration link authorizes without consuming it, so the
    /// computer can show the organization before it commits.
    /// </summary>
    internal async Task<JoinInfo> JoinInfoAsync(
        string server,
        string token,
        CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync(AccountJson.Default.JoinInfoResponse, server, HttpMethod.Post, "/v1/join",
            JsonSerializer.Serialize(new JoinRequest(token), AccountJson.Default.JoinRequest),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (response.Mode != "enterprise" || response.DeploymentId is not { Length: > 0 } deployment ||
            response.IssuerKey is not { Length: 64 } issuer || response.Relay is not { Length: > 0 } relay ||
            response.AccountOrigin is not { Length: > 0 } origin)
        {
            throw new AccountException(Strings.ServerProfileMismatch);
        }
        return new JoinInfo("enterprise", deployment, issuer, relay, origin, response.Organization ?? "",
            response.Name ?? "", response.AllowControl, response.ExpiresIn);
    }

    /// <summary>
    /// Enrolls this computer through a registration link. The server returns the
    /// device certificate together with the control policy it grants.
    /// </summary>
    internal async Task<JoinClaim> JoinClaimAsync(
        string server,
        string token,
        byte[] hostKey,
        string name,
        CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync(AccountJson.Default.JoinClaimResponse, server, HttpMethod.Post,
            "/v1/join/claim",
            JsonSerializer.Serialize(new JoinClaimRequest(token, Convert.ToBase64String(hostKey), name.Trim()),
                AccountJson.Default.JoinClaimRequest),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!ValidDeviceId(response.DeviceId))
            throw new AccountException(Strings.InvalidAccountDeviceId);
        var cert = DecodeCert(response.Cert);
        if (response.RefreshToken is not { Length: > 0 } refreshToken)
            throw new AccountException(Strings.MissingRefreshCredential);
        return new JoinClaim(response.DeviceId!, cert, refreshToken, response.Plan ?? "", CertExpiresAt(cert),
            response.AllowControl, response.Organization ?? "");
    }

    /// <summary>
    /// Reads this computer's control policy with its own device credentials, so
    /// the policy stays authoritative while nobody is signed in.
    /// </summary>
    internal async Task<DevicePolicy> DevicePolicyAsync(
        string server,
        string deviceId,
        string refreshToken,
        byte[] hostKey,
        CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync(AccountJson.Default.DevicePolicyResponse, server, HttpMethod.Post,
            "/v1/device/policy",
            JsonSerializer.Serialize(new DevicePolicyRequest(deviceId, refreshToken, Convert.ToBase64String(hostKey)),
                AccountJson.Default.DevicePolicyRequest),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new DevicePolicy(response.AllowControl, response.Organization ?? "");
    }

    internal async Task<AccountCertRefresh> RefreshCertAsync(
        string server,
        string deviceId,
        string refreshToken,
        byte[] hostKey,
        CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync(AccountJson.Default.CertificateResponse, server, HttpMethod.Post, "/v1/devices/refresh",
            JsonSerializer.Serialize(new RefreshRequest(deviceId, refreshToken, Convert.ToBase64String(hostKey)),
                AccountJson.Default.RefreshRequest),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var cert = DecodeCert(response.Cert);
        return new AccountCertRefresh(
            ValidDeviceId(response.DeviceId) ? response.DeviceId! : deviceId,
            cert,
            response.Plan ?? "",
            CertExpiresAt(cert));
    }

    internal Task ShareDeviceAsync(
        string server,
        string token,
        string deviceId,
        string email,
        string permission,
        CancellationToken cancellationToken = default) =>
        RequestAsync(server, HttpMethod.Post,
            $"/v1/devices/{Uri.EscapeDataString(deviceId)}/share",
            JsonSerializer.Serialize(new ShareRequest(email.Trim(), permission), AccountJson.Default.ShareRequest),
            token,
            cancellationToken);

    /// <summary>
    /// Unregisters a device owned by the signed-in account. The master also
    /// drops the relay binding, so the 9-digit id stops resolving immediately
    /// and the plan slot is freed.
    /// </summary>
    internal Task DeleteDeviceAsync(
        string server,
        string token,
        string deviceId,
        CancellationToken cancellationToken = default) =>
        RequestAsync(server, HttpMethod.Delete,
            $"/v1/devices/{Uri.EscapeDataString(deviceId)}",
            token: token,
            cancellationToken: cancellationToken);

    private static bool ValidDeviceId(string? value) =>
        value is { Length: 9 } && value.All(char.IsAsciiDigit);

    private static byte[] DecodeCert(string? encoded)
    {
        if (encoded is not { Length: > 0 })
            throw new AccountException(Strings.MissingDeviceCertificate);
        byte[] cert;
        try
        {
            cert = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            throw new AccountException(Strings.InvalidDeviceCertificate);
        }
        // relay_protocol.h: DeviceCertSize = 1 + 9 + 32 + 16 + 8 + 8 + 2 + 64.
        if (cert.Length != 140)
            throw new AccountException(Strings.InvalidCertificateLength);
        return cert;
    }

    private static long CertExpiresAt(byte[] cert) =>
        (long)BinaryPrimitives.ReadUInt64LittleEndian(cert.AsSpan(1 + 9 + 32 + 16 + 8));

    private sealed record Credentials(string Email, string Password);
    private sealed record EnrollmentRequest(string Name);
    private sealed record SignInStart(string? Url, string? Poll, string? Confirmation);
    private sealed record SignInPoll(string Poll);
    private sealed record ClaimRequest(string Code, string HostKey, string DeviceId);
    private sealed record RefreshRequest(string DeviceId, string RefreshToken, string HostKey);
    private sealed record ShareRequest(string Email, string Permission);
    private sealed record JoinRequest(string Token);
    private sealed record JoinClaimRequest(string Token, string HostKey, string Name);
    private sealed record DevicePolicyRequest(string DeviceId, string RefreshToken, string HostKey);

    private sealed record ErrorResponse(string? Error, string? Message);
    private sealed record UserResponse(string? Email, string? Plan);
    private sealed record LoginResponse(string? Token,
        [property: JsonConverter(typeof(ContainerOrNull<UserResponse>))] UserResponse? User);
    private sealed record DeviceResponse(string? DeviceId, string? Name, bool Owner, string? Permission, string? Plan);
    [JsonConverter(typeof(DeviceEntryConverter))]
    private readonly record struct DeviceEntry(DeviceResponse? Value);
    private sealed record DevicesResponse(
        [property: JsonConverter(typeof(ContainerOrNull<DeviceEntry[]>))] DeviceEntry[]? Devices);
    private sealed record TicketResponse(string? Ticket, long ExpiresAt);
    private sealed record GrantRequest(string ControllerKey, string SessionId);
    private sealed record GrantResponse(string? Grant);
    private sealed record EnrollmentResponse(string? Code, int ExpiresIn);
    private sealed record CertificateResponse(string? DeviceId, string? Cert, string? RefreshToken, string? Plan);
    private sealed record JoinInfoResponse(string? Mode, string? DeploymentId, string? IssuerKey, string? Relay,
        string? AccountOrigin, string? Organization, string? Name, bool AllowControl, long ExpiresIn);
    private sealed record JoinClaimResponse(string? DeviceId, string? Cert, string? RefreshToken, string? Plan,
        bool AllowControl, string? Organization);
    private sealed record DevicePolicyResponse(bool AllowControl, string? Organization);

    private static T Skip<T>(ref Utf8JsonReader reader, T fallback)
    {
        reader.Skip();
        return fallback;
    }

    private sealed class StringConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String ? reader.GetString() : Skip<string?>(ref reader, null);

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    private sealed class BooleanConverter : JsonConverter<bool>
    {
        public override bool Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.True || Skip(ref reader, false);

        public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) =>
            writer.WriteBooleanValue(value);
    }

    private sealed class IntegerConverter<T> : JsonConverter<T> where T : IBinaryInteger<T>
    {
        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                JsonTokenType.Number when reader.TryGetInt64(out var number) => T.CreateTruncating(number),
                JsonTokenType.String when long.TryParse(reader.GetString(), out var number) => T.CreateTruncating(number),
                _ => Skip(ref reader, T.Zero),
            };

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(long.CreateTruncating(value));
    }

    private sealed class ContainerOrNull<T> : JsonConverter<T> where T : class
    {
        private static JsonTypeInfo<T> TypeInfo(JsonSerializerOptions options) => (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));

        public override T? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == (type.IsArray ? JsonTokenType.StartArray : JsonTokenType.StartObject)
                ? JsonSerializer.Deserialize(ref reader, TypeInfo(options))
                : Skip<T?>(ref reader, null);

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, TypeInfo(options));
    }

    private sealed class DeviceEntryConverter : JsonConverter<DeviceEntry>
    {
        private static readonly ContainerOrNull<DeviceResponse> Converter = new();

        public override DeviceEntry Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            new(Converter.Read(ref reader, typeof(DeviceResponse), options));

        public override void Write(Utf8JsonWriter writer, DeviceEntry value, JsonSerializerOptions options) =>
            Converter.Write(writer, value.Value!, options);
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
        Converters = [typeof(StringConverter), typeof(BooleanConverter), typeof(IntegerConverter<long>), typeof(IntegerConverter<int>)])]
    [JsonSerializable(typeof(JsonElement))]
    [JsonSerializable(typeof(Credentials))]
    [JsonSerializable(typeof(EnrollmentRequest))]
    [JsonSerializable(typeof(ClaimRequest))]
    [JsonSerializable(typeof(RefreshRequest))]
    [JsonSerializable(typeof(ShareRequest))]
    [JsonSerializable(typeof(JoinRequest))]
    [JsonSerializable(typeof(JoinClaimRequest))]
    [JsonSerializable(typeof(DevicePolicyRequest))]
    [JsonSerializable(typeof(JoinInfoResponse))]
    [JsonSerializable(typeof(JoinClaimResponse))]
    [JsonSerializable(typeof(DevicePolicyResponse))]
    [JsonSerializable(typeof(ErrorResponse))]
    [JsonSerializable(typeof(MasterCapabilities))]
    [JsonSerializable(typeof(LoginResponse))]
    [JsonSerializable(typeof(SignInStart))]
    [JsonSerializable(typeof(SignInPoll))]
    [JsonSerializable(typeof(DevicesResponse))]
    [JsonSerializable(typeof(DeviceResponse))]
    [JsonSerializable(typeof(TicketResponse))]
    [JsonSerializable(typeof(GrantRequest))]
    [JsonSerializable(typeof(GrantResponse))]
    [JsonSerializable(typeof(EnrollmentResponse))]
    [JsonSerializable(typeof(CertificateResponse))]
    private sealed partial class AccountJson : JsonSerializerContext;
}
