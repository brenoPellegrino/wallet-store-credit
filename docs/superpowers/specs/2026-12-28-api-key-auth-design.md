# API key authentication for third-party stores: design

Status: draft, waiting for approval. Tracks issue #20.

Depends on issue #21 (transfer replay bug). That fix lands first and makes replays match on wallet, amount, currency and kind. This design builds on it.

## Intent

Today the wallet API has no authentication. Anyone who can reach it can create wallets, credit, debit and transfer between any two wallets.

The third parties are **stores**. A store creates wallets for its own customers, then credits and debits them. A store must never see or touch another store's wallets. Each store calls the API with an API key.

The project is a portfolio piece that shows SQL Server, ADO.NET and stored procedure depth. So the design keeps the security rules in SQL where it can (ownership filters, procedures, least-privilege grants), not only in C#.

## Goals

- Every request except `/health` needs a valid API key in the `X-Api-Key` header.
- Two roles: **store** and **admin**.
  - A store key can use the wallet and transfer endpoints, only for wallets that the store owns.
  - An admin key can manage stores and keys through `/admin/*` endpoints. It cannot call wallet or transfer routes directly, but it can issue store keys, so it is the most sensitive secret.
- A wallet belongs to the store that created it. Ownership comes from the key, never from the request body.
- Asking for a wallet the store does not own returns **404**, the same as a wallet that does not exist. The API never confirms that another store's wallet exists.
- Transfers only work between two wallets of the calling store. Otherwise 404.
- A store can hold several active keys, so it can rotate without downtime: issue a new key, switch, revoke the old one.
- Keys are stored hashed. The raw key is returned once, when it is issued, and never again.
- Revoking a key takes effect on the next request.
- Ownership is enforced in the SQL that resolves a wallet, so a missing check in a controller cannot leak data.
- Every runtime write goes through a stored procedure. `wallet_app` holds no INSERT, UPDATE or DELETE permission on any table.

## Non-goals

- End-user login (OAuth, OIDC, JWT for people).
- Cross-store transfers.
- Fine-grained scopes per key (for example read-only keys). The role is the only permission.
- Rate limiting and key expiry dates.
- Caching key lookups. Every request reads the database (see Constraints).
- An admin UI.

## Anti-goals

These would make the work a failure even if the tests pass:

- **Fail open.** A new endpoint that is reachable without a key because someone forgot an attribute.
- **Cross-store leaks of any kind**, including through error messages, status codes or idempotency replays.
- **A raw key in the database or in logs.**
- **A leaked admin key that can call wallet routes directly**, or a leaked store key that can create keys.

## Constraints

- .NET 10 Web API, raw ADO.NET, stored procedures. No ORM (ADR 0001).
- Migrations are immutable and numbered. New work goes in new migration files after `006`. Changed procedures use `CREATE OR ALTER` in a new migration.
- The API runs as the least-privilege `wallet_app` login (migration 006). New tables get no direct table grants for `wallet_app` unless a hand-written read needs one. Prefer `EXECUTE` on procedures.
- Money tables stay append-only. The only update allowed on the new key table is setting `revoked_at_utc`.
- No caching for now: a revoked key must stop working on the next request. A cache can be added later if latency needs it.
- `Wallet.Agent` calls this API and must keep working.

## Approaches considered

How the API checks the key on each request:

| Approach | Trade-off |
|---|---|
| **A. Custom ASP.NET Core authentication handler + authorization policies** | Idiomatic .NET. Works with `[Authorize]`, Swagger and `WebApplicationFactory` tests. A fallback policy makes every endpoint locked by default. A bit more framework code to learn. |
| B. Custom middleware that stores the client in `HttpContext.Items` | Easy to read, but it skips the authorization system. Roles become hand-written `if` checks, and a forgotten check opens a route silently. |
| C. An action filter attribute on each controller | The check sits next to the code it protects, but it is opt-in, so the default is open. |

**Picked: A.** B and C fail open, which is the main anti-goal.

How admins authenticate (chosen in the conversation):

| Option | Trade-off |
|---|---|
| **1. Admin keys are API keys with a role** | Same table, same handler. Rotation, revocation and audit for admins come for free. The first admin key comes from a bootstrap procedure run by hand. |
| 2. One admin secret in configuration | Simplest, but a single shared secret. Rotation needs a redeploy, there is no audit and it leaks easily. |
| 3. Real identity (Microsoft Entra ID, JWT) | Production grade, but a separate project that pulls focus away from SQL. |

**Picked: 1.**

## Decided design

### Data model

New tables (exact names and types are the builder's, within these rules):

- **`api_clients`**: one row per store or admin.
  - `client_id BIGINT IDENTITY` (internal PK), `public_id UNIQUEIDENTIFIER` (the id the admin API exposes), `name NVARCHAR` (unique), `role TINYINT` (1 = store, 2 = admin, with a CHECK), `created_at_utc`.
- **`api_keys`**: one row per issued key.
  - `key_id BIGINT IDENTITY` (internal PK), `public_id UNIQUEIDENTIFIER` (unique, also part of the raw key), `client_id` (FK to `api_clients`), `secret_hash BINARY(32)` (SHA-256 of the secret part), `created_at_utc`, `revoked_at_utc NULL`.
  - Never deleted. Revoking sets `revoked_at_utc`.

The role belongs to the **client**, not to the key. All keys of a client share its role.

Change to `wallets`:

- Add `client_id BIGINT` with an FK to `api_clients`. It becomes `NOT NULL` after the backfill below.
- Existing wallets get a seeded store client named `legacy`. The migration creates it. It has no keys until an admin issues one.

### Key format and hashing

- Raw key: `wsk_<key public id as 32 hex chars>_<secret as 64 hex chars>`. The secret is 32 random bytes.
- The database stores only `SHA-256(secret)`. A slow hash (bcrypt, PBKDF2) is not needed: 256 random bits cannot be guessed, so the fast hash is enough.
- Validation: parse the key, look up the row by key public id through a stored procedure, then compare the hash **in C# with `CryptographicOperations.FixedTimeEquals`**. A malformed key, an unknown id, a revoked key or a wrong hash all give the same 401 with no hint of which one failed.

### Stored procedures

| Procedure | Used by | Granted to `wallet_app` |
|---|---|---|
| `usp_CreateWallet` (`@client_id`, `@user_id`, `@metadata`, returns the new wallet) | `POST /wallets` | yes |
| `usp_GetApiKeyForAuth` (key public id → client id, client public id, role, secret hash, revoked flag) | auth handler, every request | yes |
| `usp_CreateApiClient` | `POST /admin/clients` | yes |
| `usp_ListApiClients` | `GET /admin/clients` | yes |
| `usp_IssueApiKey` (stores the hash, returns key metadata) | `POST /admin/clients/{id}/keys` | yes |
| `usp_ListApiKeys` (metadata only, never the hash) | `GET /admin/clients/{id}/keys` | yes |
| `usp_RevokeApiKey` | `DELETE /admin/keys/{id}` | yes |
| `usp_BootstrapAdminKey` | an operator, by hand | **no** |

`usp_BootstrapAdminKey` runs under the privileged migration login. It creates the built-in admin client if it is missing, issues a new admin key for it and returns the raw key once. It can be run again at any time. That is also the recovery path if every admin key gets revoked. `wallet_app` cannot run it, so nothing that reaches the API can mint an admin key without an admin key.

**Grants:** a new migration revokes `INSERT` on `dbo.wallets` from `wallet_app` (granted in migration 006). After this work `wallet_app` keeps only `SELECT` on the tables that hand-written reads use (`wallets`, `wallet_credits`, `wallet_debit_allocations`) and `EXECUTE` on the procedures in the table above, plus the three money procedures. It gets no grant at all on `api_clients` or `api_keys`.

Who generates the secret (C# with `RandomNumberGenerator` or SQL with `CRYPT_GEN_RANDOM`) is the builder's call. The bootstrap procedure must generate it in SQL, since it runs without the API.

### Ownership in the wallet SQL

Every path that turns a wallet `public_id` into a wallet row also filters on the calling `client_id`:

- `CreateWalletAsync`: calls `usp_CreateWallet` with `client_id` from the key, in place of today's hand-written INSERT.
- `GetWalletAsync`, `GetBalancesAsync` and the transfer row lock: `WHERE public_id = @public_id AND client_id = @client_id`.
- `usp_CreditWallet`, `usp_DebitWallet`, `usp_GetWalletStatement`: get a new `@client_id` parameter in a new migration (`CREATE OR ALTER`). A wallet of another client is reported as "wallet not found", the same error the procedures raise today.
- `IWalletRepository` methods take the client id as a parameter. The controllers read it from the authenticated user's claims.

**Idempotency must not leak across stores.** `event_id` is unique across the whole ledger today. If Store B sends an `event_id` that Store A already used, the API must not return Store A's receipt as a replay. The procedures check that a replayed event belongs to the same wallet. An `event_id` already used on a wallet of another client returns **409 Conflict** with a generic message that names no wallet, amount or client. Replays inside one store (same `event_id` with a different wallet, amount or operation, and transfer half-replays) are fixed by issue #21, which lands before this work.

### Authentication and authorization in the API

- `ApiKeyAuthenticationHandler : AuthenticationHandler<ApiKeyOptions>`, registered as scheme `ApiKey` and set as the default scheme.
- On success it builds a `ClaimsPrincipal` with claims for the internal client id, the client public id, the key public id and the role.
- Policies:
  - `Store`: role = store. Applied to `WalletsController` and `TransfersController`.
  - `Admin`: role = admin. Applied to the new `AdminController`.
- **Fallback policy: authenticated user required.** Every endpoint is locked unless it opts out. Only `HealthController` gets `[AllowAnonymous]`.
- Status codes:
  - missing or invalid key: **401**, with `WWW-Authenticate: ApiKey`
  - valid key, wrong role: **403**
  - wallet not owned by the caller: **404**
- All errors keep using ProblemDetails.
- Logs record the key public id and the client public id, never the raw key or the secret.

### Admin endpoints

| Method and route | What it does |
|---|---|
| `POST /admin/clients` | Create a client: `{ name, role }`. Returns the client's public id. |
| `GET /admin/clients` | List clients. |
| `POST /admin/clients/{clientId}/keys` | Issue a key. The response holds the raw key. It is the only time the raw key is shown. |
| `GET /admin/clients/{clientId}/keys` | List the client's keys: public id, created, revoked. Never the hash. |
| `DELETE /admin/keys/{keyId}` | Revoke a key. Revoking an already revoked key is a no-op that still returns success. |

Admins can create other admin clients. Disabling a whole client is out of scope: revoking all its keys has the same effect.

### Wallet.Agent

- The agent sends its own store key from configuration (for example `WalletApi:ApiKey`, set as a user secret or env var, never committed) as a default `X-Api-Key` header on the `WalletApi` HttpClient.
- The agent's `WalletId` in the request body stays as it is. The API now enforces that it belongs to the agent's store.
- Agent unit tests: the fake HTTP handler checks that the header is sent.

### Tests

The integration test fixture runs `usp_BootstrapAdminKey` with the migration login, then uses the admin key to create two stores (A and B) with a key each. These cases must be covered:

- no key, malformed key, unknown key, wrong secret, revoked key: 401
- `/health` without a key: 200
- store key on `/admin/*`: 403. Admin key on `/wallets` and `/transfers`: 403.
- Store A reads, credits, debits or gets the statement of Store B's wallet: 404
- transfer with one wallet from each store: 404, and no money moves
- a key issued, used, revoked, then rejected on the next request
- two active keys for one store both work (rotation)
- an `event_id` used by Store A, replayed by Store B: 409, and Store A's data is not in the response
- the raw key is never returned by the list endpoint
- `wallet_app` cannot INSERT into `dbo.wallets` directly (permission error), and creating a wallet through the API still works
- `wallet_app` cannot run `usp_BootstrapAdminKey` (permission error)

The existing integration tests start sending a store key. Their behavior should not change otherwise.

### Docs

- A new ADR: `docs/adr/0003-api-key-auth.md` with the approach choice above.
- `docs/schema.md`: the new tables and the `wallets.client_id` column.
- README: how to bootstrap the first admin key and call the API with a key.
- `src/Wallet.Api/Wallet.Api.http`: send the header.
- Swagger: an `X-Api-Key` security definition so the UI can send it.

## Calls made during review

These came up in the builder review. They are my calls, not decisions from the conversation:

- **Test isolation:** `WalletDb_Test` persists between runs, so the fixture creates store clients with unique names per run (for example a GUID suffix).
- **Bootstrap permission test:** when `WALLET_TEST_CONNECTION` is set, the API runs as the migration login, so the "`wallet_app` cannot run `usp_BootstrapAdminKey`" test is skipped in that mode.
- **Hashed bytes:** SQL and C# hash the same input: the 32 raw secret bytes, not the hex string. The hex form exists only inside the raw key.
- **README:** shows how to run `usp_BootstrapAdminKey` with `sqlcmd` inside the SQL Server container from `docker-compose.yml`.

## Left to the builder

- How to split the work into migrations (for example tables and backfill, then procedures, then grants).
- Exact column sizes and index choices (for example an index that covers `wallets` lookups by `public_id` and `client_id`).
- Where the secret is generated for the admin endpoint path.
- Request and response DTO shapes for the admin endpoints.
- How the client id is passed from controllers to the repository (a parameter, or a small `ICallerContext` service).
- How the test fixture shares the bootstrap admin key and the store keys between tests.
