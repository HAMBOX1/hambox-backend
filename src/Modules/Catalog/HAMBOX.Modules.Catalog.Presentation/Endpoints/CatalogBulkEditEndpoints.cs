using Asp.Versioning.Builder;
using HAMBOX.Modules.Catalog.Application.Features.BulkEdit;
using HAMBOX.Modules.Identity.Application.Authorization;
using HAMBOX.Modules.Identity.Presentation.Extensions;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace HAMBOX.Modules.Catalog.Presentation.Endpoints;

/// <summary>
/// Editing many products and variants at once: check, then run what was checked. Opening it needs only the right to see products;
/// the handler asks for the rights of the fields that are really being changed.
/// </summary>
public static class CatalogBulkEditEndpoints
{
    public static void MapCatalogBulkEditEndpoints(this IEndpointRouteBuilder app, ApiVersionSet apiVersionSet)
    {
        var group = app.MapGroup("api/v{version:apiVersion}/catalog/bulk-edit")
            .WithApiVersionSet(apiVersionSet)
            .WithTags("Catalog Bulk Edit")
            .HasApiVersion(1)
            .RequirePermission(PermissionConstants.Catalog.Products.View);

        group.MapPost("/preview", async ([FromBody] BulkEditRequest body, ISender sender) => Reply(await sender.Send(new PreviewBulkEditQuery(body)), Results.Ok))
            .WithName("PreviewCatalogBulkEdit");

        group.MapPost("/preview/file", async ([FromBody] BulkEditRequest body, ISender sender) => Reply(await sender.Send(new ExportBulkEditPreviewQuery(body)), Download))
            .WithName("ExportCatalogBulkEditPreview");

        group.MapPost("/", async ([FromBody] StartBulkEditRequest body, ISender sender) =>
            Reply(await sender.Send(new StartBulkEditCommand(body.Request, body.Fingerprint ?? string.Empty)), id => Results.Ok(id)))
            .WithName("StartCatalogBulkEdit");

        group.MapGet("/{runId:guid}", async (Guid runId, ISender sender) => Reply(await sender.Send(new GetBulkEditRunQuery(runId)), Results.Ok))
            .WithName("GetCatalogBulkEditRun");

        group.MapGet("/{runId:guid}/file", async (Guid runId, ISender sender) => Reply(await sender.Send(new GetBulkEditReportQuery(runId)), Download))
            .WithName("GetCatalogBulkEditReport");
    }

    private static IResult Download(BulkEditFileDto file) => Results.File(file.Content, "text/csv", file.FileName);

    private static IResult Reply<T>(Result<T> result, Func<T, IResult> success) => result.IsSuccess
        ? success(result.Value)
        : Results.BadRequest(new ProblemDetails
        {
            Title = "Bad Request", Detail = result.Error.Description, Type = result.Error.Code, Status = StatusCodes.Status400BadRequest,
        });
}

internal sealed record StartBulkEditRequest(BulkEditRequest Request, string? Fingerprint = null);
