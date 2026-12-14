using System.Text.Json.Nodes;

namespace Remoteflash.Master;

public sealed partial class PlanService
{
    internal JsonArray PublicCatalog()
    {
        lock (_gate)
        {
            var catalog = new JsonArray();
            foreach (var plan in Rows(_entries, "plan:").Where(p => Flag(p, "enabled") && Flag(p, "isPublic"))
                         .OrderBy(p => Number(p, "sortOrder")).ThenBy(p => Text(p, "id"), StringComparer.Ordinal))
            {
                catalog.Add(new JsonObject
                {
                    ["id"] = Text(plan, "id"), ["name"] = Text(plan, "name"),
                    ["description"] = Text(plan, "description"), ["color"] = Text(plan, "color"),
                    ["sortOrder"] = Number(plan, "sortOrder"), ["durationDays"] = plan["durationDays"]?.DeepClone()
                });
            }
            return catalog;
        }
    }
}
