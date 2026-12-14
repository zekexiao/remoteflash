using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Remoteflash.Master;

public sealed record OidcStart(string Url, string Poll, string Confirmation);

public sealed class OidcLogin(Config config) : IDisposable
{
    private sealed class Flow(string nonce, string verifier, string pollKey, string confirmation, bool admin,
        DateTimeOffset expires, Action? finish)
    {
        public string Nonce { get; } = nonce;
        public string Verifier { get; } = verifier;
        public string PollKey { get; } = pollKey;
        public string Confirmation { get; } = confirmation;
        public bool Admin { get; } = admin;
        public DateTimeOffset Expires { get; } = expires;
        public Action? Finish { get; } = finish;
        public string? Subject { get; set; }
        public bool Approved { get; set; }
    }

    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 1 << 20,
    };
    private readonly ConcurrentDictionary<string, Flow> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Flow> _poll = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Flow> _approvals = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _publicStartGate = new(1);
    private readonly SemaphoreSlim _adminStartGate = new(1);
    private ConfigurationManager<OpenIdConnectConfiguration>? _metadata;
    private int _generation;

    internal void Clear()
    {
        lock (_poll)
        {
            _generation++;
            foreach (var flow in _poll.Values) Retire(flow);
            _states.Clear();
            _approvals.Clear();
        }
    }

    public static bool SafeUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.UserInfo.Length == 0 &&
        uri.Fragment.Length == 0 && uri.Query.Length == 0 &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    private static string Random() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    private static AccountException Invalid() => new(401, "oidc_invalid", "Identity provider sign-in could not be verified");

    private async Task<OpenIdConnectConfiguration> Metadata(CancellationToken ct)
    {
        var retriever = new HttpDocumentRetriever(_http) { RequireHttps = new Uri(config.OidcIssuer).Scheme == "https" };
        var manager = LazyInitializer.EnsureInitialized(ref _metadata, () => new ConfigurationManager<OpenIdConnectConfiguration>(
            config.OidcIssuer.TrimEnd('/') + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(), retriever));
        try
        {
            var metadata = await manager.GetConfigurationAsync(ct).ConfigureAwait(false);
            if (metadata.Issuer != config.OidcIssuer || !SafeUri(metadata.AuthorizationEndpoint) || !SafeUri(metadata.TokenEndpoint))
                throw Invalid();
            return metadata;
        }
        catch (InvalidOperationException)
        {
            throw Invalid();
        }
    }

    private bool Retire(Flow flow)
    {
        if (!_poll.TryRemove(flow.PollKey, out _)) return false;
        flow.Finish?.Invoke();
        return true;
    }

    public async Task<OidcStart> Start(CancellationToken ct, bool admin = false, string? confirmation = null,
        DateTimeOffset? expires = null, Action? finish = null)
    {
        int generation = Volatile.Read(ref _generation);
        var gate = admin ? _adminStartGate : _publicStartGate;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var flow in _poll.Values)
                if (flow.Expires <= DateTimeOffset.UtcNow)
                    Retire(flow);
            foreach (var (key, flow) in _states)
                if (flow.Expires <= DateTimeOffset.UtcNow)
                    _states.TryRemove(key, out _);
            foreach (var (key, flow) in _approvals)
                if (flow.Expires <= DateTimeOffset.UtcNow)
                    _approvals.TryRemove(key, out _);
            if (_poll.Count(entry => entry.Value.Admin == admin) >= 256)
                throw new AccountException(429, "rate_limited", "Too many pending sign-ins");
            var metadata = await Metadata(ct).ConfigureAwait(false);
            string state = Random(), poll = Random();
            var request = new Flow(Random(), Random(), poll, confirmation ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(6)),
                admin, expires ?? DateTimeOffset.UtcNow.AddMinutes(4), finish);
            lock (_poll)
            {
                if (generation != _generation || request.Expires <= DateTimeOffset.UtcNow) throw Invalid();
                _states[state] = request;
                _poll[poll] = request;
            }
            string challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(request.Verifier)));
            string uri = QueryHelpers.AddQueryString(metadata.AuthorizationEndpoint, new Dictionary<string, string?>
            {
                ["response_type"] = "code", ["scope"] = "openid", ["client_id"] = config.OidcClient,
                ["redirect_uri"] = config.OidcRedirect, ["state"] = state, ["nonce"] = request.Nonce,
                ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
            });
            return new OidcStart(uri, poll, request.Confirmation);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string> Authorize(string state, string code, CancellationToken ct)
    {
        if (state.Length != 43 || !_states.TryRemove(state, out var flow)) throw Invalid();
        try
        {
            if (code.Length is < 1 or > 4096 || flow.Expires <= DateTimeOffset.UtcNow) throw Invalid();
            return await Exchange(flow, code, ct).ConfigureAwait(false);
        }
        catch
        {
            Retire(flow);
            throw;
        }
    }

    private async Task<string> Exchange(Flow flow, string code, CancellationToken ct)
    {
        var meta = await Metadata(ct).ConfigureAwait(false);
        var fields = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = config.OidcClient,
            ["redirect_uri"] = config.OidcRedirect, ["code_verifier"] = flow.Verifier,
        };
        if (config.OidcSecret.Length != 0)
            fields["client_secret"] = config.OidcSecret;
        using var content = new FormUrlEncodedContent(fields);
        try
        {
            using var response = await _http.PostAsync(meta.TokenEndpoint, content, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw Invalid();
            using var jwt = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (jwt.RootElement.ValueKind != JsonValueKind.Object ||
                !jwt.RootElement.TryGetProperty("id_token", out var raw) || raw.ValueKind != JsonValueKind.String)
                throw Invalid();
            var token = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(raw.GetString()!,
                new TokenValidationParameters
                {
                    ValidIssuer = config.OidcIssuer, ValidAudience = config.OidcClient,
                    IssuerSigningKeys = meta.SigningKeys, ValidateIssuer = true, ValidateAudience = true,
                    ValidateIssuerSigningKey = true, ValidateLifetime = true, RequireExpirationTime = true,
                    RequireSignedTokens = true, ClockSkew = TimeSpan.FromSeconds(30),
                }).ConfigureAwait(false);
            if (!token.IsValid)
                throw Invalid();
            var verified = (JsonWebToken)token.SecurityToken;
            if (verified.Subject.Length is < 1 or > 256 || !verified.TryGetPayloadValue("nonce", out string nonce) ||
                nonce != flow.Nonce ||
                (verified.Audiences.Count() > 1 || verified.TryGetPayloadValue("azp", out string _)) &&
                (!verified.TryGetPayloadValue("azp", out string azp) || azp != config.OidcClient))
                throw Invalid();
            lock (flow)
                flow.Subject = verified.Subject;
            string approval = Random();
            lock (_poll)
            {
                if (flow.Expires <= DateTimeOffset.UtcNow || !_poll.ContainsKey(flow.PollKey)) throw Invalid();
                _approvals[approval] = flow;
            }
            return approval;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or TaskCanceledException)
        {
            throw Invalid();
        }
    }

    public void Approve(string approval, string confirmation)
    {
        if (approval.Length != 43 || !_approvals.TryRemove(approval, out var flow)) throw Invalid();
        if (flow.Expires <= DateTimeOffset.UtcNow ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(flow.Confirmation),
                Encoding.ASCII.GetBytes(confirmation.Trim().ToUpperInvariant())))
        {
            Retire(flow);
            throw Invalid();
        }
        lock (flow)
            flow.Approved = true;
    }

    public string? Consume(string poll, bool admin)
    {
        if (poll.Length != 43 || !_poll.TryGetValue(poll, out var flow) || flow.Admin != admin) throw Invalid();
        lock (flow)
        {
            if (flow.Expires <= DateTimeOffset.UtcNow)
            {
                Retire(flow);
                throw Invalid();
            }
            if (!flow.Approved || flow.Subject is null)
                return null;
            if (!Retire(flow))
                throw Invalid();
            return flow.Subject;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _publicStartGate.Dispose();
        _adminStartGate.Dispose();
    }
}
