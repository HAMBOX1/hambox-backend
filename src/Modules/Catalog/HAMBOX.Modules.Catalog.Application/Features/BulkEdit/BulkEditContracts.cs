using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Domain.Enums;

namespace HAMBOX.Modules.Catalog.Application.Features.BulkEdit;

public enum BulkEditScope
{
    Products = 0,
    Variants = 1,
    Both = 2,
}

public enum BulkEditAction
{
    Set = 0,
    Clear = 1,
    Add = 2,
    Remove = 3,
    Replace = 4,
    IncreasePercent = 5,
    DecreasePercent = 6,
    IncreaseAmount = 7,
    DecreaseAmount = 8,

    /// <summary>A price worked out from the normal price: 20 means 20% away from it.</summary>
    PercentOff = 9,

    /// <summary>Give up the variant's own price and follow its product again.</summary>
    Inherit = 10,
    Activate = 11,
    Deactivate = 12,
    Archive = 13,

    /// <summary>Bring an archived product back as a draft.</summary>
    Restore = 14,
}

public enum BulkEditRounding
{
    Cents = 0,
    Whole = 1,

    /// <summary>Up to the next price ending in .99.</summary>
    Ends99 = 2,
}

/// <summary>Chosen products and variants, or every product the list's filters match. Variants of a chosen product come with it when the scope has variants.</summary>
public sealed record BulkEditSelection(
    IReadOnlyList<Guid>? ProductIds = null, IReadOnlyList<Guid>? VariantIds = null, bool SelectAllMatching = false,
    string? SearchTerm = null, ProductStatus? Status = null, Guid? CategoryId = null, Guid? CollectionId = null);

/// <param name="Amount">A price in USD, a percentage, or a number, depending on the field and the action.</param>
/// <param name="Key">The filter's key, the text to find in names, or the badge colour.</param>
/// <param name="Values">Ids of categories and internal categories, keys of filter values, or the badge in English and Arabic.</param>
public sealed record BulkEditChange(
    string Field, BulkEditAction Action, decimal? Amount = null, string? Text = null, string? Key = null, IReadOnlyList<string>? Values = null,
    DateTimeOffset? StartsOn = null, DateTimeOffset? EndsOn = null, BulkEditRounding Rounding = BulkEditRounding.Cents);

/// <param name="SkipBlocked">Change what can be changed and leave the rest. Without it a single blocked record stops everything.</param>
public sealed record BulkEditRequest(
    BulkEditSelection Selection, BulkEditScope Scope, IReadOnlyList<BulkEditChange> Changes, bool IncludeArchived = false, bool SkipBlocked = false);

public enum BulkEditRowState
{
    Blocked = 0,
    Changed = 1,
    Skipped = 2,
    Unchanged = 3,
}

/// <summary>Why a record is left out, or what to know about it. The dashboard translates the code; the text is the fallback.</summary>
public sealed record BulkEditNote(string Code, string Text, IReadOnlyList<string> Args);

/// <param name="Dependent">Not chosen by the admin: it changes because a chosen record does.</param>
public sealed record BulkEditRow(
    string Kind, Guid Id, Guid ProductId, string Name, string? Sku, string Status, BulkEditRowState State, bool Dependent,
    IReadOnlyList<BulkEditNote> Notes, IReadOnlyList<CatalogChangeFieldDto> Fields);

/// <summary>A chosen field that this kind of record doesn't have, so nothing happens to it there.</summary>
public sealed record BulkEditNotApplicable(string Field, string Kind, int Count);

public sealed record BulkEditPlan(
    string Fingerprint, int ProductCount, int VariantCount, int LiveCount,
    int ChangedCount, int DependentCount, int UnchangedCount, int SkippedCount, int BlockedCount,
    IReadOnlyList<BulkEditNotApplicable> NotApplicable, IReadOnlyList<BulkEditRow> Rows);

/// <summary>The bulk edit can't go ahead; the message is written for the admin.</summary>
public sealed class BulkEditBlockedException(string code, string message) : Exception(message)
{
    public string Code => code;
}

public interface ICatalogBulkEditor
{
    /// <summary>Works out every change with the code that will make it, and saves nothing.</summary>
    Task<BulkEditPlan> PreviewAsync(BulkEditRequest request, CancellationToken cancellationToken);

    /// <summary>Makes the previewed changes and marks the run completed, all in one transaction, so a run can never be applied twice.</summary>
    Task RunAsync(Guid runId, BulkEditRequest request, string expectedFingerprint, CancellationToken cancellationToken);
}
