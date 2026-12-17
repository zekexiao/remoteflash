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
    [InlineData(true, false, 1, "exited 1 retrying")]
    [InlineData(true, false, 0, "exited 0 retrying")]
    [InlineData(true, false, -1073741819, "exited -1073741819 retrying")]
    [InlineData(true, false, int.MaxValue, "exited 2147483647 retrying")]
    [InlineData(true, false, null, "exited ? retrying")]
    [InlineData(false, false, 1, "stopped")]
    [InlineData(false, false, int.MaxValue, "stopped")]
    [InlineData(false, true, 1, "stopped")]
    [InlineData(true, true, 1, null)]
    public void PortableHostExitPromisesARestartOnlyWhileSharingIsStillWanted(bool wanted, bool disposed,
        int? exitCode, string? expected)
    {
        Assert.Equal(expected, HostManager.PortableExitEvent(wanted, disposed, exitCode));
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

            var lookup = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: false,
                serviceInstalled: true, portable, service);
            Assert.Equal(portableIsNewer ? DiagnosticLogLookupStatus.FoundPortable
                    : DiagnosticLogLookupStatus.FoundService,
                lookup.Status);
            Assert.Equal(portableIsNewer ? portableLog : serviceLog, lookup.File?.FullName);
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
            var missing = manager.FindDiagnosticLogLookup();
            Assert.Equal(DiagnosticLogLookupStatus.NotFound, missing.Status);
            Assert.Null(missing.File);

            var logs = Directory.CreateDirectory(Path.Combine(root.FullName, "remoteflash", "logs"));
            File.WriteAllText(Path.Combine(logs.FullName, "service_2026-12-09.log"), "");
            File.WriteAllText(Path.Combine(logs.FullName, "host_9999-99-99.log"), "");
            var invalidOnly = manager.FindDiagnosticLogLookup();
            Assert.Equal(DiagnosticLogLookupStatus.NotFound, invalidOnly.Status);
            Assert.Null(invalidOnly.File);

            var latest = Path.Combine(logs.FullName, "host_2026-12-08.log");
            File.WriteAllText(latest, "");
            File.WriteAllText(Path.Combine(logs.FullName, "host_2026-12-07.log"), "");
            var lookup = manager.FindDiagnosticLogLookup();
            Assert.Equal(DiagnosticLogLookupStatus.FoundPortable, lookup.Status);
            Assert.Equal(latest, lookup.File?.FullName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("host_2026-12-08.log", true)]
    [InlineData("host_2026-2-8.log", false)]
    [InlineData("host_2026-13-08.log", false)]
    [InlineData("host_9999-99-99.log", false)]
    [InlineData("service_2026-12-08.log", false)]
    [InlineData("host_2026-12-08.log.bak", false)]
    [InlineData("HOST_2026-12-08.log", false)]
    public void HostLogNamesAcceptOnlyDatedHostFiles(string name, bool valid) =>
        Assert.Equal(valid, DiagnosticLogFiles.IsHostLogName(name));

    [Fact]
    public void ServiceLogDirectoryListsValidDatedHostFilesNewestFirst()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var logs = Path.Combine(root.FullName, "logs");
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(logs, "host_2026-12-07.log"), "");
            File.WriteAllText(Path.Combine(logs, "host_2026-12-09.log"), "");
            File.WriteAllText(Path.Combine(logs, "host_2026-12-08.log"), "");
            File.WriteAllText(Path.Combine(logs, "service_2026-12-10.log"), "");
            File.WriteAllText(Path.Combine(logs, "host_9999-99-99.log"), "");
            File.WriteAllText(Path.Combine(logs, "host_2026-12-11.txt"), "");

            var listed = DiagnosticLogFiles.ListHostLogs(logs);
            Assert.Equal(["host_2026-12-09.log", "host_2026-12-08.log", "host_2026-12-07.log"],
                listed.Select(file => file.Name));
            Assert.Equal("host_2026-12-09.log", DiagnosticLogFiles.FindLatestHostLog(logs)?.Name);
            Assert.Empty(DiagnosticLogFiles.ListHostLogs(Path.Combine(root.FullName, "missing")));
            Assert.Null(DiagnosticLogFiles.FindLatestHostLog(Path.Combine(root.FullName, "missing")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ActiveServiceSelectsOnlyServiceLog()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var portableDirectory = Path.Combine(root.FullName, "portable");
            var serviceDirectory = Path.Combine(root.FullName, "service");
            var newerPortable = CreateLog(portableDirectory, "host_2026-12-08.log", new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
            var olderService = CreateLog(serviceDirectory, "host_2026-12-08.log", new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc));

            var lookup = HostManager.SelectDiagnosticLog(serviceActive: true, portableActive: false, serviceInstalled: true,
                portableDirectory, serviceDirectory);
            Assert.Equal(DiagnosticLogLookupStatus.FoundService, lookup.Status);
            Assert.Equal(olderService.FullName, lookup.File?.FullName);

            var noServiceLog = HostManager.SelectDiagnosticLog(serviceActive: true, portableActive: false,
                serviceInstalled: false, portableDirectory, Path.Combine(root.FullName, "missing-service"));
            Assert.Equal(DiagnosticLogLookupStatus.NotFound, noServiceLog.Status);
            Assert.Null(noServiceLog.File);
            Assert.True(File.Exists(newerPortable.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ActiveServiceAccessDenialRequestsServiceElevation()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var portableDirectory = Path.Combine(root.FullName, "portable");
            CreateLog(portableDirectory, "host_2026-12-08.log", new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
            var serviceDirectory = Path.Combine(root.FullName, "service");

            var lookup = HostManager.SelectDiagnosticLog(serviceActive: true, portableActive: false, serviceInstalled: true,
                portableDirectory, serviceDirectory, directory =>
                    directory == serviceDirectory ? throw new UnauthorizedAccessException() : new FileInfo(Path.Combine(directory, "host_2026-12-08.log")));
            Assert.Equal(DiagnosticLogLookupStatus.ServiceAccessDenied, lookup.Status);
            Assert.Null(lookup.File);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ActivePortableSelectsOnlyPortableLog()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var portableDirectory = Path.Combine(root.FullName, "portable");
            var serviceDirectory = Path.Combine(root.FullName, "service");
            var portable = CreateLog(portableDirectory, "host_2026-12-08.log", new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc));
            CreateLog(serviceDirectory, "host_2026-12-08.log", new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));

            var lookup = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: true, serviceInstalled: true,
                portableDirectory, serviceDirectory);
            Assert.Equal(DiagnosticLogLookupStatus.FoundPortable, lookup.Status);
            Assert.Equal(portable.FullName, lookup.File?.FullName);

            var missingPortable = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: true,
                serviceInstalled: true, Path.Combine(root.FullName, "missing-portable"), serviceDirectory);
            Assert.Equal(DiagnosticLogLookupStatus.NotFound, missingPortable.Status);
            Assert.Null(missingPortable.File);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IdleInstalledServiceStillChoosesNewestLogAcrossModes(bool serviceIsNewer)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var portableDirectory = Path.Combine(root.FullName, "portable");
            var serviceDirectory = Path.Combine(root.FullName, "service");
            var older = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
            var newer = older.AddMinutes(5);
            var portable = CreateLog(portableDirectory, "host_2026-12-08.log", serviceIsNewer ? older : newer);
            var service = CreateLog(serviceDirectory, "host_2026-12-08.log", serviceIsNewer ? newer : older);

            var lookup = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: false,
                serviceInstalled: true, portableDirectory, serviceDirectory);
            Assert.Equal(serviceIsNewer ? DiagnosticLogLookupStatus.FoundService : DiagnosticLogLookupStatus.FoundPortable,
                lookup.Status);
            Assert.Equal(serviceIsNewer ? service.FullName : portable.FullName, lookup.File?.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void IdleInstalledServiceKeepsReadablePortableFallbackWhenServiceDenied()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var portableDirectory = Path.Combine(root.FullName, "portable");
            var serviceDirectory = Path.Combine(root.FullName, "service");
            var portable = CreateLog(portableDirectory, "host_2026-12-08.log", new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc));
            var serviceLookedUp = false;

            var lookup = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: false, serviceInstalled: true,
                portableDirectory, serviceDirectory, directory =>
                {
                    if (directory != serviceDirectory)
                        return DiagnosticLogFiles.FindLatestHostLog(directory);
                    serviceLookedUp = true;
                    throw new UnauthorizedAccessException();
                });
            Assert.True(serviceLookedUp);
            Assert.Equal(DiagnosticLogLookupStatus.FoundPortable, lookup.Status);
            Assert.Equal(portable.FullName, lookup.File?.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void IdleInstalledServiceRequestsElevationOnlyWithoutPortableLog()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var portableDirectory = Path.Combine(root.FullName, "empty-portable");
            var serviceDirectory = Path.Combine(root.FullName, "service");

            var denied = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: false, serviceInstalled: true,
                portableDirectory, serviceDirectory, directory =>
                    directory == serviceDirectory
                        ? throw new UnauthorizedAccessException()
                        : DiagnosticLogFiles.FindLatestHostLog(directory));
            Assert.Equal(DiagnosticLogLookupStatus.ServiceAccessDenied, denied.Status);
            Assert.Null(denied.File);

            var missing = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: false, serviceInstalled: true,
                portableDirectory, Path.Combine(root.FullName, "missing-service"));
            Assert.Equal(DiagnosticLogLookupStatus.NotFound, missing.Status);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void UnreadablePortableDirectoryNeverRequestsServiceElevation()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var portableDirectory = Path.Combine(root.FullName, "portable");
            var serviceDirectory = Path.Combine(root.FullName, "service");
            CreateLog(serviceDirectory, "host_2026-12-08.log", new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc));
            var serviceCalled = false;

            var lookup = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: false, serviceInstalled: true,
                portableDirectory, serviceDirectory, directory =>
                {
                    if (directory == portableDirectory)
                        throw new UnauthorizedAccessException();
                    serviceCalled = true;
                    return DiagnosticLogFiles.FindLatestHostLog(directory);
                });
            Assert.Equal(DiagnosticLogLookupStatus.PortableAccessDenied, lookup.Status);
            Assert.Null(lookup.File);
            Assert.False(serviceCalled);

            var portableActive = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: true,
                serviceInstalled: true, portableDirectory, serviceDirectory, directory =>
                    directory == portableDirectory ? throw new UnauthorizedAccessException() : null);
            Assert.Equal(DiagnosticLogLookupStatus.PortableAccessDenied, portableActive.Status);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void IdleWithoutInstalledServiceUsesPortableDirectoryOnly()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var portableDirectory = Path.Combine(root.FullName, "portable");
            var serviceDirectory = Path.Combine(root.FullName, "service");
            var portable = CreateLog(portableDirectory, "host_2026-12-08.log", new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc));
            var serviceCalled = false;

            var lookup = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: false, serviceInstalled: false,
                portableDirectory, serviceDirectory, directory =>
                {
                    if (directory == serviceDirectory)
                    {
                        serviceCalled = true;
                        return null;
                    }
                    return DiagnosticLogFiles.FindLatestHostLog(directory);
                });
            Assert.Equal(DiagnosticLogLookupStatus.FoundPortable, lookup.Status);
            Assert.Equal(portable.FullName, lookup.File?.FullName);
            Assert.False(serviceCalled);

            var missing = HostManager.SelectDiagnosticLog(serviceActive: false, portableActive: false, serviceInstalled: false,
                Path.Combine(root.FullName, "missing"), serviceDirectory);
            Assert.Equal(DiagnosticLogLookupStatus.NotFound, missing.Status);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static FileInfo CreateLog(string directory, string name, DateTime writeUtc)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "");
        File.SetLastWriteTimeUtc(path, writeUtc);
        return new FileInfo(path);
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
