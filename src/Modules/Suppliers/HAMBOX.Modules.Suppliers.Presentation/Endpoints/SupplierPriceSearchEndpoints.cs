using Asp.Versioning.Builder;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Identity.Application.Authorization;
using HAMBOX.Modules.Identity.Presentation.Extensions;
using HAMBOX.Modules.Suppliers.Application.Contracts;
using HAMBOX.Modules.Suppliers.Application.Services.PriceSearch;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Suppliers.Presentation.Endpoints;

/// <summary>Searching every supplier at once, by hand or from a sheet of product names. Everything here only reads.</summary>
internal static class SupplierPriceSearchEndpoints
{
    private const long MaxUploadBytes = 2 * 1024 * 1024;

    /// <summary>The page sends a sheet a few names at a time: each one is a live question to every supplier, and one long request would time out.</summary>
    private const int MaxNamesPerCall = 5;

    public static void MapSupplierPriceSearchEndpoints(this IEndpointRouteBuilder app, ApiVersionSet apiVersionSet)
    {
        var group = app.MapGroup("api/v{version:apiVersion}/suppliers/price-search")
            .WithApiVersionSet(apiVersionSet)
            .WithTags("Suppliers")
            .HasApiVersion(1)
            .RequireAuthorization();

        group.MapGet("", async Task<IResult> ([FromQuery] string? term, ISupplierPriceSearchService search, CancellationToken cancellationToken) =>
                term?.Length > SupplierPriceSheet.MaxNameLength
                    ? Problem(Say("The search text is too long.", "نص البحث طويل جدًا."))
                    : Results.Json(await search.SearchAsync(term, cancellationToken)))
            .RequirePermission(PermissionConstants.Suppliers.View);

        group.MapGet("sheet/template", (IFilterSheetCodec codec) => Sheet(codec, SupplierPriceSheet.Template(), "supplier-prices-template"))
            .RequirePermission(PermissionConstants.Suppliers.View);

        group.MapPost("sheet/read", async Task<IResult> (IFormFile file, IFilterSheetCodec codec, CancellationToken cancellationToken) =>
            {
                if (file.Length is <= 0 or > MaxUploadBytes)
                {
                    return Problem(file.Length <= 0 ? Say("The file is empty.", "الملف فارغ.") : Say("The file is too large (the limit is 2 MB).", "الملف أكبر من المسموح (الحد الأقصى 2 ميجابايت)."));
                }

                await using var buffer = new MemoryStream();
                await file.CopyToAsync(buffer, cancellationToken);
                buffer.Position = 0;
                try
                {
                    return Results.Json(SupplierPriceSheet.ReadNames(codec.Read(buffer, file.FileName)));
                }
                catch (InvalidDataException ex)
                {
                    return Problem(ex.Message);
                }
            })
            .RequirePermission(PermissionConstants.Suppliers.View)
            .DisableAntiforgery();

        group.MapPost("sheet/match", async Task<IResult> ([FromBody] MatchNamesRequest request, ISupplierPriceSearchService search, CancellationToken cancellationToken) =>
            {
                var names = request.Names ?? [];
                return names.Count is 0 or > MaxNamesPerCall || names.Any(n => string.IsNullOrWhiteSpace(n) || n.Length > SupplierPriceSheet.MaxNameLength)
                    ? Problem(Say($"Send 1 to {MaxNamesPerCall} product names.", $"أرسل من 1 إلى {MaxNamesPerCall} أسماء منتجات."))
                    : Results.Json(await search.MatchAsync(names, cancellationToken));
            })
            .RequirePermission(PermissionConstants.Suppliers.View);

        // The page already holds the answers; asking every supplier again only to write them to a file would be slow and could differ from the screen.
        group.MapPost("sheet/export", ([FromBody] ExportRowsRequest request, IFilterSheetCodec codec) =>
                request.Rows is not { Count: > 0 and <= SupplierPriceSheet.MaxRows } rows
                || rows.Any(r => r is null || r.Name is null || r.Others is null || r.NotAnswered is null || r.Others.Any(o => o is null))
                    ? Problem(Say("There are no results to download.", "لا توجد نتائج لتنزيلها."))
                    : Sheet(codec, SupplierPriceSheet.Result(rows), "supplier-prices"))
            .RequirePermission(PermissionConstants.Suppliers.View);
    }

    internal sealed record MatchNamesRequest(IReadOnlyList<string>? Names);

    internal sealed record ExportRowsRequest(IReadOnlyList<SupplierSheetMatchDto>? Rows);

    private static IResult Sheet(IFilterSheetCodec codec, FilterSheet sheet, string name) => Results.File(
        codec.Write(sheet, "xlsx", "Prices"),
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        $"{name}-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");

    private static IResult Problem(string detail) => Results.Problem(detail, statusCode: StatusCodes.Status400BadRequest);
}
