namespace HAMBOX.Modules.Catalog.Application.Features.History;

public enum CatalogRestoreScope
{
    /// <summary>Undo this one operation and keep everything done since.</summary>
    Operation = 0,

    /// <summary>Undo this operation and everything after it.</summary>
    BackToBefore = 1,
}

/// <param name="Roots">Limits the restore to these products, categories and so on ("Product:id"). Empty means all of them.</param>
/// <param name="SkipBlocked">Restore what is safe and leave the rest. Without it a single blocked record stops everything.</param>
public sealed record CatalogRestoreRequest(
    Guid OperationId, CatalogRestoreScope Scope = CatalogRestoreScope.Operation, IReadOnlyList<string>? Roots = null, bool SkipBlocked = false);

public enum CatalogRestoreAction
{
    /// <summary>Put the previous values back.</summary>
    Update = 0,

    /// <summary>The operation created it, so it goes away again.</summary>
    Remove = 1,

    /// <summary>The operation deleted it, so it comes back.</summary>
    BringBack = 2,

    /// <summary>Already in the wanted state.</summary>
    Nothing = 3,

    /// <summary>Can't be restored safely; the reason says why.</summary>
    Blocked = 4,
}

public sealed record CatalogRestoreField(string Name, string? Current, string? Restored);

public sealed record CatalogRestoreRow(
    string RootType, Guid RootId, string RootLabel, string EntityType, string EntityKey, string Label,
    CatalogRestoreAction Action, string? Reason, IReadOnlyList<CatalogRestoreField> Fields);

public sealed record CatalogRestorePlan(
    string Fingerprint, int UpdateCount, int RemoveCount, int BringBackCount, int NothingCount, int BlockedCount,
    IReadOnlyList<CatalogRestoreRow> Rows)
{
    public int RestoreCount => UpdateCount + RemoveCount + BringBackCount;
}

public sealed record CatalogRestoreOutcome(int Restored, int Skipped, Guid? OperationId);

/// <summary>The restore can't go ahead; the message is written for the admin.</summary>
public sealed class CatalogRestoreBlockedException(string message) : Exception(message);

public interface ICatalogRestorer
{
    Task<CatalogRestorePlan> PreviewAsync(CatalogRestoreRequest request, CancellationToken cancellationToken);

    /// <summary>Runs the plan the preview showed, all of it or nothing, and checks the result before committing.</summary>
    Task<CatalogRestoreOutcome> RestoreAsync(CatalogRestoreRequest request, string? expectedFingerprint, CancellationToken cancellationToken);
}
