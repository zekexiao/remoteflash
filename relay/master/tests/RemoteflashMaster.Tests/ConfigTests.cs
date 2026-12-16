using Xunit;

namespace Remoteflash.Master.Tests;

/// <summary>
/// The master is enterprise-only: a deployment id, an account directory, one
/// database (PostgreSQL or SQLite), a forwarder secret and an admin key are
/// always required, and the legacy flags are gone.
/// </summary>
[Collection("config-environment")]
public sealed class ConfigTests
{
    private static readonly string[] EnvironmentNames =
    [
        "REMOTEFLASH_FORWARDER_SECRET",
        "REMOTEFLASH_TOKEN_SECRET",
        "REMOTEFLASH_ADMIN_KEY",
        "REMOTEFLASH_POSTGRES",
        "REMOTEFLASH_SQLITE",
        "REMOTEFLASH_OIDC_ISSUER",
        "REMOTEFLASH_OIDC_CLIENT",
        "REMOTEFLASH_OIDC_REDIRECT",
        "REMOTEFLASH_OIDC_ADMIN_ORIGIN",
        "REMOTEFLASH_OIDC_SECRET",
    ];

    /// <summary>The smallest configuration that starts an enterprise master.</summary>
    private static string[] Baseline(params string[] extra) =>
    [
        "--deployment-id", "test-deployment",
        "--account-dir", "account-dir",
        "--public-addr", "127.0.0.1:47810",
        "--admin-addr", "127.0.0.1:47811",
        "--forwarder-secret", "forwarder-secret",
        "--admin-key", "admin-key",
        .. extra
    ];

    /// <summary>Runs a parse with a known environment so the host cannot leak in.</summary>
    private static Config Parse(string[] args, params (string Name, string? Value)[] environment)
    {
        var previous = EnvironmentNames.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        foreach (string name in EnvironmentNames)
        {
            Environment.SetEnvironmentVariable(name, null);
        }
        // The database always comes from the environment; a test that wants it
        // gone passes ("REMOTEFLASH_POSTGRES", null).
        Environment.SetEnvironmentVariable("REMOTEFLASH_POSTGRES", "Host=localhost;Database=remoteflash_test");
        foreach ((string name, string? value) in environment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
        try
        {
            return Config.Parse(args);
        }
        finally
        {
            foreach ((string name, string? value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    /// <summary>Removes one or more flags and their values from a baseline.</summary>
    private static string[] Without(string[] args, params string[] flags)
    {
        var result = args.ToList();
        foreach (string flag in flags)
        {
            int index = result.IndexOf(flag);
            Assert.True(index >= 0, $"the baseline has no {flag}");
            result.RemoveRange(index, 2);
        }
        return [.. result];
    }

    private static string SecretFile(string content)
    {
        string path = Path.Combine(Path.GetTempPath(), "rf-secret-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void ComposeOidcIsOptionalAndUsesTheSameValidationAsFlags()
    {
        Assert.Empty(Parse(Baseline(), ("REMOTEFLASH_OIDC_ISSUER", "")).OidcIssuer);
        Assert.Throws<ConfigException>(() => Parse(Baseline(), ("REMOTEFLASH_OIDC_CLIENT", "missing-issuer")));
        var config = Parse(Baseline("--oidc-client", "cli-client"),
            ("REMOTEFLASH_OIDC_ISSUER", "https://id.example.org/company"),
            ("REMOTEFLASH_OIDC_CLIENT", "env-client"),
            ("REMOTEFLASH_OIDC_REDIRECT", "https://api.example.org/v1/oidc/callback"),
            ("REMOTEFLASH_OIDC_ADMIN_ORIGIN", "https://admin.example.org/"),
            ("REMOTEFLASH_OIDC_SECRET", "test-client-secret"));
        Assert.Equal("cli-client", config.OidcClient);
        Assert.Equal("https://id.example.org/company", config.OidcIssuer);
        Assert.Equal("https://api.example.org/v1/oidc/callback", config.OidcRedirect);
        Assert.Equal("https://admin.example.org", config.OidcAdminOrigin);
        Assert.Equal("test-client-secret", config.OidcSecret);
    }

    [Fact]
    public void SecretsComeFromFilesWithoutTouchingTheCommandLine()
    {
        string forwarder = SecretFile("forwarder-secret\n");
        string admin = SecretFile("admin-key\r\n");
        try
        {
            Config config = Parse([.. Without(Baseline(), "--forwarder-secret", "--admin-key"),
                "--forwarder-secret-file", forwarder, "--admin-key-file", admin]);
            Assert.Equal("forwarder-secret", config.ForwarderSecret);
            Assert.Equal("admin-key", config.AdminKey);
            // The relay token secret still defaults to the forwarder secret.
            Assert.Equal("forwarder-secret", config.TokenSecret);
        }
        finally
        {
            File.Delete(forwarder);
            File.Delete(admin);
        }
    }

    [Fact]
    public void EnvironmentSuppliesSecretsWhenNoFlagIsGiven()
    {
        Config config = Parse(Without(Baseline(), "--forwarder-secret", "--admin-key"),
            ("REMOTEFLASH_FORWARDER_SECRET", "env-forwarder"),
            ("REMOTEFLASH_ADMIN_KEY", "env-admin"),
            ("REMOTEFLASH_TOKEN_SECRET", "env-token"));
        Assert.Equal("env-forwarder", config.ForwarderSecret);
        Assert.Equal("env-admin", config.AdminKey);
        Assert.Equal("env-token", config.TokenSecret);

        // An explicit flag still wins over the environment.
        Config flagged = Parse([.. Baseline(), "--token-secret", "flag-token"],
            ("REMOTEFLASH_TOKEN_SECRET", "env-token"));
        Assert.Equal("flag-token", flagged.TokenSecret);
    }

    [Fact]
    public void AnExplicitFlagWinsOverTheEnvironmentEvenWhenEmpty()
    {
        // The environment would supply a secret, but the flag is explicit, so
        // the empty value wins and the master refuses to start without one.
        ConfigException error = Assert.Throws<ConfigException>(() =>
            Parse([.. Baseline(), "--forwarder-secret", ""],
                ("REMOTEFLASH_FORWARDER_SECRET", "env-forwarder")));
        Assert.Contains("requires --account-dir", error.Message);

        // The relay token secret is not a required input, so the empty flag is
        // visible: it replaces the environment value and falls back to the
        // forwarder secret.
        Config config = Parse([.. Baseline(), "--token-secret", ""],
            ("REMOTEFLASH_TOKEN_SECRET", "env-token"));
        Assert.Equal(config.ForwarderSecret, config.TokenSecret);
        Assert.NotEqual("env-token", config.TokenSecret);
    }

    [Fact]
    public void AFlagAndItsFileCannotBeCombined()
    {
        string path = SecretFile("from-file");
        try
        {
            ConfigException error = Assert.Throws<ConfigException>(() =>
                Parse([.. Baseline(), "--admin-key", "from-flag", "--admin-key-file", path]));
            Assert.Contains("cannot be combined", error.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UnusableSecretFilesAreRejectedAtStartup()
    {
        string empty = SecretFile("   \n");
        try
        {
            ConfigException blank = Assert.Throws<ConfigException>(() =>
                Parse([.. Without(Baseline(), "--admin-key"), "--admin-key-file", empty]));
            Assert.Contains("is empty", blank.Message);

            ConfigException missing = Assert.Throws<ConfigException>(() =>
                Parse([.. Without(Baseline(), "--admin-key"), "--admin-key-file", empty + ".missing"]));
            Assert.Contains("cannot read --admin-key-file", missing.Message);
        }
        finally
        {
            File.Delete(empty);
        }
    }

    [Fact]
    public void TrustedProxiesParseAsNetworks()
    {
        Config config = Parse([.. Baseline(), "--trusted-proxy", "10.0.0.0/8, 192.168.0.0/16"]);
        Assert.Equal(2, config.TrustedProxies.Count);
        Assert.True(config.TrustedProxies[0].Contains(System.Net.IPAddress.Parse("10.1.2.3")));
        Assert.False(config.TrustedProxies[1].Contains(System.Net.IPAddress.Parse("10.1.2.3")));
    }

    [Fact]
    public void TrustedProxiesAreEmptyByDefaultAndValidated()
    {
        Assert.Empty(Parse(Baseline()).TrustedProxies);
        // An empty value keeps the header untrusted so compose can pass it through.
        Assert.Empty(Parse([.. Baseline(), "--trusted-proxy", ""]).TrustedProxies);
        Assert.Throws<ConfigException>(() => Parse([.. Baseline(), "--trusted-proxy", "not-a-network"]));
    }

    [Theory]
    [InlineData("--mode")]
    [InlineData("--access-key")]
    [InlineData("--access-key-file")]
    [InlineData("--state-file")]
    [InlineData("--import-sqlite")]
    [InlineData("--ticket-ttl")]
    [InlineData("--account-pubkey")]
    [InlineData("--account-pubkey-file")]
    [InlineData("--db")]
    public void LegacyFlagsAreRejected(string flag)
    {
        ConfigException error = Assert.Throws<ConfigException>(() => Parse([.. Baseline(), flag, "value"]));
        Assert.Contains($"unknown flag {flag}", error.Message);
    }

    [Fact]
    public void SqliteTakesThePlaceOfPostgres()
    {
        Config config = Parse(Baseline(), ("REMOTEFLASH_POSTGRES", null), ("REMOTEFLASH_SQLITE", "state.db"));
        Assert.Equal("state.db", config.Sqlite);
        Assert.Equal("", config.Postgres);
    }

    [Fact]
    public void TwoDatabasesAreRejected()
    {
        ConfigException error = Assert.Throws<ConfigException>(() =>
            Parse(Baseline(), ("REMOTEFLASH_SQLITE", "state.db")));
        Assert.Contains("cannot be combined", error.Message);
    }

    [Fact]
    public void EveryRequiredInputIsRequired()
    {
        Assert.Contains("requires a stable --deployment-id",
            Assert.Throws<ConfigException>(() => Parse(Without(Baseline(), "--deployment-id"))).Message);
        Assert.Contains("requires --account-dir",
            Assert.Throws<ConfigException>(() => Parse(Without(Baseline(), "--account-dir"))).Message);
        Assert.Contains("requires --account-dir",
            Assert.Throws<ConfigException>(() => Parse(Without(Baseline(), "--forwarder-secret"))).Message);
        Assert.Contains("requires --account-dir",
            Assert.Throws<ConfigException>(() => Parse(Without(Baseline(), "--admin-key"))).Message);
        Assert.Contains("requires --account-dir",
            Assert.Throws<ConfigException>(() =>
                Parse(Baseline(), ("REMOTEFLASH_POSTGRES", null))).Message);
        Assert.Contains("--public-addr and --admin-addr",
            Assert.Throws<ConfigException>(() => Parse(Without(Baseline(), "--public-addr"))).Message);
        Assert.Contains("requires --admin-addr",
            Assert.Throws<ConfigException>(() => Parse([.. Baseline(), "--admin-addr", ""])).Message);
    }

    [Fact]
    public void StandbyFlagIsOptionalAndNeedsNoValue()
    {
        Assert.False(Parse(Baseline()).Standby);
        Assert.True(Parse([.. Baseline(), "--standby"]).Standby);
    }

    [Fact]
    public void ThePublicAndAdminListenersMustUseDifferentPorts()
    {
        ConfigException error = Assert.Throws<ConfigException>(() =>
            Parse([.. Baseline(), "--admin-addr", "127.0.0.1:47810"]));
        Assert.Contains("different ports", error.Message);
    }
}
