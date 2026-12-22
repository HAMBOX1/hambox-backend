namespace HAMBOX.Modules.Catalog.Domain.BulkEdit;

public enum CatalogBulkEditStatus
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
}

/// <summary>One bulk edit an admin confirmed, kept whether or not it worked.</summary>
public sealed class CatalogBulkEditRun
{
    private CatalogBulkEditRun()
    {
    }

    public Guid Id { get; private set; }
    public string RequestJson { get; private set; } = "{}";
    public CatalogBulkEditStatus Status { get; private set; }
    public string? Error { get; private set; }
    public int ChangedCount { get; private set; }
    public int UnchangedCount { get; private set; }

    /// <summary>The records left out, with the reason for each.</summary>
    public string? SkippedJson { get; private set; }
    public int SkippedCount { get; private set; }

    /// <summary>The history entry it made, which can undo it.</summary>
    public Guid? OperationId { get; private set; }
    public string? RequestedBy { get; private set; }
    public string? RequestedByName { get; private set; }
    public DateTimeOffset RequestedOnUtc { get; private set; }
    public DateTimeOffset? FinishedOnUtc { get; private set; }

    public static CatalogBulkEditRun Create(string requestJson, string? requestedBy, string? requestedByName, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        RequestJson = requestJson,
        RequestedBy = requestedBy,
        RequestedByName = requestedByName,
        RequestedOnUtc = now,
    };

    public void Start() => Status = CatalogBulkEditStatus.Running;

    public void Complete(int changed, int unchanged, int skipped, string? skippedJson, Guid? operationId, DateTimeOffset now)
    {
        Status = CatalogBulkEditStatus.Completed;
        ChangedCount = changed;
        UnchangedCount = unchanged;
        SkippedCount = skipped;
        SkippedJson = skippedJson;
        OperationId = operationId;
        FinishedOnUtc = now;
    }

    public void Fail(string error, DateTimeOffset now)
    {
        Status = CatalogBulkEditStatus.Failed;
        Error = error.Length <= 2000 ? error : error[..2000];
        FinishedOnUtc = now;
    }
}
