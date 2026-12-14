using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Remoteflash.Master;

internal sealed class AuthEntry
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public long Expires { get; set; }
}

internal sealed record AuthSettings
{
    public string Mode { get; init; } = "local";
    public bool OidcConfigured { get; init; }
    public bool UsernamePassword { get; init; }
    public bool EmailPassword { get; init; } = true;
    public bool PhonePassword { get; init; }
    public bool EmailCode { get; init; }
    public bool SmsCode { get; init; }
    public string Registration { get; init; } = "closed";
    public string Domains { get; init; } = "";
    public string OrgId { get; init; } = "";
    public DeliverySettings Delivery { get; init; } = new();

    internal object Redacted() => new
    {
        Mode, OidcConfigured, UsernamePassword, EmailPassword, PhonePassword, EmailCode, SmsCode,
        Registration, Domains, OrgId,
        Delivery = new
        {
            Delivery.SmtpHost, Delivery.SmtpPort, Delivery.SmtpUser, SmtpPassword = "", Delivery.SmtpFrom,
            Delivery.SmsUrl, SmsToken = "", Delivery.EmailReady, Delivery.SmsReady
        }
    };
}

internal sealed record ImportUser(string Email, string Username, string Phone, string Password, string Role, string OrgId);
internal sealed record LoginProfile(string Role, bool Oidc, string Username = "", string Phone = "");

internal sealed class AccountAuth
{
    private readonly Store _store;
    private readonly AccountService _account;
    private readonly AuthSettingsCipher _cipher;
    internal readonly object Gate = new();
    internal readonly VerificationCodes Codes = new();
    internal volatile AuthSettings Settings;
    private const int InviteLifetime = 86400;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal static AccountException Bad(string message) => new(400, "invalid_auth", message);
    internal static AccountException Invalid() => new(401, "bad_credentials", "Invalid or expired credentials");

    internal void RequireCurrent(AuthSettings snapshot)
    {
        if (!ReferenceEquals(snapshot, Settings)) throw new AccountException(409, "policy_changed", "Authentication settings changed. Please retry.");
    }

    internal AccountAuth(Store store, AccountService account, AuthSettingsCipher cipher, string issuer, string client)
    {
        _store = store;
        _account = account;
        _cipher = cipher;
        Settings = store.EnterpriseTransaction(db =>
        {
            bool configured = db.IdentityProviders.Any();
            var saved = db.AuthEntries.Find(AuthSettingsCipher.RowKey);
            if (saved is null && db.AuthEntries.Find("settings") is { } legacy)
            {
                var value = JsonSerializer.Deserialize<AuthSettings>(legacy.Value) ?? throw new InvalidOperationException("Missing authentication settings");
                db.AuthEntries.Add(saved = new AuthEntry { Key = AuthSettingsCipher.RowKey, Value = cipher.Protect(value) });
                db.AuthEntries.Remove(legacy);
            }
            var settings = saved is null ? new AuthSettings { Mode = configured ? "oidc" : "local" }
                : cipher.Unprotect(saved.Value);
            ValidateStoredPolicy(db, settings, configured);
            account.EnsurePublicKey();
            bool firstBinding = EnterpriseDirectory.BindIdentityProvider(db, issuer, client);
            if (firstBinding || configured && !settings.OidcConfigured && saved is not null)
            {
                // First provider binding must not silently retain a previously saved local-only policy.
                configured = true;
                settings = settings with { Mode = "oidc", Registration = "closed", OidcConfigured = true };
                if (saved is null) db.AuthEntries.Add(saved = new AuthEntry { Key = AuthSettingsCipher.RowKey });
                saved.Value = cipher.Protect(settings);
                db.AuthEntries.Where(r => r.Key.StartsWith("invite:")).ExecuteDelete();
            }
            return settings with { OidcConfigured = configured };
        });
    }

    private static void ValidateStoredPolicy(MasterDbContext db, AuthSettings settings, bool configured)
    {
        if (settings.Mode is not ("local" or "mixed" or "oidc") || settings.Registration is not ("closed" or "open" or "invite" or "domain") ||
            settings.Delivery == null || settings.EmailCode && !settings.Delivery.EmailReady || settings.SmsCode && !settings.Delivery.SmsReady ||
            settings.Domains == null || settings.OrgId == null || !configured && (settings.Mode != "local" || settings.OidcConfigured) ||
            settings.Mode != "oidc" && !(settings.EmailPassword || settings.UsernamePassword || settings.PhonePassword || settings.EmailCode || settings.SmsCode) ||
            settings.Registration != "closed" && (settings.Mode == "oidc" || !settings.Delivery.EmailReady || !db.Organizations.Any(o => o.Id == settings.OrgId) ||
                !(settings.EmailPassword || settings.UsernamePassword || settings.EmailCode)) ||
            settings.Registration == "domain" && !settings.Domains.Split(',').All(ValidDomain))
            throw new InvalidOperationException("Invalid saved authentication policy");
        AuthDelivery.Validate(settings.Delivery);
    }

    internal void Configure(AuthSettings next)
    {
        lock (Gate)
        {
            var old = Settings;
            if (next.Mode is not ("local" or "oidc" or "mixed") || next.Mode != "local" && !old.OidcConfigured ||
                next.Registration is not ("closed" or "open" or "invite" or "domain") || next.Domains is null ||
                next.OrgId is null || next.Delivery is not { SmtpHost: not null, SmtpUser: not null, SmtpPassword: not null,
                    SmtpFrom: not null, SmsUrl: not null, SmsToken: not null } d)
                throw Bad("Invalid authentication settings or missing OIDC provider");
            var domains = next.Domains.ToLowerInvariant().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct().ToArray();
            if (next.Registration == "domain" && domains.Length == 0 || domains.Any(domain => !ValidDomain(domain)))
                throw Bad("Enter exact email domains separated by commas");
            // A changed endpoint must never receive a secret retained for another server.
            d = d with
            {
                SmtpPassword = d.SmtpPassword != "" ? d.SmtpPassword :
                    d.SmtpHost == old.Delivery.SmtpHost && d.SmtpPort == old.Delivery.SmtpPort && d.SmtpUser == old.Delivery.SmtpUser
                        ? old.Delivery.SmtpPassword : "",
                SmsToken = d.SmsToken != "" ? d.SmsToken : d.SmsUrl == old.Delivery.SmsUrl ? old.Delivery.SmsToken : ""
            };
            AuthDelivery.Validate(d);
            if ((next.EmailCode || next.Registration != "closed") && !d.EmailReady || next.SmsCode && !d.SmsReady)
                throw Bad("Configure delivery before enabling verification codes or registration");
            if (next.Mode != "oidc" && !(next.EmailPassword || next.PhonePassword || next.UsernamePassword || next.EmailCode || next.SmsCode))
                throw Bad("Enable a local sign-in method");
            if (next.Registration != "closed" && (next.Mode == "oidc" || !(next.EmailPassword || next.EmailCode || next.UsernamePassword)))
                throw Bad("Registration requires email or username sign-in");
            next = next with { OidcConfigured = old.OidcConfigured, Domains = string.Join(',', domains), Delivery = d };
            bool revoke = next.Mode != old.Mode || next.UsernamePassword != old.UsernamePassword || next.EmailPassword != old.EmailPassword ||
                next.PhonePassword != old.PhonePassword || next.EmailCode != old.EmailCode || next.SmsCode != old.SmsCode;
            _account.ChangeAuth(db =>
            {
                if (next.Registration != "closed" && !db.Organizations.Any(o => o.Id == next.OrgId))
                    throw Bad("Choose an existing organization for registration");
                var row = db.AuthEntries.Find(AuthSettingsCipher.RowKey);
                if (row is null) db.AuthEntries.Add(row = new AuthEntry { Key = AuthSettingsCipher.RowKey });
                row.Value = _cipher.Protect(next);
                if (old.Registration != next.Registration || old.OrgId != next.OrgId)
                    db.AuthEntries.Where(r => r.Key.StartsWith("invite:")).ExecuteDelete();
            }, revoke, null);
            Settings = next;
            Codes.Clear();
        }
    }

    private static bool ValidDomain(string domain) => domain.Length <= 253 && domain.Contains('.') &&
        domain.Split('.').All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    internal static bool ValidPhone(string phone) => Regex.IsMatch(phone, @"\A\+[1-9][0-9]{1,14}\z");

    internal static (string Username, string Phone) AddAliases(MasterDbContext db, string id, string username, string phone)
    {
        username = username.Trim().ToLowerInvariant();
        phone = phone.Trim();
        if (username != "" && !Regex.IsMatch(username, @"\A[a-z0-9_][a-z0-9_.-]{0,63}\z"))
            throw Bad("Invalid username");
        if (phone != "" && !ValidPhone(phone)) throw Bad("Phone must be in E.164 format");
        void Add(string prefix, string alias)
        {
            if (alias == "") return;
            string key = prefix + alias;
            if (db.AuthEntries.Find(key) is not null)
                throw new AccountException(409, "alias_taken", "Username or phone already in use");
            db.AuthEntries.Add(new AuthEntry { Key = key, Value = id });
        }
        Add("user:", username);
        Add("phone:", phone);
        return (username, phone);
    }

    internal Dictionary<string, LoginProfile> Profiles() => _store.EnterpriseTransaction(db =>
    {
        var result = db.Members.ToDictionary(m => m.Member, m => new LoginProfile(m.Role, m.OidcSubject != null));
        foreach (var row in db.AuthEntries.Where(a => a.Key.StartsWith("user:") || a.Key.StartsWith("phone:")))
            if (result.TryGetValue(row.Value, out var profile))
                result[row.Value] = row.Key.StartsWith("user:", StringComparison.Ordinal)
                    ? profile with { Username = row.Key[5..] } : profile with { Phone = row.Key[6..] };
        return result;
    });

    internal bool IsLocal(string id) => _store.EnterpriseTransaction(db => db.Members.Any(m => m.Member == id && m.OidcSubject == null));

    internal void SetAliases(string id, string username, string phone, PasswordSignIn? signin)
    {
        if (!AccountService.ValidUserId(id) || username != username.Trim() || phone != phone.Trim())
            throw Bad("Invalid account or alias");
        ChangeMember(id, signin, db =>
        {
            var member = db.Members.SingleOrDefault(m => m.Member == id) ?? throw Bad("Unknown member");
            if (member.OidcSubject != null)
                throw new AccountException(403, "external_identity", "Aliases are unavailable for OIDC accounts");
            db.AuthEntries.Where(r => r.Value == id && (r.Key.StartsWith("user:") || r.Key.StartsWith("phone:")))
                .ExecuteDelete();
            AddAliases(db, id, username, phone);
        });
    }

    internal void ChangeMember(string id, PasswordSignIn? signin, Action<MasterDbContext> change)
    {
        lock (Gate)
        {
            _account.ChangeAuth(change, true, id);
            Codes.Revoke(id);
            signin?.Revoke(id);
        }
    }

    internal string? ResolvePassword(string login)
    {
        var s = Settings;
        if (s.Mode == "oidc" || !(login.Contains('@') ? s.EmailPassword : login.StartsWith('+') ? s.PhonePassword : s.UsernamePassword))
            return null;
        return Resolve(login);
    }

    private string? Resolve(string login) => _store.EnterpriseTransaction(db =>
    {
        var id = login.Contains('@') ? db.Users.SingleOrDefault(u => u.Email == login)?.Id :
            db.AuthEntries.Find((login.StartsWith('+') ? "phone:" : "user:") + login)?.Value;
        return id is not null && db.Members.Any(m => m.Member == id && m.OidcSubject == null) ? id : null;
    });

    internal void SetRole(string id, string role, PasswordSignIn? signin = null)
    {
        if (role is not ("admin" or "member")) throw Bad("Invalid member role");
        ChangeMember(id, signin, db =>
        {
            var member = db.Members.SingleOrDefault(m => m.Member == id) ?? throw Bad("Unknown member");
            if (member.Role == "admin" && role == "member" && !db.Members.Any(m => m.Org == member.Org &&
                m.Member != id && m.Role == "admin" && db.Users.Any(u => u.Id == m.Member && u.Status == "active")))
                throw Bad("Keep at least one active administrator");
            member.Role = role;
        });
    }

    private static string InviteKey(string code) => "invite:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
    internal (string Code, int ExpiresIn) Invite(string org)
    {
        lock (Gate)
        {
            if (Settings.Registration != "invite" || org != Settings.OrgId) throw Bad("Invitation registration is not enabled for this organization");
            string code = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            _store.EnterpriseTransaction(db =>
            {
                long now = Now;
                db.AuthEntries.Where(r => r.Expires > 0 && r.Expires <= now).ExecuteDelete();
                db.AuthEntries.Add(new AuthEntry { Key = InviteKey(code), Value = org, Expires = now + InviteLifetime });
                return true;
            });
            return (code, InviteLifetime);
        }
    }

    private void CheckRegistration(string email, string invite, MasterDbContext db, bool consume)
    {
        var s = Settings;
        if (s.Mode == "oidc" || s.Registration == "closed" || s.Registration == "domain" && !s.Domains.Split(',').Contains(email.Split('@').Last()))
            throw Bad("Registration is unavailable for this address");
        if (s.Registration != "invite") return;
        var row = db.AuthEntries.Find(InviteKey(invite));
        if (row is null || row.Value != s.OrgId || row.Expires <= Now) throw Bad("Invalid or expired invitation");
        if (consume) db.AuthEntries.Remove(row);
    }

    internal static bool DeliverableEmail(string address) => AccountService.ValidEmail(address) && !address.Any(char.IsControl) &&
        System.Net.Mail.MailAddress.TryCreate(address, out var parsed) && parsed.Address == address && parsed.DisplayName == "";

    internal string? CheckDestination(string action, string address, string invite)
    {
        bool sms = !address.Contains('@') && address.StartsWith('+');
        var s = Settings;
        if (s.Mode == "oidc" || action is not ("login" or "reset" or "register") ||
            (sms ? !ValidPhone(address) : !DeliverableEmail(address))) throw Bad("Enter a valid email or E.164 phone number");
        if (action == "register")
        {
            if (sms) throw Bad("Registration requires email verification");
            return _store.EnterpriseTransaction(db =>
            {
                CheckRegistration(address, invite, db, false);
                return db.Users.Any(u => u.Email == address) ? null : "new";
            });
        }
        if (sms ? !s.SmsCode : !s.EmailCode) throw Bad("Verification method unavailable");
        var id = Resolve(address);
        return id != null && _store.EnterpriseTransaction(db => db.Users.Any(u => u.Id == id && u.Status == "active")) ? id : null;
    }

    internal string Verify(string state, string action, string address, string invite, string code, string username, string password)
        => PrepareVerification(state, action, address, invite, code, username, password)();

    internal Func<string> PrepareVerification(string state, string action, string address, string invite, string code, string username, string password)
    {
        var policy = Settings;
        string id;
        lock (Gate)
        {
            RequireCurrent(policy);
            id = Codes.Consume(state, action, address, code, checkOnly: true);
            if (id != CheckDestination(action, address, invite)) throw Invalid();
            if (action == "register")
            {
                if (!policy.UsernamePassword && username != "") throw Bad("Username registration is disabled");
                if (!policy.EmailPassword && !policy.EmailCode && string.IsNullOrWhiteSpace(username)) throw Bad("Username required");
            }
        }
        var reset = action == "reset" ? _account.PreparePassword(password) : default;
        var registration = action == "register" ? _account.CreateUser(address, password) : null;
        return () =>
        {
            lock (Gate)
            {
                RequireCurrent(policy);
                if (Codes.Consume(state, action, address, code) != id || id != CheckDestination(action, address, invite)) throw Invalid();
                if (action == "reset") _account.CommitPassword(id, reset);
                if (registration is null) return id;
                return _account.CommitUser(registration, (db, user) =>
                {
                    CheckRegistration(address, invite, db, true);
                    AddAliases(db, user.Id, username, "");
                    EnterpriseDirectory.AddPasswordMember(db, policy.OrgId, user.Id, "member");
                    return user.Id;
                });
            }
        };
    }
}
