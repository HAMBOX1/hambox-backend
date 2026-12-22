using HAMBOX.Modules.Catalog.Domain.History;
using MediatR;

namespace HAMBOX.Modules.Catalog.Application.Features.History;

/// <summary>
/// What the current request or job is doing, so every save it makes lands in one history entry. Scoped: one per request or job.
/// </summary>
public sealed class CatalogOperationContext
{
    public string? Name { get; set; }
    public CatalogOperationSource? Source { get; set; }

    /// <summary>Who asked for it, when that is not the signed-in user (a background job).</summary>
    public string? UserId { get; set; }
    public Guid? PackageJobId { get; set; }
    public string? FileName { get; set; }
    public Guid? RestoredOperationId { get; set; }

    /// <summary>The history entry already written in this scope, and the transaction it was written in.</summary>
    public CatalogOperation? Header { get; set; }
    public Guid? HeaderTransactionId { get; set; }

    /// <summary>Changes made through another module's context, saved with the next catalog save.</summary>
    public List<CatalogChange> Pending { get; } = [];
}

/// <summary>Names the history entry after the first command of the request.</summary>
public sealed class CatalogOperationNameBehavior<TRequest, TResponse>(CatalogOperationContext operation) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (operation.Name is null)
        {
            var name = typeof(TRequest).Name;
            operation.Name = name.EndsWith("Command", StringComparison.Ordinal) ? name[..^"Command".Length] : name;
        }

        return next(cancellationToken);
    }
}
