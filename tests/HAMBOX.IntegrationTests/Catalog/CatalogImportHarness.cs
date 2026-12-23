using System.Text.Json;
using ClosedXML.Excel;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Application.Variants;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport.ValidateCatalogImport;
using HAMBOX.Modules.Catalog.Application.Features.BulkEdit;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Application.Features.Products.MergeProducts;
using HAMBOX.Modules.Catalog.Domain.BulkEdit;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Infrastructure.BulkEdit;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Packaging;
using HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;
using HAMBOX.Modules.Catalog.Infrastructure.Extensions;
using HAMBOX.Modules.Catalog.Infrastructure.History;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using HAMBOX.Modules.Catalog.Infrastructure.Services;
using HAMBOX.Modules.Suppliers.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>
/// Runs a real workbook through the real parser, validation and import job against SQL Server (LocalDB), whose unique
/// indexes and column lengths the in-memory provider does not enforce. One migrated database per test class.
/// </summary>
public sealed class CatalogImportHarness : IAsyncLifetime
{
    private readonly string _databaseName = $"HamboxImport_{Guid.NewGuid():N}";
    private readonly MemoryFileStorage _files = new();

    internal IFileStorage Files => _files;

    internal int StoredResults => _files.Keys.Count(k => k.StartsWith(CatalogImportResults.Folder, StringComparison.Ordinal));

    public async Task InitializeAsync()
    {
        await using var db = NewContext();
        await db.Database.MigrateAsync();
        await using var suppliers = NewSuppliers();
        await suppliers.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await using var db = NewContext();
        await db.Database.EnsureDeletedAsync();
    }

    private string ConnectionString => $"Server=(localdb)\\MSSQLLocalDB;Database={_databaseName};Trusted_Connection=True;TrustServerCertificate=True;";

    public SuppliersDbContext NewSuppliers() => new(
        new DbContextOptionsBuilder<SuppliersDbContext>()
            .UseSqlServer(ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "suppliers")).Options,
        new PlainCodeProtector());

    /// <summary>The same save pipeline as the running site, history included.</summary>
    internal CatalogDbContext NewContext(CatalogOperationContext? operation = null, Func<Task>? beforeSave = null) => new(
        new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlServer(ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "catalog").UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery))
            .AddInterceptors(CatalogInfrastructureExtensions.Interceptors(new Clock(), new Admin(), operation ?? new CatalogOperationContext()))
            .AddInterceptors(new BeforeSave(beforeSave))
            .Options,
        new PlainCodeProtector());

    /// <summary>Lets a test do something at the last moment before edited variants are saved.</summary>
    private sealed class BeforeSave(Func<Task>? act) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private Func<Task>? _act = act;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<HAMBOX.Modules.Catalog.Domain.Inventory.ProductVariant>().Any(e => e.State == EntityState.Modified) && Interlocked.Exchange(ref _act, null) is { } now)
            {
                await now();
            }

            return result;
        }
    }

    /// <summary>A Products workbook: each row maps a header to its cell. A header no row uses is not written at all.</summary>
    public static byte[] ProductSheet(params Dictionary<string, string>[] rows) => Sheet("Products", rows);

    public static byte[] Sheet(string name, params Dictionary<string, string>[] rows)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(name);
        var headers = rows.SelectMany(r => r.Keys).Distinct().ToList();
        for (var c = 0; c < headers.Count; c++)
        {
            sheet.Cell(1, c + 1).Value = headers[c];
            for (var r = 0; r < rows.Length; r++)
            {
                sheet.Cell(r + 2, c + 1).Value = rows[r].GetValueOrDefault(headers[c], string.Empty);
            }
        }

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private sealed class Clock : IDateTimeProvider
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    internal sealed class Admin : ICurrentUserService
    {
        public string? UserId => "admin-1";
        public string? DisplayName => "Test Admin";
        public bool IsAuthenticated => true;
        public bool IsAdminContext => true;
        public Guid? SessionId => null;
    }

    private sealed class Permissions(bool all) : ICurrentUserPermissions
    {
        public bool Has(string permission) => all;
    }

    internal static CatalogHistoryReader Reader(CatalogDbContext db, bool seesCosts) => new(db, null!, new Permissions(seesCosts));

    /// <summary>Products and variants the test says customers ordered.</summary>
    public HashSet<Guid> Ordered { get; } = [];

    private sealed class Orders(HashSet<Guid> ordered) : ICommerceVariantUsageProvider
    {
        public Task<CommerceVariantUsageSnapshot> GetUsageAsync(Guid variantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CommerceVariantUsageSnapshot(0, ordered.Contains(variantId) ? 1 : 0, 0));

        public Task<IReadOnlySet<Guid>> GetOrderedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>>(ids.Where(ordered.Contains).ToHashSet());

        public Task<int> RemoveCartItemsAsync(Guid variantId, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private CatalogRestorer Restorer(CatalogDbContext db, SuppliersDbContext suppliers, CatalogOperationContext operation) => new(
        db, suppliers, new CatalogSuppliersTransactionService(db, suppliers), new Orders(Ordered), Relocator, operation, new Permissions(true),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<CatalogRestorer>.Instance);

    public async Task MergeAsync(Guid targetId, Guid sourceId)
    {
        var operation = new CatalogOperationContext { Name = "MergeProducts" };
        await using var suppliers = NewSuppliers();
        await using var db = NewContext(operation);
        var result = await new MergeProductsCommandHandler(
                db, new Admin(), new CatalogSuppliersTransactionService(db, suppliers), new VariantSupplierLinkMover(suppliers, db, operation), Relocator,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<MergeProductsCommandHandler>.Instance)
            .Handle(new MergeProductsCommand(targetId, [sourceId], ConfirmStockLoss: true), CancellationToken.None);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Description : null);
    }

    public async Task<CatalogRestorePlan> PreviewRestoreAsync(CatalogRestoreRequest request)
    {
        await using var suppliers = NewSuppliers();
        await using var db = NewContext();
        return await Restorer(db, suppliers, new CatalogOperationContext()).PreviewAsync(request, CancellationToken.None);
    }

    public async Task<CatalogRestoreOutcome> RestoreAsync(CatalogRestoreRequest request, string? fingerprint = null)
    {
        var operation = new CatalogOperationContext();
        await using var suppliers = NewSuppliers();
        await using var db = NewContext(operation);
        return await Restorer(db, suppliers, operation).RestoreAsync(request, fingerprint, CancellationToken.None);
    }

    /// <summary>The confirmed restore as the background worker runs it.</summary>
    public async Task<CatalogRestoreRun> RunRestoreJobAsync(CatalogRestoreRequest request, string fingerprint)
    {
        var run = CatalogRestoreRun.Create(request.OperationId, new StoredCatalogRestore(request, fingerprint).Write(), "admin-1", DateTimeOffset.UtcNow);
        await using (var db = NewContext())
        {
            db.CatalogRestoreRuns.Add(run);
            await db.SaveChangesAsync();
        }

        var operation = new CatalogOperationContext();
        await using var suppliers = NewSuppliers();
        await using var work = NewContext(operation);
        await new HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs.RestoreCatalogJobHandler(
                null!, work, Restorer(work, suppliers, operation), operation, new HAMBOX.Infrastructure.Services.DateTimeProvider(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs.RestoreCatalogJobHandler>.Instance)
            .HandleAsync(new RestoreCatalogJobPayload(run.Id), null!, CancellationToken.None);
        await using var check = NewContext();
        return await check.CatalogRestoreRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id);
    }

    private static readonly HAMBOX.Infrastructure.Services.DateTimeProvider RealClock = new();

    public async Task<BulkEditPlan> PreviewBulkEditAsync(BulkEditRequest request)
    {
        await using var db = NewContext();
        return await new CatalogBulkEditor(db, new CatalogOperationContext(), new Permissions(true), RealClock).PreviewAsync(request, CancellationToken.None);
    }

    /// <summary>A confirmed bulk edit as the background worker runs it, <paramref name="times"/> times over.</summary>
    public async Task<CatalogBulkEditRun> RunBulkEditAsync(BulkEditRequest request, string? fingerprint = null, int times = 1, Func<Task>? beforeSave = null)
    {
        fingerprint ??= (await PreviewBulkEditAsync(request)).Fingerprint;
        var run = CatalogBulkEditRun.Create(new StoredBulkEdit(request, fingerprint).Write(), "admin-1", "Test Admin", DateTimeOffset.UtcNow);
        await using (var db = NewContext())
        {
            db.CatalogBulkEditRuns.Add(run);
            await db.SaveChangesAsync();
        }

        for (var i = 0; i < times; i++)
        {
            var operation = new CatalogOperationContext();
            await using var work = NewContext(operation, beforeSave);
            await new HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs.BulkEditJobHandler(
                    null!, work, new CatalogBulkEditor(work, operation, new Permissions(true), RealClock), operation, RealClock,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs.BulkEditJobHandler>.Instance)
                .HandleAsync(new BulkEditJobPayload(run.Id), null!, CancellationToken.None);
        }

        await using var check = NewContext();
        return await check.CatalogBulkEditRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id);
    }

    internal async Task<T> WithStructureAsync<T>(Func<HAMBOX.Modules.Catalog.Infrastructure.Structure.CatalogStructureEditor, Task<T>> act)
    {
        var operation = new CatalogOperationContext();
        await using var suppliers = NewSuppliers();
        await using var db = NewContext(operation);
        return await act(new(
            db, new CatalogSuppliersTransactionService(db, suppliers), new VariantSupplierLinkMover(suppliers, db, operation), Relocator, operation, new Admin(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HAMBOX.Modules.Catalog.Infrastructure.Structure.CatalogStructureEditor>.Instance));
    }

    internal BulkEditHandlers BulkEditHandlers(CatalogDbContext db, params string[] allowed) => new(
        db, new CatalogBulkEditor(db, new CatalogOperationContext(), new Only(allowed), RealClock), Reader(db, allowed.Contains("Catalog.Inventory.ViewCosts")),
        null!, new Admin(), new Only(allowed), RealClock);

    private sealed class Only(string[] allowed) : ICurrentUserPermissions
    {
        public bool Has(string permission) => allowed.Contains(permission);
    }

    /// <summary>Units per US dollar; EGP is left out so that a missing rate can be tested.</summary>
    private sealed class Rates : HAMBOX.Modules.Catalog.Application.Abstractions.ICatalogExchangeRates
    {
        public Task<IReadOnlyDictionary<string, decimal>> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, decimal>>(new Dictionary<string, decimal> { ["SAR"] = 4m, ["EUR"] = 0.8m });
    }

    /// <summary>What the last imports told Suppliers and Commerce about moved variants.</summary>
    internal ProductMergeTests.RecordingRelocator Relocator { get; } = new();

    public async Task<ImportOutcome> ImportAsync(
        byte[] file,
        CatalogImportEntityType entityType = CatalogImportEntityType.Products,
        IReadOnlyList<CatalogImportCorrection>? corrections = null,
        IReadOnlyList<CatalogImportRowOverride>? rowOverrides = null,
        CatalogDuplicateStrategy strategy = CatalogDuplicateStrategy.Update,
        CatalogPackageFormat format = CatalogPackageFormat.Xlsx,
        bool allowPartial = false,
        CatalogImportMode mode = CatalogImportMode.Upsert,
        bool checkFingerprint = true,
        Func<Task>? betweenPreviewAndRun = null,
        int runs = 1,
        bool seesCosts = true,
        string? language = null,
        string? runLanguage = null)
    {
        var parser = new CatalogImportParser(null!);
        Guid jobId;
        await using (var db = NewContext())
        {
            var stored = await _files.SaveAsync(new MemoryStream(file), "import", "x", "imports");
            var job = CatalogPackageJob.CreateUpload(format, entityType, stored.StorageKey, "import.xlsx", file.Length);
            db.CatalogPackageJobs.Add(job);
            await db.SaveChangesAsync();
            jobId = job.Id;
        }

        CatalogImportValidationReport report;
        using (Speaking(language))
        await using (var db = NewContext())
        {
            var result = await new ValidateCatalogImportQueryHandler(db, _files, parser, new Permissions(seesCosts), new Rates())
                .Handle(new ValidateCatalogImportQuery(jobId, null, Corrections: corrections, Mode: mode, Strategy: strategy, RowOverrides: rowOverrides), CancellationToken.None);
            Assert.True(result.IsSuccess);
            report = result.Value;
        }

        if (betweenPreviewAndRun is not null)
        {
            await betweenPreviewAndRun();
        }

        for (var run = 0; run < runs; run++)
        {
            var operation = new CatalogOperationContext();
            await using var suppliers = NewSuppliers();
            await using var db = NewContext(operation);
            var handler = new ExecuteCatalogImportJobHandler(
                new JsonJobSerializer(), db, suppliers, new CatalogSuppliersTransactionService(db, suppliers), _files, parser, null!, new Rates(),
                new VariantSupplierLinkMover(suppliers, db, operation), Relocator, operation,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ExecuteCatalogImportJobHandler>.Instance);
            var payload = new ExecuteCatalogImportJobPayload(
                jobId, strategy, new CatalogPackageOptions(), null, Corrections: corrections, RowOverrides: rowOverrides, AllowPartial: allowPartial, Mode: mode,
                ExpectedFingerprint: checkFingerprint ? report.Fingerprint : null, AllowCosts: seesCosts, Language: runLanguage ?? language);
            try
            {
                await handler.HandleAsync(payload, new JobContext(jobId), CancellationToken.None);
            }
            catch (Exception)
            {
                // The job row carries what the admin is told; the exception itself goes to the job log.
            }
        }

        await using (var db = NewContext())
        {
            var job = await db.CatalogPackageJobs.AsNoTracking().SingleAsync(j => j.Id == jobId);
            var summary = job.SummaryJson is { Length: > 0 } json ? JsonSerializer.Deserialize<CatalogPackageSummary>(json) : null;
            IReadOnlyList<CatalogImportRowOutcome> rows = [];
            if (job.Status == CatalogPackageJobStatus.Completed)
            {
                // Whatever the import: every row of the file says what became of it, and as many of them failed as the summary says.
                rows = await CatalogImportResults.ReadAsync(_files, job.ResultStorageKey!, CancellationToken.None);
                Assert.Empty(rows.Where(r => r.Outcome == CatalogImportOutcome.NotIncluded));
                Assert.Equal(summary!.FailedCount, rows.Count(r => r.Outcome == CatalogImportOutcome.Failed));
                Assert.All(rows.Where(r => r.Outcome == CatalogImportOutcome.Failed), r => Assert.NotEmpty(r.Messages));
                Assert.All(rows.Where(r => r.Outcome is not (CatalogImportOutcome.Failed or CatalogImportOutcome.Skipped)), r => Assert.False(string.IsNullOrEmpty(r.Reference)));
            }
            else
            {
                Assert.Null(job.ResultStorageKey);
            }

            return new ImportOutcome(report, job.Status, job.ErrorMessage, summary) { JobId = jobId, Rows = rows };
        }
    }

    /// <summary>What ApplyUserCultureMiddleware does to a request; the import job runs without it, as in production.</summary>
    internal static IDisposable Speaking(string? language)
    {
        var before = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        if (language is not null)
        {
            var culture = new System.Globalization.CultureInfo(language);
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = (culture, culture);
        }

        return new Restore(() => (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = before);
    }

    private sealed class Restore(Action act) : IDisposable
    {
        public void Dispose() => act();
    }

    public Task<byte[]> ExportAsync(params Guid[] productIds) => ExportSheetAsync(CatalogImportEntityType.FullPackage, productIds);

    public async Task<byte[]> ExportSheetAsync(
        CatalogImportEntityType entityType, Guid[]? productIds = null, Guid[]? recordIds = null, CatalogPackageOptions? options = null)
    {
        Guid jobId;
        await using var db = NewContext();
        var job = CatalogPackageJob.CreateExportRequest(CatalogPackageFormat.Xlsx);
        db.CatalogPackageJobs.Add(job);
        await db.SaveChangesAsync();
        jobId = job.Id;
        await using var suppliers = NewSuppliers();
        var handler = new ExportCatalogJobHandler(new JsonJobSerializer(), db, suppliers, _files, null!, null!, null!);
        await handler.HandleAsync(
            new ExportCatalogJobPayload(jobId, productIds ?? [], CatalogPackageFormat.Xlsx, options ?? new CatalogPackageOptions(), false, false, null, entityType, recordIds),
            new JobContext(jobId), CancellationToken.None);
        await using var stream = await _files.OpenReadAsync(job.ResultStorageKey!);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    public sealed record ImportOutcome(
        CatalogImportValidationReport Report, CatalogPackageJobStatus Status, string? Error, CatalogPackageSummary? Summary)
    {
        public Guid JobId { get; init; }

        public IReadOnlyList<CatalogImportRowOutcome> Rows { get; init; } = [];

        public string Describe() =>
            $"{Status}: {Error} | {string.Join(" / ", Summary?.Errors ?? [])} | "
            + string.Join(" / ", Report.Rows.Where(r => r.Errors.Count > 0).Select(r => $"{r.EntityType} {r.RowNumber} {r.Label}: {string.Join(' ', r.Errors)}"));

        public void AssertCompleted()
        {
            Assert.True(Status == CatalogPackageJobStatus.Completed && Summary!.FailedCount == 0, Describe());
        }
    }

    private sealed class JobContext(Guid id) : IBackgroundJobContext
    {
        public Guid JobId => id;
        public int Attempt => 1;
        public int MaxAttempts => 1;
        public string Queue => "test";
        public string? CorrelationId => null;
        public string? RelatedEntityType => null;
        public string? RelatedEntityId => null;
        public Task ReportProgressAsync(int percent, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class JsonJobSerializer : IBackgroundJobSerializer
    {
        public string Serialize<TPayload>(TPayload payload) => JsonSerializer.Serialize(payload);
        public TPayload? Deserialize<TPayload>(string json) => JsonSerializer.Deserialize<TPayload>(json);
    }

    private sealed class MemoryFileStorage : IFileStorage
    {
        private readonly Dictionary<string, byte[]> _content = [];
        public long MaxFileSizeBytes => long.MaxValue;

        public async Task<StoredFileResult> SaveAsync(
            Stream content, string fileName, string contentType, string folder, CancellationToken cancellationToken = default)
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            var key = $"{folder}/{Guid.NewGuid():N}";
            _content[key] = copy.ToArray();
            return new StoredFileResult(key, key, fileName, contentType, copy.Length);
        }

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
        {
            _content.Remove(storageKey);
            return Task.CompletedTask;
        }

        public IEnumerable<string> Keys => _content.Keys;
        public Task<Stream> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(_content.GetValueOrDefault(storageKey, [])));
        public bool IsAllowedContentType(string contentType) => true;
    }

    private sealed class PlainCodeProtector : ICodeProtector
    {
        public string Protect(string plainText) => plainText;
        public string Unprotect(string cipherText) => cipherText;
    }
}
