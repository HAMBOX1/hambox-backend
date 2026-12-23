using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Enums;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>
/// The one path from a parsed file to the plan. Validation reports this plan and the import job applies it, so corrections,
/// references, operation modes and duplicate handling can never differ between the preview and the run.
/// </summary>
public static class CatalogImportPlanner
{
    public static async Task<CatalogImportPlan> PlanAsync(
        ParsedCatalogPackage package,
        ICatalogDbContext db,
        CatalogSkuStrategy skuStrategy,
        CatalogImportMode mode,
        CatalogDuplicateStrategy strategy,
        IReadOnlyList<CatalogImportCorrection>? corrections,
        IReadOnlyList<CatalogImportRowOverride>? rowOverrides,
        bool allowCosts,
        ICatalogExchangeRates exchangeRates,
        CancellationToken cancellationToken)
    {
        // The preview runs in the admin's culture and the job in the server's: a minus sign or a decimal point written differently would
        // look like a catalog that changed in between. (Set in an async method, so it ends with it.)
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        package = CatalogImportCorrectionApplier.Apply(package, corrections);
        package = await CatalogImportLookupResolver.ResolveAsync(package, db, cancellationToken, corrections);
        var converts = (package.Prices ?? []).Any(p => !p.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase));
        var rates = converts ? await exchangeRates.GetAsync(cancellationToken) : null;
        var plan = await CatalogImportMatcher.BuildPlanAsync(
            package, db, skuStrategy, cancellationToken, mode, strategy, rowOverrides, new CatalogPriceContext(allowCosts, rates));
        return ApplyStrategy(plan, strategy, rowOverrides ?? []);
    }

    /// <summary>A short stamp of everything the plan would do. Different stamps mean the catalog, or the choices made, changed in between.</summary>
    public static string Fingerprint(CatalogImportValidationReport report)
    {
        var text = new StringBuilder();
        foreach (var row in report.Rows)
        {
            text.Append(row.EntityType).Append('|').Append(row.RowNumber).Append('|').Append(row.Label).Append('|').Append(row.Status);
            foreach (var change in row.Changes ?? [])
            {
                text.Append('|').Append(change.Field).Append('=').Append(change.Stamp ?? $"{change.Before}>{change.After}");
            }

            text.Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>
    /// Skip and Rename for categories and internal categories. Products and variants resolve theirs inside the matcher, because
    /// there the choice changes which rules a row must pass.
    /// </summary>
    private static CatalogImportPlan ApplyStrategy(
        CatalogImportPlan plan, CatalogDuplicateStrategy strategy, IReadOnlyList<CatalogImportRowOverride> overrides)
    {
        var byRow = overrides
            .GroupBy(o => (o.EntityType, o.RowNumber))
            .ToDictionary(g => g.Key, g => g.Last().Strategy);

        IReadOnlyList<CatalogImportPlanRow<TRow>> Decide<TRow>(
            string entityType, IReadOnlyList<CatalogImportPlanRow<TRow>> rows, Func<TRow, int> rowNumber, Func<TRow, string> name) =>
            rows.Select(row =>
            {
                if (row.ExistingId is null || row.Status is CatalogImportRowStatus.Invalid)
                {
                    return row;
                }

                return byRow.GetValueOrDefault((entityType, rowNumber(row.Row)), strategy) switch
                {
                    CatalogDuplicateStrategy.Skip => row with { Status = CatalogImportRowStatus.Skip },
                    CatalogDuplicateStrategy.Rename when string.IsNullOrWhiteSpace(name(row.Row)) =>
                        row with { Status = CatalogImportRowStatus.Invalid, Errors = [Say("NameEn is required.", "الاسم الإنجليزي (NameEN) مطلوب.")], Changes = [] },
                    CatalogDuplicateStrategy.Rename => row with { Status = CatalogImportRowStatus.New, Changes = [] },
                    _ => row,
                };
            }).ToList();

        return plan with
        {
            Categories = Decide("Category", plan.Categories, r => r.RowNumber, r => r.NameEn),
            Collections = Decide("Collection", plan.Collections, r => r.RowNumber, r => r.Name),
        };
    }
}
