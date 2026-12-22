using HAMBOX.Modules.Catalog.Application.Features.BulkEdit;

namespace HAMBOX.Modules.Catalog.Application.Features.Structure;

public enum StructureTarget
{
    /// <summary>Under a product that is already there (attach, move, consolidate). Choosing the variants' own product rearranges their options.</summary>
    Existing = 0,

    /// <summary>Together under a new product (split, attach to a new parent).</summary>
    New = 1,

    /// <summary>Each one a product of its own (detach).</summary>
    Separate = 2,
}

/// <param name="Group">The group's key or its name.</param>
/// <param name="Value">The option's value or its label. One that isn't there yet is created.</param>
public sealed record StructureOption(string Group, string Value);

/// <param name="Options">The variant's complete new set of options. Null: what it has now, as far as the new parent uses those groups.</param>
/// <param name="NameEn">For <see cref="StructureTarget.Separate"/>: what the new product is called. Null: the variant's name.</param>
public sealed record StructureItem(Guid VariantId, IReadOnlyList<StructureOption>? Options = null, string? NameEn = null, string? NameAr = null);

public sealed record StructureNewParent(string NameEn, string? NameAr = null, Guid? CategoryId = null);

/// <param name="ProductIds">Standalone products (or whole groups) whose variants all come along; <paramref name="Items"/> may still say more about some of them.</param>
/// <param name="KeepContent">What a variant took from its old product and the new one says differently becomes the variant's own.</param>
/// <param name="ArchiveEmptied">Archive the products that end up without variants. Otherwise they stay as they are.</param>
/// <param name="KeepLive">Publish the new products right away when what moves into them is on sale now. Otherwise they are drafts.</param>
public sealed record StructureRequest(
    StructureTarget Target, IReadOnlyList<StructureItem> Items, IReadOnlyList<Guid>? ProductIds = null, Guid? TargetProductId = null,
    StructureNewParent? NewParent = null, bool KeepContent = true, bool ArchiveEmptied = false, bool KeepLive = false);

public sealed record StructureOptionView(string Group, string GroupName, string Value, string Label);

public sealed record StructureRow(
    Guid VariantId, string Sku, string Status, Guid FromProductId, string FromName, string ToName,
    string NameEnBefore, string NameEnAfter, string NameArBefore, string NameArAfter, decimal PriceBefore, decimal PriceAfter,
    IReadOnlyList<StructureOptionView> OptionsBefore, IReadOnlyList<StructureOptionView> OptionsAfter,
    IReadOnlyList<string> KeptFields, bool LiveBefore, bool LiveAfter, bool Blocked, IReadOnlyList<BulkEditNote> Notes);

/// <summary>A product that loses or gains variants.</summary>
/// <param name="ProductId">Null for a product that doesn't exist yet.</param>
public sealed record StructureParent(
    Guid? ProductId, string Name, string StatusBefore, string StatusAfter, int VariantsBefore, int VariantsAfter, bool Blocked, IReadOnlyList<BulkEditNote> Notes);

public sealed record StructureGroupView(string Key, string Name, IReadOnlyList<StructureOptionView> Options);

/// <param name="Groups">The option groups of the target once this is done, for choosing options from.</param>
public sealed record StructurePlan(
    string Fingerprint, int BlockedCount, IReadOnlyList<StructureRow> Rows, IReadOnlyList<StructureParent> Parents, IReadOnlyList<StructureGroupView> Groups);

public sealed record StructureResult(IReadOnlyList<Guid> ProductIds, int MovedCount, Guid? OperationId);

/// <summary>It can't go ahead and nothing was changed; the message is written for the admin.</summary>
public sealed class StructureBlockedException(string code, string message) : Exception(message)
{
    public string Code => code;
}

public interface ICatalogStructureEditor
{
    /// <summary>Works everything out with the code that will do it, and saves nothing.</summary>
    Task<StructurePlan> PreviewAsync(StructureRequest request, CancellationToken cancellationToken);

    /// <summary>Does what was previewed, all of it or nothing.</summary>
    Task<StructureResult> RunAsync(StructureRequest request, string expectedFingerprint, CancellationToken cancellationToken);
}
