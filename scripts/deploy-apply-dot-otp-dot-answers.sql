-- DOT's answers (Dec 2026) for the existing dototp row: Zain Cash opId 215 -> 132, UWallet OTP valid 5 minutes,
-- no staging (test mode off). Changes a value only while it still has the old one, so an admin's own edit is kept.
--   sqlcmd -b -I -f 65001 -i deploy-apply-dot-otp-dot-answers.sql   (plus server / login / database options)

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

DECLARE @json nvarchar(max) = (SELECT [AdditionalConfigJson] FROM [commerce].[PaymentGatewayConfigurations] WHERE [GatewayKey] = N'dototp');

IF @json IS NOT NULL AND ISJSON(@json) = 1
BEGIN
    DECLARE @i int, @path nvarchar(100);

    SELECT @i = CAST([key] AS int) FROM OPENJSON(@json, '$.wallets') WHERE JSON_VALUE([value], '$.key') = N'zaincash-jo' AND JSON_VALUE([value], '$.opId') = N'215';
    IF @i IS NOT NULL
    BEGIN
        SET @path = CONCAT(N'$.wallets[', @i, N'].opId');
        SET @json = JSON_MODIFY(@json, @path, 132);
    END;

    SET @i = NULL;
    SELECT @i = CAST([key] AS int) FROM OPENJSON(@json, '$.wallets') WHERE JSON_VALUE([value], '$.key') = N'uwallet-jo' AND JSON_VALUE([value], '$.otpValiditySeconds') = N'60';
    IF @i IS NOT NULL
    BEGIN
        SET @path = CONCAT(N'$.wallets[', @i, N'].otpValiditySeconds');
        SET @json = JSON_MODIFY(@json, @path, 300);
    END;

    UPDATE [commerce].[PaymentGatewayConfigurations]
    SET [AdditionalConfigJson] = @json, [IsTestMode] = 0, [ModifiedOnUtc] = SYSDATETIMEOFFSET()
    WHERE [GatewayKey] = N'dototp' AND ([AdditionalConfigJson] <> @json OR [IsTestMode] = 1);
END;

COMMIT TRANSACTION;
GO
