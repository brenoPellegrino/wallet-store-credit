using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Wallet.Core;
using Wallet.Core.Abstractions;
using Wallet.Core.Errors;
using Wallet.Core.Models;

namespace Wallet.IntegrationTests;

/// <summary>
/// Issue #21: an event id is bound to the request it was first used for. Reusing it for anything
/// different is a conflict, and it must never move money.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class EventIdReplayTests
{
    private readonly DatabaseFixture _fixture;

    public EventIdReplayTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private static IWalletRepository Repository(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IWalletRepository>();

    private static async Task<decimal> UsdBalance(IWalletRepository repo, Guid walletId, DateTime now) =>
        (await repo.GetBalancesAsync(walletId, now)).SingleOrDefault(b => b.Currency == "USD")?.Available ?? 0m;

    [SkippableFact]
    public async Task Transfer_reusing_a_debit_event_id_is_a_conflict_and_moves_no_money()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var now = DateTime.UtcNow;

        var source = await repo.CreateWalletAsync("replay-source");
        var destination = await repo.CreateWalletAsync("replay-destination");
        await repo.CreditAsync(source.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(100m, "USD")));
        var eventId = Guid.NewGuid();
        await repo.DebitAsync(source.PublicId, new DebitRequest(eventId, Money.Create(10m, "USD")), now);

        await Assert.ThrowsAsync<EventIdConflictException>(() => repo.TransferAsync(
            source.PublicId, destination.PublicId, new TransferRequest(eventId, Money.Create(10m, "USD")), now));

        Assert.Equal(90m, await UsdBalance(repo, source.PublicId, now));
        Assert.Equal(0m, await UsdBalance(repo, destination.PublicId, now));
    }

    [SkippableFact]
    public async Task Transfer_reusing_a_credit_event_id_is_a_conflict_and_moves_no_money()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var now = DateTime.UtcNow;

        var source = await repo.CreateWalletAsync("replay-source");
        var destination = await repo.CreateWalletAsync("replay-destination");
        await repo.CreditAsync(source.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(100m, "USD")));
        var eventId = Guid.NewGuid();
        // Same shape as a transfer's credit half: refundable, no expiration.
        await repo.CreditAsync(destination.PublicId, new CreditRequest(eventId, Money.Create(10m, "USD"), IsRefundable: true));

        await Assert.ThrowsAsync<EventIdConflictException>(() => repo.TransferAsync(
            source.PublicId, destination.PublicId, new TransferRequest(eventId, Money.Create(10m, "USD")), now));

        Assert.Equal(100m, await UsdBalance(repo, source.PublicId, now));
        Assert.Equal(10m, await UsdBalance(repo, destination.PublicId, now));
    }

    [SkippableFact]
    public async Task Exact_transfer_replay_is_still_a_replay()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var now = DateTime.UtcNow;

        var source = await repo.CreateWalletAsync("replay-source");
        var destination = await repo.CreateWalletAsync("replay-destination");
        await repo.CreditAsync(source.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(100m, "USD")));
        var request = new TransferRequest(Guid.NewGuid(), Money.Create(25m, "USD"));

        var first = await repo.TransferAsync(source.PublicId, destination.PublicId, request, now);
        var second = await repo.TransferAsync(source.PublicId, destination.PublicId, request, now);

        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(75m, await UsdBalance(repo, source.PublicId, now));
        Assert.Equal(25m, await UsdBalance(repo, destination.PublicId, now));
    }

    [SkippableFact]
    public async Task Credit_replay_with_a_different_amount_is_a_conflict()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var now = DateTime.UtcNow;

        var wallet = await repo.CreateWalletAsync("replay-credit");
        var eventId = Guid.NewGuid();
        await repo.CreditAsync(wallet.PublicId, new CreditRequest(eventId, Money.Create(10m, "USD")));

        await Assert.ThrowsAsync<EventIdConflictException>(() =>
            repo.CreditAsync(wallet.PublicId, new CreditRequest(eventId, Money.Create(11m, "USD"))));
        Assert.Equal(10m, await UsdBalance(repo, wallet.PublicId, now));
    }

    [SkippableFact]
    public async Task Credit_replay_on_another_wallet_is_a_conflict()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var now = DateTime.UtcNow;

        var first = await repo.CreateWalletAsync("replay-credit-a");
        var second = await repo.CreateWalletAsync("replay-credit-b");
        var eventId = Guid.NewGuid();
        await repo.CreditAsync(first.PublicId, new CreditRequest(eventId, Money.Create(10m, "USD")));

        await Assert.ThrowsAsync<EventIdConflictException>(() =>
            repo.CreditAsync(second.PublicId, new CreditRequest(eventId, Money.Create(10m, "USD"))));
        Assert.Equal(0m, await UsdBalance(repo, second.PublicId, now));
    }

    [SkippableFact]
    public async Task Debit_replay_with_a_different_kind_or_amount_is_a_conflict()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var now = DateTime.UtcNow;

        var wallet = await repo.CreateWalletAsync("replay-debit");
        await repo.CreditAsync(wallet.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(100m, "USD"), IsRefundable: true));
        var eventId = Guid.NewGuid();
        await repo.DebitAsync(wallet.PublicId, new DebitRequest(eventId, Money.Create(10m, "USD")), now);

        await Assert.ThrowsAsync<EventIdConflictException>(() =>
            repo.DebitAsync(wallet.PublicId, new DebitRequest(eventId, Money.Create(20m, "USD")), now));
        await Assert.ThrowsAsync<EventIdConflictException>(() =>
            repo.DebitAsync(wallet.PublicId, new DebitRequest(eventId, Money.Create(10m, "USD"), DebitKind.Withdrawal), now));
        Assert.Equal(90m, await UsdBalance(repo, wallet.PublicId, now));
    }

    [SkippableFact]
    public async Task Conflicting_replay_over_http_returns_409()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var client = _fixture.CreateClient();

        var created = await client.PostAsJsonAsync("/wallets", new { userId = "replay-http" });
        var wallet = await created.Content.ReadFromJsonAsync<WalletIdDto>();
        var eventId = Guid.NewGuid();

        (await client.PostAsJsonAsync($"/wallets/{wallet!.PublicId}/credits", new { eventId, amount = 10m, currency = "USD" }))
            .EnsureSuccessStatusCode();
        var conflict = await client.PostAsJsonAsync($"/wallets/{wallet.PublicId}/credits", new { eventId, amount = 99m, currency = "USD" });

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    private sealed record WalletIdDto(Guid PublicId);
}
