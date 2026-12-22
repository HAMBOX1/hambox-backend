using Asp.Versioning.Builder;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Identity.Application.Authorization;
using HAMBOX.Modules.Identity.Presentation.Extensions;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace HAMBOX.Modules.Catalog.Presentation.Endpoints;

/// <summary>Change history of the catalog, and restoring from it.</summary>
public static class CatalogHistoryEndpoints
{
    public static void MapCatalogHistoryEndpoints(this IEndpointRouteBuilder app, ApiVersionSet apiVersionSet)
    {
        var group = app.MapGroup("api/v{version:apiVersion}/catalog/history")
            .WithApiVersionSet(apiVersionSet)
            .WithTags("Catalog History")
            .HasApiVersion(1);

        group.MapGet("/", async (
            [FromQuery] CatalogOperationSource? source, [FromQuery] string? search, [FromQuery] Guid? rootId, [FromQuery] Guid? packageJobId,
            [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] int? page, [FromQuery] int? pageSize, ISender sender) =>
            await Send(sender, new GetCatalogHistoryQuery(new CatalogHistoryFilter(source, search, rootId, packageJobId, from, to, page ?? 1, pageSize ?? 20))))
            .WithName("GetCatalogHistory")
            .RequirePermission(PermissionConstants.Catalog.History.View);

        group.MapGet("/{operationId:guid}", async (Guid operationId, ISender sender) => await Send(sender, new GetCatalogOperationQuery(operationId)))
            .WithName("GetCatalogOperation")
            .RequirePermission(PermissionConstants.Catalog.History.View);

        group.MapGet("/{operationId:guid}/changes", async (
            Guid operationId, [FromQuery] Guid? rootId, [FromQuery] int? page, [FromQuery] int? pageSize, ISender sender) =>
            await Send(sender, new GetCatalogChangesQuery(operationId, rootId, page ?? 1, pageSize ?? 50)))
            .WithName("GetCatalogChanges")
            .RequirePermission(PermissionConstants.Catalog.History.View);

        group.MapPost("/{operationId:guid}/restore/preview", async (Guid operationId, [FromBody] RestoreCatalogRequest body, ISender sender) =>
            await Send(sender, new PreviewCatalogRestoreQuery(body.ToRequest(operationId))))
            .WithName("PreviewCatalogRestore")
            .RequirePermission(PermissionConstants.Catalog.History.Restore);

        group.MapPost("/{operationId:guid}/restore", async (Guid operationId, [FromBody] RestoreCatalogRequest body, ISender sender) =>
            await Send(sender, new StartCatalogRestoreCommand(body.ToRequest(operationId), body.Fingerprint ?? string.Empty)))
            .WithName("StartCatalogRestore")
            .RequirePermission(PermissionConstants.Catalog.History.Restore);

        group.MapGet("/restores/{runId:guid}", async (Guid runId, ISender sender) => await Send(sender, new GetCatalogRestoreRunQuery(runId)))
            .WithName("GetCatalogRestoreRun")
            .RequirePermission(PermissionConstants.Catalog.History.Restore);
    }

    private static async Task<IResult> Send<T>(ISender sender, IRequest<Result<T>> request)
    {
        var result = await sender.Send(request);
        return result.IsSuccess
            ? Results.Ok(result.Value)
            : Results.BadRequest(new ProblemDetails
            {
                Title = "Bad Request", Detail = result.Error.Description, Type = result.Error.Code, Status = StatusCodes.Status400BadRequest,
            });
    }
}

internal sealed record RestoreCatalogRequest(
    CatalogRestoreScope Scope = CatalogRestoreScope.Operation, IReadOnlyList<string>? Roots = null, bool SkipBlocked = false, string? Fingerprint = null)
{
    public CatalogRestoreRequest ToRequest(Guid operationId) => new(operationId, Scope, Roots, SkipBlocked);
}
