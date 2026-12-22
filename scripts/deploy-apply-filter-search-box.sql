-- Optional search box inside a storefront filter, off for every existing one.
-- Idempotent; run on production BEFORE deploying the code that reads this column.
IF COL_LENGTH('catalog.CategoryFacetSettings', 'IsSearchable') IS NULL
BEGIN
    ALTER TABLE [catalog].[CategoryFacetSettings]
    ADD [IsSearchable] bit NOT NULL DEFAULT CAST(0 AS bit);
END;

IF NOT EXISTS (
    SELECT 1 FROM [catalog].[__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222220415_FilterSearchBox')
BEGIN
    INSERT INTO [catalog].[__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261222220415_FilterSearchBox', N'10.0.9');
END;
