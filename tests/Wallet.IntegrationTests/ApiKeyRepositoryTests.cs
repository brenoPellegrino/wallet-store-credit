using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Wallet.Core.Abstractions;
using Wallet.Core.Errors;
using Wallet.Core.Models;
using Wallet.Core.Security;

namespace Wallet.IntegrationTests;

[Collection(DatabaseCollection.Name)]
public sealed class ApiKeyRepositoryTests
{
    private readonly DatabaseFixture _fixture;

    public ApiKeyRepositoryTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private IApiKeyRepository Repository(out IServiceScope scope)
    {
        scope = _fixture.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IApiKeyRepository>();
    }

    private static string NewName() => $"client-{Guid.NewGuid():N}";

    private static ParsedApiKey Parse(string raw)
    {
        Assert.True(ApiKeyFormat.TryParse(raw, out var parsed));
        return parsed;
    }

    [SkippableFact]
    public async Task Issued_key_is_found_for_auth_with_matching_hash()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var store = await _fixture.CreateStoreAsync("auth");
        var parsed = Parse(store.ApiKey);
        using var scope = _fixture.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IApiKeyRepository>();

        var record = await repository.GetForAuthAsync(parsed.KeyId);

        Assert.NotNull(record);
        Assert.Equal(ClientRole.Store, record.Role);
        Assert.False(record.IsRevoked);
        Assert.Equal(store.ClientId, record.ClientId);
        Assert.Equal(store.PublicId, record.ClientPublicId);
        Assert.True(ApiKeyFormat.Matches(parsed.Secret, record.SecretHash));
    }

    [SkippableFact]
    public async Task Unknown_key_id_returns_null()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var repository = Repository(out var scope);
        using var _ = scope;

        Assert.Null(await repository.GetForAuthAsync(Guid.NewGuid()));
    }

    [SkippableFact]
    public async Task Revoked_key_is_reported_revoked_and_revoking_twice_is_a_no_op()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var store = await _fixture.CreateStoreAsync("revoke");
        var keyId = Parse(store.ApiKey).KeyId;
        var repository = Repository(out var scope);
        using var _ = scope;

        await repository.RevokeKeyAsync(keyId);
        var firstRevokedAt = (await repository.ListKeysAsync(store.PublicId)).Single().RevokedAtUtc;
        await repository.RevokeKeyAsync(keyId);

        var record = await repository.GetForAuthAsync(keyId);
        Assert.NotNull(record);
        Assert.True(record.IsRevoked);
        Assert.NotNull(firstRevokedAt);
        Assert.Equal(firstRevokedAt, (await repository.ListKeysAsync(store.PublicId)).Single().RevokedAtUtc);
    }

    [SkippableFact]
    public async Task List_keys_returns_metadata_for_every_key_of_the_client()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var repository = Repository(out var scope);
        using var _ = scope;
        var client = await repository.CreateClientAsync(NewName(), ClientRole.Store);
        var first = await repository.IssueKeyAsync(client.PublicId);
        var second = await repository.IssueKeyAsync(client.PublicId);

        var keys = await repository.ListKeysAsync(client.PublicId);

        Assert.Equal(new[] { first.Info.KeyId, second.Info.KeyId }, keys.Select(k => k.KeyId));
        Assert.All(keys, k => Assert.Equal(client.PublicId, k.ClientPublicId));
        Assert.DoesNotContain(
            typeof(ApiKeyInfo).GetProperties(),
            p => p.PropertyType == typeof(byte[]) || p.Name.Contains("Hash") || p.Name.Contains("Raw"));
    }

    [SkippableFact]
    public async Task Duplicate_client_name_throws_DuplicateClientNameException()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var repository = Repository(out var scope);
        using var _ = scope;
        var name = NewName();
        await repository.CreateClientAsync(name, ClientRole.Store);

        await Assert.ThrowsAsync<DuplicateClientNameException>(
            () => repository.CreateClientAsync(name, ClientRole.Admin));
    }

    [SkippableFact]
    public async Task Issue_or_list_for_unknown_client_throws_ClientNotFoundException()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var repository = Repository(out var scope);
        using var _ = scope;

        await Assert.ThrowsAsync<ClientNotFoundException>(() => repository.IssueKeyAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<ClientNotFoundException>(() => repository.ListKeysAsync(Guid.NewGuid()));
    }

    [SkippableFact]
    public async Task Revoke_unknown_key_throws_ApiKeyNotFoundException()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var repository = Repository(out var scope);
        using var _ = scope;

        await Assert.ThrowsAsync<ApiKeyNotFoundException>(() => repository.RevokeKeyAsync(Guid.NewGuid()));
    }

    [SkippableFact]
    public async Task Bootstrap_returns_a_working_admin_key_and_can_run_again()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var first = await _fixture.BootstrapAdminKeyAsync();
        var second = await _fixture.BootstrapAdminKeyAsync();
        var repository = Repository(out var scope);
        using var _ = scope;

        Assert.NotEqual(first, second);
        foreach (var raw in new[] { first, second })
        {
            var parsed = Parse(raw);
            var record = await repository.GetForAuthAsync(parsed.KeyId);
            Assert.NotNull(record);
            Assert.Equal(ClientRole.Admin, record.Role);
            Assert.False(record.IsRevoked);
            Assert.True(ApiKeyFormat.Matches(parsed.Secret, record.SecretHash));
        }
    }

    [SkippableFact]
    public async Task Wallet_app_cannot_run_bootstrap()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        Skip.IfNot(_fixture.RuntimeIsWalletApp, "The runtime connection is not the wallet_app login.");
        await using var connection = new SqlConnection(_fixture.RuntimeConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "EXEC dbo.usp_BootstrapAdminKey";

        var ex = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync());
        Assert.Equal(229, ex.Number);
    }

    [SkippableFact]
    public async Task Wallet_app_cannot_read_key_tables()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        Skip.IfNot(_fixture.RuntimeIsWalletApp, "The runtime connection is not the wallet_app login.");
        await using var connection = new SqlConnection(_fixture.RuntimeConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM dbo.api_keys";

        var ex = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync());
        Assert.Equal(229, ex.Number);
    }

    [SkippableFact]
    public async Task Wallet_app_cannot_read_api_clients()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        Skip.IfNot(_fixture.RuntimeIsWalletApp, "The runtime connection is not the wallet_app login.");
        await using var connection = new SqlConnection(_fixture.RuntimeConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM dbo.api_clients";

        var ex = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync());
        Assert.Equal(229, ex.Number);
    }
}
