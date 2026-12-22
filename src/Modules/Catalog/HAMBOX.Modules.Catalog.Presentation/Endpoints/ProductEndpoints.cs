using System.Text.Json;
using Asp.Versioning.Builder;
using HAMBOX.Modules.Catalog.Application.Contracts;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Application.Features.Products.AdjustProductPrice;
using HAMBOX.Modules.Catalog.Application.Features.Products.BulkDeleteProducts;
using HAMBOX.Modules.Catalog.Application.Features.Products.BulkDuplicateProducts;
using HAMBOX.Modules.Catalog.Application.Features.Products.BulkProducts;
using HAMBOX.Modules.Catalog.Application.Features.Products.ChangeProductCategory;
using HAMBOX.Modules.Catalog.Application.Features.Products.CreateProduct;
using HAMBOX.Modules.Catalog.Application.Features.Products.DeleteProduct;
using HAMBOX.Modules.Catalog.Application.Features.Products.ExportProducts;
using HAMBOX.Modules.Catalog.Application.Features.Products.GetProductById;
using HAMBOX.Modules.Catalog.Application.Features.Products.GetProductFacets;
using HAMBOX.Modules.Catalog.Application.Features.Products.GetProducts;
using HAMBOX.Modules.Catalog.Application.Features.Products.GetProductStatusCounts;
using HAMBOX.Modules.Catalog.Application.Features.Products.MergeProducts;
using HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;
using HAMBOX.Modules.Catalog.Application.Features.Products.UpdateProduct;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Identity.Application.Authorization;
using HAMBOX.Modules.Identity.Presentation.Extensions;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace HAMBOX.Modules.Catalog.Presentation.Endpoints;

/// <summary>
/// Registers the product endpoints.
/// </summary>
internal static class ProductEndpoints
{
    public static void MapProductEndpoints(this IEndpointRouteBuilder app, ApiVersionSet apiVersionSet)
    {
        var group = app.MapGroup("api/v{version:apiVersion}/products")
            .WithApiVersionSet(apiVersionSet)
            .WithTags("Products")
            .HasApiVersion(1);

        // GET /api/v1/products
        group.MapGet("", async Task<Results<Ok<PagedResult<ProductDto>>, BadRequest<ProblemDetails>>> (
            [FromQuery] int pageNumber,
            [FromQuery] int pageSize,
            [FromQuery] string? searchTerm,
            [FromQuery] ProductStatus? status,
            [FromQuery] Guid? categoryId,
            [FromQuery] ProductSortBy? sortBy,
            [FromQuery] string? attributes,
            [FromQuery] Guid? collectionId,
            ISender sender,
            [FromQuery] decimal? minPrice = null,
            [FromQuery] decimal? maxPrice = null,
            [FromQuery] bool pendingMergeOnly = false,
            [FromQuery] bool favoritesOnly = false,
            [FromQuery] bool storefront = false,
            [FromQuery] string? categoryIds = null,
            [FromQuery] bool inStockOnly = false,
            [FromQuery] string? section = null,
            [FromQuery] string? pinned = null) =>
        {
            pageNumber = pageNumber <= 0 ? 1 : pageNumber;
            pageSize = pageSize == -1 ? -1 : (pageSize <= 0 ? 10 : pageSize); // -1 is the "show all" sentinel, resolved server-side in GetProductsQueryHandler
            var query = new GetProductsQuery(
                pageNumber, pageSize, searchTerm, status, categoryId, sortBy, ParseAttributeFilters(attributes), collectionId, pendingMergeOnly, favoritesOnly, minPrice, maxPrice,
                storefront, ParseIds(categoryIds), inStockOnly, section, ParseKeys(pinned));
            var result = await sender.Send(query);

            if (result.IsSuccess)
            {
                return TypedResults.Ok(result.Value);
            }

            return TypedResults.BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = result.Error.Description,
                Type = result.Error.Code,
                Status = StatusCodes.Status400BadRequest
            });
        })
        .WithName("GetProducts")
        .AllowAnonymous();

        // GET /api/v1/products/price-range
        group.MapGet("price-range", async Task<IResult> (
            [FromQuery] string? searchTerm,
            [FromQuery] Guid? categoryId,
            [FromQuery] string? attributes,
            ISender sender) =>
        {
            var result = await sender.Send(new HAMBOX.Modules.Catalog.Application.Features.Filters.GetProductPriceRangeQuery(
                searchTerm, categoryId, ParseAttributeFilters(attributes)));
            return result.IsSuccess ? TypedResults.Ok(result.Value) : TypedResults.BadRequest();
        })
        .WithName("GetProductPriceRange")
        .AllowAnonymous();

        // GET /api/v1/products/filter-panel: what the store's filter panel shows for a selection
        group.MapGet("filter-panel", async Task<IResult> (
            [FromQuery] string? searchTerm,
            [FromQuery] string? categoryIds,
            [FromQuery] string? attributes,
            [FromQuery] decimal? minPrice,
            [FromQuery] decimal? maxPrice,
            [FromQuery] bool? inStockOnly,
            [FromQuery] string? section,
            [FromQuery] string? pinned,
            ISender sender) =>
        {
            var result = await sender.Send(new GetStorefrontFilterPanelQuery(new StorefrontSelection(
                searchTerm, ParseIds(categoryIds), ParseAttributeFilters(attributes), minPrice, maxPrice, inStockOnly ?? false, section, ParseKeys(pinned))));
            return result.IsSuccess ? TypedResults.Ok(result.Value) : TypedResults.BadRequest();
        })
        .WithName("GetStorefrontFilterPanel")
        .AllowAnonymous();

        // GET /api/v1/products/facets
        group.MapGet("facets", async Task<Results<Ok<IReadOnlyList<ProductFacetGroupDto>>, BadRequest<ProblemDetails>>> (
            [FromQuery] string? searchTerm,
            [FromQuery] Guid? categoryId,
            [FromQuery] string? attributes,
            ISender sender) =>
        {
            var query = new GetProductFacetsQuery(searchTerm, categoryId, ParseAttributeFilters(attributes));
            var result = await sender.Send(query);

            if (result.IsSuccess)
            {
                return TypedResults.Ok(result.Value);
            }

            return TypedResults.BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = result.Error.Description,
                Type = result.Error.Code,
                Status = StatusCodes.Status400BadRequest
            });
        })
        .WithName("GetProductFacets")
        .AllowAnonymous();

        // GET /api/v1/products/{id}
        group.MapGet("{id:guid}", async Task<Results<Ok<ProductDto>, NotFound<ProblemDetails>>> (Guid id, ISender sender) =>
        {
            var query = new GetProductByIdQuery(id);
            var result = await sender.Send(query);
            
            if (result.IsSuccess)
            {
                return TypedResults.Ok(result.Value);
            }

            return TypedResults.NotFound(new ProblemDetails
            {
                Title = "Not Found",
                Detail = result.Error.Description,
                Type = result.Error.Code,
                Status = StatusCodes.Status404NotFound
            });
        })
        .WithName("GetProductById")
        .AllowAnonymous();

        // POST /api/v1/products
        group.MapPost("", async Task<Results<Created<Guid>, BadRequest<ProblemDetails>>> ([FromBody] CreateProductRequest request, ISender sender) =>
        {
            var command = new CreateProductCommand(request.NameAr ?? string.Empty, request.NameEn, request.DescriptionAr ?? string.Empty, request.DescriptionEn ?? string.Empty, request.Price, request.CategoryId, request.AdditionalCategoryIds, request.CollectionIds, request.PublicReleaseOnUtc, request.Status);
            var result = await sender.Send(command);
            
            if (result.IsSuccess)
            {
                return TypedResults.Created($"/api/v1/products/{result.Value}", result.Value);
            }

            return TypedResults.BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = result.Error.Description,
                Type = result.Error.Code,
                Status = StatusCodes.Status400BadRequest
            });
        })
        .WithName("CreateProduct")
        .RequirePermission(PermissionConstants.Catalog.Products.Create);

        // PUT /api/v1/products/{id}
        group.MapPut("{id:guid}", async Task<Results<NoContent, BadRequest<ProblemDetails>>> (Guid id, [FromBody] UpdateProductRequest request, ISender sender) =>
        {
            var command = new UpdateProductCommand(id, request.NameAr ?? string.Empty, request.NameEn, request.DescriptionAr ?? string.Empty, request.DescriptionEn ?? string.Empty, request.Price, request.CategoryId, request.Status, request.AdditionalCategoryIds, request.CollectionIds, request.PublicReleaseOnUtc);
            var result = await sender.Send(command);
            
            if (result.IsSuccess)
            {
                return TypedResults.NoContent();
            }

            return TypedResults.BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = result.Error.Description,
                Type = result.Error.Code,
                Status = StatusCodes.Status400BadRequest
            });
        })
        .WithName("UpdateProduct")
        .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // DELETE /api/v1/products/{id}
        group.MapDelete("{id:guid}", async Task<Results<NoContent, BadRequest<ProblemDetails>>> (Guid id, ISender sender) =>
        {
            var command = new DeleteProductCommand(id);
            var result = await sender.Send(command);
            
            if (result.IsSuccess)
            {
                return TypedResults.NoContent();
            }

            return TypedResults.BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = result.Error.Description,
                Type = result.Error.Code,
                Status = StatusCodes.Status400BadRequest
            });
        })
        .WithName("DeleteProduct")
        .RequirePermission(PermissionConstants.Catalog.Products.Delete);

        group.MapPost("{id:guid}/publish", async (Guid id, ISender sender) =>
            await SendEmptyResult(sender, new PublishProductCommand(id)))
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        group.MapPost("{id:guid}/deactivate", async (Guid id, ISender sender) =>
            await SendEmptyResult(sender, new DeactivateProductCommand(id)))
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        group.MapPost("{id:guid}/archive", async (Guid id, ISender sender) =>
            await SendEmptyResult(sender, new ArchiveProductCommand(id)))
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        group.MapPost("{id:guid}/restore", async (Guid id, ISender sender) =>
            await SendEmptyResult(sender, new RestoreProductCommand(id)))
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // POST /api/v1/products/{id}/pending-merge — park this product as a duplicate of another,
        // pending a later "promote to variant" (the real merge, via bulk-merge) once the admin is
        // ready to deal with any stock it carries.
        group.MapPost("{id:guid}/pending-merge", async (Guid id, [FromBody] SetPendingMergeRequest request, ISender sender) =>
            await SendEmptyResult(sender, new SetPendingMergeCommand(id, request.TargetProductId)))
            .WithName("SetPendingMerge")
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // DELETE /api/v1/products/{id}/pending-merge — unlink a previously parked duplicate.
        group.MapDelete("{id:guid}/pending-merge", async (Guid id, ISender sender) =>
            await SendEmptyResult(sender, new ClearPendingMergeCommand(id)))
            .WithName("ClearPendingMerge")
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // PUT /api/v1/products/{id}/favorite — toggle the admin's personal catalog bookmark.
        group.MapPut("{id:guid}/favorite", async (Guid id, [FromBody] SetProductFavoriteRequest request, ISender sender) =>
            await SendEmptyResult(sender, new SetProductFavoriteCommand(id, request.IsFavorite)))
            .WithName("SetProductFavorite")
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // PUT /api/v1/products/{id}/usage-instructions — the product's own public "How to use" text.
        group.MapPut("{id:guid}/usage-instructions", async (Guid id, [FromBody] SetProductUsageInstructionsRequest request, ISender sender) =>
            await SendEmptyResult(sender, new SetProductUsageInstructionsCommand(id, request.Html)))
            .WithName("SetProductUsageInstructions")
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // PUT /api/v1/products/{id}/parent — mark the product as a parent (a doorway to its variants) or back to normal.
        group.MapPut("{id:guid}/parent", async (Guid id, [FromBody] SetProductParentRequest request, ISender sender) =>
            await SendEmptyResult(sender, new SetProductParentCommand(id, request.IsParentProduct)))
            .WithName("SetProductParent")
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // GET/PUT /api/v1/products/{id}/purchase-controls — per-order / per-customer-per-day caps and the
        // "sensitive product, review every order" flag (audit R22).
        group.MapGet("{id:guid}/purchase-controls", async (Guid id, ISender sender) =>
        {
            var result = await sender.Send(new GetProductPurchaseControlsQuery(id));
            return result.IsSuccess ? Results.Ok(result.Value) : Results.NotFound();
        })
            .WithName("GetProductPurchaseControls")
            .RequirePermission(PermissionConstants.Catalog.Products.View);

        group.MapPut("{id:guid}/purchase-controls", async (Guid id, [FromBody] ProductPurchaseControlsDto request, ISender sender) =>
            await SendEmptyResult(sender, new SetProductPurchaseControlsCommand(id, request)))
            .WithName("SetProductPurchaseControls")
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        group.MapPost("{id:guid}/duplicate", async Task<Results<Ok<Guid>, BadRequest<ProblemDetails>>> (
            Guid id,
            [FromBody] DuplicateProductRequest? request,
            ISender sender) =>
        {
            var result = await sender.Send(new DuplicateProductCommand(id, request?.NameSuffix));
            if (result.IsSuccess)
            {
                return TypedResults.Ok(result.Value);
            }

            return TypedResults.BadRequest(Problem(result));
        })
        .WithName("DuplicateProduct")
        .RequirePermission(PermissionConstants.Catalog.Products.Create);

        // POST /api/v1/products/{id}/category
        group.MapPost("{id:guid}/category", async (Guid id, [FromBody] ChangeProductCategoryRequest request, ISender sender) =>
            await SendEmptyResult(sender, new ChangeProductCategoryCommand(id, request.CategoryId)))
            .WithName("ChangeProductCategory")
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // POST /api/v1/products/{id}/price
        group.MapPost("{id:guid}/price", async (Guid id, [FromBody] AdjustProductPriceRequest request, ISender sender) =>
            await SendEmptyResult(sender, new AdjustProductPriceCommand(id, request.Mode, request.Value)))
            .WithName("AdjustProductPrice")
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // POST /api/v1/products/bulk — publish / unpublish / archive / change-category / adjust-price
        group.MapPost("bulk", async Task<Results<Ok<BulkProductsResultDto>, BadRequest<ProblemDetails>>> (
            [FromBody] BulkProductsRequest request,
            ISender sender) =>
        {
            var result = await sender.Send(new BulkProductsCommand(request));
            return result.IsSuccess ? TypedResults.Ok(result.Value) : TypedResults.BadRequest(Problem(result));
        })
        .WithName("BulkProducts")
        .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // POST /api/v1/products/bulk-delete
        group.MapPost("bulk-delete", async Task<Results<Ok<BulkProductsResultDto>, BadRequest<ProblemDetails>>> (
            [FromBody] BulkDeleteProductsRequest request,
            ISender sender) =>
        {
            var result = await sender.Send(new BulkDeleteProductsCommand(request));
            return result.IsSuccess ? TypedResults.Ok(result.Value) : TypedResults.BadRequest(Problem(result));
        })
        .WithName("BulkDeleteProducts")
        .RequirePermission(PermissionConstants.Catalog.Products.Delete);

        // POST /api/v1/products/bulk-duplicate
        group.MapPost("bulk-duplicate", async Task<Results<Ok<BulkProductsResultDto>, BadRequest<ProblemDetails>>> (
            [FromBody] BulkDuplicateProductsRequest request,
            ISender sender) =>
        {
            var result = await sender.Send(new BulkDuplicateProductsCommand(request));
            return result.IsSuccess ? TypedResults.Ok(result.Value) : TypedResults.BadRequest(Problem(result));
        })
        .WithName("BulkDuplicateProducts")
        .RequirePermission(PermissionConstants.Catalog.Products.Create);

        // POST /api/v1/products/bulk-export
        group.MapPost("bulk-export", async (
            [FromBody] ExportProductsRequest request,
            ISender sender) =>
        {
            var result = await sender.Send(new ExportProductsQuery(request));
            if (result.IsSuccess)
            {
                return Results.File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
            }

            return Results.BadRequest(Problem(result));
        })
        .WithName("ExportProducts")
        .RequirePermission(PermissionConstants.Catalog.Products.View);

        // POST /api/v1/products/bulk-merge
        group.MapPost("bulk-merge", async Task<Results<Ok<MergeProductsResultDto>, BadRequest<ProblemDetails>>> (
            [FromBody] MergeProductsRequest request,
            ISender sender) =>
        {
            var result = await sender.Send(new MergeProductsCommand(
                request.TargetProductId, request.SourceProductIds, request.ConfirmStockLoss, request.VariantLabels));
            return result.IsSuccess ? TypedResults.Ok(result.Value) : TypedResults.BadRequest(Problem(result));
        })
        .WithName("MergeProducts")
        .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        // GET /api/v1/products/status-counts
        group.MapGet("status-counts", async Task<Results<Ok<ProductStatusCountsDto>, BadRequest<ProblemDetails>>> (
            [FromQuery] string? searchTerm,
            [FromQuery] Guid? categoryId,
            [FromQuery] Guid? collectionId,
            ISender sender) =>
        {
            var result = await sender.Send(new GetProductStatusCountsQuery(searchTerm, categoryId, collectionId));
            return result.IsSuccess ? TypedResults.Ok(result.Value) : TypedResults.BadRequest(Problem(result));
        })
        .WithName("GetProductStatusCounts")
        .RequirePermission(PermissionConstants.Catalog.Products.View);
    }

    private static async Task<Results<NoContent, BadRequest<ProblemDetails>>> SendEmptyResult(ISender sender, IRequest<Result> request)
    {
        var result = await sender.Send(request);
        return result.IsSuccess ? TypedResults.NoContent() : TypedResults.BadRequest(Problem(result));
    }

    private static ProblemDetails Problem(Result result) => new()
    {
        Title = "Bad Request",
        Detail = result.Error.Description,
        Type = result.Error.Code,
        Status = StatusCodes.Status400BadRequest
    };

    /// <summary>
    /// Parses the storefront's <c>attributes</c> query param — a JSON object mapping option-group
    /// key to selected values, e.g. <c>{"platform":["pc","xbox"]}</c> — into a filter dictionary.
    /// </summary>
    /// <summary>Comma separated ids; anything that is not one is skipped.</summary>
    private static string[] ParseKeys(string? keys) =>
        (keys ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(20).ToArray();

    private static List<Guid> ParseIds(string? ids) =>
        (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Take(50)
            .ToList();

    private static IReadOnlyDictionary<string, IReadOnlyList<string>>? ParseAttributeFilters(string? attributes)
    {
        if (string.IsNullOrWhiteSpace(attributes))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, List<string>>>(attributes)
                ?.ToDictionary(kvp => kvp.Key, kvp => (IReadOnlyList<string>)kvp.Value);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed record DuplicateProductRequest(string? NameSuffix);

internal sealed record CreateProductRequest(string NameAr, string NameEn, string DescriptionAr, string DescriptionEn, decimal Price, Guid CategoryId, IReadOnlyList<Guid>? AdditionalCategoryIds = null, IReadOnlyList<Guid>? CollectionIds = null, DateTime? PublicReleaseOnUtc = null, ProductStatus? Status = null);
internal sealed record UpdateProductRequest(string NameAr, string NameEn, string DescriptionAr, string DescriptionEn, decimal Price, Guid CategoryId, ProductStatus Status, IReadOnlyList<Guid>? AdditionalCategoryIds = null, IReadOnlyList<Guid>? CollectionIds = null, DateTime? PublicReleaseOnUtc = null);
internal sealed record ChangeProductCategoryRequest(Guid CategoryId);
internal sealed record AdjustProductPriceRequest(PriceAdjustmentMode Mode, decimal Value);
internal sealed record MergeProductsRequest(
    Guid TargetProductId,
    IReadOnlyList<Guid> SourceProductIds,
    bool ConfirmStockLoss,
    IReadOnlyDictionary<Guid, string>? VariantLabels = null);
internal sealed record SetPendingMergeRequest(Guid TargetProductId);
internal sealed record SetProductFavoriteRequest(bool IsFavorite);

internal sealed record SetProductUsageInstructionsRequest(string? Html);
internal sealed record SetProductParentRequest(bool IsParentProduct);
