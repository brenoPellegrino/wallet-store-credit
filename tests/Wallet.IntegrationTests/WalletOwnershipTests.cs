using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Wallet.Core;
using Wallet.Core.Abstractions;
using Wallet.Core.Errors;
using Wallet.Core.Models;

namespace Wallet.IntegrationTests;

/// <summary>
/// Every wallet belongs to one store client. A store can only see and move money in its own wallets:
/// a wallet of another store looks exactly like a wallet that does not exist.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class WalletOwnershipTests
{
    private const int PermissionDenied = 229;

    private readonly DatabaseFixture _fixture;

    public WalletOwnershipTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private static IWalletRepository Repository(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IWalletRepository>();

    private static async Task<decimal> UsdBalance(IWalletRepository repo, long clientId, Guid walletId, DateTime now) =>
        (await repo.GetBalancesAsync(clientId, walletId, now)).SingleOrDefault(b => b.Currency == "USD")?.Available ?? 0m;

    [SkippableFact]
    public async Task Other_store_cannot_get_balances_credit_debit_or_read_statement()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var storeA = await _fixture.CreateStoreAsync("ownership-a");
        var storeB = await _fixture.CreateStoreAsync("ownership-b");
        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var now = DateTime.UtcNow;

        var wallet = await repo.CreateWalletAsync(storeA.ClientId, "owned-by-a");
        await repo.CreditAsync(storeA.ClientId, wallet.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(50m, "USD")));

        Assert.Null(await repo.GetWalletAsync(storeB.ClientId, wallet.PublicId));
        Assert.Empty(await repo.GetBalancesAsync(storeB.ClientId, wallet.PublicId, now));
        await Assert.ThrowsAsync<WalletNotFoundException>(() => repo.CreditAsync(
            storeB.ClientId, wallet.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(5m, "USD"))));
        await Assert.ThrowsAsync<WalletNotFoundException>(() => repo.DebitAsync(
            storeB.ClientId, wallet.PublicId, new DebitRequest(Guid.NewGuid(), Money.Create(5m, "USD")), now));
        await Assert.ThrowsAsync<WalletNotFoundException>(() => repo.GetStatementAsync(storeB.ClientId, wallet.PublicId));

        Assert.Equal(50m, await UsdBalance(repo, storeA.ClientId, wallet.PublicId, now));
    }

    [SkippableFact]
    public async Task Transfer_across_stores_is_not_found_and_moves_no_money()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var storeA = await _fixture.CreateStoreAsync("ownership-a");
        var storeB = await _fixture.CreateStoreAsync("ownership-b");
        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var now = DateTime.UtcNow;

        var walletA = await repo.CreateWalletAsync(storeA.ClientId, "transfer-from-a");
        var walletB = await repo.CreateWalletAsync(storeB.ClientId, "transfer-to-b");
        await repo.CreditAsync(storeA.ClientId, walletA.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(10m, "USD")));

        await Assert.ThrowsAsync<WalletNotFoundException>(() => repo.TransferAsync(
            storeA.ClientId, walletA.PublicId, walletB.PublicId,
            new TransferRequest(Guid.NewGuid(), Money.Create(4m, "USD")), now));

        Assert.Equal(10m, await UsdBalance(repo, storeA.ClientId, walletA.PublicId, now));
        Assert.Equal(0m, await UsdBalance(repo, storeB.ClientId, walletB.PublicId, now));
    }

    [SkippableFact]
    public async Task Event_id_used_by_another_store_is_a_conflict()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var storeA = await _fixture.CreateStoreAsync("ownership-a");
        var storeB = await _fixture.CreateStoreAsync("ownership-b");
        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var now = DateTime.UtcNow;

        var walletA = await repo.CreateWalletAsync(storeA.ClientId, "event-owner-a");
        var walletB = await repo.CreateWalletAsync(storeB.ClientId, "event-reuser-b");
        await repo.CreditAsync(storeB.ClientId, walletB.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(100m, "USD")));

        var creditEvent = Guid.NewGuid();
        await repo.CreditAsync(storeA.ClientId, walletA.PublicId, new CreditRequest(creditEvent, Money.Create(37m, "USD")));
        var creditConflict = await Assert.ThrowsAsync<EventIdConflictException>(() => repo.CreditAsync(
            storeB.ClientId, walletB.PublicId, new CreditRequest(creditEvent, Money.Create(37m, "USD"))));
        AssertNamesNothingOfStoreA(creditConflict, walletA.PublicId, 37m);

        await repo.CreditAsync(storeA.ClientId, walletA.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(50m, "USD")));
        var debitEvent = Guid.NewGuid();
        await repo.DebitAsync(storeA.ClientId, walletA.PublicId, new DebitRequest(debitEvent, Money.Create(13m, "USD")), now);
        var debitConflict = await Assert.ThrowsAsync<EventIdConflictException>(() => repo.DebitAsync(
            storeB.ClientId, walletB.PublicId, new DebitRequest(debitEvent, Money.Create(13m, "USD")), now));
        AssertNamesNothingOfStoreA(debitConflict, walletA.PublicId, 13m);

        Assert.Equal(100m, await UsdBalance(repo, storeB.ClientId, walletB.PublicId, now));
    }

    [SkippableFact]
    public async Task Deleted_own_wallet_is_still_not_found()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var storeA = await _fixture.CreateStoreAsync("ownership-a");
        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var now = DateTime.UtcNow;

        var wallet = await repo.CreateWalletAsync(storeA.ClientId, "soon-deleted");
        await repo.CreditAsync(storeA.ClientId, wallet.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(20m, "USD")));

        await using (var connection = new SqlConnection(_fixture.MigrationConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE dbo.wallets SET deleted_at_utc = SYSUTCDATETIME() WHERE public_id = @public_id";
            command.Parameters.Add("@public_id", System.Data.SqlDbType.UniqueIdentifier).Value = wallet.PublicId;
            await command.ExecuteNonQueryAsync();
        }

        Assert.Null(await repo.GetWalletAsync(storeA.ClientId, wallet.PublicId));
        Assert.Empty(await repo.GetBalancesAsync(storeA.ClientId, wallet.PublicId, now));
        await Assert.ThrowsAsync<WalletNotFoundException>(() => repo.CreditAsync(
            storeA.ClientId, wallet.PublicId, new CreditRequest(Guid.NewGuid(), Money.Create(5m, "USD"))));
        await Assert.ThrowsAsync<WalletNotFoundException>(() => repo.DebitAsync(
            storeA.ClientId, wallet.PublicId, new DebitRequest(Guid.NewGuid(), Money.Create(5m, "USD")), now));
        await Assert.ThrowsAsync<WalletNotFoundException>(() => repo.GetStatementAsync(storeA.ClientId, wallet.PublicId));
    }

    [SkippableFact]
    public async Task Wallet_app_cannot_insert_wallets_directly()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        Skip.IfNot(_fixture.RuntimeIsWalletApp, "The runtime connection is not the wallet_app login.");
        var store = await _fixture.CreateStoreAsync("ownership-a");

        await using (var connection = new SqlConnection(_fixture.RuntimeConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT dbo.wallets (user_id, client_id) VALUES (N'direct-insert', @client_id)";
            command.Parameters.Add("@client_id", System.Data.SqlDbType.BigInt).Value = store.ClientId;
            var error = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync());
            Assert.Equal(PermissionDenied, error.Number);
        }

        using var scope = _fixture.Services.CreateScope();
        var repo = Repository(scope);
        var wallet = await repo.CreateWalletAsync(store.ClientId, "through-the-procedure");
        Assert.NotNull(await repo.GetWalletAsync(store.ClientId, wallet.PublicId));
    }

    [SkippableFact]
    public async Task Wallets_have_no_default_client()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);

        await using var connection = new SqlConnection(_fixture.MigrationConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*)
            FROM sys.default_constraints dc
            JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
            WHERE dc.parent_object_id = OBJECT_ID(N'dbo.wallets') AND c.name = N'client_id';
            """;
        Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
    }

    private static void AssertNamesNothingOfStoreA(Exception error, Guid walletA, decimal amount)
    {
        Assert.DoesNotContain(walletA.ToString(), error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(walletA.ToString("N"), error.Message, StringComparison.OrdinalIgnoreCase);
        // Checked with decimals ("37.00"), because a bare "37" can appear inside a GUID by chance.
        Assert.DoesNotContain(amount.ToString("0.00", CultureInfo.InvariantCulture), error.Message);
    }
}
