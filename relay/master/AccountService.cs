// Built-in account control plane: accounts, device certificates and session
// grants. The relay data plane verifies signed certificates and grants only; it
// never queries the account store while forwarding traffic.
//
// The ed25519 key is stored as a raw 32-byte seed in account.ed25519. Users,
// sessions, devices and revocation cutoffs live in the master database.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Remoteflash.Master;

public sealed class AccountData
{
    [JsonPropertyName("users")]
    public Dictionary<string, AccountUser> Users { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("sessions")]
    public Dictionary<string, AccountSession> Sessions { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("devices")]
    public Dictionary<string, AccountDevice> Devices { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Revocation cutoffs (unix seconds). Signed certificates are
    /// offline-verifiable, so the relay cannot learn about a deleted device or
    /// a disabled account any other way: anything issued before the cutoff is
    /// rejected even though its signature still verifies.
    /// </summary>
    [JsonPropertyName("revoked_devices")]
    public Dictionary<string, long> RevokedDevices { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("revoked_tenants")]
    public Dictionary<string, long> RevokedTenants { get; set; } = new(StringComparer.Ordinal);

    public static AccountData Create() => new();
}

public sealed class AccountUser
{
    internal long AuthRevision { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("email")] public string Email { get; set; } = "";
    [JsonPropertyName("password_salt")] public byte[] PasswordSalt { get; set; } = [];
    [JsonPropertyName("password_hash")] public byte[] PasswordHash { get; set; } = [];
    [JsonPropertyName("password_iterations")] public int PasswordIterations { get; set; }
    [JsonPropertyName("tenant_id")] public byte[] TenantId { get; set; } = [];
    [JsonPropertyName("plan")] public string Plan { get; set; } = "";
    [JsonPropertyName("created_at")] public long CreatedAt { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "active";
}

public sealed class AccountSession
{
    [JsonPropertyName("user_id")] public string UserId { get; set; } = "";
    [JsonPropertyName("created_at")] public long CreatedAt { get; set; }
    [JsonPropertyName("expires_at")] public long ExpiresAt { get; set; }
}

public sealed class AccountDevice
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("host_key")] public byte[] HostKey { get; set; } = [];
    [JsonPropertyName("user_id")] public string UserId { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("refresh_hash")] public string RefreshHash { get; set; } = "";
    [JsonPropertyName("created_at")] public long CreatedAt { get; set; }
    [JsonPropertyName("last_seen")] public long LastSeen { get; set; }
}

public sealed class AccountClaim
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("cert")] public string Cert { get; set; } = "";
    [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
    [JsonPropertyName("user_id")] public string UserId { get; set; } = "";
    [JsonPropertyName("tenant_id")] public string TenantId { get; set; } = "";
    [JsonPropertyName("plan")] public string Plan { get; set; } = "";
}

public sealed class AccountRefreshResult
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("cert")] public string Cert { get; set; } = "";
    [JsonPropertyName("plan")] public string Plan { get; set; } = "";
}

public sealed class AccountDeviceView
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("owner")] public bool Owner { get; set; }
    [JsonPropertyName("permission")] public string Permission { get; set; } = "";
    [JsonPropertyName("plan")] public string? Plan { get; set; }
}

public sealed record AccountPublicUser(string Id, string Email, string Plan,
    [property: JsonPropertyName("tenant_id")] string TenantId,
    [property: JsonPropertyName("max_bitrate_mbps")] ushort MaxBitrateMbps);

public sealed record AccountAdminUser(string Id, string Email, string Plan, string Status,
    [property: JsonPropertyName("created_at")] long CreatedAt,
    [property: JsonPropertyName("tenant_id")] string TenantId, string Username = "", string Phone = "", string Role = "",
    bool Oidc = false);

public sealed record AccountAdminDevice(
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("user_id")] string UserId, string Name,
    [property: JsonPropertyName("created_at")] long CreatedAt,
    [property: JsonPropertyName("last_seen")] long LastSeen);

public sealed record AccountAdminSnapshot(List<AccountAdminUser> Users, List<AccountAdminDevice> Devices);

public sealed record AccountStats(int Users, int Devices);

public sealed class AccountException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public sealed partial class AccountService
{
    public const int SessionTtl = 30 * 24 * 3600;
    public const int DeviceCertTtl = 90 * 24 * 3600;
    public const int DefaultIterations = 210_000;
    public const int MaxBody = 64 << 10;
    public const int MaxEmailLength = 254;
    public const int MaxNameLength = 64;
    public const int MaxPasswordLength = 128;
    public const int MinPasswordLength = 8;

    public const string KeyFilename = "account.ed25519";
    public const string PublicFilename = "account.pub";

    internal Store Store => _store;
    public PlanService Plans { get; }
    public ResourceService Resources { get; }
    public BillingService Billing { get; }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex UserIdPattern();

    private readonly object _gate = new();
    private readonly string _dir;
    private readonly Store _store;
    private readonly Ed25519PrivateKeyParameters _private;
    private int _iterations = DefaultIterations;
    private AccountData _data = AccountData.Create();

    public byte[] PublicKey { get; }
    public string Directory => _dir;
    internal AccountAuth Auth { get; }

    public AccountService(string dir, Store store, string issuer = "", string client = "")
    {
        if (dir.Length == 0)
        {
            throw new AccountException(500, "internal", "account directory is empty");
        }
        _dir = dir;
        _store = store;
        System.IO.Directory.CreateDirectory(dir);
        (_private, byte[] publicKey) = LoadAccountKey(dir, store);
        PublicKey = publicKey;

        Auth = new AccountAuth(store, this, new AuthSettingsCipher(_private.GetEncoded()), issuer, client);
        // Load sessions only after the first-provider transaction has committed.
        _data = store.LoadAccount();
        Plans = new PlanService(store, _data, _gate);
        Resources = new ResourceService(this);
        Billing = new BillingService(this);
        if (PruneLocked())
        {
            try
            {
                SaveLocked();
            }
            catch (Exception error)
            {
                Log.Error("cannot prune account data", ("error", error.Message));
            }
        }
        Log.Info("loaded account users", ("count", _data.Users.Count), ("database", store.Path));
    }

    /// <summary>Test hook: lowers the PBKDF2 cost for fast unit tests.</summary>
    internal int Iterations
    {
        get => _iterations;
        set => _iterations = value;
    }

    internal int SessionCount
    {
        get
        {
            lock (_gate)
                return _data.Sessions.Count;
        }
    }

    private static (Ed25519PrivateKeyParameters Private, byte[] Public) LoadAccountKey(string dir, Store store)
    {
        string seedPath = System.IO.Path.Combine(dir, KeyFilename);
        byte[]? seed = null;
        try
        {
            seed = File.ReadAllBytes(seedPath);
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
        if (seed is null)
        {
            if (File.Exists(System.IO.Path.Combine(dir, PublicFilename)) || store.EnterpriseTransaction(db =>
                db.AuthEntries.Find(AuthSettingsCipher.RowKey) != null || db.Users.Any() || db.Devices.Any()))
                throw new InvalidOperationException($"Existing deployment requires the original {seedPath}. Restore it from backup.");
            seed = RandomNumberGenerator.GetBytes(32);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var stream = new FileStream(seedPath, options);
            stream.Write(seed);
        }
        else if (seed.Length != 32)
        {
            throw new InvalidOperationException(
                $"account key {seedPath} must be a raw 32-byte ed25519 seed");
        }
        var privateKey = new Ed25519PrivateKeyParameters(seed, 0);
        CryptographicOperations.ZeroMemory(seed);
        byte[] publicKey = privateKey.GeneratePublicKey().GetEncoded();
        return (privateKey, publicKey);
    }

    internal void EnsurePublicKey()
    {
        string path = System.IO.Path.Combine(_dir, PublicFilename);
        string expected = Convert.ToBase64String(PublicKey);
        if (File.Exists(path))
        {
            if (!string.Equals(File.ReadAllText(path).Trim(), expected, StringComparison.Ordinal))
                throw new InvalidOperationException($"Account public key {path} does not match {KeyFilename}. Restore the original key pair.");
            return;
        }
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, expected + "\n", new UTF8Encoding(false));
            TryRestrict(temporary, 0x1A4);
            File.Move(temporary, path, overwrite: false);
        }
        finally { File.Delete(temporary); }
    }

    private static void TryRestrict(string path, int mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            File.SetUnixFileMode(path, (UnixFileMode)mode);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void SaveLocked()
    {
        _store.SaveAccount(_data);
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string Sha256Hex(string value) => Sha256Hex(Encoding.UTF8.GetBytes(value));

    /// <summary>PBKDF2-HMAC-SHA256, 32-byte output.</summary>
    public static byte[] Pbkdf2Sha256(byte[] password, byte[] salt, int iterations, int keyLength = 32)
    {
        if (iterations <= 0 || keyLength <= 0)
        {
            return [];
        }
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, keyLength);
    }

    private AccountUser? FindUserByEmailLocked(string email)
    {
        foreach (AccountUser user in _data.Users.Values)
        {
            if (user.Email == email)
            {
                return user;
            }
        }
        return null;
    }

    private string IssueSessionLocked(string userId)
    {
        string token = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        long now = Now();
        if (Plans.AtCapacity(userId, "maxLogins", _data.Sessions.Values.Where(s => s.ExpiresAt > now).Select(s => s.UserId)))
            throw new AccountException(403, "login_limit", "Login limit reached");
        _data.Sessions[Sha256Hex(token)] = new AccountSession
        {
            UserId = userId,
            CreatedAt = now,
            ExpiresAt = now + SessionTtl,
        };
        return token;
    }

    private readonly SemaphoreSlim _hashSlots = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 8));

    private byte[] HashPassword(string password, byte[] salt, int iterations)
    {
        if (!_hashSlots.Wait(0)) throw new AccountException(429, "rate_limited", "Too many password requests");
        try { return Pbkdf2Sha256(Encoding.UTF8.GetBytes(password), salt, iterations); }
        finally { _hashSlots.Release(); }
    }

    internal static bool ValidEmail(string email) => email.Length <= MaxEmailLength && EmailPattern().IsMatch(email);

    internal AccountUser CreateUser(string email, string password)
    {
        email = email.Trim().ToLowerInvariant();
        if (!ValidEmail(email))
        {
            throw new AccountException(400, "invalid_email", "邮箱格式不正确");
        }
        int passwordRunes = password.EnumerateRunes().Count();
        if (passwordRunes < MinPasswordLength || passwordRunes > MaxPasswordLength)
        {
            throw new AccountException(400, "weak_password", "密码至少 8 位");
        }
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        return new AccountUser
        {
            Id = RandomHex(16),
            Email = email,
            PasswordSalt = salt,
            PasswordHash = HashPassword(password, salt, _iterations),
            PasswordIterations = _iterations,
            TenantId = RandomNumberGenerator.GetBytes(16),
            Plan = Plans.DefaultId,
            CreatedAt = Now(),
            Status = "active",
        };
    }

    internal T ProvisionUser<T>(string email, string password, Func<MasterDbContext, AccountUser, T> provision)
    {
        var policy = Auth.Settings;
        if (policy.Mode == "oidc") throw AccountAuth.Bad("Local accounts are disabled");
        var user = CreateUser(email, password);
        lock (Auth.Gate)
        {
            Auth.RequireCurrent(policy);
            return CommitUser(user, provision);
        }
    }

    internal T CommitUser<T>(AccountUser user, Func<MasterDbContext, AccountUser, T> provision)
    {
        lock (_gate)
        {
            user.Plan = Plans.DefaultId;
            if (FindUserByEmailLocked(user.Email) is not null)
                throw new AccountException(409, "email_taken", "该邮箱已注册");
            var result = _store.EnterpriseTransaction(db =>
            {
                Store.InsertAccountUser(db, user);
                return provision(db, user);
            });
            _data.Users.Add(user.Id, user);
            return result;
        }
    }

    internal AccountUser PrepareOidcUser(string email) => CreateUser(email, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));

    public AccountUser VerifyCredentials(string email, string password)
    {
        var policy = Auth.Settings;
        email = email.Trim().ToLowerInvariant();
        AccountUser? stored;
        lock (_gate)
        {
            stored = Auth.ResolvePassword(email) is string id ? _data.Users.GetValueOrDefault(id) : null;
            stored = stored is null ? null : Clone(stored);
        }
        if (stored is null)
        {
            // Keep the timing shape close to a real check. The HTTP handler
            // throttles repeated failures by email and source address.
            HashPassword("xxxxxxxx", new byte[16], DefaultIterations);
            throw new AccountException(401, "bad_credentials", "邮箱或密码错误");
        }
        int iterations = stored.PasswordIterations > 0 ? stored.PasswordIterations : DefaultIterations;
        byte[] digest = HashPassword(password, stored.PasswordSalt, iterations);
        if (!CryptographicOperations.FixedTimeEquals(digest, stored.PasswordHash))
        {
            throw new AccountException(401, "bad_credentials", "邮箱或密码错误");
        }
        if (stored.Status != "active")
        {
            throw new AccountException(403, "disabled", "账号已停用");
        }

        lock (Auth.Gate)
        {
            Auth.RequireCurrent(policy);
            return RecheckCredentials(email, stored);
        }
    }

    internal AccountUser RecheckCredentials(string email, AccountUser stored)
    {
        lock (_gate)
        {
            if (!_data.Users.TryGetValue(stored.Id, out AccountUser? current) || current.Status != "active" ||
                current.AuthRevision != stored.AuthRevision || !CryptographicOperations.FixedTimeEquals(current.PasswordHash, stored.PasswordHash) ||
                Auth.ResolvePassword(email) != current.Id)
            {
                throw new AccountException(403, "disabled", "账号已停用");
            }
            return Clone(current);
        }
    }

    public (AccountUser User, bool Ok) UserForToken(string token)
    {
        if (token.Length == 0)
        {
            return (new AccountUser(), false);
        }
        long now = Now();
        lock (_gate)
        {
            if (!_data.Sessions.TryGetValue(Sha256Hex(token), out AccountSession? session) ||
                session.ExpiresAt <= now)
            {
                return (new AccountUser(), false);
            }
            if (!_data.Users.TryGetValue(session.UserId, out AccountUser? user) || user.Status != "active")
            {
                return (new AccountUser(), false);
            }
            return (Clone(user), true);
        }
    }

    public (AccountUser User, string Token) SignInVerifiedMember(string userId)
    {
        lock (_gate)
        {
            if (!_data.Users.TryGetValue(userId, out var user) || user.Status != "active")
                throw new AccountException(403, "forbidden", "No active organization membership");
            string token = IssueSessionLocked(user.Id);
            try
            {
                SaveLocked();
            }
            catch
            {
                _data.Sessions.Remove(Sha256Hex(token));
                throw;
            }
            return (Clone(user), token);
        }
    }

    public void Logout(string token)
    {
        lock (Auth.Gate)
        lock (_gate)
        {
            string hash = Sha256Hex(token);
            if (!_data.Sessions.ContainsKey(hash))
            {
                return;
            }
            _data.Sessions.Remove(hash);
            SaveLocked();
        }
    }

    private string NewDeviceIdLocked()
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            byte[] raw = RandomNumberGenerator.GetBytes(4);
            uint value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(raw) % 900_000_000u;
            string id = (100_000_000 + value).ToString("D9");
            if (!_data.Devices.ContainsKey(id) && !_data.RevokedDevices.ContainsKey(id))
            {
                return id;
            }
        }
        throw new AccountException(503, "id_space_exhausted", "设备 ID 空间已满");
    }

    /// <summary>
    /// Registers a computer for an organization member and issues its device
    /// certificate and refresh credential. Only a join link reaches this: the
    /// master never registers a device from an unauthenticated request.
    /// </summary>
    public AccountClaim ClaimDevice(string ownerId, string name, byte[] hostKey, EnterpriseDirectory organizations)
    {
        if (hostKey.Length != Wire.IdentityKeySize)
        {
            throw new AccountException(400, "bad_host_key", "主机公钥长度不正确");
        }
        name = name.Trim();
        if (name.Length == 0)
        {
            name = "未命名设备";
        }
        name = CapRunes(name, MaxNameLength);
        long now = Now();

        lock (_gate)
        {
            if (!_data.Users.TryGetValue(ownerId, out AccountUser? user))
            {
                throw new AccountException(403, "forbidden", "Device owner has no organization membership");
            }
            if (user.Status != "active")
            {
                throw new AccountException(403, "disabled", "账号已停用");
            }
            if (Plans.AtCapacity(ownerId, "maxDevices", _data.Devices.Values.Select(d => d.UserId)))
                throw new AccountException(403, "device_limit", "Device limit reached");
            byte[] tenantId = DeviceTenant(user, organizations);
            string deviceId = NewDeviceIdLocked();
            string refresh = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            _data.Devices[deviceId] = new AccountDevice
            {
                DeviceId = deviceId,
                HostKey = (byte[])hostKey.Clone(),
                UserId = user.Id,
                Name = name,
                RefreshHash = Sha256Hex(refresh),
                CreatedAt = now,
                LastSeen = now,
            };
            try
            {
                SaveLocked();
            }
            catch
            {
                _data.Devices.Remove(deviceId);
                throw;
            }
            byte[] cert = MakeDeviceCert(deviceId, hostKey, tenantId);
            return new AccountClaim
            {
                DeviceId = deviceId,
                Cert = Convert.ToBase64String(cert),
                RefreshToken = refresh,
                UserId = user.Id,
                TenantId = Convert.ToBase64String(tenantId),
                Plan = Plans.EffectiveId(user.Id),
            };
        }
    }

    private static byte[] DeviceTenant(AccountUser user, EnterpriseDirectory organizations) =>
        Convert.FromHexString(organizations.OrganizationFor(user.Id)?.Id ??
            throw new AccountException(403, "forbidden", "Device owner has no organization membership"));

    public AccountRefreshResult RefreshCert(string deviceId, string refresh, byte[] hostKey,
        EnterpriseDirectory organizations)
    {
        lock (_gate)
        {
            if (!_data.Devices.TryGetValue(deviceId, out AccountDevice? device) ||
                device.RefreshHash != Sha256Hex(refresh) ||
                hostKey.Length != device.HostKey.Length ||
                !CryptographicOperations.FixedTimeEquals(hostKey, device.HostKey))
            {
                throw new AccountException(401, "bad_device_credential", "设备凭据无效");
            }
            if (!_data.Users.TryGetValue(device.UserId, out AccountUser? user))
            {
                throw new AccountException(401, "bad_device_credential", "设备凭据无效");
            }
            if (user.Status != "active")
            {
                throw new AccountException(403, "disabled", "账号已停用");
            }
            byte[] tenant = DeviceTenant(user, organizations);
            device.LastSeen = Now();
            string plan = Plans.EffectiveId(user.Id);
            SaveLocked();
            byte[] cert = MakeDeviceCert(deviceId, hostKey, tenant);
            return new AccountRefreshResult
            {
                DeviceId = deviceId,
                Cert = Convert.ToBase64String(cert),
                Plan = plan,
            };
        }
    }

    /// <summary>
    /// Checks a device's own credentials without changing anything. The control
    /// policy endpoint uses it so a computer can read its policy while nobody
    /// is signed in.
    /// </summary>
    public bool DeviceCredentialValid(string deviceId, string refresh, byte[] hostKey)
    {
        lock (_gate)
        {
            return _data.Devices.TryGetValue(deviceId, out AccountDevice? device) &&
                   device.RefreshHash == Sha256Hex(refresh) &&
                   hostKey.Length == device.HostKey.Length &&
                   CryptographicOperations.FixedTimeEquals(hostKey, device.HostKey) &&
                   _data.Users.TryGetValue(device.UserId, out var owner) && owner.Status == "active" &&
                   _store.EnterpriseTransaction(db => EnterpriseDirectory.OrganizationFor(db, owner.Id) != null);
        }
    }

    /// <summary>
    /// Reports whether a device certificate was invalidated by deleting the
    /// device or by disabling the account that owns the device.
    /// </summary>
    public bool RevokedCert(string deviceId, ReadOnlySpan<byte> tenant, ulong issuedAt)
    {
        if (deviceId.Length == 0)
        {
            return true;
        }
        lock (_gate)
        {
            if (RevokedBeforeCutoff(_data.RevokedDevices, deviceId, issuedAt) ||
                RevokedBeforeCutoff(_data.RevokedTenants, Hex(tenant), issuedAt)) return true;
            // Older deployments recorded only the owner's private tenant cutoff,
            // even for certificates whose wire tenant was the shared organization.
            return _data.Devices.TryGetValue(deviceId, out var device) &&
                   _data.Users.TryGetValue(device.UserId, out var owner) &&
                   RevokedBeforeCutoff(_data.RevokedTenants, Hex(owner.TenantId), issuedAt);
        }
    }

    private static bool RevokedBeforeCutoff(Dictionary<string, long> cutoffs, string key, ulong issuedAt)
    {
        return cutoffs.TryGetValue(key, out long cutoff) && issuedAt < (ulong)cutoff;
    }

    public void SetPlan(string userId, string plan) => Plans.Apply(new JsonObject
    {
        ["action"] = "assign", ["planId"] = plan, ["userIds"] = new JsonArray(userId)
    });

    public void SetStatus(string userId, string status, PasswordSignIn? signin = null)
    {
        if (status != "active" && status != "disabled")
        {
            throw new AccountException(400, "bad_status", "状态只能是 active 或 disabled");
        }
        lock (Auth.Gate)
        lock (_gate)
        {
            if (!_data.Users.TryGetValue(userId, out AccountUser? user))
            {
                throw new AccountException(404, "not_found", "账号不存在");
            }
            bool disable = status == "disabled";
            string tenant = Hex(user.TenantId);
            // Wire timestamps have one-second resolution. Cover credentials
            // issued during the same second without shortening an existing cutoff.
            long cutoff = Math.Max(Now() + 1, _data.RevokedTenants.GetValueOrDefault(tenant));
            // DeviceTenant is the organization ID. Revoking it would also block
            // every other member, so persist one cutoff per owned device instead.
            var deviceCutoffs = new Dictionary<string, long>(StringComparer.Ordinal);
            if (disable)
                foreach (var device in _data.Devices.Values.Where(d => d.UserId == userId))
                    deviceCutoffs[device.DeviceId] = Math.Max(cutoff, _data.RevokedDevices.GetValueOrDefault(device.DeviceId));
            ChangeAuth(db =>
            {
                db.Users.Single(u => u.Id == userId).Status = status;
                if (!disable) return;
                var row = db.Revocations.Find("tenant", tenant);
                if (row is null) db.Revocations.Add(row = new RevocationRow { Kind = "tenant", Key = tenant });
                row.Cutoff = cutoff;
                if (deviceCutoffs.Count == 0) return;
                var ids = deviceCutoffs.Keys.ToArray();
                var existing = db.Revocations.Where(r => r.Kind == "device" && ids.Contains(r.Key)).ToDictionary(r => r.Key);
                foreach (var (id, timestamp) in deviceCutoffs)
                {
                    if (existing.TryGetValue(id, out var entry)) entry.Cutoff = timestamp;
                    else db.Revocations.Add(new RevocationRow { Kind = "device", Key = id, Cutoff = timestamp });
                }
            }, disable, userId);
            user.Status = status;
            if (disable)
            {
                _data.RevokedTenants[tenant] = cutoff;
                foreach (var (id, timestamp) in deviceCutoffs) _data.RevokedDevices[id] = timestamp;
                Auth.Codes.Revoke(userId);
                signin?.Revoke(userId);
            }
            else user.AuthRevision++;
        }
    }

    internal (byte[] Salt, byte[] Digest) PreparePassword(string password)
    {
        int passwordRunes = password.EnumerateRunes().Count();
        if (passwordRunes < MinPasswordLength || passwordRunes > MaxPasswordLength)
        {
            throw new AccountException(400, "weak_password", "密码至少 8 位");
        }
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        return (salt, HashPassword(password, salt, _iterations));
    }

    public void SetPassword(string userId, string password) => PrepareAdminReset(userId, password)();

    internal Action PrepareAdminReset(string userId, string password)
    {
        var policy = Auth.Settings;
        if (policy.Mode == "oidc") throw AccountAuth.Bad("Local password reset is disabled");
        long revision;
        lock (_gate)
        {
            if (!_data.Users.TryGetValue(userId, out var user)) throw new AccountException(404, "not_found", "Unknown account");
            revision = user.AuthRevision;
        }
        var prepared = PreparePassword(password);
        return () =>
        {
            lock (Auth.Gate)
            lock (_gate)
            {
                Auth.RequireCurrent(policy);
                if (!_data.Users.TryGetValue(userId, out var user) || user.AuthRevision != revision)
                    throw new AccountException(409, "account_changed", "Account changed. Please retry.");
                CommitPassword(userId, prepared);
            }
        };
    }

    internal void CommitPassword(string userId, (byte[] Salt, byte[] Digest) prepared)
    {
        var (salt, digest) = prepared;
        lock (Auth.Gate)
        lock (_gate)
        {
            if (!_data.Users.TryGetValue(userId, out AccountUser? user))
            {
                throw new AccountException(404, "not_found", "账号不存在");
            }
            if (Auth.Settings.Mode == "oidc") throw AccountAuth.Bad("Local password reset is disabled");
            ChangeAuth(db =>
            {
                if (!db.Members.Any(m => m.Member == userId && m.OidcSubject == null))
                    throw new AccountException(403, "external_identity", "Password unavailable for this account");
                var row = db.Users.Single(u => u.Id == userId);
                row.PasswordSalt = salt;
                row.PasswordHash = digest;
                row.PasswordIterations = _iterations;
            }, true, userId);
            user.PasswordSalt = salt;
            Auth.Codes.Revoke(userId);
            user.PasswordHash = digest;
            user.PasswordIterations = _iterations;
        }
    }

    /// <summary>Admin deletion: removes any device by id.</summary>
    public void DeleteDevice(string deviceId)
    {
        lock (_gate)
        {
            if (!_data.Devices.ContainsKey(deviceId))
            {
                throw new AccountException(404, "not_found", "设备不存在");
            }
            DeleteDeviceLocked(deviceId);
        }
    }

    /// <summary>Owner deletion from the client.</summary>
    public void DeleteDeviceForOwner(string userId, string deviceId)
    {
        lock (_gate)
        {
            if (!_data.Devices.TryGetValue(deviceId, out AccountDevice? device) || device.UserId != userId)
            {
                throw new AccountException(404, "not_found", "设备不存在");
            }
            DeleteDeviceLocked(deviceId);
        }
    }

    /// <summary>
    /// Admin cleanup used by --forget-id. Returns false when the device was
    /// already absent so the caller can fall back to the relay binding.
    /// </summary>
    public bool TryDeleteDevice(string deviceId)
    {
        lock (_gate)
        {
            if (!_data.Devices.ContainsKey(deviceId))
            {
                return false;
            }
            DeleteDeviceLocked(deviceId);
            return true;
        }
    }

    private void DeleteDeviceLocked(string deviceId)
    {
        long cutoff = Math.Max(Now() + 1, _data.RevokedDevices.GetValueOrDefault(deviceId));
        Resources.DeleteWithDelivery(deviceId, () => _store.DeleteAccountDevice(deviceId, cutoff));
        Plans.ForgetDevice(deviceId);
        _policySerials.Remove(deviceId);
        _data.RevokedDevices[deviceId] = cutoff;
        _data.Devices.Remove(deviceId);
    }

    public AccountAdminSnapshot AdminSnapshot()
    {
        lock (_gate)
        {
            var users = new List<AccountAdminUser>(_data.Users.Count);
            var profiles = Auth.Profiles();
            foreach (AccountUser user in _data.Users.Values)
            {
                var profile = profiles.GetValueOrDefault(user.Id);
                users.Add(new AccountAdminUser(user.Id, user.Email, Plans.EffectiveId(user.Id), user.Status,
                    user.CreatedAt, Convert.ToBase64String(user.TenantId), profile?.Username ?? "",
                    profile?.Phone ?? "", profile?.Role ?? "", profile?.Oidc ?? false));
            }
            var devices = new List<AccountAdminDevice>(_data.Devices.Count);
            foreach (AccountDevice device in _data.Devices.Values)
            {
                devices.Add(new AccountAdminDevice(device.DeviceId, device.UserId, device.Name,
                    device.CreatedAt, device.LastSeen));
            }
            users.Sort((left, right) => left.CreatedAt.CompareTo(right.CreatedAt));
            devices.Sort((left, right) => left.CreatedAt.CompareTo(right.CreatedAt));
            return new AccountAdminSnapshot(users, devices);
        }
    }

    public AccountStats Stats()
    {
        lock (_gate)
        {
            return new AccountStats(_data.Users.Count, _data.Devices.Count);
        }
    }

    public AccountPublicUser PublicUser(AccountUser user)
    {
        var policy = Plans.Resolve(user.Id);
        long kbps = policy["limits"]!["relayVideoKbps"]?.Deserialize<long>() ?? 0;
        return new(user.Id, user.Email, policy["planId"]!.GetValue<string>(), Convert.ToBase64String(user.TenantId),
            (ushort)Math.Min(ushort.MaxValue, kbps / 1000));
    }

    public byte[] MakeDeviceCert(string deviceId, ReadOnlySpan<byte> hostKey, ReadOnlySpan<byte> tenant)
    {
        long issued = Now();
        byte[] output = new byte[Wire.DeviceCertSize];
        output[0] = Wire.DeviceCertType;
        Encoding.ASCII.GetBytes(deviceId, output.AsSpan(1, Wire.IdSize));
        hostKey[..Wire.IdentityKeySize].CopyTo(output.AsSpan(1 + Wire.IdSize));
        tenant[..16].CopyTo(output.AsSpan(1 + Wire.IdSize + Wire.IdentityKeySize));
        int offset = 1 + Wire.IdSize + Wire.IdentityKeySize + 16;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(offset), (ulong)issued);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(offset + 8), (ulong)(issued + DeviceCertTtl));
        Sign(output.AsSpan(0, Wire.DeviceCertSignedSize)).CopyTo(output.AsSpan(Wire.DeviceCertSignedSize));
        return output;
    }

    internal byte[] MakeSessionGrant(string deployment, ManagedTarget target, string device, string actor, ulong issued,
        byte[] jti, byte[] controller)
    {
        byte[] unsigned = SessionGrant.EncodeUnsigned(PublicKey, deployment, target.Organization, device, target.HostKey,
            actor, target.Permissions, issued, target.Expires == 0 ? issued + SessionGrant.MaxLeaseSeconds : target.Expires,
            jti, controller);
        byte[] result = new byte[SessionGrant.Size];
        unsigned.CopyTo(result, 0);
        Sign(unsigned).CopyTo(result, SessionGrant.SignedSize);
        return result;
    }

    internal byte[] Sign(ReadOnlySpan<byte> data)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, _private);
        byte[] buffer = data.ToArray();
        signer.BlockUpdate(buffer, 0, buffer.Length);
        return signer.GenerateSignature();
    }

    /// <summary>
    /// Drops expired sessions plus revocation cutoffs whose credentials have
    /// all expired. Called periodically by the master sweeper.
    /// </summary>
    public void Prune()
    {
        lock (_gate)
        {
            if (PruneLocked())
            {
                try
                {
                    SaveLocked();
                }
                catch (Exception error)
                {
                    Log.Error("cannot prune account data", ("error", error.Message));
                }
            }
        }
    }

    private bool PruneLocked()
    {
        long now = Now();
        bool changed = false;
        foreach (string hash in _data.Sessions
                     .Where(entry => entry.Value.ExpiresAt <= now).Select(entry => entry.Key).ToList())
        {
            _data.Sessions.Remove(hash);
            changed = true;
        }
        long revokedBefore = now - DeviceCertTtl - 3600;
        foreach (string deviceId in _data.RevokedDevices
                     .Where(entry => entry.Value < revokedBefore).Select(entry => entry.Key).ToList())
        {
            _data.RevokedDevices.Remove(deviceId);
            changed = true;
        }
        return changed;
    }

    public static bool ValidUserId(string id) => UserIdPattern().IsMatch(id);

    private static string Hex(ReadOnlySpan<byte> value) =>
        Convert.ToHexString(value).ToLowerInvariant();

    private static string Base64UrlEncode(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string RandomHex(int byteLength) =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(byteLength)).ToLowerInvariant();

    private static string CapRunes(string value, int limit)
    {
        var builder = new StringBuilder(value.Length);
        int count = 0;
        foreach (Rune rune in value.EnumerateRunes())
        {
            if (count++ == limit)
            {
                break;
            }
            builder.Append(rune.ToString());
        }
        return builder.ToString();
    }

    private AccountUser Clone(AccountUser user) => new()
    {
        AuthRevision = user.AuthRevision,
        Id = user.Id,
        Email = user.Email,
        PasswordSalt = (byte[])user.PasswordSalt.Clone(),
        PasswordHash = (byte[])user.PasswordHash.Clone(),
        PasswordIterations = user.PasswordIterations,
        TenantId = (byte[])user.TenantId.Clone(),
        Plan = Plans.EffectiveId(user.Id),
        CreatedAt = user.CreatedAt,
        Status = user.Status,
    };
}
