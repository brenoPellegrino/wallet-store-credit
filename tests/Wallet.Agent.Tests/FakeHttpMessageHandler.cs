using System.Net;
using System.Net.Http.Json;

namespace Wallet.Agent.Tests;

/// <summary>
/// Records every request it sees and answers with a pre-scripted response, so WalletApiClient can be
/// unit-tested without a real Wallet.Api running.
/// </summary>
public sealed class FakeHttpMessageHandler(HttpStatusCode statusCode, object? responseBody = null) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);

        var response = new HttpResponseMessage(statusCode);
        if (responseBody is not null)
        {
            response.Content = JsonContent.Create(responseBody);
        }

        return Task.FromResult(response);
    }
}
