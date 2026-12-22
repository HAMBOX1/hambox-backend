using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.BulkEdit;
using HAMBOX.Modules.Catalog.Domain.Packaging;
using HAMBOX.SharedKernel.Errors;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.BulkEdit;

public sealed record BulkEditRunDto(
    Guid Id, CatalogBulkEditStatus Status, string? Error, int ChangedCount, int UnchangedCount, int SkippedCount, Guid? OperationId);

public sealed record BulkEditFileDto(string FileName, byte[] Content);

/// <summary>What the edit would do. Rows come with the ones that need attention first, cut to what a screen can show; the counts cover everything.</summary>
public sealed record PreviewBulkEditQuery(BulkEditRequest Request) : IRequest<Result<BulkEditPlan>>;

/// <summary>The whole preview as a spreadsheet file.</summary>
public sealed record ExportBulkEditPreviewQuery(BulkEditRequest Request) : IRequest<Result<BulkEditFileDto>>;

public sealed record StartBulkEditCommand(BulkEditRequest Request, string Fingerprint) : IRequest<Result<Guid>>;

public sealed record GetBulkEditRunQuery(Guid RunId) : IRequest<Result<BulkEditRunDto>>;

/// <summary>What a finished run changed and what it left out, as a spreadsheet file.</summary>
public sealed record GetBulkEditReportQuery(Guid RunId) : IRequest<Result<BulkEditFileDto>>;

public sealed record BulkEditJobPayload(Guid RunId);

/// <summary>What a run stores: the request exactly as it was previewed.</summary>
public sealed record StoredBulkEdit(BulkEditRequest Request, string Fingerprint)
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public string Write() => JsonSerializer.Serialize(this, Json);

    public static StoredBulkEdit Read(string json) => JsonSerializer.Deserialize<StoredBulkEdit>(json, Json)!;
}

internal sealed class BulkEditHandlers(
    ICatalogDbContext db,
    ICatalogBulkEditor editor,
    ICatalogHistoryReader history,
    IBackgroundJobScheduler jobs,
    ICurrentUserService currentUser,
    ICurrentUserPermissions permissions,
    IDateTimeProvider clock) :
    IRequestHandler<PreviewBulkEditQuery, Result<BulkEditPlan>>,
    IRequestHandler<ExportBulkEditPreviewQuery, Result<BulkEditFileDto>>,
    IRequestHandler<StartBulkEditCommand, Result<Guid>>,
    IRequestHandler<GetBulkEditRunQuery, Result<BulkEditRunDto>>,
    IRequestHandler<GetBulkEditReportQuery, Result<BulkEditFileDto>>
{
    private const int RowsShown = 300;

    public async Task<Result<BulkEditPlan>> Handle(PreviewBulkEditQuery request, CancellationToken cancellationToken)
    {
        var plan = await PlanAsync(request.Request, cancellationToken);
        return plan.IsFailure ? plan : Result.Success(plan.Value with { Rows = plan.Value.Rows.OrderBy(r => r.State).Take(RowsShown).ToList() });
    }

    public async Task<Result<BulkEditFileDto>> Handle(ExportBulkEditPreviewQuery request, CancellationToken cancellationToken)
    {
        var plan = await PlanAsync(request.Request, cancellationToken);
        return plan.IsFailure ? Result.Failure<BulkEditFileDto>(plan.Error) : Result.Success(File("bulk-edit-preview", plan.Value.Rows.SelectMany(Lines)));
    }

    public async Task<Result<Guid>> Handle(StartBulkEditCommand request, CancellationToken cancellationToken)
    {
        // The preview is not optional: its fingerprint is what says the admin saw what is about to happen.
        if (string.IsNullOrWhiteSpace(request.Fingerprint))
        {
            return Result.Failure<Guid>(CatalogErrors.BulkEditPreviewRequired);
        }

        if (Refusal(request.Request) is { } refusal)
        {
            return Result.Failure<Guid>(refusal);
        }

        var recently = clock.UtcNow.AddHours(-1);
        if (await db.CatalogBulkEditRuns.AnyAsync(
                r => (r.Status == CatalogBulkEditStatus.Queued || r.Status == CatalogBulkEditStatus.Running) && r.RequestedOnUtc > recently, cancellationToken))
        {
            return Result.Failure<Guid>(CatalogErrors.BulkEditRunning);
        }

        var run = CatalogBulkEditRun.Create(
            new StoredBulkEdit(request.Request, request.Fingerprint).Write(), currentUser.UserId, currentUser.DisplayName, clock.UtcNow);
        db.CatalogBulkEditRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken);
        await jobs.EnqueueAsync(
            CatalogJobTypes.BulkEdit,
            new BulkEditJobPayload(run.Id),
            new BackgroundJobOptions(
                Queue: BackgroundJobQueues.Reports, Priority: BackgroundJobPriority.High,
                RelatedEntityType: nameof(CatalogBulkEditRun), RelatedEntityId: run.Id.ToString()),
            cancellationToken);
        return Result.Success(run.Id);
    }

    public async Task<Result<BulkEditRunDto>> Handle(GetBulkEditRunQuery request, CancellationToken cancellationToken) =>
        await db.CatalogBulkEditRuns.AsNoTracking().Where(r => r.Id == request.RunId)
            .Select(r => new BulkEditRunDto(r.Id, r.Status, r.Error, r.ChangedCount, r.UnchangedCount, r.SkippedCount, r.OperationId))
            .FirstOrDefaultAsync(cancellationToken) is { } run
            ? Result.Success(run)
            : Result.Failure<BulkEditRunDto>(CatalogErrors.BulkEditNotFound);

    public async Task<Result<BulkEditFileDto>> Handle(GetBulkEditReportQuery request, CancellationToken cancellationToken)
    {
        var run = await db.CatalogBulkEditRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == request.RunId, cancellationToken);
        if (run is not { Status: CatalogBulkEditStatus.Completed })
        {
            return Result.Failure<BulkEditFileDto>(CatalogErrors.BulkEditNotFound);
        }

        var lines = new List<string[]>();
        for (var page = 1; run.OperationId is { } operationId; page++)
        {
            var changes = await history.ChangesAsync(operationId, null, page, 200, cancellationToken);
            foreach (var change in changes.Items)
            {
                lines.AddRange(change.Fields.Select(f => new[] { change.EntityType, change.RootLabel, change.Label, "Changed", f.Name, f.Before ?? "", f.After ?? "", "" }));
            }

            if (page * 200 >= changes.TotalCount)
            {
                break;
            }
        }

        lines.AddRange((run.SkippedJson is null ? [] : JsonSerializer.Deserialize<List<BulkEditRow>>(run.SkippedJson)!).SelectMany(Lines));
        return Result.Success(File("bulk-edit-report", lines));
    }

    private async Task<Result<BulkEditPlan>> PlanAsync(BulkEditRequest request, CancellationToken cancellationToken)
    {
        if (Refusal(request) is { } refusal)
        {
            return Result.Failure<BulkEditPlan>(refusal);
        }

        try
        {
            return Result.Success(await editor.PreviewAsync(request, cancellationToken));
        }
        catch (BulkEditBlockedException ex)
        {
            return Result.Failure<BulkEditPlan>(new Error($"BulkEdit.{ex.Code}", ex.Message));
        }
    }

    /// <summary>Asked here and not in the job, which runs with nobody signed in.</summary>
    private Error? Refusal(BulkEditRequest request) =>
        BulkEditFields.Problem(request) is { } problem ? new Error("BulkEdit.Invalid", problem)
        : BulkEditFields.Permissions(request).All(permissions.Has) ? null
        : CatalogErrors.BulkEditNotPermitted;

    private static IEnumerable<string[]> Lines(BulkEditRow row)
    {
        var notes = string.Join(' ', row.Notes.Select(n => n.Text));
        return row.Fields.Count == 0
            ? [[row.Kind, row.Name, row.Sku ?? "", row.State.ToString(), "", "", "", notes]]
            : row.Fields.Select(f => new[] { row.Kind, row.Name, row.Sku ?? "", row.State.ToString(), f.Name, f.Before ?? "", f.After ?? "", notes });
    }

    private BulkEditFileDto File(string name, IEnumerable<string[]> lines)
    {
        var text = new StringBuilder("Type,Product,SKU / record,Result,Field,Before,After,Notes\r\n");
        foreach (var line in lines)
        {
            text.AppendJoin(',', line.Select(CsvCell.Escape)).Append("\r\n");
        }

        // The byte order mark is what makes Excel read the Arabic correctly.
        return new BulkEditFileDto($"{name}-{clock.UtcNow:yyyyMMdd-HHmm}.csv", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text.ToString())]);
    }
}
