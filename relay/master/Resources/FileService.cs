using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Remoteflash.Master;

/// <summary>
/// Account-wide file transfer meter and quota. A batch is one file transfer
/// on one host:
///   0 Open      reserve the declared size against the owner's account quota
///   1 Active    progress reports consume the reservation idempotently
///   2 Completed final size equals declared, remaining reservation released
///   3 Cancelled cancelled by the user/session, remaining reservation released
///   4 Failed    transfer failed, remaining reservation released
/// The batch id is 16 random bytes chosen by the host; a duplicate report with
/// the same or lower cumulative byte count never charges twice.
/// </summary>
public sealed partial class ResourceService
{
    public const int FileBatchOpen = 0;
    public const int FileBatchActive = 1;
    public const int FileBatchCompleted = 2;
    public const int FileBatchCancelled = 3;
    public const int FileBatchFailed = 4;

    public sealed record FileBatchResult(bool Accepted, string Reason, int State, long Bytes, long Declared);

    private static long RemainingFile(JsonObject policy, string actor, string org, long now,
        IEnumerable<Usage> rows, JsonObject pool)
    {
        long remaining = long.MaxValue;
        foreach (var limits in new[] { policy["limits"]!.AsObject(), pool })
        foreach (var (prefix, key) in new[] { ("daily", "dailyFileBytes"), ("monthly", "monthlyFileBytes") })
        {
            if (limits[key] is null) continue;
            long start = prefix == "daily" ? Day(now) : Period(now, 1);
            long used = rows.Where(r => r.day >= start && r.day <= Day(now) &&
                    (ReferenceEquals(limits, pool) ? r.org == org : r.actor == actor))
                .Sum(r => r.file_bytes + r.file_reserved);
            remaining = Math.Min(remaining, Math.Max(0, Limit(limits, key) - used));
        }
        return remaining;
    }

    internal FileBatchResult RecordFileBatch(string device, string batchId, int direction, int state,
        long declared, long bytes)
    {
        lock (Gate)
        {
            long now = RelayNow();
            long day = Day(now);
            return _account.Store.EnterpriseTransaction(db =>
            {
                DeviceRow? deviceRow = db.Devices.AsNoTracking().SingleOrDefault(d => d.DeviceId == device);
                if (deviceRow is null)
                    return new FileBatchResult(false, "unknown_device", state, bytes, declared);
                UserRow? owner = db.Users.AsNoTracking().SingleOrDefault(u => u.Id == deviceRow.UserId);
                if (owner is null || owner.Status != "active")
                    return new FileBatchResult(false, "disabled_owner", state, bytes, declared);
                string? org = EnterpriseDirectory.OrganizationFor(db, owner.Id)?.Id;
                if (org is null)
                    return new FileBatchResult(false, "forbidden", state, bytes, declared);
                FileBatchRow? existing = db.FileBatches.SingleOrDefault(b => b.Id == batchId);
                if (existing is not null)
                {
                    if (existing.Device != device || existing.Direction != direction)
                        return new FileBatchResult(false, "batch_conflict", existing.State, existing.Bytes, existing.Declared);
                    string openedPlan = _account.Plans.Resolve(existing.Owner, device, existing.Org)["planId"]?.ToString() ?? "";
                    return ApplyFileBatch(db, existing, state, bytes, now, openedPlan);
                }
                if (state != FileBatchOpen)
                    return new FileBatchResult(false, "batch_not_open", state, bytes, declared);
                if (batchId.Length != 32 || !batchId.All(char.IsAsciiHexDigitLower))
                    return new FileBatchResult(false, "bad_batch", state, bytes, declared);
                if (direction is not (0 or 1) || declared < 0 ||
                    (bytes != 0 && bytes > declared))
                    return new FileBatchResult(false, "bad_batch", state, bytes, declared);
                var policy = _account.Plans.Resolve(owner.Id, device, org);
                var limits = policy["limits"]!.AsObject();
                if (declared > Limit(limits, "maxFileBytes") || declared > Limit(limits, "maxBatchBytes"))
                    return new FileBatchResult(false, "maxFileBytes", state, bytes, declared);
                var rows = Read(db, owner.Id, org, now);
                long remaining = RemainingFile(policy, owner.Id, org, now, rows, _account.Plans.OrganizationPool(org));
                if (declared > remaining)
                    return new FileBatchResult(false, "dailyFileBytes", state, bytes, declared);
                string planId = policy["planId"]?.ToString() ?? "";
                Add(db, owner.Id, org, day, 0, 0, 0, planId, 0, declared);
                var row = new FileBatchRow
                {
                    Id = batchId,
                    Device = device,
                    Owner = owner.Id,
                    Org = org,
                    Direction = direction,
                    State = FileBatchOpen,
                    Declared = declared,
                    Bytes = 0,
                    Opened = now,
                    Updated = now,
                };
                db.FileBatches.Add(row);
                db.SaveChanges();
                return new FileBatchResult(true, "open", row.State, row.Bytes, row.Declared);
            });
        }
    }

    private FileBatchResult ApplyFileBatch(MasterDbContext db, FileBatchRow row, int state, long bytes,
        long now, string planId)
    {
        if (state is < FileBatchOpen or > FileBatchFailed || bytes < 0 || bytes > row.Declared)
            return new FileBatchResult(false, "bad_batch", row.State, row.Bytes, row.Declared);
        bool terminal = state >= FileBatchCompleted;
        if (row.State >= FileBatchCompleted)
        {
            if (row.State == state && row.Bytes == bytes)
                return new FileBatchResult(true, "duplicate", row.State, row.Bytes, row.Declared);
            return new FileBatchResult(false, "closed_batch", row.State, row.Bytes, row.Declared);
        }
        if (state < row.State && !(state == FileBatchOpen && row.State == FileBatchActive))
            return new FileBatchResult(false, "stale_batch", row.State, row.Bytes, row.Declared);
        if (state == FileBatchOpen && row.State != FileBatchOpen)
            return new FileBatchResult(false, "stale_batch", row.State, row.Bytes, row.Declared);
        if (bytes < row.Bytes)
            return new FileBatchResult(false, "stale_bytes", row.State, row.Bytes, row.Declared);
        if (state == FileBatchCompleted && bytes != row.Declared)
            return new FileBatchResult(false, "incomplete_batch", row.State, row.Bytes, row.Declared);
        long delta = bytes - row.Bytes;
        long release = terminal ? row.Declared - row.Bytes : delta;
        long day = Day(row.Opened);
        if (delta > 0 || release > 0)
        {
            // A progress report consumes the reservation; a terminal report
            // releases whatever part of the declared size was not transferred.
            Add(db, row.Owner, row.Org, day, 0, 0, 0, planId, delta, -release);
        }
        row.Bytes = bytes;
        row.State = state;
        row.Updated = now;
        if (terminal) row.Closed = now;
        db.SaveChanges();
        return new FileBatchResult(true, terminal ? "closed" : "active", row.State, row.Bytes, row.Declared);
    }

    internal void PruneFileBatches()
    {
        lock (Gate)
        {
            long now = RelayNow();
            long staleBefore = now - 86400 * 2;
            _account.Store.EnterpriseTransaction(db =>
            {
                var stale = db.FileBatches.Where(b => b.State < FileBatchCompleted && b.Updated < staleBefore).ToList();
                foreach (FileBatchRow row in stale)
                {
                    long release = row.Declared - row.Bytes;
                    string planId = _account.Plans.Resolve(row.Owner, row.Device, row.Org)["planId"]?.ToString() ?? "";
                    if (release > 0)
                        Add(db, row.Owner, row.Org, Day(row.Opened), 0, 0, 0, planId, 0, -release);
                    row.State = FileBatchFailed;
                    row.Updated = now;
                    row.Closed = now;
                }
                if (stale.Count > 0) db.SaveChanges();
                return true;
            });
        }
    }
}
