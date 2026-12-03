using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

// Runs before hosted workers start. Session must already be upgraded. Each batch is resumable.
public static class LegacyChatSessionMigration
{
    public static async Task RunAsync(RouteDbContext db, ChatSessionClient client, CancellationToken ct)
    {
        var defaults = new Dictionary<(string, string, int), string?>();
        async Task<string?> Resolve(string agent, string user, int channel)
        {
            var key = (agent, user, channel);
            if (!defaults.TryGetValue(key, out var id))
            {
                var resolved = await client.ResolveAsync(new AgentRequest(agent, user, "Migration", (ChannelKind)channel, DateTimeOffset.UtcNow), ct);
                defaults[key] = id = resolved.ChatSessionId;
            }
            return id;
        }
        while (true)
        {
            var rows = await db.QueueItems.Where(x => x.ChatSessionId == null && x.Channel == (int)ChannelKind.App).Take(100).ToListAsync(ct);
            if (rows.Count == 0) break;
            foreach (var row in rows) row.ChatSessionId = await Resolve(row.DelegationOwnerAgentId ?? row.AgentId, row.UserId, row.Channel);
            await db.SaveChangesAsync(ct);
        }
        while (true)
        {
            var rows = await db.DeadLetters.Where(x => x.ChatSessionId == null && x.Channel == (int)ChannelKind.App).Take(100).ToListAsync(ct);
            if (rows.Count == 0) break;
            foreach (var row in rows) row.ChatSessionId = await Resolve(row.DelegationOwnerAgentId ?? row.AgentId, row.UserId, row.Channel);
            await db.SaveChangesAsync(ct);
        }
        while (true)
        {
            var rows = await db.DelegationPlans.Where(x => x.ChatSessionId == null && x.Channel == (int)ChannelKind.App).Take(100).ToListAsync(ct);
            if (rows.Count == 0) break;
            foreach (var row in rows) row.ChatSessionId = await Resolve(row.DelegationOwnerAgentId ?? row.OwnerAgentId, row.OwnerUserId, row.Channel);
            await db.SaveChangesAsync(ct);
        }
        while (true)
        {
            var rows = await db.StandaloneDelegations.Where(x => x.ChatSessionId == null && x.Channel == (int)ChannelKind.App).Take(100).ToListAsync(ct);
            if (rows.Count == 0) break;
            foreach (var row in rows) row.ChatSessionId = await Resolve(row.OwnerAgentId, row.UserId, row.Channel);
            await db.SaveChangesAsync(ct);
        }
        foreach (var gate in await db.ScopeGates.Where(x => x.ChatSessionId == null && x.Channel == (int)ChannelKind.App).ToListAsync(ct))
            gate.ChatSessionId = await Resolve(gate.AgentId, gate.UserId, gate.Channel);
        await db.SaveChangesAsync(ct);
    }
}
