using Microsoft.EntityFrameworkCore;

namespace Remoteflash.Master;

public sealed partial class AccountService
{
    // SaveAccount rewrites the session table; keep both views in sync under
    // the same lock so later account edits cannot resurrect revoked sessions.
    internal void ChangeAuth(Action<MasterDbContext> change, bool revoke, string? id)
    {
        lock (_gate)
        {
            _store.EnterpriseTransaction(db =>
            {
                change(db);
                if (revoke)
                {
                    db.Sessions.Where(s => id == null || s.UserId == id).ExecuteDelete();
                    db.SessionLeases.Where(s => id == null || s.Actor == id).ExecuteUpdate(set => set.SetProperty(s => s.Revoked, true));
                }
                return true;
            });
            if (revoke)
            {
                if (id != null && _data.Users.TryGetValue(id, out var affected)) affected.AuthRevision++;
                foreach (var pair in _data.Sessions.ToArray())
                    if (id is null || pair.Value.UserId == id) _data.Sessions.Remove(pair.Key);
            }
        }
    }

    internal int Import(ImportUser[] users)
    {
        if (users.Length is < 1 or > 100) throw AccountAuth.Bad("Supply 1–100 users");
        var created = new List<AccountUser>();
        var policy = Auth.Settings;
        int line = 0;
        try
        {
            foreach (var row in users)
            {
                line++;
                if (row is null || row.Role is not ("member" or "admin" or "" or null)) throw AccountAuth.Bad("Invalid role");
                created.Add(CreateUser(row.Email ?? "", row.Password ?? ""));
            }
            // Hash outside the policy lock. Recheck immediately before committing the batch.
            lock (Auth.Gate)
            lock (_gate)
            {
                Auth.RequireCurrent(policy);
                if (policy.Mode == "oidc") throw AccountAuth.Bad("Local accounts are disabled");
                _store.EnterpriseTransaction(db =>
                {
                    var orgs = EnterpriseDirectory.Organizations(db);
                    for (line = 1; line <= users.Length; line++)
                    {
                        var row = users[line - 1];
                        var user = created[line - 1];
                        string org = string.IsNullOrEmpty(row.OrgId) && orgs.Count == 1 ? orgs[0].Id : row.OrgId;
                        if (!orgs.Any(o => o.Id == org)) throw AccountAuth.Bad("Existing organization required");
                        if (db.Users.Any(u => u.Email == user.Email)) throw new AccountException(409, "email_taken", "Email already in use");
                        AccountAuth.AddAliases(db, user.Id, row.Username ?? "", row.Phone ?? "");
                        Store.InsertAccountUser(db, user);
                        EnterpriseDirectory.AddPasswordMember(db, org, user.Id, string.IsNullOrEmpty(row.Role) ? "member" : row.Role);
                    }
                    return true;
                });
                foreach (var user in created) _data.Users.Add(user.Id, user);
            }
            return created.Count;
        }
        catch (AccountException ex) { throw new AccountException(ex.Status, ex.Code, $"Row {line}: {ex.Message}"); }
    }
}
