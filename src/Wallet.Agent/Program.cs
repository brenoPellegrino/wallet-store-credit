using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OllamaSharp;
using Wallet.Agent;
using Wallet.Agent.Contracts;

var builder = WebApplication.CreateBuilder(args);

var modelId = Environment.GetEnvironmentVariable("WALLET_AGENT_MODEL") ?? "llama3.2";
var ollamaUri = new Uri(Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? "http://localhost:11434");
var walletApiBaseUrl = Environment.GetEnvironmentVariable("WALLET_API_BASE_URL") ?? "http://localhost:5239";

var walletApiKey = Environment.GetEnvironmentVariable("WALLET_API_KEY");
if (string.IsNullOrWhiteSpace(walletApiKey))
{
    throw new InvalidOperationException("WALLET_API_KEY is not set. Wallet.Agent needs a store API key to call Wallet.Api.");
}

builder.Services.AddSingleton<IChatClient>(new OllamaApiClient(ollamaUri, modelId));
builder.Services.AddHttpClient("WalletApi", client => WalletApiHttpClient.Configure(client, new Uri(walletApiBaseUrl), walletApiKey));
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

app.MapPost("/agent/chat", async (AgentChatRequest request, WalletAgentFactory agentFactory, WalletAgentSessionStore store) =>
{
    var agent = agentFactory.CreateAgent(request.WalletId);
    var session = await store.GetOrCreateSessionAsync(request.WalletId, agent);
    var response = await agent.RunAsync(request.Message, session);
    return BuildChatResponse(request.WalletId, response, store);
});

app.MapPost("/agent/chat/approve", async (AgentApprovalRequest request, WalletAgentFactory agentFactory, WalletAgentSessionStore store) =>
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

app.MapPost("/agent/chat/stream", async (AgentChatRequest request, HttpResponse httpResponse, WalletAgentFactory agentFactory, WalletAgentSessionStore store, CancellationToken cancellationToken) =>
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
        return Results.Ok(new AgentChatResponse(response.Text, []));
    }

    store.SavePendingApprovals(walletId, approvalRequests);
    var pending = approvalRequests
        .Select(request => (FunctionCallContent)request.ToolCall)
        .Select(call => new PendingToolApproval(call.Name, (call.Arguments ?? new Dictionary<string, object?>()).ToDictionary(kv => kv.Key, kv => kv.Value)))
        .ToList();

    return Results.Ok(new AgentChatResponse(null, pending));
}

// Exposed so the integration test project can reference the API host with WebApplicationFactory<Program>.
public partial class Program;
