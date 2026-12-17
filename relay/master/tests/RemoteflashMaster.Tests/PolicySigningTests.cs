using System.Buffers.Binary;
using System.Text.Json.Nodes;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class PolicySigningTests
{
    [Fact]
    public void ResolvedPolicyAndReceiptHoldActualAccountGateUntilAssemblyCompletes()
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("receipt-lock-order");
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            string owner = AdminServer.ProvisionEnterpriseUser(account, "receipt-lock-order", "bound@example.com", "password123", "member", "", "").User.Id;
            string device = account.ClaimDevice(owner, "pc", TestKeys.HostKey(), new EnterpriseDirectory(store)).DeviceId;
            var packet = account.MakeResourcePolicy(device);
            long serial = BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(45));
            var receipt = new JsonObject { ["device"] = device, ["userId"] = owner, ["revision"] = serial };
            using var started = new ManualResetEventSlim();
            Task writer;
            lock (account.ResourceGate)
            {
                var resolved = account.Plans.Resolve(owner, device);
                writer = Task.Run(() => { started.Set(); account.Plans.Apply(new JsonObject { ["action"] = "override", ["scope"] = "device",
                    ["targetId"] = device, ["limits"] = new JsonObject { ["relayFps"] = 29 } }); });
                Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                Assert.False(writer.IsCompleted);
                Assert.True(account.PolicyReceiptBoundary(receipt, resolved) > 0);
            }
            Assert.True(writer.Wait(TimeSpan.FromSeconds(5)));
            lock (account.ResourceGate)
                Assert.Equal(0, account.PolicyReceiptBoundary(receipt, account.Plans.Resolve(owner, device)));
        });
    }

    [Fact]
    public async Task ReceiptAndResolvedPolicyRemainBoundDuringConcurrentChanges()
    {
        using var dir = new TempDirectory();
        Databases.Each(open =>
        {
            using var store = open("receipt-race");
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            string owner = AdminServer.ProvisionEnterpriseUser(account, "receipt-race", "race@example.com",
                "password123", "member", "", "").User.Id;
            string device = account.ClaimDevice(owner, "pc", TestKeys.HostKey(), new EnterpriseDirectory(store)).DeviceId;
            var packet = account.MakeResourcePolicy(device);
            long serial = BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(45));
            var receipt = new JsonObject { ["device"] = device, ["userId"] = owner, ["revision"] = serial };
            var writer = Task.Run(() =>
            {
                for (int i = 0; i < 10; i++) account.Plans.Apply(new JsonObject { ["action"] = "override", ["scope"] = "device",
                    ["targetId"] = device, ["limits"] = new JsonObject { ["relayFps"] = i + 1 } });
            });
            for (int i = 0; i < 30; i++)
                lock (account.ResourceGate)
                {
                    var policy = account.Plans.Resolve(owner, device);
                    long boundary = account.PolicyReceiptBoundary(receipt, policy);
                    if (policy["sources"]?["relayFps"]?.ToString() == "device") Assert.Equal(0, boundary);
                }
            writer.GetAwaiter().GetResult();
            Assert.Equal(0, account.PolicyReceiptBoundary(receipt, account.Plans.Resolve(owner, device)));
        });
        await Task.CompletedTask;
    }

    [Fact]
    public void NewCodecPermissionsDefaultFromLegacyCodecsAndAllowExplicitOverride()
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("new-codec-permissions");
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            string owner = AdminServer.ProvisionEnterpriseUser(account, "new-codec-permissions", "codecs@example.com",
                "password123", "member", "", "").User.Id;
            string device = account.ClaimDevice(owner, "pc", TestKeys.HostKey(), new EnterpriseDirectory(store)).DeviceId;
            uint Flags(byte[] packet) => BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(69));
            var defaults = Flags(account.MakeResourcePolicy(device));
            Assert.True((defaults & (1u << 27)) != 0);
            Assert.True((defaults & (1u << 28)) != 0);
            // Omitting av1/vp9 must not grant them when both legacy codecs are
            // explicitly denied.
            account.Plans.Apply(new JsonObject
            {
                ["action"] = "override", ["scope"] = "device", ["targetId"] = device,
                ["limits"] = new JsonObject { ["h264"] = false, ["hevc"] = false }
            });
            var denied = Flags(account.MakeResourcePolicy(device));
            Assert.False((denied & (1u << 27)) != 0);
            Assert.False((denied & (1u << 28)) != 0);
            account.Plans.Apply(new JsonObject
            {
                ["action"] = "override", ["scope"] = "device", ["targetId"] = device,
                ["limits"] = new JsonObject { ["h264"] = false, ["hevc"] = false, ["av1"] = true }
            });
            var explicitAv1 = Flags(account.MakeResourcePolicy(device));
            Assert.True((explicitAv1 & (1u << 27)) != 0);
            Assert.False((explicitAv1 & (1u << 28)) != 0);
        });
    }

    [Fact]
    public void ReloadAdvancesPastFutureDeliveryAndCapsSignatureAtScheduledOverride()
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("test-deployment");
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            string owner = AdminServer.ProvisionEnterpriseUser(account, "test-deployment", "signing@example.com",
                "password123", "member", "", "").User.Id;
            string device = account.ClaimDevice(owner, "pc", TestKeys.HostKey(), new EnterpriseDirectory(store)).DeviceId;
            long future = DateTime.UtcNow.AddDays(1).Ticks;
            Assert.True(account.Resources.Sent(device, owner, future, true));

            var restarted = new AccountService(dir.Root, store);
            long boundary = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30;
            restarted.Plans.Apply(new JsonObject
            {
                ["action"] = "override", ["scope"] = "device", ["targetId"] = device, ["startsAt"] = boundary,
                ["limits"] = new JsonObject { ["relayFps"] = 17 }
            });
            byte[] policy = restarted.MakeResourcePolicy(device);
            long serial = BinaryPrimitives.ReadInt64LittleEndian(policy.AsSpan(45));
            Assert.Equal(future + 1, serial);
            Assert.Equal(boundary, BinaryPrimitives.ReadInt64LittleEndian(policy.AsSpan(61)));
            Assert.True(restarted.Resources.Sent(device, owner, serial, true));
            Assert.Equal(serial, BinaryPrimitives.ReadInt64LittleEndian(restarted.MakeResourcePolicy(device).AsSpan(45)));
        });
    }
}
