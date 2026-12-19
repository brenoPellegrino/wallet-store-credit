using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Wallet.Agent;

/// <summary>Builds a per-wallet AIAgent: tools are bound to that wallet's own WalletApiClient, so the
/// transfer tool's source wallet is fixed per caller and never exposed as something the model can choose.</summary>
public sealed class WalletAgentFactory(IChatClient chatClient, IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory)
{
    public AIAgent CreateAgent(Guid walletId)
    {
        var walletApi = new WalletApiClient(
            httpClientFactory.CreateClient("WalletApi"), walletId, loggerFactory.CreateLogger<WalletApiClient>());

        AITool getBalancesTool = AIFunctionFactory.Create(walletApi.GetBalances);
        AITool getStatementTool = AIFunctionFactory.Create(walletApi.GetStatement);
        AITool transferTool = new ApprovalRequiredAIFunction(AIFunctionFactory.Create(walletApi.Transfer));

        return chatClient.AsAIAgent(
            instructions: "You are the assistant for the wallet-store-credit digital wallet. Answer briefly. " +
                $"The user's own wallet is {walletId}; use it as the source for transfers without asking for it. " +
                "To check a balance or statement for a different wallet you need its ID (GUID); ask the user for " +
                "it if they didn't provide one, and reuse the one already given earlier in the conversation.",
            name: "wallet-agent",
            tools: [getBalancesTool, getStatementTool, transferTool]);
    }
}
