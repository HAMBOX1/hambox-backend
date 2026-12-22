using Asp.Versioning.Builder;
using HAMBOX.Modules.Catalog.Application.Features.Structure;
using HAMBOX.Modules.Identity.Application.Authorization;
using HAMBOX.Modules.Identity.Presentation.Extensions;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace HAMBOX.Modules.Catalog.Presentation.Endpoints;

/// <summary>Detach, attach, move, split and consolidate variants: check, then do what was checked.</summary>
public static class CatalogStructureEndpoints
{
    public static void MapCatalogStructureEndpoints(this IEndpointRouteBuilder app, ApiVersionSet apiVersionSet)
    {
        var group = app.MapGroup("api/v{version:apiVersion}/catalog/structure")
            .WithApiVersionSet(apiVersionSet)
            .WithTags("Catalog Structure")
            .HasApiVersion(1)
            .RequirePermission(PermissionConstants.Catalog.Products.Edit);

        group.MapPost("/preview", async ([FromBody] StructureRequest body, ISender sender) => Reply(await sender.Send(new PreviewStructureQuery(body))))
            .WithName("PreviewCatalogStructure");

        group.MapPost("/", async ([FromBody] MoveVariantsRequest body, ISender sender) =>
            Reply(await sender.Send(new MoveVariantsCommand(body.Request, body.Fingerprint ?? string.Empty))))
            .WithName("MoveCatalogVariants");
    }

    private static IResult Reply<T>(Result<T> result) => result.IsSuccess
        ? Results.Ok(result.Value)
        : Results.BadRequest(new ProblemDetails
        {
            Title = "Bad Request", Detail = result.Error.Description, Type = result.Error.Code, Status = StatusCodes.Status400BadRequest,
        });
}

internal sealed record MoveVariantsRequest(StructureRequest Request, string? Fingerprint = null);
