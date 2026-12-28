using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Wallet.Agent.Tests;

/// <summary>
/// Proves the single most important safety property of this agent: Transfer never calls the wallet API
/// until a human has approved it, no matter what the model proposes. Uses a scripted FakeChatClient instead
/// of a real model, so the test is deterministic and doesn't depend on an LLM reliably deciding to call a
/// tool (the local llama3.2 model used elsewhere in this project is not always reliable at that).
/// </summary>
public sealed class TransferApprovalGateTests
{
    private static IHttpClientFactory BuildHttpClientFactory(FakeHttpMessageHandler handler)
    {
        var services = new ServiceCollection();
        services.AddHttpClient("WalletApi", client => client.BaseAddress = new Uri("http://wallet-api.test"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
    }

    [Fact]
    public async Task Proposed_transfer_does_not_call_the_api_until_approved()
    {
        var walletId = Guid.NewGuid();
        var destinationWalletId = Guid.NewGuid();
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, new
        {
            eventId = Guid.NewGuid(),
            sourceWalletId = walletId,
            destinationWalletId,
            amount = 10m,
            currency = "USD",
            replayed = false,
        });

        var fakeChatClient = new FakeChatClient("Transfer", new Dictionary<string, object?>
        {
            ["destinationWalletId"] = destinationWalletId,
            ["amount"] = 10m,
            ["currency"] = "USD",
        });

        var factory = new WalletAgentFactory(fakeChatClient, BuildHttpClientFactory(handler), NullLoggerFactory.Instance);
        var agent = factory.CreateAgent(walletId);
        var session = await agent.CreateSessionAsync();

        var proposal = await agent.RunAsync("Send 10 USD please", session);

        var approvalRequest = Assert.Single(
            proposal.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());
        Assert.Empty(handler.Requests);

        var approvalMessage = new ChatMessage(ChatRole.User, [approvalRequest.CreateResponse(true)]);
        await agent.RunAsync(approvalMessage, session);

        var sentRequest = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, sentRequest.Method);
        Assert.EndsWith("/transfers", sentRequest.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Rejected_transfer_never_calls_the_api()
    {
        var walletId = Guid.NewGuid();
        var destinationWalletId = Guid.NewGuid();
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK);

        var fakeChatClient = new FakeChatClient("Transfer", new Dictionary<string, object?>
        {
            ["destinationWalletId"] = destinationWalletId,
            ["amount"] = 10m,
            ["currency"] = "USD",
        });

        var factory = new WalletAgentFactory(fakeChatClient, BuildHttpClientFactory(handler), NullLoggerFactory.Instance);
        var agent = factory.CreateAgent(walletId);
        var session = await agent.CreateSessionAsync();

        var proposal = await agent.RunAsync("Send 10 USD please", session);
        var approvalRequest = Assert.Single(
            proposal.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());

        var rejectionMessage = new ChatMessage(ChatRole.User, [approvalRequest.CreateResponse(false)]);
        await agent.RunAsync(rejectionMessage, session);

        Assert.Empty(handler.Requests);
    }
}
