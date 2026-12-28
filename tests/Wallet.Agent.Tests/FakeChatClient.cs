using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Wallet.Agent.Tests;

/// <summary>
/// A scripted IChatClient standing in for a real model: the first turn always proposes calling
/// <paramref name="functionName"/> with <paramref name="arguments"/>; every turn after that just says "Done."
/// This lets tests prove the agent framework's approval gating works without depending on a real (and, with
/// a small local model, sometimes unreliable) LLM to decide to call the tool in the first place.
/// </summary>
public sealed class FakeChatClient(string functionName, IDictionary<string, object?> arguments) : IChatClient
{
    private int _callCount;

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        _callCount++;

        ChatMessage message = _callCount == 1
            ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call-{_callCount}", functionName, arguments)])
            : new ChatMessage(ChatRole.Assistant, "Done.");

        return Task.FromResult(new ChatResponse(message));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var message in response.Messages)
        {
            yield return new ChatResponseUpdate(message.Role, message.Contents);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
