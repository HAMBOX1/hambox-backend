using HAMBOX.Modules.Catalog.Application.Services;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>
/// The purchase limit cells of a product or variant row. A blank cell (null) keeps what applies now; a maximum written as
/// <see cref="ParsedVariantContent.None"/> is read as 0 and means "no maximum".
/// </summary>
public sealed record ParsedLimits(
    int? MaxPerOrder = null, int? MaxPerDay = null, bool? ManualReview = null, bool? EliteExempt = null, IReadOnlyList<string>? Problems = null)
{
    /// <summary>What ClearFields calls the four of them: they are followed, or a variant's own, together.</summary>
    public const string Field = "PurchaseLimits";

    public static EffectiveLimits Unlimited { get; } = new(null, null, false, false);

    /// <summary>The cells of a row; null when all four are blank.</summary>
    public static ParsedLimits? Read(string maxPerOrder, string maxPerDay, string manualReview, string eliteExempt)
    {
        var problems = new List<string>();
        int? Maximum(string column, string cell)
        {
            if (cell.Length == 0 || cell.Equals(ParsedVariantContent.None, StringComparison.OrdinalIgnoreCase))
            {
                return cell.Length == 0 ? null : 0;
            }

            if (int.TryParse(cell, out var number) && number > 0)
            {
                return number;
            }

            problems.Add(Say($"{column} must be a whole number of 1 or more, or {ParsedVariantContent.None} for no maximum.", $"يجب أن يكون {column} رقمًا صحيحًا من 1 فأكثر، أو {ParsedVariantContent.None} لعدم وجود حد أقصى."));
            return null;
        }

        bool? Flag(string column, string cell)
        {
            var value = CatalogImportText.YesNo(cell);
            if (cell.Length > 0 && value is null)
            {
                problems.Add(Say($"{column} must be yes or no.", $"يجب أن يكون {column} إما yes أو no."));
            }

            return value;
        }

        var limits = new ParsedLimits(
            Maximum("MaxPerOrder", maxPerOrder), Maximum("MaxPerDay", maxPerDay), Flag("ManualReview", manualReview), Flag("EliteExempt", eliteExempt),
            problems.Count == 0 ? null : problems);
        return limits == new ParsedLimits() ? null : limits;
    }

    public EffectiveLimits On(EffectiveLimits current) => new(
        MaxPerOrder is { } order ? order == 0 ? null : order : current.PerOrder,
        MaxPerDay is { } day ? day == 0 ? null : day : current.PerUserPerDay,
        ManualReview ?? current.RequiresManualReview,
        EliteExempt ?? current.ExemptMembers);

    /// <summary>The four cells as our export writes them. <paramref name="own"/>: a variant's own limits, where "no maximum" has to be said.</summary>
    public static string[] Cells(EffectiveLimits limits, bool own) =>
    [
        limits.PerOrder?.ToString() ?? (own ? ParsedVariantContent.None : string.Empty),
        limits.PerUserPerDay?.ToString() ?? (own ? ParsedVariantContent.None : string.Empty),
        limits.RequiresManualReview ? "yes" : "no",
        limits.ExemptMembers ? "yes" : "no",
    ];

    /// <summary>The differences, cell by cell. Without a <paramref name="before"/> the variant followed its product, so all four are new to it.</summary>
    public static IEnumerable<CatalogImportChange> Changes(EffectiveLimits? before, EffectiveLimits? after)
    {
        string[] names = ["MaxPerOrder", "MaxPerDay", "ManualReview", "EliteExempt"];
        var old = before is null ? null : Cells(before, true);
        var now = after is null ? null : Cells(after, true);
        return names.Select((name, i) => new CatalogImportChange(name, old?[i], now?[i])).Where(c => c.Before != c.After);
    }
}
