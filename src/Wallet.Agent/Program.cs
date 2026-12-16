using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OllamaSharp;
using Wallet.Agent;

var modelId = Environment.GetEnvironmentVariable("WALLET_AGENT_MODEL") ?? "llama3.2";
var ollamaUri = new Uri(Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? "http://localhost:11434");
var walletApiBaseUrl = Environment.GetEnvironmentVariable("WALLET_API_BASE_URL") ?? "http://localhost:5239";

IChatClient chatClient = new OllamaApiClient(ollamaUri, modelId);

using var walletApiHttpClient = new HttpClient { BaseAddress = new Uri(walletApiBaseUrl) };
var walletApi = new WalletApiClient(walletApiHttpClient);
AITool getBalancesTool = AIFunctionFactory.Create(walletApi.GetBalances);
AITool getStatementTool = AIFunctionFactory.Create(walletApi.GetStatement);

AIAgent agent = chatClient.AsAIAgent(
    instructions: "You are the assistant for the wallet-store-credit digital wallet. Answer briefly. " +
        "To check a balance or statement you need the wallet's ID (GUID); ask the user for it if they didn't " +
        "provide one, and reuse the one already given earlier in the conversation.",
    name: "wallet-agent",
    tools: [getBalancesTool, getStatementTool]);

AgentSession session = await agent.CreateSessionAsync();

Console.WriteLine($"Wallet.Agent (model: {modelId}). Type your question, or 'exit' to quit.");

while (true)
{
    Console.Write("> ");
    var input = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(input) || input.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    var response = await agent.RunAsync(input, session);
    Console.WriteLine(response.Text);
}
