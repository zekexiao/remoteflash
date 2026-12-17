// Forwarder selection for a lookup. Only the single master schedules: it sees
// every forwarder's heartbeat, reported load and drain state.


namespace Remoteflash.Master;

public readonly record struct ForwarderCandidate(string Key, string Region, int Load);

public static class ForwarderScheduler
{
    /// <summary>
    /// Picks among healthy, non-draining candidates: most region matches with
    /// the host and the client first, then the lowest load, round-robin among
    /// ties so equal nodes share new pairings. Returns -1 when there is none.
    /// </summary>
    public static int Pick(IReadOnlyList<ForwarderCandidate> candidates, string hostRegion, string clientRegion,
        ref int next)
    {
        List<int> best = [];
        int bestScore = -1, bestLoad = int.MaxValue;
        for (int i = 0; i < candidates.Count; i++)
        {
            ForwarderCandidate candidate = candidates[i];
            int score = Matches(candidate.Region, hostRegion) + Matches(candidate.Region, clientRegion);
            if (score > bestScore || (score == bestScore && candidate.Load < bestLoad))
            {
                best.Clear();
                bestScore = score;
                bestLoad = candidate.Load;
            }
            if (score == bestScore && candidate.Load == bestLoad)
            {
                best.Add(i);
            }
        }
        if (best.Count == 0)
        {
            return -1;
        }
        best.Sort((a, b) => StringComparer.Ordinal.Compare(candidates[a].Key, candidates[b].Key));
        int pick = best[(int)((uint)next % (uint)best.Count)];
        next++;
        return pick;
    }

    private static int Matches(string forwarderRegion, string peerRegion) =>
        peerRegion.Length > 0 && string.Equals(forwarderRegion, peerRegion, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
}

/// <summary>Maps peer addresses to regions from <c>--regions name=cidr,...</c>.</summary>
public sealed class RegionMap
{
    public static readonly RegionMap Empty = new([]);

    private readonly List<(IPNetwork Network, string Name)> _entries;

    private RegionMap(List<(IPNetwork Network, string Name)> entries)
    {
        _entries = entries;
    }

    public int Count => _entries.Count;

    public static RegionMap Parse(string spec)
    {
        List<(IPNetwork, string)> entries = [];
        foreach (string item in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int equals = item.IndexOf('=');
            string name = equals > 0 ? item[..equals].Trim() : "";
            if (name.Length == 0 || !Protocol.ValidRegion(name) ||
                !IPNetwork.TryParse(item[(equals + 1)..].Trim(), out IPNetwork network))
            {
                throw new ConfigException($"--regions entry \"{item}\" must be NAME=CIDR");
            }
            entries.Add((network, name));
        }
        // Longest prefix wins, so a branch subnet can override its campus range.
        entries.Sort((a, b) => b.Item1.PrefixLength.CompareTo(a.Item1.PrefixLength));
        return new RegionMap(entries);
    }

    public string Resolve(IPAddress? address)
    {
        if (address is null || _entries.Count == 0)
        {
            return "";
        }
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        foreach (var (network, name) in _entries)
        {
            if (network.Contains(address))
            {
                return name;
            }
        }
        return "";
    }
}
