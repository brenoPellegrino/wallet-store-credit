using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wallet.Api.Auth;
using Wallet.Core.Abstractions;
using Wallet.Core.Security;

namespace Wallet.IntegrationTests;

/// <summary>
/// Issue #20: every route needs an API key, a key only reaches the routes of its role and a store
/// only sees its own wallets.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AuthenticationTests
{
    private readonly DatabaseFixture _fixture;

    public AuthenticationTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Health_works_without_a_key()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);

        var response = await _fixture.CreateClient(apiKey: null).GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [SkippableTheory]
    [InlineData("no header")]
    [InlineData("nonsense")]
    [InlineData("unknown key id")]
    [InlineData("wrong secret")]
    [InlineData("revoked key")]
    public async Task Missing_or_bad_keys_get_401(string kind)
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var apiKey = await BadKeyAsync(kind);

        var response = await _fixture.CreateClient(apiKey).GetAsync($"/wallets/{Guid.NewGuid()}");
        // A request with no key at all is the reference: every failure must look exactly like it.
        var reference = await _fixture.CreateClient(apiKey: null).GetAsync($"/wallets/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ApiKey", Assert.Single(response.Headers.WwwAuthenticate).ToString());
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(await reference.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
    }

    [SkippableFact]
    public async Task Odd_header_values_get_401()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var store = await _fixture.CreateStoreAsync("auth-odd");
        var path = $"/wallets/{Guid.NewGuid()}";

        var sentTwice = new HttpRequestMessage(HttpMethod.Get, path);
        sentTwice.Headers.TryAddWithoutValidation(ApiKeyFormat.HeaderName, new[] { store.ApiKey, store.ApiKey });

        var withSpaces = new HttpRequestMessage(HttpMethod.Get, path);
        withSpaces.Headers.TryAddWithoutValidation(ApiKeyFormat.HeaderName, $"  {store.ApiKey}  ");

        var upperCasePrefix = new HttpRequestMessage(HttpMethod.Get, path);
        upperCasePrefix.Headers.TryAddWithoutValidation(ApiKeyFormat.HeaderName, "WSK_" + store.ApiKey["wsk_".Length..]);

        var huge = new HttpRequestMessage(HttpMethod.Get, path);
        huge.Headers.TryAddWithoutValidation(ApiKeyFormat.HeaderName, new string('a', 10_000));

        var client = _fixture.CreateClient(apiKey: null);
        var reference = await client.GetAsync(path);
        var referenceBody = await reference.Content.ReadAsStringAsync();
        // "spaces around": TestServer keeps the spaces, so the key is rejected here. Real Kestrel
        // trims surrounding whitespace from header values, which is RFC-correct.
        foreach (var (name, request) in new[]
                 {
                     ("sent twice", sentTwice),
                     ("spaces around", withSpaces),
                     ("upper case prefix", upperCasePrefix),
                     ("10,000 chars", huge),
                 })
        {
            var response = await client.SendAsync(request);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{name}: got {(int)response.StatusCode}");
            Assert.Equal("ApiKey", Assert.Single(response.Headers.WwwAuthenticate).ToString());
            Assert.Equal(referenceBody, await response.Content.ReadAsStringAsync());
        }
    }

    [SkippableFact]
    public async Task Admin_key_cannot_use_wallet_routes()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var admin = _fixture.CreateClient(await _fixture.BootstrapAdminKeyAsync());

        var create = await admin.PostAsJsonAsync("/wallets", new { userId = "admin-tries" });
        var transfer = await admin.PostAsJsonAsync("/transfers", new
        {
            eventId = Guid.NewGuid(),
            sourceWalletId = Guid.NewGuid(),
            destinationWalletId = Guid.NewGuid(),
            amount = 1m,
            currency = "USD",
        });

        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Equal("application/problem+json", create.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.Forbidden, transfer.StatusCode);
    }

    [SkippableFact]
    public async Task Store_cannot_see_another_stores_wallet()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var storeA = _fixture.CreateClient((await _fixture.CreateStoreAsync("auth-a")).ApiKey);
        var storeB = _fixture.CreateClient((await _fixture.CreateStoreAsync("auth-b")).ApiKey);
        var wallet = await CreateWalletAsync(storeA, "auth-owned-by-a");
        (await storeA.PostAsJsonAsync($"/wallets/{wallet}/credits",
            new { eventId = Guid.NewGuid(), amount = 50m, currency = "USD" })).EnsureSuccessStatusCode();

        var responses = new Dictionary<string, HttpResponseMessage>
        {
            ["get"] = await storeB.GetAsync($"/wallets/{wallet}"),
            ["balances"] = await storeB.GetAsync($"/wallets/{wallet}/balances"),
            ["statement"] = await storeB.GetAsync($"/wallets/{wallet}/statement"),
            ["credits"] = await storeB.PostAsJsonAsync($"/wallets/{wallet}/credits",
                new { eventId = Guid.NewGuid(), amount = 10m, currency = "USD" }),
            ["debits"] = await storeB.PostAsJsonAsync($"/wallets/{wallet}/debits",
                new { eventId = Guid.NewGuid(), amount = 10m, currency = "USD" }),
        };

        foreach (var (route, response) in responses)
        {
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{route}: got {(int)response.StatusCode}");
        }

        Assert.Equal(50m, await UsdBalanceAsync(storeA, wallet));
    }

    [SkippableFact]
    public async Task Transfer_across_stores_returns_404_and_moves_no_money()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var storeA = _fixture.CreateClient((await _fixture.CreateStoreAsync("auth-a")).ApiKey);
        var storeB = _fixture.CreateClient((await _fixture.CreateStoreAsync("auth-b")).ApiKey);
        var walletA = await CreateWalletAsync(storeA, "auth-xfer-a");
        var walletB = await CreateWalletAsync(storeB, "auth-xfer-b");
        (await storeA.PostAsJsonAsync($"/wallets/{walletA}/credits",
            new { eventId = Guid.NewGuid(), amount = 100m, currency = "USD" })).EnsureSuccessStatusCode();

        var response = await storeA.PostAsJsonAsync("/transfers", new
        {
            eventId = Guid.NewGuid(),
            sourceWalletId = walletA,
            destinationWalletId = walletB,
            amount = 40m,
            currency = "USD",
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(100m, await UsdBalanceAsync(storeA, walletA));
        Assert.Equal(0m, await UsdBalanceAsync(storeB, walletB));
    }

    [SkippableFact]
    public async Task Event_id_reused_by_another_store_returns_409()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var storeA = _fixture.CreateClient((await _fixture.CreateStoreAsync("auth-a")).ApiKey);
        var storeB = _fixture.CreateClient((await _fixture.CreateStoreAsync("auth-b")).ApiKey);
        var walletA = await CreateWalletAsync(storeA, "auth-event-a");
        var walletB = await CreateWalletAsync(storeB, "auth-event-b");
        var eventId = Guid.NewGuid();
        (await storeA.PostAsJsonAsync($"/wallets/{walletA}/credits",
            new { eventId, amount = 10m, currency = "USD" })).EnsureSuccessStatusCode();

        var response = await storeB.PostAsJsonAsync($"/wallets/{walletB}/credits",
            new { eventId, amount = 10m, currency = "USD" });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain(walletA.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(walletA.ToString("N"), body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0m, await UsdBalanceAsync(storeB, walletB));
    }

    [SkippableFact]
    public void Any_new_route_is_locked_by_default()
    {
        Skip.IfNot(_fixture.Available, _fixture.SkipReason);
        var healthRoutes = new[] { "health", "health/db" };

        // (a) The fallback policy applies to every endpoint that has no authorization metadata of its own.
        var fallback = _fixture.Services.GetRequiredService<IOptions<AuthorizationOptions>>().Value.FallbackPolicy;
        Assert.NotNull(fallback);
        Assert.Contains(fallback!.Requirements, r => r is DenyAnonymousAuthorizationRequirement);

        var endpoints = _fixture.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .ToList();
        Assert.NotEmpty(endpoints);

        foreach (var endpoint in endpoints)
        {
            var route = endpoint.RoutePattern.RawText?.Trim('/') ?? endpoint.DisplayName ?? "(unnamed)";
            var allowsAnonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;

            if (healthRoutes.Contains(route, StringComparer.OrdinalIgnoreCase))
            {
                Assert.True(allowsAnonymous, $"{route} should allow anonymous callers");
                continue;
            }

            // (b) Only the health routes opt out.
            Assert.False(allowsAnonymous, $"{route} allows anonymous callers");

            // (c) Anything else is under the Store or Admin policy, or under the fallback.
            var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).ToList();
            Assert.True(
                policies.All(p => p is WalletClaims.StorePolicy or WalletClaims.AdminPolicy),
                $"{route} has an unexpected policy: {string.Join(", ", policies.Select(p => p ?? "(none)"))}");
        }

        foreach (var route in healthRoutes)
        {
            Assert.Contains(endpoints, e => string.Equals(e.RoutePattern.RawText?.Trim('/'), route, StringComparison.OrdinalIgnoreCase));
        }

        // The wallet and transfer routes are store only.
        var storeEndpoints = endpoints
            .Where(e => e.RoutePattern.RawText?.TrimStart('/') is { } raw
                        && (raw.StartsWith("wallets", StringComparison.OrdinalIgnoreCase)
                            || raw.StartsWith("transfers", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        Assert.NotEmpty(storeEndpoints);
        Assert.All(storeEndpoints, e =>
            Assert.Contains(e.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == WalletClaims.StorePolicy));
    }

    private async Task<string?> BadKeyAsync(string kind)
    {
        switch (kind)
        {
            case "no header":
                return null;
            case "nonsense":
                return "nonsense";
            case "unknown key id":
                return ApiKeyFormat.Format(Guid.NewGuid(), ApiKeyFormat.NewSecret());
            case "wrong secret":
            {
                var store = await _fixture.CreateStoreAsync("auth-wrong-secret");
                Assert.True(ApiKeyFormat.TryParse(store.ApiKey, out var parsed));
                return ApiKeyFormat.Format(parsed.KeyId, ApiKeyFormat.NewSecret());
            }
            case "revoked key":
            {
                var store = await _fixture.CreateStoreAsync("auth-revoked");
                Assert.True(ApiKeyFormat.TryParse(store.ApiKey, out var parsed));
                using var scope = _fixture.Services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IApiKeyRepository>().RevokeKeyAsync(parsed.KeyId);
                return store.ApiKey;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private static async Task<Guid> CreateWalletAsync(HttpClient client, string userId)
    {
        var response = await client.PostAsJsonAsync("/wallets", new { userId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<WalletIdDto>())!.PublicId;
    }

    private static async Task<decimal> UsdBalanceAsync(HttpClient client, Guid walletId)
    {
        var balances = await client.GetFromJsonAsync<List<BalanceDto>>($"/wallets/{walletId}/balances");
        return balances!.SingleOrDefault(b => b.Currency == "USD")?.Available ?? 0m;
    }

    private sealed record WalletIdDto(Guid PublicId);

    private sealed record BalanceDto(string Currency, decimal Available);
}
