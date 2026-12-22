using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Domain.Packaging;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;

/// <summary>Runs a restore an admin previewed and confirmed. Repeating it is safe: what is already restored is left alone.</summary>
internal sealed class RestoreCatalogJobHandler(
    IBackgroundJobSerializer serializer,
    CatalogDbContext db,
    ICatalogRestorer restorer,
    CatalogOperationContext operation,
    IDateTimeProvider clock,
    ILogger<RestoreCatalogJobHandler> logger) : BackgroundJobHandlerBase<RestoreCatalogJobPayload>(serializer)
{
    public override string JobType => CatalogJobTypes.RestoreHistory;

    public override async Task HandleAsync(RestoreCatalogJobPayload payload, IBackgroundJobContext context, CancellationToken cancellationToken)
    {
        var run = await db.CatalogRestoreRuns.FirstOrDefaultAsync(r => r.Id == payload.RunId, cancellationToken);
        if (run is null || run.Status is CatalogRestoreStatus.Completed or CatalogRestoreStatus.Failed)
        {
            return;
        }

        run.Start();
        await db.SaveChangesAsync(cancellationToken);
        var stored = StoredCatalogRestore.Read(run.RequestJson);
        operation.UserId = run.RequestedBy;

        try
        {
            var outcome = await restorer.RestoreAsync(stored.Request, stored.Fingerprint, cancellationToken);
            await FinishAsync(payload.RunId, r => r.Complete(outcome.Restored, outcome.Skipped, outcome.OperationId, clock.UtcNow));
        }
        catch (Exception ex)
        {
            if (ex is not CatalogRestoreBlockedException)
            {
                logger.LogError(ex, "Catalog restore {RunId} failed", payload.RunId);
            }

            await FinishAsync(payload.RunId, r => r.Fail(
                ex is CatalogRestoreBlockedException ? ex.Message : "The restore could not be completed, so nothing was changed.", clock.UtcNow));
        }
    }

    private async Task FinishAsync(Guid runId, Action<CatalogRestoreRun> finish)
    {
        db.ChangeTracker.Clear();
        finish(await db.CatalogRestoreRuns.FirstAsync(r => r.Id == runId));
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
