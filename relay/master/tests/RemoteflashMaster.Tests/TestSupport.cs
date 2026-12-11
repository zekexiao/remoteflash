using Npgsql;
using Xunit;

namespace Remoteflash.Master.Tests;

/// <summary>
/// A fact that needs the PostgreSQL server named by REMOTEFLASH_TEST_POSTGRES.
/// Without it the test is skipped instead of failed, so a checkout without a
/// database still builds and runs.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("REMOTEFLASH_TEST_POSTGRES")))
        {
            Skip = "REMOTEFLASH_TEST_POSTGRES is not configured";
        }
    }
}

/// <summary>
/// Throwaway schemas in the test database. The master keeps its state in
/// PostgreSQL only, so every test that needs state asks for a schema of its
/// own and drops it afterwards.
/// </summary>
public static class Postgres
{
    /// <summary>
    /// Runs <paramref name="body"/> against a fresh schema. The schema is
    /// dropped afterwards, so every test starts from an empty database.
    /// </summary>
    public static void WithSchema(Action<NpgsqlConnectionStringBuilder> body)
    {
        string connectionString = Environment.GetEnvironmentVariable("REMOTEFLASH_TEST_POSTGRES")!;
        string schema = "rf_test_" + Guid.NewGuid().ToString("N");
        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE SCHEMA {schema}";
        command.ExecuteNonQuery();
        try
        {
            var options = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema };
            body(options);
        }
        finally
        {
            command.CommandText = $"DROP SCHEMA {schema} CASCADE";
            command.ExecuteNonQuery();
        }
    }
}

/// <summary>
/// A temporary directory for the account signing key. The master keeps the
/// ed25519 seed of the account control plane in --account-dir.
/// </summary>
public sealed class TempDirectory : IDisposable
{
    public string Root { get; }

    public TempDirectory()
    {
        Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "rf-dotnet-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// ConfigTests changes the process environment, so it must not run beside
/// another test that reads it.
/// </summary>
[CollectionDefinition("config-environment", DisableParallelization = true)]
public sealed class ConfigEnvironmentCollection
{
}
