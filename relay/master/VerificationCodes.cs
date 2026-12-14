using System.Security.Cryptography;
using System.Text;

namespace Remoteflash.Master;

internal sealed class VerificationCodes(TimeProvider? clock = null)
{
    private sealed record Ticket(byte[] Digest, DateTimeOffset Expires, string Id)
    {
        internal int Remaining = 5;
    }
    private readonly Dictionary<(string State, string Action, string Address), Ticket> _tickets = new();
    private readonly RequestLimiter _limits = new();
    private readonly Dictionary<string, long> _revoked = new(StringComparer.Ordinal);
    private long _revision;
    internal long Revision => Interlocked.Read(ref _revision);

    internal bool RevokedSince(string id, long revision)
    {
        lock (_tickets) return _revoked.GetValueOrDefault(id) > revision;
    }
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();
    private static byte[] Hash(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));

    internal void Limit(string address, string remote)
    {
        if (address.Length > 254 || _limits.Take("ip:" + remote, 10, TimeSpan.FromMinutes(10), Now) > TimeSpan.Zero ||
            _limits.Take("to:" + address, 1, TimeSpan.FromMinutes(1), Now) > TimeSpan.Zero ||
            _limits.Take("hour:" + address, 6, TimeSpan.FromHours(1), Now) > TimeSpan.Zero)
            throw new AccountException(429, "rate_limited", "Please wait before requesting another code");
    }

    internal string Issue(string state, string action, string address, string id)
    {
        if (_limits.Take("global", 100, TimeSpan.FromMinutes(1), Now) > TimeSpan.Zero)
            throw new AccountException(429, "rate_limited", "Please wait before requesting another code");
        string code = RandomNumberGenerator.GetInt32(1000000).ToString("D6");
        lock (_tickets)
        {
            foreach (var (key, ticket) in _tickets.ToArray())
                if (ticket.Expires <= Now) _tickets.Remove(key);
            _tickets[(state, action, address)] = new Ticket(Hash(code), Now.AddMinutes(3), id);
        }
        return code;
    }

    internal void Discard(string state, string action, string address, string code)
    {
        lock (_tickets)
            if (_tickets.TryGetValue((state, action, address), out var ticket) && CryptographicOperations.FixedTimeEquals(ticket.Digest, Hash(code)))
                _tickets.Remove((state, action, address));
    }

    internal string Consume(string state, string action, string address, string code, bool checkOnly = false)
    {
        lock (_tickets)
        {
            var key = (state, action, address);
            if (!_tickets.TryGetValue(key, out var ticket)) throw AccountAuth.Invalid();
            bool ok = ticket.Expires > Now && CryptographicOperations.FixedTimeEquals(ticket.Digest, Hash(code));
            if (ok ? !checkOnly : --ticket.Remaining == 0 || ticket.Expires <= Now) _tickets.Remove(key);
            return ok ? ticket.Id : throw AccountAuth.Invalid();
        }
    }

    internal void Revoke(string id)
    {
        lock (_tickets)
        {
            _revoked[id] = Interlocked.Increment(ref _revision);
            foreach (var (key, ticket) in _tickets.ToArray())
                if (ticket.Id == id) _tickets.Remove(key);
        }
    }

    internal void Clear() { lock (_tickets) _tickets.Clear(); }
}
