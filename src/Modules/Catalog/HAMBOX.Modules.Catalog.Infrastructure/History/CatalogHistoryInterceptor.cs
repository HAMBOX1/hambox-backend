using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace HAMBOX.Modules.Catalog.Infrastructure.History;

/// <summary>
/// Writes the history of every catalog change in the same save as the change itself, so neither can exist without the other.
/// Must be the last interceptor: it records what the others leave behind.
/// </summary>
internal sealed class CatalogHistoryInterceptor(
    CatalogOperationContext operation, ICurrentUserService currentUser, IDateTimeProvider clock) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        RecordAsync(eventData.Context, CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await RecordAsync(eventData.Context, cancellationToken);
        return result;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Release(eventData.Context, EntityState.Unchanged);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Release(eventData.Context, EntityState.Unchanged);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Forget(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Forget(eventData.Context);
        return Task.CompletedTask;
    }

    private async Task RecordAsync(DbContext? context, CancellationToken cancellationToken)
    {
        if (context is not CatalogDbContext db)
        {
            return;
        }

        var changes = await CatalogChangeCapture.CollectAsync(db, db, cancellationToken);
        changes.AddRange(operation.Pending);
        operation.Pending.Clear();
        if (changes.Count == 0)
        {
            return;
        }

        var transactionId = db.Database.CurrentTransaction?.TransactionId;
        if (operation.Header is { } written && operation.HeaderTransactionId != transactionId
            && !await db.CatalogOperations.AsNoTracking().AnyAsync(o => o.Id == written.Id, cancellationToken))
        {
            operation.Header = null; // the transaction that wrote it was rolled back
        }

        if (operation.Header is null)
        {
            var name = operation.Name ?? "System";
            var userId = operation.UserId ?? currentUser.UserId;
            operation.Header = CatalogOperation.Create(
                operation.Source ?? SourceOf(name, userId), name, userId,
                operation.UserId is null || operation.UserId == currentUser.UserId ? currentUser.DisplayName : null,
                clock.UtcNow, operation.PackageJobId, operation.FileName, operation.RestoredOperationId);
            operation.HeaderTransactionId = transactionId;
            db.CatalogOperations.Add(operation.Header);
        }

        changes.ForEach(c => c.AttachTo(operation.Header.Id));
        db.CatalogChanges.AddRange(changes);
    }

    private static CatalogOperationSource SourceOf(string name, string? userId) =>
        name.StartsWith("Bulk", StringComparison.Ordinal) ? CatalogOperationSource.Bulk
        : name.Contains("Import", StringComparison.Ordinal) ? CatalogOperationSource.Import
        : userId is null ? CatalogOperationSource.System
        : CatalogOperationSource.Manual;

    private void Forget(DbContext? context)
    {
        Release(context, EntityState.Added);
        if (operation.Header is { } header && context?.Entry(header).State is EntityState.Added)
        {
            context.Entry(header).State = EntityState.Detached;
            operation.Header = null;
        }
    }

    /// <summary>History rows are never read back through the same context, so they are not kept tracked: a big import saves many times.</summary>
    private static void Release(DbContext? context, EntityState state)
    {
        if (context is null)
        {
            return;
        }

        var detects = context.ChangeTracker.AutoDetectChangesEnabled;
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        foreach (var entry in context.ChangeTracker.Entries<CatalogChange>().Where(e => e.State == state).ToList())
        {
            entry.State = EntityState.Detached;
        }

        context.ChangeTracker.AutoDetectChangesEnabled = detects;
    }
}
