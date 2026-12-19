-- DOT OTP wallets (Jordan: Zain Cash / Orange Money / UWallet) - migration 20261219012105_AddDotOtpGateway.
-- Idempotent and all-or-nothing. Run BEFORE deploying the code. Contains Arabic text, so -f 65001 is required:
--   sqlcmd -b -I -f 65001 -i deploy-apply-dot-otp-gateway.sql   (plus server / login / database options)

-- PaymentAttempts has a filtered index: without this its ALTERs fail with Msg 1934 (sqlcmd defaults to OFF).
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
-- Any error rolls the whole script back and stops it.
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

IF COLUMNPROPERTY(OBJECT_ID('commerce.PaymentAttempts'), 'ExpectedAmount', 'Scale') = 2
BEGIN
    ALTER TABLE [commerce].[PaymentAttempts] ALTER COLUMN [ExpectedAmount] decimal(18,3) NOT NULL;
END;

IF COLUMNPROPERTY(OBJECT_ID('commerce.PaymentAttempts'), 'VerifiedAmount', 'Scale') = 2
BEGIN
    ALTER TABLE [commerce].[PaymentAttempts] ALTER COLUMN [VerifiedAmount] decimal(18,3) NULL;
END;

IF COL_LENGTH('commerce.PaymentAttempts', 'OtpExpiresOnUtc') IS NULL
BEGIN
    ALTER TABLE [commerce].[PaymentAttempts] ADD [OtpExpiresOnUtc] datetimeoffset NULL;
END;

IF COL_LENGTH('commerce.PaymentAttempts', 'OtpSendCount') IS NULL
BEGIN
    ALTER TABLE [commerce].[PaymentAttempts] ADD [OtpSendCount] int NOT NULL DEFAULT 0;
END;

IF NOT EXISTS (SELECT 1 FROM [commerce].[PaymentGatewayConfigurations] WHERE [GatewayKey] = N'dototp')
BEGIN
    INSERT INTO [commerce].[PaymentGatewayConfigurations]
        ([Id], [GatewayKey], [DisplayName], [IsEnabled], [IsTestMode], [BaseUrl], [AdditionalConfigJson], [ModifiedOnUtc], [CreatedOnUtc])
    VALUES
        ('40000000-0000-0000-0000-000000000005', N'dototp', N'DOT OTP Wallets', 0, 1, N'https://dot-jo.biz',
         N'{
  "otpMessage": "Your HAMBOX payment code is ##",
  "otpMessageAr": "رمز الدفع الخاص بك في HAMBOX هو ##",
  "wallets": [
    { "key": "zaincash-jo", "nameEn": "Zain Cash", "nameAr": "زين كاش", "opId": 215, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "minAmount": null, "otpValiditySeconds": 60, "msisdnPrefix": "962", "serviceId": null, "enabled": true },
    { "key": "orangemoney-jo", "nameEn": "Orange Money", "nameAr": "أورنج موني", "opId": 126, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "minAmount": 1.0, "otpValiditySeconds": 60, "msisdnPrefix": "962", "serviceId": null, "enabled": true },
    { "key": "uwallet-jo", "nameEn": "UWallet", "nameAr": "يو والت", "opId": 151, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "minAmount": null, "otpValiditySeconds": 60, "msisdnPrefix": "962", "serviceId": null, "enabled": true }
  ]
}',
         SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());
END;

-- Never record the migration unless the schema the code needs is really there.
IF COL_LENGTH('commerce.PaymentAttempts', 'OtpExpiresOnUtc') IS NULL
    OR COL_LENGTH('commerce.PaymentAttempts', 'OtpSendCount') IS NULL
    OR COLUMNPROPERTY(OBJECT_ID('commerce.PaymentAttempts'), 'ExpectedAmount', 'Scale') <> 3
    OR COLUMNPROPERTY(OBJECT_ID('commerce.PaymentAttempts'), 'VerifiedAmount', 'Scale') <> 3
BEGIN
    THROW 50001, 'DOT OTP schema is incomplete; nothing was applied.', 1;
END;

IF NOT EXISTS (
    SELECT 1 FROM [commerce].[__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219012105_AddDotOtpGateway')
BEGIN
    INSERT INTO [commerce].[__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261219012105_AddDotOtpGateway', N'10.0.9');
END;

COMMIT TRANSACTION;
GO
