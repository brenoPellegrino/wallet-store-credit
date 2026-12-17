namespace Wallet.Agent.Contracts;

/// <summary>Request body for POST /agent/chat. WalletId stands in for an authenticated caller's identity: this
/// project has no login system yet, so it is trusted as given. A real deployment must resolve it from
/// authentication, never from the request body, or any caller could act as any wallet.</summary>
public sealed record AgentChatRequest(Guid WalletId, string Message);

/// <summary>Request body for POST /agent/chat/approve.</summary>
public sealed record AgentApprovalRequest(Guid WalletId, bool Approved);

/// <summary>Response from the chat endpoints. Reply is set when the agent is done; PendingApprovals is set
/// when a tool call (e.g. Transfer) is waiting on a human decision via POST /agent/chat/approve.</summary>
public sealed record AgentChatResponse(string? Reply, IReadOnlyList<PendingToolApproval> PendingApprovals);

/// <summary>A tool call proposed by the model, with the real arguments it picked, shown to the caller for approval.</summary>
public sealed record PendingToolApproval(string FunctionName, IReadOnlyDictionary<string, object?> Arguments);
