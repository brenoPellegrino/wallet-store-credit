using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OllamaSharp;

var modelId = Environment.GetEnvironmentVariable("WALLET_AGENT_MODEL") ?? "llama3.2";
var ollamaUri = new Uri(Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? "http://localhost:11434");

IChatClient chatClient = new OllamaApiClient(ollamaUri, modelId);

AIAgent agent = chatClient.AsAIAgent(
    instructions: "Você é o assistente da carteira digital wallet-store-credit. Responda em português, de forma breve.",
    name: "wallet-agent");

AgentSession session = await agent.CreateSessionAsync();

Console.WriteLine($"Wallet.Agent (modelo: {modelId}). Digite sua pergunta, ou 'sair' para encerrar.");

while (true)
{
    Console.Write("> ");
    var input = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(input) || input.Trim().Equals("sair", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    var response = await agent.RunAsync(input, session);
    Console.WriteLine(response.Text);
}
