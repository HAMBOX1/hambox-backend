using Asp.Versioning.Builder;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Application.Contracts;
using HAMBOX.Modules.Catalog.Application.Features.Inventory;
using HAMBOX.Modules.Catalog.Application.Features.Inventory.QuickSetChatDelivery;
using HAMBOX.Modules.Identity.Application.Abstractions;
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

internal static class InventoryEndpoints
{
    public static void MapInventoryEndpoints(this IEndpointRouteBuilder app, ApiVersionSet apiVersionSet)
    {
        var group = app.MapGroup("api/v{version:apiVersion}/inventory")
            .WithApiVersionSet(apiVersionSet)
            .WithTags("Inventory")
            .HasApiVersion(1);

        // Archive of deleted inventory codes. Plaintext secrets, so beyond the permission it is hard-limited
        // to the primary admin (Owner) — a custom role can be granted the permission but never this.
        group.MapGet("/deleted-codes", async (
            [FromQuery] Guid? variantId,
            [FromQuery] string? searchTerm,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            HttpContext httpContext,
            IRbacAuthorizationService rbac,
            ISender sender) =>
        {
            if (!await IsOwnerAsync(httpContext, rbac))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return await Send(sender, new GetDeletedInventoryCodesQuery(variantId, searchTerm, page ?? 1, pageSize ?? 50));
        })
            .RequirePermission(PermissionConstants.Catalog.Inventory.RevealCodes);

        group.MapPost("/deleted-codes/{archiveId:guid}/restore", async (
            Guid archiveId,
            HttpContext httpContext,
            IRbacAuthorizationService rbac,
            ISender sender) =>
        {
            if (!await IsOwnerAsync(httpContext, rbac))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return await SendEmpty(sender, new RestoreDeletedInventoryCodeCommand(archiveId));
        })
            .RequirePermission(PermissionConstants.Catalog.Inventory.RevealCodes);

        group.MapGet("/statistics", async (
            [FromQuery] Guid? productId,
            [FromQuery] Guid? variantId,
            ISender sender) => await Send(sender, new GetInventoryStatisticsQuery(productId, variantId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapGet("/products/{productId:guid}/variants", async (Guid productId, ISender sender) =>
            await Send(sender, new GetProductVariantsQuery(productId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapPost("/products/{productId:guid}/variants", async (
            Guid productId,
            [FromBody] CreateVariantRequest body,
            ISender sender) => await SendCreated(sender, new CreateProductVariantCommand(
                productId, body.Sku, body.PlanId, body.PriceOverride, body.ComparePrice,
                body.SortOrder, body.MembershipPlanId, body.LowStockThreshold, body.OptionIds)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapPost("/products/{productId:guid}/variants/generate", async (
            Guid productId,
            [FromBody] GenerateVariantsRequest? body,
            ISender sender) =>
            await Send(sender, new GenerateProductVariantsCommand(productId, body?.Combinations)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapGet("/products/{productId:guid}/variants/combinations", async (Guid productId, ISender sender) =>
            await Send(sender, new GetVariantCombinationsQuery(productId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapPut("/products/{productId:guid}/variant-prices", async (
            Guid productId,
            [FromBody] SetProductVariantPricesRequest body,
            ISender sender) => await Send(sender, new SetProductVariantPricesCommand(productId, body.Field, body.Value)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPost("/products/{productId:guid}/quick-chat-delivery", async (
            Guid productId,
            [FromBody] QuickSetChatDeliveryRequest body,
            ISender sender) => await SendEmpty(sender, new QuickSetChatDeliveryCommand(productId, body.Capacity, body.Instant, body.VariantId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapPost("/products/{productId:guid}/variants/bulk-update", async (
            Guid productId,
            [FromBody] BulkUpdateVariantsRequest body,
            ISender sender) => await Send(sender, new BulkUpdateProductVariantsCommand(
                productId, body.VariantIds ?? [], body.PriceOverride, body.Status)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPost("/products/{productId:guid}/variants/activate", async (Guid productId, ISender sender) =>
            await Send(sender, new ActivateProductVariantsCommand(productId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPut("/variants/{variantId:guid}", async (
            Guid variantId,
            [FromBody] UpdateVariantRequest body,
            ISender sender) => await SendEmpty(sender, new UpdateProductVariantCommand(
                variantId, body.Sku, body.PlanId, body.PriceOverride, body.ComparePrice,
                body.SortOrder, body.Status, body.IsVisible, body.MembershipPlanId,
                body.LowStockThreshold, body.OptionIds, body.CostPrice, body.MemberPrice)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapGet("/variants/{variantId:guid}/content", async (Guid variantId, ISender sender) =>
            await Send(sender, new GetVariantContentQuery(variantId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapPut("/variants/{variantId:guid}/content", async (Guid variantId, [FromBody] VariantContentInput body, ISender sender) =>
            await SendEmpty(sender, new SetVariantContentCommand(variantId, body)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPut("/variants/{variantId:guid}/description", async (
            Guid variantId,
            [FromBody] SetVariantDescriptionRequest body,
            ISender sender) => await SendEmpty(sender, new SetVariantDescriptionCommand(variantId, body.DescriptionHtml, body.ShowDescriptionInline ?? false)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPut("/variants/{variantId:guid}/fulfillment-mode", async (
            Guid variantId,
            [FromBody] SetVariantFulfillmentModeRequest body,
            ISender sender) => await SendEmpty(sender, new SetVariantFulfillmentModeCommand(variantId, body.FulfillmentMode)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapGet("/variants/{variantId:guid}/usage", async (Guid variantId, ISender sender) =>
            await Send(sender, new GetProductVariantUsageQuery(variantId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapPost("/variants/{variantId:guid}/cleanup", async (Guid variantId, ISender sender) =>
            await Send(sender, new CleanupProductVariantCommand(variantId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Delete);

        group.MapDelete("/variants/{variantId:guid}", async (Guid variantId, ISender sender) =>
            await SendEmpty(sender, new DeleteProductVariantCommand(variantId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Delete);

        group.MapPost("/variants/{variantId:guid}/duplicate", async (
            Guid variantId,
            [FromBody] DuplicateVariantRequest? body,
            ISender sender) => await SendCreated(sender, new DuplicateProductVariantCommand(variantId, body?.SkuSuffix)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapPost("/variants/{variantId:guid}/activate", async (Guid variantId, ISender sender) =>
            await SendEmpty(sender, new ActivateProductVariantCommand(variantId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPost("/variants/{variantId:guid}/deactivate", async (Guid variantId, ISender sender) =>
            await SendEmpty(sender, new DeactivateProductVariantCommand(variantId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPost("/variants/{variantId:guid}/archive", async (Guid variantId, ISender sender) =>
            await SendEmpty(sender, new ArchiveProductVariantCommand(variantId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapGet("/products/{productId:guid}/option-groups", async (Guid productId, ISender sender) =>
            await Send(sender, new GetProductOptionGroupsQuery(productId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapPost("/products/{productId:guid}/option-groups", async (
            Guid productId,
            [FromBody] CreateOptionGroupRequest body,
            ISender sender) => await SendCreated(sender, new CreateProductOptionGroupCommand(
                productId, body.Key, body.DisplayName, body.SortOrder, body.IsRequired, body.ParentOptionId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapPost("/option-groups/{groupId:guid}/options", async (
            Guid groupId,
            [FromBody] CreateOptionRequest body,
            ISender sender) => await SendCreated(sender, new CreateProductOptionCommand(groupId, body.Value, body.Label, body.SortOrder, body.DescriptionHtml)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapGet("/option-group-templates", async (
            [FromQuery] string? search,
            ISender sender) => await Send(sender, new SearchOptionGroupTemplatesQuery(search)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapGet("/option-group-templates/{templateId:guid}", async (Guid templateId, ISender sender) =>
            await Send(sender, new GetOptionGroupTemplateQuery(templateId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        // Product-independent authoring: creates an empty template so an admin can build a master
        // list (e.g. every country) from scratch, then populate it via the PUT below — no need to
        // first add every value to some real product's option group.
        group.MapPost("/option-group-templates", async (
            [FromBody] CreateOptionGroupTemplateRequest body,
            ISender sender) => await SendCreated(sender, new CreateOptionGroupTemplateCommand(body.Name ?? string.Empty, body.IsRequiredDefault)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapPost("/option-groups/{groupId:guid}/save-as-template", async (
            Guid groupId,
            [FromBody] SaveOptionGroupAsTemplateRequest body,
            ISender sender) => await SendCreated(sender, new SaveOptionGroupAsTemplateCommand(groupId, body.Name ?? string.Empty)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapPut("/option-group-templates/{templateId:guid}", async (
            Guid templateId,
            [FromBody] UpdateOptionGroupTemplateRequest body,
            ISender sender) => await SendEmpty(sender, new UpdateOptionGroupTemplateCommand(templateId, body.Name ?? string.Empty, body.IsRequiredDefault, body.Options ?? [])))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapDelete("/option-group-templates/{templateId:guid}", async (Guid templateId, ISender sender) =>
            await SendEmpty(sender, new DeleteOptionGroupTemplateCommand(templateId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Delete);

        group.MapGet("/option-description-templates", async (
            [FromQuery] string? search,
            ISender sender) => await Send(sender, new SearchOptionDescriptionTemplatesQuery(search)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapGet("/option-description-templates/{templateId:guid}", async (Guid templateId, ISender sender) =>
            await Send(sender, new GetOptionDescriptionTemplateQuery(templateId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapPost("/option-description-templates", async (
            [FromBody] CreateOptionDescriptionTemplateRequest body,
            ISender sender) => await SendCreated(sender, new CreateOptionDescriptionTemplateCommand(body.Name ?? string.Empty, body.DescriptionHtml ?? string.Empty)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapPut("/option-description-templates/{templateId:guid}", async (
            Guid templateId,
            [FromBody] UpdateOptionDescriptionTemplateRequest body,
            ISender sender) => await SendEmpty(sender, new UpdateOptionDescriptionTemplateCommand(templateId, body.Name ?? string.Empty, body.DescriptionHtml ?? string.Empty)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapDelete("/option-description-templates/{templateId:guid}", async (Guid templateId, ISender sender) =>
            await SendEmpty(sender, new DeleteOptionDescriptionTemplateCommand(templateId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Delete);

        group.MapPost("/products/{productId:guid}/option-groups/import-template", async (
            Guid productId,
            [FromBody] ImportOptionGroupTemplateRequest body,
            ISender sender) => await SendCreated(sender, new ImportOptionGroupTemplateCommand(
                productId, body.TemplateId, body.Resolution, body.SelectedOptionIds)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapPut("/option-groups/{groupId:guid}", async (
            Guid groupId,
            [FromBody] UpdateOptionGroupRequest body,
            ISender sender) => await SendEmpty(sender, new UpdateProductOptionGroupCommand(groupId, body.DisplayName, body.SortOrder, body.IsRequired, body.DescriptionHtml, body.ShowDescriptionInline)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapDelete("/option-groups/{groupId:guid}", async (Guid groupId, [FromQuery] bool? force, ISender sender) =>
            await SendEmpty(sender, new DeleteProductOptionGroupCommand(groupId, force ?? false)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Delete);

        group.MapPut("/products/{productId:guid}/option-groups/reorder", async (
            Guid productId,
            [FromBody] ReorderIdsRequest body,
            ISender sender) => await SendEmpty(sender, new ReorderProductOptionGroupsCommand(productId, body.OrderedIds ?? [])))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPut("/options/{optionId:guid}", async (
            Guid optionId,
            [FromBody] UpdateOptionRequest body,
            ISender sender) => await SendEmpty(sender, new UpdateProductOptionCommand(optionId, body.Label, body.SortOrder, body.DescriptionHtml, body.ShowDescriptionInline)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        // Hide / show an option value by deactivating / reactivating the variants that use it (nothing is deleted).
        group.MapPost("/options/{optionId:guid}/visibility", async (
            Guid optionId,
            [FromBody] SetOptionVisibilityRequest body,
            ISender sender) => await SendEmpty(sender, new SetOptionVisibilityCommand(optionId, body.Visible)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapDelete("/options/{optionId:guid}", async (Guid optionId, [FromQuery] bool? force, ISender sender) =>
            await SendEmpty(sender, new DeleteProductOptionCommand(optionId, force ?? false)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Delete);

        group.MapPut("/option-groups/{groupId:guid}/options/reorder", async (
            Guid groupId,
            [FromBody] ReorderIdsRequest body,
            ISender sender) => await SendEmpty(sender, new ReorderProductOptionsCommand(groupId, body.OrderedIds ?? [])))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapGet("/suppliers", async (
            [FromQuery] int pageNumber,
            [FromQuery] int pageSize,
            [FromQuery] string? searchTerm,
            ISender sender) => await Send(sender, new GetSuppliersQuery(
                pageNumber <= 0 ? 1 : pageNumber,
                pageSize <= 0 ? 20 : pageSize,
                searchTerm)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.ManageSuppliers);

        group.MapPost("/suppliers", async ([FromBody] CreateSupplierRequest body, ISender sender) =>
            await SendCreated(sender, new CreateSupplierCommand(
                body.CompanyName ?? string.Empty, body.ContactPerson, body.Email, body.Phone,
                body.Website, body.Country, body.Currency, body.Notes)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.ManageSuppliers);

        group.MapGet("/variants/{variantId:guid}/batches", async (Guid variantId, ISender sender) =>
            await Send(sender, new GetInventoryBatchesQuery(variantId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.ManageBatches);

        group.MapPost("/variants/{variantId:guid}/batches", async (
            Guid variantId,
            [FromBody] CreateBatchRequest body,
            ISender sender) => await SendCreated(sender, new CreateInventoryBatchCommand(
                variantId, body.Name, body.SupplierId, body.PurchaseDate,
                body.Currency, body.PurchaseCost, body.ExpectedMargin, body.Notes)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.ManageBatches);

        group.MapPost("/variants/{variantId:guid}/batches/{batchId:guid}/import", async (
            Guid variantId,
            Guid batchId,
            [FromBody] ImportCodesRequest body,
            ISender sender) => await Send(sender, new ImportInventoryCodesCommand(variantId, batchId, body.Codes, body.Note)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Import);

        // Pictures as stock: every uploaded image is one code that the customer later receives as that picture.
        group.MapPost("/variants/{variantId:guid}/batches/{batchId:guid}/import-images", async (
            Guid variantId,
            Guid batchId,
            IFormFileCollection files,
            ISender sender) =>
        {
            if (files.Count == 0 || files.Count > 100)
            {
                return Results.BadRequest(new ProblemDetails { Title = "Bad Request", Detail = "Upload between 1 and 100 images.", Status = 400 });
            }

            var streams = new List<Stream>();
            try
            {
                var items = new List<ImageCodeFile>();
                foreach (var file in files)
                {
                    var stream = file.OpenReadStream();
                    streams.Add(stream);
                    items.Add(new ImageCodeFile(stream, file.FileName, file.ContentType, file.Length));
                }

                return await Send(sender, new ImportImageCodesCommand(variantId, batchId, items));
            }
            finally
            {
                foreach (var stream in streams)
                {
                    await stream.DisposeAsync();
                }
            }
        })
            .RequirePermission(PermissionConstants.Catalog.Inventory.Import)
            .DisableAntiforgery();

        group.MapGet("/variants/{variantId:guid}/codes", async (
            Guid variantId,
            [FromQuery] int pageNumber,
            [FromQuery] int pageSize,
            [FromQuery] string? status,
            [FromQuery] string? searchTerm,
            ISender sender) => await Send(sender, new GetInventoryCodesQuery(
                variantId,
                pageNumber <= 0 ? 1 : pageNumber,
                pageSize <= 0 ? 50 : pageSize,
                status,
                searchTerm)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.ManageCodes);

        group.MapGet("/audit-logs", async (
            [FromQuery] Guid? variantId,
            [FromQuery] int pageNumber,
            [FromQuery] int pageSize,
            ISender sender) => await Send(sender, new GetInventoryAuditLogsQuery(
                variantId,
                pageNumber <= 0 ? 1 : pageNumber,
                pageSize <= 0 ? 50 : pageSize)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapGet("/reservations", async (
            [FromQuery] int pageNumber,
            [FromQuery] int pageSize,
            ISender sender) => await Send(sender, new GetActiveReservationsQuery(
                pageNumber <= 0 ? 1 : pageNumber,
                pageSize <= 0 ? 50 : pageSize)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.View);

        group.MapPost("/reservations/{codeId:guid}/release", async (Guid codeId, ISender sender) =>
            await SendEmpty(sender, new ReleaseInventoryReservationCommand(codeId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPost("/codes/{codeId:guid}/disable", async (Guid codeId, ISender sender) =>
            await SendEmpty(sender, new DisableInventoryCodeCommand(codeId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPost("/codes/{codeId:guid}/enable", async (Guid codeId, ISender sender) =>
            await SendEmpty(sender, new EnableInventoryCodeCommand(codeId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapDelete("/codes/{codeId:guid}", async (Guid codeId, ISender sender) =>
            await SendEmpty(sender, new DeleteInventoryCodeCommand(codeId)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Delete);

        group.MapPost("/codes/{codeId:guid}/reveal", async (
            Guid codeId, RevealInventoryCodeRequest request, HttpContext httpContext, ISender sender) =>
        {
            var ipAddress = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var userAgent = string.IsNullOrWhiteSpace(httpContext.Request.Headers["User-Agent"]) ? "unknown" : httpContext.Request.Headers["User-Agent"].ToString();
            return await Send(sender, new RevealInventoryCodeCommand(codeId, request.Reason ?? string.Empty, ipAddress, userAgent));
        })
        .RequirePermission(PermissionConstants.Catalog.Inventory.RevealCodes);

        group.MapPost("/codes/{codeId:guid}/mark-failed", async (
            Guid codeId, MarkInventoryCodeFailedRequest request, ISender sender) =>
            await SendEmpty(sender, new MarkInventoryCodeFailedCommand(codeId, request.Reason ?? string.Empty)))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPost("/variants/{variantId:guid}/codes/bulk-disable", async (
            Guid variantId,
            [FromBody] BulkCodeIdsRequest body,
            ISender sender) => await Send(sender, new BulkDisableInventoryCodesCommand(variantId, body.CodeIds ?? [])))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Edit);

        group.MapPost("/variants/{variantId:guid}/codes/bulk-delete", async (
            Guid variantId,
            [FromBody] BulkCodeIdsRequest body,
            ISender sender) => await Send(sender, new BulkDeleteInventoryCodesCommand(variantId, body.CodeIds ?? [])))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Delete);

        // Plain-text download of the real codes (the CSV above is masked). Same permission and audit trail as revealing a
        // code; the reason is optional here because the admin is just taking their own stock out as a file.
        group.MapGet("/variants/{variantId:guid}/codes/export-text", async (
            Guid variantId,
            [FromQuery] string? status,
            [FromQuery] string? reason,
            HttpContext httpContext,
            ISender sender) =>
        {
            var ipAddress = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var userAgent = string.IsNullOrWhiteSpace(httpContext.Request.Headers["User-Agent"]) ? "unknown" : httpContext.Request.Headers["User-Agent"].ToString();
            var result = await sender.Send(new ExportInventoryCodesTextQuery(variantId, status, reason, ipAddress, userAgent));
            if (!result.IsSuccess)
            {
                return Results.BadRequest(Problem(result));
            }

            httpContext.Response.Headers["X-Code-Count"] = result.Value.CodeCount.ToString();
            httpContext.Response.Headers["X-Picture-Count"] = result.Value.PictureCount.ToString();
            return Results.File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
        })
        .RequirePermission(PermissionConstants.Catalog.Inventory.RevealCodes);

        // The pictures uploaded as stock, back as a .zip (the text download cannot carry them). Same permission and audit trail.
        group.MapGet("/variants/{variantId:guid}/codes/export-pictures", async (
            Guid variantId,
            [FromQuery] string? status,
            [FromQuery] string? reason,
            HttpContext httpContext,
            ISender sender) =>
        {
            var ipAddress = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var userAgent = string.IsNullOrWhiteSpace(httpContext.Request.Headers["User-Agent"]) ? "unknown" : httpContext.Request.Headers["User-Agent"].ToString();
            var result = await sender.Send(new ExportInventoryPicturesQuery(variantId, status, reason, ipAddress, userAgent));
            if (!result.IsSuccess)
            {
                return Results.BadRequest(Problem(result));
            }

            httpContext.Response.Headers["X-Picture-Count"] = result.Value.PictureCount.ToString();
            httpContext.Response.Headers["X-Missing-Count"] = result.Value.MissingCount.ToString();
            return Results.File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
        })
        .RequirePermission(PermissionConstants.Catalog.Inventory.RevealCodes);

        group.MapGet("/variants/{variantId:guid}/codes/export", async (
            Guid variantId,
            [FromQuery] string? status,
            ISender sender) =>
        {
            var result = await sender.Send(new ExportInventoryCodesQuery(variantId, status));
            if (result.IsSuccess)
            {
                return Results.File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
            }

            return Results.BadRequest(Problem(result));
        })
        .RequirePermission(PermissionConstants.Catalog.Inventory.Export);

        group.MapPost("/products/{productId:guid}/variants/bulk-delete", async (
            Guid productId,
            [FromBody] BulkVariantIdsRequest body,
            ISender sender) => await Send(sender, new BulkDeleteProductVariantsCommand(productId, body.VariantIds ?? [])))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Delete);

        group.MapPost("/products/{productId:guid}/variants/bulk-duplicate", async (
            Guid productId,
            [FromBody] BulkVariantIdsRequest body,
            ISender sender) => await Send(sender, new BulkDuplicateProductVariantsCommand(productId, body.VariantIds ?? [])))
            .RequirePermission(PermissionConstants.Catalog.Inventory.Create);

        group.MapGet("/products/{productId:guid}/variants/codes/export", async (
            Guid productId,
            [FromQuery] Guid[] variantIds,
            [FromQuery] string? status,
            ISender sender) =>
        {
            var result = await sender.Send(new ExportVariantsInventoryCodesQuery(productId, variantIds, status));
            if (result.IsSuccess)
            {
                return Results.File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
            }

            return Results.BadRequest(Problem(result));
        })
        .RequirePermission(PermissionConstants.Catalog.Inventory.Export);
    }

    private static async Task<bool> IsOwnerAsync(HttpContext httpContext, IRbacAuthorizationService rbac)
    {
        var userId = rbac.GetCurrentUserId(httpContext.User);
        return userId is not null && await rbac.IsOwnerAsync(userId.Value, httpContext.RequestAborted);
    }

    private static async Task<Results<Ok<T>, BadRequest<ProblemDetails>>> Send<T>(ISender sender, IRequest<Result<T>> request)
    {
        var result = await sender.Send(request);
        if (result.IsSuccess)
        {
            return TypedResults.Ok(result.Value);
        }

        return TypedResults.BadRequest(Problem(result));
    }

    private static async Task<Results<Ok<Guid>, BadRequest<ProblemDetails>>> SendCreated(ISender sender, IRequest<Result<Guid>> request)
    {
        var result = await sender.Send(request);
        if (result.IsSuccess)
        {
            return TypedResults.Ok(result.Value);
        }

        return TypedResults.BadRequest(Problem(result));
    }

    private static async Task<Results<NoContent, BadRequest<ProblemDetails>>> SendEmpty(ISender sender, IRequest<Result> request)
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
}

internal sealed record CreateVariantRequest(
    string Sku,
    Guid? PlanId,
    decimal? PriceOverride,
    decimal? ComparePrice,
    int SortOrder,
    Guid? MembershipPlanId,
    int LowStockThreshold,
    IReadOnlyList<Guid> OptionIds);

internal sealed record QuickSetChatDeliveryRequest(int Capacity, bool Instant = false, Guid? VariantId = null);

internal sealed record CreateOptionGroupRequest(string Key, string DisplayName, int SortOrder, bool IsRequired, Guid? ParentOptionId = null);
internal sealed record CreateOptionRequest(string Value, string Label, int SortOrder, string? DescriptionHtml = null);
internal sealed record CreateOptionGroupTemplateRequest(string Name, bool IsRequiredDefault);
internal sealed record SaveOptionGroupAsTemplateRequest(string Name);
internal sealed record UpdateOptionGroupTemplateRequest(string Name, bool IsRequiredDefault, IReadOnlyList<OptionGroupTemplateOptionInput> Options);
internal sealed record ImportOptionGroupTemplateRequest(Guid TemplateId, ImportConflictResolution Resolution, IReadOnlyList<Guid>? SelectedOptionIds = null);
internal sealed record CreateOptionDescriptionTemplateRequest(string Name, string DescriptionHtml);
internal sealed record UpdateOptionDescriptionTemplateRequest(string Name, string DescriptionHtml);
internal sealed record CreateSupplierRequest(
    string CompanyName,
    string? ContactPerson,
    string? Email,
    string? Phone,
    string? Website,
    string? Country,
    string Currency,
    string? Notes);
internal sealed record CreateBatchRequest(
    string Name,
    Guid? SupplierId,
    DateTimeOffset? PurchaseDate,
    string Currency,
    decimal PurchaseCost,
    decimal? ExpectedMargin,
    string? Notes);
internal sealed record SetProductVariantPricesRequest(string Field, decimal? Value);
internal sealed record ImportCodesRequest(IReadOnlyList<string> Codes, string? Note = null);

internal sealed record SetVariantFulfillmentModeRequest(FulfillmentMode FulfillmentMode);
internal sealed record GenerateVariantsRequest(IReadOnlyList<IReadOnlyList<Guid>>? Combinations);
internal sealed record SetVariantDescriptionRequest(string? DescriptionHtml, bool? ShowDescriptionInline = null);

internal sealed record UpdateVariantRequest(
    string Sku,
    Guid? PlanId,
    decimal? PriceOverride,
    decimal? ComparePrice,
    int SortOrder,
    ProductVariantStatus Status,
    bool IsVisible,
    Guid? MembershipPlanId,
    int LowStockThreshold,
    IReadOnlyList<Guid> OptionIds,
    decimal? CostPrice = null,
    decimal? MemberPrice = null);

internal sealed record DuplicateVariantRequest(string? SkuSuffix);
internal sealed record BulkUpdateVariantsRequest(
    IReadOnlyList<Guid> VariantIds,
    decimal? PriceOverride,
    ProductVariantStatus? Status);
internal sealed record UpdateOptionGroupRequest(string DisplayName, int SortOrder, bool IsRequired, string? DescriptionHtml = null, bool? ShowDescriptionInline = null);
internal sealed record UpdateOptionRequest(string Label, int SortOrder, string? DescriptionHtml = null, bool? ShowDescriptionInline = null);
internal sealed record ReorderIdsRequest(IReadOnlyList<Guid> OrderedIds);
internal sealed record BulkCodeIdsRequest(IReadOnlyList<Guid> CodeIds);
internal sealed record BulkVariantIdsRequest(IReadOnlyList<Guid> VariantIds);

internal sealed record RevealInventoryCodeRequest(string? Reason);

internal sealed record MarkInventoryCodeFailedRequest(string? Reason);

internal sealed record SetOptionVisibilityRequest(bool Visible);
