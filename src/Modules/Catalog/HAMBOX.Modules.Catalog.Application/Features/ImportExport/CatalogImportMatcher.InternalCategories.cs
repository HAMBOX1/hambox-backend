using HAMBOX.Modules.Catalog.Domain.Enums;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

public static partial class CatalogImportMatcher
{
    private sealed record ExistingCollection(Guid Id, string Name, string? Description, string? Color, string? Icon, Guid? ParentId, int SortOrder);

    private static List<CatalogImportPlanRow<ParsedCollectionRow>> PlanCollections(
        IReadOnlyList<ParsedCollectionRow> rows, IReadOnlyList<ExistingCollection> stored, InternalCategoryMatcher matcher, CatalogImportMode mode)
    {
        var storedById = stored.ToDictionary(c => c.Id);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plan = new List<CatalogImportPlanRow<ParsedCollectionRow>>();
        for (var i = 0; i < rows.Count; i++)
        {
            var (node, problem) = matcher.Match(i);
            var (parent, parentProblem) = matcher.ParentAfter(i);
            var existing = node.Id is { } id ? storedById[id] : null;
            var row = rows[i] with
            {
                Name = string.IsNullOrWhiteSpace(rows[i].Name) ? existing?.Name ?? string.Empty : rows[i].Name,
                Token = matcher.Token(node),
                ParentToken = parent is { } p ? matcher.Token(p) : null,
            };

            var errors = new List<string>();
            var issues = new List<CatalogImportFieldIssue>();
            if (string.IsNullOrWhiteSpace(row.Name))
            {
                errors.Add(Say("Name is required.", "الاسم مطلوب."));
            }

            if (problem is not null)
            {
                errors.Add(problem);
            }

            if (row.ParseError is not null)
            {
                errors.Add(row.ParseError);
            }

            // A stored colour from before this list existed is left alone; a new value must be one the page can show.
            if (!string.IsNullOrWhiteSpace(row.Color))
            {
                var color = existing?.Color is { } current && current == row.Color.Trim() ? current : InternalCategoryColors.FromSheet(row.Color);
                if (color is null)
                {
                    errors.Add(Say($"Color '{row.Color}' is not one of {string.Join(", ", InternalCategoryColors.Labels)}, or a hex colour such as #22C55E.", $"اللون «{row.Color}» ليس من الألوان المتاحة: {string.Join(", ", InternalCategoryColors.Labels)}، ولا كود لون مثل #22C55E."));
                }

                row = row with { Color = color };
            }

            TooLong(errors, "Name", row.Name, 200);
            TooLong(errors, "Description", row.Description, 1000);
            TooLong(errors, "Icon", row.Icon, 50);
            ModeProblem(errors, mode, existing is not null, Say($"Internal category '{row.Name}'", $"الفئة الداخلية «{row.Name}»"));

            if (parentProblem is not null)
            {
                errors.Add(Say($"Parent: {parentProblem}", $"الفئة الأم: {parentProblem}"));
                issues.Add(new("ParentName", row.ParentName ?? row.ParentKey!, "UnknownCollection"));
            }
            else if (matcher.IsInLoop(i))
            {
                errors.Add(Say($"Internal category '{row.Name}' would end up under itself, which would make a loop.", $"الفئة الداخلية «{row.Name}» ستصبح تحت نفسها، وهذا غير ممكن."));
            }

            if (errors.Count == 0 && !seen.Add(existing?.Id.ToString() ?? $"{row.ParentToken}\n{row.Name.Trim()}"))
            {
                errors.Add(Say($"Internal category '{row.Name}' appears more than once in the file.", $"الفئة الداخلية «{row.Name}» مكررة في الملف."));
            }

            if (errors.Count > 0)
            {
                plan.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, issues));
                continue;
            }

            if (existing is null)
            {
                plan.Add(new(row, CatalogImportRowStatus.New, null, [], []));
                continue;
            }

            var changes = new List<CatalogImportChange>();
            Changed(changes, "Name", existing.Name, row.Name);
            ChangedOrCleared(changes, row, "Description", existing.Description, row.Description, "DescriptionEN");
            ChangedOrCleared(changes, row, "Color", existing.Color, row.Color);
            ChangedOrCleared(changes, row, "Icon", existing.Icon, row.Icon);
            Changed(changes, "SortOrder", existing.SortOrder.ToString(), row.SortOrder?.ToString());
            var parentBefore = existing.ParentId is { } old && storedById.ContainsKey(old) ? matcher.Token(new(old, -1)) : null;
            if (!string.Equals(parentBefore, row.ParentToken, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add(new("Parent", parentBefore, row.ParentToken));
            }

            plan.Add(new(row, StatusOf(true, changes), existing.Id, [], [], changes));
        }

        return plan;
    }

    private static void ChangedOrCleared(
        List<CatalogImportChange> changes, ParsedCollectionRow row, string field, string? before, string? after, string? otherName = null)
    {
        if (string.IsNullOrWhiteSpace(after) && before is not null && CatalogImportText.Names(row.ClearFields, field, otherName ?? field))
        {
            changes.Add(new(field, before, null));
            return;
        }

        Changed(changes, field, before, after);
    }

    /// <summary>Writes the internal categories products and variants name the one way the rest of the import knows them; what cannot be resolved stays as typed.</summary>
    private static ParsedCatalogPackage WithCollectionTokens(ParsedCatalogPackage package, InternalCategoryMatcher matcher)
    {
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Token(string text) =>
            known.TryGetValue(text, out var token) ? token
            : known[text] = matcher.Resolve(text).Node is { } node ? matcher.Token(node) : text;
        List<string>? Tokens(IReadOnlyList<string>? names) => names?.Select(Token).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return package with
        {
            Products = package.Products.Select(p => p.CollectionNames is { Count: > 0 } ? p with { CollectionNames = Tokens(p.CollectionNames) } : p).ToList(),
            Variants = package.Variants.Select(v => v.Content?.CollectionNames is { Count: > 0 } own
                ? v with { Content = v.Content with { CollectionNames = Tokens(own) } } : v).ToList(),
        };
    }
}
