// Legacy shares a listener; enterprise maps public and private routes on separate listeners.

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Remoteflash.Master;

public sealed class AdminServer(Master master, bool publicListener = false, OidcLogin? oidc = null,
    PasswordSignIn? password = null)
{
    private static readonly byte[] AdminPage = LoadResource("admin.html");
    private static readonly byte[] AdminCss = LoadResource("admin.css");
    private static readonly byte[] AdminJs = LoadResource("admin.js");
    private static readonly byte[] AlpineJs = LoadResource("alpine-csp.js");
    private static readonly byte[] EnterprisePage = LoadResource("enterprise.html");
    private static readonly byte[] EnterpriseJs = LoadResource("enterprise.js");
    private const string AdminSessionCookie = "__Host-rf-admin";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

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
        app.Use(HandleErrorsAsync);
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
        void Map(string pattern, string? method, RequestDelegate handler, bool legacyAdmin = false,
            bool hideOtherMethods = false)
        {
            string[] segments = pattern.Split('/');
            app.Map(pattern, context =>
            {
                if (!ExactPath(context, segments))
                {
                    return NotFound(context);
                }
                if (legacyAdmin && !AdminAllowed(context))
                {
                    return Text(context, 401, "unauthorized\n");
                }
                if (method is not null && !HttpMethods.Equals(context.Request.Method, method))
                {
                    return hideOtherMethods ? NotFound(context) : legacyAdmin
                        ? Text(context, 405, "method not allowed\n")
                        : Json(context, new ErrorResponse("method_not_allowed", "请求方法不支持"), 405);
                }
                return handler(context);
            });
        }

        if (!publicListener)
        {
            Map("/", null, c => Asset(c, oidc is not null ? EnterprisePage : AdminPage, "text/html; charset=utf-8"));
            // The deployment console stays reachable when "/" is the OIDC organization console.
            Map("/deployment", null, c => Asset(c, AdminPage, "text/html; charset=utf-8"));
            Map("/admin.css", null, c => Asset(c, AdminCss, "text/css; charset=utf-8"));
            Map("/admin.js", null, c => Asset(c, AdminJs, "text/javascript; charset=utf-8"));
            Map("/alpine-csp.js", null, c => Asset(c, AlpineJs, "text/javascript; charset=utf-8"));
            Map("/api/status", null, c => Json(c, master.Status()), legacyAdmin: true);
            Map("/api/audit", get, c => Json(c, new AuditResponse(master.Audit.Recent(
                int.TryParse(c.Request.Query["limit"], out int limit) ? Math.Clamp(limit, 1, 500) : 100))),
                legacyAdmin: true);
            Map("/api/forget-id", post, ForgetIdAsync, legacyAdmin: true);
            Map("/api/forwarders/drain", post, ForwarderDrainAsync, legacyAdmin: true);
            if (master.Organizations is EnterpriseDirectory joinDirectory)
            {
                Map("/api/orgs", get, c => Json(c, joinDirectory.Organizations()), legacyAdmin: true);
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
                }, legacyAdmin: true);
                Map("/api/join-links/revoke", post, async c =>
                {
                    using var body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                    string org = Field(body, "org"), id = Field(body, "id");
                    joinDirectory.RevokeJoinLink(org, "deployment-admin", id, adminKey: true);
                    await AdminOk(c, "join-link-revoke " + id).ConfigureAwait(false);
                }, legacyAdmin: true);
                Map("/api/devices/control", post, async c =>
                {
                    using var body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                    string device = Field(body, "device");
                    joinDirectory.SetDeviceControl(Field(body, "org"), "deployment-admin", device,
                        BoolField(body, "allow_control"), adminKey: true);
                    await AdminOk(c, "device-control " + device).ConfigureAwait(false);
                }, legacyAdmin: true);
            }
            if (master.Organizations is EnterpriseDirectory leases)
            {
                Map("/api/sessions", get, c => Json(c, new SessionsResponse(leases.ListAllSessions(
                    int.TryParse(c.Request.Query["limit"], out int limit) ? Math.Clamp(limit, 1, 500) : 200))),
                    legacyAdmin: true);
                Map("/api/sessions/revoke", post, async c =>
                {
                    using JsonDocument body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                    string id = Field(body, "id");
                    leases.RevokeSessionAsDeploymentAdmin(id);
                    await AdminOk(c, "session-revoke " + id).ConfigureAwait(false);
                }, legacyAdmin: true);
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
        if (_config.Enterprise && !publicListener)
        {
            if (master.Account is AccountService privateAccount)
            {
                MapLegacyAdmin(privateAccount);
                MapOrganizations(privateAccount, master.Organizations!);
                if (oidc is not null)
                {
                    Map("/enterprise.js", get, c => Asset(c, EnterpriseJs, "text/javascript; charset=utf-8"));
                    Map("/admin/v1/session/start", post, async c =>
                    {
                        RequireAdminOrigin(c);
                        await Json(c, await oidc.Start(c.RequestAborted, admin: true)).ConfigureAwait(false);
                    });
                    Map("/admin/v1/session/poll", post, async c =>
                    {
                        RequireAdminOrigin(c);
                        using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                        var session = CompleteOidc(privateAccount, Field(body, "poll"), admin: true);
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
        Map("/v1/meta", get, c =>
        {
            bool accountAuth = _config.AccountPublicKey.Length > 0;
            bool accessKey = !accountAuth && _config.AccessKey.Length > 0;
            return Json(c, new MetaResponse(master.Account is not null, accountAuth, accessKey,
                !accountAuth && !accessKey, _config.TicketTtl, AccountService.EnrollmentTtl,
                _config.Enterprise ? "enterprise" : null, _config.Enterprise ? _config.DeploymentId : null,
                _config.Enterprise ? true : null,
                _config.Enterprise ? Convert.ToHexString(_config.AccountPublicKey).ToLowerInvariant() : null,
                _config.Enterprise ? oidc is not null : null,
                _config.Enterprise ? _config.PublicRelay : null,
                _config.Enterprise ? _config.PublicOrigin : null));
        });

        if (master.Account is not AccountService account)
        {
            return;
        }

        if (_config.Enterprise && publicListener)
        {
            Map("/v1/signin/start", post, async c =>
            {
                OidcStart start = oidc is not null
                    ? await oidc.Start(c.RequestAborted).ConfigureAwait(false)
                    : password!.Start();
                await Json(c, start).ConfigureAwait(false);
            });
            Map("/v1/signin/poll", post, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                var session = oidc is not null
                    ? CompleteOidc(account, Field(body, "poll"))
                    : CompletePassword(c, account, password!, Field(body, "poll"));
                if (session is null)
                    c.Response.StatusCode = 204;
                else
                    await Json(c, session).ConfigureAwait(false);
            });
            if (oidc is null && password is not null)
                Map("/v1/signin", null, c => SignInPageAsync(c, account, password));
            MapJoin(account, master.Organizations!);
        }
        if (!_config.Enterprise)
        {
            Map("/v1/signup", post, async c =>
            {
                using JsonDocument body = await ReadBodyAsync(c).ConfigureAwait(false);
                var request = new Credentials(Field(body, "email"), Field(body, "password"));
                (AccountUser user, string token) = account.Signup(request.Email, request.Password);
                Record(c, "signup", user.Email, "account created");
                await Json(c, new SessionResponse(token, account.PublicUser(user)), 201).ConfigureAwait(false);
            });
        }
        void MapOidcCallback()
        {
            Map("/v1/oidc/callback", null, async c =>
            {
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
        if (!_config.Enterprise)
        {
            if (oidc is null)
                Map("/v1/login", post, c => LoginAsync(c, account));
            else
            {
                Map("/v1/oidc/start", post, async c => await Json(c, await oidc.Start(c.RequestAborted)).ConfigureAwait(false));
                MapOidcCallback();
                Map("/v1/oidc/poll", post, async c =>
                {
                    using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                    var session = CompleteOidc(account, Field(body, "poll"));
                    if (session is null)
                        c.Response.StatusCode = 204;
                    else
                        await Json(c, session).ConfigureAwait(false);
                });
            }
        }
        else if (oidc is not null)
        {
            MapOidcCallback();
        }
        Map("/v1/logout", post, c =>
        {
            account.Logout(BearerToken(c));
            return Ok(c);
        });
        Map("/v1/me", get, c => Json(c, new UserResponse(account.PublicUser(RequireUser(c, account)))));
        Map("/v1/enrollments", post, async c =>
        {
            AccountUser user = RequireUser(c, account);
            master.Organizations?.RequireEnrollmentRole(user.Id);
            using JsonDocument body = await ReadBodyAsync(c).ConfigureAwait(false);
            var request = new EnrollmentRequest(Field(body, "name"));
            string code = account.CreateEnrollment(user.Id, request.Name);
            master.Organizations?.RecordActor(user.Id, "enrollment_create", "", admin: true);
            await Json(c, new EnrollmentResponse(code, AccountService.EnrollmentTtl), 201).ConfigureAwait(false);
        });
        Map("/v1/claim", post, async c =>
        {
            using JsonDocument body = await ReadBodyAsync(c).ConfigureAwait(false);
            byte[] hostKey = HostKey(body);
            var request = new ClaimRequest(Field(body, "code"), Field(body, "device_id"), hostKey);
            await Json(c, account.Claim(request.Code, request.HostKey, request.DeviceId, master.Organizations), 201)
                .ConfigureAwait(false);
        });
        Map("/v1/devices/refresh", post, async c =>
        {
            using JsonDocument body = await ReadBodyAsync(c).ConfigureAwait(false);
            byte[] hostKey = HostKey(body);
            var request = new RefreshRequest(Field(body, "device_id"), Field(body, "refresh_token"), hostKey);
            if (master.Organizations is { } orgs && !orgs.RegisteredDevice(request.DeviceId))
                throw new AccountException(403, "forbidden", "Device is not enrolled in an organization");
            await Json(c, account.RefreshCert(request.DeviceId, request.RefreshToken, request.HostKey, master.Organizations))
                .ConfigureAwait(false);
        });
        Task Devices(HttpContext c)
        {
            AccountUser user = RequireUser(c, account);
            List<AccountDeviceView> devices = master.Organizations is { } orgs
                ? orgs.VisibleDevices(user.Id).Select(d => new AccountDeviceView
                {
                    DeviceId = d.Id, Name = d.Name, Owner = d.Owner == user.Id, Permission = d.Permission,
                }).ToList()
                : account.DevicesFor(user.Id);
            return Json(c, new DevicesResponse(devices));
        }
        Map("/v1/devices", get, Devices);
        Map("/v1/addressbook", get, Devices);
        Map("/v1/devices/{deviceId}", delete, c =>
        {
            AccountUser user = RequireUser(c, account);
            string id = Route(c, "deviceId");
            if (master.Organizations is { } orgs)
                orgs.RequireEnrollmentRole(user.Id);
            account.DeleteDeviceForOwner(user.Id, id);
            master.ForgetId(id);
            master.Organizations?.RecordActor(user.Id, "device_delete", id, admin: true);
            Record(c, "device_delete", user.Email, "device " + id);
            return Ok(c);
        }, hideOtherMethods: true);
        Map("/v1/devices/{deviceId}/ticket", post, c =>
        {
            AccountUser user = RequireUser(c, account);
            string id = Route(c, "deviceId");
            bool enterprise = master.Organizations is { };
            if (master.Organizations is { } orgs)
            {
                if (orgs.VisibleDevices(user.Id, id).SingleOrDefault()?.Permission != "control")
                    throw new AccountException(403, "forbidden", "A legacy ticket requires control permission");
                orgs.RecordActor(user.Id, "ticket_issue", id);
            }
            return Json(c, account.TicketFor(user.Id, id, enterpriseAcl: enterprise));
        });
        if (master.Organizations is { } grantDirectory)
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
                byte[] grant = grantDirectory.IssueGrant(account, _config.DeploymentId, actor.Id,
                    Route(c, "deviceId"), controller, Field(body, "session_id"));
                await Json(c, new { grant = Convert.ToBase64String(grant) }, 201).ConfigureAwait(false);
            });
        if (!_config.Enterprise) Map("/v1/devices/{deviceId}/share", post, async c =>
        {
            AccountUser user = RequireUser(c, account);
            using JsonDocument body = await ReadBodyAsync(c).ConfigureAwait(false);
            string permission = Field(body, "permission");
            var request = new ShareRequest(Field(body, "email"), permission.Length == 0 ? "control" : permission);
            account.Share(user.Id, Route(c, "deviceId"), request.Email, request.Permission);
            await Ok(c).ConfigureAwait(false);
        });
        if (!publicListener)
            MapLegacyAdmin(account);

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
                    _config.PublicOrigin, target.OrganizationName, target.Name, target.AllowControl,
                    Math.Max(0, target.Expires - (long)Protocol.NowSeconds()))).ConfigureAwait(false);
            });
            Map("/v1/join/claim", post, async c =>
            {
                using var body = await ReadBodyAsync(c, limit: 4096).ConfigureAwait(false);
                byte[] hostKey = HostKey(body);
                if (hostKey.Length != Wire.IdentityKeySize)
                    throw new AccountException(400, "bad_host_key", "主机公钥长度不正确");
                JoinClaim claim = orgs.ClaimJoinLink(account, Field(body, "token"), hostKey, Field(body, "name"));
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
                await Json(c, new DevicePolicyResponse(policy.AllowControl, policy.Organization)).ConfigureAwait(false);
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
                var organization = member.Length == 0 && oidc is not null && email.Length > 0
                    ? account.ProvisionOidcUser(email, (tx, user) => EnterpriseDirectory.Bootstrap(tx, name, user.Id, subject))
                    : orgs.Bootstrap(name, member, subject);
                await Json(c, organization, 201).ConfigureAwait(false);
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
                orgs.SetRole(Org(c), Actor(c), Route(c, "userId"), Field(body, "role"));
                await Ok(c).ConfigureAwait(false);
            });
            Map(root + "/members/{userId}/oidc", put, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                orgs.SetSubject(Org(c), Actor(c), Route(c, "userId"), Field(body, "subject"));
                await Ok(c).ConfigureAwait(false);
            });
            if (oidc is not null)
                Map(root + "/members/invite", post, async c =>
                {
                    string org = Org(c), actor = Actor(c);
                    using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                    string subject = Field(body, "subject");
                    orgs.RequireOrganizationAdmin(org, actor);
                    var user = account.ProvisionOidcUser(Field(body, "email"), (tx, user) =>
                    {
                        EnterpriseDirectory.AddMember(tx, org, actor, user.Id, subject);
                        return user;
                    });
                    await Json(c, account.PublicUser(user), 201).ConfigureAwait(false);
                });
            Map(root + "/members/import", post, Admin(async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                orgs.AddMember(Org(c), "bootstrap", Field(body, "member"), Field(body, "subject"), bootstrap: true);
                await Ok(c).ConfigureAwait(false);
            }));
            Map(root + "/groups/create", post, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                await Json(c, orgs.CreateGroup(Org(c), Actor(c), OrganizationName(body)), 201).ConfigureAwait(false);
            });
            Map(root + "/groups/{groupId}/members/{userId}", put, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                string state = Field(body, "state");
                if (state is not ("add" or "remove"))
                    throw new AccountException(400, "bad_state", "Expected add or remove");
                orgs.SetGroupMember(Org(c), Actor(c), Route(c, "groupId"), Route(c, "userId"), state == "add");
                await Ok(c).ConfigureAwait(false);
            });
            Map(root + "/devices/{deviceId}/policy", put, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                orgs.SetDeviceAccess(Org(c), Actor(c), Field(body, "group"), Route(c, "deviceId"),
                    Field(body, "permission"));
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
                orgs.RevokeJoinLink(Org(c), Actor(c), Route(c, "linkId"));
                return Ok(c);
            });
            Map(root + "/devices/{deviceId}/control", put, async c =>
            {
                using var body = await ReadBodyAsync(c).ConfigureAwait(false);
                orgs.SetDeviceControl(Org(c), Actor(c), Route(c, "deviceId"), BoolField(body, "allow_control"));
                await Ok(c).ConfigureAwait(false);
            });
            Map(root + "/sessions", get, c => Json(c, orgs.ListSessions(Org(c), Actor(c), Limit(c), Offset(c))));
            Map(root + "/sessions/{sessionId}/revoke", post, c =>
            {
                orgs.RevokeSession(Org(c), Actor(c), Route(c, "sessionId"));
                return Ok(c);
            });
            Map(root + "/devices/{deviceId}/revoke", post, c =>
            {
                string actor = Actor(c);
                string device = Route(c, "deviceId");
                orgs.RequireDeviceAdmin(Org(c), actor, device);
                account.DeleteDevice(device);
                master.ForgetId(device);
                orgs.RecordActor(actor, "device_revoke", device, admin: true);
                return Ok(c);
            });
        }

        void MapLegacyAdmin(AccountService account)
        {
            Map("/v1/admin/users", null, c =>
            {
                bool postEnabled = _config.Enterprise && oidc is null;
                bool get = HttpMethods.IsGet(c.Request.Method);
                bool post = HttpMethods.IsPost(c.Request.Method);
                if (!get && !(post && postEnabled))
                {
                    return Json(c, new ErrorResponse("method_not_allowed", "请求方法不支持"), 405);
                }
                return Admin(inner => get
                    ? Json(inner, account.AdminSnapshot())
                    : CreateEnterpriseUserAsync(inner, account))(c);
            });
            Map("/v1/admin/stats", get, Admin(c => Json(c, account.Stats())));
            Map("/v1/admin/users/{userId}/{action?}", post, Admin(c => SetUserAsync(c, account)), hideOtherMethods: true);
            Map("/v1/admin/devices/{deviceId}", delete, Admin(c =>
            {
                string id = Route(c, "deviceId");
                account.DeleteDevice(id);
                master.ForgetId(id);
                return AdminOk(c, "delete-device " + id);
            }), hideOtherMethods: true);
            Map("/v1/admin/shares/{deviceId}/{userId}", delete, Admin(c =>
            {
                string deviceId = Route(c, "deviceId"), userId = Route(c, "userId");
                account.RemoveShare(deviceId, userId);
                return AdminOk(c, $"remove-share {deviceId}/{userId}");
            }), hideOtherMethods: true);
        }
    }

    private SessionResponse? CompleteOidc(AccountService account, string poll, bool admin = false)
    {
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
                "{orgId}" or "{groupId}" or "{linkId}" => Guid.TryParseExact(actual[i], "N", out _),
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

    private async Task HandleErrorsAsync(HttpContext context, RequestDelegate next)
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; style-src 'self'; script-src 'self'; img-src 'self' data:; " +
            "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";

        string path = context.Request.Path.Value ?? "/";
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (AccountException error)
        {
            await Json(context, new ErrorResponse(error.Code, error.Message), error.Status).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException && master.Account is not null &&
            (path == "/healthz" || (path != "/v1/meta" && path.StartsWith("/v1/", StringComparison.Ordinal)) ||
             path.StartsWith("/admin/v1/", StringComparison.Ordinal)))
        {
            Log.Error("account request failed", ("path", path), ("error", error.Message));
            if (!context.Response.HasStarted)
            {
                await Json(context, new ErrorResponse("internal", "服务器内部错误"), 500).ConfigureAwait(false);
            }
        }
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
            await WriteSignInPage(context, state).ConfigureAwait(false);
        }
        else if (HttpMethods.IsPost(context.Request.Method) && context.Request.ContentLength is > 0 and <= 2048)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            string state = form["state"].ToString();
            if (!signin.Pending(state))
            {
                await Text(context, 401, "Sign-in request is unknown or expired.\n").ConfigureAwait(false);
                return;
            }
            string email = form["email"].ToString();
            try
            {
                signin.Approve(state, form["confirmation"].ToString(), () =>
                    VerifyLoginCredentials(context, account, email, form["password"].ToString()).Id);
                await Text(context, 200, "Sign-in verified. Return to remoteflash.\n").ConfigureAwait(false);
            }
            catch (AccountException error) when (error.Status is 401 or 403)
            {
                if (!signin.Pending(state))
                    await Text(context, 401, "Sign-in request is unknown or expired.\n").ConfigureAwait(false);
                else
                    await WriteSignInPage(context, state, error.Message, email).ConfigureAwait(false);
            }
        }
        else
        {
            await NotFound(context).ConfigureAwait(false);
        }
    }

    private static Task WriteSignInPage(HttpContext context, string state, string? error = null, string email = "")
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        return context.Response.WriteAsync(SignInPage(state, error, email), context.RequestAborted);
    }

    private static string SignInPage(string state, string? error, string email)
    {
        string encodedState = WebUtility.HtmlEncode(state);
        string encodedEmail = WebUtility.HtmlEncode(email);
        string errorHtml = error is null ? "" : $"<p role=\"alert\">{WebUtility.HtmlEncode(error)}</p>";
        return $"""
            <!doctype html><html lang="en"><meta charset="utf-8"><title>Sign in to remoteflash</title>
            <h1>Sign in to remoteflash</h1>
            <p>Continue only if you just started sign-in yourself. Never use a code another person sent you.</p>
            {errorHtml}
            <form method="post" action="/v1/signin">
              <input type="hidden" name="state" value="{encodedState}">
              <label>Email <input type="email" name="email" value="{encodedEmail}" required maxlength="254" autocomplete="username"></label>
              <label>Password <input type="password" name="password" required maxlength="128" autocomplete="current-password"></label>
              <label>Code displayed by remoteflash <input name="confirmation" required maxlength="12" autocomplete="off"></label>
              <button>Sign in</button>
            </form></html>
            """;
    }

    private async Task LoginAsync(HttpContext context, AccountService account)
    {
        using JsonDocument body = await ReadBodyAsync(context).ConfigureAwait(false);
        string email = Field(body, "email").Trim().ToLowerInvariant();
        AccountUser user = VerifyLoginCredentials(context, account, email, Field(body, "password"));
        var session = CompleteLogin(context, account, user.Email, () => account.SignInVerifiedMember(user.Id));
        await Json(context, session).ConfigureAwait(false);
    }

    private AccountUser VerifyLoginCredentials(HttpContext context, AccountService account, string email, string password)
    {
        email = email.Trim().ToLowerInvariant();
        string remote = HttpAudit.RequestHost(context);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan wait = master.Logins.RetryAfter(email, remote, now);
        if (wait > TimeSpan.Zero)
        {
            Record(context, "login_blocked", email, "attempt while blocked", quiet: true);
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
        var created = ProvisionEnterpriseUser(account, _config.DeploymentId, email, password, role, requestedOrg, orgName);
        Record(context, "admin", "admin", "create-user " + created.User.Id);
        await Json(context, created, 201).ConfigureAwait(false);
    }

    internal static EnterpriseCreatedUser ProvisionEnterpriseUser(AccountService account, string deploymentId,
        string email, string password, string role, string requestedOrg, string orgName)
    {
        role = role.Trim();
        if (role.Length == 0)
            role = "member";
        if (role is not ("admin" or "member"))
            throw new AccountException(400, "bad_role", "Invalid member role");
        return account.ProvisionUser(email, password, (tx, user) =>
        {
            string org;
            string effectiveRole = role;
            if (requestedOrg.Length > 0)
            {
                org = requestedOrg;
                EnterpriseDirectory.AddPasswordMember(tx, org, user.Id, effectiveRole);
            }
            else
            {
                var organizations = EnterpriseDirectory.Organizations(tx);
                if (organizations.Count == 1)
                {
                    org = organizations[0].Id;
                    EnterpriseDirectory.AddPasswordMember(tx, org, user.Id, effectiveRole);
                }
                else if (organizations.Count == 0)
                {
                    string name = OrganizationName(orgName.Length > 0 ? orgName : deploymentId);
                    var organization = EnterpriseDirectory.Bootstrap(tx, name, user.Id, "");
                    org = organization.Id;
                    effectiveRole = "admin";
                }
                else
                {
                    throw new AccountException(400, "org_required", "Organization required");
                }
            }
            return new EnterpriseCreatedUser(new AccountAdminUser(user.Id, user.Email, user.Plan, user.Status,
                user.CreatedAt, Convert.ToBase64String(user.TenantId)), org, effectiveRole);
        });
    }

    private async Task SetUserAsync(HttpContext context, AccountService account)
    {
        string id = Route(context, "userId"), action = Route(context, "action");
        using JsonDocument body = await ReadBodyAsync(context).ConfigureAwait(false);
        if (action is not ("plan" or "status" or "password"))
        {
            await NotFound(context).ConfigureAwait(false);
            return;
        }
        var request = new UserChangeRequest(Field(body, action));
        string detail;
        switch (action)
        {
            case "plan":
                account.SetPlan(id, request.Value);
                detail = $"plan {id}={request.Value}";
                break;
            case "status":
                account.SetStatus(id, request.Value);
                detail = $"status {id}={request.Value}";
                break;
            default:
                account.SetPassword(id, request.Value);
                detail = "reset-password " + id;
                break;
        }
        await AdminOk(context, detail).ConfigureAwait(false);
    }

    private bool AdminAllowed(HttpContext context)
    {
        if (_config.AdminKey.Length == 0)
        {
            return HttpAudit.RemoteIsLoopback(HttpAudit.RequestHost(context));
        }
        string key = BearerToken(context);
        if (key.Length == 0)
        {
            key = context.Request.Headers["X-Admin-Key"].ToString();
        }
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(_config.AdminKey));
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
        var audit = new AuditEvent { Kind = kind, Actor = actor, Detail = detail, Remote = HttpAudit.RequestHost(context) };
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
        JoinLinkIssue issue = orgs.CreateJoinLink(org, actor, Field(body, "name"), IntField(body, "max_uses", 1),
            IntField(body, "expires_in", 0), BoolField(body, "allow_control"), adminKey);
        await Json(context, new JoinLinkResponse(issue.Link.Id, $"{_config.PublicOrigin}/join#{issue.Token}",
            issue.Token, issue.Link.Name, Math.Max(0, issue.Link.Expires - (long)Protocol.NowSeconds()),
            issue.Link.MaxUses, issue.Link.AllowControl), 201).ConfigureAwait(false);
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

    private static Task NotFound(HttpContext context)
    {
        context.Response.StatusCode = 404;
        return Task.CompletedTask;
    }

    private static Task Asset(HttpContext context, byte[] content, string type)
    {
        context.Response.ContentType = type;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.Body.WriteAsync(content).AsTask();
    }

    private static Task Ok(HttpContext context) => Json(context, new OkResponse(true));

    private static Task Json<T>(HttpContext context, T value, int status = 200)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(JsonSerializer.Serialize(value, JsonOptions));
    }

    private static Task Text(HttpContext context, int status, string text)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(text);
    }

    private sealed record Credentials(string Email, string Password);
    private sealed record EnrollmentRequest(string Name);
    private sealed record ClaimRequest(string Code, string DeviceId, byte[] HostKey);
    private sealed record RefreshRequest(string DeviceId, string RefreshToken, byte[] HostKey);
    private sealed record ShareRequest(string Email, string Permission);
    private sealed record UserChangeRequest(string Value);
    internal sealed record EnterpriseCreatedUser(AccountAdminUser User, string Org, string Role);
    private sealed record ForgetIdRequest(string Id);

    private sealed record MetaResponse(bool Account,
        [property: JsonPropertyName("account_auth")] bool AccountAuth,
        [property: JsonPropertyName("access_key")] bool AccessKey, bool Open,
        [property: JsonPropertyName("ticket_ttl")] int TicketTtl,
        [property: JsonPropertyName("enrollment_ttl")] int EnrollmentTtl,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode,
        [property: JsonPropertyName("deployment_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            string? DeploymentId,
        [property: JsonPropertyName("account_required"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            bool? AccountRequired,
        [property: JsonPropertyName("issuer_key"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            string? IssuerKey,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Oidc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Relay,
        [property: JsonPropertyName("account_origin"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            string? AccountOrigin);
    private sealed record JoinResponse(string Mode,
        [property: JsonPropertyName("deployment_id")] string DeploymentId,
        [property: JsonPropertyName("issuer_key")] string IssuerKey, string Relay,
        [property: JsonPropertyName("account_origin")] string AccountOrigin, string Organization, string Name,
        [property: JsonPropertyName("allow_control")] bool AllowControl,
        [property: JsonPropertyName("expires_in")] long ExpiresIn);
    private sealed record JoinClaimResponse(
        [property: JsonPropertyName("device_id")] string DeviceId, string Cert,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        [property: JsonPropertyName("user_id")] string UserId,
        [property: JsonPropertyName("tenant_id")] string TenantId, string Plan,
        [property: JsonPropertyName("allow_control")] bool AllowControl, string Organization);
    private sealed record JoinLinkResponse(string Id, string Url, string Token, string Name,
        [property: JsonPropertyName("expires_in")] long ExpiresIn,
        [property: JsonPropertyName("max_uses")] int MaxUses,
        [property: JsonPropertyName("allow_control")] bool AllowControl);
    private sealed record DevicePolicyResponse(
        [property: JsonPropertyName("allow_control")] bool AllowControl, string Organization);
    private sealed record OkResponse(bool Ok);
    private sealed record SessionsResponse(List<SessionLease> Sessions);
    private sealed record ErrorResponse(string Error, string Message);
    private sealed record AuditResponse(List<AuditEvent> Events);
    private sealed record SessionResponse(string Token, AccountPublicUser User);
    private sealed record UserResponse(AccountPublicUser User);
    private sealed record EnrollmentResponse(string Code, [property: JsonPropertyName("expires_in")] int ExpiresIn);
    private sealed record DevicesResponse(List<AccountDeviceView> Devices);
}
