using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Application.Errors;
using HAMBOX.Modules.Suppliers.Application.Services;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Suppliers.Application.Features.Suppliers;

/// <summary>Whether the prices this supplier reports drive the store, instead of the buying prices typed on its links.</summary>
public sealed record SetSupplierUseLiveCostCommand(Guid SupplierId, bool Use) : IRequest<Result>;

internal sealed class SetSupplierUseLiveCostCommandHandler(ISuppliersDbContext dbContext, ICurrentUserService currentUser)
    : IRequestHandler<SetSupplierUseLiveCostCommand, Result>
{
    public async Task<Result> Handle(SetSupplierUseLiveCostCommand request, CancellationToken cancellationToken)
    {
        var supplier = await dbContext.Suppliers.FirstOrDefaultAsync(s => s.Id == request.SupplierId, cancellationToken);
        if (supplier is null)
        {
            return Result.Failure(SupplierErrors.NotFound);
        }

        if (supplier.UseLiveCost != request.Use)
        {
            supplier.SetUseLiveCost(request.Use);
            SupplierAuditWriter.Record(dbContext, supplier.Id, SupplierAuditAction.LiveCostUseChanged, currentUser.UserId,
                System.Text.Json.JsonSerializer.Serialize(new { useLiveCost = request.Use }));
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return Result.Success();
    }
}

/// <summary>Accepts a price drop that was held. Carries the price the admin saw, so a newer one is never accepted by mistake.</summary>
public sealed record AcceptPendingSupplierCostCommand(Guid SupplierId, Guid MappingId, decimal Cost, string Currency) : IRequest<Result>;

internal sealed class AcceptPendingSupplierCostCommandHandler(ISuppliersDbContext dbContext, ICurrentUserService currentUser)
    : IRequestHandler<AcceptPendingSupplierCostCommand, Result>
{
    public async Task<Result> Handle(AcceptPendingSupplierCostCommand request, CancellationToken cancellationToken)
    {
        var row = await dbContext.SupplierProductAvailabilities.FirstOrDefaultAsync(
            a => a.SupplierProductMappingId == request.MappingId && a.SupplierId == request.SupplierId, cancellationToken);
        if (row is null)
        {
            return Result.Failure(SupplierErrors.MappingNotFound);
        }

        var old = row.LiveCost;
        if (!row.AcceptPendingCost(request.Cost, request.Currency, DateTimeOffset.UtcNow))
        {
            return Result.Failure(SupplierErrors.PendingCostChanged);
        }

        SupplierAuditWriter.Record(dbContext, request.SupplierId, SupplierAuditAction.LiveCostAccepted, currentUser.UserId,
            System.Text.Json.JsonSerializer.Serialize(new { mappingId = request.MappingId, old, @new = request.Cost, currency = request.Currency }));
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The five-minute sync wrote the row in between: the admin has to look at the current price again.
            return Result.Failure(SupplierErrors.PendingCostChanged);
        }

        return Result.Success();
    }
}
