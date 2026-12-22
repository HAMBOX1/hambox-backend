using System.Text.Json;
using System.Text.Json.Serialization;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Domain.Packaging;
using HAMBOX.SharedKernel.Errors;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.History;

/// <param name="Records">The first few products, categories and so on it touched.</param>
public sealed record CatalogOperationDto(
    Guid Id, CatalogOperationSource Source, string Name, string? UserName, DateTimeOffset OccurredOnUtc,
    Guid? PackageJobId, string? FileName, Guid? RestoredOperationId, bool WasRestored,
    int CreatedCount, int UpdatedCount, int DeletedCount, int RecordCount, IReadOnlyList<string> Records);

public sealed record CatalogChangeFieldDto(string Name, string? Before, string? After);

public sealed record CatalogChangeDto(
    long Id, string RootType, Guid RootId, string RootLabel, string EntityType, string Label, CatalogChangeKind Kind, IReadOnlyList<CatalogChangeFieldDto> Fields);

public sealed record CatalogRestoreRunDto(
    Guid Id, CatalogRestoreStatus Status, string? Error, int RestoredCount, int SkippedCount, Guid? ResultOperationId);

public sealed record CatalogHistoryFilter(
    CatalogOperationSource? Source, string? Search, Guid? RootId, Guid? PackageJobId, DateTimeOffset? From, DateTimeOffset? To, int Page, int PageSize);

/// <summary>Reads the history for the dashboard: ids shown as names, costs only to those allowed to see them.</summary>
public interface ICatalogHistoryReader
{
    Task<PagedResult<CatalogOperationDto>> ListAsync(CatalogHistoryFilter filter, Guid? operationId, CancellationToken cancellationToken);

    Task<PagedResult<CatalogChangeDto>> ChangesAsync(Guid operationId, Guid? rootId, int page, int pageSize, CancellationToken cancellationToken);
}

public sealed record GetCatalogHistoryQuery(CatalogHistoryFilter Filter) : IRequest<Result<PagedResult<CatalogOperationDto>>>;

public sealed record GetCatalogOperationQuery(Guid OperationId) : IRequest<Result<CatalogOperationDto>>;

public sealed record GetCatalogChangesQuery(Guid OperationId, Guid? RootId, int Page, int PageSize) : IRequest<Result<PagedResult<CatalogChangeDto>>>;

public sealed record PreviewCatalogRestoreQuery(CatalogRestoreRequest Request) : IRequest<Result<CatalogRestorePlan>>;

public sealed record StartCatalogRestoreCommand(CatalogRestoreRequest Request, string Fingerprint) : IRequest<Result<Guid>>;

public sealed record GetCatalogRestoreRunQuery(Guid RunId) : IRequest<Result<CatalogRestoreRunDto>>;

public sealed record RestoreCatalogJobPayload(Guid RunId);

/// <summary>What a restore run stores: the request exactly as it was previewed.</summary>
public sealed record StoredCatalogRestore(CatalogRestoreRequest Request, string Fingerprint)
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public string Write() => JsonSerializer.Serialize(this, Json);

    public static StoredCatalogRestore Read(string json) => JsonSerializer.Deserialize<StoredCatalogRestore>(json, Json)!;
}

internal sealed class CatalogHistoryHandlers(
    ICatalogDbContext db,
    ICatalogHistoryReader reader,
    ICatalogRestorer restorer,
    IBackgroundJobScheduler jobs,
    ICurrentUserService currentUser,
    IDateTimeProvider clock) :
    IRequestHandler<GetCatalogHistoryQuery, Result<PagedResult<CatalogOperationDto>>>,
    IRequestHandler<GetCatalogOperationQuery, Result<CatalogOperationDto>>,
    IRequestHandler<GetCatalogChangesQuery, Result<PagedResult<CatalogChangeDto>>>,
    IRequestHandler<PreviewCatalogRestoreQuery, Result<CatalogRestorePlan>>,
    IRequestHandler<StartCatalogRestoreCommand, Result<Guid>>,
    IRequestHandler<GetCatalogRestoreRunQuery, Result<CatalogRestoreRunDto>>
{
    public async Task<Result<PagedResult<CatalogOperationDto>>> Handle(GetCatalogHistoryQuery request, CancellationToken cancellationToken) =>
        Result.Success(await reader.ListAsync(request.Filter, null, cancellationToken));

    public async Task<Result<CatalogOperationDto>> Handle(GetCatalogOperationQuery request, CancellationToken cancellationToken)
    {
        var page = await reader.ListAsync(new CatalogHistoryFilter(null, null, null, null, null, null, 1, 1), request.OperationId, cancellationToken);
        return page.Items.Count == 0 ? Result.Failure<CatalogOperationDto>(CatalogErrors.HistoryOperationNotFound) : Result.Success(page.Items.First());
    }

    public async Task<Result<PagedResult<CatalogChangeDto>>> Handle(GetCatalogChangesQuery request, CancellationToken cancellationToken) =>
        Result.Success(await reader.ChangesAsync(request.OperationId, request.RootId, request.Page, request.PageSize, cancellationToken));

    public async Task<Result<CatalogRestorePlan>> Handle(PreviewCatalogRestoreQuery request, CancellationToken cancellationToken) =>
        await ProblemAsync(request.Request, cancellationToken) is { } problem
            ? Result.Failure<CatalogRestorePlan>(problem)
            : Result.Success(await restorer.PreviewAsync(request.Request, cancellationToken));

    public async Task<Result<Guid>> Handle(StartCatalogRestoreCommand request, CancellationToken cancellationToken)
    {
        // The preview is not optional: its fingerprint is what says the admin saw what is about to happen.
        if (string.IsNullOrWhiteSpace(request.Fingerprint))
        {
            return Result.Failure<Guid>(CatalogErrors.HistoryPreviewRequired);
        }

        if (await ProblemAsync(request.Request, cancellationToken) is { } problem)
        {
            return Result.Failure<Guid>(problem);
        }

        var recently = clock.UtcNow.AddHours(-1);
        if (await db.CatalogRestoreRuns.AnyAsync(
                r => (r.Status == CatalogRestoreStatus.Queued || r.Status == CatalogRestoreStatus.Running) && r.RequestedOnUtc > recently, cancellationToken))
        {
            return Result.Failure<Guid>(CatalogErrors.HistoryRestoreRunning);
        }

        var run = CatalogRestoreRun.Create(
            request.Request.OperationId, new StoredCatalogRestore(request.Request, request.Fingerprint).Write(), currentUser.UserId, clock.UtcNow);
        db.CatalogRestoreRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken);
        await jobs.EnqueueAsync(
            CatalogJobTypes.RestoreHistory,
            new RestoreCatalogJobPayload(run.Id),
            new BackgroundJobOptions(
                Queue: BackgroundJobQueues.Reports, Priority: BackgroundJobPriority.High,
                RelatedEntityType: nameof(CatalogRestoreRun), RelatedEntityId: run.Id.ToString()),
            cancellationToken);
        return Result.Success(run.Id);
    }

    public async Task<Result<CatalogRestoreRunDto>> Handle(GetCatalogRestoreRunQuery request, CancellationToken cancellationToken) =>
        await db.CatalogRestoreRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == request.RunId, cancellationToken) is { } run
            ? Result.Success(new CatalogRestoreRunDto(run.Id, run.Status, run.Error, run.RestoredCount, run.SkippedCount, run.ResultOperationId))
            : Result.Failure<CatalogRestoreRunDto>(CatalogErrors.HistoryOperationNotFound);

    private async Task<Error?> ProblemAsync(CatalogRestoreRequest request, CancellationToken cancellationToken) =>
        !await db.CatalogOperations.AnyAsync(o => o.Id == request.OperationId, cancellationToken) ? CatalogErrors.HistoryOperationNotFound
        : (request.Roots ?? []).Any(r => !Guid.TryParse(r[(r.IndexOf(':') + 1)..], out _)) ? CatalogErrors.HistoryRecordInvalid
        : null;
}
