namespace RemoteFlash.Native;

// One host display from a monitor listing. Flags: bit0 primary, bit1 current.
public sealed record RemoteMonitorEntry(
    int Index, int Flags, int Width, int Height, int Left, int Top, int Right, int Bottom, string Name)
{
    public bool Primary => (Flags & 1) != 0;
    public bool Current => (Flags & 2) != 0;
}

// A finished monitor listing. Status: 0 ok, 1 denied, 2 busy, 3 failed.
public sealed record RemoteMonitorListing(uint RequestId, int Status, IReadOnlyList<RemoteMonitorEntry> Monitors);
