using System.Text.Json;
using RemoteFlash.App.Services;
using RemoteFlash.Native;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class ControlSettingsTests
{
    [Fact]
    public void DeviceLayoutGroupsAndDefaultWatchRoundTrip()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "control.json");
            File.WriteAllText(path, "{}");
            var settings = ControlSettings.Load(path);
            Assert.False(settings.DefaultWatch);
            Assert.True(settings.DeviceCards);
            Assert.Empty(settings.DeviceGroups);
            Assert.Empty(settings.CollapsedDeviceGroups);

            settings.DefaultWatch = true;
            settings.DeviceCards = false;
            settings.DeviceGroups = ["Office", "家庭"];
            settings.CollapsedDeviceGroups = ["家庭"];
            settings.Devices = [new ManagedDevice { Id = "123456789", Name = "Home PC", Group = "家庭" }];
            settings.Save(path);

            var loaded = ControlSettings.Load(path);
            Assert.True(loaded.DefaultWatch);
            Assert.False(loaded.DeviceCards);
            Assert.Equal(settings.DeviceGroups, loaded.DeviceGroups);
            Assert.Equal(settings.CollapsedDeviceGroups, loaded.CollapsedDeviceGroups);
            Assert.Equal("家庭", Assert.Single(loaded.Devices).Group);

            loaded.DefaultWatch = false;
            loaded.DeviceCards = true;
            loaded.CollapsedDeviceGroups.Clear();
            loaded.Save(path);
            loaded = ControlSettings.Load(path);
            Assert.False(loaded.DefaultWatch);
            Assert.True(loaded.DeviceCards);
            Assert.Empty(loaded.CollapsedDeviceGroups);
            Assert.Equal(settings.DeviceGroups, loaded.DeviceGroups);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ClipboardDefaultsToOnAndPersistsPerTargetOverride()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "control.json");
            File.WriteAllText(path, """{"HostSessionOptions":{"123456789":{"ShowRemoteCursor":true}}}""");
            var remembered = ConnectionTarget.ForDeviceId("123456789");
            var newTarget = ConnectionTarget.ForAddress("host.test", 47800);
            var settings = ControlSettings.Load(path);
            Assert.True(settings.SyncClipboard);
            Assert.True(settings.GetSessionOptions(remembered).SyncClipboard);
            Assert.True(settings.GetSessionOptions(newTarget).SyncClipboard);

            settings.SyncClipboard = false;
            settings.Save(path);
            settings = ControlSettings.Load(path);
            Assert.False(settings.GetSessionOptions(newTarget).SyncClipboard);
            Assert.True(settings.GetSessionOptions(remembered).SyncClipboard);

            settings.RememberSessionOptions(remembered, settings.GetSessionOptions(remembered) with { SyncClipboard = false });
            settings.SyncClipboard = true;
            settings.Save(path);
            settings = ControlSettings.Load(path);
            Assert.True(settings.GetSessionOptions(newTarget).SyncClipboard);
            Assert.False(settings.GetSessionOptions(remembered).SyncClipboard);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void AnOlderFileLoadsAndSavesInTheSameFormat()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "control.json");
            File.WriteAllText(path, """
                {
                  "fps": 60,
                  "Language": 1,
                  "UseUpdateProxy": false,
                  "CONNECTPORT": "47801",
                  "Devices": [{"id": "123456789", "name": "Office"}],
                  "PasswordBlobs": null,
                  "Recents": null,
                  "Codec": null,
                  "SomeOldSetting": 42
                }
                """);

            var settings = ControlSettings.Load(path);
            Assert.Equal(60, settings.Fps);
            Assert.Equal(AppLanguage.SimplifiedChinese, settings.Language);
            Assert.False(settings.UseUpdateProxy);
            Assert.True(settings.AutomaticUpdateChecks);
            Assert.False(settings.ShowRemoteCursor);
            Assert.Equal("47801", settings.ConnectPort);
            Assert.Equal("Office", Assert.Single(settings.Devices).Name);
            Assert.Empty(settings.PasswordBlobs);
            Assert.Empty(settings.Recents);
            Assert.Empty(settings.HostSessionOptions);
            Assert.Null(settings.Codec);

            settings.Save(path);
            using var saved = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(60, saved.RootElement.GetProperty("Fps").GetInt32());
            Assert.Equal(1, saved.RootElement.GetProperty("Language").GetInt32());
            Assert.False(saved.RootElement.TryGetProperty("Codec", out _));
            Assert.False(saved.RootElement.TryGetProperty("SomeOldSetting", out _));
            Assert.False(saved.RootElement.GetProperty("Devices")[0].TryGetProperty("Key", out _));
            Assert.False(File.Exists(path + ".tmp"));

            var loaded = ControlSettings.Load(path);
            Assert.Equal("hevc", loaded.Codec);
            Assert.Equal(settings.ConnectPort, loaded.ConnectPort);
            Assert.Equal(settings.Devices[0].Key, Assert.Single(loaded.Devices).Key);

            File.WriteAllText(path, """{"Fps":"wrong type"}""");
            Assert.Equal(144, ControlSettings.Load(path).Fps);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SessionOptionsRememberEachTargetWithoutChangingDefaults()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "control.json");
            File.WriteAllText(path, """
                {
                  "DefaultQuality": 5,
                  "CustomBitrateMbps": 20,
                  "CustomFps": 120,
                  "CustomCodec": 1,
                  "CustomChroma": 0,
                  "ShowSessionHud": false,
                  "ShowRemoteCursor": true
                }
                """);
            var settings = ControlSettings.Load(path);
            var device = ConnectionTarget.ForDeviceId("123456789");
            var address = ConnectionTarget.ForAddress("Host.test", 47800);
            var otherPort = ConnectionTarget.ForAddress("host.test", 47801);
            var originalDefaults = new SessionOptions(5, 20, 120, 1, 0, false, true);
            Assert.Equal(originalDefaults, settings.GetSessionOptions(device));
            Assert.Equal(originalDefaults, settings.GetSessionOptions(address));

            Assert.True(settings.RememberSessionOptions(device, originalDefaults));
            var edited = new SessionOptions(4, 12, 60, 0, 2, true, false) with { ActualSize = true };
            Assert.True(settings.RememberSessionOptions(address, edited));
            Assert.False(settings.RememberSessionOptions(address, edited));
            Assert.Equal(originalDefaults, settings.GetSessionOptions(otherPort));
            Assert.True(settings.ShowRemoteCursor);
            settings.DefaultQuality = 1;
            settings.ShowSessionHud = true;
            settings.ShowRemoteCursor = false;
            settings.Save(path);

            var loaded = ControlSettings.Load(path);
            Assert.Equal(originalDefaults, loaded.GetSessionOptions(device));
            Assert.Equal(edited, loaded.GetSessionOptions(ConnectionTarget.ForAddress("host.test", 47800)));
            Assert.Equal(originalDefaults with { Quality = 1, ShowHud = true, ShowRemoteCursor = false },
                loaded.GetSessionOptions(otherPort));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void RemoteCursorDefaultsOffAndPersistsBothChoices()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "control.json");
            var settings = ControlSettings.Load(path);
            Assert.False(settings.ShowRemoteCursor);

            settings.ShowRemoteCursor = true;
            settings.Save(path);
            settings = ControlSettings.Load(path);
            Assert.True(settings.ShowRemoteCursor);

            settings.ShowRemoteCursor = false;
            settings.Save(path);
            Assert.False(ControlSettings.Load(path).ShowRemoteCursor);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void AProfileSavedWithTheRemovedLegacyModeBecomesADirectConnection()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "control.json");
            // Mode 0 named the deployment that was removed; the native layer
            // rejects it, so it must not survive a reload.
            File.WriteAllText(path, """{"ServerProfile":{"Mode":0,"Address":"relay.example:47810","AccountOrigin":""}}""");

            var settings = ControlSettings.Load(path);
            Assert.Equal(ServerMode.DirectIp, settings.EffectiveServer.Mode);
            Assert.Equal("relay.example:47810", settings.EffectiveServer.Address);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
