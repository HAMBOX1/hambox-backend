namespace HAMBOX.Modules.Catalog.Domain.History;

public enum CatalogOperationSource
{
    Manual = 0,
    Bulk = 1,
    Import = 2,
    Restore = 3,
    System = 4,
}

public enum CatalogChangeKind
{
    Created = 0,
    Updated = 1,
    Deleted = 2,
}

/// <summary>One thing somebody did to the catalog: a form saved, a bulk action, an import, or a restore.</summary>
public sealed class CatalogOperation
{
    private CatalogOperation()
    {
    }

    public Guid Id { get; private set; }
    public CatalogOperationSource Source { get; private set; }

    /// <summary>The command that ran, e.g. "UpdateProduct". The dashboard translates it.</summary>
    public string Name { get; private set; } = string.Empty;
    public string? UserId { get; private set; }
    public string? UserName { get; private set; }
    public DateTimeOffset OccurredOnUtc { get; private set; }

    /// <summary>The import this came from, which still holds the uploaded file.</summary>
    public Guid? PackageJobId { get; private set; }
    public string? FileName { get; private set; }

    /// <summary>For a restore: the operation it undid.</summary>
    public Guid? RestoredOperationId { get; private set; }

    public static CatalogOperation Create(
        CatalogOperationSource source, string name, string? userId, string? userName, DateTimeOffset occurredOnUtc,
        Guid? packageJobId, string? fileName, Guid? restoredOperationId) => new()
        {
            Id = Guid.NewGuid(),
            Source = source,
            Name = name,
            UserId = userId,
            UserName = userName,
            OccurredOnUtc = occurredOnUtc,
            PackageJobId = packageJobId,
            FileName = fileName,
            RestoredOperationId = restoredOperationId,
        };
}

/// <summary>
/// What one operation did to one record. An update holds only the fields that changed; a creation or a deletion holds them all,
/// so a deleted record can be written back as it was.
/// </summary>
public sealed class CatalogChange
{
    private CatalogChange()
    {
    }

    /// <summary>Database-assigned, so it is also the order in which things happened.</summary>
    public long Id { get; private set; }
    public Guid OperationId { get; private set; }
    public string EntityType { get; private set; } = string.Empty;
    public string EntityKey { get; private set; } = string.Empty;
    public string Label { get; private set; } = string.Empty;

    /// <summary>The product, category, collection, filter or template an admin would look the change up under.</summary>
    public string RootType { get; private set; } = string.Empty;
    public Guid RootId { get; private set; }
    public string RootLabel { get; private set; } = string.Empty;
    public CatalogChangeKind Kind { get; private set; }
    public string? BeforeJson { get; private set; }
    public string? AfterJson { get; private set; }

    public static CatalogChange Create(
        string entityType, string entityKey, string label, string rootType, Guid rootId, string rootLabel,
        CatalogChangeKind kind, string? beforeJson, string? afterJson) => new()
        {
            EntityType = entityType,
            EntityKey = entityKey,
            Label = Trim(label),
            RootType = rootType,
            RootId = rootId,
            RootLabel = Trim(rootLabel),
            Kind = kind,
            BeforeJson = beforeJson,
            AfterJson = afterJson,
        };

    public void AttachTo(Guid operationId) => OperationId = operationId;

    private static string Trim(string value) => value.Length <= 300 ? value : value[..300];
}

public enum CatalogRestoreStatus
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
}

/// <summary>One request to restore something, kept whether or not it worked.</summary>
public sealed class CatalogRestoreRun
{
    private CatalogRestoreRun()
    {
    }

    public Guid Id { get; private set; }
    public Guid OperationId { get; private set; }
    public string RequestJson { get; private set; } = "{}";
    public CatalogRestoreStatus Status { get; private set; }
    public string? Error { get; private set; }
    public int RestoredCount { get; private set; }
    public int SkippedCount { get; private set; }
    public Guid? ResultOperationId { get; private set; }
    public string? RequestedBy { get; private set; }
    public DateTimeOffset RequestedOnUtc { get; private set; }
    public DateTimeOffset? FinishedOnUtc { get; private set; }

    public static CatalogRestoreRun Create(Guid operationId, string requestJson, string? requestedBy, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        OperationId = operationId,
        RequestJson = requestJson,
        RequestedBy = requestedBy,
        RequestedOnUtc = now,
    };

    public void Start() => Status = CatalogRestoreStatus.Running;

    public void Complete(int restored, int skipped, Guid? resultOperationId, DateTimeOffset now)
    {
        Status = CatalogRestoreStatus.Completed;
        RestoredCount = restored;
        SkippedCount = skipped;
        ResultOperationId = resultOperationId;
        FinishedOnUtc = now;
    }

    public void Fail(string error, DateTimeOffset now)
    {
        Status = CatalogRestoreStatus.Failed;
        Error = error.Length <= 2000 ? error : error[..2000];
        FinishedOnUtc = now;
    }
}
