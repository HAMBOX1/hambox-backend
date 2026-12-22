using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Modules.Catalog.Application.Features.BulkEdit;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Domain.BulkEdit;
using HAMBOX.Modules.Catalog.Domain.Packaging;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;

/// <summary>Runs a bulk edit an admin previewed and confirmed. The editor finishes the run together with its changes, so a repeat does nothing.</summary>
internal sealed class BulkEditJobHandler(
    IBackgroundJobSerializer serializer,
    CatalogDbContext db,
    ICatalogBulkEditor editor,
    CatalogOperationContext operation,
    IDateTimeProvider clock,
    ILogger<BulkEditJobHandler> logger) : BackgroundJobHandlerBase<BulkEditJobPayload>(serializer)
{
    public override string JobType => CatalogJobTypes.BulkEdit;

    public override async Task HandleAsync(BulkEditJobPayload payload, IBackgroundJobContext context, CancellationToken cancellationToken)
    {
        var run = await db.CatalogBulkEditRuns.FirstOrDefaultAsync(r => r.Id == payload.RunId, cancellationToken);
        if (run is null || run.Status is CatalogBulkEditStatus.Completed or CatalogBulkEditStatus.Failed)
        {
            return;
        }

        run.Start();
        await db.SaveChangesAsync(cancellationToken);
        var stored = StoredBulkEdit.Read(run.RequestJson);
        operation.UserId = run.RequestedBy;

        try
        {
            await editor.RunAsync(payload.RunId, stored.Request, stored.Fingerprint, cancellationToken);
        }
        catch (Exception ex)
        {
            if (ex is not BulkEditBlockedException)
            {
                logger.LogError(ex, "Bulk edit {RunId} failed", payload.RunId);
            }

            db.ChangeTracker.Clear();
            db.ChangeTracker.AutoDetectChangesEnabled = true;
            var failed = await db.CatalogBulkEditRuns.FirstAsync(r => r.Id == payload.RunId, CancellationToken.None);
            if (failed.Status == CatalogBulkEditStatus.Completed)
            {
                return;
            }

            failed.Fail(ex is BulkEditBlockedException ? ex.Message : "The bulk edit could not be completed, so nothing was changed.", clock.UtcNow);
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }
}
