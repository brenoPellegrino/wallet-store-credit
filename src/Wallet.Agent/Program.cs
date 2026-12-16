using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OllamaSharp;
using Wallet.Agent;

var builder = WebApplication.CreateBuilder(args);

var modelId = Environment.GetEnvironmentVariable("WALLET_AGENT_MODEL") ?? "llama3.2";
var ollamaUri = new Uri(Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? "http://localhost:11434");
var walletApiBaseUrl = Environment.GetEnvironmentVariable("WALLET_API_BASE_URL") ?? "http://localhost:5239";

builder.Services.AddSingleton<IChatClient>(new OllamaApiClient(ollamaUri, modelId));
builder.Services.AddHttpClient("WalletApi", client => client.BaseAddress = new Uri(walletApiBaseUrl));
builder.Services.AddSingleton<WalletAgentFactory>();
builder.Services.AddSingleton<WalletAgentSessionStore>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapPost("/agent/chat", async (ChatRequest request, WalletAgentFactory agentFactory, WalletAgentSessionStore store) =>
{
    var agent = agentFactory.CreateAgent(request.WalletId);
    var session = await store.GetOrCreateSessionAsync(request.WalletId, agent);
    var response = await agent.RunAsync(request.Message, session);
    return BuildChatResponse(request.WalletId, response, store);
});

app.MapPost("/agent/chat/approve", async (ApproveRequest request, WalletAgentFactory agentFactory, WalletAgentSessionStore store) =>
{
    var pendingApprovals = store.TakePendingApprovals(request.WalletId);
    if (pendingApprovals is null || pendingApprovals.Count == 0)
    {
        return Results.BadRequest("No pending approval for this wallet.");
    }

    var agent = agentFactory.CreateAgent(request.WalletId);
    var session = await store.GetOrCreateSessionAsync(request.WalletId, agent);
    var approvalContents = pendingApprovals.Select(p => p.CreateResponse(request.Approved)).ToArray();
    var approvalMessage = new ChatMessage(ChatRole.User, approvalContents);
    var response = await agent.RunAsync(approvalMessage, session);
    return BuildChatResponse(request.WalletId, response, store);
});

app.MapPost("/agent/chat/stream", async (ChatRequest request, HttpResponse httpResponse, WalletAgentFactory agentFactory, WalletAgentSessionStore store, CancellationToken cancellationToken) =>
{
    httpResponse.ContentType = "text/event-stream";

    var agent = agentFactory.CreateAgent(request.WalletId);
    var session = await store.GetOrCreateSessionAsync(request.WalletId, agent);

    var pendingApprovals = new List<ToolApprovalRequestContent>();
    await foreach (var update in agent.RunStreamingAsync(request.Message, session, cancellationToken: cancellationToken))
    {
        if (!string.IsNullOrEmpty(update.Text))
        {
            await httpResponse.WriteAsync($"data: {JsonSerializer.Serialize(update.Text)}\n\n", cancellationToken);
            await httpResponse.Body.FlushAsync(cancellationToken);
        }

        pendingApprovals.AddRange(update.Contents.OfType<ToolApprovalRequestContent>());
    }

    if (pendingApprovals.Count > 0)
    {
        store.SavePendingApprovals(request.WalletId, pendingApprovals);
        var names = pendingApprovals.Select(p => ((FunctionCallContent)p.ToolCall).Name);
        await httpResponse.WriteAsync($"event: approval-required\ndata: {JsonSerializer.Serialize(names)}\n\n", cancellationToken);
    }
    else
    {
        await httpResponse.WriteAsync("event: done\ndata: {}\n\n", cancellationToken);
    }
});

app.Run();

static IResult BuildChatResponse(Guid walletId, AgentResponse response, WalletAgentSessionStore store)
{
    var approvalRequests = response.Messages
        .SelectMany(message => message.Contents)
        .OfType<ToolApprovalRequestContent>()
        .ToList();

    if (approvalRequests.Count == 0)
    {
        return Results.Ok(new ChatResponse(response.Text, []));
    }

    store.SavePendingApprovals(walletId, approvalRequests);
    var pending = approvalRequests
        .Select(request => (FunctionCallContent)request.ToolCall)
        .Select(call => new PendingApproval(call.Name, (call.Arguments ?? new Dictionary<string, object?>()).ToDictionary(kv => kv.Key, kv => kv.Value)))
        .ToList();

    return Results.Ok(new ChatResponse(null, pending));
}

/// <summary>Request body for POST /agent/chat. WalletId stands in for an authenticated caller's identity: this
/// project has no login system yet, so it is trusted as given. A real deployment must resolve it from
/// authentication, never from the request body, or any caller could act as any wallet.</summary>
public sealed record ChatRequest(Guid WalletId, string Message);

/// <summary>Request body for POST /agent/chat/approve.</summary>
public sealed record ApproveRequest(Guid WalletId, bool Approved);

/// <summary>Response from the chat endpoints. Reply is set when the agent is done; PendingApprovals is set
/// when a tool call (e.g. Transfer) is waiting on a human decision via POST /agent/chat/approve.</summary>
public sealed record ChatResponse(string? Reply, IReadOnlyList<PendingApproval> PendingApprovals);

/// <summary>A tool call proposed by the model, with the real arguments it picked, shown to the caller for approval.</summary>
public sealed record PendingApproval(string FunctionName, IReadOnlyDictionary<string, object?> Arguments);

// Exposed so the integration test project can reference the API host with WebApplicationFactory<Program>.
public partial class Program;
