using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Wallet.Agent.Tests;

/// <summary>
/// Exercises WalletApiClient's tool methods directly, without a model or a real Wallet.Api, the way the
/// agent framework itself invokes them once the model (or an approval) decides to call one.
/// </summary>
public sealed class WalletApiClientTests
{
    private static readonly Guid SourceWalletId = Guid.NewGuid();
    private static readonly Guid DestinationWalletId = Guid.NewGuid();

    private static WalletApiClient CreateClient(FakeHttpMessageHandler handler, Guid? sourceWalletId = null)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://wallet-api.test") };
        return new WalletApiClient(httpClient, sourceWalletId ?? SourceWalletId, NullLogger<WalletApiClient>.Instance);
    }

    [Fact]
    public async Task Requests_carry_the_api_key_header()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, new[] { new { currency = "USD", available = 1m } });
        var httpClient = new HttpClient(handler);
        WalletApiHttpClient.Configure(httpClient, new Uri("http://wallet-api.test"), "wsk_test_key");
        var client = new WalletApiClient(httpClient, SourceWalletId, NullLogger<WalletApiClient>.Instance);

        await client.GetBalances(SourceWalletId);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("wsk_test_key", Assert.Single(request.Headers.GetValues("X-Api-Key")));
    }

    [Fact]
    public async Task GetBalances_returns_the_parsed_balances()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, new[] { new { currency = "USD", available = 42.50m } });
        var client = CreateClient(handler);

        var balances = await client.GetBalances(SourceWalletId);

        var balance = Assert.Single(balances);
        Assert.Equal("USD", balance.Currency);
        Assert.Equal(42.50m, balance.Available);
    }

    [Fact]
    public async Task GetStatement_returns_the_parsed_entries()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, new[]
        {
            new { type = "Credit", entryId = 1, eventId = Guid.NewGuid(), amount = 10m, currency = "USD", kind = (int?)null, createdAtUtc = DateTime.UtcNow },
        });
        var client = CreateClient(handler);

        var entries = await client.GetStatement(SourceWalletId);

        var entry = Assert.Single(entries);
        Assert.Equal("Credit", entry.Type);
        Assert.Null(entry.Kind);
    }

    [Fact]
    public async Task Transfer_rejects_non_positive_amount_without_calling_the_api()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK);
        var client = CreateClient(handler);

        var result = await client.Transfer(DestinationWalletId, 0m, "USD");

        Assert.Contains("greater than zero", result);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Transfer_rejects_amounts_over_the_cap_without_calling_the_api()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK);
        var client = CreateClient(handler);

        var result = await client.Transfer(DestinationWalletId, 1_000_000m, "USD");

        Assert.Contains("over the", result);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Transfer_rejects_sending_to_the_same_wallet_without_calling_the_api()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK);
        var client = CreateClient(handler);

        var result = await client.Transfer(SourceWalletId, 10m, "USD");

        Assert.Contains("must be different wallets", result);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Transfer_uses_the_bound_source_wallet_not_a_caller_supplied_one()
    {
        var response = new
        {
            eventId = Guid.NewGuid(),
            sourceWalletId = SourceWalletId,
            destinationWalletId = DestinationWalletId,
            amount = 10m,
            currency = "USD",
            replayed = false,
        };
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, response);
        var client = CreateClient(handler);

        await client.Transfer(DestinationWalletId, 10m, "USD");

        var sentRequest = Assert.Single(handler.Requests);
        var sentBody = await sentRequest.Content!.ReadFromJsonAsync<TransferRequestBody>();
        Assert.Equal(SourceWalletId, sentBody!.SourceWalletId);
    }

    [Fact]
    public async Task Transfer_maps_404_to_a_plain_text_explanation()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.NotFound);
        var client = CreateClient(handler);

        var result = await client.Transfer(DestinationWalletId, 10m, "USD");

        Assert.Contains("does not exist", result);
    }

    [Fact]
    public async Task Transfer_maps_409_to_a_plain_text_explanation()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.Conflict);
        var client = CreateClient(handler);

        var result = await client.Transfer(DestinationWalletId, 10m, "USD");

        Assert.Contains("does not have enough balance", result);
    }

    [Fact]
    public async Task Transfer_reports_success_with_the_real_amount_sent()
    {
        var response = new
        {
            eventId = Guid.NewGuid(),
            sourceWalletId = SourceWalletId,
            destinationWalletId = DestinationWalletId,
            amount = 25m,
            currency = "USD",
            replayed = false,
        };
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, response);
        var client = CreateClient(handler);

        var result = await client.Transfer(DestinationWalletId, 25m, "USD");

        Assert.Contains("Transfer completed", result);
        Assert.Contains("25", result);
    }

    [Fact]
    public async Task Transfer_flags_a_replayed_result_instead_of_claiming_a_new_transfer()
    {
        var response = new
        {
            eventId = Guid.NewGuid(),
            sourceWalletId = SourceWalletId,
            destinationWalletId = DestinationWalletId,
            amount = 25m,
            currency = "USD",
            replayed = true,
        };
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, response);
        var client = CreateClient(handler);

        var result = await client.Transfer(DestinationWalletId, 25m, "USD");

        Assert.Contains("already completed earlier", result);
    }
}
