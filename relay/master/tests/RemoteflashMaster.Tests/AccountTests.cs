using Xunit;

namespace Remoteflash.Master.Tests;

/// <summary>
/// The account control plane of the enterprise master: a password user lives
/// in an organization, a device can only be claimed by an active member of
/// one, and every credential is bound to a revocation cutoff.
/// </summary>
public sealed class AccountTests : IDisposable
{
    private readonly List<TempDirectory> _directories = [];

    public void Dispose()
    {
        foreach (TempDirectory directory in _directories)
        {
            directory.Dispose();
        }
    }

    private TempDirectory NewDirectory()
    {
        var directory = new TempDirectory();
        _directories.Add(directory);
        return directory;
    }

    /// <summary>
    /// Runs a body with a fresh database, an account service and an
    /// organization directory, once per backend the checkout can reach.
    /// </summary>
    private void WithAccount(Action<AccountService, EnterpriseDirectory, Store> body)
    {
        Databases.Each(open =>
        {
            TempDirectory directory = NewDirectory();
            using Store store = open("test-deployment");
            // Keep the tests fast; every user record stores the iteration count
            // it was hashed with, so the stored hash still verifies.
            var account = new AccountService(directory.Root, store) { Iterations = 1000 };
            var organizations = new EnterpriseDirectory(store);
            body(account, organizations, store);
        });
    }

    [Fact]
    public void MultipleOrganizationsRequireAnExplicitChoiceForPasswordUsers()
    {
        WithAccount((account, organizations, _) =>
        {
            AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "first@example.com", "password123", "admin", "", "First");
            var second = account.ProvisionUser("second@example.com", "password123",
                (db, user) => EnterpriseDirectory.Bootstrap(db, "Second", user.Id, ""));

            var error = Assert.Throws<AccountException>(() => AdminServer.ProvisionEnterpriseUser(account,
                "test-deployment", "member@example.com", "password123", "member", "", ""));
            Assert.Equal("org_required", error.Code);

            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "member@example.com", "password123", "member", second.Id, "");
            Assert.Equal(second.Id, organizations.OrganizationFor(member.User.Id)?.Id);
        });
    }

    [Fact]
    public void PasswordUsersLiveInAnOrganization()
    {
        WithAccount((account, organizations, _) =>
        {
            var admin = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "admin@example.com", "password123", "member", "", "");
            // The first user of a deployment bootstraps the organization and
            // becomes its administrator.
            Assert.Equal("admin", admin.Role);
            Assert.Single(organizations.Organizations());
            Assert.Equal(admin.Org, organizations.OrganizationFor(admin.User.Id)?.Id);
            Assert.Equal("free", admin.User.Plan);
            Assert.Equal("active", admin.User.Status);

            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "member@example.com", "password123", "member", admin.Org, "");
            Assert.Equal("member", member.Role);
            Assert.Equal(admin.Org, member.Org);
            Assert.Equal(admin.Org, organizations.OrganizationFor(member.User.Id)?.Id);

            var roles = organizations.Members(admin.Org, admin.User.Id, 10, 0)
                .ToDictionary(entry => entry.Id, entry => entry.Role);
            Assert.Equal("admin", roles[admin.User.Id]);
            Assert.Equal("member", roles[member.User.Id]);

            // The same address cannot be provisioned twice.
            AccountException duplicate = Assert.Throws<AccountException>(() =>
                AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                    "admin@example.com", "password123", "member", admin.Org, ""));
            Assert.Equal(409, duplicate.Status);

            // The credentials work.
            AccountUser verified = account.VerifyCredentials("admin@example.com", "password123");
            Assert.Equal(admin.User.Id, verified.Id);
            Assert.Equal(16, verified.TenantId.Length);
        });
    }

    [Fact]
    public void VerifyCredentialsDoesNotIssueSession()
    {
        WithAccount((account, _, _) =>
        {
            var created = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "verify@example.com", "password123", "member", "", "");
            int sessions = account.SessionCount;

            AccountUser verified = account.VerifyCredentials(" Verify@Example.com ", "password123");
            Assert.Equal(created.User.Id, verified.Id);
            Assert.Equal(sessions, account.SessionCount);

            AccountException wrong = Assert.Throws<AccountException>(() =>
                account.VerifyCredentials("verify@example.com", "wrong-password"));
            Assert.Equal(401, wrong.Status);
            Assert.Equal(sessions, account.SessionCount);

            AccountException unknown = Assert.Throws<AccountException>(() =>
                account.VerifyCredentials("missing@example.com", "password123"));
            Assert.Equal(401, unknown.Status);
            Assert.Equal(sessions, account.SessionCount);

            account.SetStatus(created.User.Id, "disabled");
            AccountException disabled = Assert.Throws<AccountException>(() =>
                account.VerifyCredentials("verify@example.com", "password123"));
            Assert.Equal(403, disabled.Status);
            Assert.Equal(sessions, account.SessionCount);
        });
    }

    [Fact]
    public void SignInIssuesASessionAndLogoutRemovesIt()
    {
        WithAccount((account, _, _) =>
        {
            var created = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "signin@example.com", "password123", "member", "", "");

            (AccountUser user, string token) = account.SignInVerifiedMember(created.User.Id);
            Assert.Equal(created.User.Id, user.Id);
            Assert.Equal(1, account.SessionCount);

            (AccountUser found, bool ok) = account.UserForToken(token);
            Assert.True(ok);
            Assert.Equal(created.User.Id, found.Id);
            Assert.False(account.UserForToken("nope").Ok);
            Assert.False(account.UserForToken("").Ok);

            account.Logout(token);
            Assert.False(account.UserForToken(token).Ok);
            Assert.Equal(0, account.SessionCount);

            // A disabled account cannot sign in.
            account.SetStatus(created.User.Id, "disabled");
            Assert.Throws<AccountException>(() => account.SignInVerifiedMember(created.User.Id));
        });
    }

    [Fact]
    public void ClaimingADeviceNeedsAnOrganization()
    {
        WithAccount((account, organizations, _) =>
        {
            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "member@example.com", "password123", "member", "", "");

            // An account without an organization cannot own a device.
            AccountUser outsider = account.ProvisionUser("outsider@example.com", "password123", (db, user) => user);
            AccountException denied = Assert.Throws<AccountException>(() =>
                account.ClaimDevice(outsider.Id, "pc", TestKeys.HostKey(), organizations));
            Assert.Equal(403, denied.Status);

            byte[] hostKey = TestKeys.HostKey();
            AccountClaim claim = account.ClaimDevice(member.User.Id, "workstation", hostKey, organizations);
            Assert.True(Protocol.ValidId(claim.DeviceId));
            Assert.Equal(member.User.Id, claim.UserId);
            Assert.Equal("free", claim.Plan);
            Assert.NotEmpty(claim.RefreshToken);

            byte[] cert = Convert.FromBase64String(claim.Cert);
            Assert.Equal(Wire.DeviceCertSize, cert.Length);
            Assert.True(TestKeys.Verify(account.PublicKey,
                cert.AsSpan(0, Wire.DeviceCertSignedSize), cert.AsSpan(Wire.DeviceCertSignedSize)));
            DeviceCertificate? decoded = Protocol.DecodeDeviceCert(cert);
            Assert.NotNull(decoded);
            Assert.Equal(claim.DeviceId, decoded!.DeviceId);
            Assert.Equal((ulong)AccountService.DeviceCertTtl, decoded.NotAfter - decoded.IssuedAt);
            Assert.Equal(hostKey, decoded.HostKey);
            // The certificate carries the organization of its owner.
            Assert.Equal(Convert.FromHexString(member.Org), decoded.TenantId);
            Assert.Equal(Convert.FromBase64String(claim.TenantId), decoded.TenantId);
        });
    }

    [Fact]
    public void RefreshCertIsBoundToTheHostKey()
    {
        WithAccount((account, organizations, _) =>
        {
            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "refresh@example.com", "password123", "member", "", "");
            byte[] hostKey = TestKeys.HostKey();
            AccountClaim claim = account.ClaimDevice(member.User.Id, "pc", hostKey, organizations);

            byte[] otherKey = (byte[])hostKey.Clone();
            otherKey[0] ^= 1;
            Assert.Throws<AccountException>(() =>
                account.RefreshCert(claim.DeviceId, claim.RefreshToken, otherKey, organizations));
            Assert.Throws<AccountException>(() =>
                account.RefreshCert(claim.DeviceId, "wrong-token", hostKey, organizations));

            AccountRefreshResult refreshed = account.RefreshCert(claim.DeviceId, claim.RefreshToken,
                hostKey, organizations);
            Assert.Equal(claim.DeviceId, refreshed.DeviceId);
            Assert.Equal("free", refreshed.Plan);
            DeviceCertificate? cert = Protocol.DecodeDeviceCert(Convert.FromBase64String(refreshed.Cert));
            Assert.NotNull(cert);
            Assert.Equal(claim.DeviceId, cert!.DeviceId);

            // A disabled account cannot refresh its certificate.
            account.SetStatus(member.User.Id, "disabled");
            AccountException disabled = Assert.Throws<AccountException>(() =>
                account.RefreshCert(claim.DeviceId, claim.RefreshToken, hostKey, organizations));
            Assert.Equal(403, disabled.Status);
        });
    }

    [Fact]
    public void DeviceCredentialsAreCheckedWithoutChangingAnything()
    {
        WithAccount((account, organizations, _) =>
        {
            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "credential@example.com", "password123", "member", "", "");
            byte[] hostKey = TestKeys.HostKey();
            AccountClaim claim = account.ClaimDevice(member.User.Id, "pc", hostKey, organizations);

            Assert.True(account.DeviceCredentialValid(claim.DeviceId, claim.RefreshToken, hostKey));

            byte[] otherKey = (byte[])hostKey.Clone();
            otherKey[0] ^= 1;
            Assert.False(account.DeviceCredentialValid(claim.DeviceId, claim.RefreshToken, otherKey));
            Assert.False(account.DeviceCredentialValid(claim.DeviceId, "wrong-token", hostKey));
            Assert.False(account.DeviceCredentialValid("999999999", claim.RefreshToken, hostKey));
        });
    }

    [Fact]
    public void DisablingOwnerRevokesOnlyTheirOrganizationCertificatesAcrossReactivation()
    {
        WithAccount((account, organizations, store) =>
        {
            var admin = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "admin@example.org", "password123", "admin", "", "");
            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "member@example.org", "password123", "member", admin.Org, "");
            DeviceCertificate Claim(string id)
            {
                var claim = account.ClaimDevice(id, "pc", TestKeys.HostKey(), organizations);
                return Protocol.DecodeDeviceCert(Convert.FromBase64String(claim.Cert))!;
            }
            var first = Claim(member.User.Id);
            var second = Claim(member.User.Id);
            var other = Claim(admin.User.Id);
            Assert.Equal(Convert.FromHexString(admin.Org), first.TenantId);
            Assert.Equal(first.TenantId, other.TenantId);
            static bool Revoked(AccountService service, DeviceCertificate cert) =>
                service.RevokedCert(cert.DeviceId, cert.TenantId, cert.IssuedAt);
            Assert.False(Revoked(account, first));
            account.SetStatus(member.User.Id, "disabled");
            Assert.True(Revoked(account, first));
            Assert.True(Revoked(account, second));
            Assert.False(Revoked(account, other));
            account.SetStatus(member.User.Id, "active");
            Assert.True(Revoked(account, first));
            var cutoffs = store.LoadAccount().RevokedDevices;
            Assert.Contains(first.DeviceId, cutoffs.Keys);
            Assert.Contains(second.DeviceId, cutoffs.Keys);
            Assert.DoesNotContain(other.DeviceId, cutoffs.Keys);
            var reloaded = new AccountService(account.Directory, store);
            Assert.True(Revoked(reloaded, first));
            Assert.True(Revoked(reloaded, second));
            Assert.False(Revoked(reloaded, other));
            Assert.False(reloaded.RevokedCert(first.DeviceId, first.TenantId, (ulong)cutoffs[first.DeviceId]));

            // A pre-upgrade disable left only the owner's private tenant cutoff.
            store.EnterpriseTransaction(db =>
            {
                db.Revocations.RemoveRange(db.Revocations.Where(row => row.Kind == "device").ToList());
                return true;
            });
            var legacy = new AccountService(account.Directory, store);
            Assert.True(Revoked(legacy, first));
            Assert.False(Revoked(legacy, other));
        });
    }

    [Fact]
    public void RevokedCertUsesCutoffs()
    {
        WithAccount((account, organizations, _) =>
        {
            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "revoke@example.com", "password123", "member", "", "");
            byte[] hostKey = TestKeys.HostKey();
            AccountClaim claim = account.ClaimDevice(member.User.Id, "pc", hostKey, organizations);
            DeviceCertificate cert = Protocol.DecodeDeviceCert(Convert.FromBase64String(claim.Cert))!;
            AccountUser owner = account.VerifyCredentials("revoke@example.com", "password123");

            Assert.False(account.RevokedCert(cert.DeviceId, cert.TenantId, cert.IssuedAt));

            // Deleting the device invalidates the certificate it holds.
            account.DeleteDevice(claim.DeviceId);
            Assert.True(account.RevokedCert(cert.DeviceId, cert.TenantId, cert.IssuedAt));
            // A certificate issued after the cutoff is still good.
            Assert.False(account.RevokedCert(cert.DeviceId, cert.TenantId, Protocol.NowSeconds() + 2));

            // Disabling the account cuts off the tenant of the account.
            account.SetStatus(member.User.Id, "disabled");
            Assert.True(account.RevokedCert(cert.DeviceId, owner.TenantId, cert.IssuedAt));
            Assert.False(account.RevokedCert(cert.DeviceId, owner.TenantId, Protocol.NowSeconds() + 2));
        });
    }

    [Fact]
    public void PlanStatusAndPasswordChanges()
    {
        WithAccount((account, _, _) =>
        {
            var created = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "manage@example.com", "password123", "member", "", "");
            string id = created.User.Id;

            account.SetPlan(id, "pro");
            Assert.Equal("pro", account.VerifyCredentials("manage@example.com", "password123").Plan);
            Assert.Equal(400, Assert.Throws<AccountException>(() => account.SetPlan(id, "enterprise")).Status);
            Assert.Equal(404, Assert.Throws<AccountException>(() => account.SetPlan("missing", "pro")).Status);

            // Disabling an account revokes its sessions.
            (_, string token) = account.SignInVerifiedMember(id);
            Assert.True(account.UserForToken(token).Ok);
            account.SetStatus(id, "disabled");
            Assert.False(account.UserForToken(token).Ok);
            Assert.Equal(0, account.SessionCount);
            Assert.Equal(400, Assert.Throws<AccountException>(() => account.SetStatus(id, "deleted")).Status);
            Assert.Equal(404, Assert.Throws<AccountException>(() => account.SetStatus("missing", "active")).Status);
            account.SetStatus(id, "active");
            Assert.Equal(id, account.VerifyCredentials("manage@example.com", "password123").Id);

            // A password reset revokes the sessions as well.
            (_, string token2) = account.SignInVerifiedMember(id);
            Assert.Equal(400, Assert.Throws<AccountException>(() => account.SetPassword(id, "short")).Status);
            account.SetPassword(id, "new-password-123");
            Assert.False(account.UserForToken(token2).Ok);
            Assert.Equal(401, Assert.Throws<AccountException>(() =>
                account.VerifyCredentials("manage@example.com", "password123")).Status);
            Assert.Equal(id, account.VerifyCredentials("manage@example.com", "new-password-123").Id);
        });
    }

    [Fact]
    public void DevicesCanBeDeletedByTheOwnerAndByTheAdmin()
    {
        WithAccount((account, organizations, _) =>
        {
            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "delete@example.com", "password123", "member", "", "");
            AccountClaim claim = account.ClaimDevice(member.User.Id, "pc", TestKeys.HostKey(), organizations);
            DeviceCertificate cert = Protocol.DecodeDeviceCert(Convert.FromBase64String(claim.Cert))!;

            // Another account cannot delete the device.
            AccountException denied = Assert.Throws<AccountException>(() =>
                account.DeleteDeviceForOwner("0123456789abcdef0123456789abcdef", claim.DeviceId));
            Assert.Equal(404, denied.Status);
            Assert.False(account.RevokedCert(cert.DeviceId, cert.TenantId, cert.IssuedAt));

            account.DeleteDeviceForOwner(member.User.Id, claim.DeviceId);
            Assert.Equal(0, account.Stats().Devices);
            Assert.True(account.RevokedCert(cert.DeviceId, cert.TenantId, cert.IssuedAt));

            // The admin path reports whether the device was there at all.
            Assert.False(account.TryDeleteDevice(claim.DeviceId));
            AccountClaim second = account.ClaimDevice(member.User.Id, "pc-2", TestKeys.HostKey(), organizations);
            Assert.True(account.TryDeleteDevice(second.DeviceId));
            Assert.Equal(0, account.Stats().Devices);

            // Deleting an unknown device is an error for the admin path.
            Assert.Equal(404, Assert.Throws<AccountException>(() => account.DeleteDevice("999999999")).Status);
        });
    }

    [Fact]
    public void ChangingPlanUpdatesSignedPolicyWithoutInvalidatingDeviceIdentity()
    {
        WithAccount((account, organizations, _) =>
        {
            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "policy@example.com", "password123", "member", "", "");
            byte[] host = TestKeys.HostKey();
            AccountClaim claim = account.ClaimDevice(member.User.Id, "pc", host, organizations);
            DeviceCertificate identity = Protocol.DecodeDeviceCert(Convert.FromBase64String(claim.Cert))!;
            byte[] ReadSignedPolicy()
            {
                byte[] signed = account.MakeResourcePolicy(claim.DeviceId);
                Assert.InRange(signed.Length, Wire.SignatureSize + 1, 1200 - Wire.RegisterAckSize);
                Assert.True(TestKeys.Verify(account.PublicKey, signed.AsSpan(..^Wire.SignatureSize),
                    signed.AsSpan(^Wire.SignatureSize..)));
                return signed;
            }

            byte[] initial = ReadSignedPolicy();
            account.SetPlan(member.User.Id, "pro");
            byte[] updated = ReadSignedPolicy();
            Assert.False(initial.AsSpan().SequenceEqual(updated));
            Assert.False(TestKeys.Verify(account.PublicKey, updated.AsSpan(..^Wire.SignatureSize),
                initial.AsSpan(^Wire.SignatureSize..)));
            Assert.False(account.RevokedCert(identity.DeviceId, identity.TenantId, identity.IssuedAt));
            Assert.Equal("pro", account.RefreshCert(claim.DeviceId, claim.RefreshToken, host, organizations).Plan);
        });
    }

    [Fact]
    public void AdminSnapshotAndStats()
    {
        WithAccount((account, organizations, _) =>
        {
            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "snapshot@example.com", "password123", "member", "", "");
            AccountClaim claim = account.ClaimDevice(member.User.Id, "pc", TestKeys.HostKey(), organizations);

            AccountAdminSnapshot snapshot = account.AdminSnapshot();
            AccountAdminUser user = Assert.Single(snapshot.Users);
            Assert.Equal(member.User.Id, user.Id);
            Assert.Equal("snapshot@example.com", user.Email);
            Assert.Equal("free", user.Plan);
            Assert.Equal("active", user.Status);
            AccountAdminDevice device = Assert.Single(snapshot.Devices);
            Assert.Equal(claim.DeviceId, device.DeviceId);
            Assert.Equal(member.User.Id, device.UserId);
            Assert.Equal("pc", device.Name);

            AccountStats stats = account.Stats();
            Assert.Equal(1, stats.Users);
            Assert.Equal(1, stats.Devices);

            AccountPublicUser publicUser = account.PublicUser(
                account.VerifyCredentials("snapshot@example.com", "password123"));
            Assert.Equal("snapshot@example.com", publicUser.Email);
            Assert.Equal(2, publicUser.MaxBitrateMbps);
        });
    }

    [Fact]
    public void PruneDropsExpiredSessionsAndStaleCutoffs()
    {
        Databases.Each(open =>
        {
            TempDirectory directory = NewDirectory();
            using Store store = open("prune-test");
            // An expired session and a cutoff whose certificates have all
            // expired are written straight into the account tables.
            AccountData data = AccountData.Create();
            data.Sessions["expired"] = new AccountSession { UserId = "user", CreatedAt = 1, ExpiresAt = 2 };
            data.RevokedDevices["123456789"] = 1;
            store.SaveAccount(data);

            var account = new AccountService(directory.Root, store);
            Assert.Equal(0, account.SessionCount);
            AccountData loaded = store.LoadAccount();
            Assert.Empty(loaded.Sessions);
            Assert.Empty(loaded.RevokedDevices);
            // Pruning again changes nothing.
            account.Prune();
            Assert.Equal(0, account.SessionCount);
        });
    }

    [Fact]
    public void RejectsMalformedInput()
    {
        WithAccount((account, organizations, _) =>
        {
            var member = AdminServer.ProvisionEnterpriseUser(account, "test-deployment",
                "input@example.com", "password123", "member", "", "");

            // A host key of the wrong size is not a device.
            AccountException badKey = Assert.Throws<AccountException>(() =>
                account.ClaimDevice(member.User.Id, "pc", new byte[3], organizations));
            Assert.Equal(400, badKey.Status);

            // An unknown device cannot be deleted.
            Assert.Equal(404, Assert.Throws<AccountException>(() => account.DeleteDevice("999999999")).Status);

            // A long device name is capped.
            AccountClaim claim = account.ClaimDevice(member.User.Id, new string('x', 200),
                TestKeys.HostKey(), organizations);
            Assert.True(Protocol.ValidId(claim.DeviceId));
            Assert.Equal(AccountService.MaxNameLength, account.AdminSnapshot().Devices[0].Name.Length);

            // A password that is too short is refused.
            Assert.Equal(400, Assert.Throws<AccountException>(() =>
                account.SetPassword(member.User.Id, "short")).Status);

            // A malformed address never becomes a user.
            Assert.Equal(400, Assert.Throws<AccountException>(() =>
                account.ProvisionUser("not-an-address", "password123", (db, user) => user)).Status);
            Assert.Equal(400, Assert.Throws<AccountException>(() =>
                account.ProvisionUser("weak@example.com", "short", (db, user) => user)).Status);
        });
    }
}
