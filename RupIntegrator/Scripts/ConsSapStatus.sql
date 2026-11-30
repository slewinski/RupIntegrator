-- Uruchomić w bazie RupIntegrator z zainstalowanymi tabelami CONS, przed aktualizacją usług.
-- status = 2 oznacza udaną wysyłkę do SAP. sapStatus przechowuje późniejszą decyzję poczekalni:
-- 0 = oczekuje na rozstrzygnięcie, 1 = zaakceptowana, 2 = odrzucona.
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;
SET XACT_ABORT ON;

DECLARE @transferTable int = OBJECT_ID(N'dbo.ConsKartaTransfer', N'U');
IF @transferTable IS NULL
    THROW 50001, N'Brak tabeli dbo.ConsKartaTransfer. Sprawdź bazę i instalację usług CONS.', 1;

BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.ConsKartaTransfer', N'sapStatus') IS NULL
        ALTER TABLE dbo.ConsKartaTransfer ADD sapStatus tinyint NOT NULL
            CONSTRAINT DF_ConsKartaTransfer_sapStatus DEFAULT (0);

    IF COL_LENGTH(N'dbo.ConsKartaTransfer', N'sapStatusCheckedAtUtc') IS NULL
        ALTER TABLE dbo.ConsKartaTransfer ADD sapStatusCheckedAtUtc datetime2(0) NULL;

    -- Stare wiersze pozostają z datą NULL i są dostępne do pierwszego sprawdzenia.
    IF COL_LENGTH(N'dbo.ConsKartaTransfer', N'sapStatusNextCheckUtc') IS NULL
        ALTER TABLE dbo.ConsKartaTransfer ADD sapStatusNextCheckUtc datetime2(0) NULL
            CONSTRAINT DF_ConsKartaTransfer_sapStatusNextCheckUtc DEFAULT (SYSUTCDATETIME());

    IF COL_LENGTH(N'dbo.ConsKartaTransfer', N'sapStatusPollToken') IS NULL
        ALTER TABLE dbo.ConsKartaTransfer ADD sapStatusPollToken uniqueidentifier NULL;

    IF COL_LENGTH(N'dbo.ConsKartaTransfer', N'sapStatusResponse') IS NULL
        ALTER TABLE dbo.ConsKartaTransfer ADD sapStatusResponse nvarchar(max) NULL;

    IF COL_LENGTH(N'dbo.ConsKartaTransfer', N'sapStatusError') IS NULL
        ALTER TABLE dbo.ConsKartaTransfer ADD sapStatusError nvarchar(2000) NULL;

    IF COL_LENGTH(N'dbo.ConsKartaTransfer', N'retryOfTransferId') IS NULL
        ALTER TABLE dbo.ConsKartaTransfer ADD retryOfTransferId int NULL;

    -- Oddzielna kompilacja poleceń pozwala użyć kolumn dodanych powyżej bez rozdzielania transakcji.
    IF OBJECT_ID(N'dbo.CK_ConsKartaTransfer_sapStatus', N'C') IS NULL
        EXEC(N'ALTER TABLE dbo.ConsKartaTransfer WITH CHECK
            ADD CONSTRAINT CK_ConsKartaTransfer_sapStatus CHECK (sapStatus IN (0, 1, 2));');

    IF OBJECT_ID(N'dbo.FK_ConsKartaTransfer_retryOfTransferId', N'F') IS NULL
        EXEC(N'ALTER TABLE dbo.ConsKartaTransfer WITH CHECK
            ADD CONSTRAINT FK_ConsKartaTransfer_retryOfTransferId FOREIGN KEY (retryOfTransferId)
            REFERENCES dbo.ConsKartaTransfer (Id);');

    -- Jeden odrzucony transfer może mieć tylko jedno bezpośrednie ponowienie.
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @transferTable AND name = N'UX_ConsKartaTransfer_retryOfTransferId')
        EXEC(N'CREATE UNIQUE INDEX UX_ConsKartaTransfer_retryOfTransferId
            ON dbo.ConsKartaTransfer (retryOfTransferId) WHERE retryOfTransferId IS NOT NULL;');

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @transferTable AND name = N'IX_ConsKartaTransfer_StatusPoll')
        EXEC(N'CREATE INDEX IX_ConsKartaTransfer_StatusPoll
            ON dbo.ConsKartaTransfer (status, sapStatus, sapStatusNextCheckUtc, Id) INCLUDE (guidImport);');

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @transferTable AND name = N'IX_ConsKartaTransfer_SprawaStrona')
        EXEC(N'CREATE INDEX IX_ConsKartaTransfer_SprawaStrona
            ON dbo.ConsKartaTransfer (idSprawyWydzial, idStronyWydzial, Id) INCLUDE (status, consJobItemId);');

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
