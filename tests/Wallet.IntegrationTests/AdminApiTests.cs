using System.Net;
using System.Net.Http.Json;
using Wallet.Api.Contracts;
using Wallet.Core.Security;

namespace Wallet.IntegrationTests;

/// <summary>Issue #20: the admin endpoints that manage API clients and keys.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class AdminApiTests
{
    private readonly DatabaseFixture _fixture;

    public AdminApiTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Admin_creates_store_issues_key_and_store_key_works()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();

        var client = await CreateStoreClientAsync(admin);
        var issued = await IssueKeyAsync(admin, client.ClientId);

        var response = await _fixture.CreateClient(issued.ApiKey)
            .PostAsJsonAsync("/wallets", new CreateWalletRequest($"user-{Guid.NewGuid():N}", null));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [SkippableFact]
    public async Task Created_client_appears_in_the_list_with_its_role()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();
        var client = await CreateStoreClientAsync(admin);

        var clients = await admin.GetFromJsonAsync<List<ClientResponse>>("/admin/clients");

        var listed = Assert.Single(clients!, c => c.ClientId == client.ClientId);
        Assert.Equal("store", listed.Role);
        Assert.Equal(client.Name, listed.Name);
    }

    [SkippableFact]
    public async Task Listed_keys_never_contain_the_raw_key_or_hash()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();
        var client = await CreateStoreClientAsync(admin);
        var issued = await IssueKeyAsync(admin, client.ClientId);
        ApiKeyFormat.TryParse(issued.ApiKey, out var parsed);
        var secretHex = Convert.ToHexString(parsed.Secret).ToLowerInvariant();

        var json = await admin.GetStringAsync($"/admin/clients/{client.ClientId}/keys");

        Assert.Contains(issued.KeyId.ToString(), json);
        Assert.DoesNotContain(issued.ApiKey, json);
        Assert.DoesNotContain(secretHex, json);
        Assert.DoesNotContain("hash", json, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task Revoked_key_is_rejected_on_the_next_request()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();
        var client = await CreateStoreClientAsync(admin);
        var issued = await IssueKeyAsync(admin, client.ClientId);
        var store = _fixture.CreateClient(issued.ApiKey);
        Assert.Equal(HttpStatusCode.NotFound, (await store.GetAsync($"/wallets/{Guid.NewGuid()}")).StatusCode);

        var revoke = await admin.DeleteAsync($"/admin/keys/{issued.KeyId}");

        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await store.GetAsync($"/wallets/{Guid.NewGuid()}")).StatusCode);
        var keys = await admin.GetFromJsonAsync<List<ApiKeyResponse>>($"/admin/clients/{client.ClientId}/keys");
        Assert.NotNull(Assert.Single(keys!, k => k.KeyId == issued.KeyId).RevokedAtUtc);
    }

    [SkippableFact]
    public async Task Revoking_a_revoked_key_still_returns_204()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();
        var client = await CreateStoreClientAsync(admin);
        var issued = await IssueKeyAsync(admin, client.ClientId);

        await admin.DeleteAsync($"/admin/keys/{issued.KeyId}");
        var again = await admin.DeleteAsync($"/admin/keys/{issued.KeyId}");

        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
    }

    [SkippableFact]
    public async Task Two_active_keys_both_work()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();
        var client = await CreateStoreClientAsync(admin);
        var first = await IssueKeyAsync(admin, client.ClientId);
        var second = await IssueKeyAsync(admin, client.ClientId);

        foreach (var key in new[] { first.ApiKey, second.ApiKey })
        {
            var response = await _fixture.CreateClient(key).GetAsync($"/wallets/{Guid.NewGuid()}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [SkippableFact]
    public async Task Admin_can_revoke_its_own_key()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var rawKey = await _fixture.BootstrapAdminKeyAsync();
        ApiKeyFormat.TryParse(rawKey, out var parsed);
        var admin = _fixture.CreateClient(rawKey);

        var revoke = await admin.DeleteAsync($"/admin/keys/{parsed.KeyId}");

        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/admin/clients")).StatusCode);
    }

    [SkippableFact]
    public async Task Duplicate_client_name_returns_409()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();
        var client = await CreateStoreClientAsync(admin);

        var response = await admin.PostAsJsonAsync("/admin/clients", new CreateClientRequest(client.Name, "store"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [SkippableFact]
    public async Task Unknown_client_or_key_returns_404()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync($"/admin/clients/{Guid.NewGuid()}/keys", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/admin/clients/{Guid.NewGuid()}/keys")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/admin/keys/{Guid.NewGuid()}")).StatusCode);
    }

    [SkippableFact]
    public async Task Store_key_cannot_reach_admin_routes()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var store = _fixture.CreateClient((await _fixture.CreateStoreAsync("admin-forbidden")).ApiKey);

        var responses = new[]
        {
            await store.PostAsJsonAsync("/admin/clients", new CreateClientRequest($"nope-{Guid.NewGuid():N}", "store")),
            await store.GetAsync("/admin/clients"),
            await store.PostAsync($"/admin/clients/{Guid.NewGuid()}/keys", null),
            await store.GetAsync($"/admin/clients/{Guid.NewGuid()}/keys"),
            await store.DeleteAsync($"/admin/keys/{Guid.NewGuid()}"),
        };

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
    }

    [SkippableTheory]
    [InlineData("superuser")]
    [InlineData("Store")]
    [InlineData("ADMIN")]
    [InlineData("")]
    public async Task Unknown_role_returns_400(string role)
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();

        var response = await admin.PostAsJsonAsync("/admin/clients", new CreateClientRequest($"role-{Guid.NewGuid():N}", role));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [SkippableFact]
    public async Task Client_names_over_100_characters_return_400()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();

        var response = await admin.PostAsJsonAsync("/admin/clients", new CreateClientRequest(new string('n', 101), "store"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [SkippableFact]
    public async Task Admin_can_create_another_admin_but_that_key_cannot_reach_wallets()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = await AdminClientAsync();
        var created = await admin.PostAsJsonAsync("/admin/clients", new CreateClientRequest($"admin-{Guid.NewGuid():N}", "admin"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var client = (await created.Content.ReadFromJsonAsync<ClientResponse>())!;
        Assert.Equal("admin", client.Role);

        var issued = await IssueKeyAsync(admin, client.ClientId);

        var newAdmin = _fixture.CreateClient(issued.ApiKey);
        Assert.Equal(HttpStatusCode.OK, (await newAdmin.GetAsync("/admin/clients")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await newAdmin.GetAsync($"/wallets/{Guid.NewGuid()}")).StatusCode);
    }

    private async Task<HttpClient> AdminClientAsync() =>
        _fixture.CreateClient(await _fixture.BootstrapAdminKeyAsync());

    private static async Task<ClientResponse> CreateStoreClientAsync(HttpClient admin)
    {
        var response = await admin.PostAsJsonAsync("/admin/clients", new CreateClientRequest($"admin-api-{Guid.NewGuid():N}", "store"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ClientResponse>())!;
    }

    private static async Task<IssuedApiKeyResponse> IssueKeyAsync(HttpClient admin, Guid clientId)
    {
        var response = await admin.PostAsync($"/admin/clients/{clientId}/keys", null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<IssuedApiKeyResponse>())!;
    }
}
