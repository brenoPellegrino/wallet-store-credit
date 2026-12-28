# ADR 0003: API key authentication with roles

Status: accepted (issue #20)

## Context

The API had no authentication. Anyone who could reach it could create wallets and move money
between any two wallets.

The third parties are stores. A store creates wallets for its own customers, then credits and
debits them. A store must never see or touch another store's wallets. Each store calls the API
with an API key.

This is a portfolio project about SQL Server, ADO.NET and stored procedures. So the security rules
live in SQL where they can: ownership filters in the wallet procedures, procedures for every write
and least-privilege grants. They do not live only in C#.

Goals:

- Every route except `/health` and `/health/db` needs a valid `X-Api-Key` header.
- Two roles: `store` and `admin`. A store key reaches wallets and transfers, only for its own
  wallets. An admin key manages stores and keys under `/admin`. It cannot call wallet or transfer routes
  directly, but it can issue store keys, so it is the most sensitive secret.
- A wallet belongs to the store that created it. Ownership comes from the key, never from the
  request body. A wallet of another store looks exactly like a wallet that does not exist (404).
- A store can hold several active keys, so it can rotate without downtime.
- Keys are stored hashed. The raw key is shown once. Revoking a key works on the next request.
- No `INSERT`, `UPDATE` or `DELETE` on any table for the runtime login.

## Decision

### How the key is checked

Three approaches were considered.

| Approach | Trade-off |
|---|---|
| **A. Custom authentication handler and authorization policies** | Idiomatic .NET. Works with `[Authorize]`, Swagger and `WebApplicationFactory`. A fallback policy locks every route by default. |
| B. Middleware that puts the client in `HttpContext.Items` | Easy to read. It skips the authorization system, so roles become hand-written `if` checks. |
| C. An action filter on each controller | The check sits next to the code. It is opt-in, so the default is open. |

**We picked A.** B and C fail open: a route someone forgot to mark is reachable without a key.
With A, a fallback policy requires an authenticated user everywhere. Only `HealthController` opts
out with `[AllowAnonymous]`.

### How admins authenticate

| Option | Trade-off |
|---|---|
| **1. Admin keys are API keys with a role** | Same table and same handler. Rotation, revocation and audit come for free. The first admin key comes from a bootstrap procedure. |
| 2. One admin secret in configuration | Simplest. It is one shared secret, rotation needs a redeploy and there is no audit. |
| 3. Real identity (Entra ID, JWT) | Production grade. It is a separate project and pulls focus away from SQL. |

**We picked 1.** `usp_BootstrapAdminKey` runs under the privileged migration login. It creates the
`admin` client if needed, issues a key and returns the raw key once. `wallet_app` has no `EXECUTE`
on it, so nothing that reaches the API can mint an admin key without already holding one. It is
also the recovery path if every admin key is revoked.

### Keys and storage

- Raw key: `wsk_<key public id, 32 hex>_<secret, 64 hex>`. The secret is 32 random bytes.
- The database stores `SHA-256` of the 32 raw secret bytes in `BINARY(32)`. SQL and C# hash the
  bytes, never the hex text. A slow hash is not needed: 256 random bits cannot be guessed.
- The role belongs to the client (`api_clients.role`), not to the key.
- Keys are never deleted. Revoking sets `revoked_at_utc`, the only update on `api_keys`.
- The handler reads the key by its public id through `usp_GetApiKeyForAuth`. It compares the hash in
  C# with `CryptographicOperations.FixedTimeEquals`. There is no cache, so a revoked key stops
  working on the next request.
- A missing, malformed, unknown, wrong or revoked key all give the same 401 body. A valid key with
  the wrong role gives 403.

### Ownership in SQL

`wallets.client_id` is a foreign key to `api_clients`. Every path that turns a wallet `public_id`
into a row also filters on the caller's `client_id`. The procedures `usp_CreditWallet`,
`usp_DebitWallet` and `usp_GetWalletStatement` take a `@client_id` parameter. A wallet of another
client raises the same "wallet not found" error as a missing wallet.

An `event_id` is unique across the whole ledger. If store B reuses an `event_id` that store A
already used, the stored row sits on A's wallet, so it never matches B's request. The procedure
throws 50003 and the API returns a 409 with a generic message that names no wallet or client.

Wallet creation moved to `usp_CreateWallet`. Migration 010 revokes `INSERT` on `wallets` from
`wallet_app`. After it, `wallet_app` has `SELECT` on `wallets`, `wallet_credits` and
`wallet_debit_allocations`, plus `EXECUTE` on the procedures. It has no grant on `api_clients` or
`api_keys`.

Existing wallets were backfilled to a seeded store client named `legacy`, which has no keys until
an admin issues one.

## Consequences

- Every request makes one database round trip to check the key. If that becomes a cost, a short
  cache can be added later. The price is that a revocation would then take that long to apply.
- A new route is locked by default. Forgetting an attribute makes it unreachable for everyone, not
  open to everyone.
- An admin key cannot call wallet or transfer routes directly. It can issue store keys, so it is the
  most sensitive secret, and every issuance is logged. A leaked store key cannot create keys.
- Accepted risk: a leaked admin key can issue a store key for any client (including a legacy one)
  and then move money with it. The log of issuances is the way to spot this.
- The first admin key needs an operator with the migration login. This is intended.
- There are no per-key scopes, no key expiry and no rate limiting. The role is the only permission.
- `Wallet.Agent` must send a store key. It reads it from `WALLET_API_KEY`.
- The `/agent/chat` endpoints of `Wallet.Agent` have no authentication and call the API with the
  agent's store key. The agent must stay local or be protected. This is a follow-up.
