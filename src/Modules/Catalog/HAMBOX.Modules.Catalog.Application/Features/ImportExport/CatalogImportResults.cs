using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.Modules.Catalog.Application.Features.Filters;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>What became of one row. <see cref="NotIncluded"/>: this import left out that kind of row, whatever it said.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CatalogImportOutcome>))]
public enum CatalogImportOutcome
{
    Created,
    Updated,
    Moved,
    Replaced,
    Removed,
    Unchanged,
    Skipped,
    Failed,
    NotIncluded,
}

/// <summary>
/// One row of the file after the import. <see cref="Reference"/> is what the record is called in the catalog now, which is what a
/// later sheet has to name: the SKU of a product or variant (the short code when a product has none), a category's slug.
/// <see cref="ProductId"/> is the product to open.
/// </summary>
public sealed record CatalogImportRowOutcome(
    int RowNumber, string EntityType, string Label, CatalogImportOutcome Outcome, string? Reference, Guid? ProductId, IReadOnlyList<string> Messages);

/// <summary>
/// The rows' outcomes are a file beside the job, not a part of it: the job is read every two seconds and listed twenty at a time,
/// and a file may have 10,000 rows.
/// </summary>
public static class CatalogImportResults
{
    public const string ContentType = "application/zip";
    public const string Folder = ImageCodes.PrivateSegment + "/import-results"; // never served by a link
    private const string Entry = "rows.json";

    public static MemoryStream Write(IReadOnlyList<CatalogImportRowOutcome> rows)
    {
        var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry(Entry).Open())
        {
            JsonSerializer.Serialize(entry, rows);
        }

        file.Position = 0;
        return file;
    }

    public static async Task<IReadOnlyList<CatalogImportRowOutcome>> ReadAsync(IFileStorage storage, string storageKey, CancellationToken cancellationToken)
    {
        await using var stored = await storage.OpenReadAsync(storageKey, cancellationToken);
        using var file = new MemoryStream();
        await stored.CopyToAsync(file, cancellationToken);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        await using var entry = zip.GetEntry(Entry)!.Open();
        return await JsonSerializer.DeserializeAsync<List<CatalogImportRowOutcome>>(entry, cancellationToken: cancellationToken) ?? [];
    }

    /// <summary>The same rows as a sheet, in the language of whoever downloads it.</summary>
    public static FilterSheet ToSheet(IReadOnlyList<CatalogImportRowOutcome> rows) => new(
        [
            Say("Row", "الصف"), Say("Type", "النوع"), Say("Record", "السجل"), Say("Result", "النتيجة"),
            Say("SKU / key in the catalog", "كود SKU أو المفتاح في الكتالوج"), Say("Notes", "ملاحظات"),
        ],
        rows.Select(r => (IReadOnlyList<string>)
        [
            r.RowNumber > 0 ? r.RowNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty, Kind(r.EntityType), r.Label, Name(r.Outcome), r.Reference ?? string.Empty, string.Join(' ', r.Messages),
        ]).ToList());

    private static string Name(CatalogImportOutcome outcome) => outcome switch
    {
        CatalogImportOutcome.Created => Say("Created", "تم الإنشاء"),
        CatalogImportOutcome.Updated => Say("Updated", "تم التحديث"),
        CatalogImportOutcome.Moved => Say("Moved", "تم النقل"),
        CatalogImportOutcome.Replaced => Say("Options replaced", "تم استبدال القيم"),
        CatalogImportOutcome.Removed => Say("Removed", "تمت الإزالة"),
        CatalogImportOutcome.Unchanged => Say("Unchanged", "بلا تغيير"),
        CatalogImportOutcome.Skipped => Say("Skipped", "تم التخطي"),
        CatalogImportOutcome.Failed => Say("Not imported", "لم يُستورد"),
        _ => Say("Not included", "غير مشمول"),
    };

    private static string Kind(string entityType) => entityType switch
    {
        "Category" => Say("Category", "فئة"),
        "Collection" => Say("Internal category", "فئة داخلية"),
        "Product" => Say("Product", "منتج"),
        "Variant" => Say("Variant", "خيار"),
        "VariantGroup" => Say("Variant group", "مجموعة خيارات"),
        "VariantOption" => Say("Variant option", "قيمة"),
        "Code" => Say("Stock code", "كود مخزون"),
        "Price" => Say("Price", "سعر"),
        "FilterList" => Say("Filter list", "قائمة فلاتر"),
        "SupplierMapping" => Say("Supplier link", "ربط مورد"),
        _ => entityType,
    };
}

public sealed record CatalogImportRowsDto(
    IReadOnlyList<CatalogImportRowOutcome> Items, int TotalCount, IReadOnlyDictionary<string, int> Counts);

/// <summary>A page of what an import did, row by row. An import from before this was kept has none, which is not an error.</summary>
public sealed record GetCatalogImportRowsQuery(Guid JobId, CatalogImportOutcome? Outcome, int Page, int PageSize) : IRequest<Result<CatalogImportRowsDto>>;

internal sealed class GetCatalogImportRowsQueryHandler(ICatalogDbContext db, IFileStorage storage)
    : IRequestHandler<GetCatalogImportRowsQuery, Result<CatalogImportRowsDto>>
{
    public async Task<Result<CatalogImportRowsDto>> Handle(GetCatalogImportRowsQuery request, CancellationToken cancellationToken)
    {
        var job = await db.CatalogPackageJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == request.JobId, cancellationToken);
        if (job is null || job.Direction != CatalogPackageDirection.Import)
        {
            return Result.Failure<CatalogImportRowsDto>(CatalogErrors.PackageJobNotFound);
        }

        IReadOnlyList<CatalogImportRowOutcome> rows = string.IsNullOrEmpty(job.ResultStorageKey) ? [] : await CatalogImportResults.ReadAsync(storage, job.ResultStorageKey, cancellationToken);
        var chosen = rows.Where(r => request.Outcome is null || r.Outcome == request.Outcome).ToList();
        var size = Math.Clamp(request.PageSize, 1, 200);
        return Result.Success(new CatalogImportRowsDto(
            chosen.Skip((Math.Max(request.Page, 1) - 1) * size).Take(size).ToList(), chosen.Count,
            rows.GroupBy(r => r.Outcome.ToString()).ToDictionary(g => g.Key, g => g.Count())));
    }
}
