namespace Remoteflash.Master;

public sealed partial class ResourceService
{
    // Keep the same delivery -> store lock order as Sent/Acknowledge. Never
    // evict a cached receipt before the database deletion has committed.
    internal void DeleteWithDelivery(string device, Action commit)
    {
        lock (_deliveries)
        {
            commit();
            _deliveries.Remove(device);
        }
    }
}

public sealed partial class PlanService
{
    internal void ForgetDevice(string device)
    {
        _entries.Remove($"rule:device:{device}:override");
        _entries.Remove($"rule:device:{device}:bonus");
        _entries.Remove($"rule:device:{device}:override:pending");
        _entries.Remove($"rule:device:{device}:bonus:pending");
    }
}
