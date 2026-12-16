using System.Runtime.InteropServices;

namespace Remoteflash.Master;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Config config;
        try
        {
            config = Config.Parse(args);
        }
        catch (HelpRequested)
        {
            Console.WriteLine(Usage.Text);
            return 0;
        }
        catch (ConfigException error)
        {
            Console.Error.WriteLine("remoteflash_master: " + error.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Usage.Text);
            return 2;
        }

        try
        {
            Log.Configure(config.LogLevel, config.LogFormat);
        }
        catch (ConfigException error)
        {
            Console.Error.WriteLine("remoteflash_master: " + error.Message);
            return 2;
        }

        Store? store = null;
        try
        {
            store = config.Postgres.Length > 0
                ? Store.OpenPostgres(config.Postgres, config.DeploymentId, waitForLeadership: config.Standby)
                : Store.OpenSqlite(config.Sqlite, config.DeploymentId, waitForLeadership: config.Standby);
            var organizations = new EnterpriseDirectory(store);

            // The account signing key lives in --account-dir; the relay data
            // plane verifies device certificates and session grants with the
            // public half, so it is filled in here instead of on the command line.
            var account = new AccountService(config.AccountDir, store, config.OidcIssuer, config.OidcClient);
            Log.Info("loaded account plans", ("default", account.Plans.DefaultId), ("schema", Store.SchemaVersion));
            config.AccountPublicKey = account.PublicKey;
            Console.WriteLine(
                $"account control plane enabled (public key {Convert.ToBase64String(account.PublicKey)})");

            var master = new Master(config)
            {
                Store = store, Account = account,
                Organizations = organizations,
            };
            master.Audit.UseStore(store);
            master.LoadBindings();
            master.LoadForwarderDrains();

            if (config.ForgetId.Length > 0)
            {
                if (!Protocol.ValidId(config.ForgetId))
                {
                    throw new InvalidOperationException($"invalid device id \"{config.ForgetId}\"");
                }
                // The relay binding and the account device are separate
                // registries; forget-id clears both so a deleted device cannot
                // keep a plan slot or resolve through a stale binding.
                bool forgotBinding = master.ForgetId(config.ForgetId);
                bool forgotDevice = account.TryDeleteDevice(config.ForgetId);
                if (!forgotBinding && !forgotDevice)
                {
                    throw new InvalidOperationException($"id {config.ForgetId} is not bound");
                }
                Console.WriteLine($"forgot device id {config.ForgetId}");
                return 0;
            }

            if (config.TokenSecret.Length > 0)
            {
                Console.WriteLine("relay tokens are HMAC-protected");
            }

            using var shutdown = new CancellationTokenSource();
            using var oidc = config.OidcIssuer.Length == 0 ? null : new OidcLogin(config);
            var password = new PasswordSignIn();
            var admin = new AdminServer(master, oidc: oidc, password: password);
            var customer = new AdminServer(master, publicListener: true, oidc: oidc, password: password);
            try
            {
                await admin.StartAsync(shutdown.Token).ConfigureAwait(false);
                await customer.StartAsync(shutdown.Token).ConfigureAwait(false);
                await master.StartAsync(shutdown.Token).ConfigureAwait(false);
                if (config.AdminAddr.Length > 0)
                {
                    Console.WriteLine($"admin console: http://{config.AdminAddr}/");
                }
                await WaitForShutdownAsync(shutdown).ConfigureAwait(false);
                Log.Info("shutting down");
            }
            finally
            {
                await customer.StopAsync().ConfigureAwait(false);
                await admin.StopAsync().ConfigureAwait(false);
                await master.StopAsync().ConfigureAwait(false);
            }
            return 0;
        }
        catch (Exception error)
        {
            Log.Error("fatal", ("error", error.Message));
            return 1;
        }
        finally
        {
            store?.Dispose();
        }
    }

    private static async Task WaitForShutdownAsync(CancellationTokenSource shutdown)
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsoleCancelEventHandler handler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
            stop.TrySetResult();
        };
        Console.CancelKeyPress += handler;
        using PosixSignalRegistration sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
        {
            context.Cancel = true;
            shutdown.Cancel();
            stop.TrySetResult();
        });
        using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            shutdown.Cancel();
            stop.TrySetResult();
        });
        try
        {
            await stop.Task.ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }
}
