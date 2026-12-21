using System.Text.Json;
using ClosedXML.Excel;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Application.Variants;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport.ValidateCatalogImport;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Packaging;
using HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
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

    public async Task InitializeAsync()
    {
        await using var db = NewContext();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await using var db = NewContext();
        await db.Database.EnsureDeletedAsync();
    }

    public CatalogDbContext NewContext() => new(
        new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlServer($"Server=(localdb)\\MSSQLLocalDB;Database={_databaseName};Trusted_Connection=True;TrustServerCertificate=True;")
            .Options,
        new PlainCodeProtector());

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

    /// <summary>What the last imports told Suppliers and Commerce about moved variants.</summary>
    internal ProductMergeTests.RecordingSupplierLinkMover SupplierLinks { get; } = new();

    internal ProductMergeTests.RecordingRelocator Relocator { get; } = new();

    private sealed class CatalogTransaction(CatalogDbContext db) : ICatalogSuppliersTransactionService
    {
        public async Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await action(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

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
        int runs = 1)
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
        await using (var db = NewContext())
        {
            var result = await new ValidateCatalogImportQueryHandler(db, _files, parser)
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
            await using var db = NewContext();
            var handler = new ExecuteCatalogImportJobHandler(
                new JsonJobSerializer(), db, null!, new CatalogTransaction(db), _files, parser, null!, null!, SupplierLinks, Relocator,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ExecuteCatalogImportJobHandler>.Instance);
            var payload = new ExecuteCatalogImportJobPayload(
                jobId, strategy, new CatalogPackageOptions(), null, Corrections: corrections, RowOverrides: rowOverrides, AllowPartial: allowPartial, Mode: mode,
                ExpectedFingerprint: checkFingerprint ? report.Fingerprint : null);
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
            return new ImportOutcome(
                report, job.Status, job.ErrorMessage,
                job.SummaryJson is { Length: > 0 } json ? JsonSerializer.Deserialize<CatalogPackageSummary>(json) : null);
        }
    }

    public async Task<byte[]> ExportAsync(params Guid[] productIds)
    {
        Guid jobId;
        await using var db = NewContext();
        var job = CatalogPackageJob.CreateExportRequest(CatalogPackageFormat.Xlsx);
        db.CatalogPackageJobs.Add(job);
        await db.SaveChangesAsync();
        jobId = job.Id;
        var handler = new ExportCatalogJobHandler(new JsonJobSerializer(), db, null!, _files, null!, null!, null!);
        await handler.HandleAsync(
            new ExportCatalogJobPayload(jobId, productIds, CatalogPackageFormat.Xlsx, new CatalogPackageOptions(), false, false, null),
            new JobContext(jobId), CancellationToken.None);
        await using var stream = await _files.OpenReadAsync(job.ResultStorageKey!);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    public sealed record ImportOutcome(
        CatalogImportValidationReport Report, CatalogPackageJobStatus Status, string? Error, CatalogPackageSummary? Summary)
    {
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

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default) => Task.CompletedTask;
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
