using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.SharedKernel.Errors;
using HAMBOX.SharedKernel.Results;
using MediatR;

namespace HAMBOX.Modules.Catalog.Application.Features.Structure;

/// <summary>What moving these variants would do. Nothing is saved.</summary>
public sealed record PreviewStructureQuery(StructureRequest Request) : IRequest<Result<StructurePlan>>;

/// <summary>Moves the variants exactly as previewed, or not at all.</summary>
public sealed record MoveVariantsCommand(StructureRequest Request, string Fingerprint) : IRequest<Result<StructureResult>>;

internal sealed class StructureHandlers(ICatalogStructureEditor editor, ICurrentUserPermissions permissions) :
    IRequestHandler<PreviewStructureQuery, Result<StructurePlan>>,
    IRequestHandler<MoveVariantsCommand, Result<StructureResult>>
{
    public Task<Result<StructurePlan>> Handle(PreviewStructureQuery request, CancellationToken cancellationToken) =>
        TryAsync(() => editor.PreviewAsync(request.Request, cancellationToken));

    public Task<Result<StructureResult>> Handle(MoveVariantsCommand request, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(request.Fingerprint)
            ? Task.FromResult(Result.Failure<StructureResult>(new Error("Structure.PreviewRequired", "Check what will happen first.")))
            : TryAsync(() => editor.RunAsync(request.Request, request.Fingerprint, cancellationToken));

    /// <summary>It changes products and what they sell, so it needs the right to edit both.</summary>
    private async Task<Result<T>> TryAsync<T>(Func<Task<T>> act)
    {
        if (!permissions.Has(CatalogPermissions.ProductsEdit) || !permissions.Has(CatalogPermissions.InventoryEdit))
        {
            return Result.Failure<T>(new Error("Structure.NotAllowed", "You need the right to edit products and their variants."));
        }

        try
        {
            return Result.Success(await act());
        }
        catch (StructureBlockedException ex)
        {
            return Result.Failure<T>(new Error($"Structure.{ex.Code}", ex.Message));
        }
    }
}
