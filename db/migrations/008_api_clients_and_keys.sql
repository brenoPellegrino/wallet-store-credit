-- Migration 008: API clients, API keys and wallet ownership.
--
-- api_clients holds one row per store or admin. The role belongs to the client, so every key of a
-- client shares it (1 = store, 2 = admin). api_keys holds one row per issued key. Only the SHA-256
-- hash of the secret is stored, never the secret. Keys are never deleted: revoking one sets
-- revoked_at_utc, which is the only update this table ever gets.
--
-- Existing wallets are backfilled to a seeded store client named "legacy". It has no keys until an
-- admin issues one. After the backfill wallets.client_id becomes NOT NULL.

CREATE TABLE dbo.api_clients
(
    client_id       BIGINT           IDENTITY(1, 1) NOT NULL,
    public_id       UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_api_clients_public_id DEFAULT NEWSEQUENTIALID(),
    name            NVARCHAR(100)    NOT NULL,
    role            TINYINT          NOT NULL,
    created_at_utc  DATETIME2(3)     NOT NULL CONSTRAINT DF_api_clients_created_at DEFAULT SYSUTCDATETIME(),
    CONSTRAINT PK_api_clients PRIMARY KEY CLUSTERED (client_id),
    CONSTRAINT CK_api_clients_role CHECK (role IN (1, 2))
);

CREATE UNIQUE INDEX UQ_api_clients_public_id ON dbo.api_clients (public_id);
CREATE UNIQUE INDEX UQ_api_clients_name ON dbo.api_clients (name);
GO

CREATE TABLE dbo.api_keys
(
    key_id          BIGINT           IDENTITY(1, 1) NOT NULL,
    public_id       UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_api_keys_public_id DEFAULT NEWID(),
    client_id       BIGINT           NOT NULL,
    secret_hash     BINARY(32)       NOT NULL,
    created_at_utc  DATETIME2(3)     NOT NULL CONSTRAINT DF_api_keys_created_at DEFAULT SYSUTCDATETIME(),
    revoked_at_utc  DATETIME2(3)     NULL,
    CONSTRAINT PK_api_keys PRIMARY KEY CLUSTERED (key_id),
    CONSTRAINT FK_api_keys_client FOREIGN KEY (client_id) REFERENCES dbo.api_clients (client_id)
);

CREATE UNIQUE INDEX UQ_api_keys_public_id ON dbo.api_keys (public_id);
CREATE INDEX IX_api_keys_client_id ON dbo.api_keys (client_id);
GO

INSERT dbo.api_clients (name, role) VALUES (N'legacy', 1);
GO

ALTER TABLE dbo.wallets ADD client_id BIGINT NULL;
GO

UPDATE dbo.wallets
SET client_id = (SELECT client_id FROM dbo.api_clients WHERE name = N'legacy');
GO

ALTER TABLE dbo.wallets ALTER COLUMN client_id BIGINT NOT NULL;
ALTER TABLE dbo.wallets ADD CONSTRAINT FK_wallets_client FOREIGN KEY (client_id) REFERENCES dbo.api_clients (client_id);
GO

-- Temporary bridge: wallet creation still inserts without a client until it moves to usp_CreateWallet,
-- so new wallets fall back to the legacy client. The migration that adds usp_CreateWallet drops this
-- default. A default cannot hold a subquery, so the legacy client id is spliced in as a literal.
DECLARE @legacy_id BIGINT = (SELECT client_id FROM dbo.api_clients WHERE name = N'legacy');
DECLARE @sql NVARCHAR(200) = N'ALTER TABLE dbo.wallets ADD CONSTRAINT DF_wallets_client_id DEFAULT '
    + CONVERT(NVARCHAR(20), @legacy_id) + N' FOR client_id;';
EXEC sys.sp_executesql @sql;
GO

CREATE INDEX IX_wallets_client_public_id ON dbo.wallets (client_id, public_id);
GO
