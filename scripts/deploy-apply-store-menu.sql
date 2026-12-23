-- The store's menu (empty until an admin saves one) and "show although empty" on categories, off for every existing one.
-- Idempotent; run on production BEFORE deploying the code that reads them.
IF COL_LENGTH('catalog.Categories', 'ShowWhenEmpty') IS NULL
BEGIN
    ALTER TABLE [catalog].[Categories]
    ADD [ShowWhenEmpty] bit NOT NULL DEFAULT CAST(0 AS bit);
END;

IF OBJECT_ID(N'[catalog].[StoreMenuItems]', N'U') IS NULL
BEGIN
    CREATE TABLE [catalog].[StoreMenuItems] (
        [Id] uniqueidentifier NOT NULL,
        [Tab] nvarchar(20) NOT NULL,
        [ParentId] uniqueidentifier NULL,
        [SortOrder] int NOT NULL,
        [Kind] nvarchar(20) NOT NULL,
        [LabelEn] nvarchar(120) NULL,
        [LabelAr] nvarchar(120) NULL,
        [TextEn] nvarchar(300) NULL,
        [TextAr] nvarchar(300) NULL,
        [ImageUrl] nvarchar(500) NULL,
        [BackgroundColor] nvarchar(9) NULL,
        [TextColor] nvarchar(9) NULL,
        [CategoryId] uniqueidentifier NULL,
        [Filters] nvarchar(max) NULL,
        [Url] nvarchar(1000) NULL,
        [OpensTab] nvarchar(20) NULL,
        [FilterKey] nvarchar(80) NULL,
        [IsVisible] bit NOT NULL,
        [StartsOnUtc] datetimeoffset NULL,
        [EndsOnUtc] datetimeoffset NULL,
        [CreatedOnUtc] datetimeoffset NOT NULL,
        [ModifiedOnUtc] datetimeoffset NULL,
        CONSTRAINT [PK_StoreMenuItems] PRIMARY KEY ([Id])
    );
    CREATE INDEX [IX_StoreMenuItems_Tab_ParentId_SortOrder] ON [catalog].[StoreMenuItems] ([Tab], [ParentId], [SortOrder]);
END;

IF NOT EXISTS (
    SELECT 1 FROM [catalog].[__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222235036_StoreMenu')
BEGIN
    INSERT INTO [catalog].[__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261222235036_StoreMenu', N'10.0.9');
END;
