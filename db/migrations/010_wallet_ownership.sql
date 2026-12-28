-- Migration 010: every wallet path is scoped to the calling client (issue #20).
--
-- Each wallet belongs to one api_clients row (migration 008). From here on, every path that turns a
-- wallet public_id into a wallet row also filters on the calling client_id. A wallet of another
-- client looks exactly like a wallet that does not exist: the procedures throw the same 50001.
--
-- Event ids stay unique across the whole ledger. An event id that another store already used is a
-- conflict (50003) by the rules of migration 007: the stored row sits on a wallet of the other
-- client, so it never matches the caller's wallet. The error message names no wallet, amount or
-- client, so nothing about the other store leaks.
--
-- Wallet creation moves from a hand-written INSERT to usp_CreateWallet. wallet_app loses INSERT on
-- dbo.wallets, so every runtime write now goes through a procedure. The temporary default
-- DF_wallets_client_id from migration 008 is dropped, so a wallet can never land in the legacy
-- client by accident.
--
-- Shipped migrations are immutable, so the money procedures are redefined here with CREATE OR ALTER.
-- usp_CreditWallet and usp_DebitWallet start from the text of migration 007 and only add @client_id.

CREATE OR ALTER PROCEDURE dbo.usp_CreateWallet
    @client_id BIGINT,
    @user_id   NVARCHAR(100),
    @metadata  NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    INSERT dbo.wallets (client_id, user_id, metadata)
    OUTPUT inserted.public_id, inserted.user_id, inserted.metadata,
           inserted.created_at_utc, inserted.deleted_at_utc
    VALUES (@client_id, @user_id, @metadata);
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_CreditWallet
    @client_id        BIGINT,
    @wallet_public_id UNIQUEIDENTIFIER,
    @event_id         UNIQUEIDENTIFIER,
    @amount           DECIMAL(19, 4),
    @currency         CHAR(3),
    @is_refundable    BIT,
    @expiration_date  DATETIME2(3) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @wallet_id BIGINT =
    (
        SELECT wallet_id
        FROM dbo.wallets
        WHERE public_id = @wallet_public_id
          AND client_id = @client_id
          AND deleted_at_utc IS NULL
    );

    IF @wallet_id IS NULL
        THROW 50001, 'Wallet not found or has been deleted.', 1;

    -- Fast idempotency path: this event was already applied. It is a replay only when the stored
    -- credit is the same request (same wallet, amount, currency, refundable flag and expiration).
    -- The same event id with anything different is a conflict, never a silent replay.
    IF EXISTS (SELECT 1 FROM dbo.wallet_credits WHERE event_id = @event_id)
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.wallet_credits
        WHERE event_id = @event_id
          AND wallet_id = @wallet_id
          AND amount = @amount
          AND currency = @currency
          AND is_refundable = @is_refundable
          AND (expiration_date = @expiration_date OR (expiration_date IS NULL AND @expiration_date IS NULL)))
            THROW 50003, 'Event id already used for a different operation.', 1;

        SELECT credit_id, event_id, amount, currency, is_refundable,
               expiration_date, created_at_utc, CAST(1 AS BIT) AS replayed
        FROM dbo.wallet_credits
        WHERE event_id = @event_id;
        RETURN;
    END

    BEGIN TRY
        INSERT dbo.wallet_credits (wallet_id, event_id, amount, currency, is_refundable, expiration_date)
        VALUES (@wallet_id, @event_id, @amount, @currency, @is_refundable, @expiration_date);

        SELECT credit_id, event_id, amount, currency, is_refundable,
               expiration_date, created_at_utc, CAST(0 AS BIT) AS replayed
        FROM dbo.wallet_credits
        WHERE credit_id = SCOPE_IDENTITY();
    END TRY
    BEGIN CATCH
        -- 2601/2627: a racing request inserted the same event_id first. It is a replay only when the
        -- winning credit is the same request, otherwise a conflict.
        IF ERROR_NUMBER() IN (2601, 2627)
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM dbo.wallet_credits
            WHERE event_id = @event_id
              AND wallet_id = @wallet_id
              AND amount = @amount
              AND currency = @currency
              AND is_refundable = @is_refundable
              AND (expiration_date = @expiration_date OR (expiration_date IS NULL AND @expiration_date IS NULL)))
                THROW 50003, 'Event id already used for a different operation.', 1;

            SELECT credit_id, event_id, amount, currency, is_refundable,
                   expiration_date, created_at_utc, CAST(1 AS BIT) AS replayed
            FROM dbo.wallet_credits
            WHERE event_id = @event_id;
        END
        ELSE
            THROW;
    END CATCH
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_DebitWallet
    @client_id        BIGINT,
    @wallet_public_id UNIQUEIDENTIFIER,
    @event_id         UNIQUEIDENTIFIER,
    @amount           DECIMAL(19, 4),
    @currency         CHAR(3),
    @kind             TINYINT,
    @now_utc          DATETIME2(3)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Serialize debits on this wallet by taking an update lock on its row (the row is a gate,
        -- it is not modified). Debits on other wallets are unaffected.
        DECLARE @wallet_id BIGINT;
        SELECT @wallet_id = wallet_id
        FROM dbo.wallets WITH (UPDLOCK, HOLDLOCK)
        WHERE public_id = @wallet_public_id AND client_id = @client_id AND deleted_at_utc IS NULL;

        IF @wallet_id IS NULL
            THROW 50001, 'Wallet not found or has been deleted.', 1;

        -- Idempotency: this event was already applied, return the original debit unchanged. It is a
        -- replay only when the stored debit is the same request (same wallet, amount, currency and
        -- kind). The same event id with anything different is a conflict, never a silent replay.
        DECLARE @debit_id BIGINT = (SELECT debit_id FROM dbo.wallet_debits WHERE event_id = @event_id);
        IF @debit_id IS NOT NULL
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM dbo.wallet_debits
                           WHERE debit_id = @debit_id AND wallet_id = @wallet_id AND amount = @amount
                             AND currency = @currency AND kind = @kind)
                THROW 50003, 'Event id already used for a different operation.', 1;

            SELECT debit_id, event_id, amount, currency, kind, created_at_utc, CAST(1 AS BIT) AS replayed
            FROM dbo.wallet_debits WHERE debit_id = @debit_id;

            SELECT credit_id, amount
            FROM dbo.wallet_debit_allocations WHERE debit_id = @debit_id ORDER BY allocation_id;

            COMMIT TRANSACTION;
            RETURN;
        END

        -- Work out how much to take from each candidate bag. before_sum is the available amount in
        -- the bags ahead of this one in spend order; a bag is used only while the bags before it have
        -- not already covered the debit, and it gives the smaller of its available amount and what is
        -- still left to cover.
        DECLARE @allocations TABLE (ord INT PRIMARY KEY, credit_id BIGINT NOT NULL, amount DECIMAL(19, 4) NOT NULL);

        ;WITH candidates AS
        (
            SELECT c.credit_id,
                   c.amount - ISNULL(a.spent, 0) AS available,
                   ROW_NUMBER() OVER (
                       ORDER BY CASE WHEN c.expiration_date IS NULL THEN 1 ELSE 0 END,
                                c.expiration_date,
                                c.credit_id) AS rn
            FROM dbo.wallet_credits c
            OUTER APPLY
            (
                SELECT SUM(al.amount) AS spent
                FROM dbo.wallet_debit_allocations al
                WHERE al.credit_id = c.credit_id
            ) a
            WHERE c.wallet_id = @wallet_id
              AND c.currency = @currency
              AND (c.expiration_date IS NULL OR c.expiration_date > @now_utc)
              AND (@kind <> 2 OR c.is_refundable = 1)
        ),
        available_bags AS
        (
            SELECT credit_id, available, rn
            FROM candidates
            WHERE available > 0
        ),
        running AS
        (
            SELECT credit_id,
                   available,
                   rn,
                   ISNULL(SUM(available) OVER (ORDER BY rn ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING), 0) AS before_sum
            FROM available_bags
        )
        INSERT INTO @allocations (ord, credit_id, amount)
        SELECT rn,
               credit_id,
               CASE WHEN @amount - before_sum >= available THEN available ELSE @amount - before_sum END
        FROM running
        WHERE before_sum < @amount;

        -- Did the bags cover the requested amount? If not, roll the whole debit back.
        IF (SELECT ISNULL(SUM(amount), 0) FROM @allocations) < @amount
            THROW 50002, 'Insufficient funds for this debit.', 1;

        INSERT dbo.wallet_debits (wallet_id, event_id, amount, currency, kind)
        VALUES (@wallet_id, @event_id, @amount, @currency, @kind);

        SET @debit_id = SCOPE_IDENTITY();

        -- ORDER BY ord so allocation_id follows spend order and the allocations read back oldest-first.
        INSERT dbo.wallet_debit_allocations (debit_id, credit_id, amount)
        SELECT @debit_id, credit_id, amount
        FROM @allocations
        ORDER BY ord;

        SELECT debit_id, event_id, amount, currency, kind, created_at_utc, CAST(0 AS BIT) AS replayed
        FROM dbo.wallet_debits WHERE debit_id = @debit_id;

        SELECT credit_id, amount
        FROM dbo.wallet_debit_allocations WHERE debit_id = @debit_id ORDER BY allocation_id;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;

        -- A racing duplicate slipped past the idempotency check and hit the unique index: report the
        -- debit that won as a replay rather than surfacing a key-violation error.
        IF ERROR_NUMBER() IN (2601, 2627)
        BEGIN
            DECLARE @winner BIGINT = (SELECT debit_id FROM dbo.wallet_debits WHERE event_id = @event_id);

            -- The wallet id was resolved before the failure, so the same-request check still applies.
            IF NOT EXISTS (SELECT 1 FROM dbo.wallet_debits
                           WHERE debit_id = @winner AND wallet_id = @wallet_id AND amount = @amount
                             AND currency = @currency AND kind = @kind)
                THROW 50003, 'Event id already used for a different operation.', 1;

            SELECT debit_id, event_id, amount, currency, kind, created_at_utc, CAST(1 AS BIT) AS replayed
            FROM dbo.wallet_debits WHERE debit_id = @winner;

            SELECT credit_id, amount
            FROM dbo.wallet_debit_allocations WHERE debit_id = @winner ORDER BY allocation_id;

            RETURN;
        END;

        THROW;
    END CATCH
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetWalletStatement
    @client_id        BIGINT,
    @wallet_public_id UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @wallet_id BIGINT =
    (
        SELECT wallet_id
        FROM dbo.wallets
        WHERE public_id = @wallet_public_id AND client_id = @client_id AND deleted_at_utc IS NULL
    );

    IF @wallet_id IS NULL
        THROW 50001, 'Wallet not found or has been deleted.', 1;

    SELECT entry_type, entry_id, event_id, amount, currency, kind, created_at_utc
    FROM
    (
        SELECT 'credit' AS entry_type, credit_id AS entry_id, event_id, amount, currency,
               CAST(NULL AS TINYINT) AS kind, created_at_utc
        FROM dbo.wallet_credits
        WHERE wallet_id = @wallet_id

        UNION ALL

        SELECT 'debit' AS entry_type, debit_id AS entry_id, event_id, amount, currency,
               kind, created_at_utc
        FROM dbo.wallet_debits
        WHERE wallet_id = @wallet_id
    ) movements
    ORDER BY created_at_utc, entry_type, entry_id;
END
GO

-- Wallet creation now goes through usp_CreateWallet, so new wallets must name their client.
IF EXISTS (SELECT 1 FROM sys.default_constraints WHERE name = N'DF_wallets_client_id')
    ALTER TABLE dbo.wallets DROP CONSTRAINT DF_wallets_client_id;
GO

-- wallet_app keeps SELECT on wallets for the hand-written reads, but writes only through procedures.
GRANT EXECUTE ON dbo.usp_CreateWallet TO wallet_app;
REVOKE INSERT ON dbo.wallets FROM wallet_app;
GO
