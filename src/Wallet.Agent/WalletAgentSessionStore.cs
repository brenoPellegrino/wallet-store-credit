using System.Collections.Concurrent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Wallet.Agent;

/// <summary>
/// In-memory, per-process store of conversation sessions and pending tool approvals, keyed by wallet ID.
/// Good enough for this demo host; a real deployment would need a persistent or distributed store so
/// sessions survive a restart or work across multiple instances.
/// </summary>
public sealed class WalletAgentSessionStore
{
    private readonly ConcurrentDictionary<Guid, AgentSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, IReadOnlyList<ToolApprovalRequestContent>> _pendingApprovals = new();

    public async Task<AgentSession> GetOrCreateSessionAsync(Guid walletId, AIAgent agent)
    {
        if (_sessions.TryGetValue(walletId, out var existing))
        {
            return existing;
        }

        var session = await agent.CreateSessionAsync();
        return _sessions.GetOrAdd(walletId, session);
    }

    public void SavePendingApprovals(Guid walletId, IReadOnlyList<ToolApprovalRequestContent> approvals) =>
        _pendingApprovals[walletId] = approvals;

    public IReadOnlyList<ToolApprovalRequestContent>? TakePendingApprovals(Guid walletId) =>
        _pendingApprovals.TryRemove(walletId, out var approvals) ? approvals : null;
}
