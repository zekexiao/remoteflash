using System.Threading.Channels;
using Microsoft.Extensions.Hosting;

namespace Remoteflash.Master;

// The listener owns the workers. No HTTP context, request cancellation token
// or plaintext OTP is retained in the backlog.
internal sealed class VerificationDeliveryQueue(AccountAuth auth, PasswordSignIn signin,
    Func<DeliverySettings, bool, string, string, CancellationToken, Task>? sender = null,
    int capacity = 64, int workers = 2) : BackgroundService
{
    private sealed record Request(string State, string Action, string Address, string Invite,
        AuthSettings Policy, long Revision, DateTimeOffset Expires);

    private readonly Channel<Request> _queue = Channel.CreateBounded<Request>(capacity);

    internal void Enqueue(string state, string action, string address, string invite, string remote)
    {
        auth.Codes.Limit(address, remote);
        // Never wait for capacity or expose queue occupancy to an anonymous caller.
        _queue.Writer.TryWrite(new Request(state, action, address, invite, auth.Settings,
            auth.Codes.Revision, DateTimeOffset.UtcNow.AddMinutes(1)));
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, workers).Select(_ => RunAsync(stoppingToken)));

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        while (_queue.Reader.TryRead(out _)) { }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        await foreach (var job in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (ct.IsCancellationRequested) return;
            string? code = null;
            try
            {
                lock (auth.Gate)
                {
                    if (!ReferenceEquals(job.Policy, auth.Settings) || job.Expires <= DateTimeOffset.UtcNow ||
                        !signin.Pending(job.State)) continue;
                    string? id = auth.CheckDestination(job.Action, job.Address, job.Invite);
                    if (id == null || auth.Codes.RevokedSince(id, job.Revision) || !signin.Pending(job.State) ||
                        job.Expires <= DateTimeOffset.UtcNow || ct.IsCancellationRequested) continue;
                    code = auth.Codes.Issue(job.State, job.Action, job.Address, id);
                }
                var send = sender ?? AuthDelivery.SendAsync;
                await send(job.Policy.Delivery, !job.Address.Contains('@'), job.Address, code, ct).ConfigureAwait(false);
            }
            catch (AccountException) when (code == null)
            {
                // Ineligible destination, invalid invitation or internal delivery quota.
            }
            catch (Exception)
            {
                if (code != null) auth.Codes.Discard(job.State, job.Action, job.Address, code);
                if (!ct.IsCancellationRequested) Log.Error("Verification delivery failed");
            }
        }
    }
}
