using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OllamaSharp;
using Wallet.Agent;

var modelId = Environment.GetEnvironmentVariable("WALLET_AGENT_MODEL") ?? "llama3.2";
var ollamaUri = new Uri(Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? "http://localhost:11434");
var walletApiBaseUrl = Environment.GetEnvironmentVariable("WALLET_API_BASE_URL") ?? "http://localhost:5239";

var sourceWalletId = ResolveSourceWalletId();

IChatClient chatClient = new OllamaApiClient(ollamaUri, modelId);

using var walletApiHttpClient = new HttpClient { BaseAddress = new Uri(walletApiBaseUrl) };
var walletApi = new WalletApiClient(walletApiHttpClient, sourceWalletId);
AITool getBalancesTool = AIFunctionFactory.Create(walletApi.GetBalances);
AITool getStatementTool = AIFunctionFactory.Create(walletApi.GetStatement);
AITool transferTool = new ApprovalRequiredAIFunction(AIFunctionFactory.Create(walletApi.Transfer));

AIAgent agent = chatClient.AsAIAgent(
    instructions: "You are the assistant for the wallet-store-credit digital wallet. Answer briefly. " +
        $"The user's own wallet is {sourceWalletId}; use it as the source for transfers without asking for it. " +
        "To check a balance or statement for a different wallet you need its ID (GUID); ask the user for it if " +
        "they didn't provide one, and reuse the one already given earlier in the conversation.",
    name: "wallet-agent",
    tools: [getBalancesTool, getStatementTool, transferTool]);

AgentSession session = await agent.CreateSessionAsync();

Console.WriteLine($"Wallet.Agent (model: {modelId}). Your wallet: {sourceWalletId}. Type your question, or 'exit' to quit.");

while (true)
{
    Console.Write("> ");
    var input = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(input) || input.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    var response = await agent.RunAsync(input, session);
    await PrintResponseAsync(response);
}

async Task PrintResponseAsync(AgentResponse response)
{
    while (true)
    {
        var approvalRequests = response.Messages
            .SelectMany(message => message.Contents)
            .OfType<ToolApprovalRequestContent>()
            .ToList();

        if (approvalRequests.Count == 0)
        {
            Console.WriteLine(response.Text);
            return;
        }

        var approvalResponses = approvalRequests
            .Select(request => request.CreateResponse(AskForApproval((FunctionCallContent)request.ToolCall)))
            .ToArray();

        var approvalMessage = new ChatMessage(ChatRole.User, approvalResponses);
        response = await agent.RunAsync(approvalMessage, session);
    }
}

bool AskForApproval(FunctionCallContent functionCall)
{
    if (functionCall.Name == nameof(WalletApiClient.Transfer))
    {
        var amount = GetArgument(functionCall, "amount");
        var currency = GetArgument(functionCall, "currency");
        var destination = GetArgument(functionCall, "destinationWalletId");
        Console.Write($"Confirm sending {amount} {currency} to wallet {destination}? (y/n) ");
    }
    else
    {
        Console.Write($"Confirm running '{functionCall.Name}'? (y/n) ");
    }

    return Console.ReadLine()?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) == true;
}

object? GetArgument(FunctionCallContent functionCall, string name) =>
    functionCall.Arguments is not null && functionCall.Arguments.TryGetValue(name, out var value) ? value : null;

Guid ResolveSourceWalletId()
{
    var fromEnv = Environment.GetEnvironmentVariable("WALLET_AGENT_WALLET_ID");
    if (fromEnv is not null && Guid.TryParse(fromEnv, out var parsed))
    {
        return parsed;
    }

    while (true)
    {
        Console.Write("Your wallet ID (GUID): ");
        if (Guid.TryParse(Console.ReadLine(), out var walletId))
        {
            return walletId;
        }

        Console.WriteLine("That's not a valid GUID, try again.");
    }
}
