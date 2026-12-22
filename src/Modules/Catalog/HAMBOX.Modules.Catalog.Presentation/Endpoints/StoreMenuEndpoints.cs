using Asp.Versioning.Builder;
using HAMBOX.Modules.Catalog.Application.Features.StoreMenu;
using HAMBOX.Modules.Identity.Application.Authorization;
using HAMBOX.Modules.Identity.Presentation.Extensions;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace HAMBOX.Modules.Catalog.Presentation.Endpoints;

/// <summary>The store's menu: what customers see, and the admin's editor.</summary>
internal static class StoreMenuEndpoints
{
    public static void MapStoreMenuEndpoints(this IEndpointRouteBuilder app, ApiVersionSet apiVersionSet)
    {
        app.MapGet("api/v{version:apiVersion}/storefront/menu", async (ISender sender) => Reply(await sender.Send(new GetStoreMenuQuery())))
            .WithApiVersionSet(apiVersionSet).HasApiVersion(1).WithTags("Storefront").WithName("GetStoreMenu").AllowAnonymous();

        var group = app.MapGroup("api/v{version:apiVersion}/store-menu").WithApiVersionSet(apiVersionSet).WithTags("Store Menu").HasApiVersion(1);
        group.MapGet("", async (ISender sender) => Reply(await sender.Send(new GetStoreMenuEditorQuery())))
            .WithName("GetStoreMenuEditor").RequirePermission(PermissionConstants.Catalog.Categories.View);
        group.MapGet("approved", async (ISender sender) => Reply(await sender.Send(new GetApprovedStoreMenuQuery())))
            .WithName("GetApprovedStoreMenu").RequirePermission(PermissionConstants.Catalog.Categories.View);
        group.MapPost("preview", async ([FromBody] StoreMenuRequest body, ISender sender) => Reply(await sender.Send(new PreviewStoreMenuQuery(body.Items ?? []))))
            .WithName("PreviewStoreMenu").RequirePermission(PermissionConstants.Catalog.Categories.View);
        group.MapPut("", async ([FromBody] StoreMenuRequest body, ISender sender) => Reply(await sender.Send(new SaveStoreMenuCommand(body.Version ?? string.Empty, body.Items ?? []))))
            .WithName("SaveStoreMenu").RequirePermission(PermissionConstants.Catalog.Categories.Edit);
    }

    private static IResult Reply<T>(Result<T> result) => result.IsSuccess
        ? Results.Ok(result.Value)
        : Results.Problem(result.Error.Description, title: "Bad Request", type: result.Error.Code,
            statusCode: result.Error == StoreMenuErrors.ChangedMeanwhile ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest);
}

internal sealed record StoreMenuRequest(string? Version, IReadOnlyList<StoreMenuItemInput>? Items);
