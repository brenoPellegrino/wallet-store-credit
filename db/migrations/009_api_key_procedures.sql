-- Migration 009: stored procedures for API clients and keys.
--
-- wallet_app gets EXECUTE on these procedures and no grant at all on api_clients or api_keys.
-- usp_BootstrapAdminKey is the exception: it is not granted to wallet_app. An operator runs it
-- under the privileged login to mint an admin key, so nothing that reaches the API can create an
-- admin key without already holding one. It can be run again at any time, which is also the
-- recovery path if every admin key gets revoked.
--
-- Custom errors: 50010 duplicate client name, 50011 client not found, 50012 key not found,
-- 50013 a client named admin exists with a role other than admin.

-- The auth handler calls this on every request. It looks the key up by its public id only.
CREATE OR ALTER PROCEDURE dbo.usp_GetApiKeyForAuth
    @key_public_id UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    SELECT c.client_id,
           c.public_id AS client_public_id,
           c.role,
           k.secret_hash,
           CAST(CASE WHEN k.revoked_at_utc IS NULL THEN 0 ELSE 1 END AS BIT) AS is_revoked
    FROM dbo.api_keys AS k
    INNER JOIN dbo.api_clients AS c ON c.client_id = k.client_id
    WHERE k.public_id = @key_public_id;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_CreateApiClient
    @name NVARCHAR(100),
    @role TINYINT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRY
        INSERT dbo.api_clients (name, role) VALUES (@name, @role);
    END TRY
    BEGIN CATCH
        -- 2601 and 2627 are unique index and unique constraint violations on the name.
        IF ERROR_NUMBER() IN (2601, 2627)
            THROW 50010, 'A client with this name already exists.', 1;

        THROW;
    END CATCH

    -- Selected after the TRY block so a duplicate error reaches the caller before any result set.
    SELECT public_id, name, role, created_at_utc
    FROM dbo.api_clients
    WHERE client_id = SCOPE_IDENTITY();
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_ListApiClients
AS
BEGIN
    SET NOCOUNT ON;

    SELECT public_id, name, role, created_at_utc
    FROM dbo.api_clients
    ORDER BY client_id;
END
GO

-- The caller generates the secret and sends only its SHA-256 hash.
CREATE OR ALTER PROCEDURE dbo.usp_IssueApiKey
    @client_public_id UNIQUEIDENTIFIER,
    @secret_hash      BINARY(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @client_id BIGINT =
    (
        SELECT client_id FROM dbo.api_clients WHERE public_id = @client_public_id
    );

    IF @client_id IS NULL
        THROW 50011, 'Client not found.', 1;

    INSERT dbo.api_keys (client_id, secret_hash)
    OUTPUT inserted.public_id AS key_id, @client_public_id AS client_public_id,
           inserted.created_at_utc, inserted.revoked_at_utc
    VALUES (@client_id, @secret_hash);
END
GO

-- Metadata only. The hash is never returned.
CREATE OR ALTER PROCEDURE dbo.usp_ListApiKeys
    @client_public_id UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @client_id BIGINT =
    (
        SELECT client_id FROM dbo.api_clients WHERE public_id = @client_public_id
    );

    IF @client_id IS NULL
        THROW 50011, 'Client not found.', 1;

    SELECT k.public_id AS key_id, @client_public_id AS client_public_id,
           k.created_at_utc, k.revoked_at_utc
    FROM dbo.api_keys AS k
    WHERE k.client_id = @client_id
    ORDER BY k.key_id;
END
GO

-- Revoking an already revoked key is a no-op and keeps the first revocation time.
CREATE OR ALTER PROCEDURE dbo.usp_RevokeApiKey
    @key_public_id UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF NOT EXISTS (SELECT 1 FROM dbo.api_keys WHERE public_id = @key_public_id)
        THROW 50012, 'API key not found.', 1;

    UPDATE dbo.api_keys
    SET revoked_at_utc = SYSUTCDATETIME()
    WHERE public_id = @key_public_id
      AND revoked_at_utc IS NULL;
END
GO

-- Operator only. Generates the secret in SQL because it runs without the API.
CREATE OR ALTER PROCEDURE dbo.usp_BootstrapAdminKey
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRANSACTION;

    DECLARE @client_id BIGINT, @role TINYINT;

    SELECT @client_id = client_id, @role = role
    FROM dbo.api_clients WITH (UPDLOCK, HOLDLOCK)
    WHERE name = N'admin';

    IF @client_id IS NOT NULL AND @role <> 2
        THROW 50013, 'A client named admin exists but is not an admin client.', 1;

    IF @client_id IS NULL
    BEGIN
        INSERT dbo.api_clients (name, role) VALUES (N'admin', 2);
        SET @client_id = SCOPE_IDENTITY();
    END

    DECLARE @secret VARBINARY(32) = CRYPT_GEN_RANDOM(32);
    DECLARE @key_public_id UNIQUEIDENTIFIER = NEWID();

    INSERT dbo.api_keys (public_id, client_id, secret_hash)
    VALUES (@key_public_id, @client_id, HASHBYTES('SHA2_256', @secret));

    COMMIT TRANSACTION;

    SELECT 'wsk_' + REPLACE(LOWER(CONVERT(CHAR(36), @key_public_id)), '-', '')
           + '_' + LOWER(CONVERT(VARCHAR(64), @secret, 2)) AS api_key;
END
GO

GRANT EXECUTE ON dbo.usp_GetApiKeyForAuth TO wallet_app;
GRANT EXECUTE ON dbo.usp_CreateApiClient  TO wallet_app;
GRANT EXECUTE ON dbo.usp_ListApiClients   TO wallet_app;
GRANT EXECUTE ON dbo.usp_IssueApiKey      TO wallet_app;
GRANT EXECUTE ON dbo.usp_ListApiKeys      TO wallet_app;
GRANT EXECUTE ON dbo.usp_RevokeApiKey     TO wallet_app;
GO
