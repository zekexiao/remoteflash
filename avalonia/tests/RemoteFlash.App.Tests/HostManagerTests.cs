using System.Buffers.Binary;
using RemoteFlash.App.Services;
using RemoteFlash.Native;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class HostManagerTests
{
    [Theory]
    [InlineData(ServerMode.DirectIp, "direct-ip")]
    [InlineData(ServerMode.Forward, "forward")]
    [InlineData(ServerMode.Enterprise, "enterprise")]
    public void TheServiceStartLineNamesOnlyServerModesTheHostStillKnows(ServerMode mode, string expected)
    {
        var config = new HostConfig(47800, 0, 0, "auto", "auto", 0, true, "relay.example:47810", "", false, 0, mode);

        var line = ServiceProtocol.SerializeStart(config);
        Assert.NotNull(line);
        Assert.Contains("serverMode=" + expected, line);
        Assert.DoesNotContain("legacy", line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AHostWithoutAConfiguredServerModeStartsAsADirectConnection()
    {
        var config = new HostConfig(47800, 0, 0, "auto", "auto", 0, true, "", "", false, 0);

        var line = ServiceProtocol.SerializeStart(config);
        Assert.NotNull(line);
        Assert.Contains("serverMode=direct-ip", line);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DiagnosticLogUsesMostRecentlyWrittenFileAcrossHostModes(bool portableIsNewer)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var portable = root.CreateSubdirectory("portable").FullName;
            var service = root.CreateSubdirectory("service").FullName;
            var portableLog = Path.Combine(portable, "host_2026-12-08.log");
            var serviceLog = Path.Combine(service, "host_2026-12-08.log");
            File.WriteAllText(portableLog, "");
            File.WriteAllText(serviceLog, "");
            var older = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
            var newer = older.AddMinutes(5);
            File.SetLastWriteTimeUtc(portableLog, portableIsNewer ? newer : older);
            File.SetLastWriteTimeUtc(serviceLog, portableIsNewer ? older : newer);

            Assert.Equal(portableIsNewer ? portableLog : serviceLog,
                HostManager.FindLatestHostLog(portable, service)?.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void DiagnosticLogUsesLatestDatedHostFileInPortableState()
    {
        if (!OperatingSystem.IsLinux())
            return;

        const string variable = "REMOTEFLASH_HOST_APPDATA";
        var previous = Environment.GetEnvironmentVariable(variable);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable(variable, root.FullName);
            using var manager = new HostManager();
            Assert.Null(manager.FindDiagnosticLog());

            var logs = Directory.CreateDirectory(Path.Combine(root.FullName, "remoteflash", "logs"));
            File.WriteAllText(Path.Combine(logs.FullName, "service_2026-12-09.log"), "");
            File.WriteAllText(Path.Combine(logs.FullName, "host_9999-99-99.log"), "");
            Assert.Null(manager.FindDiagnosticLog());

            var latest = Path.Combine(logs.FullName, "host_2026-12-08.log");
            File.WriteAllText(latest, "");
            File.WriteAllText(Path.Combine(logs.FullName, "host_2026-12-07.log"), "");
            Assert.Equal(latest, manager.FindDiagnosticLog()?.FullName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PortableEnrollmentUsesTheHostStateDirectory()
    {
        if (!OperatingSystem.IsLinux())
            return;

        const string variable = "REMOTEFLASH_HOST_APPDATA";
        var previous = Environment.GetEnvironmentVariable(variable);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable(variable, root.FullName);
            using var manager = new HostManager();
            Assert.Null(await manager.ReadHostPublicKeyAsync());
            Assert.NotNull(manager.LastError);
            Assert.Equal(HostEnrollmentStatus.None, await manager.ReadAccountStatusAsync());
            Assert.Null(manager.LastError);

            var state = Directory.CreateDirectory(HostManager.PortableStateDirectory);
            var identity = Enumerable.Range(0, 96).Select(i => (byte)i).ToArray();
            await File.WriteAllBytesAsync(Path.Combine(state.FullName, "identity.key"), identity);
            Assert.Equal(identity[..32], await manager.ReadHostPublicKeyAsync());

            const string deviceId = "123456789";
            const string refresh = "test_refresh-token";
            const long expiry = 2_000_000_000;
            var cert = new byte[138];
            cert[0] = 2;
            BinaryPrimitives.WriteInt64LittleEndian(cert.AsSpan(66), expiry);
            Assert.False(await manager.WriteAccountCertificateAsync(cert, deviceId, "bad token"));
            Assert.False(File.Exists(Path.Combine(state.FullName, "account.cert")));
            Assert.True(await manager.WriteAccountCertificateAsync(cert, deviceId, refresh));
            Assert.Equal(new HostEnrollmentStatus(deviceId, expiry, refresh), await manager.ReadAccountStatusAsync());
            Assert.True(await manager.ClearAccountCertificateAsync());
            Assert.Equal(HostEnrollmentStatus.None, await manager.ReadAccountStatusAsync());
            Assert.Null(manager.LastError);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            root.Delete(recursive: true);
        }
    }
}
