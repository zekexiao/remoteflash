// The private console and the public customer API are separate listeners: the
// console serves the deployment and organization administration endpoints, the
// public listener serves what hosts and controllers need to sign in, register
// through a join link and obtain session grants.

using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Remoteflash.Master.Http;
using static Remoteflash.Master.Http.HttpResponses;

namespace Remoteflash.Master;

public sealed partial class AccountService
{
    // A retransmit can update sent without changing the acknowledged serial.
    // If this process did not sign the serial, its lifetime cannot be verified.
    internal long PolicyReceiptBoundary(JsonObject delivery, JsonObject? resolved = null)
    {
        string id = delivery["device"]!.GetValue<string>();
        lock (_gate)
        {
            if (!_policySerials.TryGetValue(id, out var signed) || signed.Serial != delivery["revision"]!.Deserialize<long>() ||
                signed.Renewed + 45 <= Now() || !_data.Devices.TryGetValue(id, out var device) ||
                device.UserId != delivery["userId"]?.GetValue<string>() ||
                !_data.Users.TryGetValue(device.UserId, out var owner) || owner.Status != "active") return 0;
            var policy = resolved ?? Plans.Resolve(device.UserId, id);
            if (policy.ToJsonString() != signed.Snapshot) return 0;
            return Math.Min(signed.Renewed + 45, policy["nextChangeAt"]?.Deserialize<long>() ?? long.MaxValue);
        }
    }
}

public sealed class AdminServer(Master master, bool publicListener = false, OidcLogin? oidc = null,
    PasswordSignIn? password = null)
{
    private static readonly byte[] AdminPage = LoadResource("admin.html");
    private static readonly byte[] AdminCss = LoadResource("admin.css");
    private static readonly byte[] AdminJs = LoadResource("admin.js");
    private static readonly byte[] AlpineJs = LoadResource("alpine-csp.js");
    private static readonly byte[] EnterprisePage = LoadResource("enterprise.html");
    private static readonly byte[] EnterpriseJs = LoadResource("enterprise.js");
    private const string AdminSessionCookie = "__host-rf-admin";

    private readonly Config _config = master.Config;
    private WebApplication? _app;

    private static byte[] LoadResource(string name)
    {
        using Stream stream = typeof(AdminServer).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is missing from the assembly");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        string address = publicListener ? _config.PublicAddr : _config.AdminAddr;
        if (address.Length == 0)
        {
            return;
        }
        IPEndPoint endpoint;
        try
        {
            endpoint = Config.ResolveAdminEndpoint(address);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"invalid HTTP listen address \"{address}\": {error.Message}", error);
        }

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        if (publicListener && master.Account is { } accounts && password != null)
        {
            var delivery = new VerificationDeliveryQueue(accounts.Auth, password);
            builder.Services.AddSingleton(delivery);
            builder.Services.AddHostedService(_ => delivery);
        }
        builder.Services.AddSingleton(master.Requests);
        builder.Services.AddSingleton(new PublicWriteLimits(_config.TrustedProxies));
        builder.Services.AddSingleton(new HttpErrorState(() => master.Account is not null));
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            if (endpoint.Address.Equals(IPAddress.Any))
            {
                options.ListenAnyIP(endpoint.Port);
            }
            else
            {
                options.Listen(endpoint.Address, endpoint.Port);
            }
        });
        WebApplication app = builder.Build();
        // Cross-cutting HTTP contract, outermost first: the headers apply to
        // every reply, account failures become their JSON bodies, and public
        // writes are throttled before any handler runs.
        app.UseMasterHttpContract();
        if (!publicListener)
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        MapEndpoints(app);
        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        _app = app;
    }

    public async Task StopAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
            _app = null;
        }
    }

    private void MapEndpoints(WebApplication app)
    {
        string get = HttpMethods.Get, post = HttpMethods.Post, delete = HttpMethods.Delete, put = HttpMethods.Put;

        // Match all verbs so each endpoint can preserve its 404/405 body and auth precedence.
        void Map(string pattern, string? method, RequestDelegate handler, bool console = false,
            bool hideOtherMethods = false)
        {
            string[] segments = pattern.Split('/');
            app.Map(pattern, context =>
            {
                if (!ExactPath(context, segments))
                {
                    return NotFound(context);
                }
                if (console && !AdminAllowed(context))
                {
                    return Text(context, 401, "unauthorized\n");
                }
                // A loopback deployment may have no key. Reject browser simple requests
                // to authentication writes without changing legacy body handling.
                if (console && pattern.StartsWith("/api/auth-", StringComparison.Ordinal) && HttpMethods.IsPost(context.Request.Method))
                    RequireAuthJson(context.Request.ContentType);
                if (method is not null && !HttpMethods.Equals(context.Request.Method, method))
                {
                    return hideOtherMethods ? NotFound(context) : console
                        ? Text(context, 405, "method not allowed\n")
                        : Json(context, new ErrorResponse("method_not_allowed", "请求方法不支持"), 405);
                }
                return handler(context);
            });
        }

        if (!publicListener)
        {
            Map("/", null, c => Asset(c, oidc is not null && master.Account?.Auth.Settings.Mode != "local" ? EnterprisePage : AdminPage, "text/html; charset=utf-8"));
            // The deployment console stays reachable when "/" is the OIDC organization console.
            Map("/deployment", null, c => Asset(c, AdminPage, "text/html; charset=utf-8"));
            Map("/admin.css", null, c => Asset(c, AdminCss, "text/css; charset=utf-8"));
            Map("/admin.js", null, c => Asset(c, AdminJs, "text/javascript; charset=utf-8"));
            Map("/alpine-csp.js", null, c => Asset(c, AlpineJs, "text/javascript; charset=utf-8"));
            Map("/api/status", null, c => Json(c, master.Status()), console: true);
            Map("/api/trends", get, c => Json(c, AdminTrends.Build(master.Store!,
                int.TryParse(c.Request.Query["days"], out int days) ? days : 30)), console: true);
            Map("/api/ws", null, HandleAdminSocketAsync);
            Map("/api/audit", get, c => Json(c, new AuditResponse(master.Audit.Recent(
                int.TryParse(c.Request.Query["limit"], out int limit) ? Math.Clamp(limit, 1, 500) : 100))),
                console: true);
            Map("/api/forget-id", post, ForgetIdAsync, console: true);
            Map("/api/forwarders/drain", post, ForwarderDrainAsync, console: true);
            if (master.Organizations is EnterpriseDirectory joinDirectory)
            {
                Map("/api/orgs", get, c => Json(c, joinDirectory.Organizations()), console: true);
                Map("/api/join-links", null, async c =>
                {
                    if (HttpMethods.IsGet(c.Request.Method))
                    {
                        int limit = int.TryParse(c.Request.Query["limit"], out int parsed) ? Math.Clamp(parsed, 1, 100) : 50;
                        await Json(c, joinDirectory.JoinLinksFor(c.Request.Query["org"].ToString(), limit))
                            .ConfigureAwait(false);
                        return;
                    }
                    if (!HttpMethods.IsPost(c.Request.Method))
                    {
                        await NotFound(c).ConfigureAwait(false);
                        return;
                    }
                    using JsonDocument body = await ReadBodyAsync(c).ConfigureAwait(false);
                    await CreateJoinLinkAsync(c, joinDirectory, Field(body, "org"), "deployment-admin", adminKey: true)
                        .ConfigureAwait(false);
                }, console: true);
                Map("/api/join-links/revoke", post, async c =>
                {
                    using var body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                    string org = Field(body, "org"), id = Field(body, "id");
                    joinDirectory.RevokeJoinLink(org, "deployment-admin", id, adminKey: true);
                    await AdminOk(c, "join-link-revoke " + id).ConfigureAwait(false);
                }, console: true);
                Map("/api/devices/control", post, async c =>
                {
                    using var body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                    string device = Field(body, "device");
                    joinDirectory.SetDeviceControl(Field(body, "org"), "deployment-admin", device,
                        BoolField(body, "allow_control"), adminKey: true);
                    await AdminOk(c, "device-control " + device).ConfigureAwait(false);
                }, console: true);
            }
            if (master.Organizations is EnterpriseDirectory leases)
            {
                Map("/api/sessions", get, c => Json(c, new SessionsResponse(leases.ListAllSessions(
                    int.TryParse(c.Request.Query["limit"], out int limit) ? Math.Clamp(limit, 1, 500) : 200))),
                    console: true);
                Map("/api/sessions/revoke", post, async c =>
                {
                    using JsonDocument body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                    string id = Field(body, "id");
                    leases.RevokeSessionAsDeploymentAdmin(id);
                    master.NotifyResourcePolicyChanged();
                    await AdminOk(c, "session-revoke " + id).ConfigureAwait(false);
                }, console: true);
            }
        }
        // Load balancers and container health checks probe this. It reports
        // 503 when the database or a core loop is down so the master gets
        // restarted or alerted on instead of answering lookups half-dead.
        Map("/healthz", get, c =>
        {
            HealthReport health = master.Health();
            if (publicListener)
            {
                health = health with { Checks = health.Checks.Select(check => check with { Detail = "" }).ToList() };
            }
            return Json(c, health, health.Ok ? 200 : 503);
        });
        if (!publicListener)
        {
            if (master.Account is AccountService privateAccount)
            {
                MapAdminAccount(privateAccount);
                MapEntitlements(privateAccount, master.Organizations!);
                MapOrganizations(privateAccount, master.Organizations!);
                if (oidc is not null)
                {
                    Map("/enterprise.js", get, c => Asset(c, EnterpriseJs, "text/javascript; charset=utf-8"));
                    Map("/admin/v1/session/start", post, async c =>
                    {
                        RequireAdminOrigin(c);
                        Task<OidcStart> start;
                        lock (privateAccount.Auth.Gate)
                        {
                            if (privateAccount.Auth.Settings.Mode == "local") throw AccountAuth.Invalid();
                            start = oidc.Start(c.RequestAborted, admin: true);
                        }
                        await Json(c, await start.ConfigureAwait(false)).ConfigureAwait(false);
                    });
                    Map("/admin/v1/session/poll", post, async c =>
                    {
                        RequireAdminOrigin(c);
                        using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                        SessionResponse? session;
                        lock (privateAccount.Auth.Gate)
                            session = CompleteOidc(privateAccount, Field(body, "poll"), admin: true);
                        if (session is null)
                        {
                            c.Response.StatusCode = 204;
                            return;
                        }
                        c.Response.Cookies.Append(AdminSessionCookie, session.Token, AdminCookieOptions());
                        await Ok(c).ConfigureAwait(false);
                    });
                    Map("/admin/v1/session/logout", post, c =>
                    {
                        RequireAdminOrigin(c);
                        privateAccount.Logout(c.Request.Cookies[AdminSessionCookie] ?? "");
                        c.Response.Cookies.Delete(AdminSessionCookie, AdminCookieOptions());
                        return Ok(c);
                    });
                }
            }
            return;
        }
        Map("/v1/meta", get, c => Json(c, new MetaResponse("enterprise", _config.DeploymentId, true,
            Convert.ToHexString(_config.AccountPublicKey).ToLowerInvariant(), master.Account?.Auth.Settings.Mode == "oidc", _config.PublicRelay,
            _config.PublicOrigin)));

        if (master.Account is not AccountService account || master.Organizations is not EnterpriseDirectory orgs)
        {
            return;
        }

        Map("/v1/signin/start", post, async c =>
        {
            Task<OidcStart> pending;
            lock (account.Auth.Gate)
                pending = account.Auth.Settings.Mode == "oidc" ? oidc!.Start(c.RequestAborted) : Task.FromResult(password!.Start());
            OidcStart start = await pending.ConfigureAwait(false);
            await Json(c, start).ConfigureAwait(false);
        });
        Map("/v1/signin/poll", post, async c =>
        {
            using var body = await ReadBodyAsync(c).ConfigureAwait(false);
            string poll = Field(body, "poll");
            SessionResponse? session;
            lock (account.Auth.Gate)
            {
                string? external = account.Auth.Settings.Mode == "oidc" ? poll : password!.ExternalPoll(poll);
                session = external != null ? CompleteOidc(account, external) : CompletePassword(c, account, password!, poll);
            }
            if (session is null)
                c.Response.StatusCode = 204;
            else
                await Json(c, session).ConfigureAwait(false);
        });
        if (password is not null)
            Map("/v1/signin", null, c => SignInPageAsync(c, account, password));
        if (oidc is not null)
            MapOidcCallback();
        MapJoin(account, orgs);
        Map("/v1/logout", post, c =>
        {
            account.Logout(BearerToken(c));
            return Ok(c);
        });
        MapEntitlements(account, orgs);
        Map("/v1/me", get, c => Json(c, new UserResponse(account.PublicUser(RequireUser(c, account)))));
        Map("/v1/devices/refresh", post, async c =>
        {
            using JsonDocument body = await ReadBodyAsync(c).ConfigureAwait(false);
            byte[] hostKey = HostKey(body);
            var request = new RefreshRequest(Field(body, "device_id"), Field(body, "refresh_token"), hostKey);
            if (!orgs.RegisteredDevice(request.DeviceId))
                throw new AccountException(403, "forbidden", "Device is not enrolled in an organization");
            await Json(c, account.RefreshCert(request.DeviceId, request.RefreshToken, request.HostKey, orgs))
                .ConfigureAwait(false);
        });
        Map("/v1/devices", get, c =>
        {
            AccountUser user = RequireUser(c, account);
            List<AccountDeviceView> devices = orgs.VisibleDevices(user.Id).Select(d => new AccountDeviceView
            {
                DeviceId = d.Id, Name = d.Name, Owner = d.Owner == user.Id, Permission = d.Permission,
            }).ToList();
            return Json(c, new DevicesResponse(devices));
        });
        Map("/v1/devices/{deviceId}", delete, c =>
        {
            string id = Route(c, "deviceId");
            lock (account.Auth.Gate)
            {
                AccountUser user = RequireUser(c, account);
                orgs.RequireEnrollmentRole(user.Id);
                account.DeleteDeviceForOwner(user.Id, id);
                master.ForgetId(id);
                orgs.RecordActor(user.Id, "device_delete", id, admin: true);
                Record(c, "device_delete", user.Email, "device " + id);
            }
            return Ok(c);
        }, hideOtherMethods: true);
        Map("/v2/devices/{deviceId}/session-grants", post, async c =>
        {
            AccountUser actor = RequireUser(c, account);
            using var body = await ReadBodyAsync(c).ConfigureAwait(false);
            byte[] controller;
            try
            {
                controller = Convert.FromBase64String(Field(body, "controller_key"));
            }
            catch (FormatException)
            {
                throw new AccountException(400, "bad_controller_key", "Invalid controller public key");
            }
            byte[] grant;
            lock (account.Auth.Gate)
            {
                // The body read can outlive a credential change. Recheck before creating the lease.
                if (RequireUser(c, account).Id != actor.Id) throw AccountAuth.Invalid();
                grant = orgs.IssueGrant(account, _config.DeploymentId, actor.Id, Route(c, "deviceId"), controller,
                    Field(body, "session_id"));
            }
            await Json(c, new { grant = Convert.ToBase64String(grant) }, 201).ConfigureAwait(false);
        });

        Map("/v2/session-grants/{sessionId}/release", post, async c =>
        {
            AccountUser actor = RequireUser(c, account);
            RequireAuthJson(c.Request.ContentType);
            using var body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
            if (body.RootElement.EnumerateObject().Any()) throw AccountAuth.Bad("Expected an empty JSON object");
            string sessionId = Route(c, "sessionId");
            lock (account.Auth.Gate)
            {
                if (RequireUser(c, account).Id != actor.Id) throw AccountAuth.Invalid();
                account.Resources.ReleaseSession(actor.Id, sessionId);
                master.NotifyResourcePolicyChanged();
            }
            await Ok(c).ConfigureAwait(false);
        });

        void MapOidcCallback()
        {
            Map("/v1/oidc/callback", null, async c =>
            {
                if (account.Auth.Settings.Mode == "local") throw AccountAuth.Invalid();
                c.Response.Headers.CacheControl = "no-store";
                if (HttpMethods.IsGet(c.Request.Method))
                {
                    string approval = await oidc!.Authorize(c.Request.Query["state"].ToString(),
                        c.Request.Query["code"].ToString(), c.RequestAborted).ConfigureAwait(false);
                    c.Response.ContentType = "text/html; charset=utf-8";
                    await c.Response.WriteAsync($"""
                        <!doctype html><html lang="en"><meta charset="utf-8"><title>Confirm remoteflash sign-in</title>
                        <h1>Confirm remoteflash sign-in</h1>
                        <p>Continue only if you just started sign-in yourself. Never use a code another person sent you.</p>
                        <form method="post" action="/v1/oidc/callback">
                          <input type="hidden" name="approval" value="{approval}">
                          <label>Code displayed by remoteflash <input name="confirmation" required maxlength="12" autocomplete="off"></label>
                          <button>Confirm</button>
                        </form></html>
                        """, c.RequestAborted).ConfigureAwait(false);
                }
                else if (HttpMethods.IsPost(c.Request.Method) && c.Request.ContentLength is > 0 and <= 256)
                {
                    var form = await c.Request.ReadFormAsync(c.RequestAborted).ConfigureAwait(false);
                    oidc!.Approve(form["approval"].ToString(), form["confirmation"].ToString());
                    await Text(c, 200, "Sign-in verified. Return to remoteflash.\n").ConfigureAwait(false);
                }
                else
                {
                    await NotFound(c).ConfigureAwait(false);
                }
            });
        }

        void MapJoin(AccountService account, EnterpriseDirectory orgs)
        {
            // The token lives in the URL fragment, so it never reaches a proxy
            // log; the two POST endpoints carry it in the body instead.
            Map("/join", get, JoinPage);
            Map("/v1/join", post, async c =>
            {
                using var body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                JoinTarget target = orgs.ResolveJoinLink(Field(body, "token"));
                await Json(c, new JoinResponse("enterprise", _config.DeploymentId,
                    Convert.ToHexString(_config.AccountPublicKey).ToLowerInvariant(), _config.PublicRelay,
                    _config.PublicOrigin, target.OrganizationName, target.Name,
                    Math.Max(0, target.Expires - (long)Protocol.NowSeconds()))).ConfigureAwait(false);
            });
            Map("/v1/join/claim", post, async c =>
            {
                using var body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                byte[] hostKey = HostKey(body);
                if (hostKey.Length != Wire.IdentityKeySize)
                    throw new AccountException(400, "bad_host_key", "主机公钥长度不正确");
                // Whether this computer may control other computers is the
                // host's own setting and travels with the claim; the link
                // itself carries no policy.
                JoinClaim claim = orgs.ClaimJoinLink(account, Field(body, "token"), hostKey, Field(body, "name"),
                    BoolField(body, "allow_control"));
                Record(c, "join_claim", claim.Claim.UserId, "device " + claim.Claim.DeviceId);
                await Json(c, new JoinClaimResponse(claim.Claim.DeviceId, claim.Claim.Cert, claim.Claim.RefreshToken,
                    claim.Claim.UserId, claim.Claim.TenantId, claim.Claim.Plan, claim.AllowControl,
                    claim.OrganizationName), 201).ConfigureAwait(false);
            });
            Map("/v1/device/policy", post, async c =>
            {
                using var body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                byte[] hostKey = HostKey(body);
                string device = Field(body, "device_id"), refresh = Field(body, "refresh_token");
                if (!Protocol.ValidId(device) || !account.DeviceCredentialValid(device, refresh, hostKey))
                    throw new AccountException(401, "bad_device_credential", "设备凭据无效");
                DevicePolicy policy = orgs.PolicyFor(device);
                string owner = account.Store.EnterpriseTransaction(db => db.Devices.Where(d => d.DeviceId == device)
                    .Select(d => d.UserId).SingleOrDefault()) ?? throw AccountAuth.Invalid();
                var resources = account.Plans.Resolve(owner, device, orgs.OrganizationFor(owner)?.Id);
                await Json(c, new DevicePolicyResponse(policy.AllowControl, policy.Organization, resources,
                    PublicResourceUsage(account, owner, device))).ConfigureAwait(false);
            });
        }

        void MapEntitlements(AccountService service, EnterpriseDirectory directory)
        {
            Map("/v1/account/entitlements", get, c =>
            {
                string id = RequireUser(c, service).Id;
                return Json(c, new
                {
                    resourcePolicy = service.Plans.Resolve(id, null, directory.OrganizationFor(id)?.Id),
                    availablePlans = service.Plans.PublicCatalog(),
                    usage = PublicResourceUsage(service, id)
                });
            });
            Map("/v1/account/billing", get, c =>
            {
                string id = RequireUser(c, service).Id;
                return Json(c, service.Billing.ListStatements(id, 100));
            });
        }

        void MapOrganizations(AccountService account, EnterpriseDirectory orgs)
        {
            const string root = "/admin/v1/orgs/{orgId}";
            string Actor(HttpContext c) => RequireUser(c, account).Id;
            string Org(HttpContext c) => Route(c, "orgId");
            int Limit(HttpContext c) => int.TryParse(c.Request.Query["limit"], out int n) ? Math.Clamp(n, 1, 100) : 50;
            int Offset(HttpContext c) => int.TryParse(c.Request.Query["offset"], out int n) ? Math.Clamp(n, 0, 100000) : 0;
            var bootstrap = Admin(async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                string name = OrganizationName(body), member = Field(body, "member"), subject = Field(body, "subject");
                string email = Field(body, "email");
                if (oidc is not null && (subject.Length is < 1 or > 256 || subject.Any(char.IsControl)))
                    throw new AccountException(400, "bad_subject", "Identity provider subject required");
                var policy = account.Auth.Settings;
                var prepared = member.Length == 0 && oidc is not null && email.Length > 0 ? account.PrepareOidcUser(email) : null;
                Organization? organization = null;
                lock (account.Auth.Gate)
                {
                    account.Auth.RequireCurrent(policy);
                    if (prepared != null)
                        organization = account.CommitUser(prepared, (db, user) => EnterpriseDirectory.Bootstrap(db, name, user.Id, subject));
                    else
                        account.Auth.ChangeMember(member, password, db => organization = EnterpriseDirectory.Bootstrap(db, name, member, subject));
                }
                await Json(c, organization!, 201).ConfigureAwait(false);
            });
            Map("/admin/v1/orgs", null, c => c.Request.Method switch
            {
                "GET" => Json(c, orgs.OrganizationFor(Actor(c))),
                "POST" => bootstrap(c),
                _ => NotFound(c),
            });
            Map(root + "/members", get, c => Json(c, orgs.Members(Org(c), Actor(c), Limit(c), Offset(c))));
            Map(root + "/groups", get, c => Json(c, orgs.Groups(Org(c), Actor(c), Limit(c), Offset(c))));
            Map(root + "/devices", get, c => Json(c, orgs.Devices(Org(c), Actor(c), Limit(c), Offset(c))));
            Map(root + "/audit", get, c => Json(c, orgs.Audit(Org(c), Actor(c), Limit(c), Offset(c))));
            Map(root + "/members/{userId}/roles", put, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                string id = Route(c, "userId");
                lock (account.Auth.Gate)
                {
                    string actor = Actor(c);
                    account.Auth.ChangeMember(id, password, db => EnterpriseDirectory.SetRole(db, Org(c), actor, id, Field(body, "role")));
                    master.NotifyResourcePolicyChanged();
                }
                await Ok(c).ConfigureAwait(false);
            });
            Map(root + "/members/{userId}/oidc", put, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                string id = Route(c, "userId");
                lock (account.Auth.Gate)
                {
                    if (account.Auth.Settings.Mode == "local") throw AccountAuth.Bad("OIDC is disabled");
                    string actor = Actor(c);
                    account.Auth.ChangeMember(id, password, db => EnterpriseDirectory.AssignSubject(db, Org(c), actor, id, Field(body, "subject")));
                }
                await Ok(c).ConfigureAwait(false);
            });
            if (oidc is not null)
                Map(root + "/members/invite", post, async c =>
                {
                    string org = Org(c), actor = Actor(c);
                    using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                    string subject = Field(body, "subject");
                    var policy = account.Auth.Settings;
                    if (policy.Mode == "local") throw AccountAuth.Bad("OIDC is disabled");
                    orgs.RequireOrganizationAdmin(org, actor);
                    var user = account.PrepareOidcUser(Field(body, "email"));
                    lock (account.Auth.Gate)
                    {
                        account.Auth.RequireCurrent(policy);
                        if (Actor(c) != actor) throw AccountAuth.Invalid();
                        account.CommitUser(user, (db, inserted) => EnterpriseDirectory.AddMember(db, org, actor, inserted.Id, subject));
                    }
                    await Json(c, account.PublicUser(user), 201).ConfigureAwait(false);
                });
            Map(root + "/members/import", post, Admin(async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                string member = Field(body, "member");
                account.Auth.ChangeMember(member, password, db => EnterpriseDirectory.AddMember(db, Org(c), "bootstrap", member,
                    Field(body, "subject"), bootstrap: true));
                await Ok(c).ConfigureAwait(false);
            }));
            Map(root + "/groups/create", post, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                OrganizationGroup group;
                lock (account.Auth.Gate) group = orgs.CreateGroup(Org(c), Actor(c), OrganizationName(body));
                await Json(c, group, 201).ConfigureAwait(false);
            });
            Map(root + "/groups/{groupId}/members/{userId}", put, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                string state = Field(body, "state");
                if (state is not ("add" or "remove"))
                    throw new AccountException(400, "bad_state", "Expected add or remove");
                lock (account.Auth.Gate)
                    orgs.SetGroupMember(Org(c), Actor(c), Route(c, "groupId"), Route(c, "userId"), state == "add");
                master.NotifyResourcePolicyChanged();
                await Ok(c).ConfigureAwait(false);
            });
            Map(root + "/devices/{deviceId}/policy", put, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                lock (account.Auth.Gate)
                    orgs.SetDeviceAccess(Org(c), Actor(c), Field(body, "group"), Route(c, "deviceId"), Field(body, "permission"));
                master.NotifyResourcePolicyChanged();
                await Ok(c).ConfigureAwait(false);
            });
            Map(root + "/join-links", null, c => c.Request.Method switch
            {
                "GET" => Json(c, orgs.JoinLinks(Org(c), Actor(c), Limit(c), Offset(c))),
                "POST" => CreateJoinLinkAsync(c, orgs, Org(c), Actor(c)),
                _ => NotFound(c),
            });
            Map(root + "/join-links/{linkId}/revoke", post, c =>
            {
                lock (account.Auth.Gate) orgs.RevokeJoinLink(Org(c), Actor(c), Route(c, "linkId"));
                return Ok(c);
            });
            Map(root + "/devices/{deviceId}/control", put, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                lock (account.Auth.Gate) orgs.SetDeviceControl(Org(c), Actor(c), Route(c, "deviceId"), BoolField(body, "allow_control"));
                await Ok(c).ConfigureAwait(false);
            });
            Map(root + "/sessions", get, c => Json(c, orgs.ListSessions(Org(c), Actor(c), Limit(c), Offset(c))));
            Map(root + "/sessions/{sessionId}/revoke", post, c =>
            {
                lock (account.Auth.Gate) orgs.RevokeSession(Org(c), Actor(c), Route(c, "sessionId"));
                master.NotifyResourcePolicyChanged();
                return Ok(c);
            });
            Map(root + "/devices/{deviceId}/revoke", post, c =>
            {
                string device = Route(c, "deviceId");
                lock (account.Auth.Gate)
                {
                    string actor = Actor(c);
                    orgs.RequireDeviceAdmin(Org(c), actor, device);
                    account.DeleteDevice(device);
                    master.ForgetId(device);
                    orgs.RecordActor(actor, "device_revoke", device, admin: true);
                }
                return Ok(c);
            });
        }

        void MapAdminAccount(AccountService account)
        {
            Map("/v1/admin/audit/operations/{operationId}", get, Admin(c =>
            {
                string operation = Route(c, "operationId");
                if (!Guid.TryParseExact(operation, "N", out _)) throw AccountAuth.Bad("Invalid operation id");
                bool Matches(AuditEvent e)
                {
                    if (e.Kind != "plan") return false;
                    try { return JsonNode.Parse(e.Detail)?["operation"]?.ToString() == operation; }
                    catch (JsonException) { return false; }
                }
                var entry = account.Store.RecentAudit(AuditLog.MaxEvents).FirstOrDefault(Matches);
                return entry == null ? NotFound(c) : Json(c, entry);
            }));
            Map("/v1/admin/plans", null, Admin(async c =>
            {
                if (HttpMethods.IsGet(c.Request.Method))
                {
                    await Json(c, account.Plans.Snapshot());
                    return;
                }
                if (!HttpMethods.IsPost(c.Request.Method))
                {
                    await Json(c, new ErrorResponse("method_not_allowed", "GET or POST required"), 405);
                    return;
                }
                RequireAuthJson(c.Request.ContentType);
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                var request = Parse<JsonObject>(body.RootElement);
                string action = Field(body, "action");
                if (action is not ("save" or "delete" or "rollback" or "assign" or "override" or "pause" or "resume" or "extend" or "bonus"))
                    throw AccountAuth.Bad("Unknown plan action");
                var result = ApplyPlan(c, account, request);
                await Json(c, result);
            }));
            Map("/v1/admin/resources", get, Admin(c =>
            {
                string id = c.Request.Query["userId"].ToString();
                string device = c.Request.Query["deviceId"].ToString();
                lock (account.Auth.Gate)
                lock (account.ResourceGate)
                {
                var snapshot = account.Resources.Snapshot(id.Length == 0 ? null : id);
                JsonObject? policy = id.Length == 0 ? null : account.Plans.Resolve(id, device.Length == 0 ? null : device,
                    master.Organizations!.OrganizationFor(id)?.Id);
                // Preserve 64-bit serials as opaque strings, not timestamps.
                if (snapshot["deliveries"] is JsonArray deliveries)
                    foreach (var delivery in deliveries.OfType<JsonObject>())
                    {
                        delivery["serial"] = delivery["revision"]?.ToString();
                        var receiptPolicy = delivery["device"]?.ToString() == device ? policy : null;
                        delivery["validUntil"] = account.PolicyReceiptBoundary(delivery, receiptPolicy);
                        delivery["policySerial"] = delivery["validUntil"]!.GetValue<long>() > 0 ? delivery["serial"]?.DeepClone() : null;
                    }
                snapshot["serverTime"] = (long)Protocol.NowSeconds();
                if (policy != null)
                {
                    snapshot["resourcePolicy"] = policy;
                    snapshot["policySerial"] = (snapshot["deliveries"] as JsonArray)?.OfType<JsonObject>()
                        .FirstOrDefault(d => d["device"]?.ToString() == device)?["policySerial"]?.DeepClone();
                }
                return Json(c, snapshot);
                }
            }));
            Map("/api/auth-settings", null, async c =>
            {
                c.Response.Headers.CacheControl = "no-store";
                if (HttpMethods.IsPost(c.Request.Method))
                {
                    using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                    var settings = Parse<AuthSettings>(body.RootElement);
                    lock (account.Auth.Gate)
                    {
                        account.Auth.Configure(settings);
                        password?.Clear();
                        oidc?.Clear();
                    }
                    Record(c, "admin", "admin", "auth-settings " + settings.Mode);
                }
                else if (!HttpMethods.IsGet(c.Request.Method)) { await NotFound(c); return; }
                await Json(c, account.Auth.Settings.Redacted());
            }, console: true);
            Map("/api/auth-invites", post, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                var (code, expiresIn) = account.Auth.Invite(Field(body, "orgId"));
                Record(c, "admin", "admin", "auth-invite");
                c.Response.Headers.CacheControl = "no-store";
                await Json(c, new { code, expiresIn });
            }, console: true);
            Map("/api/auth-aliases", post, async c =>
            {
                using var body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                string RequiredString(string name) => body.RootElement.TryGetProperty(name, out var field) &&
                    field.ValueKind == JsonValueKind.String ? field.GetString()! : throw AccountAuth.Bad($"Missing or invalid {name}");
                string id = RequiredString("userId");
                account.Auth.SetAliases(id, RequiredString("username"), RequiredString("phone"), password);
                await AdminOk(c, "auth-aliases " + id).ConfigureAwait(false);
            }, console: true);
            Map("/api/auth-import", post, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                if (account.Auth.Settings.Mode == "oidc" || !body.RootElement.TryGetProperty("users", out var rows))
                    throw AccountAuth.Bad("Local users required");
                int created = account.Import(Parse<ImportUser[]>(rows));
                Record(c, "admin", "admin", "auth-import " + created);
                await Json(c, new { created });
            }, console: true);
            Map("/v1/admin/users", null, c =>
            {
                bool get = HttpMethods.IsGet(c.Request.Method);
                bool post = HttpMethods.IsPost(c.Request.Method) && account.Auth.Settings.Mode != "oidc";
                if (!get && !post)
                {
                    return Json(c, new ErrorResponse("method_not_allowed", "请求方法不支持"), 405);
                }
                return Admin(inner => get
                    ? Json(inner, account.AdminSnapshot())
                    : CreateEnterpriseUserAsync(inner, account))(c);
            });
            Map("/v1/admin/stats", get, Admin(c => Json(c, account.Stats())));
            Map("/v1/admin/billing/rates", null, Admin(async c =>
            {
                if (HttpMethods.IsGet(c.Request.Method))
                {
                    await Json(c, account.Billing.GetConfig()).ConfigureAwait(false);
                    return;
                }
                if (!HttpMethods.IsPost(c.Request.Method))
                {
                    await Json(c, new ErrorResponse("method_not_allowed", "GET or POST required"), 405).ConfigureAwait(false);
                    return;
                }
                RequireAuthJson(c.Request.ContentType);
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                var result = account.Billing.SetConfig(Parse<JsonObject>(body.RootElement));
                Record(c, "admin", "admin", "billing-rates " + result["currency"]);
                await Json(c, result).ConfigureAwait(false);
            }));
            Map("/v1/admin/billing/statements", null, Admin(async c =>
            {
                if (HttpMethods.IsGet(c.Request.Method))
                {
                    string? queryUser = c.Request.Query["userId"].ToString();
                    await Json(c, account.Billing.ListStatements(string.IsNullOrEmpty(queryUser) ? null : queryUser,
                        int.TryParse(c.Request.Query["limit"], out int limit) ? limit : 100)).ConfigureAwait(false);
                    return;
                }
                if (!HttpMethods.IsPost(c.Request.Method))
                {
                    await Json(c, new ErrorResponse("method_not_allowed", "GET or POST required"), 405).ConfigureAwait(false);
                    return;
                }
                RequireAuthJson(c.Request.ContentType);
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                string userId = Field(body, "userId");
                long start = LongField(body, "periodStart"), end = LongField(body, "periodEnd");
                var result = account.Billing.GenerateStatement(userId, start, end);
                Record(c, "admin", "admin", "billing-statement " + result["id"]);
                await Json(c, result).ConfigureAwait(false);
            }));
            Map("/v1/admin/billing/statements/{statementId}/settle", post, Admin(async c =>
            {
                RequireAuthJson(c.Request.ContentType);
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                string id = Route(c, "statementId");
                var result = account.Billing.SettleStatement(id, Parse<JsonObject>(body.RootElement));
                Record(c, "admin", "admin", "billing-settle " + id + " " + result["externalRef"]);
                await Json(c, result).ConfigureAwait(false);
            }));
            Map("/v1/admin/billing/statements/{statementId}/void", post, Admin(async c =>
            {
                RequireAuthJson(c.Request.ContentType);
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                string id = Route(c, "statementId");
                var result = account.Billing.VoidStatement(id, Field(body, "reason"));
                Record(c, "admin", "admin", "billing-void " + id);
                await Json(c, result).ConfigureAwait(false);
            }));
            Map("/v1/admin/users/{userId}/{action?}", post, Admin(c => SetUserAsync(c, account)), hideOtherMethods: true);
            Map("/v1/admin/devices/{deviceId}", delete, Admin(c =>
            {
                string id = Route(c, "deviceId");
                account.DeleteDevice(id);
                master.ForgetId(id);
                return AdminOk(c, "delete-device " + id);
            }), hideOtherMethods: true);
        }
    }

    private SessionResponse? CompleteOidc(AccountService account, string poll, bool admin = false)
    {
        if (account.Auth.Settings.Mode == "local") throw AccountAuth.Invalid();
        string? subject = oidc!.Consume(poll, admin);
        if (subject is null)
            return null;
        string id = master.Organizations!.AccountForSubject(subject) ??
            throw new AccountException(403, "forbidden", "No active organization membership");
        var (user, token) = account.SignInVerifiedMember(id);
        master.Organizations.RecordActor(user.Id, "oidc_login", "");
        return new SessionResponse(token, account.PublicUser(user));
    }

    private SessionResponse? CompletePassword(HttpContext context, AccountService account, PasswordSignIn signin, string poll)
    {
        string? userId = signin.Consume(poll);
        if (userId != null && !account.Auth.IsLocal(userId)) throw AccountAuth.Invalid();
        return userId is null
            ? null
            : CompleteLogin(context, account, userId, () => account.SignInVerifiedMember(userId));
    }

    private static bool ExactPath(HttpContext context, string[] template)
    {
        // Endpoint routing is case-insensitive and ignores a trailing slash.
        string[] actual = (context.Request.Path.Value ?? "/").Split('/');
        if (actual.Length != template.Length)
        {
            return false;
        }
        for (int i = 0; i < template.Length; i++)
        {
            bool match = template[i] switch
            {
                "{deviceId}" => Protocol.ValidId(actual[i]),
                "{userId}" or "{sessionId}" => AccountService.ValidUserId(actual[i]),
                "{orgId}" or "{groupId}" or "{linkId}" or "{operationId}" or "{statementId}" => Guid.TryParseExact(actual[i], "N", out _),
                "{action?}" => true,
                _ => actual[i] == template[i],
            };
            if (!match)
            {
                return false;
            }
        }
        return true;
    }

    private async Task ForgetIdAsync(HttpContext context)
    {
        using JsonDocument body = await ReadBodyAsync(context, limit: 4096).ConfigureAwait(false);
        var request = new ForgetIdRequest(Field(body, "id"));
        if (!Protocol.ValidId(request.Id))
        {
            await Text(context, 400, "bad request\n").ConfigureAwait(false);
            return;
        }
        if (!master.ForgetId(request.Id))
        {
            await Text(context, 404, "id is not bound\n").ConfigureAwait(false);
            return;
        }
        await AdminOk(context, "forget-id " + request.Id).ConfigureAwait(false);
    }

    private async Task ForwarderDrainAsync(HttpContext context)
    {
        using JsonDocument body = await ReadBodyAsync(context, limit: 4096).ConfigureAwait(false);
        string endpoint = Field(body, "endpoint");
        bool draining = body.RootElement.TryGetProperty("draining", out JsonElement value) &&
            value.ValueKind == JsonValueKind.True;
        if (!master.SetForwarderDraining(endpoint, draining))
        {
            await Text(context, 400, "bad request\n").ConfigureAwait(false);
            return;
        }
        await AdminOk(context, (draining ? "forwarder-drain " : "forwarder-enable ") + endpoint).ConfigureAwait(false);
    }

    private async Task SignInPageAsync(HttpContext context, AccountService account, PasswordSignIn signin)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsGet(context.Request.Method))
        {
            string state = context.Request.Query["state"].ToString();
            if (!signin.Pending(state))
            {
                await Text(context, 401, "Sign-in request is unknown or expired.\n").ConfigureAwait(false);
                return;
            }
            await WriteSignInPage(context, account.Auth.Settings, state).ConfigureAwait(false);
        }
        else if (HttpMethods.IsPost(context.Request.Method) && context.Request.HasFormContentType && context.Request.ContentLength is > 0 and <= 4096)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            string state = form["state"].ToString();
            if (!signin.Pending(state))
            {
                await Text(context, 401, "Sign-in request is unknown or expired.\n").ConfigureAwait(false);
                return;
            }
            string email = form["email"].ToString().Trim().ToLowerInvariant();
            string action = form["action"].ToString(), invite = form["invite"].ToString().Trim();
            var auth = account.Auth;
            try
            {
                if (action == "oidc")
                {
                    Task<string> external;
                    lock (auth.Gate)
                    {
                        if (auth.Settings.Mode != "mixed") throw AccountAuth.Invalid();
                        external = signin.ChooseOidc(state, (original, expires, finish) =>
                            oidc!.Start(context.RequestAborted, confirmation: original, expires: expires, finish: finish));
                    }
                    string url = await external.ConfigureAwait(false);
                    context.Response.ContentType = "text/html; charset=utf-8";
                    await context.Response.WriteAsync($"<a href=\"{WebUtility.HtmlEncode(url)}\">Continue to your identity provider</a>");
                    return;
                }
                if (form["send"] == "yes")
                {
                    context.RequestServices.GetRequiredService<VerificationDeliveryQueue>().Enqueue(state, action, email, invite,
                        HttpAudit.RequestHost(context, _config.TrustedProxies));
                    await WriteSignInPage(context, auth.Settings, state, "If eligible, you will receive a code. Enter it within three minutes.", email, action, invite);
                    return;
                }
                string secret = form["password"].ToString();
                string confirmation = form["confirmation"].ToString();
                var policy = auth.Settings;
                signin.CheckConfirmation(state, confirmation);
                Func<string> commit;
                if (action is "" or "password")
                {
                    var verified = VerifyLoginCredentials(context, account, email, secret);
                    commit = () => account.RecheckCredentials(email, verified).Id;
                }
                else
                {
                    commit = auth.PrepareVerification(state, action, email, invite, form["code"].ToString().Trim(), form["username"].ToString(), secret);
                }
                lock (auth.Gate)
                {
                    auth.RequireCurrent(policy);
                    signin.Approve(state, confirmation, () =>
                    {
                        string id = commit();
                        if (action == "reset") signin.Revoke(id);
                        if (action is "reset" or "register" or "login") Record(context, "auth", id, action);
                        return id;
                    });
                }
                await Text(context, 200, "Sign-in verified. Return to remoteflash.\n").ConfigureAwait(false);
            }
            catch (AccountException error) when (error.Status is 400 or 401 or 403 or 409)
            {
                if (!signin.Pending(state))
                    await Text(context, 401, "Sign-in request is unknown or expired.\n").ConfigureAwait(false);
                else
                    await WriteSignInPage(context, auth.Settings, state, error.Message, email, action, invite).ConfigureAwait(false);
            }
        }
        else
        {
            await NotFound(context).ConfigureAwait(false);
        }
    }

    private static Task WriteSignInPage(HttpContext context, AuthSettings settings, string state, string? error = null,
        string email = "", string selected = "", string invite = "")
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        string hidden = $"<input type=\"hidden\" name=\"state\" value=\"{WebUtility.HtmlEncode(state)}\">";
        var page = new StringBuilder($"""
            <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Sign in to remoteflash</title>
            <h1>Sign in to remoteflash</h1>
            <p>Continue only if you just started sign-in yourself. Never use a code another person sent you.</p>
            <p role="status">{WebUtility.HtmlEncode(error)}</p>
            """);
        if (settings.Mode == "mixed")
            page.Append($"<form method=\"post\" action=\"/v1/signin\">{hidden}<button name=\"action\" value=\"oidc\">Organization sign-in (OIDC)</button></form>");
        string[] logins = [settings.EmailPassword ? "Email" : "", settings.UsernamePassword ? "Username" : "", settings.PhonePassword ? "Phone (+country code)" : ""];
        string methods = string.Join(" or ", logins.Where(s => s != ""));
        string destination = settings.EmailCode ? settings.SmsCode ? "Email or phone (+country code)" : "Email" : "Phone (+country code)";
        if (methods != "") Form("password", "Sign in with password", methods);
        if (settings.EmailCode || settings.SmsCode)
        {
            Form("login", "Sign in with verification code", destination);
            if (methods != "") Form("reset", "Reset password and sign in", destination);
        }
        if (settings.Registration != "closed") Form("register", "Create account and sign in", "Email");
        return context.Response.WriteAsync(page.Append("</html>").ToString(), context.RequestAborted);

        void Form(string action, string title, string label)
        {
            bool expand = action == selected || selected == "" && action == (methods != "" ? "password" : "login");
            page.Append($"""
                <details {(expand ? "open" : "")}><summary>{title}</summary>
                <form method="post" action="/v1/signin">{hidden}<input type="hidden" name="action" value="{action}">
                <p><label>{label} <input name="email" value="{WebUtility.HtmlEncode(email)}" required maxlength="254" autocomplete="username"></label></p>
                """);
            if (action == "register" && settings.Registration == "invite")
                page.Append($"<p><label>Invitation <input name=\"invite\" required value=\"{WebUtility.HtmlEncode(invite)}\"></label></p>");
            if (action != "password")
                page.Append("""<p><label>Verification code <input name="code" inputmode="numeric" maxlength="6" autocomplete="one-time-code" required></label></p>""");
            if (action == "register" && settings.UsernamePassword)
                page.Append("""<p><label>Username <input name="username" maxlength="64" required></label></p>""");
            if (action != "login")
                page.Append($"""<p><label>{(action == "password" ? "Password" : "New password (8–128 characters)")} <input type="password" name="password" required maxlength="128" autocomplete="{(action == "password" ? "current-password" : "new-password")}"></label></p>""");
            page.Append($"""
                <p><label>Code displayed by remoteflash <input name="confirmation" required maxlength="12" autocomplete="off"></label></p>
                <button type="submit">{title}</button>
                """);
            if (action != "password")
                page.Append("""<button type="submit" name="send" value="yes" formnovalidate>Send verification code</button>""");
            page.Append("</form></details><hr>");
        }
    }

    private AccountUser VerifyLoginCredentials(HttpContext context, AccountService account, string email, string password)
    {
        email = email.Trim().ToLowerInvariant();
        string remote = HttpAudit.RequestHost(context, _config.TrustedProxies);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan wait = master.Logins.RetryAfter(email, remote, now);
        if (wait > TimeSpan.Zero)
        {
            // No audit row while blocked: the block itself was recorded when it
            // started, and an unauthenticated flood must not turn into a stream
            // of database writes.
            throw RateLimited(context, wait);
        }
        try
        {
            return account.VerifyCredentials(email, password);
        }
        catch (AccountException error)
        {
            if (error.Status == 401)
            {
                TimeSpan block = master.Logins.Failure(email, remote, now);
                if (block > TimeSpan.Zero)
                {
                    Record(context, "login_blocked", email, "too many failures");
                    throw RateLimited(context, block);
                }
            }
            Record(context, "login_fail", email, error.Code, quiet: true);
            throw;
        }
    }

    private SessionResponse CompleteLogin(HttpContext context, AccountService account, string auditFallback,
        Func<(AccountUser User, string Token)> issueSession)
    {
        AccountUser? actor = null;
        try
        {
            (AccountUser user, string token) = issueSession();
            actor = user;
            if (master.Organizations is { } orgs && orgs.OrganizationFor(user.Id) is null)
            {
                account.Logout(token);
                throw new AccountException(403, "forbidden", "No organization membership");
            }
            master.Logins.Success(user.Email);
            Record(context, "login_ok", user.Email, "session issued");
            return new SessionResponse(token, account.PublicUser(user));
        }
        catch (AccountException error)
        {
            Record(context, "login_fail", actor?.Email ?? auditFallback, error.Code, quiet: true);
            throw;
        }
    }

    private async Task CreateEnterpriseUserAsync(HttpContext context, AccountService account)
    {
        using JsonDocument body = await ReadBodyAsync(context).ConfigureAwait(false);
        string email = Field(body, "email"), password = Field(body, "password");
        string role = Field(body, "role");
        string requestedOrg = Field(body, "org").Trim();
        string orgName = Field(body, "org_name").Trim();
        if (requestedOrg == "") requestedOrg = Field(body, "orgId").Trim();
        var created = ProvisionEnterpriseUser(account, _config.DeploymentId, email, password, role, requestedOrg, orgName,
            Field(body, "username"), Field(body, "phone"));
        Record(context, "admin", "admin", "create-user " + created.User.Id);
        await Json(context, created, 201).ConfigureAwait(false);
    }

    internal static EnterpriseCreatedUser ProvisionEnterpriseUser(AccountService account, string deploymentId,
        string email, string password, string role, string requestedOrg, string orgName, string username = "", string phone = "")
    {
        role = role.Trim();
        if (role.Length == 0)
            role = "member";
        if (role is not ("admin" or "member"))
            throw new AccountException(400, "bad_role", "Invalid member role");
        return account.ProvisionUser(email, password, (db, user) =>
        {
            string org;
            string effectiveRole = role;
            if (requestedOrg.Length > 0)
            {
                org = requestedOrg;
                EnterpriseDirectory.AddPasswordMember(db, org, user.Id, effectiveRole);
            }
            else
            {
                var organizations = EnterpriseDirectory.Organizations(db);
                if (organizations.Count == 1)
                {
                    org = organizations[0].Id;
                    EnterpriseDirectory.AddPasswordMember(db, org, user.Id, effectiveRole);
                }
                else if (organizations.Count == 0)
                {
                    string name = OrganizationName(orgName.Length > 0 ? orgName : deploymentId);
                    var organization = EnterpriseDirectory.Bootstrap(db, name, user.Id, "");
                    org = organization.Id;
                    effectiveRole = "admin";
                }
                else
                {
                    throw new AccountException(400, "org_required", "Organization required");
                }
            }
            var aliases = AccountAuth.AddAliases(db, user.Id, username, phone);
            return new EnterpriseCreatedUser(new AccountAdminUser(user.Id, user.Email, user.Plan, user.Status,
                user.CreatedAt, Convert.ToBase64String(user.TenantId), aliases.Username, aliases.Phone, effectiveRole), org, effectiveRole);
        });
    }

    private JsonObject ApplyPlan(HttpContext context, AccountService account, JsonObject request)
    {
        if (request["action"]?.ToString() == "save" && request["plan"] is JsonObject plan &&
            string.IsNullOrWhiteSpace(plan["id"]?.ToString())) plan["id"] = Guid.NewGuid().ToString("N");
        lock (account.Auth.Gate)
        lock (account.ResourceGate)
        {
            JsonObject before = account.Plans.Snapshot();
            JsonObject result = account.Store.WithPlanAudit(account, db => AuditLog.PersistPlan(db, request, before,
                HttpAudit.RequestHost(context, _config.TrustedProxies)), () => account.Plans.Apply(request));
            master.NotifyResourcePolicyChanged();
            return result;
        }
    }

    private async Task SetUserAsync(HttpContext context, AccountService account)
    {
        string id = Route(context, "userId"), action = Route(context, "action");
        if (action is "role" or "plan") RequireAuthJson(context.Request.ContentType);
        using JsonDocument body = await ReadBodyAsync(context).ConfigureAwait(false);
        if (action is not ("plan" or "status" or "password" or "role"))
        {
            await NotFound(context).ConfigureAwait(false);
            return;
        }
        var request = new UserChangeRequest(Field(body, body.RootElement.TryGetProperty("value", out _) ? "value" : action));
        if (action == "plan")
        {
            ApplyPlan(context, account, new JsonObject { ["action"] = "assign", ["planId"] = request.Value,
                ["userIds"] = new JsonArray(id) });
            await Ok(context).ConfigureAwait(false);
            return;
        }
        var reset = action == "password" ? account.PrepareAdminReset(id, request.Value) : null;
        string detail;
        lock (account.Auth.Gate)
        switch (action)
        {
            case "role":
                account.Auth.SetRole(id, request.Value, password);
                detail = $"role {id}={request.Value}";
                break;
            case "status":
                account.SetStatus(id, request.Value, password);
                detail = $"status {id}={request.Value}";
                break;
            default:
                reset!();
                password?.Revoke(id);
                detail = "reset-password " + id;
                break;
        }
        if (action is "role" or "status" or "password")
            master.NotifyResourcePolicyChanged();
        Record(context, "admin", "admin", detail);
        await Ok(context).ConfigureAwait(false);
    }

    // Customer responses expose counts and accounting totals, never session or
    // device identities. Device credentials additionally restrict live state to
    // that device; accounting totals remain the owner's quota usage.
    private static JsonObject PublicResourceUsage(AccountService account, string userId, string? deviceId = null)
    {
        JsonObject snapshot = account.Resources.Snapshot(userId);
        var sessions = new JsonArray();
        if (snapshot["sessions"] is JsonArray active)
            foreach (JsonObject session in active.OfType<JsonObject>())
                if (deviceId is null || session["device"]?.GetValue<string>() == deviceId)
                    sessions.Add(new JsonObject());

        var usage = new JsonArray();
        if (snapshot["usage"] is JsonArray rows)
            foreach (JsonObject row in rows.OfType<JsonObject>())
            {
                var total = new JsonObject();
                foreach (string key in new[] { "date", "seconds", "relayBytes", "reservedBytes" })
                    total[key] = row[key]?.DeepClone();
                usage.Add(total);
            }

        var deliveries = new JsonArray();
        if (snapshot["deliveries"] is JsonArray states)
            foreach (JsonObject state in states.OfType<JsonObject>())
            {
                if (deviceId is not null && state["device"]?.GetValue<string>() != deviceId) continue;
                var delivery = new JsonObject();
                foreach (string key in new[] { "status", "sent", "acknowledged" })
                    delivery[key] = state[key]?.DeepClone();
                deliveries.Add(delivery);
            }
        return new JsonObject { ["sessions"] = sessions, ["usage"] = usage, ["deliveries"] = deliveries };
    }

    private static readonly JsonSerializerOptions SocketJson = new(JsonSerializerDefaults.Web);
    private const string SocketProtocol = "rf-admin";
    private const string SocketKeyPrefix = "rf-key.";

    private async Task HandleAdminSocketAsync(HttpContext context)
    {
        if (!AdminSocketAllowed(context, out string? selectedProtocol))
        {
            await Text(context, 401, "unauthorized\n").ConfigureAwait(false);
            return;
        }
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await Json(context, new ErrorResponse("method_not_allowed", "请求方法不支持"), 405).ConfigureAwait(false);
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await Text(context, 400, "websocket required\n").ConfigureAwait(false);
            return;
        }
        if (!SameOriginForBrowser(context))
        {
            await Text(context, 403, "forbidden\n").ConfigureAwait(false);
            return;
        }
        using WebSocket socket = selectedProtocol is null
            ? await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false)
            : await context.WebSockets.AcceptWebSocketAsync(selectedProtocol).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        try
        {
            StatusResponse status = master.Status();
            string statusJson = JsonSerializer.Serialize(status, SocketJson);
            var recent = master.Audit.Recent(200);
            long lastAuditId = recent.Select(e => e.Id).DefaultIfEmpty(0).Max();
            var stats = master.Account?.Stats();
            string? statsJson = stats is null ? null : JsonSerializer.Serialize(stats, SocketJson);
            await SendSocketAsync(socket, JsonSerializer.Serialize(new
            {
                type = "hello", status, stats, audit = recent,
                serverTime = (long)Protocol.NowSeconds(),
            }, SocketJson), stop.Token).ConfigureAwait(false);

            Task receive = Task.Run(async () =>
            {
                byte[] buffer = new byte[256];
                try
                {
                    while (!stop.IsCancellationRequested && socket.State == WebSocketState.Open)
                    {
                        WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, stop.Token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            try
                            {
                                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", stop.Token)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException)
                            {
                            }
                            break;
                        }
                    }
                }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException)
                {
                }
            }, stop.Token);

            int tick = 0;
            while (!stop.IsCancellationRequested && socket.State == WebSocketState.Open && !receive.IsCompleted)
            {
                await Task.Delay(500, stop.Token).ConfigureAwait(false);
                tick++;
                if (master.Store is { } store)
                {
                    var newer = store.RecentAuditAfter(lastAuditId, 500);
                    if (newer.Count > 0)
                    {
                        lastAuditId = newer[^1].Id;
                        await SendSocketAsync(socket, JsonSerializer.Serialize(new { type = "audit", events = newer },
                            SocketJson), stop.Token).ConfigureAwait(false);
                    }
                }
                var current = master.Status();
                string currentJson = JsonSerializer.Serialize(current, SocketJson);
                if (currentJson != statusJson)
                {
                    statusJson = currentJson;
                    await SendSocketAsync(socket, JsonSerializer.Serialize(new { type = "status", status = current },
                        SocketJson), stop.Token).ConfigureAwait(false);
                }
                if (tick % 10 == 0 && master.Account is { } account)
                {
                    var currentStats = account.Stats();
                    string currentStatsJson = JsonSerializer.Serialize(currentStats, SocketJson);
                    if (currentStatsJson != statsJson)
                    {
                        statsJson = currentStatsJson;
                        await SendSocketAsync(socket, JsonSerializer.Serialize(new { type = "stats", stats = currentStats },
                            SocketJson), stop.Token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException
                                          or ObjectDisposedException or IOException)
        {
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException
                                                  or ObjectDisposedException or IOException)
                {
                }
            }
        }
    }

    private static Task SendSocketAsync(WebSocket socket, string text, CancellationToken cancellationToken) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

    private bool AdminSocketAllowed(HttpContext context, out string? selectedProtocol)
    {
        selectedProtocol = null;
        string key = BearerToken(context);
        if (key.Length == 0)
            key = context.Request.Headers["X-Admin-Key"].ToString();
        bool protocolOffered = false;
        if (key.Length == 0)
        {
            foreach (string token in context.Request.Headers.SecWebSocketProtocol.ToString()
                         .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (token.Equals(SocketProtocol, StringComparison.Ordinal))
                    protocolOffered = true;
                else if (token.StartsWith(SocketKeyPrefix, StringComparison.Ordinal) && key.Length == 0)
                    key = DecodeSocketKey(token[SocketKeyPrefix.Length..]);
            }
        }
        if (_config.AdminKey.Length == 0)
        {
            if (!HttpAudit.RemoteIsLoopback(HttpAudit.RequestHost(context, _config.TrustedProxies))) return false;
            if (protocolOffered) selectedProtocol = SocketProtocol;
            return true;
        }
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key),
                Encoding.UTF8.GetBytes(_config.AdminKey)))
            return false;
        if (protocolOffered) selectedProtocol = SocketProtocol;
        return true;
    }

    private static string DecodeSocketKey(string encoded)
    {
        try
        {
            string text = encoded.Replace('-', '+').Replace('_', '/');
            text += (text.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
            return Encoding.UTF8.GetString(Convert.FromBase64String(text));
        }
        catch (Exception error) when (error is FormatException or ArgumentException)
        {
            return "";
        }
    }

    private static bool SameOriginForBrowser(HttpContext context)
    {
        string origin = context.Request.Headers.Origin.ToString();
        if (origin.Length == 0) return true;
        return Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) &&
               string.Equals(uri.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    private bool AdminAllowed(HttpContext context)
    {
        if (_config.AdminKey.Length == 0)
        {
            return HttpAudit.RemoteIsLoopback(HttpAudit.RequestHost(context, _config.TrustedProxies));
        }
        string key = BearerToken(context);
        if (key.Length == 0)
        {
            key = context.Request.Headers["X-Admin-Key"].ToString();
        }
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(_config.AdminKey));
    }

    private static T Parse<T>(JsonElement value) where T : class
    {
        try { return value.Deserialize<T>(JsonSerializerOptions.Web) ?? throw AccountAuth.Bad("Missing data"); }
        catch (JsonException) { throw AccountAuth.Bad("Invalid data"); }
    }

    internal static void RequireAuthJson(string? contentType)
    {
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var media) ||
            !string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw new AccountException(415, "unsupported_media_type", "Content-Type application/json required");
    }

    private RequestDelegate Admin(RequestDelegate handler) => context =>
        AdminAllowed(context) ? handler(context) : throw new AccountException(403, "forbidden", "管理员密钥无效");

    private AccountUser RequireUser(HttpContext context, AccountService account)
    {
        string token = BearerToken(context);
        if (!publicListener && oidc is not null && token.Length == 0)
        {
            token = context.Request.Cookies[AdminSessionCookie] ?? "";
            if (!HttpMethods.IsGet(context.Request.Method))
                RequireAdminOrigin(context);
        }
        (AccountUser user, bool ok) = account.UserForToken(token);
        if (!ok)
            throw new AccountException(401, "unauthorized", "请先登录");
        if (master.Organizations is { } orgs && orgs.OrganizationFor(user.Id) is null)
            throw new AccountException(403, "forbidden", "No organization membership");
        return user;
    }

    private void RequireAdminOrigin(HttpContext context)
    {
        if (context.Request.Headers.Origin.ToString() != _config.OidcAdminOrigin)
            throw new AccountException(403, "wrong_origin", "Private console origin required");
    }

    private static CookieOptions AdminCookieOptions() => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/",
    };

    private static string OrganizationName(JsonDocument body) => OrganizationName(Field(body, "name"));

    private static string OrganizationName(string name)
    {
        name = name.Trim();
        return name.Length is > 0 and <= 64 ? name : throw new AccountException(400, "bad_name", "Invalid name");
    }

    private static string BearerToken(HttpContext context)
    {
        string header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : "";
    }

    private static AccountException RateLimited(HttpContext context, TimeSpan wait)
    {
        context.Response.Headers.RetryAfter = HttpAudit.RetryAfterHeader(wait);
        return new AccountException(429, "rate_limited", "尝试过于频繁，请稍后再试");
    }

    private Task AdminOk(HttpContext context, string detail)
    {
        Record(context, "admin", "admin", detail);
        return Ok(context);
    }

    private void Record(HttpContext context, string kind, string actor, string detail, bool quiet = false)
    {
        var audit = new AuditEvent { Kind = kind, Actor = actor, Detail = detail,
            Remote = HttpAudit.RequestHost(context, _config.TrustedProxies) };
        if (quiet)
        {
            master.Audit.Add(audit);
        }
        else
        {
            master.Audit.Record(audit);
        }
    }

    private async Task CreateJoinLinkAsync(HttpContext context, EnterpriseDirectory orgs, string org, string actor,
        bool adminKey = false)
    {
        if (_config.PublicOrigin.Length == 0)
        {
            throw new AccountException(409, "public_origin_missing",
                "Set --public-origin on the master before issuing registration links");
        }
        using JsonDocument body = await ReadBodyAsync(context).ConfigureAwait(false);
        JoinLinkIssue issue;
        var account = master.Account!;
        lock (account.Auth.Gate)
        {
            if (!adminKey && RequireUser(context, account).Id != actor) throw AccountAuth.Invalid();
            issue = orgs.CreateJoinLink(org, actor, Field(body, "name"), IntField(body, "max_uses", 1),
                IntField(body, "expires_in", 0), adminKey);
        }
        await Json(context, new JoinLinkResponse(issue.Link.Id, $"{_config.PublicOrigin}/join#{issue.Token}",
            issue.Token, issue.Link.Name, Math.Max(0, issue.Link.Expires - (long)Protocol.NowSeconds()),
            issue.Link.MaxUses), 201).ConfigureAwait(false);
    }

    // Opened in a browser by someone who clicked the link instead of pasting
    // it. The token stays in the fragment, so this page never sees it.
    private static Task JoinPage(HttpContext context)
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsync("""
            <!doctype html><html lang="en"><meta charset="utf-8"><title>Join this remoteflash server</title>
            <h1>Join this remoteflash server</h1>
            <p>This link registers a computer with its organization. It is not a web page.</p>
            <ol>
              <li>Open remoteflash on the computer you want to register.</li>
              <li>Go to Settings, choose the enterprise server and paste the whole link you were given.</li>
            </ol>
            <p>The application reads everything else from the server; nothing else has to be typed.</p>
            </html>
            """, context.RequestAborted);
    }

    private static int IntField(JsonDocument body, string key, int fallback) =>
        body.RootElement.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int number) ? number : fallback;

    private static long LongField(JsonDocument body, string key) =>
        body.RootElement.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long number) ? number : 0;

    private static bool BoolField(JsonDocument body, string key) =>
        body.RootElement.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static string Route(HttpContext context, string key) => context.Request.RouteValues[key] as string ?? "";

    private static string Field(JsonDocument body, string key) =>
        body.RootElement.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static byte[] HostKey(JsonDocument body)
    {
        try
        {
            return Convert.FromBase64String(Field(body, "host_key"));
        }
        catch (FormatException)
        {
            throw new AccountException(400, "bad_host_key", "主机公钥不是 base64");
        }
    }

    // Bodies were accepted regardless of Content-Type, with case-sensitive string fields and explicit size limits.
    private static async Task<JsonDocument> ReadBodyAsync(HttpContext context, int limit = AccountService.MaxBody)
    {
        if (context.Request.ContentLength is > AccountService.MaxBody)
        {
            throw new AccountException(400, "bad_request", "请求体过大或为空");
        }
        byte[] buffer = new byte[limit + 1];
        int total = await context.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false)
            .ConfigureAwait(false);
        if (total == 0 || total > limit)
        {
            throw new AccountException(400, "bad_request", "请求体过大或为空");
        }
        try
        {
            JsonDocument body = JsonDocument.Parse(buffer.AsMemory(0, total));
            if (body.RootElement.ValueKind == JsonValueKind.Object)
            {
                return body;
            }
            body.Dispose();
        }
        catch (JsonException)
        {
        }
        throw new AccountException(400, "bad_json", "请求体不是 JSON");
    }

    private static Task Asset(HttpContext context, byte[] content, string type)
    {
        context.Response.ContentType = type;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.Body.WriteAsync(content).AsTask();
    }

    private sealed record RefreshRequest(string DeviceId, string RefreshToken, byte[] HostKey);
    private sealed record UserChangeRequest(string Value);
    internal sealed record EnterpriseCreatedUser(AccountAdminUser User, string Org, string Role);
    private sealed record ForgetIdRequest(string Id);

    private sealed record MetaResponse(string Mode,
        [property: JsonPropertyName("deployment_id")] string DeploymentId,
        [property: JsonPropertyName("account_required")] bool AccountRequired,
        [property: JsonPropertyName("issuer_key")] string IssuerKey,
        bool Oidc, string Relay,
        [property: JsonPropertyName("account_origin")] string AccountOrigin);
    private sealed record JoinResponse(string Mode,
        [property: JsonPropertyName("deployment_id")] string DeploymentId,
        [property: JsonPropertyName("issuer_key")] string IssuerKey, string Relay,
        [property: JsonPropertyName("account_origin")] string AccountOrigin, string Organization, string Name,
        [property: JsonPropertyName("expires_in")] long ExpiresIn);
    private sealed record JoinClaimResponse(
        [property: JsonPropertyName("device_id")] string DeviceId, string Cert,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        [property: JsonPropertyName("user_id")] string UserId,
        [property: JsonPropertyName("tenant_id")] string TenantId, string Plan,
        [property: JsonPropertyName("allow_control")] bool AllowControl, string Organization);
    private sealed record JoinLinkResponse(string Id, string Url, string Token, string Name,
        [property: JsonPropertyName("expires_in")] long ExpiresIn,
        [property: JsonPropertyName("max_uses")] int MaxUses);
    private sealed record DevicePolicyResponse(
        [property: JsonPropertyName("allow_control")] bool AllowControl, string Organization,
        JsonObject ResourcePolicy, JsonNode? Usage);
    private sealed record SessionsResponse(List<SessionLease> Sessions);
    private sealed record AuditResponse(List<AuditEvent> Events);
    private sealed record SessionResponse(string Token, AccountPublicUser User);
    private sealed record UserResponse(AccountPublicUser User);
    private sealed record DevicesResponse(List<AccountDeviceView> Devices);
}
