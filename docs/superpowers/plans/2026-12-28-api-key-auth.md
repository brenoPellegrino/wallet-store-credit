# API Key Authentication Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Stores and admins call the wallet API with API keys. A store only reaches its own wallets, and an admin only manages stores and keys.

**Architecture:** Keys live hashed in two new tables behind stored procedures. A custom ASP.NET Core authentication handler turns `X-Api-Key` into claims, and policies plus a deny-by-default fallback gate every route. Wallet ownership (`wallets.client_id`) is enforced inside the SQL that resolves a wallet, so the controllers only pass the caller's client id down.

**Tech Stack:** .NET 8 projects on the .NET 10 SDK, ASP.NET Core, raw ADO.NET (`Microsoft.Data.SqlClient`), SQL Server 2022 in Docker, xUnit with `Xunit.SkippableFact`, `WebApplicationFactory`.

**Spec:** `docs/superpowers/specs/2026-12-28-api-key-auth-design.md` (issue #20). Read it alongside this plan.

## Prerequisite

Issue #21 (transfer replay bug) must be merged into `main` first. Before Task 1, rebase this branch on `main`:

```bash
git switch feature/api-key-auth && git fetch && git rebase origin/main
```

#21 is expected to add migration `007`. This plan numbers its migrations `008`, `009` and `010`. If #21 used other numbers, take the next free ones and keep the order. If #21 already added a conflict exception and error number for replays, reuse them in Task 3 in place of the `EventIdConflictException` / `50003` defined there.

## Global Constraints

- No ORM. Raw ADO.NET and stored procedures only (ADR 0001).
- Shipped migrations are immutable. Changed procedures use `CREATE OR ALTER` in a new migration file in `db/migrations`. Batches are split on `GO` lines by `DatabaseMigrator`.
- Every runtime write goes through a stored procedure. `wallet_app` ends with no INSERT, UPDATE or DELETE on any table and no grant at all on `api_clients` or `api_keys`.
- Money tables stay append-only. The only update on `api_keys` is setting `revoked_at_utc`.
- Header: `X-Api-Key`. Raw key format: `wsk_<key public id, 32 lowercase hex, Guid "N" format>_<secret, 64 lowercase hex>`. The secret is 32 random bytes.
- The database stores `SHA-256(secret bytes)` in `BINARY(32)`. SQL and C# hash the 32 raw bytes, never the hex text.
- Hash comparison happens in C# with `CryptographicOperations.FixedTimeEquals`.
- 401 for a missing, malformed, unknown, wrong or revoked key, with `WWW-Authenticate: ApiKey` and the same body for every case. 403 for a valid key with the wrong role. 404 for a wallet the caller does not own.
- Roles: `store` = 1, `admin` = 2, stored on `api_clients.role`. An admin key cannot reach wallet or transfer routes. A store key cannot reach `/admin`.
- No caching of key lookups.
- Logs carry the key public id and the client public id, never the raw key or the secret.
- Errors stay RFC 7807 ProblemDetails.
- Prose in docs and comments: no em dashes, no comma before "and", plain B2 English.

## Review Focus

1. **Odd header values** (`X-Api-Key` sent twice, padded with spaces, wrong case prefix, non-hex characters, a 10 KB value): always 401, never a 500 from `Convert.FromHexString` or `Guid.Parse`. Pinned in Task 1 (`TryParse` cases) and Task 4 (`Odd_header_values_get_401`).
2. **An admin revokes the key it is using right now:** the revoke succeeds and the next request with that key is 401. Pinned in Task 5 (`Admin_can_revoke_its_own_key`).
3. **Duplicate client name:** 409 ProblemDetails, not a 500 from the unique index. Pinned in Task 5 (`Duplicate_client_name_returns_409`).
4. **Unknown ids on admin routes** (issue or list keys for a client that does not exist, revoke a key that does not exist): 404. Pinned in Task 5 (`Unknown_client_or_key_returns_404`).
5. **A store's own soft-deleted wallet** keeps returning 404 under the new ownership filters, and the `client_id` filter does not let a deleted wallet through. Pinned in Task 3 (`Deleted_own_wallet_is_still_not_found`).

---

## File Structure

| File | Responsibility |
|---|---|
| `src/Wallet.Core/Security/ApiKeyFormat.cs` | Format, parse, hash, generate and compare keys. Pure code, no I/O. |
| `src/Wallet.Core/Security/ClientRole.cs` | `ClientRole` enum. |
| `src/Wallet.Core/Models/ApiKeyModels.cs` | `ApiClient`, `ApiKeyInfo`, `ApiKeyAuthRecord`, `IssuedApiKey`. |
| `src/Wallet.Core/Abstractions/IApiKeyRepository.cs` | Data access contract for clients and keys. |
| `src/Wallet.Core/Errors/*.cs` | `DuplicateClientNameException`, `ClientNotFoundException`, `ApiKeyNotFoundException`, `EventIdConflictException`. |
| `src/Wallet.Infrastructure/Data/ApiKeyRepository.cs` | ADO.NET over the key procedures. |
| `src/Wallet.Infrastructure/Data/WalletRepository.cs` | Gains a `clientId` parameter on every method. |
| `db/migrations/008_api_clients_and_keys.sql` | Tables, `wallets.client_id`, `legacy` client backfill. |
| `db/migrations/009_api_key_procedures.sql` | Key procedures, bootstrap procedure, their grants. |
| `db/migrations/010_wallet_ownership.sql` | `usp_CreateWallet`, client-aware money procedures, revoke INSERT on `wallets`. |
| `src/Wallet.Api/Auth/ApiKeyAuthenticationHandler.cs` | Reads the header, validates, builds the principal. |
| `src/Wallet.Api/Auth/WalletClaims.cs` | Claim type names, policy names and `ClaimsPrincipal` helpers. |
| `src/Wallet.Api/Auth/AuthServiceCollectionExtensions.cs` | `AddApiKeyAuth()`: scheme, policies, fallback policy. |
| `src/Wallet.Api/Controllers/AdminController.cs` | `/admin/*` endpoints. |
| `src/Wallet.Api/Contracts/AdminContracts.cs` | Admin request and response DTOs. |
| `tests/Wallet.Core.Tests/` | New xUnit project for `ApiKeyFormat`. |
| `tests/Wallet.IntegrationTests/ApiKeyRepositoryTests.cs` | Key storage tests. |
| `tests/Wallet.IntegrationTests/WalletOwnershipTests.cs` | Repository-level ownership tests. |
| `tests/Wallet.IntegrationTests/AuthenticationTests.cs` | HTTP 401/403/404 tests. |
| `tests/Wallet.IntegrationTests/AdminApiTests.cs` | Admin endpoint tests. |
| `docs/adr/0003-api-key-auth.md` | The decision record. |

---

### Task 1: Key format, hashing and the Core unit test project

**Files:**
- Create: `src/Wallet.Core/Security/ApiKeyFormat.cs`, `src/Wallet.Core/Security/ClientRole.cs`
- Create: `tests/Wallet.Core.Tests/Wallet.Core.Tests.csproj` (net8.0, xunit 2.5.3, same test SDK versions as `Wallet.IntegrationTests`, references `Wallet.Core`), add it to `Wallet.sln`
- Test: `tests/Wallet.Core.Tests/ApiKeyFormatTests.cs`

**Interfaces:**
- Produces:

```csharp
namespace Wallet.Core.Security;

public enum ClientRole : byte { Store = 1, Admin = 2 }

public readonly record struct ParsedApiKey(Guid KeyId, byte[] Secret);

public static class ApiKeyFormat
{
    public const string HeaderName = "X-Api-Key";
    public const string Prefix = "wsk_";
    public const int SecretLength = 32;

    public static byte[] NewSecret();                                     // RandomNumberGenerator.GetBytes(32)
    public static string Format(Guid keyId, ReadOnlySpan<byte> secret);   // "wsk_" + keyId.ToString("N") + "_" + lowercase hex
    public static bool TryParse(string? raw, out ParsedApiKey key);       // never throws
    public static byte[] Hash(ReadOnlySpan<byte> secret);                 // SHA256.HashData
    public static bool Matches(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> storedHash); // FixedTimeEquals(Hash(secret), storedHash)
}
```

- [ ] **Step 1: Write the failing tests** in `ApiKeyFormatTests.cs`:
  - `Format_then_TryParse_round_trips`: `Format(id, secret)` starts with `"wsk_"`, has length `4 + 32 + 1 + 64 = 101`, is all lowercase, and `TryParse` returns the same `KeyId` and `Secret`.
  - `TryParse_rejects_bad_input` as a `[Theory]` with: `null`, `""`, `"   "`, `"wsk_"`, `"WSK_<valid rest>"`, a valid key with one hex char replaced by `'z'`, a valid key with the secret cut to 63 chars, a valid key with an extra `"_x"` on the end, a valid key padded with a leading space, and `new string('a', 10_000)`. Each returns `false` and does not throw.
  - `TryParse_accepts_uppercase_hex_after_the_prefix`: `"wsk_" + rest.ToUpperInvariant()` parses to the same id and secret.
  - `Hash_is_sha256_of_the_raw_bytes`: `Hash(new byte[32])` equals `Convert.FromHexString("66687AADF862BD776C8FC18B8E9F8E20089714856EE233B3902A591D0D5F2925")`.
  - `Matches_is_true_only_for_the_right_secret`: true for the issued secret, false for a secret with one byte flipped, false when `storedHash` has length 31.
  - `NewSecret_returns_32_distinct_random_bytes`: length 32, two calls differ.
- [ ] **Step 2: Run** `dotnet test tests/Wallet.Core.Tests`. Expected: build fails, `ApiKeyFormat` is not defined.
- [ ] **Step 3: Implement** `ClientRole` and `ApiKeyFormat` as above. `TryParse` checks the prefix (ordinal, case-sensitive), splits the rest on `_` into exactly two parts of 32 and 64 chars, checks every char is hex before calling `Guid.ParseExact(..., "N")` and `Convert.FromHexString`, and returns `false` on anything else.
- [ ] **Step 4: Run** `dotnet test tests/Wallet.Core.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** `Add API key format and hashing with unit tests (#20)`.

---

### Task 2: Key storage in SQL and ApiKeyRepository

**Files:**
- Create: `db/migrations/008_api_clients_and_keys.sql`, `db/migrations/009_api_key_procedures.sql`
- Create: `src/Wallet.Core/Models/ApiKeyModels.cs`, `src/Wallet.Core/Abstractions/IApiKeyRepository.cs`
- Create: `src/Wallet.Core/Errors/DuplicateClientNameException.cs`, `ClientNotFoundException.cs`, `ApiKeyNotFoundException.cs`
- Create: `src/Wallet.Infrastructure/Data/ApiKeyRepository.cs`
- Modify: `src/Wallet.Infrastructure/DependencyInjection.cs` (register `IApiKeyRepository` as scoped)
- Modify: `tests/Wallet.IntegrationTests/DatabaseFixture.cs`
- Test: `tests/Wallet.IntegrationTests/ApiKeyRepositoryTests.cs`

**Interfaces:**
- Consumes: `ApiKeyFormat`, `ClientRole` (Task 1).
- Produces:

```csharp
namespace Wallet.Core.Models;
public sealed record ApiClient(Guid PublicId, string Name, ClientRole Role, DateTime CreatedAtUtc);
public sealed record ApiKeyInfo(Guid KeyId, Guid ClientPublicId, DateTime CreatedAtUtc, DateTime? RevokedAtUtc);
public sealed record ApiKeyAuthRecord(long ClientId, Guid ClientPublicId, ClientRole Role, byte[] SecretHash, bool IsRevoked);
public sealed record IssuedApiKey(ApiKeyInfo Info, string RawKey);

namespace Wallet.Core.Abstractions;
public interface IApiKeyRepository
{
    Task<ApiKeyAuthRecord?> GetForAuthAsync(Guid keyId, CancellationToken ct = default);
    Task<ApiClient> CreateClientAsync(string name, ClientRole role, CancellationToken ct = default);   // DuplicateClientNameException
    Task<IReadOnlyList<ApiClient>> ListClientsAsync(CancellationToken ct = default);
    Task<IssuedApiKey> IssueKeyAsync(Guid clientPublicId, CancellationToken ct = default);             // ClientNotFoundException
    Task<IReadOnlyList<ApiKeyInfo>> ListKeysAsync(Guid clientPublicId, CancellationToken ct = default); // ClientNotFoundException
    Task RevokeKeyAsync(Guid keyId, CancellationToken ct = default);                                   // ApiKeyNotFoundException; already revoked = no-op
}
```

- Procedure error numbers: `50010` duplicate client name, `50011` client not found, `50012` key not found.
- Fixture additions (used by every later task):

```csharp
public sealed record TestStore(Guid PublicId, long ClientId, string ApiKey);
public Task<string> BootstrapAdminKeyAsync();            // EXEC dbo.usp_BootstrapAdminKey on the migration connection, returns the raw key
public Task<TestStore> CreateStoreAsync(string namePrefix); // name = $"{namePrefix}-{Guid.NewGuid():N}"; creates through IApiKeyRepository, reads client_id with the migration connection
public bool RuntimeIsWalletApp { get; }                   // false when WALLET_TEST_CONNECTION is set
public string MigrationConnectionString { get; }
```

- [ ] **Step 1: Write the failing tests** in `ApiKeyRepositoryTests.cs` (all `[SkippableFact]`, `[Collection(DatabaseCollection.Name)]`):
  - `Issued_key_is_found_for_auth_with_matching_hash`: create a store, issue a key, `TryParse` the raw key, `GetForAuthAsync(keyId)` returns `Role == Store`, `IsRevoked == false` and `ApiKeyFormat.Matches(secret, record.SecretHash)` is true.
  - `Unknown_key_id_returns_null`.
  - `Revoked_key_is_reported_revoked_and_revoking_twice_is_a_no_op`.
  - `List_keys_returns_metadata_for_every_key_of_the_client`: two issued keys, both listed, newest last, and `ApiKeyInfo` has no member that carries the hash or raw key.
  - `Duplicate_client_name_throws_DuplicateClientNameException`.
  - `Issue_or_list_for_unknown_client_throws_ClientNotFoundException` and `Revoke_unknown_key_throws_ApiKeyNotFoundException`.
  - `Bootstrap_returns_a_working_admin_key_and_can_run_again`: two calls return two different raw keys, both found with `Role == Admin`.
  - `Wallet_app_cannot_run_bootstrap`: `Skip.IfNot(_fixture.RuntimeIsWalletApp, ...)`. Executing `dbo.usp_BootstrapAdminKey` on the runtime connection throws `SqlException` with `Number == 229`.
  - `Wallet_app_cannot_read_key_tables`: same skip rule, `SELECT 1 FROM dbo.api_keys` on the runtime connection throws `SqlException` with `Number == 229`.
- [ ] **Step 2: Run** `dotnet test tests/Wallet.IntegrationTests --filter ApiKeyRepositoryTests`. Expected: build fails, the types are missing.
- [ ] **Step 3: Write migration 008.** Create `dbo.api_clients` and `dbo.api_keys` as in the spec's Data model, with a unique index on `api_clients.name`, unique indexes on both `public_id` columns and `CK_api_clients_role CHECK (role IN (1, 2))`. Insert the `legacy` store client. Add `wallets.client_id BIGINT NULL`, set it to the `legacy` client for every row, then make it `NOT NULL` with `FK_wallets_client`. Add `IX_wallets_client_public_id ON dbo.wallets (client_id, public_id)`.
- [ ] **Step 4: Write migration 009.** Procedures `usp_GetApiKeyForAuth`, `usp_CreateApiClient`, `usp_ListApiClients`, `usp_IssueApiKey (@client_public_id, @secret_hash BINARY(32))`, `usp_ListApiKeys`, `usp_RevokeApiKey`, `usp_BootstrapAdminKey`. `usp_IssueApiKey` takes the hash from C# (C# generates the secret with `ApiKeyFormat.NewSecret`). `usp_BootstrapAdminKey` creates the client `admin` with role 2 if missing, generates the secret with `CRYPT_GEN_RANDOM(32)`, stores `HASHBYTES('SHA2_256', @secret)` and returns one column `api_key` built as `'wsk_' + REPLACE(LOWER(CONVERT(CHAR(36), @key_public_id)), '-', '') + '_' + LOWER(CONVERT(VARCHAR(64), @secret, 2))`. Grant `EXECUTE` on every procedure except `usp_BootstrapAdminKey` to `wallet_app`.
- [ ] **Step 5: Implement** the models, the three exceptions (same style as `WalletNotFoundException`), `ApiKeyRepository` (map error numbers 50010, 50011 and 50012 to the exceptions) and the fixture additions. Register `IApiKeyRepository` in `AddWalletInfrastructure`.
- [ ] **Step 6: Run** `docker compose up -d`, then `dotnet test tests/Wallet.IntegrationTests --filter ApiKeyRepositoryTests`. Expected: all pass. Then run the full suite: existing tests still pass (nothing reads `client_id` yet).
- [ ] **Step 7: Commit** `Add API client and key storage with stored procedures (#20)`.

---

### Task 3: Wallet ownership in SQL

**Files:**
- Create: `db/migrations/010_wallet_ownership.sql`
- Create: `src/Wallet.Core/Errors/EventIdConflictException.cs`
- Modify: `src/Wallet.Core/Abstractions/IWalletRepository.cs`, `src/Wallet.Infrastructure/Data/WalletRepository.cs`
- Modify: every existing repository-level test (`WalletCreditTests`, `WalletDebitTests`, `WalletConcurrencyTests`, `WalletTransferConcurrencyTests`) to create a `TestStore` and pass its `ClientId`
- Create: `src/Wallet.Api/Auth/WalletClaims.cs` with only `ClientId` and `GetClientId` for now (Task 4 fills in the rest)
- Modify: `WalletsController.cs`, `TransfersController.cs` to pass `User.GetClientId()` to the repository, so the API keeps compiling. Until Task 4 wires up authentication these routes cannot get a client id, so HTTP tests in `WalletApiTests` are expected to fail between Task 3 and Task 4. Repository-level tests must pass.
- Test: `tests/Wallet.IntegrationTests/WalletOwnershipTests.cs`

**Interfaces:**
- Consumes: `TestStore`, `CreateStoreAsync` (Task 2).
- Produces: every `IWalletRepository` method gains `long clientId` as its **first** parameter, for example:

```csharp
Task<WalletAccount> CreateWalletAsync(long clientId, string userId, string? metadata = null, CancellationToken ct = default);
Task<TransferReceipt> TransferAsync(long clientId, Guid sourcePublicId, Guid destinationPublicId, TransferRequest request, DateTime asOfUtc, CancellationToken ct = default);
```

- `EventIdConflictException(Guid eventId)` in `Wallet.Core.Errors`, mapped from procedure error `50003`.
- `WalletClaims.ClientId = "wallet:client_id"` and `ClaimsPrincipal.GetClientId() -> long` in `src/Wallet.Api/Auth/WalletClaims.cs` (parses the claim, throws `InvalidOperationException` when it is missing).

- [ ] **Step 1: Write the failing tests** in `WalletOwnershipTests.cs`, with stores A and B:
  - `Other_store_cannot_get_balances_credit_debit_or_read_statement`: a wallet of A, every call with B's client id. `GetWalletAsync` returns `null`, `GetBalancesAsync` returns empty, `CreditAsync`, `DebitAsync` and `GetStatementAsync` throw `WalletNotFoundException`. Then A's balance is unchanged.
  - `Transfer_across_stores_is_not_found_and_moves_no_money`: A's wallet with 10 USD, B's wallet, `TransferAsync(A.ClientId, ...)` throws `WalletNotFoundException`. Both balances unchanged.
  - `Event_id_used_by_another_store_is_a_conflict`: A credits with event E. B credits its own wallet with E: `EventIdConflictException`, and nothing in the exception message contains A's wallet id or amount. Same for a debit with E by B.
  - `Deleted_own_wallet_is_still_not_found`: soft-delete one of A's wallets with an `UPDATE` on the migration connection, then A gets `null` / `WalletNotFoundException`.
  - `Wallet_app_cannot_insert_wallets_directly`: skip unless `RuntimeIsWalletApp`, a raw `INSERT dbo.wallets` on the runtime connection throws `SqlException` with `Number == 229`, and `CreateWalletAsync` still works.
- [ ] **Step 2: Run** `dotnet test tests/Wallet.IntegrationTests --filter WalletOwnershipTests`. Expected: build fails on the new `clientId` parameter.
- [ ] **Step 3: Write migration 010.** Add `usp_CreateWallet (@client_id, @user_id, @metadata)` returning the same columns `CreateWalletAsync` reads today. `CREATE OR ALTER` `usp_CreditWallet`, `usp_DebitWallet` and `usp_GetWalletStatement` with a new `@client_id BIGINT` parameter. The wallet lookup adds `AND client_id = @client_id`. In the replay paths (fast path and `CATCH`), an existing `event_id` whose row belongs to a wallet of another client throws `50003` with the message `'Event id already used.'`. Start from the procedure text as #21 left it. Grant `EXECUTE` on `usp_CreateWallet` and `REVOKE INSERT ON dbo.wallets FROM wallet_app`.
- [ ] **Step 4: Implement** the `clientId` parameter in `WalletRepository`: `CreateWalletAsync` calls `usp_CreateWallet`, `GetWalletAsync`, `GetBalancesAsync` and `LockWalletsInOrderAsync` filter on `client_id = @client_id`, the procedure calls pass `@client_id`. `TransferAsync` checks the lock found both rows (for example `SELECT COUNT(*)` with `UPDLOCK, HOLDLOCK` for the two ids and the client) and throws `WalletNotFoundException` before any debit if not. Map `50003` to `EventIdConflictException`. Update the existing tests to pass a store's `ClientId`.
- [ ] **Step 5: Run** the repository-level integration tests (`--filter "FullyQualifiedName!~WalletApiTests"`). Expected: all pass, including the transfer deadlock stress test. `WalletApiTests` fails until Task 4.
- [ ] **Step 6: Commit** `Enforce wallet ownership by client in SQL (#20)`.

---

### Task 4: Authentication handler, policies and the HTTP tests

**Files:**
- Create: `src/Wallet.Api/Auth/ApiKeyAuthenticationHandler.cs`, `src/Wallet.Api/Auth/WalletClaims.cs`, `src/Wallet.Api/Auth/AuthServiceCollectionExtensions.cs`
- Modify: `src/Wallet.Api/Program.cs` (call `AddApiKeyAuth()`, add `app.UseAuthentication()` before `UseAuthorization()`, Swagger security definition for the header)
- Modify: `WalletsController.cs`, `TransfersController.cs` (`[Authorize(Policy = WalletClaims.StorePolicy)]`, pass `User.GetClientId()`, map `EventIdConflictException` to 409 ProblemDetails with title `"Event id already used"`)
- Modify: `HealthController.cs` (`[AllowAnonymous]`)
- Modify: `DatabaseFixture.cs` (`HttpClient CreateClient(string? apiKey)` sets `X-Api-Key` when not null), `WalletApiTests.cs` (use a store key)
- Modify: `src/Wallet.Api/Wallet.Api.http` (send the header from a `@apiKey` variable)
- Test: `tests/Wallet.IntegrationTests/AuthenticationTests.cs`

**Interfaces:**
- Consumes: `IApiKeyRepository.GetForAuthAsync`, `ApiKeyFormat.TryParse` and `Matches`.
- Produces:

```csharp
namespace Wallet.Api.Auth;
public static class WalletClaims
{
    public const string Scheme = "ApiKey";
    public const string ClientId = "wallet:client_id";
    public const string ClientPublicId = "wallet:client_public_id";
    public const string KeyId = "wallet:key_id";
    public const string StorePolicy = "Store";
    public const string AdminPolicy = "Admin";
    public const string StoreRole = "store";   // ClaimTypes.Role value
    public const string AdminRole = "admin";
    public static long GetClientId(this ClaimsPrincipal user);
}
public static IServiceCollection AddApiKeyAuth(this IServiceCollection services);
```

- [ ] **Step 1: Write the failing tests** in `AuthenticationTests.cs`:
  - `Health_works_without_a_key`: `GET /health` with no key returns 200.
  - `Missing_or_bad_keys_get_401` as a `[Theory]` over: no header, `"nonsense"`, a well-formed key with a random id, a store's real key id with a random secret, a revoked key. Each returns 401, has a `WWW-Authenticate` header with value `ApiKey`, and all bodies are equal.
  - `Odd_header_values_get_401`: the header sent twice, a valid key with spaces around it, `"WSK_..."` and a 10,000-char value. Each returns 401, never 500.
  - `Admin_key_cannot_use_wallet_routes`: admin key on `POST /wallets` and `POST /transfers` returns 403.
  - `Store_cannot_see_another_stores_wallet`: B's key on `GET /wallets/{A's wallet}` and `/balances`, `/statement`, `/credits`, `/debits` returns 404.
  - `Transfer_across_stores_returns_404_and_moves_no_money` over HTTP.
  - `Event_id_reused_by_another_store_returns_409` over HTTP, and the body does not contain A's wallet id.
  - `Any_new_route_is_locked_by_default`: enumerate `EndpointDataSource` endpoints from `_fixture.Services`. Every endpoint except the two health routes has authorization metadata with a non-anonymous policy (fallback included), or the test fails with the route name.
- [ ] **Step 2: Run** `dotnet test tests/Wallet.IntegrationTests --filter AuthenticationTests`. Expected: failures (200s where 401 and 403 are expected).
- [ ] **Step 3: Implement** the handler: read exactly one `X-Api-Key` value (more than one, or none, is a failure), `TryParse`, `GetForAuthAsync`, reject when null, revoked or `!Matches`. On success add claims `ClientId`, `ClientPublicId`, `KeyId` and `ClaimTypes.Role`. Override `HandleChallengeAsync` to write 401 with `WWW-Authenticate: ApiKey` and one fixed ProblemDetails body. Log failures at Information with the key id when it parsed, never the raw value. `AddApiKeyAuth` registers the scheme as default, the two role policies and a fallback policy `RequireAuthenticatedUser()`.
- [ ] **Step 4: Update** the controllers, the fixture and `WalletApiTests`, `Program.cs` and the `.http` file.
- [ ] **Step 5: Run** the full solution test suite. Expected: all pass.
- [ ] **Step 6: Commit** `Add API key authentication handler and policies (#20)`.

---

### Task 5: Admin endpoints

**Files:**
- Create: `src/Wallet.Api/Controllers/AdminController.cs`, `src/Wallet.Api/Contracts/AdminContracts.cs`
- Test: `tests/Wallet.IntegrationTests/AdminApiTests.cs`

**Interfaces:**
- Consumes: `IApiKeyRepository` (Task 2), `WalletClaims.AdminPolicy` (Task 4), `BootstrapAdminKeyAsync` (Task 2).
- Produces: routes from the spec's Admin endpoints table, controller `[Route("admin")]`, `[Authorize(Policy = WalletClaims.AdminPolicy)]`. DTOs:

```csharp
public sealed record CreateClientRequest([Required, StringLength(200, MinimumLength = 1)] string Name, [Required] string Role); // "store" | "admin"
public sealed record ClientResponse(Guid ClientId, string Name, string Role, DateTime CreatedAtUtc);
public sealed record ApiKeyResponse(Guid KeyId, DateTime CreatedAtUtc, DateTime? RevokedAtUtc);
public sealed record IssuedApiKeyResponse(Guid KeyId, DateTime CreatedAtUtc, string ApiKey);
```

- Status codes: `POST /admin/clients` 201, `GET` 200, `POST /admin/clients/{clientId}/keys` 201, `DELETE /admin/keys/{keyId}` 204. Unknown role string 400.

- [ ] **Step 1: Write the failing tests** in `AdminApiTests.cs`, each using a fresh bootstrap admin key:
  - `Admin_creates_store_issues_key_and_store_key_works`: create a store, issue a key, use it on `POST /wallets` (201).
  - `Listed_keys_never_contain_the_raw_key_or_hash`: the raw JSON of `GET /admin/clients/{id}/keys` does not contain the issued raw key, its secret hex or the word `hash`.
  - `Revoked_key_is_rejected_on_the_next_request`.
  - `Two_active_keys_both_work` (rotation).
  - `Admin_can_revoke_its_own_key`: revoke returns 204, the next call with that key returns 401.
  - `Duplicate_client_name_returns_409`.
  - `Unknown_client_or_key_returns_404`: issue and list keys for a random client id, revoke a random key id.
  - `Store_key_cannot_reach_admin_routes`: 403 on each admin route.
  - `Unknown_role_returns_400`.
- [ ] **Step 2: Run** `dotnet test tests/Wallet.IntegrationTests --filter AdminApiTests`. Expected: 404s from missing routes.
- [ ] **Step 3: Implement** `AdminController` and the DTOs. Map `DuplicateClientNameException` to 409, `ClientNotFoundException` and `ApiKeyNotFoundException` to 404. Log issue and revoke with the admin's client public id and the key id.
- [ ] **Step 4: Run** the full solution test suite. Expected: all pass.
- [ ] **Step 5: Commit** `Add admin endpoints for clients and keys (#20)`.

---

### Task 6: Wallet.Agent sends its key

**Files:**
- Modify: `src/Wallet.Agent/Program.cs`
- Test: `tests/Wallet.Agent.Tests/WalletApiClientTests.cs`, `tests/Wallet.Agent.Tests/FakeHttpMessageHandler.cs`

**Interfaces:**
- Consumes: `X-Api-Key` header name (Global Constraints).
- Produces: env var `WALLET_API_KEY`, read next to `WALLET_API_BASE_URL`. My call: an env var matches how the agent already reads its settings, in place of the spec's example `WalletApi:ApiKey`. When it is missing the agent fails at startup with a clear message.

- [ ] **Step 1: Write the failing test** `Requests_carry_the_api_key_header`: `FakeHttpMessageHandler` records the last request. Build the `HttpClient` through a new `internal static void ConfigureWalletApi(HttpClient client, Uri baseUrl, string apiKey)` in `Program.cs` (exposed to the test project with `InternalsVisibleTo`), call `GetBalances` and assert the request had `X-Api-Key` equal to the configured key.
- [ ] **Step 2: Run** `dotnet test tests/Wallet.Agent.Tests`. Expected: build fails, `ConfigureWalletApi` is missing.
- [ ] **Step 3: Implement** `ConfigureWalletApi` (sets `BaseAddress` and adds the default header) and use it in `AddHttpClient("WalletApi", ...)`.
- [ ] **Step 4: Run** `dotnet test tests/Wallet.Agent.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** `Send the store API key from Wallet.Agent (#20)`.

---

### Task 7: Docs

**Files:**
- Create: `docs/adr/0003-api-key-auth.md` (context, the three approaches and the three admin options from the spec, the decision, consequences)
- Modify: `docs/schema.md` (`api_clients`, `api_keys`, `wallets.client_id`, the grants after migration 010)
- Modify: `README.md` (a short "Authentication" section)

- [ ] **Step 1: Write the README section.** It shows:
  - how to get the first admin key: `docker compose exec sqlserver /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -d WalletDb -Q "EXEC dbo.usp_BootstrapAdminKey"`
  - creating a store and a key with `curl` against `/admin`
  - calling a wallet route with `X-Api-Key`
  - that the raw key is shown once and how to rotate
  - that the agent needs `WALLET_API_KEY`
- [ ] **Step 2: Verify** the bootstrap command works against the running container and the `curl` calls return 201, then run `dotnet build` and `dotnet test`.
- [ ] **Step 3: Commit** `Document API key authentication (#20)`.

---

## Finish

- [ ] Push `feature/api-key-auth` and open a PR to `main` that closes #20. CI must pass.
