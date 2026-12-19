-- Brings the catalog schema up to the deployed code. Two migrations were shipped without their SQL:
--   20260928225718_SyncCatalogModel               descriptions without the 2000-character limit
--   20261129120000_ProductParentSkuAndSortOrder   Products.ParentSku / SortOrder, Arabic option labels
-- Idempotent and all-or-nothing; only adds or widens columns, so no data is changed.
--   sqlcmd -b -I -i deploy-apply-catalog-schema-catch-up.sql   (plus server / login / database options)

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

IF COL_LENGTH('catalog.Products', 'DescriptionEn') <> -1
    ALTER TABLE [catalog].[Products] ALTER COLUMN [DescriptionEn] nvarchar(max) NOT NULL;
IF COL_LENGTH('catalog.Products', 'DescriptionAr') <> -1
    ALTER TABLE [catalog].[Products] ALTER COLUMN [DescriptionAr] nvarchar(max) NOT NULL;
IF COL_LENGTH('catalog.ProductDrafts', 'DescriptionEn') <> -1
    ALTER TABLE [catalog].[ProductDrafts] ALTER COLUMN [DescriptionEn] nvarchar(max) NOT NULL;
IF COL_LENGTH('catalog.ProductDrafts', 'DescriptionAr') <> -1
    ALTER TABLE [catalog].[ProductDrafts] ALTER COLUMN [DescriptionAr] nvarchar(max) NOT NULL;

IF COL_LENGTH('catalog.Products', 'ParentSku') IS NULL
    ALTER TABLE [catalog].[Products] ADD [ParentSku] nvarchar(100) NULL;
IF COL_LENGTH('catalog.Products', 'SortOrder') IS NULL
    ALTER TABLE [catalog].[Products] ADD [SortOrder] int NOT NULL DEFAULT 0;
IF COL_LENGTH('catalog.ProductOptionGroups', 'DisplayNameAr') IS NULL
    ALTER TABLE [catalog].[ProductOptionGroups] ADD [DisplayNameAr] nvarchar(200) NULL;
IF COL_LENGTH('catalog.ProductOptions', 'LabelAr') IS NULL
    ALTER TABLE [catalog].[ProductOptions] ADD [LabelAr] nvarchar(200) NULL;

-- Dynamic, so it compiles only after the column above exists.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_Products_ParentSku' AND [object_id] = OBJECT_ID('catalog.Products'))
    EXEC (N'CREATE UNIQUE INDEX [IX_Products_ParentSku] ON [catalog].[Products] ([ParentSku]) WHERE [ParentSku] IS NOT NULL;');

INSERT INTO [catalog].[__EFMigrationsHistory] ([MigrationId], [ProductVersion])
SELECT m.[Id], N'10.0.9'
FROM (VALUES (N'20260928225718_SyncCatalogModel'), (N'20261129120000_ProductParentSkuAndSortOrder')) AS m([Id])
WHERE NOT EXISTS (SELECT 1 FROM [catalog].[__EFMigrationsHistory] h WHERE h.[MigrationId] = m.[Id]);

COMMIT TRANSACTION;
GO
