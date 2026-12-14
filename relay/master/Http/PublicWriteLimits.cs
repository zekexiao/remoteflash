using System.Net;
using Microsoft.AspNetCore.Http;

namespace Remoteflash.Master.Http;

/// <summary>One fixed-window limit for a public write endpoint.</summary>
internal readonly record struct PublicWriteLimit(int Max, TimeSpan Window);

/// <summary>
/// Per-address limits for the endpoints an unauthenticated caller can reach
/// and that cost password hashing, account writes or audit rows. Read-only
/// endpoints, and endpoints that already need a high-entropy credential, are
/// limited loosely or not at all: a fleet behind one NAT polls its policy every
/// minute and must not lock itself out. The table is observable behaviour
/// (relay/master/README.md), so the endpoint names and numbers are fixed.
/// </summary>
internal sealed class PublicWriteLimits
{
    private static readonly IReadOnlyDictionary<string, PublicWriteLimit> DefaultLimits =
        new Dictionary<string, PublicWriteLimit>(StringComparer.Ordinal)
        {
            ["/v1/signin"] = new(120, TimeSpan.FromMinutes(1)),
            ["/v1/oidc/callback"] = new(120, TimeSpan.FromMinutes(1)),
            ["/v1/signin/start"] = new(120, TimeSpan.FromMinutes(1)),
            ["/v1/signin/poll"] = new(120, TimeSpan.FromMinutes(1)),
            ["/v1/join"] = new(120, TimeSpan.FromMinutes(1)),
            ["/v1/join/claim"] = new(60, TimeSpan.FromMinutes(1)),
            ["/v1/devices/refresh"] = new(600, TimeSpan.FromMinutes(1)),
            ["/v1/device/policy"] = new(600, TimeSpan.FromMinutes(1)),
        };

    private readonly IReadOnlyDictionary<string, PublicWriteLimit> _limits;

    public PublicWriteLimits(IReadOnlyList<IPNetwork> trustedProxies,
        IReadOnlyDictionary<string, PublicWriteLimit>? limits = null)
    {
        TrustedProxies = trustedProxies;
        _limits = limits ?? DefaultLimits;
    }

    /// <summary>Proxies whose X-Forwarded-For names the throttling bucket.</summary>
    public IReadOnlyList<IPNetwork> TrustedProxies { get; }

    public bool TryGet(string path, out PublicWriteLimit limit) => _limits.TryGetValue(path, out limit);
}
